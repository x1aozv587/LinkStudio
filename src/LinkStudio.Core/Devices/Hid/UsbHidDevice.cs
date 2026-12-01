using System.Threading.Channels;
using HidSharp;
using LinkStudio.Core.Bus;
using Serilog;

namespace LinkStudio.Core.Devices.Hid
{
    public sealed record HidDeviceInfo(
        string DevicePath,
        int VendorId,
        int ProductId,
        string ProductName,
        string Manufacturer,
        int MaxInputReportLength,
        int MaxOutputReportLength)
    {
        public string VidPid => $"{VendorId:X4}:{ProductId:X4}";

        public int PayloadCapacity => Math.Max(0, Math.Max(MaxInputReportLength, MaxOutputReportLength) - 1);

        public string DisplayName
        {
            get
            {
                var name = string.IsNullOrWhiteSpace(ProductName) ? "USB HID 设备" : ProductName.Trim();
                return $"{VidPid} · {name} ({PayloadCapacity}B)";
            }
        }
    }

    public sealed class HidDeviceConfig
    {
        public string DevicePath { get; set; } = string.Empty;

        public string DisplayName { get; set; } = string.Empty;

        // 默认 0x00（无 Report ID 的自定义 HID 报告，Windows 驱动层仍会在第 0 字节前置 0x00）。
        public byte ReportId { get; set; }

        // 接收时默认剥离第 0 字节 Report ID，还原为固件发送的裸载荷（例如 63 字节）。
        public bool StripLeadingReportId { get; set; } = true;

        // 可选：裁剪接收报告末尾补齐的 0x00（文本类 HID 协议实用，二进制协议建议保持 false）。
        public bool TrimTrailingZeros { get; set; }
    }

    /// <summary>
    /// 跨平台 USB HID 通信设备（基于 HidSharp，兼容 Windows / macOS / Linux）。
    /// 与 SerialPortDevice 保持一致的三 Worker 队列架构：
    /// 1. CommandWorker 串行处理 Open / Close / Send / Fault；
    /// 2. ReadLoop 专职从 HidStream 读取输入报告；
    /// 3. PublishWorker 按顺序将收发包写入 RawDataBus，隔离慢订阅者背压。
    /// </summary>
    public sealed class UsbHidDevice : ICommunicationDevice
    {
        private const int CommandCapacity = 64;
        private const int PublishBufferCapacity = 4096;

        private abstract record HidCommand(TaskCompletionSource? Completion, CancellationToken CancellationToken);
        private sealed record OpenHidCommand(TaskCompletionSource Completion, CancellationToken CancellationToken)
            : HidCommand(Completion, CancellationToken);
        private sealed record CloseHidCommand(TaskCompletionSource Completion)
            : HidCommand(Completion, CancellationToken.None);
        private sealed record SendHidCommand(byte[] Payload, TaskCompletionSource Completion, CancellationToken CancellationToken)
            : HidCommand(Completion, CancellationToken);
        private sealed record FaultHidCommand(HidStream FailedStream, Exception Error)
            : HidCommand(null, CancellationToken.None);

        private readonly record struct PublishItem(
            RawDataPacket? Packet,
            TaskCompletionSource? Completion,
            CancellationToken CancellationToken);

        private readonly IRawDataBus _dataBus;
        private readonly HidDeviceConfig _config;
        private readonly Channel<HidCommand> _commands;
        private readonly Channel<PublishItem> _publishBuffer;
        private readonly Task _commandWorker;
        private readonly Task _publishWorker;
        private readonly object _disposeGate = new();

        private HidStream? _stream;
        private CancellationTokenSource? _readCts;
        private Task? _readLoopTask;
        private int _maxInputReportLength;
        private int _maxOutputReportLength;
        private uint _txSeqNo;
        private uint _rxSeqNo;
        private Task? _disposeTask;
        private int _isOpen;
        private int _disposeStarted;

