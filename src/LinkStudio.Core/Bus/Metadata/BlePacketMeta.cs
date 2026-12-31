namespace LinkStudio.Core.Bus.Metadata
{
    /// <summary>
    /// BLE GATT 特征数据包附加信息，与 NetworkPacketMeta / MqttPacketMeta 对齐。
    /// </summary>
    public sealed record BlePacketMeta(
        Guid ServiceUuid,
        Guid CharacteristicUuid,
        bool IsIndication = false,
        string? Operation = null) : PacketMeta;
}
