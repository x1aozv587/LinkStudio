using System.Text;

namespace LinkStudio.Core.Ble
{
    /// <summary>
    /// BLE 通用辅助工具：MAC 格式化、按 MTU 自动分包、常用蓝牙厂商 ID 查表与数据可读性格式化。
    /// </summary>
    public static class BleChunkHelper
    {
        public const int DefaultAttMtu = 23;
        public const int AttHeaderBytes = 3;
        public const int MinWriteChunkBytes = 20;

        private static readonly Dictionary<ushort, string> CommonCompanies = new()
        {
            [0x0006] = "Microsoft",
            [0x000A] = "Qualcomm",
            [0x000D] = "Texas Instruments",
            [0x000F] = "Broadcom",
            [0x0030] = "STMicroelectronics",
            [0x004C] = "Apple",
            [0x0059] = "Nordic Semiconductor",
            [0x005D] = "Realtek",
            [0x0075] = "Samsung",
            [0x00D2] = "Dialog / Renesas",
            [0x00E0] = "Google",
            [0x0131] = "Cypress / Infineon",
            [0x02E5] = "Espressif",
            [0x02FF] = "Silicon Labs",
            [0x038F] = "Xiaomi",
            [0x027D] = "Huawei",
            [0x0211] = "Telink Semiconductor",
            [0x0590] = "Goodix"
        };

        /// <summary>
        /// 将 48-bit 蓝牙地址格式化为标准大写冒号分隔字符串（如 "AA:BB:CC:DD:EE:FF"）。
        /// </summary>
        public static string FormatMacAddress(ulong address)
        {
            Span<byte> bytes = stackalloc byte[6];
            for (var i = 0; i < 6; i++)
            {
                bytes[5 - i] = (byte)((address >> (i * 8)) & 0xFF);
            }

            return $"{bytes[0]:X2}:{bytes[1]:X2}:{bytes[2]:X2}:{bytes[3]:X2}:{bytes[4]:X2}:{bytes[5]:X2}";
        }

        /// <summary>
        /// 计算当前协商 MTU 下允许的单包最大写入字节数（ATT Write 固定占用 3 字节头部，最小保底 20 字节）。
        /// </summary>
        public static int GetMaxWritePayloadLength(int mtu)
        {
            var effectiveMtu = mtu < DefaultAttMtu ? DefaultAttMtu : mtu;
            return Math.Max(MinWriteChunkBytes, effectiveMtu - AttHeaderBytes);
        }

        /// <summary>
        /// 按协商 MTU（单包 MTU - 3 字节）切分写入数据。
        /// </summary>
        public static IReadOnlyList<ReadOnlyMemory<byte>> SplitPayloadByMtu(ReadOnlyMemory<byte> payload, int mtu)
        {
            if (payload.IsEmpty)
            {
                return [];
            }

            var chunkSize = GetMaxWritePayloadLength(mtu);
            if (payload.Length <= chunkSize)
            {
                return [payload];
            }

            var count = (payload.Length + chunkSize - 1) / chunkSize;
            var chunks = new List<ReadOnlyMemory<byte>>(count);
            for (var offset = 0; offset < payload.Length; offset += chunkSize)
            {
                var len = Math.Min(chunkSize, payload.Length - offset);
                chunks.Add(payload.Slice(offset, len));
            }

            return chunks;
        }

        /// <summary>
        /// 查询 Bluetooth SIG Company Identifier 常见厂商名。
        /// </summary>
        public static string GetCompanyName(ushort companyId)
        {
            return CommonCompanies.TryGetValue(companyId, out var name)
                ? name
                : $"0x{companyId:X4}";
        }

        /// <summary>
        /// 格式化字节数组为大写空格分隔 HEX 字符串。
        /// </summary>
        public static string ToHexString(ReadOnlySpan<byte> data)
        {
            if (data.IsEmpty)
            {
                return string.Empty;
            }

            return BitConverter.ToString(data.ToArray()).Replace('-', ' ');
        }

        /// <summary>
        /// 尝试将字节内容格式化为适合行内预览的可读文本（纯可打印 UTF-8/ASCII 显示原文，否则返回 HEX）。
        /// </summary>
        public static string FormatInlinePreview(ReadOnlySpan<byte> data, bool preferUtf8 = false)
        {
            if (data.IsEmpty)
            {
                return "(空)";
            }

            if (preferUtf8)
            {
                return FormatUtf8Safe(data);
            }

            return ToHexString(data);
        }

        /// <summary>
        /// 将任意字节流安全转为可显示的 UTF-8 文本（不可见控制字符转义为可见占位符）。
        /// </summary>
        public static string FormatUtf8Safe(ReadOnlySpan<byte> data)
        {
            if (data.IsEmpty)
            {
                return string.Empty;
            }

            var raw = Encoding.UTF8.GetString(data);
            var sb = new StringBuilder(raw.Length);
            foreach (var ch in raw)
            {
                switch (ch)
                {
                    case '\r':
                        sb.Append("\\r");
                        break;
                    case '\n':
                        sb.Append("\\n");
                        break;
                    case '\t':
                        sb.Append("\\t");
                        break;
                    default:
                        sb.Append(char.IsControl(ch) ? '.' : ch);
                        break;
                }
            }

            return sb.ToString();
        }
    }
}
