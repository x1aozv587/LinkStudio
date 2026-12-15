using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using LinkStudio.Core.Helper;

namespace LinkStudio.Core.Protocols.Custom
{
    public sealed record ProtocolEncodeResult(
        bool Success,
        byte[] Bytes,
        string HexPreview,
        string? ErrorMessage);

    /// <summary>
    /// 通用协议反向编码器（TX）：复用同一份 .lp 协议规则自动完成封包、长度回填、位域打包与 CRC 计算，
    /// 保证发送封包与接收解包 100% 对称一致。
    /// </summary>
    public static class CustomProtocolEncoder
    {
        public static ProtocolEncodeResult EncodeBinary(
            CustomProtocolRule rule,
            int commandId,
            IReadOnlyDictionary<string, string>? fieldValues = null,
            ReadOnlySpan<byte> rawPayloadFallback = default)
        {
            ArgumentNullException.ThrowIfNull(rule);
            if (rule.Kind != CustomProtocolKind.BinaryFrame)
            {
                return Fail("当前规则不是二进制帧类型。");
            }

            // 二进制协议 2.0：若规则包含树状节点定义，直接走对称 BinaryTreeCodec 编码。
            if (rule.BinaryNodes.Count > 0)
            {
                return BinaryTreeCodec.Encode(rule.BinaryNodes, fieldValues);
            }

            var cmdRule = rule.CmdSize > 0
                ? rule.CommandRules.FirstOrDefault(c => c.CommandId == commandId)
                : rule.CommandRules.FirstOrDefault();

            byte[] payload;
            if (cmdRule is not null && cmdRule.Fields.Count > 0 && fieldValues is not null)
            {
                if (!TryBuildBinaryPayload(cmdRule.Fields, fieldValues, out payload, out var payloadError))
                {
                    return Fail(payloadError ?? "编码二进制载荷失败。");
                }
            }
            else if (!rawPayloadFallback.IsEmpty)
            {
                payload = rawPayloadFallback.ToArray();
            }
            else
            {
                payload = [];
            }

            var checksumSize = BinaryChecksum.GetSize(rule.ChecksumKind);
            var tailChecksum = rule.ChecksumAtEnd ? checksumSize : 0;
            var totalLen = rule.PayloadOffset + payload.Length + tailChecksum;
            if (totalLen <= 0 || totalLen > 4608)
            {
                return Fail($"封包总长度 {totalLen} 超出允许范围（1~4608 字节）。");
            }

            var frame = new byte[totalLen];

            // 1. 写入同步帧头
            var sync = CustomBinaryProtocolEngine.ParseSyncHeader(rule.SyncHeaderHex);
            if (sync.Length > 0)
            {
                if (sync.Length > frame.Length)
                {
                    return Fail("同步帧头长度超过总帧长。");
                }

                sync.CopyTo(frame, 0);
            }

            // 2. 写入帧头字段（若用户传入了对应值）
            if (rule.HeaderFields.Count > 0 && fieldValues is not null)
            {
                if (!TryWriteFieldsIntoBuffer(frame, rule.HeaderFields, fieldValues, out var headerErr))
                {
                    return Fail(headerErr ?? "写入帧头字段失败。");
                }
            }

            // 3. 写入命令字 cmd
            if (rule.CmdSize > 0)
            {
                if (!TryWriteUnsigned(frame, rule.CmdOffset, rule.CmdSize, isBigEndian: false, (uint)commandId))
                {
                    return Fail($"无法在偏移 {rule.CmdOffset} 处写入命令字。");
                }
            }

            // 4. 写入载荷长度（支持普通整字节长度与位域打包长度）
            if (rule.LengthSize > 0)
            {
                if (!TryWritePayloadLength(frame, rule, payload.Length))
                {
                    return Fail($"无法在偏移 {rule.LengthOffset} 处写入长度 {payload.Length}。");
                }
            }

            // 5. 写入载荷字节
            if (payload.Length > 0)
            {
                Buffer.BlockCopy(payload, 0, frame, rule.PayloadOffset, payload.Length);
            }

            // 6. 自动计算并回填校验和（与 ValidateChecksum 保持完全一致的区间与跳过逻辑）
            if (checksumSize > 0)
            {
                var checksumOffset = rule.ChecksumAtEnd ? frame.Length - checksumSize : rule.ChecksumOffset;
                if (checksumOffset < 0 || checksumOffset + checksumSize > frame.Length)
                {
                    return Fail($"校验和偏移 {checksumOffset} 越界。");
                }

                uint checksumValue;
                if (rule.ChecksumStartOffset.HasValue || rule.ChecksumEndOffset.HasValue)
                {
                    var start = Math.Clamp(rule.ChecksumStartOffset ?? 0, 0, frame.Length);
                    var rawEnd = rule.ChecksumEndOffset.HasValue
                        ? (rule.ChecksumEndOffset.Value < 0 ? frame.Length + rule.ChecksumEndOffset.Value : rule.ChecksumEndOffset.Value)
                        : frame.Length;
                    var end = Math.Clamp(rawEnd, start, frame.Length);
                    var slice = frame.AsSpan(start, end - start);
                    var relSkip = checksumOffset >= start && checksumOffset + checksumSize <= end
                        ? checksumOffset - start
                        : -1;
                    checksumValue = BinaryChecksum.ComputeUInt32(slice, rule.ChecksumKind, relSkip, relSkip >= 0 ? checksumSize : 0);
                }
                else
                {
                    checksumValue = BinaryChecksum.ComputeUInt32(frame, rule.ChecksumKind, checksumOffset, checksumSize);
                }

                if (!TryWriteUnsigned(frame, checksumOffset, checksumSize, rule.ChecksumIsBigEndian, checksumValue))
                {
                    return Fail("回填校验和失败。");
                }
            }

            var hex = BitConverter.ToString(frame).Replace("-", " ", StringComparison.Ordinal);
            return new ProtocolEncodeResult(true, frame, hex, null);
        }