        public UsbHidDevice(IRawDataBus dataBus, HidDeviceConfig config)
        {
            ArgumentNullException.ThrowIfNull(dataBus);
            ArgumentNullException.ThrowIfNull(config);

            _dataBus = dataBus;
            _config = new HidDeviceConfig
            {
                DevicePath = config.DevicePath,
                DisplayName = config.DisplayName,
                ReportId = config.ReportId,
                StripLeadingReportId = config.StripLeadingReportId,
                TrimTrailingZeros = config.TrimTrailingZeros
            };

            Id = $"hid-{Guid.NewGuid():N}";
            Name = string.IsNullOrWhiteSpace(_config.DisplayName) ? "USB HID" : _config.DisplayName;

            // 禁用同步延续，避免消费者在调用方线程栈上同步执行。
            _commands = Channel.CreateBounded<HidCommand>(new BoundedChannelOptions(CommandCapacity)
            {
                SingleReader = true,
                SingleWriter = false,
                FullMode = BoundedChannelFullMode.Wait,
                AllowSynchronousContinuations = false
            });

            _publishBuffer = Channel.CreateBounded<PublishItem>(new BoundedChannelOptions(PublishBufferCapacity)
            {
                SingleReader = true,
                SingleWriter = false,
                FullMode = BoundedChannelFullMode.Wait,
                AllowSynchronousContinuations = false
            });

            _commandWorker = Task.Run(CommandWorkerAsync);
            _publishWorker = Task.Run(PublishWorkerAsync);
        }

        public event EventHandler<Exception>? Faulted;

        public string Id { get; }

        public string Name { get; private set; }

        public ChannelKind Kind => ChannelKind.UsbHid;

        public bool IsOpen => Volatile.Read(ref _isOpen) == 1;

