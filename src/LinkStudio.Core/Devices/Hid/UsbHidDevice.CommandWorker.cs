using HidSharp;
using LinkStudio.Core.Bus;
using Serilog;

namespace LinkStudio.Core.Devices.Hid
{
    /// <summary>
    /// USB HID 命令处理与输入报告读取循环。
    /// 所有设备生命周期与发送操作均在此 Worker 内串行执行，避免并发操作 HidStream。
    /// </summary>
    public sealed partial class UsbHidDevice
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
                            case OpenUsbHidCommand open:
                                await HandleOpenAsync(open).ConfigureAwait(false);
                                break;
                            case CloseUsbHidCommand close:
                                await HandleCloseAsync(close).ConfigureAwait(false);
                                break;
                            case SendUsbHidCommand send:
                                await HandleSendAsync(send).ConfigureAwait(false);
                                break;
                            case FaultUsbHidCommand fault:
                                await HandleFaultAsync(fault).ConfigureAwait(false);
                                break;
                        }
                    }
                    catch (OperationCanceledException) when (command.CancellationToken.IsCancellationRequested)
                    {
                        command.Completion?.TrySetCanceled(command.CancellationToken);
                    }
                    catch (Exception error)
                    {
                        Log.Error(error, "处理 USB HID 命令 {Command} 失败", command.GetType().Name);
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
                await CloseInternalAsync().ConfigureAwait(false);
                Volatile.Write(ref _isOpen, 0);
                DrainPendingCommands(failure);
            }
        }

        private async Task HandleOpenAsync(OpenUsbHidCommand command)
        {
            command.CancellationToken.ThrowIfCancellationRequested();
            if (Volatile.Read(ref _disposeStarted) == 1)
            {
                command.Completion?.TrySetException(new ObjectDisposedException(nameof(UsbHidDevice)));
                return;
            }

            if (string.IsNullOrWhiteSpace(_config.DevicePath))
            {
                throw new InvalidOperationException("请先选择一个 USB HID 设备。");
            }

            await CloseInternalAsync().ConfigureAwait(false);
            Volatile.Write(ref _isOpen, 0);

            var matched = DeviceList.Local.GetHidDevices()
                .FirstOrDefault(d => string.Equals(d.DevicePath, _config.DevicePath, StringComparison.OrdinalIgnoreCase));
            if (matched is null)
            {
                throw new InvalidOperationException("未找到指定的 USB HID 设备，请刷新设备列表后重试。");
            }

            if (!matched.TryOpen(out var stream) || stream is null)
            {
                throw new InvalidOperationException("无法打开该 USB HID 设备（可能已被其他程序独占占用）。");
            }

            // 使用 500ms 读超时而非 Infinite，确保关闭窗口或取消令牌时读取线程能及时退出并释放 HID 句柄。
            stream.ReadTimeout = 500;
            stream.WriteTimeout = 2000;

            _stream = stream;
            _maxInputReportLength = matched.GetMaxInputReportLength();
            _maxOutputReportLength = matched.GetMaxOutputReportLength();
            if (string.IsNullOrWhiteSpace(_config.DisplayName))
            {
                var prod = TryReadString(() => matched.GetProductName());
                Name = $"{matched.VendorID:X4}:{matched.ProductID:X4} · {(string.IsNullOrWhiteSpace(prod) ? "USB HID" : prod)}";
            }

            _readCts = new CancellationTokenSource();
            Volatile.Write(ref _isOpen, 1);
            if (_maxInputReportLength > 0)
            {
                _readLoopTask = Task.Run(() => ReadLoopAsync(stream, _maxInputReportLength, _readCts.Token));
            }

            command.Completion?.TrySetResult();
            Log.Information("USB HID 设备 {DeviceName} 打开成功 (In={InLen}B, Out={OutLen}B)", Name, _maxInputReportLength, _maxOutputReportLength);
        }

        private async Task HandleCloseAsync(CloseUsbHidCommand command)
        {
            await CloseInternalAsync().ConfigureAwait(false);
            Volatile.Write(ref _isOpen, 0);

            // 空包作为冲刷标记，确保此前已入队的收发包先完成发布。
            await _publishBuffer.Writer.WriteAsync(
                new PublishItem(null, command.Completion, CancellationToken.None)).ConfigureAwait(false);
            Log.Information("USB HID 设备 {DeviceName} 已关闭", Name);
        }

        private async Task HandleSendAsync(SendUsbHidCommand command)
        {
            command.CancellationToken.ThrowIfCancellationRequested();
            var stream = _stream;
            if (Volatile.Read(ref _isOpen) == 0 || stream is null)
            {
                throw new InvalidOperationException("USB HID 设备尚未打开。");
            }

            if (_maxOutputReportLength < 2)
            {
                throw new InvalidOperationException("该 USB HID 设备不支持输出报告（MaxOutputReportLength < 2）。");
            }

            var reports = BuildOutputReports(command.Payload, _maxOutputReportLength, _config.ReportId);
            for (var i = 0; i < reports.Count; i++)
            {
                await stream.WriteAsync(reports[i], 0, reports[i].Length, command.CancellationToken).ConfigureAwait(false);
            }

            await QueuePacketAsync(
                PacketDirection.Tx,
                command.Payload,
                command.Completion,
                command.CancellationToken).ConfigureAwait(false);
        }

        private async Task HandleFaultAsync(FaultUsbHidCommand fault)
        {
            // 忽略过期流上报的故障事件。
            if (!ReferenceEquals(_stream, fault.FailedStream))
            {
                return;
            }

            await CloseInternalAsync().ConfigureAwait(false);
            Volatile.Write(ref _isOpen, 0);
            Faulted?.Invoke(this, fault.Error);
        }

        private async Task ReadLoopAsync(HidStream stream, int reportLength, CancellationToken ct)
        {
            var buffer = new byte[reportLength];
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    int bytesRead;
                    try
                    {
                        bytesRead = await stream.ReadAsync(buffer, 0, buffer.Length, ct).ConfigureAwait(false);
                    }
                    catch (TimeoutException)
                    {
                        // 正常轮询超时，回到循环顶部检查取消令牌。
                        continue;
                    }

                    if (bytesRead <= 0)
                    {
                        continue;
                    }

                    var payload = ExtractInputPayload(
                        buffer,
                        bytesRead,
                        _config.StripLeadingReportId,
                        _config.TrimTrailingZeros);
                    if (payload.Length == 0)
                    {
                        continue;
                    }

                    // 写入有界发布缓冲，由 PublishWorker 顺序推送到 RawDataBus，隔离慢订阅者背压。
                    await QueuePacketAsync(
                        PacketDirection.Rx,
                        payload,
                        completion: null,
                        enqueueCt: ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // 正常关闭连接。
            }
            catch (ObjectDisposedException) when (ct.IsCancellationRequested)
            {
                // 正常关闭流引起的异常。
            }
            catch (Exception error)
            {
                Log.Warning(error, "USB HID 读取循环异常断开: {DeviceName}", Name);
                _commands.Writer.TryWrite(new FaultUsbHidCommand(stream, error));
            }
        }

        private async Task CloseInternalAsync()
        {
            if (_readCts is not null)
            {
                await _readCts.CancelAsync().ConfigureAwait(false);
            }

            if (_stream is not null)
            {
                try
                {
                    _stream.Close();
                    _stream.Dispose();
                }
                catch (Exception error)
                {
                    Log.Debug(error, "关闭 HidStream 时发生异常");
                }
                _stream = null;
            }

            if (_readLoopTask is not null)
            {
                try
                {
                    await _readLoopTask.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
                }
                catch (Exception error)
                {
                    Log.Debug(error, "等待 HID 读取循环结束超时");
                }
                _readLoopTask = null;
            }

            _readCts?.Dispose();
            _readCts = null;
        }

        private void DrainPendingCommands(Exception? failure)
        {
            var ex = failure ?? new ObjectDisposedException(nameof(UsbHidDevice));
            while (_commands.Reader.TryRead(out var pending))
            {
                pending.Completion?.TrySetException(ex);
            }
        }
    }
}
