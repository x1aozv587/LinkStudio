using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.Json;
using LinkStudio.Core.Protocols.Custom;

namespace LinkStudio.Core.Helper;

public sealed record ChecksumComputedItem(
    string Name,
    BinaryChecksumKind Kind,
    int ByteSize,
    uint Value,
    string BigEndianHex,
    string LittleEndianHex,
    string DecimalText);

public sealed record NumericDecodeRow(
    string TypeName,
    int ByteSize,
    string LittleEndianValue,
    string BigEndianValue);

public sealed record NumericEncodeRow(
    string TypeName,
    string LittleEndianHex,
    string BigEndianHex);

public sealed record JsonFormatResult(
    bool Success,
    string Output,
    string? ErrorMessage,
    int? ErrorLine = null,
    int? ErrorColumn = null,
    string? RawErrorDetail = null);

/// <summary>
/// 嵌入式调试实用工具箱的纯算法辅助类（CRC、HEX/文本/数值互转、时间戳、JSON、进制与位运算）。
/// </summary>
public static class ToolboxHelper
{
    private static readonly (string Name, BinaryChecksumKind Kind)[] AllChecksumKinds =
    [
        ("CRC16-Modbus", BinaryChecksumKind.Crc16Modbus),
        ("CRC16-XMODEM", BinaryChecksumKind.Crc16Xmodem),
        ("CRC16-CCITT (FALSE)", BinaryChecksumKind.Crc16Ccitt),
        ("CRC16-Kermit", BinaryChecksumKind.Crc16Kermit),
        ("CRC32 (IEEE)", BinaryChecksumKind.Crc32),
        ("CRC8", BinaryChecksumKind.Crc8),
        ("CRC8-MAXIM", BinaryChecksumKind.Crc8Maxim),
        ("Sum8 (8位累加和)", BinaryChecksumKind.Sum8),
        ("Sum16 (16位累加和)", BinaryChecksumKind.Sum16),
        ("XOR8 (异或校验)", BinaryChecksumKind.Xor8),
        ("UBX Fletcher16", BinaryChecksumKind.UbxFletcher16)
    ];

    /// <summary>
    /// 按片段解析 HEX 文本：兼容空格、无空格连续 HEX、AA-BB-CC 连字符、逗号/分号及 C 数组（{ 0x01, 0x02 }），
    /// 同时严格拒绝负号（如 -1）、非法连字符位置及跨空格拼接奇数位裸字符。
    /// </summary>
    public static bool TryParseFlexibleHex(string? input, out byte[] bytes, out string? error)
    {
        bytes = [];
        error = null;
        if (string.IsNullOrWhiteSpace(input))
        {
            return true;
        }

        // 剥离 C 数组外壳花括号/方括号，仅作分隔符使用。
        var normalized = input
            .Replace('{', ' ')
            .Replace('}', ' ')
            .Replace('[', ' ')
            .Replace(']', ' ');

        var rawTokens = normalized.Split(
            [' ', '\t', '\r', '\n', ',', ';'],
            StringSplitOptions.RemoveEmptyEntries);

        var output = new List<byte>(rawTokens.Length * 2);

        foreach (var rawToken in rawTokens)
        {
            if (rawToken.StartsWith('-') || rawToken.EndsWith('-') || rawToken.Contains("--", StringComparison.Ordinal))
            {
                error = $"非法 HEX 片段 \"{rawToken}\"（不支持负号，连字符仅可用于 AA-BB-CC 字节分隔）。";
                return false;
            }

            // 允许单段内用 '-' 分隔字节（如 AA-BB-CC），但每个子段都必须合法。
            var parts = rawToken.Contains('-', StringComparison.Ordinal)
                ? rawToken.Split('-')
                : [rawToken];

            foreach (var part in parts)
            {
                if (part.Length == 0)
                {
                    error = $"非法 HEX 片段 \"{rawToken}\"。";
                    return false;
                }

                var hasPrefix = part.StartsWith("0x", StringComparison.OrdinalIgnoreCase);
                var hexBody = hasPrefix ? part[2..] : part;
                if (hexBody.Length == 0)
                {
                    error = $"不完整的 HEX 片段 \"{part}\"。";
                    return false;
                }

                for (var i = 0; i < hexBody.Length; i++)
                {
                    if (!Uri.IsHexDigit(hexBody[i]))
                    {
                        error = $"HEX 片段 \"{part}\" 包含非法字符 '{hexBody[i]}'。";
                        return false;
                    }
                }

                if (hasPrefix)
                {
                    if (hexBody.Length > 2)
                    {
                        error = $"带 0x 前缀的单字节片段 \"{part}\" 超过 2 位。";
                        return false;
                    }

                    output.Add(byte.Parse(hexBody, NumberStyles.HexNumber, CultureInfo.InvariantCulture));
                }
                else
                {
                    if ((hexBody.Length & 1) != 0)
                    {
                        error = $"HEX 片段 \"{part}\" 为奇数位，请补全为两位（如 0{part}）。";
                        return false;
                    }

                    for (var i = 0; i < hexBody.Length; i += 2)
                    {
                        output.Add(byte.Parse(hexBody.AsSpan(i, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture));
                    }
                }
            }
        }

        bytes = output.ToArray();
        return true;
    }

    public static string FormatSpacedHex(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty)
        {
            return string.Empty;
        }

        var sb = new StringBuilder(bytes.Length * 3 - 1);
        for (var i = 0; i < bytes.Length; i++)
        {
            if (i > 0)
            {
                sb.Append(' ');
            }

            sb.Append(bytes[i].ToString("X2", CultureInfo.InvariantCulture));
        }

        return sb.ToString();
    }

