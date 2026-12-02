using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using LinkStudio.Core.Bus;
using LinkStudio.Core.Helper;

namespace LinkStudio.Core.Protocols.Custom
{
    /// <summary>
    /// 通用二进制协议引擎：包含抗断包/粘包/脏字节滑动同步的 BinaryFramer 与按 cmd 路由解包的 ConfigurableBinaryParser。
    /// </summary>
    public static class CustomBinaryProtocolEngine
    {
        public static byte[] ParseSyncHeader(string? syncHeaderHex)
        {
            if (string.IsNullOrWhiteSpace(syncHeaderHex))
            {
                return [];
            }

            return DataHelper.TryParseHex(syncHeaderHex, out var bytes, out _) ? bytes : [];
        }

        public static bool TryReadUnsigned(ReadOnlySpan<byte> data, int offset, int size, bool isBigEndian, out int value)
        {
            value = 0;
            if (offset < 0 || size <= 0 || offset + size > data.Length)
            {
                return false;
            }

            var slice = data.Slice(offset, size);
            switch (size)
            {
                case 1:
                    value = slice[0];
                    return true;
                case 2:
                    value = isBigEndian
                        ? BinaryPrimitives.ReadUInt16BigEndian(slice)
                        : BinaryPrimitives.ReadUInt16LittleEndian(slice);
                    return true;
                case 4:
                    var u32 = isBigEndian
                        ? BinaryPrimitives.ReadUInt32BigEndian(slice)
                        : BinaryPrimitives.ReadUInt32LittleEndian(slice);
                    if (u32 > int.MaxValue)
                    {
                        return false;
                    }

                    value = (int)u32;
                    return true;
                default:
                    return false;
            }
        }

        public static bool ValidateChecksum(CustomProtocolRule rule, ReadOnlySpan<byte> frame)
        {
            var checksumSize = BinaryChecksum.GetSize(rule.ChecksumKind);
            if (checksumSize == 0)
            {
                return true;
            }

            var checksumOffset = rule.ChecksumAtEnd ? frame.Length - checksumSize : rule.ChecksumOffset;
            if (!TryReadUnsigned(frame, checksumOffset, checksumSize, rule.ChecksumIsBigEndian, out var expected))
            {
                return false;
            }

            var actual = BinaryChecksum.Compute(frame, rule.ChecksumKind, checksumOffset, checksumSize);
            return actual == expected;
        }

        public static void ExtractFields(
            ReadOnlySpan<byte> payload,
            IReadOnlyList<BinaryFieldRule> fieldRules,
            List<ParsedField> destination)
        {
            foreach (var field in fieldRules)
            {
                if (string.IsNullOrWhiteSpace(field.Key) || field.Offset < 0 || field.Offset >= payload.Length)
                {
                    continue;
                }

                switch (field.DataType)
                {
                    case BinaryFieldType.UInt8:
                        AddNumericOrEnum(destination, field, payload[field.Offset]);
                        break;

                    case BinaryFieldType.Int8:
                        AddNumericOrEnum(destination, field, (sbyte)payload[field.Offset]);
                        break;

                    case BinaryFieldType.UInt16 when field.Offset + 2 <= payload.Length:
                        AddNumericOrEnum(destination, field, field.IsBigEndian
                            ? BinaryPrimitives.ReadUInt16BigEndian(payload.Slice(field.Offset, 2))
                            : BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(field.Offset, 2)));
                        break;

                    case BinaryFieldType.Int16 when field.Offset + 2 <= payload.Length:
                        AddNumericOrEnum(destination, field, field.IsBigEndian
                            ? BinaryPrimitives.ReadInt16BigEndian(payload.Slice(field.Offset, 2))
                            : BinaryPrimitives.ReadInt16LittleEndian(payload.Slice(field.Offset, 2)));
                        break;

                    case BinaryFieldType.UInt32 when field.Offset + 4 <= payload.Length:
                        AddNumericOrEnum(destination, field, field.IsBigEndian
                            ? BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(field.Offset, 4))
                            : BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(field.Offset, 4)));
                        break;

                    case BinaryFieldType.Int32 when field.Offset + 4 <= payload.Length:
                        AddNumericOrEnum(destination, field, field.IsBigEndian
                            ? BinaryPrimitives.ReadInt32BigEndian(payload.Slice(field.Offset, 4))
                            : BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(field.Offset, 4)));
                        break;