        public static ProtocolEncodeResult EncodeTextDelimited(
            CustomProtocolRule rule,
            IReadOnlyDictionary<string, string> fieldValues,
            bool appendCrLf = true)
        {
            ArgumentNullException.ThrowIfNull(rule);
            if (rule.Kind != CustomProtocolKind.TextDelimited)
            {
                return Fail("当前规则不是文本分隔类型。");
            }

            var sb = new StringBuilder();
            if (!string.IsNullOrEmpty(rule.LinePrefix))
            {
                sb.Append(rule.LinePrefix);
            }

            for (var i = 0; i < rule.TextColumns.Count; i++)
            {
                var col = rule.TextColumns[i];
                var val = fieldValues.TryGetValue(col.Key, out var v) ? v ?? string.Empty : string.Empty;
                sb.Append(val);

                if (!string.IsNullOrEmpty(col.EndDelimiter))
                {
                    sb.Append(col.EndDelimiter);
                }
                else if (i < rule.TextColumns.Count - 1 && !string.IsNullOrEmpty(rule.Delimiter))
                {
                    sb.Append(rule.Delimiter);
                }
            }

            if (appendCrLf)
            {
                sb.Append("\r\n");
            }

            var bytes = Encoding.UTF8.GetBytes(sb.ToString());
            var hex = BitConverter.ToString(bytes).Replace("-", " ", StringComparison.Ordinal);
            return new ProtocolEncodeResult(true, bytes, hex, null);
        }

