using LinkStudio.Core.Protocols.Custom;
using LinkStudio.Core.Workspaces;

namespace LinkStudio.UI.State
{
    /// <summary>
    /// 全局共享的自定义画板状态中心（单例）。
    /// 让主窗口与所有独立弹出窗口操作同一份 WorkspaceDocument 实例，避免多窗口编辑覆盖冲突。
    /// </summary>
    public sealed class WorkspaceStateService : IAsyncDisposable
    {
        private readonly IWorkspaceStore _store;
        private readonly TerminalSessionHub _sessionHub;
        private readonly WorkspaceChannelManager _channelManager;
        private readonly List<WorkspaceDocument> _workspaces = [];
        private readonly Dictionary<string, CancellationTokenSource> _saveDebounceMap = new(StringComparer.Ordinal);
        private readonly Dictionary<string, WorkspaceDocument> _dirtyDocs = new(StringComparer.Ordinal);
        private readonly object _sync = new();
        private bool _loaded;

        public WorkspaceStateService(
            IWorkspaceStore store,
            TerminalSessionHub sessionHub,
            WorkspaceChannelManager channelManager)
        {
            _store = store;
            _sessionHub = sessionHub;
            _channelManager = channelManager;
        }

        public event Action? Changed;

        public IReadOnlyList<WorkspaceDocument> Workspaces
        {
            get
            {
                lock (_sync)
                {
                    return _workspaces.ToList();
                }
            }
        }

        public async Task EnsureLoadedAsync()
        {
            if (_loaded)
            {
                return;
            }

            try
            {
                var saved = await _store.LoadAllAsync();
                lock (_sync)
                {
                    if (!_loaded)
                    {
                        _workspaces.Clear();
                        _workspaces.AddRange(saved);
                        _loaded = true;
                    }
                }

                SyncAllProtocolRules();
                NotifyChanged();
            }
            catch (Exception error)
            {
                Serilog.Log.Warning(error, "加载自定义工作空间列表失败");
            }
        }

        public WorkspaceDocument? FindById(string? workspaceId)
        {
            if (string.IsNullOrEmpty(workspaceId))
            {
                return null;
            }

            lock (_sync)
            {
                return _workspaces.FirstOrDefault(w => string.Equals(w.Id, workspaceId, StringComparison.Ordinal));
            }
        }

        public async Task AddAndSaveAsync(WorkspaceDocument doc)
        {
            lock (_sync)
            {
                _workspaces.Add(doc);
                _loaded = true;
            }

            SyncAllProtocolRules(doc.Id);
            NotifyChanged();

            try
            {
                await _store.SaveAsync(doc);
            }
            catch (Exception error)
            {
                Serilog.Log.Error(error, "保存新建工作空间失败");
            }
        }

        public void ScheduleSave(WorkspaceDocument doc)
        {
            SyncAllProtocolRules(doc.Id);

            CancellationToken token;
            lock (_sync)
            {
                _dirtyDocs[doc.Id] = doc;
                if (_saveDebounceMap.TryGetValue(doc.Id, out var prevCts))
                {
                    prevCts.Cancel();
                    prevCts.Dispose();
                }

                var cts = new CancellationTokenSource();
                _saveDebounceMap[doc.Id] = cts;
                token = cts.Token;
            }

            NotifyChanged();
            _ = SaveAfterDelayAsync(doc, token);
        }

        public async Task DeleteAsync(string workspaceId)
        {
            await _channelManager.RemoveSessionAsync(workspaceId);

            lock (_sync)
            {
                _workspaces.RemoveAll(w => string.Equals(w.Id, workspaceId, StringComparison.Ordinal));
                _dirtyDocs.Remove(workspaceId);
                if (_saveDebounceMap.TryGetValue(workspaceId, out var cts))
                {
                    cts.Cancel();
                    cts.Dispose();
                    _saveDebounceMap.Remove(workspaceId);
                }
            }

            SyncAllProtocolRules();
            NotifyChanged();

            try
            {
                await _store.DeleteAsync(workspaceId);
            }
            catch (Exception error)
            {
                Serilog.Log.Error(error, "删除工作空间 {WorkspaceId} 失败", workspaceId);
            }
        }

        public void SyncAllProtocolRules(string? preferredWorkspaceId = null)
        {
            List<WorkspaceDocument> snapshot;
            lock (_sync)
            {
                snapshot = _workspaces.ToList();
            }

            var merged = new List<CustomProtocolRule>();
            if (!string.IsNullOrEmpty(preferredWorkspaceId))
            {
                var preferred = snapshot.FirstOrDefault(w => string.Equals(w.Id, preferredWorkspaceId, StringComparison.Ordinal));
                if (preferred is not null)
                {
                    merged.AddRange(preferred.ProtocolRules);
                }
            }

            foreach (var ws in snapshot)
            {
                if (!string.IsNullOrEmpty(preferredWorkspaceId) &&
                    string.Equals(ws.Id, preferredWorkspaceId, StringComparison.Ordinal))
                {
                    continue;
                }

                merged.AddRange(ws.ProtocolRules);
            }

            _sessionHub.SetActiveCustomRules(merged);
        }

        public void NotifyChanged() => Changed?.Invoke();

        private async Task SaveAfterDelayAsync(WorkspaceDocument doc, CancellationToken ct)
        {
            try
            {
                await Task.Delay(250, ct);
                await _store.SaveAsync(doc, ct);

                lock (_sync)
                {
                    if (_dirtyDocs.TryGetValue(doc.Id, out var dirty) && ReferenceEquals(dirty, doc))
                    {
                        _dirtyDocs.Remove(doc.Id);
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // 被更新的保存请求取代属于预期行为。
            }
            catch (Exception error)
            {
                Serilog.Log.Error(error, "保存自定义工作空间 {WorkspaceId} 失败", doc.Id);
            }
        }

        public async ValueTask FlushPendingSavesAsync()
        {
            List<WorkspaceDocument> pending;
            lock (_sync)
            {
                foreach (var cts in _saveDebounceMap.Values)
                {
                    cts.Cancel();
                    cts.Dispose();
                }

                _saveDebounceMap.Clear();
                pending = _dirtyDocs.Values.ToList();
                _dirtyDocs.Clear();
            }

            foreach (var doc in pending)
            {
                try
                {
                    await _store.SaveAsync(doc);
                }
                catch (Exception error)
                {
                    Serilog.Log.Warning(error, "退出时保存工作空间 {WorkspaceId} 失败", doc.Id);
                }
            }
        }

        public ValueTask DisposeAsync() => FlushPendingSavesAsync();
    }
}