                    case BinaryFieldType.Float32 when field.Offset + 4 <= payload.Length:
                        var f32 = field.IsBigEndian
                            ? BinaryPrimitives.ReadSingleBigEndian(payload.Slice(field.Offset, 4))
                            : BinaryPrimitives.ReadSingleLittleEndian(payload.Slice(field.Offset, 4));
                        if (float.IsFinite(f32))
                        {
                            AddNumericOrEnum(destination, field, f32);
                        }
                        break;

                    case BinaryFieldType.Utf8String when field.Length > 0 && field.Offset + field.Length <= payload.Length:
                        var fixedText = Encoding.UTF8.GetString(payload.Slice(field.Offset, field.Length)).TrimEnd('\0');
                        destination.Add(ParsedField.Text(field.Key, fixedText, field.Unit));
                        break;

                    case BinaryFieldType.RestUtf8:
                        var restText = Encoding.UTF8.GetString(payload[field.Offset..]).TrimEnd('\0', '\r', '\n');
                        destination.Add(ParsedField.Text(field.Key, restText, field.Unit));
                        break;

                    case BinaryFieldType.HexBytes:
                        var len = field.Length > 0
                            ? Math.Min(field.Length, payload.Length - field.Offset)
                            : payload.Length - field.Offset;
                        var hex = Convert.ToHexString(payload.Slice(field.Offset, len));
                        destination.Add(ParsedField.Text(field.Key, hex, field.Unit));
                        break;

