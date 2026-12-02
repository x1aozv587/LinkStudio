using Serilog;

namespace LinkStudio.Core.Devices.Replay
{
    /// <summary>
    /// 日志回放命令处理与回放调度循环。
    /// </summary>
    public sealed partial class LogReplayDevice
    {
        private async Task CommandWorkerAsync()
        {
            Exception? failure = null;
            try
            {
                await foreach (var command in _commands.Reader.ReadAllAsync().ConfigureAwait(false))
                {
                    try
                    {
                        switch (command)
                        {
                            case OpenLogReplayCommand open:
                                HandleOpen(open);
                                break;
                            case CloseLogReplayCommand close:
                                await HandleCloseAsync(close).ConfigureAwait(false);
                                break;
                            case PlayLogReplayCommand:
                                HandlePlay();
                                break;
                            case PauseLogReplayCommand:
                                HandlePause();
                                break;
                            case SeekLogReplayCommand seek:
                                HandleSeek(seek.FrameIndex);
                                break;
                            case SetSpeedLogReplayCommand speed:
                                HandleSetSpeed(speed.Speed);
                                break;
                            case SetLoopLogReplayCommand loop:
                                HandleSetLoop(loop.Loop);
                                break;
                        }
                    }
                    catch (OperationCanceledException) when (command.CancellationToken.IsCancellationRequested)
                    {
                        command.Completion?.TrySetCanceled(command.CancellationToken);
                    }
                    catch (Exception error)
                    {
                        Log.Error(error, "处理日志回放命令 {Command} 失败", command.GetType().Name);
                        command.Completion?.TrySetException(error);
                    }
                }
            }
            catch (Exception error)
            {
                failure = error;
                throw;
            }
            finally
            {
                await StopPlaybackLoopAsync().ConfigureAwait(false);
                Volatile.Write(ref _isOpen, 0);
                DrainPendingCommands(failure);
            }
        }

        private void HandleOpen(OpenLogReplayCommand command)
        {
            command.CancellationToken.ThrowIfCancellationRequested();
            if (Volatile.Read(ref _disposeStarted) == 1)
            {
                command.Completion?.TrySetException(new ObjectDisposedException(nameof(LogReplayDevice)));
                return;
            }

            if (Interlocked.CompareExchange(ref _isOpen, 1, 0) == 0)
            {
                _loopCts = new CancellationTokenSource();
                _loopTask = Task.Run(() => PlaybackLoopAsync(_loopCts.Token));
            }

            command.Completion?.TrySetResult();
        }

        private async Task HandleCloseAsync(CloseLogReplayCommand command)
        {
            if (Interlocked.Exchange(ref _isOpen, 0) == 0)
            {
                command.Completion?.TrySetResult();
                return;
            }

            await StopPlaybackLoopAsync().ConfigureAwait(false);

            // 空包作为冲刷标记，确保此前已入队的回放包先完成发布。
            await _publishBuffer.Writer.WriteAsync(
                new PublishItem(null, command.Completion, CancellationToken.None)).ConfigureAwait(false);
            ProgressChanged?.Invoke();
        }

        private void HandlePlay()
        {
            if (!IsOpen || _frames.Count == 0)
            {
                return;
            }

            lock (_stateGate)
            {
                // 如果已经播到末尾，再次点击播放时自动从头开始。
                if (_currentIndex >= _frames.Count)
                {
                    _currentIndex = 0;
                }

                _isPlaying = true;
            }

            SignalLoop();
            ProgressChanged?.Invoke();
        }

        private void HandlePause()
        {
            lock (_stateGate)
            {
                _isPlaying = false;
            }

            SignalLoop();
            ProgressChanged?.Invoke();
        }

        private void HandleSeek(int frameIndex)
        {
            lock (_stateGate)
            {
                _currentIndex = _frames.Count == 0
                    ? 0
                    : Math.Clamp(frameIndex, 0, _frames.Count - 1);
            }

            SignalLoop();
            ProgressChanged?.Invoke();
        }

        private void HandleSetSpeed(double speed)
        {
            // 0 表示全速瞬间回放；正数表示倍速（0.1x ~ 50x）。
            var normalized = speed <= 0 ? 0.0 : Math.Clamp(speed, 0.1, 50.0);
            lock (_stateGate)
            {
                _speed = normalized;
            }

            SignalLoop();
            ProgressChanged?.Invoke();
        }

        private void HandleSetLoop(bool loop)
        {
            lock (_stateGate)
            {
                _loop = loop;
            }
        }

        private void SignalLoop()
        {
            if (Volatile.Read(ref _disposeStarted) == 0)
            {
                _signal.Release();
            }
        }

        private async Task StopPlaybackLoopAsync()
        {
            lock (_stateGate)
            {
                _isPlaying = false;
            }

            var cts = _loopCts;
            var task = _loopTask;
            _loopCts = null;
            _loopTask = null;

            if (cts is not null)
            {
                await cts.CancelAsync().ConfigureAwait(false);
                SignalLoop();
            }

            if (task is not null)
            {
                try
                {
                    await task.ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // 关闭回放取消循环属于预期行为。
                }
            }

            cts?.Dispose();
        }

        private async Task PlaybackLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                ReplayFrame? frame = null;
                var delay = TimeSpan.Zero;
                var shouldPauseWait = false;

                lock (_stateGate)
                {
                    if (!_isPlaying || _frames.Count == 0)
                    {
                        shouldPauseWait = true;
                    }
                    else if (_currentIndex >= _frames.Count)
                    {
                        if (_loop)
                        {
                            _currentIndex = 0;
                        }
                        else
                        {
                            _isPlaying = false;
                            shouldPauseWait = true;
                        }
                    }

                    if (!shouldPauseWait)
                    {
                        var idx = _currentIndex;
                        frame = _frames[idx];
                        if (idx > 0 && _speed > 0)
                        {
                            var rawGap = frame.Offset - _frames[idx - 1].Offset;
                            if (rawGap > TimeSpan.Zero)
                            {
                                delay = TimeSpan.FromMilliseconds(rawGap.TotalMilliseconds / _speed);
                            }
                        }

                        _currentIndex = idx + 1;
                    }
                }

                if (shouldPauseWait)
                {
                    ProgressChanged?.Invoke();
                    await _signal.WaitAsync(ct).ConfigureAwait(false);
                    continue;
                }

                if (delay > TimeSpan.Zero)
                {
                    // 用 SemaphoreSlim 计时等待替代纯 Task.Delay，这样暂停/调速/拖动进度条能毫秒级响应。
                    await _signal.WaitAsync(delay, ct).ConfigureAwait(false);
                    lock (_stateGate)
                    {
                        if (!_isPlaying)
                        {
                            // 刚在等待期间被暂停，把序号回退一格避免丢帧。
                            _currentIndex = Math.Max(0, _currentIndex - 1);
                            continue;
                        }
                    }
                }

                if (frame is not null)
                {
                    // 写入有界发布缓冲，由 PublishWorker 顺序推送到 RawDataBus，隔离慢订阅者背压。
                    await QueuePacketAsync(
                        frame.Direction,
                        frame.Payload,
                        completion: null,
                        enqueueCt: ct).ConfigureAwait(false);
                    ProgressChanged?.Invoke();
                }
            }
        }

        private void DrainPendingCommands(Exception? failure)
        {
            var ex = failure ?? new ObjectDisposedException(nameof(LogReplayDevice));
            while (_commands.Reader.TryRead(out var pending))
            {
                pending.Completion?.TrySetException(ex);
            }
        }
    }
}
