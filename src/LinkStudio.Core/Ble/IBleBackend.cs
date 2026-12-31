namespace LinkStudio.Core.Ble
{
    /// <summary>
    /// 跨平台 BLE 底层驱动抽象接口。
    /// 一期由 Windows 原生 WinRT 实现；架构层保留接口缝，便于后续扩展 macOS CoreBluetooth 或自定义桥接后端。
    /// </summary>
    public interface IBleBackend : IAsyncDisposable
    {
        /// <summary>
        /// 当前后端名称（如 "Windows WinRT BLE"）。
        /// </summary>
        string BackendName { get; }

        /// <summary>
        /// 是否正在扫描周边 BLE 广播。
        /// </summary>
        bool IsScanning { get; }

        /// <summary>
        /// 当前连接状态（一期为单连接模型）。
        /// </summary>
        BleConnectionState ConnectionState { get; }

        /// <summary>
        /// 当前已连接设备快照；未连接时为 null。
        /// </summary>
        BleConnectedDeviceInfo? ConnectedDevice { get; }

        /// <summary>
        /// 本机蓝牙适配器状态变化事件（如用户在系统设置开关蓝牙或插拔 USB 蓝牙适配器）。
        /// </summary>
        event Action<BleAdapterInfo>? AdapterStateChanged;

        /// <summary>
        /// 扫描到 BLE 广播包事件。
        /// </summary>
        event Action<BleAdvertisement>? AdvertisementReceived;

        /// <summary>
        /// 连接状态变化事件（第二个参数为可选的原因说明或错误摘要）。
        /// </summary>
        event Action<BleConnectionState, string?>? ConnectionStateChanged;

        /// <summary>
        /// 当前连接协商 MTU 变化事件（参数为最新 MTU，即 MaxPduSize）。
        /// </summary>
        event Action<int>? MtuChanged;

        /// <summary>
        /// 已订阅特征收到 Notify / Indicate 推送数据事件。
        /// </summary>
        event Action<BleValueNotification>? ValueNotified;

        /// <summary>
        /// 检测并返回本机蓝牙适配器当前状态。
        /// </summary>
        Task<BleAdapterInfo> GetAdapterInfoAsync(CancellationToken ct = default);

        /// <summary>
        /// 开始扫描周边 BLE 设备广播。
        /// </summary>
        Task StartScanAsync(CancellationToken ct = default);

        /// <summary>
        /// 停止扫描。
        /// </summary>
        Task StopScanAsync(CancellationToken ct = default);

        /// <summary>
        /// 连接指定蓝牙地址的 BLE 设备并可选自动发现全部 GATT 服务与特征。
        /// </summary>
        Task<BleConnectedDeviceInfo> ConnectAsync(ulong address, BleConnectOptions? options = null, CancellationToken ct = default);

        /// <summary>
        /// 强制以无缓存方式（Uncached）重新发现当前连接设备的全部 GATT 服务与特征。
        /// </summary>
        Task<IReadOnlyList<BleServiceInfo>> RefreshGattAsync(CancellationToken ct = default);

        /// <summary>
        /// 主动断开当前 BLE 连接并释放全部 GATT 句柄。
        /// </summary>
        Task DisconnectAsync(CancellationToken ct = default);

        /// <summary>
        /// 读取指定特征的当前值（无缓存直读）。
        /// </summary>
        Task<byte[]> ReadCharacteristicAsync(Guid serviceUuid, Guid charUuid, CancellationToken ct = default);

        /// <summary>
        /// 向指定特征写入字节数据。
        /// </summary>
        Task WriteCharacteristicAsync(
            Guid serviceUuid,
            Guid charUuid,
            ReadOnlyMemory<byte> payload,
            BleWriteMode mode = BleWriteMode.Auto,
            CancellationToken ct = default);

        /// <summary>
        /// 开启或关闭指定特征的 Notify / Indicate 订阅。
        /// </summary>
        Task SetNotifyAsync(Guid serviceUuid, Guid charUuid, bool enable, CancellationToken ct = default);

        /// <summary>
        /// 预留：配对 / 绑定扩展接口（一期暂不启用 PIN 码与加密配对流程）。
        /// </summary>
        Task<bool> PairAsync(ulong address, BleConnectOptions options, CancellationToken ct = default);
    }
}