        /// <summary>
        /// 枚举本机可用的 USB HID 设备。默认排除系统鼠标（0x00010002）与键盘（0x00010006），
        /// 保留 UsagePage=0x01/Usage=0x00（Generic Desktop Undefined）及所有自定义厂商 HID 设备。
        /// </summary>
        public static IReadOnlyList<HidDeviceInfo> GetAvailableDevices(bool excludeSystemMouseAndKeyboard = true)
        {
            var results = new List<HidDeviceInfo>();
            IEnumerable<HidDevice> devices;
            try
            {
                devices = DeviceList.Local.GetHidDevices();
            }
            catch (Exception error)
            {
                Log.Warning(error, "枚举本机 USB HID 设备失败");
                return results;
            }

            foreach (var dev in devices)
            {
                try
                {
                    if (excludeSystemMouseAndKeyboard && IsSystemMouseOrKeyboard(dev))
                    {
                        continue;
                    }

                    var maxIn = TryReadInt(() => dev.GetMaxInputReportLength());
                    var maxOut = TryReadInt(() => dev.GetMaxOutputReportLength());
                    if (maxIn <= 0 && maxOut <= 0)
                    {
                        continue;
                    }

                    var product = TryReadString(() => dev.GetProductName());
                    var manufacturer = TryReadString(() => dev.GetManufacturer());
                    results.Add(new HidDeviceInfo(
                        dev.DevicePath,
                        dev.VendorID,
                        dev.ProductID,
                        product,
                        manufacturer,
                        maxIn,
                        maxOut));
                }
                catch (Exception error)
                {
                    Log.Warning(error, "跳过不可访问的 HID 设备节点: {Path}", dev.DevicePath);
                }
            }

            return results
                .OrderBy(d => d.VendorId)
                .ThenBy(d => d.ProductId)
                .ThenBy(d => d.ProductName, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }

        /// <summary>
        /// 按设备 OutputReport 长度将待发送载荷分片，并在每包首字节前置 ReportId、尾部补 0x00。
        /// </summary>
        public static IReadOnlyList<byte[]> BuildOutputReports(
            ReadOnlySpan<byte> payload,
            int maxOutputReportLength,
            byte reportId = 0x00)
        {
            if (maxOutputReportLength < 2)
            {
                throw new ArgumentOutOfRangeException(nameof(maxOutputReportLength), "HID 输出报告长度至少为 2 字节。");
            }

            var capacity = maxOutputReportLength - 1;
            if (payload.Length == 0)
            {
                var empty = new byte[maxOutputReportLength];
                empty[0] = reportId;
                return [empty];
            }

            var packetCount = (payload.Length + capacity - 1) / capacity;
            var reports = new List<byte[]>(packetCount);
            var offset = 0;
            while (offset < payload.Length)
            {
                var report = new byte[maxOutputReportLength];
                report[0] = reportId;
                var chunkLen = Math.Min(capacity, payload.Length - offset);
                payload.Slice(offset, chunkLen).CopyTo(report.AsSpan(1, chunkLen));
                reports.Add(report);
                offset += chunkLen;
            }

            return reports;
        }

        /// <summary>
        /// 从 HID 原始输入报告中提取有效载荷（可选剥离第 0 字节 Report ID 及裁剪末尾 0x00）。
        /// </summary>
        public static byte[] ExtractInputPayload(
            ReadOnlySpan<byte> rawReport,
            int bytesRead,
            bool stripLeadingReportId = true,
            bool trimTrailingZeros = false)
        {
            if (bytesRead <= 0)
            {
                return [];
            }

            var len = Math.Min(bytesRead, rawReport.Length);
            var start = stripLeadingReportId && len > 1 ? 1 : 0;
            var end = len;

            if (trimTrailingZeros)
            {
                while (end > start && rawReport[end - 1] == 0x00)
                {
                    end--;
                }
            }

            return end > start ? rawReport.Slice(start, end - start).ToArray() : [];
        }

        public Task OpenAsync(CancellationToken ct = default)
        {
            ThrowIfDisposing();
            ct.ThrowIfCancellationRequested();

            var completion = CreateCompletion();
            return EnqueueAndWaitAsync(new OpenHidCommand(completion, ct), completion, ct);
        }

        public Task CloseAsync()
        {
            ThrowIfDisposing();

            var completion = CreateCompletion();
            return EnqueueAndWaitAsync(new CloseHidCommand(completion), completion, CancellationToken.None);
        }

        public Task SendAsync(ReadOnlyMemory<byte> data, CancellationToken ct = default)
        {
            ThrowIfDisposing();
            ct.ThrowIfCancellationRequested();

            var completion = CreateCompletion();
            return EnqueueAndWaitAsync(new SendHidCommand(data.ToArray(), completion, ct), completion, ct);
        }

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
                            case OpenHidCommand open:
                                await HandleOpenAsync(open).ConfigureAwait(false);
                                break;
                            case CloseHidCommand close:
                                await HandleCloseAsync(close).ConfigureAwait(false);
                                break;
                            case SendHidCommand send:
                                await HandleSendAsync(send).ConfigureAwait(false);
                                break;
                            case FaultHidCommand fault:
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

        private async Task HandleOpenAsync(OpenHidCommand command)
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

        private async Task HandleCloseAsync(CloseHidCommand command)
        {
            await CloseInternalAsync().ConfigureAwait(false);
            Volatile.Write(ref _isOpen, 0);

            // 空包作为冲刷标记，确保此前已入队的收发包先完成发布。
            await _publishBuffer.Writer.WriteAsync(
                new PublishItem(null, command.Completion, CancellationToken.None)).ConfigureAwait(false);
            Log.Information("USB HID 设备 {DeviceName} 已关闭", Name);
        }

        private async Task HandleSendAsync(SendHidCommand command)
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

            var seq = Interlocked.Increment(ref _txSeqNo);
            var packet = new RawDataPacket(
                Id,
                Kind,
                PacketDirection.Tx,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                seq,
                command.Payload,
                null);

            await _publishBuffer.Writer.WriteAsync(
                new PublishItem(packet, command.Completion, command.CancellationToken),
                command.CancellationToken).ConfigureAwait(false);
        }

        private async Task HandleFaultAsync(FaultHidCommand fault)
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

                    var seq = Interlocked.Increment(ref _rxSeqNo);
                    var packet = new RawDataPacket(
                        Id,
                        Kind,
                        PacketDirection.Rx,
                        DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                        seq,
                        payload,
                        null);