        private static bool TryBuildBinaryPayload(
            IReadOnlyList<BinaryFieldRule> fields,
            IReadOnlyDictionary<string, string> values,
            out byte[] payload,
            out string? error)
        {
            payload = [];
            error = null;

            var requiredLen = 0;
            var preparedBytes = new Dictionary<int, byte[]>();

            for (var i = 0; i < fields.Count; i++)
            {
                var f = fields[i];
                if (f.Offset < 0)
                {
                    continue;
                }

                values.TryGetValue(f.Key, out var rawText);
                rawText ??= string.Empty;

                var endOffset = f.Offset;
                switch (f.DataType)
                {
                    case BinaryFieldType.UInt8:
                    case BinaryFieldType.Int8:
                        endOffset = f.Offset + 1;
                        break;
                    case BinaryFieldType.UInt16:
                    case BinaryFieldType.Int16:
                        endOffset = f.Offset + 2;
                        break;
                    case BinaryFieldType.UInt32:
                    case BinaryFieldType.Int32:
                    case BinaryFieldType.Float32:
                        endOffset = f.Offset + 4;
                        break;
                    case BinaryFieldType.Utf8String:
                        var fixedLen = Math.Max(0, f.Length);
                        endOffset = f.Offset + fixedLen;
                        break;
                    case BinaryFieldType.RestUtf8:
                        var utf8 = Encoding.UTF8.GetBytes(rawText);
                        preparedBytes[i] = utf8;
                        endOffset = f.Offset + utf8.Length;
                        break;
                    case BinaryFieldType.HexBytes:
                        byte[] hexArr;
                        if (string.IsNullOrWhiteSpace(rawText))
                        {
                            hexArr = f.Length > 0 ? new byte[f.Length] : [];
                        }
                        else if (!DataHelper.TryParseHex(rawText, out hexArr, out var hexErr))
                        {
                            error = $"字段 {f.Key} 的 HEX 格式无效：{hexErr}";
                            return false;
                        }

                        var targetLen = f.Length > 0 ? f.Length : hexArr.Length;
                        preparedBytes[i] = hexArr;
                        endOffset = f.Offset + targetLen;
                        break;
                    case BinaryFieldType.BitField:
                        var bitOffset = Math.Clamp(f.BitOffset, 0, 31);
                        var bitLen = Math.Clamp(f.BitLength <= 0 ? 1 : f.BitLength, 1, 32);
                        var minBytes = (bitOffset + bitLen + 7) / 8;
                        var containerBytes = f.Length is >= 1 and <= 4 ? Math.Max(f.Length, minBytes) : minBytes;
                        endOffset = f.Offset + containerBytes;
                        break;
                }

                if (endOffset > requiredLen)
                {
                    requiredLen = endOffset;
                }
            }

            if (requiredLen > 4096)
            {
                error = $"载荷长度 {requiredLen} 超出上限（4096 字节）。";
                return false;
            }

            payload = new byte[requiredLen];
            for (var i = 0; i < fields.Count; i++)
            {
                var f = fields[i];
                if (f.Offset < 0)
                {
                    continue;
                }

                values.TryGetValue(f.Key, out var rawText);
                rawText ??= string.Empty;

                if (f.DataType == BinaryFieldType.RestUtf8)
                {
                    var utf8 = preparedBytes[i];
                    Buffer.BlockCopy(utf8, 0, payload, f.Offset, utf8.Length);
                    continue;
                }

                if (f.DataType == BinaryFieldType.HexBytes)
                {
                    var hexArr = preparedBytes[i];
                    var copyLen = f.Length > 0 ? Math.Min(f.Length, hexArr.Length) : hexArr.Length;
                    Buffer.BlockCopy(hexArr, 0, payload, f.Offset, copyLen);
                    continue;
                }

                if (!TryWriteSingleField(payload, f, rawText, out error))
                {
                    return false;
                }
            }

            return true;
        }

        private static bool TryWriteFieldsIntoBuffer(
            byte[] buffer,
            IReadOnlyList<BinaryFieldRule> fields,
            IReadOnlyDictionary<string, string> values,
            out string? error)
        {
            error = null;
            for (var i = 0; i < fields.Count; i++)
            {
                var f = fields[i];
                if (!values.TryGetValue(f.Key, out var rawText) || string.IsNullOrWhiteSpace(rawText))
                {
                    continue;
                }

                if (!TryWriteSingleField(buffer, f, rawText, out error))
                {
                    return false;
                }
            }

            return true;
        }

