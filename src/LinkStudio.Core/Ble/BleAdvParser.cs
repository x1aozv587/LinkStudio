using System.Buffers.Binary;
using System.Text;

namespace LinkStudio.Core.Ble
{
    /// <summary>
    /// 按蓝牙 Core Spec LKV（Length / Key(Type) / Value）格式解析出的单条广播段明细。
    /// </summary>
    public sealed record BleAdvLkvRow(
        byte Length,
        byte TypeCode,
        string TypeHex,
        string TypeName,
        string ValueHex,
        string Annotation);

    /// <summary>
    /// Wireshark 风格的 16 字节一行 HEX + ASCII 对照明细行。
    /// </summary>
    public sealed record BleHexDumpLine(
        string OffsetHex,
        string HexColumns,
        string AsciiColumn);

    /// <summary>
    /// BLE 广播 AD 结构（LKV）解析器与 Wireshark 风格 HEX/ASCII 对照格式化工具。
    /// </summary>
    public static class BleAdvParser
    {
        public static string GetPacketTypeDisplay(BleAdvPacketType type) => type switch
        {
            BleAdvPacketType.ConnectableUndirected => "ADV_IND（通用可连接广播）",
            BleAdvPacketType.ConnectableDirected => "ADV_DIRECT_IND（定向可连接）",
            BleAdvPacketType.ScannableUndirected => "ADV_SCAN_IND（可扫描不可连接）",
            BleAdvPacketType.NonConnectableUndirected => "ADV_NONCONN_IND（仅广播不可连）",
            BleAdvPacketType.ScanResponse => "SCAN_RSP（扫描响应）",
            BleAdvPacketType.Extended => "ADV_EXT_IND（扩展广播）",
            _ => "未知类型"
        };

        public static string GetAddressTypeDisplay(BleAddressType type) => type switch
        {
            BleAddressType.Public => "Public（公有地址）",
            BleAddressType.Random => "Random（随机地址）",
            _ => "未上报"
        };

        /// <summary>
        /// 将多段 AD Structure 拼接还原为完整原始广播字节串（[Len][Type][Value]...）。
        /// </summary>
        public static byte[] BuildRawAdvBytes(IReadOnlyList<BleAdvDataSection>? sections)
        {
            if (sections is null || sections.Count == 0)
            {
                return [];
            }

            var total = 0;
            foreach (var s in sections)
            {
                total += 2 + s.Data.Length;
            }

            var buffer = new byte[total];
            var offset = 0;
            foreach (var s in sections)
            {
                buffer[offset++] = (byte)Math.Min(255, 1 + s.Data.Length);
                buffer[offset++] = s.DataType;
                if (s.Data.Length > 0)
                {
                    Buffer.BlockCopy(s.Data, 0, buffer, offset, s.Data.Length);
                    offset += s.Data.Length;
                }
            }

            return buffer;
        }

        /// <summary>
        /// 将原始 AD Structure 列表解析为带中文注释的 LKV 明细行。
        /// </summary>
        public static IReadOnlyList<BleAdvLkvRow> ParseSections(IReadOnlyList<BleAdvDataSection>? sections)
        {
            if (sections is null || sections.Count == 0)
            {
                return [];
            }

            var rows = new List<BleAdvLkvRow>(sections.Count);
            foreach (var s in sections)
            {
                var len = (byte)Math.Min(255, 1 + s.Data.Length);
                var (typeName, annotation) = DescribeSection(s.DataType, s.Data);
                rows.Add(new BleAdvLkvRow(
                    len,
                    s.DataType,
                    $"0x{s.DataType:X2}",
                    typeName,
                    BleChunkHelper.ToHexString(s.Data),
                    annotation));
            }

            return rows;
        }