    public static string FormatCArrayHex(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty)
        {
            return string.Empty;
        }

        var sb = new StringBuilder(bytes.Length * 6);
        for (var i = 0; i < bytes.Length; i++)
        {
            if (i > 0)
            {
                sb.Append(", ");
            }

            sb.Append("0x").Append(bytes[i].ToString("X2", CultureInfo.InvariantCulture));
        }

        return sb.ToString();
    }

    public static List<ChecksumComputedItem> ComputeAllChecksums(ReadOnlySpan<byte> data)
    {
        var list = new List<ChecksumComputedItem>(AllChecksumKinds.Length);
        foreach (var (name, kind) in AllChecksumKinds)
        {
            var size = BinaryChecksum.GetSize(kind);
            var val = BinaryChecksum.ComputeUInt32(data, kind);
            var (beHex, leHex) = FormatEndianHex(val, size);
            list.Add(new ChecksumComputedItem(
                Name: name,
                Kind: kind,
                ByteSize: size,
                Value: val,
                BigEndianHex: beHex,
                LittleEndianHex: leHex,
                DecimalText: val.ToString(CultureInfo.InvariantCulture)));
        }

        return list;
    }

    public static bool ChecksumMatchesExpected(ChecksumComputedItem item, string? expectedInput)
    {
        if (string.IsNullOrWhiteSpace(expectedInput))
        {
            return false;
        }

        var raw = expectedInput.Trim();
        if (uint.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var decVal) && decVal == item.Value)
        {
            return true;
        }

        var compact = raw
            .Replace("0x", string.Empty, StringComparison.OrdinalIgnoreCase)
            .Replace(" ", string.Empty, StringComparison.Ordinal)
            .Replace("-", string.Empty, StringComparison.Ordinal)
            .ToUpperInvariant();

        if (compact.Length == 0)
        {
            return false;
        }

        var beCompact = item.BigEndianHex.Replace(" ", string.Empty, StringComparison.Ordinal);
        var leCompact = item.LittleEndianHex.Replace(" ", string.Empty, StringComparison.Ordinal);

        if (string.Equals(compact, beCompact, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(compact, leCompact, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return uint.TryParse(compact, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var hexVal) && hexVal == item.Value;
    }

    public static List<NumericDecodeRow> DecodeNumericScalars(ReadOnlySpan<byte> bytes)
    {
        var rows = new List<NumericDecodeRow>();
        if (bytes.Length >= 1)
        {
            var u8 = bytes[0];
            var i8 = unchecked((sbyte)bytes[0]);
            rows.Add(new("UInt8", 1, u8.ToString(CultureInfo.InvariantCulture), u8.ToString(CultureInfo.InvariantCulture)));
            rows.Add(new("Int8", 1, i8.ToString(CultureInfo.InvariantCulture), i8.ToString(CultureInfo.InvariantCulture)));
        }

        if (bytes.Length >= 2)
        {
            rows.Add(new("UInt16", 2,
                BinaryPrimitives.ReadUInt16LittleEndian(bytes).ToString(CultureInfo.InvariantCulture),
                BinaryPrimitives.ReadUInt16BigEndian(bytes).ToString(CultureInfo.InvariantCulture)));
            rows.Add(new("Int16", 2,
                BinaryPrimitives.ReadInt16LittleEndian(bytes).ToString(CultureInfo.InvariantCulture),
                BinaryPrimitives.ReadInt16BigEndian(bytes).ToString(CultureInfo.InvariantCulture)));
        }

        if (bytes.Length >= 4)
        {
            rows.Add(new("UInt32", 4,
                BinaryPrimitives.ReadUInt32LittleEndian(bytes).ToString(CultureInfo.InvariantCulture),
                BinaryPrimitives.ReadUInt32BigEndian(bytes).ToString(CultureInfo.InvariantCulture)));
            rows.Add(new("Int32", 4,
                BinaryPrimitives.ReadInt32LittleEndian(bytes).ToString(CultureInfo.InvariantCulture),
                BinaryPrimitives.ReadInt32BigEndian(bytes).ToString(CultureInfo.InvariantCulture)));
            rows.Add(new("Float32", 4,
                BinaryPrimitives.ReadSingleLittleEndian(bytes).ToString("G9", CultureInfo.InvariantCulture),
                BinaryPrimitives.ReadSingleBigEndian(bytes).ToString("G9", CultureInfo.InvariantCulture)));
        }

        if (bytes.Length >= 8)
        {
            rows.Add(new("UInt64", 8,
                BinaryPrimitives.ReadUInt64LittleEndian(bytes).ToString(CultureInfo.InvariantCulture),
                BinaryPrimitives.ReadUInt64BigEndian(bytes).ToString(CultureInfo.InvariantCulture)));
            rows.Add(new("Int64", 8,
                BinaryPrimitives.ReadInt64LittleEndian(bytes).ToString(CultureInfo.InvariantCulture),
                BinaryPrimitives.ReadInt64BigEndian(bytes).ToString(CultureInfo.InvariantCulture)));
            rows.Add(new("Double64", 8,
                BinaryPrimitives.ReadDoubleLittleEndian(bytes).ToString("G15", CultureInfo.InvariantCulture),
                BinaryPrimitives.ReadDoubleBigEndian(bytes).ToString("G15", CultureInfo.InvariantCulture)));
        }

        return rows;
    }

    public static List<NumericEncodeRow> EncodeNumericScalar(string? numberInput)
    {
        var rows = new List<NumericEncodeRow>();
        if (string.IsNullOrWhiteSpace(numberInput))
        {
            return rows;
        }

        var trimmed = numberInput.Trim();
        Span<byte> le = stackalloc byte[8];
        Span<byte> be = stackalloc byte[8];

        if (long.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var intVal))
        {
            if (intVal is >= short.MinValue and <= short.MaxValue)
            {
                BinaryPrimitives.WriteInt16LittleEndian(le, (short)intVal);
                BinaryPrimitives.WriteInt16BigEndian(be, (short)intVal);
                rows.Add(new("Int16", FormatSpacedHex(le[..2]), FormatSpacedHex(be[..2])));
            }

            if (intVal is >= 0 and <= ushort.MaxValue)
            {
                BinaryPrimitives.WriteUInt16LittleEndian(le, (ushort)intVal);
                BinaryPrimitives.WriteUInt16BigEndian(be, (ushort)intVal);
                rows.Add(new("UInt16", FormatSpacedHex(le[..2]), FormatSpacedHex(be[..2])));
            }

            if (intVal is >= int.MinValue and <= int.MaxValue)
            {
                BinaryPrimitives.WriteInt32LittleEndian(le, (int)intVal);
                BinaryPrimitives.WriteInt32BigEndian(be, (int)intVal);
                rows.Add(new("Int32", FormatSpacedHex(le[..4]), FormatSpacedHex(be[..4])));
            }

            if (intVal is >= 0 and <= uint.MaxValue)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(le, (uint)intVal);
                BinaryPrimitives.WriteUInt32BigEndian(be, (uint)intVal);
                rows.Add(new("UInt32", FormatSpacedHex(le[..4]), FormatSpacedHex(be[..4])));
            }
        }
        else if (ulong.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var u64Val))
        {
            BinaryPrimitives.WriteUInt64LittleEndian(le, u64Val);
            BinaryPrimitives.WriteUInt64BigEndian(be, u64Val);
            rows.Add(new("UInt64", FormatSpacedHex(le), FormatSpacedHex(be)));
        }

        if (double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out var dblVal))
        {
            BinaryPrimitives.WriteSingleLittleEndian(le, (float)dblVal);
            BinaryPrimitives.WriteSingleBigEndian(be, (float)dblVal);
            rows.Add(new("Float32", FormatSpacedHex(le[..4]), FormatSpacedHex(be[..4])));

            BinaryPrimitives.WriteDoubleLittleEndian(le, dblVal);
            BinaryPrimitives.WriteDoubleBigEndian(be, dblVal);
            rows.Add(new("Double64", FormatSpacedHex(le), FormatSpacedHex(be)));
        }

        return rows;
    }

    /// <summary>
    /// 将 Unix 秒/毫秒时间戳（支持十进制或 0x 十六进制）解析为 DateTimeOffset。
    /// </summary>
    public static bool TryParseUnixTimestamp(string? input, bool? forceMilliseconds, out DateTimeOffset result, out bool detectedMilliseconds)
    {
        result = default;
        detectedMilliseconds = false;
        if (string.IsNullOrWhiteSpace(input))
        {
            return false;
        }

        var text = input.Trim();
        long raw;
        if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            if (!long.TryParse(text[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out raw))
            {
                return false;
            }
        }
        else if (!long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out raw))
        {
            return false;
        }

        detectedMilliseconds = forceMilliseconds ?? (Math.Abs(raw) >= 100_000_000_000L);
        try
        {
            result = detectedMilliseconds
                ? DateTimeOffset.FromUnixTimeMilliseconds(raw)
                : DateTimeOffset.FromUnixTimeSeconds(raw);
            return true;
        }
        catch (ArgumentOutOfRangeException)
        {
            return false;
        }
    }

    public static JsonFormatResult FormatJson(string? input, bool indented)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            return new JsonFormatResult(false, string.Empty, "请先粘贴 JSON 内容。");
        }

        try
        {
            using var doc = JsonDocument.Parse(input, new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip
            });

            var formatted = JsonSerializer.Serialize(doc.RootElement, new JsonSerializerOptions
            {
                WriteIndented = indented,
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
            });

            return new JsonFormatResult(true, formatted, null);
        }
        catch (JsonException ex)
        {
            var line = ex.LineNumber.HasValue ? (int)ex.LineNumber.Value + 1 : (int?)null;
            var col = ex.BytePositionInLine.HasValue ? (int)ex.BytePositionInLine.Value + 1 : (int?)null;
            var rawDetail = StripJsonLocationSuffix(ex.Message);
            var friendly = TranslateJsonError(rawDetail);
            var loc = line.HasValue
                ? (col.HasValue ? $"第 {line.Value} 行，第 {col.Value} 列" : $"第 {line.Value} 行")
                : "位置未知";
            return new JsonFormatResult(
                Success: false,
                Output: input,
                ErrorMessage: $"JSON 语法错误（{loc}）：{friendly}",
                ErrorLine: line,
                ErrorColumn: col,
                RawErrorDetail: rawDetail);
        }
    }

    private static string StripJsonLocationSuffix(string message)
    {
        var idx = message.IndexOf(" LineNumber:", StringComparison.OrdinalIgnoreCase);
        return idx > 0 ? message[..idx].Trim() : message.Trim();
    }

    private static string TranslateJsonError(string raw)
    {
        if (raw.Contains("Expected depth to be zero", StringComparison.OrdinalIgnoreCase) ||
            raw.Contains("open JSON object or array", StringComparison.OrdinalIgnoreCase))
        {
            return "缺少闭合括号（可能漏写了 } 或 ]）";
        }

        if (raw.Contains("invalid start of a value", StringComparison.OrdinalIgnoreCase))
        {
            return "此处的值开头非法（检查是否缺少引号、值或多了多余符号）";
        }

        if (raw.Contains("invalid after a value", StringComparison.OrdinalIgnoreCase) ||
            raw.Contains("Expected either ',' or", StringComparison.OrdinalIgnoreCase))
        {
            return "值后面语法错误（可能漏写了逗号 , 或闭合括号 } / ]）";
        }

        if (raw.Contains("invalid after a property name", StringComparison.OrdinalIgnoreCase) ||
            raw.Contains("Expected ':'", StringComparison.OrdinalIgnoreCase))
        {
            return "属性名后面缺少冒号 :";
        }

        if (raw.Contains("invalid start of a property name", StringComparison.OrdinalIgnoreCase))
        {
            return "属性名必须用双引号 \"\" 包裹，或此处多了非法字符";
        }

        if (raw.Contains("Expected end of data", StringComparison.OrdinalIgnoreCase) ||
            raw.Contains("after a single JSON value", StringComparison.OrdinalIgnoreCase))
        {
            return "JSON 结束后仍有多余字符（可能多写了 } 或拼接了两段 JSON）";
        }

        if (raw.Contains("invalid end of data", StringComparison.OrdinalIgnoreCase) ||
            raw.Contains("reached the end of data", StringComparison.OrdinalIgnoreCase))
        {
            return "JSON 内容不完整，提前结束（可能字符串未闭合或缺少结尾括号）";
        }

        return raw;
    }

    public static string EscapeJsonString(string? input) =>
        JsonSerializer.Serialize(input ?? string.Empty, new JsonSerializerOptions
        {
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        });

    public static JsonFormatResult UnescapeJsonString(string? input)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            return new JsonFormatResult(false, string.Empty, "内容为空。");
        }

        var trimmed = input.Trim();
        try
        {
            var toParse = trimmed.StartsWith('"') && trimmed.EndsWith('"')
                ? trimmed
                : $"\"{trimmed}\"";
            var unescaped = JsonSerializer.Deserialize<string>(toParse) ?? string.Empty;
            return new JsonFormatResult(true, unescaped, null);
        }
        catch (JsonException ex)
        {
            return new JsonFormatResult(false, input, $"去转义失败：{ex.Message}");
        }
    }

    public static (string BigEndianHex, string LittleEndianHex) FormatEndianHex(uint value, int byteSize)
    {
        Span<byte> be = stackalloc byte[4];
        Span<byte> le = stackalloc byte[4];

        switch (byteSize)
        {
            case 1:
                var b = unchecked((byte)value);
                var single = b.ToString("X2", CultureInfo.InvariantCulture);
                return (single, single);
            case 2:
                var u16 = unchecked((ushort)value);
                BinaryPrimitives.WriteUInt16BigEndian(be, u16);
                BinaryPrimitives.WriteUInt16LittleEndian(le, u16);
                return (FormatSpacedHex(be[..2]), FormatSpacedHex(le[..2]));
            default:
                BinaryPrimitives.WriteUInt32BigEndian(be, value);
                BinaryPrimitives.WriteUInt32LittleEndian(le, value);
                return (FormatSpacedHex(be), FormatSpacedHex(le));
        }
    }

    public static uint ReverseByteOrder32(uint value) => BinaryPrimitives.ReverseEndianness(value);
}
