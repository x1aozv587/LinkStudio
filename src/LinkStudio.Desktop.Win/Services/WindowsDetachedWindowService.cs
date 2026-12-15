using System.Windows;
using LinkStudio.UI.Services;

namespace LinkStudio.Desktop.Win.Services
{
    /// <summary>
    /// Windows 桌面端多独立窗口管理器：
    /// 维护所有已弹出的画板窗口与单组件窗口，支持多开、去重激活、级联错位与主窗口退出统一清理。
    /// </summary>
    internal sealed class WindowsDetachedWindowService : IDetachedWindowService
    {
        private readonly IServiceProvider _serviceProvider;
        private readonly Dictionary<string, DetachedWindow> _windows = new(StringComparer.Ordinal);
        private readonly HashSet<string> _detachedKeys = new(StringComparer.Ordinal);
        private readonly object _sync = new();
        private int _cascadeIndex;

        public WindowsDetachedWindowService(IServiceProvider serviceProvider)
        {
            _serviceProvider = serviceProvider;
        }

        public bool IsSupported => true;

        public event Action? Changed;

        public bool IsWorkspaceDetached(string workspaceId)
        {
            lock (_sync)
            {
                return _detachedKeys.Contains(BuildWorkspaceKey(workspaceId));
            }
        }

        public bool IsWidgetDetached(string workspaceId, string widgetId)
        {
            lock (_sync)
            {
                return _detachedKeys.Contains(BuildWidgetKey(workspaceId, widgetId));
            }
        }

        public bool IsProtocolWindowOpen(string workspaceId)
        {
            lock (_sync)
            {
                return _detachedKeys.Contains(BuildProtocolKey(workspaceId));
            }
        }

        public void OpenOrActivateWorkspace(string workspaceId, string title)
        {
            if (string.IsNullOrWhiteSpace(workspaceId))
            {
                return;
            }

            // 弹出整张画板前，先收回该画板下已单独弹出的组件窗，避免状态重叠；
            // 弹出后画板内部仍可继续将单个组件弹出。
            CloseWidgetsOfWorkspace(workspaceId);

            var key = BuildWorkspaceKey(workspaceId);
            OpenOrActivateInternal(key, workspaceId, widgetId: null, title, isProtocolMode: false);
        }

        public void OpenOrActivateWidget(string workspaceId, string widgetId, string title)
        {
            if (string.IsNullOrWhiteSpace(workspaceId) || string.IsNullOrWhiteSpace(widgetId))
            {
                return;
            }

            var key = BuildWidgetKey(workspaceId, widgetId);
            OpenOrActivateInternal(key, workspaceId, widgetId, title, isProtocolMode: false);
        }

        public void OpenOrActivateProtocol(string workspaceId, string title)
        {
            if (string.IsNullOrWhiteSpace(workspaceId))
            {
                return;
            }

            var key = BuildProtocolKey(workspaceId);
            OpenOrActivateInternal(key, workspaceId, widgetId: null, title, isProtocolMode: true);
        }

        public void UpdateWindowTitle(string workspaceId, string? widgetId, string title)
        {
            var key = string.IsNullOrEmpty(widgetId)
                ? BuildWorkspaceKey(workspaceId)
                : BuildWidgetKey(workspaceId, widgetId);

            DetachedWindow? target;
            lock (_sync)
            {
                _windows.TryGetValue(key, out target);
            }

            if (target is null)
            {
                return;
            }

            Application.Current?.Dispatcher.InvokeAsync(() => target.SetDisplayTitle(title));
        }

        public void CloseWorkspace(string workspaceId) => CloseByKeys([BuildWorkspaceKey(workspaceId)]);

        public void CloseWidget(string workspaceId, string widgetId) => CloseByKeys([BuildWidgetKey(workspaceId, widgetId)]);

        public void CloseWidgetsOfWorkspace(string workspaceId)
        {
            var prefix = $"widget:{workspaceId}:";
            List<string> keys;
            lock (_sync)
            {
                keys = _detachedKeys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToList();
            }

            CloseByKeys(keys);
        }

        public void CloseAllForWorkspace(string workspaceId)
        {
            var wsKey = BuildWorkspaceKey(workspaceId);
            var protoKey = BuildProtocolKey(workspaceId);
            var widgetPrefix = $"widget:{workspaceId}:";
            List<string> keys;
            lock (_sync)
            {
                keys = _detachedKeys
                    .Where(k => string.Equals(k, wsKey, StringComparison.Ordinal) ||
                                string.Equals(k, protoKey, StringComparison.Ordinal) ||
                                k.StartsWith(widgetPrefix, StringComparison.Ordinal))
                    .ToList();
            }

            CloseByKeys(keys);
        }