        private static bool TryWriteSingleField(byte[] buffer, BinaryFieldRule f, string rawText, out string? error)
        {
            error = null;
            var span = buffer.AsSpan();
            switch (f.DataType)
            {
                case BinaryFieldType.Utf8String:
                    if (f.Length > 0 && f.Offset + f.Length <= buffer.Length)
                    {
                        var bytes = Encoding.UTF8.GetBytes(rawText);
                        Buffer.BlockCopy(bytes, 0, buffer, f.Offset, Math.Min(f.Length, bytes.Length));
                    }
                    return true;

                case BinaryFieldType.BitField:
                    if (!TryParseNumericInput(f, rawText, out var bitDouble, out error))
                    {
                        return false;
                    }

                    var bitOffset = Math.Clamp(f.BitOffset, 0, 31);
                    var bitLen = Math.Clamp(f.BitLength <= 0 ? 1 : f.BitLength, 1, 32);
                    var minBytes = (bitOffset + bitLen + 7) / 8;
                    var byteCount = f.Length is >= 1 and <= 4 ? Math.Max(f.Length, minBytes) : minBytes;
                    if (f.Offset + byteCount > buffer.Length)
                    {
                        error = $"位域字段 {f.Key} 偏移越界。";
                        return false;
                    }

                    ulong existing = 0;
                    if (f.IsBigEndian)
                    {
                        for (var b = 0; b < byteCount; b++)
                        {
                            existing = (existing << 8) | buffer[f.Offset + b];
                        }
                    }
                    else
                    {
                        for (var b = 0; b < byteCount; b++)
                        {
                            existing |= (ulong)buffer[f.Offset + b] << (b * 8);
                        }
                    }

                    var mask = bitLen == 32 ? 0xFFFF_FFFFUL : (1UL << bitLen) - 1UL;
                    var valBits = ((ulong)Math.Max(0L, (long)Math.Round(bitDouble)) & mask) << bitOffset;
                    var merged = (existing & ~(mask << bitOffset)) | valBits;

                    if (f.IsBigEndian)
                    {
                        for (var b = byteCount - 1; b >= 0; b--)
                        {
                            buffer[f.Offset + b] = (byte)(merged & 0xFF);
                            merged >>= 8;
                        }
                    }
                    else
                    {
                        for (var b = 0; b < byteCount; b++)
                        {
                            buffer[f.Offset + b] = (byte)(merged & 0xFF);
                            merged >>= 8;
                        }
                    }
                    return true;

                case BinaryFieldType.UInt8:
                case BinaryFieldType.Int8:
                case BinaryFieldType.UInt16:
                case BinaryFieldType.Int16:
                case BinaryFieldType.UInt32:
                case BinaryFieldType.Int32:
                case BinaryFieldType.Float32:
                    if (!TryParseNumericInput(f, rawText, out var num, out error))
                    {
                        return false;
                    }

                    // 反向还原缩放因子（例如 Scale = 0.001 时，输入 -1.25 写入 -1250）。
                    var raw = f.Scale is > 0 or < 0 ? num / f.Scale : num;
                    switch (f.DataType)
                    {
                        case BinaryFieldType.UInt8 when f.Offset < buffer.Length:
                            buffer[f.Offset] = (byte)Math.Clamp(Math.Round(raw), 0, byte.MaxValue);
                            break;
                        case BinaryFieldType.Int8 when f.Offset < buffer.Length:
                            buffer[f.Offset] = unchecked((byte)(sbyte)Math.Clamp(Math.Round(raw), sbyte.MinValue, sbyte.MaxValue));
                            break;
                        case BinaryFieldType.UInt16 when f.Offset + 2 <= buffer.Length:
                            var u16 = (ushort)Math.Clamp(Math.Round(raw), 0, ushort.MaxValue);
                            if (f.IsBigEndian) BinaryPrimitives.WriteUInt16BigEndian(span.Slice(f.Offset, 2), u16);
                            else BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(f.Offset, 2), u16);
                            break;
                        case BinaryFieldType.Int16 when f.Offset + 2 <= buffer.Length:
                            var i16 = (short)Math.Clamp(Math.Round(raw), short.MinValue, short.MaxValue);
                            if (f.IsBigEndian) BinaryPrimitives.WriteInt16BigEndian(span.Slice(f.Offset, 2), i16);
                            else BinaryPrimitives.WriteInt16LittleEndian(span.Slice(f.Offset, 2), i16);
                            break;
                        case BinaryFieldType.UInt32 when f.Offset + 4 <= buffer.Length:
                            var u32 = (uint)Math.Clamp(Math.Round(raw), 0, uint.MaxValue);
                            if (f.IsBigEndian) BinaryPrimitives.WriteUInt32BigEndian(span.Slice(f.Offset, 4), u32);
                            else BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(f.Offset, 4), u32);
                            break;
                        case BinaryFieldType.Int32 when f.Offset + 4 <= buffer.Length:
                            var i32 = (int)Math.Clamp(Math.Round(raw), int.MinValue, int.MaxValue);
                            if (f.IsBigEndian) BinaryPrimitives.WriteInt32BigEndian(span.Slice(f.Offset, 4), i32);
                            else BinaryPrimitives.WriteInt32LittleEndian(span.Slice(f.Offset, 4), i32);
                            break;
                        case BinaryFieldType.Float32 when f.Offset + 4 <= buffer.Length:
                            if (f.IsBigEndian) BinaryPrimitives.WriteSingleBigEndian(span.Slice(f.Offset, 4), (float)raw);
                            else BinaryPrimitives.WriteSingleLittleEndian(span.Slice(f.Offset, 4), (float)raw);
                            break;
                    }
                    return true;
            }

