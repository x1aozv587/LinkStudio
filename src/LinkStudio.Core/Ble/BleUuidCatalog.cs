namespace LinkStudio.Core.Ble
{
    /// <summary>
    /// Bluetooth SIG 标准 16-bit UUID 及嵌入式常见透传 UUID 友好名称查表。
    /// </summary>
    public static class BleUuidCatalog
    {
        private const string BluetoothBaseSuffix = "-0000-1000-8000-00805f9b34fb";

        private static readonly Dictionary<ushort, string> StandardServices = new()
        {
            [0x1800] = "Generic Access",
            [0x1801] = "Generic Attribute",
            [0x1802] = "Immediate Alert",
            [0x1803] = "Link Loss",
            [0x1804] = "Tx Power",
            [0x1805] = "Current Time",
            [0x180A] = "Device Information",
            [0x180D] = "Heart Rate",
            [0x180F] = "Battery Service",
            [0x1810] = "Blood Pressure",
            [0x1812] = "Human Interface Device (HID)",
            [0x1816] = "Cycling Speed & Cadence",
            [0x181A] = "Environmental Sensing",
            [0x181C] = "User Data",
            [0xFE59] = "Nordic DFU Service",
            [0xFFE0] = "Serial Transparent Service (FFE0)",
            [0xFFF0] = "Custom Transparent Service (FFF0)"
        };

        private static readonly Dictionary<ushort, string> StandardCharacteristics = new()
        {
            [0x2A00] = "Device Name",
            [0x2A01] = "Appearance",
            [0x2A04] = "Peripheral Preferred Connection Params",
            [0x2A05] = "Service Changed",
            [0x2A19] = "Battery Level",
            [0x2A23] = "System ID",
            [0x2A24] = "Model Number",
            [0x2A25] = "Serial Number",
            [0x2A26] = "Firmware Revision",
            [0x2A27] = "Hardware Revision",
            [0x2A28] = "Software Revision",
            [0x2A29] = "Manufacturer Name",
            [0x2A2B] = "Current Time",
            [0x2A37] = "Heart Rate Measurement",
            [0x2A6E] = "Temperature",
            [0x2A6F] = "Humidity",
            [0xFFE1] = "Serial Data (FFE1)",
            [0xFFF1] = "Custom Data 1 (FFF1)",
            [0xFFF2] = "Custom Data 2 (FFF2)",
            [0xFFF3] = "Custom Data 3 (FFF3)"
        };

        private static readonly Dictionary<Guid, string> KnownFullUuids = new()
        {
            [Guid.Parse("6E400001-B5A3-F393-E0A9-E50E24DCCA9E")] = "Nordic UART Service (NUS)",
            [Guid.Parse("6E400002-B5A3-F393-E0A9-E50E24DCCA9E")] = "NUS RX (Write to Device)",
            [Guid.Parse("6E400003-B5A3-F393-E0A9-E50E24DCCA9E")] = "NUS TX (Notify from Device)",
            [Guid.Parse("8EC90001-F315-4F60-9FB8-838830DAEA50")] = "Nordic DFU Control Point",
            [Guid.Parse("8EC90002-F315-4F60-9FB8-838830DAEA50")] = "Nordic DFU Packet",
            [Guid.Parse("8EC90003-F315-4F60-9FB8-838830DAEA50")] = "Nordic Buttonless DFU"
        };

        /// <summary>
        /// 判断是否为 Bluetooth SIG 标准 Base UUID（0000xxxx-0000-1000-8000-00805F9B34FB），若是则提取 16-bit 短码。
        /// </summary>
        public static bool TryExtractSig16(Guid uuid, out ushort shortId)
        {
            var text = uuid.ToString("D");
            if (text.StartsWith("0000", StringComparison.OrdinalIgnoreCase) &&
                text.EndsWith(BluetoothBaseSuffix, StringComparison.OrdinalIgnoreCase) &&
                ushort.TryParse(text.AsSpan(4, 4), System.Globalization.NumberStyles.HexNumber, null, out shortId))
            {
                return true;
            }

            shortId = 0;
            return false;
        }

        /// <summary>
        /// 将 UUID 格式化为易读短码：标准 SIG 返回 4 位大写十六进制（如 "180F"），128-bit 自定义返回前 8 位（如 "6E400001"）。
        /// </summary>
        public static string FormatShortUuid(Guid uuid)
        {
            if (TryExtractSig16(uuid, out var shortId))
            {
                return shortId.ToString("X4");
            }

            return uuid.ToString("D")[..8].ToUpperInvariant();
        }

        /// <summary>
        /// 查询 GATT 服务友好名称。
        /// </summary>
        public static string GetServiceName(Guid uuid)
        {
            if (KnownFullUuids.TryGetValue(uuid, out var known))
            {
                return known;
            }

            if (TryExtractSig16(uuid, out var shortId) && StandardServices.TryGetValue(shortId, out var name))
            {
                return name;
            }

            return "自定义服务";
        }

        /// <summary>
        /// 查询 GATT 特征友好名称。
        /// </summary>
        public static string GetCharacteristicName(Guid uuid, string? userDescription = null)
        {
            if (!string.IsNullOrWhiteSpace(userDescription))
            {
                return userDescription.Trim();
            }

            if (KnownFullUuids.TryGetValue(uuid, out var known))
            {
                return known;
            }

            if (TryExtractSig16(uuid, out var shortId) && StandardCharacteristics.TryGetValue(shortId, out var name))
            {
                return name;
            }

            return "自定义特征";
        }
    }
}