        public void CloseAll()
        {
            List<string> keys;
            lock (_sync)
            {
                keys = _detachedKeys.ToList();
            }

            CloseByKeys(keys);
        }

        private void OpenOrActivateInternal(string key, string workspaceId, string? widgetId, string title, bool isProtocolMode)
        {
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher is null)
            {
                return;
            }

            bool addedKey;
            lock (_sync)
            {
                addedKey = _detachedKeys.Add(key);
            }

            if (addedKey)
            {
                Changed?.Invoke();
            }

            dispatcher.InvokeAsync(() =>
            {
                DetachedWindow? existing;
                lock (_sync)
                {
                    _windows.TryGetValue(key, out existing);
                }

                if (existing is not null)
                {
                    if (existing.WindowState == WindowState.Minimized)
                    {
                        existing.WindowState = WindowState.Normal;
                    }

                    existing.Activate();
                    return;
                }

                // 若窗口在排队创建前就被关闭指令移除，则不再创建。
                lock (_sync)
                {
                    if (!_detachedKeys.Contains(key))
                    {
                        return;
                    }
                }

                var window = new DetachedWindow(_serviceProvider, workspaceId, widgetId, title, isProtocolMode);
                ApplyCascadePosition(window);

                window.Closed += (_, _) =>
                {
                    bool removed;
                    lock (_sync)
                    {
                        if (_windows.TryGetValue(key, out var current) && ReferenceEquals(current, window))
                        {
                            _windows.Remove(key);
                        }

                        removed = _detachedKeys.Remove(key);
                    }

                    if (removed)
                    {
                        Changed?.Invoke();
                    }
                };

                lock (_sync)
                {
                    _windows[key] = window;
                }

                window.Show();
                window.Activate();
            });
        }

        private void CloseByKeys(List<string> keys)
        {
            if (keys.Count == 0)
            {
                return;
            }

            var toClose = new List<DetachedWindow>();
            var anyRemoved = false;
            lock (_sync)
            {
                foreach (var key in keys)
                {
                    if (_detachedKeys.Remove(key))
                    {
                        anyRemoved = true;
                    }

                    if (_windows.Remove(key, out var win))
                    {
                        toClose.Add(win);
                    }
                }
            }

            if (anyRemoved)
            {
                Changed?.Invoke();
            }

            if (toClose.Count == 0)
            {
                return;
            }

            Application.Current?.Dispatcher.InvokeAsync(() =>
            {
                foreach (var win in toClose)
                {
                    try
                    {
                        win.Close();
                    }
                    catch
                    {
                        // 窗口可能已在关闭流程中，忽略重复关闭异常。
                    }
                }
            });
        }

        private void ApplyCascadePosition(Window window)
        {
            var main = Application.Current?.MainWindow;
            if (main is null || !main.IsLoaded)
            {
                return;
            }

            var offset = (_cascadeIndex++ % 6) * 28;
            var baseLeft = main.WindowState == WindowState.Normal ? main.Left : main.RestoreBounds.Left;
            var baseTop = main.WindowState == WindowState.Normal ? main.Top : main.RestoreBounds.Top;
            var targetLeft = baseLeft + 48 + offset;
            var targetTop = baseTop + 44 + offset;

            var minX = SystemParameters.VirtualScreenLeft;
            var minY = SystemParameters.VirtualScreenTop;
            var maxX = minX + SystemParameters.VirtualScreenWidth - 200;
            var maxY = minY + SystemParameters.VirtualScreenHeight - 120;

            if (targetLeft >= minX && targetLeft <= maxX && targetTop >= minY && targetTop <= maxY)
            {
                window.WindowStartupLocation = WindowStartupLocation.Manual;
                window.Left = targetLeft;
                window.Top = targetTop;
            }
        }

        private static string BuildWorkspaceKey(string workspaceId) => $"ws:{workspaceId}";

        private static string BuildProtocolKey(string workspaceId) => $"proto:{workspaceId}";

        private static string BuildWidgetKey(string workspaceId, string widgetId) => $"widget:{workspaceId}:{widgetId}";
    }
}
