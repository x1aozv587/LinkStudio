using LinkStudio.Core.Ble;
using LinkStudio.Core.Bus;
using LinkStudio.Core.Bus.Metadata;
using Serilog;

namespace LinkStudio.UI.State
{
    /// <summary>
    /// 扫描列表中的单台 BLE 设备聚合条目（含主广播 ADV 与扫描响应 SCAN_RSP 原始 AD 段及估算间隔）。
    /// </summary>
    public sealed class BleScannedDeviceItem
    {
        public int FirstSeenOrder { get; init; }
        public ulong Address { get; init; }
        public string AddressText { get; init; } = string.Empty;
        public BleAddressType AddressType { get; set; }
        public BleAdvPacketType LastAdvPacketType { get; set; }
        public string Name { get; set; } = string.Empty;
        public short Rssi { get; set; }
        public bool IsConnectable { get; set; }
        public long LastSeenMs { get; set; }
        public long LastMainAdvMs { get; set; }
        public double? EstimatedAdvIntervalMs { get; set; }
        public int PacketCount { get; set; }
        public sbyte? TxPowerLevel { get; set; }
        public List<Guid> ServiceUuids { get; } = [];
        public List<BleManufacturerData> ManufacturerData { get; } = [];
        public List<BleAdvDataSection> AdvSections { get; } = [];
        public List<BleAdvDataSection> ScanRspSections { get; } = [];

        public bool HasName => !string.IsNullOrWhiteSpace(Name);

        public string DisplayName => HasName ? Name : "未知设备";

        public bool HasAdvDetail =>
            AdvSections.Count > 0 ||
            ScanRspSections.Count > 0 ||
            ServiceUuids.Count > 0 ||
            ManufacturerData.Count > 0 ||
            TxPowerLevel.HasValue;
    }

    /// <summary>
    /// BLE 通信日志条目方向。
    /// </summary>
    public enum BleLogDirection
    {
        Rx,
        Tx,
        Read,
        Sys
    }

    /// <summary>
    /// BLE 调试窗口中的单条收发/事件日志（支持记录完整逻辑包 + MTU 分片子包 + Wireshark 风格时间差与 Handle）。
    /// </summary>
    public sealed record BleLogEntry(
        long Id,
        DateTimeOffset Timestamp,
        BleLogDirection Direction,
        string Operation,
        Guid? ServiceUuid,
        Guid? CharacteristicUuid,
        ushort AttributeHandle,
        string CharacteristicLabel,
        int BadgeColorIndex,
        long DeltaMs,
        byte[] Payload,
        IReadOnlyList<byte[]>? SubChunks = null,
        string? SystemMessage = null);

    /// <summary>
    /// BLE 独立调试会话中心：管理适配器状态、广播扫描聚合、单设备连接、GATT 特征交互、日志缓冲，
    /// 并将特征收发字节发布到 RawDataBus（为二期画板直接消费 BLE 特征数据预留通道）。
    /// </summary>
    public sealed class BleSessionHub : IAsyncDisposable
    {
        private const int MaxLogEntries = 5_000;
        private const int ScanNotifyThrottleMs = 220;
        private const long StaleDeviceTimeoutMs = 15_000;
        private const int StaleSweepIntervalMs = 2_000;

        private readonly IBleBackend _backend;
        private readonly RawDataBus _dataBus = new();
        private readonly object _sync = new();
        private readonly Dictionary<ulong, BleScannedDeviceItem> _scannedMap = new();
        private readonly List<BleLogEntry> _logs = [];
        private readonly HashSet<(Guid ServiceUuid, Guid CharUuid)> _notifyingChars = [];
        private readonly Dictionary<(Guid ServiceUuid, Guid CharUuid), byte[]> _lastCharValues = [];
        private readonly Dictionary<(Guid ServiceUuid, Guid CharUuid), DateTimeOffset> _lastCharValueTimes = [];
        private readonly Dictionary<Guid, string> _charAliases = [];
        private readonly Dictionary<Guid, int> _charColorIndex = [];

        private int _nextSeenOrder;
        private long _nextLogId;
        private long _lastDataPacketTimestampMs;
        private uint _busSeqNo;
        private long _rxBytes;
        private long _txBytes;
        private int _rxPackets;
        private int _txPackets;
        private int _nextColorSlot;
        private long _lastScanNotifyTick;
        private Timer? _scanFlushTimer;
        private Timer? _staleSweepTimer;
        private bool _scanDirty;
        private bool _disposed;

