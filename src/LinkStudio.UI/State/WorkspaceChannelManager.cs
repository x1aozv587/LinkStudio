using System.Globalization;
using LinkStudio.Core.Bus;
using LinkStudio.Core.Devices;
using LinkStudio.Core.Devices.Hid;
using LinkStudio.Core.Devices.Serial;
using LinkStudio.Core.Protocols;
using LinkStudio.Core.Protocols.Custom;
using LinkStudio.Core.Workspaces;
using Serilog;

namespace LinkStudio.UI.State
{
    /// <summary>
    /// 单个自定义画板的独立通信会话（持有专属的 RawDataBus、ICommunicationDevice、解析管线与实时数据中心）。
    /// 当画板切到独立数据源模式时，与主终端完全隔离，切页不会断流。
    /// </summary>
    public sealed class WorkspaceChannelSession : IAsyncDisposable
    {
        private readonly WorkbenchSettings _settings;
        private readonly SemaphoreSlim _lifecycleLock = new(1, 1);

        private RawDataBus? _bus;
        private ICommunicationDevice? _device;
        private IRawDataSubscription? _rxSubscription;
        private ProtocolPipeline? _textPipeline;
        private ProtocolPipeline? _binaryPipeline;

        public WorkspaceChannelSession(string workspaceId, WorkbenchSettings settings)
        {
            WorkspaceId = workspaceId;
            _settings = settings;
        }

        public string WorkspaceId { get; }

        public TerminalSessionHub Hub { get; } = new();

        public string? LastError { get; private set; }

        public bool IsConnected => Hub.IsDeviceOpen;

        public string ActiveDeviceName => Hub.ActiveDeviceName;

        public void UpdateRules(IReadOnlyList<CustomProtocolRule>? rules)
        {
            Hub.SetActiveCustomRules(rules);
        }

        public async Task ConnectAsync(
            WorkspaceDataSourceConfig sourceConfig,
            IReadOnlyList<CustomProtocolRule> rules,
            CancellationToken ct = default)
        {
            await _lifecycleLock.WaitAsync(ct);
            try
            {
                await DisconnectCoreAsync();
                LastError = null;
                Hub.SetActiveCustomRules(rules);
                Hub.ClearProtocolData();
                Hub.ClearEntries();

                var bus = new RawDataBus();
                ICommunicationDevice device;
                try
                {
                    device = CreateDevice(sourceConfig, bus);
                }
                catch
                {
                    await bus.DisposeAsync();
                    throw;
                }

                if (device is SerialPortDevice serial)
                {
                    serial.Faulted += HandleDeviceFaulted;
                }
                else if (device is UsbHidDevice hid)
                {
                    hid.Faulted += HandleDeviceFaulted;
                }

                var rxSub = bus.Subscribe(new RawDataSubscriptionOptions(device.Id), (packet, _) =>
                {
                    if (packet.Direction != PacketDirection.Rx || packet.Payload.Length == 0)
                    {
                        return ValueTask.CompletedTask;
                    }

                    // 保留最近 60 条原始接收帧，供画板协议规则抽屉直接选取试解析。
                    Hub.AddEntry(
                        new TerminalLogEntry(
                            Hub.NextEntryId(),
                            DateTimeOffset.FromUnixTimeMilliseconds(packet.TimestampMs),
                            "RX",
                            null,
                            packet.Payload.ToArray()),
                        maxDisplayLines: 60);
                    return ValueTask.CompletedTask;
                });

                // 仅按画板自身启用的 .lp 协议规则运行文本解析，不再隐式内置 JSON / NMEA。
                var textPipeline = new ProtocolPipeline(
                    bus,
                    device.Id,
                    new LineFramer(),
                    [new CustomTextProtocolParser(() => Hub.ActiveCustomRules)],
                    parsed =>
                    {
                        Hub.AddParsedFrame(parsed);
                        return ValueTask.CompletedTask;
                    });

                var binaryPipeline = new ProtocolPipeline(
                    bus,
                    device.Id,
                    new BinaryFramer(() => Hub.ActiveCustomRules),
                    [new ConfigurableBinaryParser(() => Hub.ActiveCustomRules)],
                    parsed =>
                    {
                        Hub.AddParsedFrame(parsed);
                        return ValueTask.CompletedTask;
                    });

                try
                {
                    using var openCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    openCts.CancelAfter(TimeSpan.FromSeconds(6));
                    try
                    {
                        await device.OpenAsync(openCts.Token);
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                        throw new TimeoutException($"打开 {device.Name} 超时（驱动未响应），请重新插拔设备后重试。");
                    }
                }
                catch
                {
                    await binaryPipeline.DisposeAsync();
                    await textPipeline.DisposeAsync();
                    await rxSub.DisposeAsync();
                    if (device is SerialPortDevice faultSerial)
                    {
                        faultSerial.Faulted -= HandleDeviceFaulted;
                    }
                    else if (device is UsbHidDevice faultHid)
                    {
                        faultHid.Faulted -= HandleDeviceFaulted;
                    }
                    await device.DisposeAsync();
                    await bus.DisposeAsync();
                    throw;
                }

                _bus = bus;
                _device = device;
                _rxSubscription = rxSub;
                _textPipeline = textPipeline;
                _binaryPipeline = binaryPipeline;
                Hub.SetActiveDevice(device);
                Log.Information("画板 {WorkspaceId} 独立数据源 {DeviceName} ({Kind}) 连接成功", WorkspaceId, device.Name, device.Kind);
            }
            catch (Exception error)
            {
                LastError = error.Message;
                Log.Warning(error, "画板 {WorkspaceId} 连接独立数据源失败", WorkspaceId);
                throw;
            }
            finally
            {
                _lifecycleLock.Release();
            }
        }