                    // 写入有界发布缓冲，由 PublishWorker 顺序推送到 RawDataBus，隔离慢订阅者背压。
                    await _publishBuffer.Writer.WriteAsync(
                        new PublishItem(packet, null, ct), ct).ConfigureAwait(false);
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
                _commands.Writer.TryWrite(new FaultHidCommand(stream, error));
            }
        }

        private async Task PublishWorkerAsync()
        {
            await foreach (var item in _publishBuffer.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                if (item.Packet is null)
                {
                    item.Completion?.TrySetResult();
                    continue;
                }

                try
                {
                    await _dataBus.PublishAsync(item.Packet.Value, item.CancellationToken).ConfigureAwait(false);
                    item.Completion?.TrySetResult();
                }
                catch (OperationCanceledException) when (item.CancellationToken.IsCancellationRequested)
                {
                    item.Completion?.TrySetCanceled(item.CancellationToken);
                }
                catch (Exception error)
                {
                    Log.Error(error, "发布 USB HID 数据包到 RawDataBus 失败");
                    item.Completion?.TrySetException(error);
                }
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

        private async Task EnqueueAndWaitAsync(
            HidCommand command,
            TaskCompletionSource completion,
            CancellationToken ct)
        {
            try
            {
                await _commands.Writer.WriteAsync(command, ct).ConfigureAwait(false);
            }
            catch (ChannelClosedException)
            {
                throw new ObjectDisposedException(nameof(UsbHidDevice));
            }

            await completion.Task.WaitAsync(ct).ConfigureAwait(false);
        }

        private void DrainPendingCommands(Exception? failure)
        {
            var ex = failure ?? new ObjectDisposedException(nameof(UsbHidDevice));
            while (_commands.Reader.TryRead(out var pending))
            {
                pending.Completion?.TrySetException(ex);
            }
        }

        private void ThrowIfDisposing()
        {
            if (Volatile.Read(ref _disposeStarted) == 1)
            {
                throw new ObjectDisposedException(nameof(UsbHidDevice));
            }
        }

        private static TaskCompletionSource CreateCompletion() =>
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        private static bool IsSystemMouseOrKeyboard(HidDevice dev)
        {
            try
            {
                var descriptor = dev.GetReportDescriptor();
                foreach (var item in descriptor.DeviceItems)
                {
                    foreach (var usage in item.Usages.GetAllValues())
                    {
                        // 0x00010002 = Generic Desktop Mouse, 0x00010006 = Generic Desktop Keyboard
                        if (usage is 0x00010002 or 0x00010006)
                        {
                            return true;
                        }
                    }
                }
            }
            catch (Exception error)
            {
                Log.Debug(error, "读取 HID ReportDescriptor 失败，保留该设备供用户手动选择");
            }

            return false;
        }

        private static int TryReadInt(Func<int> getter)
        {
            try
            {
                return getter();
            }
            catch
            {
                return 0;
            }
        }

        private static string TryReadString(Func<string> getter)
        {
            try
            {
                return getter() ?? string.Empty;
            }
            catch
            {
                return string.Empty;
            }
        }

        public ValueTask DisposeAsync()
        {
            Task disposeTask;
            lock (_disposeGate)
            {
                if (_disposeTask is null)
                {
                    Volatile.Write(ref _disposeStarted, 1);
                    _disposeTask = DisposeCoreAsync();
                }

                disposeTask = _disposeTask;
            }

            return new ValueTask(disposeTask);
        }

        private async Task DisposeCoreAsync()
        {
            _commands.Writer.TryComplete();
            try
            {
                await _commandWorker.ConfigureAwait(false);
            }
            catch (Exception error)
            {
                Log.Debug(error, "释放 UsbHidDevice 时 CommandWorker 退出异常");
            }

            _publishBuffer.Writer.TryComplete();
            try
            {
                await _publishWorker.ConfigureAwait(false);
            }
            catch (Exception error)
            {
                Log.Debug(error, "释放 UsbHidDevice 时 PublishWorker 退出异常");
            }
        }
    }
}