        private BleAdapterInfo _adapterInfo = new(
            BleAdapterStatus.Unknown,
            "检测中…",
            null,
            SupportsLowEnergy: false,
            SupportsExtendedAdvertising: false,
            "正在检测本机蓝牙适配器…");

        private BleConnectionState _connectionState = BleConnectionState.Disconnected;
        private BleConnectedDeviceInfo? _connectedDevice;
        private string? _lastError;
        private bool _isScanning;

        public BleSessionHub(IBleBackend backend)
        {
            _backend = backend;
            _backend.AdapterStateChanged += HandleAdapterStateChanged;
            _backend.AdvertisementReceived += HandleAdvertisementReceived;
            _backend.ConnectionStateChanged += HandleConnectionStateChanged;
            _backend.MtuChanged += HandleMtuChanged;
            _backend.ValueNotified += HandleValueNotified;
        }

        public event Action? StateChanged;

        public event Action? ScanListChanged;

        public event Action? LogChanged;

        public event Action? InspectedLogChanged;

        private long? _inspectedLogId;

        public long? InspectedLogId
        {
            get { lock (_sync) { return _inspectedLogId; } }
        }

        public void SelectInspectedLog(long? logId)
        {
            lock (_sync)
            {
                _inspectedLogId = logId;
            }

            InspectedLogChanged?.Invoke();
        }

        public BleLogEntry? GetLogById(long logId)
        {
            lock (_sync)
            {
                return _logs.FirstOrDefault(l => l.Id == logId);
            }
        }

        /// <summary>
        /// 面向二期画板桥接的原始数据总线（ChannelKind.Ble，ChannelId = "ble:{MAC}:{ShortUuid}"）。
        /// </summary>
        public IRawDataBus DataBus => _dataBus;

        public string BackendName => _backend.BackendName;

        public BleAdapterInfo AdapterInfo
        {
            get { lock (_sync) { return _adapterInfo; } }
        }

        public bool IsScanning
        {
            get { lock (_sync) { return _isScanning; } }
        }

        public BleConnectionState ConnectionState
        {
            get { lock (_sync) { return _connectionState; } }
        }

        public bool IsConnected => ConnectionState == BleConnectionState.Connected;

        public BleConnectedDeviceInfo? ConnectedDevice
        {
            get { lock (_sync) { return _connectedDevice; } }
        }

        public string? LastError
        {
            get { lock (_sync) { return _lastError; } }
        }

        public (long RxBytes, long TxBytes, int RxPackets, int TxPackets) GetTrafficStats()
        {
            lock (_sync)
            {
                return (_rxBytes, _txBytes, _rxPackets, _txPackets);
            }
        }

        public async Task<BleAdapterInfo> RefreshAdapterAsync(CancellationToken ct = default)
        {
            try
            {
                var info = await _backend.GetAdapterInfoAsync(ct);
                lock (_sync)
                {
                    _adapterInfo = info;
                    if (!info.IsReady)
                    {
                        _isScanning = false;
                    }
                }

                NotifyStateChanged();
                return info;
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "检测本机蓝牙适配器失败");
                var fallback = new BleAdapterInfo(
                    BleAdapterStatus.NoHardware,
                    "检测失败",
                    null,
                    SupportsLowEnergy: false,
                    SupportsExtendedAdvertising: false,
                    $"检测本机蓝牙失败：{ex.Message}");
                lock (_sync)
                {
                    _adapterInfo = fallback;
                    _lastError = ex.Message;
                }

                NotifyStateChanged();
                return fallback;
            }
        }

