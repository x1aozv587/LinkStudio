namespace LinkStudio.Core.Ble
{
    /// <summary>
    /// 非原生桌面宿主（如 Web Server 模式）使用的空 BLE 后端，安全返回「当前环境不支持」提示。
    /// </summary>
    public sealed class NullBleBackend : IBleBackend
    {
        public string BackendName => "Unavailable";

        public bool IsScanning => false;

        public BleConnectionState ConnectionState => BleConnectionState.Disconnected;

        public BleConnectedDeviceInfo? ConnectedDevice => null;

        public event Action<BleAdapterInfo>? AdapterStateChanged
        {
            add { }
            remove { }
        }

        public event Action<BleAdvertisement>? AdvertisementReceived
        {
            add { }
            remove { }
        }

        public event Action<BleConnectionState, string?>? ConnectionStateChanged
        {
            add { }
            remove { }
        }

        public event Action<int>? MtuChanged
        {
            add { }
            remove { }
        }

        public event Action<BleValueNotification>? ValueNotified
        {
            add { }
            remove { }
        }

        public Task<BleAdapterInfo> GetAdapterInfoAsync(CancellationToken ct = default)
        {
            return Task.FromResult(new BleAdapterInfo(
                BleAdapterStatus.Unsupported,
                "未提供本机蓝牙后端",
                null,
                SupportsLowEnergy: false,
                SupportsExtendedAdvertising: false,
                "当前运行环境不支持直接访问本机蓝牙，请在 Windows 桌面端中使用 BLE 调试工作台。"));
        }

        public Task StartScanAsync(CancellationToken ct = default) =>
            throw new NotSupportedException("当前运行环境不支持本机 BLE 扫描。");

        public Task StopScanAsync(CancellationToken ct = default) => Task.CompletedTask;

        public Task<BleConnectedDeviceInfo> ConnectAsync(ulong address, BleConnectOptions? options = null, CancellationToken ct = default) =>
            throw new NotSupportedException("当前运行环境不支持本机 BLE 连接。");

        public Task<IReadOnlyList<BleServiceInfo>> RefreshGattAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<BleServiceInfo>>([]);

        public Task DisconnectAsync(CancellationToken ct = default) => Task.CompletedTask;

        public Task<byte[]> ReadCharacteristicAsync(Guid serviceUuid, Guid charUuid, CancellationToken ct = default) =>
            throw new NotSupportedException("当前运行环境不支持本机 BLE 读写。");

        public Task WriteCharacteristicAsync(
            Guid serviceUuid,
            Guid charUuid,
            ReadOnlyMemory<byte> payload,
            BleWriteMode mode = BleWriteMode.Auto,
            CancellationToken ct = default) =>
            throw new NotSupportedException("当前运行环境不支持本机 BLE 读写。");

        public Task SetNotifyAsync(Guid serviceUuid, Guid charUuid, bool enable, CancellationToken ct = default) =>
            throw new NotSupportedException("当前运行环境不支持本机 BLE 订阅。");

        public Task<bool> PairAsync(ulong address, BleConnectOptions options, CancellationToken ct = default) =>
            throw new NotSupportedException("当前版本暂未启用 PIN 码与加密配对流程。");

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