        public async Task DisconnectAsync()
        {
            await _lifecycleLock.WaitAsync();
            try
            {
                await DisconnectCoreAsync();
                LastError = null;
            }
            finally
            {
                _lifecycleLock.Release();
            }
        }

        // 统一传输层工厂：后续扩展 TCP / UDP / MQTT / HTTP / USB / BLE 只需在此追加枚举分支，
        // 上层协议引擎、实时数据缓存与画板组件无需做任何改动。
        private ICommunicationDevice CreateDevice(WorkspaceDataSourceConfig config, RawDataBus bus)
        {
            return config.Mode switch
            {
                WorkspaceSourceMode.DedicatedSerial => CreateSerialDevice(config, bus),
                WorkspaceSourceMode.DedicatedHid => CreateHidDevice(config, bus),
                _ => throw new InvalidOperationException("当前数据源模式无需建立独立设备连接。")
            };
        }

        private static UsbHidDevice CreateHidDevice(WorkspaceDataSourceConfig config, RawDataBus bus)
        {
            if (!config.Options.TryGetValue("hidPath", out var devicePath) || string.IsNullOrWhiteSpace(devicePath))
            {
                throw new InvalidOperationException("请先选择一个可用的 USB HID 设备。");
            }

            byte reportId = 0x00;
            if (config.Options.TryGetValue("hidReportId", out var reportIdHex) && !string.IsNullOrWhiteSpace(reportIdHex))
            {
                byte.TryParse(reportIdHex.Trim().Replace("0x", string.Empty, StringComparison.OrdinalIgnoreCase), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out reportId);
            }

            var trimZeros = config.Options.TryGetValue("hidTrimZeros", out var trimVal)
                && string.Equals(trimVal, "true", StringComparison.OrdinalIgnoreCase);

            var displayName = config.Options.TryGetValue("hidName", out var label) ? label : string.Empty;

            return new UsbHidDevice(bus, new HidDeviceConfig
            {
                DevicePath = devicePath,
                DisplayName = displayName,
                ReportId = reportId,
                StripLeadingReportId = true,
                TrimTrailingZeros = trimZeros
            });
        }

        private SerialPortDevice CreateSerialDevice(WorkspaceDataSourceConfig config, RawDataBus bus)
        {
            if (string.IsNullOrWhiteSpace(config.PortName))
            {
                throw new InvalidOperationException("请先选择一个可用的串口。");
            }

            if (config.BaudRate <= 0)
            {
                throw new InvalidOperationException("波特率必须是大于 0 的整数。");
            }

            var serialConfig = _settings.CreateSerialConfig(config.PortName.Trim(), config.BaudRate);
            return new SerialPortDevice(bus, serialConfig);
        }