        public async Task StartScanAsync(CancellationToken ct = default)
        {
            ClearError();
            var adapter = await RefreshAdapterAsync(ct);
            if (!adapter.IsReady)
            {
                SetError(adapter.Message);
                return;
            }

            try
            {
                await _backend.StartScanAsync(ct);
                lock (_sync)
                {
                    _isScanning = true;
                    _staleSweepTimer ??= new Timer(SweepStaleDevices, null, StaleSweepIntervalMs, StaleSweepIntervalMs);
                }

                AppendSystemLog("开始扫描周边 BLE 设备…");
                NotifyStateChanged();
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "启动 BLE 扫描失败");
                SetError($"启动扫描失败：{ex.Message}");
            }
        }

        public async Task StopScanAsync(CancellationToken ct = default)
        {
            try
            {
                await _backend.StopScanAsync(ct);
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "停止 BLE 扫描失败");
            }
            finally
            {
                lock (_sync)
                {
                    _isScanning = false;
                    _staleSweepTimer?.Dispose();
                    _staleSweepTimer = null;
                }

                NotifyStateChanged();
            }
        }

        /// <summary>
        /// 清空当前扫描缓存并立刻重新采集最新在场设备（若未扫描则自动开始扫描）。
        /// </summary>
        public async Task RefreshScanAsync(CancellationToken ct = default)
        {
            ClearScannedDevices();
            if (!IsScanning)
            {
                await StartScanAsync(ct);
            }
        }

        public void ClearScannedDevices()
        {
            lock (_sync)
            {
                _scannedMap.Clear();
                _nextSeenOrder = 0;
            }

            ScanListChanged?.Invoke();
        }

        public BleScannedDeviceItem? GetScannedDeviceByAddress(ulong address)
        {
            lock (_sync)
            {
                return _scannedMap.TryGetValue(address, out var item) ? CloneScannedItem(item) : null;
            }
        }

        public IReadOnlyList<BleScannedDeviceItem> GetScannedDevicesSnapshot()
        {
            lock (_sync)
            {
                return _scannedMap.Values.Select(CloneScannedItem).ToList();
            }
        }

        public async Task<bool> ConnectAsync(ulong address, string? knownName = null, CancellationToken ct = default)
        {
            ClearError();
            var adapter = await RefreshAdapterAsync(ct);
            if (!adapter.IsReady)
            {
                SetError(adapter.Message);
                return false;
            }

            if (IsScanning)
            {
                await StopScanAsync(ct);
            }

            var addrText = BleChunkHelper.FormatMacAddress(address);
            var label = string.IsNullOrWhiteSpace(knownName) ? addrText : $"{knownName} ({addrText})";
            AppendSystemLog($"正在连接 {label}…");

            try
            {
                var info = await _backend.ConnectAsync(address, new BleConnectOptions(), ct);
                lock (_sync)
                {
                    _connectedDevice = info;
                    _connectionState = BleConnectionState.Connected;
                    _notifyingChars.Clear();
                    _lastCharValues.Clear();
                    _lastCharValueTimes.Clear();
                    _rxBytes = 0;
                    _txBytes = 0;
                    _rxPackets = 0;
                    _txPackets = 0;
                    _lastDataPacketTimestampMs = 0;
                }

                var charCount = info.Services.Sum(s => s.Characteristics.Count);
                AppendSystemLog($"已连接 {info.Name}（{info.AddressText}），MTU={info.Mtu}（单包 {info.MaxWritePayloadLength} B），发现 {info.Services.Count} 个服务 / {charCount} 个特征。");
                NotifyStateChanged();
                return true;
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "连接 BLE 设备失败: {Address}", addrText);
                lock (_sync)
                {
                    _connectionState = BleConnectionState.Disconnected;
                    _connectedDevice = null;
                }

                SetError($"连接失败：{ex.Message}");
                AppendSystemLog($"连接 {label} 失败：{ex.Message}");
                return false;
            }
        }

        public async Task RefreshGattAsync(CancellationToken ct = default)
        {
            ClearError();
            if (!IsConnected)
            {
                return;
            }

            try
            {
                var services = await _backend.RefreshGattAsync(ct);
                lock (_sync)
                {
                    if (_connectedDevice is not null)
                    {
                        _connectedDevice = _connectedDevice with { Services = services };
                    }
                    _notifyingChars.Clear();
                }

                var charCount = services.Sum(s => s.Characteristics.Count);
                AppendSystemLog($"已无缓存刷新 GATT：{services.Count} 个服务 / {charCount} 个特征（旧订阅已重置）。");
                NotifyStateChanged();
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "刷新 GATT 失败");
                SetError($"刷新 GATT 失败：{ex.Message}");
            }
        }

        public async Task DisconnectAsync(CancellationToken ct = default)
        {
            ClearError();
            var prevName = ConnectedDevice?.Name;
            try
            {
                await _backend.DisconnectAsync(ct);
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "断开 BLE 连接时出现异常");
                SetError($"断开异常：{ex.Message}");
            }
            finally
            {
                lock (_sync)
                {
                    _connectedDevice = null;
                    _connectionState = BleConnectionState.Disconnected;
                    _notifyingChars.Clear();
                    _lastCharValues.Clear();
                    _lastCharValueTimes.Clear();
                }

                if (!string.IsNullOrWhiteSpace(prevName))
                {
                    AppendSystemLog($"已断开 {prevName}。");
                }

                NotifyStateChanged();
            }
        }

        public async Task<byte[]?> ReadCharacteristicAsync(BleCharacteristicInfo characteristic, CancellationToken ct = default)
        {
            ClearError();
            try
            {
                var data = await _backend.ReadCharacteristicAsync(characteristic.ServiceUuid, characteristic.Uuid, ct);
                var now = DateTimeOffset.Now;
                lock (_sync)
                {
                    var key = (characteristic.ServiceUuid, characteristic.Uuid);
                    _lastCharValues[key] = data;
                    _lastCharValueTimes[key] = now;
                    _rxBytes += data.Length;
                    _rxPackets++;
                }

                PublishToBus(characteristic.ServiceUuid, characteristic.Uuid, PacketDirection.Rx, data, now.ToUnixTimeMilliseconds(), isIndication: false, operation: "ReadRsp");
                AppendDataLog(BleLogDirection.Read, "READ", characteristic.ServiceUuid, characteristic.Uuid, characteristic.AttributeHandle, data);
                NotifyStateChanged();
                return data;
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "读取特征 {Uuid} 失败", characteristic.ShortUuid);
                SetError($"读取 {characteristic.ShortUuid} 失败：{ex.Message}");
                AppendSystemLog($"读取 {GetCharacteristicBadgeLabel(characteristic.Uuid)} 失败：{ex.Message}");
                return null;
            }
        }

        public async Task<bool> ToggleNotifyAsync(BleCharacteristicInfo characteristic, CancellationToken ct = default)
        {
            ClearError();
            var key = (characteristic.ServiceUuid, characteristic.Uuid);
            var currentlyOn = IsNotifying(characteristic.ServiceUuid, characteristic.Uuid);
            var target = !currentlyOn;

            try
            {
                await _backend.SetNotifyAsync(characteristic.ServiceUuid, characteristic.Uuid, target, ct);
                lock (_sync)
                {
                    if (target)
                    {
                        _notifyingChars.Add(key);
                    }
                    else
                    {
                        _notifyingChars.Remove(key);
                    }
                }

                var modeText = characteristic.CanNotify ? "Notify" : "Indicate";
                AppendSystemLog($"{(target ? "已开启" : "已关闭")} {GetCharacteristicBadgeLabel(characteristic.Uuid)} 的 {modeText} 订阅。");
                NotifyStateChanged();
                return target;
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "切换特征 {Uuid} Notify 失败", characteristic.ShortUuid);
                SetError($"订阅操作失败（{characteristic.ShortUuid}）：{ex.Message}");
                AppendSystemLog($"切换 {GetCharacteristicBadgeLabel(characteristic.Uuid)} 订阅失败：{ex.Message}");
                return currentlyOn;
            }
        }

        public async Task<bool> WriteCharacteristicAsync(
            BleCharacteristicInfo characteristic,
            byte[] payload,
            BleWriteMode mode,
            bool autoChunkByMtu,
            CancellationToken ct = default)
        {
            ClearError();
            if (payload.Length == 0)
            {
                SetError("发送内容不能为空。");
                return false;
            }

            var mtu = ConnectedDevice?.Mtu ?? BleChunkHelper.DefaultAttMtu;
            var chunks = autoChunkByMtu
                ? BleChunkHelper.SplitPayloadByMtu(payload, mtu)
                : [new ReadOnlyMemory<byte>(payload)];

            var effectiveOp = mode switch
            {
                BleWriteMode.WithResponse => "W-REQ",
                BleWriteMode.WithoutResponse => "W-CMD",
                _ => characteristic.CanWriteWithoutResponse ? "W-CMD" : "W-REQ"
            };

            var sentChunks = new List<byte[]>(chunks.Count);
            try
            {
                foreach (var chunk in chunks)
                {
                    await _backend.WriteCharacteristicAsync(characteristic.ServiceUuid, characteristic.Uuid, chunk, mode, ct);
                    var bytes = chunk.ToArray();
                    sentChunks.Add(bytes);
                    var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    lock (_sync)
                    {
                        _txBytes += bytes.Length;
                        _txPackets++;
                    }

                    PublishToBus(characteristic.ServiceUuid, characteristic.Uuid, PacketDirection.Tx, bytes, nowMs, isIndication: false, operation: effectiveOp);
                }

                // 在日志中展示完整逻辑包，若触发 MTU 自动分包则把底层子包附在 SubChunks 中供展开对照。
                AppendDataLog(
                    BleLogDirection.Tx,
                    effectiveOp,
                    characteristic.ServiceUuid,
                    characteristic.Uuid,
                    characteristic.AttributeHandle,
                    payload.ToArray(),
                    subChunks: sentChunks.Count > 1 ? sentChunks : null);

                NotifyStateChanged();
                return true;
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "写入特征 {Uuid} 失败", characteristic.ShortUuid);
                SetError($"写入 {characteristic.ShortUuid} 失败：{ex.Message}");
                AppendSystemLog($"写入 {GetCharacteristicBadgeLabel(characteristic.Uuid)} 失败：{ex.Message}");
                return false;
            }
        }

        public bool IsNotifying(Guid serviceUuid, Guid charUuid)
        {
            lock (_sync)
            {
                return _notifyingChars.Contains((serviceUuid, charUuid));
            }
        }

        public (byte[]? Data, DateTimeOffset? UpdatedAt) GetLastCharacteristicValue(Guid serviceUuid, Guid charUuid)
        {
            lock (_sync)
            {
                var key = (serviceUuid, charUuid);
                _lastCharValues.TryGetValue(key, out var data);
                var hasTime = _lastCharValueTimes.TryGetValue(key, out var dt);
                return (data, hasTime ? dt : null);
            }
        }

        public string GetCharacteristicAlias(Guid charUuid)
        {
            lock (_sync)
            {
                return _charAliases.TryGetValue(charUuid, out var alias) ? alias : string.Empty;
            }
        }

        public void SetCharacteristicAlias(Guid charUuid, string? alias)
        {
            var trimmed = alias?.Trim() ?? string.Empty;
            lock (_sync)
            {
                if (string.IsNullOrEmpty(trimmed))
                {
                    _charAliases.Remove(charUuid);
                }
                else
                {
                    _charAliases[charUuid] = trimmed;
                }
            }

            NotifyStateChanged();
        }

        public string GetCharacteristicBadgeLabel(Guid charUuid)
        {
            lock (_sync)
            {
                var shortUuid = BleUuidCatalog.FormatShortUuid(charUuid);
                if (_charAliases.TryGetValue(charUuid, out var alias) && !string.IsNullOrWhiteSpace(alias))
                {
                    return $"{alias} ({shortUuid})";
                }

                return shortUuid;
            }
        }

        public IReadOnlyList<BleLogEntry> GetLogsSnapshot()
        {
            lock (_sync)
            {
                return _logs.ToList();
            }
        }

        public void ClearLogs()
        {
            lock (_sync)
            {
                _logs.Clear();
                _lastDataPacketTimestampMs = 0;
            }

            LogChanged?.Invoke();
        }

        public void ClearError()
        {
            var changed = false;
            lock (_sync)
            {
                if (_lastError is not null)
                {
                    _lastError = null;
                    changed = true;
                }
            }

            if (changed)
            {
                NotifyStateChanged();
            }
        }

        private void SetError(string message)
        {
            lock (_sync)
            {
                _lastError = message;
            }

            NotifyStateChanged();
        }

        private void SweepStaleDevices(object? _)
        {
            var removedAny = false;
            var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            lock (_sync)
            {
                if (!_isScanning || _scannedMap.Count == 0)
                {
                    return;
                }

                List<ulong>? staleKeys = null;
                foreach (var (addr, item) in _scannedMap)
                {
                    if (nowMs - item.LastSeenMs > StaleDeviceTimeoutMs)
                    {
                        staleKeys ??= [];
                        staleKeys.Add(addr);
                    }
                }

                if (staleKeys is not null)
                {
                    foreach (var key in staleKeys)
                    {
                        _scannedMap.Remove(key);
                    }
                    removedAny = true;
                }
            }

            if (removedAny)
            {
                ScanListChanged?.Invoke();
            }
        }

        private void HandleAdapterStateChanged(BleAdapterInfo info)
        {
            lock (_sync)
            {
                _adapterInfo = info;
                if (!info.IsReady)
                {
                    _isScanning = false;
                    _staleSweepTimer?.Dispose();
                    _staleSweepTimer = null;
                }
            }

            AppendSystemLog($"蓝牙适配器状态变更：{info.Message}");
            NotifyStateChanged();
        }

        private void HandleAdvertisementReceived(BleAdvertisement adv)
        {
            lock (_sync)
            {
                if (!_scannedMap.TryGetValue(adv.Address, out var item))
                {
                    item = new BleScannedDeviceItem
                    {
                        FirstSeenOrder = ++_nextSeenOrder,
                        Address = adv.Address,
                        AddressText = adv.AddressText,
                        AddressType = adv.AddressType,
                        LastAdvPacketType = adv.IsScanResponse ? BleAdvPacketType.ScanResponse : adv.PacketType,
                        Name = adv.Name,
                        Rssi = adv.Rssi,
                        IsConnectable = adv.IsConnectable,
                        LastSeenMs = adv.TimestampMs,
                        LastMainAdvMs = adv.IsScanResponse ? 0 : adv.TimestampMs,
                        PacketCount = 1,
                        TxPowerLevel = adv.TxPowerLevel
                    };
                    item.ServiceUuids.AddRange(adv.ServiceUuids);
                    item.ManufacturerData.AddRange(adv.ManufacturerData);
                    if (adv.DataSections is { Count: > 0 })
                    {
                        if (adv.IsScanResponse)
                        {
                            item.ScanRspSections.AddRange(adv.DataSections);
                        }
                        else
                        {
                            item.AdvSections.AddRange(adv.DataSections);
                        }
                    }

                    _scannedMap[adv.Address] = item;
                }
                else
                {
                    if (!string.IsNullOrWhiteSpace(adv.Name))
                    {
                        item.Name = adv.Name;
                    }

                    if (adv.AddressType != BleAddressType.Unspecified)
                    {
                        item.AddressType = adv.AddressType;
                    }

                    if (!adv.IsScanResponse)
                    {
                        if (adv.PacketType != BleAdvPacketType.Unknown)
                        {
                            item.LastAdvPacketType = adv.PacketType;
                        }

                        if (item.LastMainAdvMs > 0)
                        {
                            var delta = adv.TimestampMs - item.LastMainAdvMs;
                            if (delta is >= 15 and <= 15_000)
                            {
                                item.EstimatedAdvIntervalMs = item.EstimatedAdvIntervalMs.HasValue
                                    ? item.EstimatedAdvIntervalMs.Value * 0.7 + delta * 0.3
                                    : delta;
                            }
                        }

                        item.LastMainAdvMs = adv.TimestampMs;
                    }
                    else if (item.LastAdvPacketType == BleAdvPacketType.Unknown)
                    {
                        item.LastAdvPacketType = BleAdvPacketType.ScanResponse;
                    }

                    item.Rssi = adv.Rssi;
                    item.IsConnectable |= adv.IsConnectable;
                    item.LastSeenMs = adv.TimestampMs;
                    item.PacketCount++;
                    if (adv.TxPowerLevel.HasValue)
                    {
                        item.TxPowerLevel = adv.TxPowerLevel;
                    }

                    foreach (var uuid in adv.ServiceUuids)
                    {
                        if (!item.ServiceUuids.Contains(uuid))
                        {
                            item.ServiceUuids.Add(uuid);
                        }
                    }

                    if (adv.ManufacturerData.Count > 0)
                    {
                        foreach (var m in adv.ManufacturerData)
                        {
                            var idx = item.ManufacturerData.FindIndex(x => x.CompanyId == m.CompanyId);
                            if (idx >= 0)
                            {
                                item.ManufacturerData[idx] = m;
                            }
                            else
                            {
                                item.ManufacturerData.Add(m);
                            }
                        }
                    }

                    if (adv.DataSections is { Count: > 0 })
                    {
                        if (adv.IsScanResponse)
                        {
                            item.ScanRspSections.Clear();
                            item.ScanRspSections.AddRange(adv.DataSections);
                        }
                        else
                        {
                            item.AdvSections.Clear();
                            item.AdvSections.AddRange(adv.DataSections);
                        }
                    }
                }

                var nowTick = Environment.TickCount64;
                if (nowTick - _lastScanNotifyTick >= ScanNotifyThrottleMs)
                {
                    _lastScanNotifyTick = nowTick;
                    _scanDirty = false;
                }
                else
                {
                    _scanDirty = true;
                    _scanFlushTimer ??= new Timer(FlushThrottledScan, null, ScanNotifyThrottleMs, Timeout.Infinite);
                    return;
                }
            }

            ScanListChanged?.Invoke();
        }

        private void FlushThrottledScan(object? _)
        {
            var shouldNotify = false;
            lock (_sync)
            {
                _scanFlushTimer?.Dispose();
                _scanFlushTimer = null;
                if (_scanDirty)
                {
                    _scanDirty = false;
                    _lastScanNotifyTick = Environment.TickCount64;
                    shouldNotify = true;
                }
            }

            if (shouldNotify)
            {
                ScanListChanged?.Invoke();
            }
        }

        private void HandleConnectionStateChanged(BleConnectionState state, string? reason)
        {
            lock (_sync)
            {
                _connectionState = state;
                if (state == BleConnectionState.Disconnected)
                {
                    _connectedDevice = null;
                    _notifyingChars.Clear();
                }
            }

            if (!string.IsNullOrWhiteSpace(reason))
            {
                AppendSystemLog(reason);
            }

            NotifyStateChanged();
        }

        private void HandleMtuChanged(int newMtu)
        {
            lock (_sync)
            {
                if (_connectedDevice is not null)
                {
                    _connectedDevice = _connectedDevice with
                    {
                        Mtu = newMtu,
                        MaxWritePayloadLength = BleChunkHelper.GetMaxWritePayloadLength(newMtu)
                    };
                }
            }

            AppendSystemLog($"协商 MTU 更新为 {newMtu}（单包写入上限 {BleChunkHelper.GetMaxWritePayloadLength(newMtu)} B）。");
            NotifyStateChanged();
        }

        private void HandleValueNotified(BleValueNotification notification)
        {
            var now = DateTimeOffset.FromUnixTimeMilliseconds(notification.TimestampMs).ToLocalTime();
            ushort handle = 0;
            lock (_sync)
            {
                var key = (notification.ServiceUuid, notification.CharacteristicUuid);
                _lastCharValues[key] = notification.Data;
                _lastCharValueTimes[key] = now;
                _rxBytes += notification.Data.Length;
                _rxPackets++;
                handle = LookupHandleLocked(notification.ServiceUuid, notification.CharacteristicUuid);
            }

            var op = notification.IsIndication ? "IND" : "NTF";
            PublishToBus(notification.ServiceUuid, notification.CharacteristicUuid, PacketDirection.Rx, notification.Data, notification.TimestampMs, notification.IsIndication, op);
            AppendDataLog(BleLogDirection.Rx, op, notification.ServiceUuid, notification.CharacteristicUuid, handle, notification.Data);
            NotifyStateChanged();
        }

        private ushort LookupHandleLocked(Guid serviceUuid, Guid charUuid)
        {
            if (_connectedDevice is null)
            {
                return 0;
            }

            foreach (var svc in _connectedDevice.Services)
            {
                if (svc.Uuid != serviceUuid) continue;
                foreach (var ch in svc.Characteristics)
                {
                    if (ch.Uuid == charUuid)
                    {
                        return ch.AttributeHandle;
                    }
                }
            }

            return 0;
        }

        private void PublishToBus(
            Guid serviceUuid,
            Guid charUuid,
            PacketDirection direction,
            byte[] data,
            long timestampMs,
            bool isIndication,
            string operation)
        {
            if (data.Length == 0)
            {
                return;
            }

            var mac = ConnectedDevice?.AddressText ?? "UNKNOWN";
            var shortUuid = BleUuidCatalog.FormatShortUuid(charUuid);
            var channelId = $"ble:{mac}:{shortUuid}";
            var seq = Interlocked.Increment(ref _busSeqNo);
            var vt = _dataBus.PublishAsync(new RawDataPacket(
                channelId,
                ChannelKind.Ble,
                direction,
                timestampMs,
                seq,
                data,
                new BlePacketMeta(serviceUuid, charUuid, isIndication, operation)));
            if (!vt.IsCompletedSuccessfully)
            {
                _ = vt.AsTask().ContinueWith(
                    t => Log.Debug(t.Exception, "向 RawDataBus 广播 BLE 数据包失败"),
                    TaskContinuationOptions.OnlyOnFaulted);
            }
        }

        private void AppendDataLog(
            BleLogDirection direction,
            string operation,
            Guid serviceUuid,
            Guid charUuid,
            ushort attributeHandle,
            byte[] data,
            IReadOnlyList<byte[]>? subChunks = null)
        {
            var now = DateTimeOffset.Now;
            var nowMs = now.ToUnixTimeMilliseconds();

            lock (_sync)
            {
                if (!_charColorIndex.TryGetValue(charUuid, out var colorIdx))
                {
                    colorIdx = _nextColorSlot++ % 6;
                    _charColorIndex[charUuid] = colorIdx;
                }

                var shortUuid = BleUuidCatalog.FormatShortUuid(charUuid);
                var label = _charAliases.TryGetValue(charUuid, out var alias) && !string.IsNullOrWhiteSpace(alias)
                    ? $"{alias} ({shortUuid})"
                    : shortUuid;

                var deltaMs = _lastDataPacketTimestampMs > 0 ? Math.Max(0, nowMs - _lastDataPacketTimestampMs) : 0;
                _lastDataPacketTimestampMs = nowMs;

                var entry = new BleLogEntry(
                    ++_nextLogId,
                    now,
                    direction,
                    operation,
                    serviceUuid,
                    charUuid,
                    attributeHandle,
                    label,
                    colorIdx,
                    deltaMs,
                    data,
                    subChunks);

                _logs.Add(entry);
                if (_logs.Count > MaxLogEntries)
                {
                    _logs.RemoveRange(0, _logs.Count - MaxLogEntries);
                }
            }

            LogChanged?.Invoke();
        }

        private void AppendSystemLog(string message)
        {
            lock (_sync)
            {
                _logs.Add(new BleLogEntry(
                    ++_nextLogId,
                    DateTimeOffset.Now,
                    BleLogDirection.Sys,
                    "SYS",
                    null,
                    null,
                    0,
                    "SYS",
                    0,
                    0,
                    [],
                    null,
                    message));

                if (_logs.Count > MaxLogEntries)
                {
                    _logs.RemoveRange(0, _logs.Count - MaxLogEntries);
                }
            }

            LogChanged?.Invoke();
        }

        private static BleScannedDeviceItem CloneScannedItem(BleScannedDeviceItem item)
        {
            var copy = new BleScannedDeviceItem
            {
                FirstSeenOrder = item.FirstSeenOrder,
                Address = item.Address,
                AddressText = item.AddressText,
                AddressType = item.AddressType,
                LastAdvPacketType = item.LastAdvPacketType,
                Name = item.Name,
                Rssi = item.Rssi,
                IsConnectable = item.IsConnectable,
                LastSeenMs = item.LastSeenMs,
                LastMainAdvMs = item.LastMainAdvMs,
                EstimatedAdvIntervalMs = item.EstimatedAdvIntervalMs,
                PacketCount = item.PacketCount,
                TxPowerLevel = item.TxPowerLevel
            };
            copy.ServiceUuids.AddRange(item.ServiceUuids);
            copy.ManufacturerData.AddRange(item.ManufacturerData);
            copy.AdvSections.AddRange(item.AdvSections);
            copy.ScanRspSections.AddRange(item.ScanRspSections);
            return copy;
        }

        private void NotifyStateChanged() => StateChanged?.Invoke();

        public async ValueTask DisposeAsync()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _scanFlushTimer?.Dispose();
            _staleSweepTimer?.Dispose();
            _backend.AdapterStateChanged -= HandleAdapterStateChanged;
            _backend.AdvertisementReceived -= HandleAdvertisementReceived;
            _backend.ConnectionStateChanged -= HandleConnectionStateChanged;
            _backend.MtuChanged -= HandleMtuChanged;
            _backend.ValueNotified -= HandleValueNotified;

            await _backend.DisposeAsync();
            await _dataBus.DisposeAsync();
        }
    }
}