                    case BinaryFieldType.BitField:
                        if (TryReadBitField(payload, field, out var bitValue))
                        {
                            AddNumericOrEnum(destination, field, bitValue);
                        }
                        break;
                }
            }
        }

        private static bool TryReadBitField(ReadOnlySpan<byte> payload, BinaryFieldRule field, out ulong value)
        {
            value = 0;
            var bitOffset = Math.Clamp(field.BitOffset, 0, 31);
            var bitLength = Math.Clamp(field.BitLength <= 0 ? 1 : field.BitLength, 1, 32);
            if (bitOffset + bitLength > 32)
            {
                return false;
            }

            var minBytes = (bitOffset + bitLength + 7) / 8;
            var byteCount = field.Length is >= 1 and <= 4
                ? Math.Max(field.Length, minBytes)
                : minBytes;
            if (byteCount > 4 || field.Offset + byteCount > payload.Length)
            {
                return false;
            }

            ulong raw = 0;
            if (field.IsBigEndian)
            {
                for (var i = 0; i < byteCount; i++)
                {
                    raw = (raw << 8) | payload[field.Offset + i];
                }
            }
            else
            {
                for (var i = 0; i < byteCount; i++)
                {
                    raw |= (ulong)payload[field.Offset + i] << (i * 8);
                }
            }

            var mask = bitLength == 32 ? 0xFFFF_FFFFUL : (1UL << bitLength) - 1UL;
            value = (raw >> bitOffset) & mask;
            return true;
        }

        public static bool TryParseSampleHex(CustomProtocolRule rule, string hexText, out ParsedFrame? parsed)
        {
            parsed = null;
            if (rule.Kind != CustomProtocolKind.BinaryFrame
                || !DataHelper.TryParseHex(hexText, out var bytes, out _))
            {
                return false;
            }

            var parser = new ConfigurableBinaryParser([rule]);
            var framer = new BinaryFramer([rule]);
            var frames = framer.Feed(bytes, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), "sample");
            if (frames.Count == 0)
            {
                // 如果样包长度刚好是整帧但校验不通过，也允许直接走一次 parser 以便向用户反馈“校验失败”原因。
                return parser.TryParse(
                    new RawFrame("sample", PacketDirection.Rx, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), bytes),
                    out parsed);
            }

            return parser.TryParse(frames[0], out parsed);
        }

        private static void AddNumericOrEnum(List<ParsedField> destination, BinaryFieldRule field, double rawValue)
        {
            var rawIntKey = ((long)Math.Round(rawValue)).ToString(CultureInfo.InvariantCulture);
            if (field.EnumMap.Count > 0 && field.EnumMap.TryGetValue(rawIntKey, out var enumLabel))
            {
                destination.Add(ParsedField.Text(field.Key, enumLabel, field.Unit));
                return;
            }

            var scaled = field.Scale is > 0 or < 0 ? rawValue * field.Scale : rawValue;
            destination.Add(ParsedField.Number(field.Key, scaled, field.Unit));
        }
    }

    /// <summary>
    /// 面向二进制协议的流式切帧器：支持多条规则同时监听、帧头同步、长度读取与 CRC 校验滑动恢复。
    /// </summary>
    public sealed class BinaryFramer : IFramer
    {
        private const int MaxBufferBytes = 16 * 1024;
        private readonly Func<IReadOnlyList<CustomProtocolRule>> _rulesProvider;
        private readonly List<byte> _buffer = new(512);

        public BinaryFramer(Func<IReadOnlyList<CustomProtocolRule>> rulesProvider)
        {
            _rulesProvider = rulesProvider ?? throw new ArgumentNullException(nameof(rulesProvider));
        }

        public BinaryFramer(IReadOnlyList<CustomProtocolRule> rules)
            : this(() => rules)
        {
        }

        public void Feed(RawDataPacket packet, List<RawFrame> output)
        {
            if (packet.Direction != PacketDirection.Rx || packet.Payload.IsEmpty)
            {
                return;
            }

            var frames = Feed(packet.Payload.Span, packet.TimestampMs, packet.ChannelId);
            for (var i = 0; i < frames.Count; i++)
            {
                output.Add(frames[i]);
            }
        }

        public IReadOnlyList<RawFrame> Feed(ReadOnlySpan<byte> chunk, long timestampMs, string channelId)
        {
            var binaryRules = _rulesProvider()
                .Where(r => r.Enabled && r.Kind == CustomProtocolKind.BinaryFrame)
                .ToArray();
            if (binaryRules.Length == 0 || chunk.Length == 0)
            {
                return [];
            }

            for (var i = 0; i < chunk.Length; i++)
            {
                _buffer.Add(chunk[i]);
            }

            if (_buffer.Count > MaxBufferBytes)
            {
                _buffer.RemoveRange(0, _buffer.Count - MaxBufferBytes);
            }

            var frames = new List<RawFrame>();
            var cursor = 0;

            while (cursor < _buffer.Count)
            {
                var remainingCount = _buffer.Count - cursor;
                var matchedFrameLen = 0;
                var needMoreBytes = false;

                var span = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_buffer)[cursor..];
                for (var rIdx = 0; rIdx < binaryRules.Length; rIdx++)
                {
                    var rule = binaryRules[rIdx];
                    var sync = CustomBinaryProtocolEngine.ParseSyncHeader(rule.SyncHeaderHex);
                    if (sync.Length > 0)
                    {
                        if (span.Length < sync.Length)
                        {
                            needMoreBytes = true;
                            continue;
                        }

                        if (!span[..sync.Length].SequenceEqual(sync))
                        {
                            continue;
                        }
                    }

                    var minHeader = Math.Max(rule.PayloadOffset, rule.LengthOffset + rule.LengthSize);
                    if (span.Length < minHeader)
                    {
                        needMoreBytes = true;
                        continue;
                    }

                    if (!CustomBinaryProtocolEngine.TryReadUnsigned(
                            span, rule.LengthOffset, rule.LengthSize, rule.LengthIsBigEndian, out var payloadLen)
                        || payloadLen < 0
                        || payloadLen > 4096)
                    {
                        continue;
                    }

                    var tailChecksum = rule.ChecksumAtEnd ? BinaryChecksum.GetSize(rule.ChecksumKind) : 0;
                    var totalLen = rule.PayloadOffset + payloadLen + tailChecksum;
                    if (totalLen <= 0 || totalLen > 4608)
                    {
                        continue;
                    }

                    if (span.Length < totalLen)
                    {
                        needMoreBytes = true;
                        continue;
                    }

                    var candidate = span[..totalLen];
                    if (CustomBinaryProtocolEngine.ValidateChecksum(rule, candidate))
                    {
                        matchedFrameLen = totalLen;
                        break;
                    }
                }

                if (matchedFrameLen > 0)
                {
                    var frameBytes = new byte[matchedFrameLen];
                    _buffer.CopyTo(cursor, frameBytes, 0, matchedFrameLen);
                    frames.Add(new RawFrame(channelId, PacketDirection.Rx, timestampMs, frameBytes));
                    cursor += matchedFrameLen;
                }
                else if (needMoreBytes)
                {
                    // 当前起始位置可能是一帧尚未收全的数据，等待下一包补齐。
                    break;
                }
                else
                {
                    // 既不匹配帧头也未通过校验，向后滑 1 字节继续寻找下一帧。
                    cursor++;
                }
            }

            if (cursor > 0)
            {
                _buffer.RemoveRange(0, cursor);
            }

            return frames;
        }

        public void Reset() => _buffer.Clear();
    }

    /// <summary>
    /// 通用可配置二进制协议解析器：按命中的 BinaryFrame 规则与 cmd 路由规则解出标准 ParsedFrame。
    /// </summary>
    public sealed class ConfigurableBinaryParser : IProtocolParser
    {
        private readonly Func<IReadOnlyList<CustomProtocolRule>> _rulesProvider;

        public ConfigurableBinaryParser(Func<IReadOnlyList<CustomProtocolRule>> rulesProvider)
        {
            _rulesProvider = rulesProvider ?? throw new ArgumentNullException(nameof(rulesProvider));
        }

        public ConfigurableBinaryParser(IReadOnlyList<CustomProtocolRule> rules)
            : this(() => rules)
        {
        }

        public string Name => "CustomBinary";

        public bool TryParse(RawFrame frame, out ParsedFrame? parsed)
        {
            parsed = null;
            var span = frame.Payload.Span;
            var rules = _rulesProvider();

            for (var i = 0; i < rules.Count; i++)
            {
                var rule = rules[i];
                if (!rule.Enabled || rule.Kind != CustomProtocolKind.BinaryFrame)
                {
                    continue;
                }

                var sync = CustomBinaryProtocolEngine.ParseSyncHeader(rule.SyncHeaderHex);
                if (sync.Length > 0 && (span.Length < sync.Length || !span[..sync.Length].SequenceEqual(sync)))
                {
                    continue;
                }

                if (!CustomBinaryProtocolEngine.TryReadUnsigned(
                        span, rule.LengthOffset, rule.LengthSize, rule.LengthIsBigEndian, out var payloadLen))
                {
                    continue;
                }

                var tailChecksum = rule.ChecksumAtEnd ? BinaryChecksum.GetSize(rule.ChecksumKind) : 0;
                var expectedTotal = rule.PayloadOffset + payloadLen + tailChecksum;
                if (span.Length != expectedTotal)
                {
                    continue;
                }

                var rawHex = BitConverter.ToString(span.ToArray()).Replace("-", " ", StringComparison.Ordinal);
                if (!CustomBinaryProtocolEngine.ValidateChecksum(rule, span))
                {
                    parsed = new ParsedFrame(
                        ProtocolName: rule.Name,
                        FrameType: "CRC_ERR",
                        TimestampMs: frame.TimestampMs,
                        ChannelId: frame.ChannelId,
                        RawText: rawHex,
                        IsValid: false,
                        ErrorMessage: $"{rule.ChecksumKind} 校验失败",
                        Fields: []);
                    return true;
                }

                if (!CustomBinaryProtocolEngine.TryReadUnsigned(span, rule.CmdOffset, rule.CmdSize, false, out var cmdId))
                {
                    continue;
                }

                var cmdRule = rule.CommandRules.FirstOrDefault(c => c.CommandId == cmdId);
                var payload = span.Slice(rule.PayloadOffset, payloadLen);
                var fields = new List<ParsedField>
                {
                    ParsedField.Text("frame.cmd", $"0x{cmdId:X2}")
                };

                if (cmdRule is not null)
                {
                    CustomBinaryProtocolEngine.ExtractFields(payload, cmdRule.Fields, fields);
                }
                else
                {
                    fields.Add(ParsedField.Text("frame.payload", Convert.ToHexString(payload)));
                }

                parsed = new ParsedFrame(
                    ProtocolName: string.IsNullOrWhiteSpace(rule.Name) ? "CustomBinary" : rule.Name,
                    FrameType: string.IsNullOrWhiteSpace(cmdRule?.Name) ? $"CMD 0x{cmdId:X2}" : cmdRule.Name,
                    TimestampMs: frame.TimestampMs,
                    ChannelId: frame.ChannelId,
                    RawText: rawHex,
                    IsValid: true,
                    ErrorMessage: null,
                    Fields: fields);
                return true;
            }

            return false;
        }
    }
}