        /// <summary>
        /// 生成类似 Wireshark 下方字节窗的 16 字节/行 HEX + ASCII 对照行。
        /// </summary>
        public static IReadOnlyList<BleHexDumpLine> BuildHexDump(ReadOnlySpan<byte> data, int bytesPerLine = 16)
        {
            if (data.IsEmpty)
            {
                return [];
            }

            var width = Math.Clamp(bytesPerLine, 8, 32);
            var lines = new List<BleHexDumpLine>((data.Length + width - 1) / width);
            var hexSb = new StringBuilder(width * 3 + 2);
            var asciiSb = new StringBuilder(width);

            for (var offset = 0; offset < data.Length; offset += width)
            {
                hexSb.Clear();
                asciiSb.Clear();
                var count = Math.Min(width, data.Length - offset);

                for (var i = 0; i < width; i++)
                {
                    if (i == 8 && width >= 16)
                    {
                        hexSb.Append(' ');
                    }

                    if (i < count)
                    {
                        var b = data[offset + i];
                        hexSb.Append(b.ToString("X2"));
                        asciiSb.Append(b is >= 0x20 and <= 0x7E ? (char)b : '.');
                    }
                    else
                    {
                        hexSb.Append("  ");
                        asciiSb.Append(' ');
                    }

                    if (i + 1 < width)
                    {
                        hexSb.Append(' ');
                    }
                }

                lines.Add(new BleHexDumpLine(
                    offset.ToString("X4"),
                    hexSb.ToString(),
                    asciiSb.ToString()));
            }

            return lines;
        }

        private static (string TypeName, string Annotation) DescribeSection(byte dataType, byte[] data)
        {
            return dataType switch
            {
                0x01 => ("Flags（广播标志位）", DescribeFlags(data)),
                0x02 => ("Incomplete 16-bit UUIDs", DescribeUuid16List(data, isComplete: false)),
                0x03 => ("Complete 16-bit UUIDs", DescribeUuid16List(data, isComplete: true)),
                0x04 => ("Incomplete 32-bit UUIDs", DescribeUuid32List(data)),
                0x05 => ("Complete 32-bit UUIDs", DescribeUuid32List(data)),
                0x06 => ("Incomplete 128-bit UUIDs", DescribeUuid128List(data)),
                0x07 => ("Complete 128-bit UUIDs", DescribeUuid128List(data)),
                0x08 => ("Shortened Local Name", $"短设备名：\"{DecodeName(data)}\""),
                0x09 => ("Complete Local Name", $"完整设备名：\"{DecodeName(data)}\""),
                0x0A => ("Tx Power Level", data.Length >= 1 ? $"发射功率：{(sbyte)data[0]:+#;-#;0} dBm" : "发射功率（长度不足）"),
                0x12 => ("Peripheral Conn Interval", DescribeConnInterval(data)),
                0x14 => ("16-bit Service Solicitation", DescribeUuid16List(data, isComplete: true)),
                0x16 => ("Service Data (16-bit)", DescribeServiceData16(data)),
                0x19 => ("Appearance（设备外观）", DescribeAppearance(data)),
                0x1A => ("Advertising Interval", DescribeAdvInterval(data)),
                0x20 => ("Service Data (32-bit)", $"32-bit 服务数据，共 {data.Length} 字节"),
                0x21 => ("Service Data (128-bit)", $"128-bit 服务数据，共 {data.Length} 字节"),
                0x24 => ("URI", DecodeName(data)),
                0xFF => ("Manufacturer Specific Data", DescribeManufacturer(data)),
                _ => ($"AD Type 0x{dataType:X2}", $"原始载荷 {data.Length} 字节")
            };
        }

        private static string DescribeFlags(byte[] data)
        {
            if (data.Length == 0)
            {
                return "空标志位";
            }

            var f = data[0];
            var parts = new List<string>();
            if ((f & 0x01) != 0) parts.Add("LE 限时可发现 (Limited)");
            if ((f & 0x02) != 0) parts.Add("LE 通用可发现 (General)");
            if ((f & 0x04) != 0) parts.Add("仅 BLE / 不支持经典蓝牙");
            if ((f & 0x08) != 0) parts.Add("双模 Controller");
            if ((f & 0x10) != 0) parts.Add("双模 Host");

            return parts.Count > 0 ? string.Join(" · ", parts) : $"0x{f:X2}（无置位）";
        }

        private static string DescribeUuid16List(byte[] data, bool isComplete)
        {
            if (data.Length < 2)
            {
                return "长度不足 2 字节";
            }

            var items = new List<string>();
            for (var i = 0; i + 1 < data.Length; i += 2)
            {
                var u16 = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(i, 2));
                var fullGuid = Guid.Parse($"0000{u16:X4}-0000-1000-8000-00805F9B34FB");
                var name = BleUuidCatalog.GetServiceName(fullGuid);
                items.Add(name == "自定义服务" ? $"0x{u16:X4}" : $"0x{u16:X4} ({name})");
            }

