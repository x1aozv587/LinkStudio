using System.Runtime.InteropServices.WindowsRuntime;
using LinkStudio.Core.Ble;
using Serilog;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Advertisement;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Devices.Radios;
using Windows.Storage.Streams;

namespace LinkStudio.Desktop.Win.Ble
{
    /// <summary>
    /// Windows 原生 WinRT BLE 后端实现（零第三方驱动依赖，支持 Win10 2004+ / Win11）。
    /// 内置 5 条关键稳定性保障：Uncached GATT 发现、强持有 GattSession 与特征对象防 GC、
    /// 断连带超时彻底释放句柄防 20s 锁死、实时 MaxPduSize MTU 监听与系统蓝牙开关变化感知。
    /// </summary>
    internal sealed class WinRtBleBackend : IBleBackend
    {
        private readonly SemaphoreSlim _lifecycleLock = new(1, 1);
        private readonly object _sync = new();

        private Radio? _bluetoothRadio;
        private BluetoothLEAdvertisementWatcher? _watcher;

        // 强持有设备、GattSession、所有服务与特征，防止 GC 回收导致 Notify 中断。
        private BluetoothLEDevice? _device;
        private GattSession? _gattSession;
        private readonly List<GattDeviceService> _services = [];
        private readonly Dictionary<(Guid ServiceUuid, Guid CharUuid), GattCharacteristic> _characteristics = [];
        private readonly Dictionary<(Guid ServiceUuid, Guid CharUuid), Windows.Foundation.TypedEventHandler<GattCharacteristic, GattValueChangedEventArgs>> _notifyHandlers = [];

        private BleConnectionState _connectionState = BleConnectionState.Disconnected;
        private BleConnectedDeviceInfo? _connectedDevice;
        private bool _isScanning;
        private bool _disposed;

        public string BackendName => "Windows WinRT BLE";

        public bool IsScanning
        {
            get { lock (_sync) { return _isScanning; } }
        }

        public BleConnectionState ConnectionState
        {
            get { lock (_sync) { return _connectionState; } }
        }

        public BleConnectedDeviceInfo? ConnectedDevice
        {
            get { lock (_sync) { return _connectedDevice; } }
        }

        public event Action<BleAdapterInfo>? AdapterStateChanged;

        public event Action<BleAdvertisement>? AdvertisementReceived;

        public event Action<BleConnectionState, string?>? ConnectionStateChanged;

        public event Action<int>? MtuChanged;

        public event Action<BleValueNotification>? ValueNotified;

        public async Task<BleAdapterInfo> GetAdapterInfoAsync(CancellationToken ct = default)
        {
            BluetoothAdapter? adapter;
            try
            {
                adapter = await BluetoothAdapter.GetDefaultAsync().AsTask(ct);
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "查询 Windows 默认蓝牙适配器失败");
                return new BleAdapterInfo(
                    BleAdapterStatus.NoHardware,
                    "未检测到蓝牙适配器",
                    null,
                    SupportsLowEnergy: false,
                    SupportsExtendedAdvertising: false,
                    $"无法访问本机蓝牙适配器：{ex.Message}");
            }

            if (adapter is null)
            {
                DetachRadioMonitor();
                return new BleAdapterInfo(
                    BleAdapterStatus.NoHardware,
                    "未检测到蓝牙适配器",
                    null,
                    SupportsLowEnergy: false,
                    SupportsExtendedAdvertising: false,
                    "未检测到可用的本机蓝牙硬件；请确认电脑带蓝牙模块或已插入标准 USB 蓝牙适配器。");
            }

            var mac = BleChunkHelper.FormatMacAddress(adapter.BluetoothAddress);
            if (!adapter.IsLowEnergySupported)
            {
                DetachRadioMonitor();
                return new BleAdapterInfo(
                    BleAdapterStatus.LowEnergyUnsupported,
                    "经典蓝牙适配器（不支持 BLE）",
                    mac,
                    SupportsLowEnergy: false,
                    SupportsExtendedAdvertising: false,
                    "当前蓝牙适配器不支持低功耗蓝牙（BLE 4.0+），无法使用 BLE 调试功能。");
            }

