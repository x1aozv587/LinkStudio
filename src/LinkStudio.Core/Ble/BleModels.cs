namespace LinkStudio.Core.Ble
{
    /// <summary>
    /// 本机蓝牙适配器可用状态。
    /// </summary>
    public enum BleAdapterStatus
    {
        Unknown = 0,
        Unsupported = 1,
        NoHardware = 2,
        LowEnergyUnsupported = 3,
        PoweredOff = 4,
        Ready = 5
    }

    /// <summary>
    /// 本机蓝牙适配器检测信息。
    /// </summary>
    public sealed record BleAdapterInfo(
        BleAdapterStatus Status,
        string AdapterName,
        string? MacAddress,
        bool SupportsLowEnergy,
        bool SupportsExtendedAdvertising,
        string Message)
    {
        public bool IsReady => Status == BleAdapterStatus.Ready;
    }

    /// <summary>
    /// BLE 配对模式（一期默认 None，预留 PIN 码 / 加密配对扩展接口）。
    /// </summary>
    public enum BlePairingMode
    {
        None = 0,
        JustWorks = 1,
        PinCode = 2,
        ConfirmOnly = 3
    }

    /// <summary>
    /// BLE GATT 链路保护级别（预留加密读写扩展接口）。
    /// </summary>
    public enum BleProtectionLevel
    {
        Default = 0,
        Plain = 1,
        AuthenticationRequired = 2,
        EncryptionRequired = 3,
        EncryptionAndAuthenticationRequired = 4
    }

    /// <summary>
    /// BLE 连接与配对选项（一期仅使用超时与自动发现 GATT，配对/加密字段预留扩展）。
    /// </summary>
    public sealed class BleConnectOptions
    {
        public int ConnectTimeoutMs { get; set; } = 10_000;

        public bool AutoDiscoverGatt { get; set; } = true;

        /// <summary>
        /// 预留：未来支持配对/绑定时的配对模式，一期固定为 None。
        /// </summary>
        public BlePairingMode PairingMode { get; set; } = BlePairingMode.None;

        /// <summary>
        /// 预留：未来支持加密特征时的链路保护级别。
        /// </summary>
        public BleProtectionLevel ProtectionLevel { get; set; } = BleProtectionLevel.Default;

        /// <summary>
        /// 预留：未来支持 PIN 码配对时的 6 位 Passkey。
        /// </summary>
        public string? PinCode { get; set; }
    }

    /// <summary>
    /// BLE 广播地址类型。
    /// </summary>
    public enum BleAddressType
    {
        Unspecified = 0,
        Public = 1,
        Random = 2
    }

    /// <summary>
    /// BLE 广播报文类型（对应 Bluetooth Core Spec 广播 PDU 类型）。
    /// </summary>
    public enum BleAdvPacketType
    {
        Unknown = 0,
        ConnectableUndirected = 1,
        ConnectableDirected = 2,
        ScannableUndirected = 3,
        NonConnectableUndirected = 4,
        ScanResponse = 5,
        Extended = 6
    }

    /// <summary>
    /// 单段原始蓝牙广播 AD 结构（对应空中 LKV：Length = 1 + Data.Length, Type = DataType, Value = Data）。
    /// </summary>
    public sealed record BleAdvDataSection(
        byte DataType,
        byte[] Data);

    /// <summary>
    /// 广播包中的厂商自定义数据段（Company ID + Payload）。
    /// </summary>
    public sealed record BleManufacturerData(
        ushort CompanyId,
        string CompanyName,
        byte[] Data);

    /// <summary>
    /// 扫描捕获到的单次 BLE 广播信息。
    /// </summary>
    public sealed record BleAdvertisement(
        ulong Address,
        string AddressText,
        string Name,
        short Rssi,
        bool IsConnectable,
        bool IsScanResponse,
        long TimestampMs,
        IReadOnlyList<Guid> ServiceUuids,
        IReadOnlyList<BleManufacturerData> ManufacturerData,
        sbyte? TxPowerLevel,
        BleAddressType AddressType = BleAddressType.Unspecified,
        BleAdvPacketType PacketType = BleAdvPacketType.Unknown,
        IReadOnlyList<BleAdvDataSection>? DataSections = null);

    /// <summary>
    /// GATT 特征属性位掩码。
    /// </summary>
    [Flags]
    public enum BleCharProperties
    {
        None = 0,
        Broadcast = 1 << 0,
        Read = 1 << 1,
        WriteWithoutResponse = 1 << 2,
        Write = 1 << 3,
        Notify = 1 << 4,
        Indicate = 1 << 5,
        AuthenticatedSignedWrites = 1 << 6,
        ExtendedProperties = 1 << 7
    }

    /// <summary>
    /// GATT 特征写入模式。
    /// </summary>
    public enum BleWriteMode
    {
        Auto = 0,
        WithResponse = 1,
        WithoutResponse = 2
    }

    /// <summary>
    /// BLE 设备连接状态。
    /// </summary>
    public enum BleConnectionState
    {
        Disconnected = 0,
        Connecting = 1,
        Connected = 2,
        Disconnecting = 3
    }

    /// <summary>
    /// 已发现的 GATT 特征描述信息。
    /// </summary>
    public sealed record BleCharacteristicInfo(
        Guid ServiceUuid,
        Guid Uuid,
        string ShortUuid,
        string DisplayName,
        BleCharProperties Properties,
        string? UserDescription,
        ushort AttributeHandle)
    {
        public bool CanRead => Properties.HasFlag(BleCharProperties.Read);

        public bool CanWrite => Properties.HasFlag(BleCharProperties.Write);

        public bool CanWriteWithoutResponse => Properties.HasFlag(BleCharProperties.WriteWithoutResponse);

        public bool CanWriteAny => CanWrite || CanWriteWithoutResponse;

        public bool CanNotify => Properties.HasFlag(BleCharProperties.Notify);

        public bool CanIndicate => Properties.HasFlag(BleCharProperties.Indicate);

        public bool CanSubscribe => CanNotify || CanIndicate;
    }

    /// <summary>
    /// 已发现的 GATT 服务信息。
    /// </summary>
    public sealed record BleServiceInfo(
        Guid Uuid,
        string ShortUuid,
        string DisplayName,
        ushort AttributeHandle,
        IReadOnlyList<BleCharacteristicInfo> Characteristics);

    /// <summary>
    /// 当前已连接的 BLE 设备快照信息。
    /// </summary>
    public sealed record BleConnectedDeviceInfo(
        ulong Address,
        string AddressText,
        string Name,
        bool IsPaired,
        int Mtu,
        int MaxWritePayloadLength,
        DateTimeOffset ConnectedAt,
        IReadOnlyList<BleServiceInfo> Services);

    /// <summary>
    /// 特征 Notify / Indicate 上报数据事件负载。
    /// </summary>
    public sealed record BleValueNotification(
        ulong Address,
        Guid ServiceUuid,
        Guid CharacteristicUuid,
        byte[] Data,
        long TimestampMs,
        bool IsIndication);
}