            var prefix = isComplete ? "完整服务列表：" : "部分服务列表：";
            return prefix + string.Join(", ", items);
        }

        private static string DescribeUuid32List(byte[] data)
        {
            if (data.Length < 4)
            {
                return "长度不足 4 字节";
            }

            var items = new List<string>();
            for (var i = 0; i + 3 < data.Length; i += 4)
            {
                var u32 = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(i, 4));
                items.Add($"0x{u32:X8}");
            }

            return "32-bit UUID：" + string.Join(", ", items);
        }

        private static string DescribeUuid128List(byte[] data)
        {
            if (data.Length < 16)
            {
                return "长度不足 16 字节";
            }

            var items = new List<string>();
            Span<byte> rev = stackalloc byte[16];
            for (var i = 0; i + 15 < data.Length; i += 16)
            {
                // 蓝牙空中 128-bit UUID 按全小端序传输，转标准 RFC UUID 需整体字节反转。
                for (var b = 0; b < 16; b++)
                {
                    rev[b] = data[i + 15 - b];
                }

                var guid = new Guid(
                    BinaryPrimitives.ReadInt32BigEndian(rev[0..4]),
                    BinaryPrimitives.ReadInt16BigEndian(rev[4..6]),
                    BinaryPrimitives.ReadInt16BigEndian(rev[6..8]),
                    rev[8], rev[9], rev[10], rev[11], rev[12], rev[13], rev[14], rev[15]);
                var name = BleUuidCatalog.GetServiceName(guid);
                items.Add(name == "自定义服务"
                    ? guid.ToString("D").ToUpperInvariant()
                    : $"{BleUuidCatalog.FormatShortUuid(guid)} ({name})");
            }

            return string.Join(", ", items);
        }

        private static string DescribeManufacturer(byte[] data)
        {
            if (data.Length < 2)
            {
                return "厂商数据长度不足 2 字节";
            }

            var companyId = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(0, 2));
            var company = BleChunkHelper.GetCompanyName(companyId);
            var payloadLen = data.Length - 2;
            var companyLabel = company.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
                ? $"厂商 ID 0x{companyId:X4}"
                : $"{company} (0x{companyId:X4})";
            return $"{companyLabel} · 自定义载荷 {payloadLen} 字节";
        }

        private static string DescribeServiceData16(byte[] data)
        {
            if (data.Length < 2)
            {
                return "服务数据长度不足 2 字节";
            }

            var u16 = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(0, 2));
            var payloadLen = data.Length - 2;
            return $"服务 0x{u16:X4} 附带数据 {payloadLen} 字节";
        }

        private static string DescribeConnInterval(byte[] data)
        {
            if (data.Length < 4)
            {
                return "连接间隔范围长度不足";
            }

            var minRaw = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(0, 2));
            var maxRaw = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(2, 2));
            var minText = minRaw == 0xFFFF ? "不限" : $"{minRaw * 1.25:0.##} ms";
            var maxText = maxRaw == 0xFFFF ? "不限" : $"{maxRaw * 1.25:0.##} ms";
            return $"期望连接间隔：{minText} ~ {maxText}";
        }

        private static string DescribeAdvInterval(byte[] data)
        {
            if (data.Length < 2)
            {
                return "广播间隔长度不足";
            }

            var raw = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(0, 2));
            return $"声明广播间隔：{raw * 0.625:0.##} ms";
        }

        private static string DescribeAppearance(byte[] data)
        {
            if (data.Length < 2)
            {
                return "外观码长度不足";
            }

            var code = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(0, 2));
            var category = code switch
            {
                0x0040 => "Phone（手机）",
                0x0080 => "Computer（电脑）",
                0x00C0 => "Watch（手表）",
                0x0180 => "Generic Tag（标签）",
                0x0340 => "Heart Rate Sensor（心率传感器）",
                0x03C0 => "HID 设备",
                0x03C1 => "HID 键盘",
                0x03C2 => "HID 鼠标",
                0x0540 => "Generic Sensor（通用传感器）",
                _ => "通用类别"
            };
            return $"0x{code:X4}（{category}）";
        }

        private static string DecodeName(byte[] data)
        {
            return data.Length == 0 ? string.Empty : BleChunkHelper.FormatUtf8Safe(data);
        }
    }
}
