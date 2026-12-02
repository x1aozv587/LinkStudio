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
    public sealed partial class UsbHidDevice : ICommunicationDevice
    {
        private const int CommandCapacity = 64;
        private const int PublishBufferCapacity = 4096;

        private readonly IRawDataBus _dataBus;
        private readonly HidDeviceConfig _config;
        private readonly Channel<UsbHidCommand> _commands;
        private readonly Channel<PublishItem> _publishBuffer;
        private readonly Task _commandWorker;
        private readonly Task _publishWorker;
        private readonly object _disposeGate = new();

        private HidStream? _stream;
        private CancellationTokenSource? _readCts;
        private Task? _readLoopTask;
        private int _maxInputReportLength;
        private int _maxOutputReportLength;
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
            _commands = Channel.CreateBounded<UsbHidCommand>(new BoundedChannelOptions(CommandCapacity)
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
            return EnqueueAndWaitAsync(new OpenUsbHidCommand(completion, ct), completion, ct);
        }

        public Task CloseAsync()
        {
            ThrowIfDisposing();

            var completion = CreateCompletion();
            return EnqueueAndWaitAsync(new CloseUsbHidCommand(completion), completion, CancellationToken.None);
        }

        public Task SendAsync(ReadOnlyMemory<byte> data, CancellationToken ct = default)
        {
            ThrowIfDisposing();
            ct.ThrowIfCancellationRequested();

            var completion = CreateCompletion();
            return EnqueueAndWaitAsync(new SendUsbHidCommand(data.ToArray(), completion, ct), completion, ct);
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

        private async Task EnqueueAndWaitAsync(
            UsbHidCommand command,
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
    }
}