            Radio? radio = null;
            try
            {
                radio = await adapter.GetRadioAsync().AsTask(ct);
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "获取蓝牙 Radio 状态失败");
            }

            AttachRadioMonitor(radio);
            var radioName = string.IsNullOrWhiteSpace(radio?.Name) ? "本机系统蓝牙" : radio.Name;

            if (radio is not null && radio.State != RadioState.On)
            {
                return new BleAdapterInfo(
                    BleAdapterStatus.PoweredOff,
                    radioName,
                    mac,
                    SupportsLowEnergy: true,
                    SupportsExtendedAdvertising: adapter.IsExtendedAdvertisingSupported,
                    "本机系统蓝牙开关已关闭；请在 Windows 系统设置中打开蓝牙后点击「重新检测」。");
            }

            return new BleAdapterInfo(
                BleAdapterStatus.Ready,
                radioName,
                mac,
                SupportsLowEnergy: true,
                SupportsExtendedAdvertising: adapter.IsExtendedAdvertisingSupported,
                $"本机蓝牙已就绪（{radioName} · {mac}）");
        }

        public async Task StartScanAsync(CancellationToken ct = default)
        {
            var info = await GetAdapterInfoAsync(ct);
            if (!info.IsReady)
            {
                throw new InvalidOperationException(info.Message);
            }

            await _lifecycleLock.WaitAsync(ct);
            try
            {
                StopWatcherCore();

                var watcher = new BluetoothLEAdvertisementWatcher
                {
                    ScanningMode = BluetoothLEScanningMode.Active
                };
                watcher.Received += HandleWatcherReceived;
                watcher.Stopped += HandleWatcherStopped;
                watcher.Start();

                _watcher = watcher;
                lock (_sync)
                {
                    _isScanning = true;
                }

                Log.Information("BLE 扫描已启动（WinRT Active Scanning）");
            }
            finally
            {
                _lifecycleLock.Release();
            }
        }

        public async Task StopScanAsync(CancellationToken ct = default)
        {
            await _lifecycleLock.WaitAsync(ct);
            try
            {
                StopWatcherCore();
            }
            finally
            {
                _lifecycleLock.Release();
            }
        }

        public async Task<BleConnectedDeviceInfo> ConnectAsync(
            ulong address,
            BleConnectOptions? options = null,
            CancellationToken ct = default)
        {
            options ??= new BleConnectOptions();
            var adapter = await GetAdapterInfoAsync(ct);
            if (!adapter.IsReady)
            {
                throw new InvalidOperationException(adapter.Message);
            }

            await _lifecycleLock.WaitAsync(ct);
            try
            {
                await DisconnectCoreAsync("准备切换连接，释放旧 BLE 会话");
                SetConnectionState(BleConnectionState.Connecting, null);

                using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                connectCts.CancelAfter(Math.Clamp(options.ConnectTimeoutMs, 3_000, 30_000));

                var macText = BleChunkHelper.FormatMacAddress(address);
                Log.Information("开始连接 BLE 设备: {Mac}", macText);

                BluetoothLEDevice? device;
                try
                {
                    device = await BluetoothLEDevice.FromBluetoothAddressAsync(address).AsTask(connectCts.Token);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    SetConnectionState(BleConnectionState.Disconnected, null);
                    throw new TimeoutException($"连接设备 {macText} 超时，请确认设备正在广播且未被手机占用。");
                }

                if (device is null)
                {
                    SetConnectionState(BleConnectionState.Disconnected, null);
                    throw new InvalidOperationException($"系统未能创建 BLE 设备会话（{macText}），请确认设备处于可连接广播状态。");
                }

                GattSession? session = null;
                try
                {
                    session = await GattSession.FromDeviceIdAsync(device.BluetoothDeviceId).AsTask(connectCts.Token);
                    if (session is not null)
                    {
                        session.MaintainConnection = true;
                        session.MaxPduSizeChanged += HandleMaxPduSizeChanged;
                    }

                    device.ConnectionStatusChanged += HandleDeviceConnectionStatusChanged;
                    _device = device;
                    _gattSession = session;

                    // 强制 Uncached 发现 GATT，此调用也会触发 WinRT 真正建立物理 BLE 连接。
                    IReadOnlyList<BleServiceInfo> discoveredServices = options.AutoDiscoverGatt
                        ? await DiscoverGattCoreAsync(device, connectCts.Token)
                        : [];

                    var mtu = session?.MaxPduSize is > 0 ? (int)session.MaxPduSize : BleChunkHelper.DefaultAttMtu;
                    var isPaired = device.DeviceInformation?.Pairing?.IsPaired ?? false;
                    var displayName = string.IsNullOrWhiteSpace(device.Name) ? macText : device.Name;

                    var snapshot = new BleConnectedDeviceInfo(
                        address,
                        macText,
                        displayName,
                        isPaired,
                        mtu,
                        BleChunkHelper.GetMaxWritePayloadLength(mtu),
                        DateTimeOffset.Now,
                        discoveredServices);

                    lock (_sync)
                    {
                        _connectedDevice = snapshot;
                        _connectionState = BleConnectionState.Connected;
                    }

                    Log.Information(
                        "BLE 设备连接成功 | Name={Name} | Mac={Mac} | MTU={Mtu} | Services={Services}",
                        displayName,
                        macText,
                        mtu,
                        discoveredServices.Count);

                    ConnectionStateChanged?.Invoke(BleConnectionState.Connected, null);
                    return snapshot;
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    await DisconnectCoreAsync(null);
                    throw new TimeoutException($"连接或发现 {macText} 的 GATT 服务超时，请重试。");
                }
                catch
                {
                    await DisconnectCoreAsync(null);
                    throw;
                }
            }
            finally
            {
                _lifecycleLock.Release();
            }
        }

        public async Task<IReadOnlyList<BleServiceInfo>> RefreshGattAsync(CancellationToken ct = default)
        {
            await _lifecycleLock.WaitAsync(ct);
            try
            {
                if (_device is null)
                {
                    throw new InvalidOperationException("当前未连接任何 BLE 设备。");
                }

                await ReleaseGattHandlesOnlyAsync();
                var services = await DiscoverGattCoreAsync(_device, ct);
                lock (_sync)
                {
                    if (_connectedDevice is not null)
                    {
                        _connectedDevice = _connectedDevice with { Services = services };
                    }
                }

                return services;
            }
            finally
            {
                _lifecycleLock.Release();
            }
        }

        public async Task DisconnectAsync(CancellationToken ct = default)
        {
            await _lifecycleLock.WaitAsync(ct);
            try
            {
                await DisconnectCoreAsync(null);
            }
            finally
            {
                _lifecycleLock.Release();
            }
        }

        public async Task<byte[]> ReadCharacteristicAsync(Guid serviceUuid, Guid charUuid, CancellationToken ct = default)
        {
            GattCharacteristic characteristic;
            lock (_sync)
            {
                if (!_characteristics.TryGetValue((serviceUuid, charUuid), out characteristic!))
                {
                    throw new InvalidOperationException("未找到指定的 GATT 特征，请尝试点击「刷新 GATT」。");
                }
            }

            var result = await characteristic.ReadValueAsync(BluetoothCacheMode.Uncached).AsTask(ct);
            EnsureGattSuccess(result.Status, result.ProtocolError, "读取特征");
            return result.Value is null || result.Value.Length == 0
                ? []
                : result.Value.ToArray();
        }

        public async Task WriteCharacteristicAsync(
            Guid serviceUuid,
            Guid charUuid,
            ReadOnlyMemory<byte> payload,
            BleWriteMode mode = BleWriteMode.Auto,
            CancellationToken ct = default)
        {
            GattCharacteristic characteristic;
            lock (_sync)
            {
                if (!_characteristics.TryGetValue((serviceUuid, charUuid), out characteristic!))
                {
                    throw new InvalidOperationException("未找到指定的 GATT 特征，请尝试点击「刷新 GATT」。");
                }
            }

            var props = characteristic.CharacteristicProperties;
            var writeOption = ResolveWriteOption(props, mode);
            var buffer = payload.ToArray().AsBuffer();
            var result = await characteristic.WriteValueWithResultAsync(buffer, writeOption).AsTask(ct);
            EnsureGattSuccess(result.Status, result.ProtocolError, "写入特征");
        }

        public async Task SetNotifyAsync(Guid serviceUuid, Guid charUuid, bool enable, CancellationToken ct = default)
        {
            await _lifecycleLock.WaitAsync(ct);
            try
            {
                var key = (serviceUuid, charUuid);
                if (!_characteristics.TryGetValue(key, out var characteristic))
                {
                    throw new InvalidOperationException("未找到指定的 GATT 特征，请尝试点击「刷新 GATT」。");
                }

                var props = characteristic.CharacteristicProperties;
                if (enable)
                {
                    var cccd = props.HasFlag(GattCharacteristicProperties.Notify)
                        ? GattClientCharacteristicConfigurationDescriptorValue.Notify
                        : props.HasFlag(GattCharacteristicProperties.Indicate)
                            ? GattClientCharacteristicConfigurationDescriptorValue.Indicate
                            : throw new InvalidOperationException("该特征不支持 Notify 或 Indicate。");

                    if (!_notifyHandlers.ContainsKey(key))
                    {
                        var isIndication = cccd == GattClientCharacteristicConfigurationDescriptorValue.Indicate;
                        Windows.Foundation.TypedEventHandler<GattCharacteristic, GattValueChangedEventArgs> handler =
                            (_, args) => HandleCharacteristicValueChanged(serviceUuid, charUuid, isIndication, args);
                        characteristic.ValueChanged += handler;
                        _notifyHandlers[key] = handler;
                    }

                    var result = await characteristic.WriteClientCharacteristicConfigurationDescriptorWithResultAsync(cccd).AsTask(ct);
                    if (result.Status != GattCommunicationStatus.Success)
                    {
                        if (_notifyHandlers.Remove(key, out var attached))
                        {
                            characteristic.ValueChanged -= attached;
                        }

                        EnsureGattSuccess(result.Status, result.ProtocolError, "开启订阅");
                    }
                }
                else
                {
                    // 先显式写入 CCCD = None (0x0000) 通知远端关闭推送，再解绑 ValueChanged，
                    // 避免 Windows WinRT 在先移除事件监听器时跳过实际的 CCCD 写操作。
                    var result = await characteristic.WriteClientCharacteristicConfigurationDescriptorWithResultAsync(
                        GattClientCharacteristicConfigurationDescriptorValue.None).AsTask(ct);
                    EnsureGattSuccess(result.Status, result.ProtocolError, "关闭订阅");

                    if (_notifyHandlers.Remove(key, out var attached))
                    {
                        characteristic.ValueChanged -= attached;
                    }
                }
            }
            finally
            {
                _lifecycleLock.Release();
            }
        }

        public Task<bool> PairAsync(ulong address, BleConnectOptions options, CancellationToken ct = default)
        {
            // 架构预留：未来启用 PIN / 加密配对时在此接入 DeviceInformationCustomPairing。
            throw new NotSupportedException("当前版本暂未启用 PIN 码与加密配对流程（接口已预留）。");
        }

        private async Task<IReadOnlyList<BleServiceInfo>> DiscoverGattCoreAsync(BluetoothLEDevice device, CancellationToken ct)
        {
            var servicesResult = await device.GetGattServicesAsync(BluetoothCacheMode.Uncached).AsTask(ct);
            EnsureGattSuccess(servicesResult.Status, servicesResult.ProtocolError, "发现 GATT 服务");

            var list = new List<BleServiceInfo>(servicesResult.Services.Count);
            foreach (var service in servicesResult.Services)
            {
                _services.Add(service);

                var chars = new List<BleCharacteristicInfo>();
                try
                {
                    var charsResult = await service.GetCharacteristicsAsync(BluetoothCacheMode.Uncached).AsTask(ct);
                    if (charsResult.Status == GattCommunicationStatus.Success)
                    {
                        foreach (var ch in charsResult.Characteristics)
                        {
                            var key = (service.Uuid, ch.Uuid);
                            _characteristics[key] = ch;
                            chars.Add(new BleCharacteristicInfo(
                                service.Uuid,
                                ch.Uuid,
                                BleUuidCatalog.FormatShortUuid(ch.Uuid),
                                BleUuidCatalog.GetCharacteristicName(ch.Uuid, ch.UserDescription),
                                MapProperties(ch.CharacteristicProperties),
                                string.IsNullOrWhiteSpace(ch.UserDescription) ? null : ch.UserDescription.Trim(),
                                ch.AttributeHandle));
                        }
                    }
                    else
                    {
                        Log.Warning(
                            "发现服务 {ServiceUuid} 下的特征返回 {Status}",
                            BleUuidCatalog.FormatShortUuid(service.Uuid),
                            charsResult.Status);
                    }
                }
                catch (Exception ex)
                {
                    Log.Warning(ex, "读取服务 {ServiceUuid} 的特征列表异常", BleUuidCatalog.FormatShortUuid(service.Uuid));
                }

                list.Add(new BleServiceInfo(
                    service.Uuid,
                    BleUuidCatalog.FormatShortUuid(service.Uuid),
                    BleUuidCatalog.GetServiceName(service.Uuid),
                    service.AttributeHandle,
                    chars));
            }

            return list;
        }

        private async Task DisconnectCoreAsync(string? reason)
        {
            if (_device is null && _gattSession is null && _services.Count == 0)
            {
                SetConnectionState(BleConnectionState.Disconnected, null);
                return;
            }

            SetConnectionState(BleConnectionState.Disconnecting, null);

            await ReleaseGattHandlesOnlyAsync();

            if (_gattSession is not null)
            {
                try
                {
                    _gattSession.MaxPduSizeChanged -= HandleMaxPduSizeChanged;
                    _gattSession.MaintainConnection = false;
                    _gattSession.Dispose();
                }
                catch (Exception ex)
                {
                    Log.Warning(ex, "释放 GattSession 异常");
                }
                _gattSession = null;
            }

            if (_device is not null)
            {
                try
                {
                    _device.ConnectionStatusChanged -= HandleDeviceConnectionStatusChanged;
                    _device.Dispose();
                }
                catch (Exception ex)
                {
                    Log.Warning(ex, "释放 BluetoothLEDevice 异常");
                }
                _device = null;
            }

            lock (_sync)
            {
                _connectedDevice = null;
                _connectionState = BleConnectionState.Disconnected;
            }

            ConnectionStateChanged?.Invoke(BleConnectionState.Disconnected, reason);
        }

        private async Task ReleaseGattHandlesOnlyAsync()
        {
            // 先带短超时取消全部 Notify 订阅，防止远端已断电时退订无限阻塞。
            foreach (var (key, handler) in _notifyHandlers.ToList())
            {
                if (_characteristics.TryGetValue(key, out var ch))
                {
                    try
                    {
                        ch.ValueChanged -= handler;
                        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(800));
                        await ch.WriteClientCharacteristicConfigurationDescriptorAsync(
                            GattClientCharacteristicConfigurationDescriptorValue.None).AsTask(cts.Token);
                    }
                    catch
                    {
                        // 忽略断开过程中的退订异常，继续释放句柄。
                    }
                }
            }

            _notifyHandlers.Clear();
            _characteristics.Clear();

            foreach (var service in _services)
            {
                try
                {
                    service.Dispose();
                }
                catch
                {
                    // 忽略单个服务释放异常。
                }
            }

            _services.Clear();
        }

        private void StopWatcherCore()
        {
            if (_watcher is not null)
            {
                try
                {
                    _watcher.Received -= HandleWatcherReceived;
                    _watcher.Stopped -= HandleWatcherStopped;
                    if (_watcher.Status is BluetoothLEAdvertisementWatcherStatus.Started or BluetoothLEAdvertisementWatcherStatus.Created)
                    {
                        _watcher.Stop();
                    }
                }
                catch (Exception ex)
                {
                    Log.Warning(ex, "停止 BLE AdvertisementWatcher 异常");
                }

                _watcher = null;
            }

            lock (_sync)
            {
                _isScanning = false;
            }
        }

        private void AttachRadioMonitor(Radio? radio)
        {
            if (ReferenceEquals(_bluetoothRadio, radio))
            {
                return;
            }

            DetachRadioMonitor();
            _bluetoothRadio = radio;
            if (_bluetoothRadio is not null)
            {
                _bluetoothRadio.StateChanged += HandleRadioStateChanged;
            }
        }

        private void DetachRadioMonitor()
        {
            if (_bluetoothRadio is not null)
            {
                try
                {
                    _bluetoothRadio.StateChanged -= HandleRadioStateChanged;
                }
                catch
                {
                    // 忽略清理异常。
                }
                _bluetoothRadio = null;
            }
        }

        private void HandleRadioStateChanged(Radio sender, object args)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    var info = await GetAdapterInfoAsync();
                    if (!info.IsReady)
                    {
                        await StopScanAsync();
                        await DisconnectAsync();
                    }

                    AdapterStateChanged?.Invoke(info);
                }
                catch (Exception ex)
                {
                    Log.Warning(ex, "处理蓝牙开关状态变化异常");
                }
            });
        }

        private void HandleWatcherReceived(BluetoothLEAdvertisementWatcher sender, BluetoothLEAdvertisementReceivedEventArgs args)
        {
            try
            {
                var adv = args.Advertisement;
                var serviceUuids = adv.ServiceUuids is { Count: > 0 }
                    ? adv.ServiceUuids.ToList()
                    : new List<Guid>();

                var manufacturerList = new List<BleManufacturerData>();
                if (adv.ManufacturerData is { Count: > 0 })
                {
                    foreach (var m in adv.ManufacturerData)
                    {
                        var bytes = m.Data is { Length: > 0 } ? m.Data.ToArray() : [];
                        manufacturerList.Add(new BleManufacturerData(
                            m.CompanyId,
                            BleChunkHelper.GetCompanyName(m.CompanyId),
                            bytes));
                    }
                }

                var sections = new List<BleAdvDataSection>();
                if (adv.DataSections is { Count: > 0 })
                {
                    foreach (var sec in adv.DataSections)
                    {
                        var secBytes = sec.Data is { Length: > 0 } ? sec.Data.ToArray() : [];
                        sections.Add(new BleAdvDataSection(sec.DataType, secBytes));
                    }
                }

                var addrType = args.BluetoothAddressType switch
                {
                    BluetoothAddressType.Public => BleAddressType.Public,
                    BluetoothAddressType.Random => BleAddressType.Random,
                    _ => BleAddressType.Unspecified
                };

                var pktType = args.AdvertisementType switch
                {
                    BluetoothLEAdvertisementType.ConnectableUndirected => BleAdvPacketType.ConnectableUndirected,
                    BluetoothLEAdvertisementType.ConnectableDirected => BleAdvPacketType.ConnectableDirected,
                    BluetoothLEAdvertisementType.ScannableUndirected => BleAdvPacketType.ScannableUndirected,
                    BluetoothLEAdvertisementType.NonConnectableUndirected => BleAdvPacketType.NonConnectableUndirected,
                    BluetoothLEAdvertisementType.ScanResponse => BleAdvPacketType.ScanResponse,
                    BluetoothLEAdvertisementType.Extended => BleAdvPacketType.Extended,
                    _ => BleAdvPacketType.Unknown
                };

                sbyte? txPower = args.TransmitPowerLevelInDBm.HasValue
                    ? (sbyte)Math.Clamp(args.TransmitPowerLevelInDBm.Value, sbyte.MinValue, sbyte.MaxValue)
                    : null;

                var item = new BleAdvertisement(
                    args.BluetoothAddress,
                    BleChunkHelper.FormatMacAddress(args.BluetoothAddress),
                    adv.LocalName?.Trim() ?? string.Empty,
                    args.RawSignalStrengthInDBm,
                    args.IsConnectable,
                    args.AdvertisementType == BluetoothLEAdvertisementType.ScanResponse,
                    DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    serviceUuids,
                    manufacturerList,
                    txPower,
                    addrType,
                    pktType,
                    sections);

                AdvertisementReceived?.Invoke(item);
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "解析 BLE 广播包失败");
            }
        }

        private void HandleWatcherStopped(BluetoothLEAdvertisementWatcher sender, BluetoothLEAdvertisementWatcherStoppedEventArgs args)
        {
            lock (_sync)
            {
                _isScanning = false;
            }

            if (args.Error != BluetoothError.Success)
            {
                Log.Warning("BLE 扫描意外停止: {Error}", args.Error);
                _ = Task.Run(async () =>
                {
                    var info = await GetAdapterInfoAsync();
                    AdapterStateChanged?.Invoke(info);
                });
            }
        }

        private void HandleDeviceConnectionStatusChanged(BluetoothLEDevice sender, object args)
        {
            if (sender.ConnectionStatus == BluetoothConnectionStatus.Disconnected)
            {
                Log.Information("检测到 BLE 远端主动断开连接: {Name}", sender.Name);
                _ = Task.Run(async () =>
                {
                    await _lifecycleLock.WaitAsync();
                    try
                    {
                        if (ReferenceEquals(_device, sender))
                        {
                            await DisconnectCoreAsync("设备已断开连接（可能超出距离、掉电或远端主动断链）。");
                        }
                    }
                    finally
                    {
                        _lifecycleLock.Release();
                    }
                });
            }
        }

        private void HandleMaxPduSizeChanged(GattSession sender, object args)
        {
            var mtu = (int)sender.MaxPduSize;
            if (mtu <= 0)
            {
                return;
            }

            lock (_sync)
            {
                if (_connectedDevice is not null)
                {
                    _connectedDevice = _connectedDevice with
                    {
                        Mtu = mtu,
                        MaxWritePayloadLength = BleChunkHelper.GetMaxWritePayloadLength(mtu)
                    };
                }
            }

            MtuChanged?.Invoke(mtu);
        }

        private void HandleCharacteristicValueChanged(
            Guid serviceUuid,
            Guid charUuid,
            bool isIndication,
            GattValueChangedEventArgs args)
        {
            try
            {
                var bytes = args.CharacteristicValue is { Length: > 0 }
                    ? args.CharacteristicValue.ToArray()
                    : [];
                var addr = ConnectedDevice?.Address ?? 0UL;
                ValueNotified?.Invoke(new BleValueNotification(
                    addr,
                    serviceUuid,
                    charUuid,
                    bytes,
                    DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    isIndication));
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "处理特征 {Uuid} Notify 数据异常", BleUuidCatalog.FormatShortUuid(charUuid));
            }
        }

        private void SetConnectionState(BleConnectionState state, string? reason)
        {
            lock (_sync)
            {
                _connectionState = state;
            }

            ConnectionStateChanged?.Invoke(state, reason);
        }

        private static GattWriteOption ResolveWriteOption(GattCharacteristicProperties props, BleWriteMode mode)
        {
            return mode switch
            {
                BleWriteMode.WithResponse when props.HasFlag(GattCharacteristicProperties.Write) =>
                    GattWriteOption.WriteWithResponse,
                BleWriteMode.WithoutResponse when props.HasFlag(GattCharacteristicProperties.WriteWithoutResponse) =>
                    GattWriteOption.WriteWithoutResponse,
                BleWriteMode.WithResponse => throw new InvalidOperationException("该特征不支持 WriteWithResponse 模式。"),
                BleWriteMode.WithoutResponse => throw new InvalidOperationException("该特征不支持 WriteWithoutResponse 模式。"),
                _ when props.HasFlag(GattCharacteristicProperties.WriteWithoutResponse) =>
                    GattWriteOption.WriteWithoutResponse,
                _ when props.HasFlag(GattCharacteristicProperties.Write) =>
                    GattWriteOption.WriteWithResponse,
                _ => throw new InvalidOperationException("该特征不支持写入操作。")
            };
        }

        private static BleCharProperties MapProperties(GattCharacteristicProperties p)
        {
            var result = BleCharProperties.None;
            if (p.HasFlag(GattCharacteristicProperties.Broadcast)) result |= BleCharProperties.Broadcast;
            if (p.HasFlag(GattCharacteristicProperties.Read)) result |= BleCharProperties.Read;
            if (p.HasFlag(GattCharacteristicProperties.WriteWithoutResponse)) result |= BleCharProperties.WriteWithoutResponse;
            if (p.HasFlag(GattCharacteristicProperties.Write)) result |= BleCharProperties.Write;
            if (p.HasFlag(GattCharacteristicProperties.Notify)) result |= BleCharProperties.Notify;
            if (p.HasFlag(GattCharacteristicProperties.Indicate)) result |= BleCharProperties.Indicate;
            if (p.HasFlag(GattCharacteristicProperties.AuthenticatedSignedWrites)) result |= BleCharProperties.AuthenticatedSignedWrites;
            if (p.HasFlag(GattCharacteristicProperties.ExtendedProperties)) result |= BleCharProperties.ExtendedProperties;
            return result;
        }

        private static void EnsureGattSuccess(GattCommunicationStatus status, byte? protocolError, string action)
        {
            if (status == GattCommunicationStatus.Success)
            {
                return;
            }

            var detail = status switch
            {
                GattCommunicationStatus.Unreachable => "设备不可达或已断开连接，请确认距离与供电后重连。",
                GattCommunicationStatus.AccessDenied => "系统拒绝访问该特征（可能需要配对或加密权限；当前一期暂未启用 PIN/加密配对）。",
                GattCommunicationStatus.ProtocolError when protocolError is 0x05 or 0x0F =>
                    $"设备返回 ATT 权限错误 0x{protocolError:X2}（该特征需要认证或加密；当前一期暂未启用 PIN/加密配对）。",
                GattCommunicationStatus.ProtocolError =>
                    $"设备返回 GATT 协议错误（ATT Error 0x{protocolError ?? 0:X2}）。",
                _ => $"操作返回 {status}。"
            };

            throw new InvalidOperationException($"{action}失败：{detail}");
        }

        public async ValueTask DisposeAsync()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            DetachRadioMonitor();
            await _lifecycleLock.WaitAsync();
            try
            {
                StopWatcherCore();
                await DisconnectCoreAsync(null);
            }
            finally
            {
                _lifecycleLock.Release();
                _lifecycleLock.Dispose();
            }
        }
    }
}