        private void HandleDeviceFaulted(object? sender, Exception error)
        {
            LastError = $"连接异常断开：{error.Message}";
            Log.Warning(error, "画板 {WorkspaceId} 独立串口连接异常", WorkspaceId);
            _ = DisconnectAsync();
        }

        private async Task DisconnectCoreAsync()
        {
            Hub.SetActiveDevice(null);

            if (_binaryPipeline is not null)
            {
                await _binaryPipeline.DisposeAsync();
                _binaryPipeline = null;
            }

            if (_textPipeline is not null)
            {
                await _textPipeline.DisposeAsync();
                _textPipeline = null;
            }

            if (_rxSubscription is not null)
            {
                await _rxSubscription.DisposeAsync();
                _rxSubscription = null;
            }

            if (_device is not null)
            {
                if (_device is SerialPortDevice serial)
                {
                    serial.Faulted -= HandleDeviceFaulted;
                }
                else if (_device is UsbHidDevice hid)
                {
                    hid.Faulted -= HandleDeviceFaulted;
                }

                try
                {
                    await _device.CloseAsync();
                }
                catch (Exception error)
                {
                    Log.Warning(error, "关闭画板 {WorkspaceId} 独立设备时发生异常", WorkspaceId);
                }

                var closingName = _device.Name;
                var closingKind = _device.Kind;
                await _device.DisposeAsync();
                _device = null;
                Log.Information("画板 {WorkspaceId} 独立数据源 {DeviceName} ({Kind}) 已断开", WorkspaceId, closingName, closingKind);
            }

            if (_bus is not null)
            {
                await _bus.DisposeAsync();
                _bus = null;
            }
        }

        public async ValueTask DisposeAsync()
        {
            await DisconnectAsync();
            _lifecycleLock.Dispose();
        }
    }

    /// <summary>
    /// 管理全部自定义画板的独立数据源会话（单例），确保切换导航页时独立串口持续采集不断流。
    /// </summary>
    public sealed class WorkspaceChannelManager : IAsyncDisposable
    {
        private readonly WorkbenchSettings _settings;
        private readonly object _gate = new();
        private readonly Dictionary<string, WorkspaceChannelSession> _sessions = new(StringComparer.Ordinal);

        public WorkspaceChannelManager(WorkbenchSettings settings)
        {
            _settings = settings;
        }

        public event Action? ConnectionStateChanged;

        public bool HasAnyConnected
        {
            get
            {
                lock (_gate)
                {
                    foreach (var session in _sessions.Values)
                    {
                        if (session.IsConnected)
                        {
                            return true;
                        }
                    }

                    return false;
                }
            }
        }

        private void HandleSessionConnectionStateChanged() => ConnectionStateChanged?.Invoke();

        public WorkspaceChannelSession GetOrCreateSession(string workspaceId)
        {
            lock (_gate)
            {
                if (!_sessions.TryGetValue(workspaceId, out var session))
                {
                    session = new WorkspaceChannelSession(workspaceId, _settings);
                    session.Hub.ConnectionStateChanged += HandleSessionConnectionStateChanged;
                    _sessions[workspaceId] = session;
                }

                return session;
            }
        }

        public bool TryGetSession(string workspaceId, out WorkspaceChannelSession? session)
        {
            lock (_gate)
            {
                return _sessions.TryGetValue(workspaceId, out session);
            }
        }

        public async Task RemoveSessionAsync(string workspaceId)
        {
            WorkspaceChannelSession? removed;
            lock (_gate)
            {
                _sessions.Remove(workspaceId, out removed);
            }

            if (removed is not null)
            {
                removed.Hub.ConnectionStateChanged -= HandleSessionConnectionStateChanged;
                await removed.DisposeAsync();
                ConnectionStateChanged?.Invoke();
            }
        }

        public async ValueTask DisposeAsync()
        {
            WorkspaceChannelSession[] all;
            lock (_gate)
            {
                all = _sessions.Values.ToArray();
                _sessions.Clear();
            }

            foreach (var session in all)
            {
                session.Hub.ConnectionStateChanged -= HandleSessionConnectionStateChanged;
                await session.DisposeAsync();
            }
        }
    }
}