            return true;
        }

        private static bool TryParseNumericInput(BinaryFieldRule field, string rawText, out double value, out string? error)
        {
            error = null;
            value = 0;
            var trimmed = rawText.Trim();
            if (string.IsNullOrEmpty(trimmed))
            {
                return true;
            }

            // 优先支持反向匹配 EnumMap 枚举标签（例如输入 "ON" 或 "ERROR" 自动还原对应整数值）。
            if (field.EnumMap.Count > 0)
            {
                foreach (var kv in field.EnumMap)
                {
                    if (string.Equals(kv.Value, trimmed, StringComparison.OrdinalIgnoreCase)
                        && double.TryParse(kv.Key, NumberStyles.Float, CultureInfo.InvariantCulture, out value))
                    {
                        return true;
                    }
                }
            }

            if (trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
                && long.TryParse(trimmed[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var hexNum))
            {
                value = hexNum;
                return true;
            }

            if (double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out value))
            {
                return true;
            }

            error = $"字段 {field.Key} 的数值格式无效：「{rawText}」。";
            return false;
        }

        private static bool TryWritePayloadLength(byte[] frame, CustomProtocolRule rule, int payloadLength)
        {
            if (rule.LengthBitLength > 0)
            {
                if (!CustomBinaryProtocolEngine.TryReadUnsigned(frame, rule.LengthOffset, rule.LengthSize, rule.LengthIsBigEndian, out var existing))
                {
                    return false;
                }

                var bitOffset = Math.Clamp(rule.LengthBitOffset, 0, 31);
                var bitLen = Math.Clamp(rule.LengthBitLength, 1, 31);
                var mask = (1 << bitLen) - 1;
                var merged = (existing & ~(mask << bitOffset)) | ((payloadLength & mask) << bitOffset);
                return TryWriteUnsigned(frame, rule.LengthOffset, rule.LengthSize, rule.LengthIsBigEndian, (uint)merged);
            }

            return TryWriteUnsigned(frame, rule.LengthOffset, rule.LengthSize, rule.LengthIsBigEndian, (uint)payloadLength);
        }

        private static bool TryWriteUnsigned(byte[] frame, int offset, int size, bool isBigEndian, uint value)
        {
            if (offset < 0 || size <= 0 || offset + size > frame.Length)
            {
                return false;
            }

            var slice = frame.AsSpan(offset, size);
            switch (size)
            {
                case 1:
                    slice[0] = (byte)(value & 0xFF);
                    return true;
                case 2:
                    if (isBigEndian) BinaryPrimitives.WriteUInt16BigEndian(slice, (ushort)(value & 0xFFFF));
                    else BinaryPrimitives.WriteUInt16LittleEndian(slice, (ushort)(value & 0xFFFF));
                    return true;
                case 4:
                    if (isBigEndian) BinaryPrimitives.WriteUInt32BigEndian(slice, value);
                    else BinaryPrimitives.WriteUInt32LittleEndian(slice, value);
                    return true;
                default:
                    return false;
            }
        }

        private static ProtocolEncodeResult Fail(string message) =>
            new(false, [], string.Empty, message);
    }
}
