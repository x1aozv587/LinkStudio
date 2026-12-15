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

        public static bool TryReadPayloadLength(CustomProtocolRule rule, ReadOnlySpan<byte> data, out int length)
        {
            length = 0;
            if (!TryReadUnsigned(data, rule.LengthOffset, rule.LengthSize, rule.LengthIsBigEndian, out var raw))
            {
                return false;
            }

            if (rule.LengthBitLength > 0)
            {
                var bitOffset = Math.Clamp(rule.LengthBitOffset, 0, 31);
                var bitLength = Math.Clamp(rule.LengthBitLength, 1, 31);
                var mask = (1 << bitLength) - 1;
                length = (raw >> bitOffset) & mask;
            }
            else
            {
                length = raw;
            }

            return true;
        }

        public static bool TryReadUnsignedUInt32(ReadOnlySpan<byte> data, int offset, int size, bool isBigEndian, out uint value)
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
                    value = isBigEndian
                        ? BinaryPrimitives.ReadUInt32BigEndian(slice)
                        : BinaryPrimitives.ReadUInt32LittleEndian(slice);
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
            if (!TryReadUnsignedUInt32(frame, checksumOffset, checksumSize, rule.ChecksumIsBigEndian, out var expected))
            {
                return false;
            }

            uint actual;
            if (rule.ChecksumStartOffset.HasValue || rule.ChecksumEndOffset.HasValue)
            {
                var start = Math.Clamp(rule.ChecksumStartOffset ?? 0, 0, frame.Length);
                var rawEnd = rule.ChecksumEndOffset.HasValue
                    ? (rule.ChecksumEndOffset.Value < 0 ? frame.Length + rule.ChecksumEndOffset.Value : rule.ChecksumEndOffset.Value)
                    : frame.Length;
                var end = Math.Clamp(rawEnd, start, frame.Length);
                var slice = frame.Slice(start, end - start);
                var relSkip = checksumOffset >= start && checksumOffset + checksumSize <= end
                    ? checksumOffset - start
                    : -1;
                actual = BinaryChecksum.ComputeUInt32(slice, rule.ChecksumKind, relSkip, relSkip >= 0 ? checksumSize : 0);
            }
            else
            {
                actual = BinaryChecksum.ComputeUInt32(frame, rule.ChecksumKind, checksumOffset, checksumSize);
            }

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

        public static bool TryParseSampleHex(CustomProtocolRule rule, string hexText, out ParsedFrame? parsed) =>
            TryParseSampleHex(rule, [rule], hexText, out parsed);

        public static bool TryParseSampleHex(
            CustomProtocolRule rule,
            IReadOnlyList<CustomProtocolRule> allRules,
            string hexText,
            out ParsedFrame? parsed)
        {
            parsed = null;
            if (rule.Kind != CustomProtocolKind.BinaryFrame
                || !DataHelper.TryParseHex(hexText, out var bytes, out _))
            {
                return false;
            }

            var contextRules = allRules.Count > 0 ? allRules : [rule];
            var parser = new ConfigurableBinaryParser(contextRules);
            var framer = new BinaryFramer(contextRules, allowInnerOnly: rule.IsInnerOnly);
            var frames = framer.Feed(bytes, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), "sample");
            if (frames.Count > 0)
            {
                return parser.TryParse(frames[0], out parsed);
            }

            // 单包试解析遇到外层转发规则时，若外层校验通过但单包内尚未凑齐完整内层帧，仍向用户明确反馈外层验包已通过。
            if (!rule.IsInnerOnly
                && rule.CmdSize > 0
                && TryReadPayloadLength(rule, bytes, out var payloadLen)
                && rule.PayloadOffset + payloadLen <= bytes.Length)
            {
                var tailChecksum = rule.ChecksumAtEnd ? BinaryChecksum.GetSize(rule.ChecksumKind) : 0;
                var totalLen = rule.PayloadOffset + payloadLen + tailChecksum;
                if (totalLen <= bytes.Length && ValidateChecksum(rule, bytes.AsSpan(0, totalLen))
                    && TryReadUnsigned(bytes, rule.CmdOffset, rule.CmdSize, false, out var cmdId))
                {
                    var cmdRule = rule.CommandRules.FirstOrDefault(c => c.CommandId == cmdId);
                    if (!string.IsNullOrWhiteSpace(cmdRule?.ForwardToRuleId))
                    {
                        var payloadSlice = bytes.AsSpan(rule.PayloadOffset, payloadLen);
                        parsed = new ParsedFrame(
                            ProtocolName: rule.Name,
                            FrameType: $"{cmdRule.Name}（已转发至内层流）",
                            TimestampMs: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                            ChannelId: "sample",
                            RawText: BitConverter.ToString(bytes, 0, totalLen).Replace("-", " ", StringComparison.Ordinal),
                            IsValid: true,
                            ErrorMessage: null,
                            Fields:
                            [
                                ParsedField.Text("frame.cmd", $"0x{cmdId:X2}"),
                                ParsedField.Number("frame.len", payloadLen, "B"),
                                ParsedField.Text("frame.note", "外层验包通过；本单包内暂无完整内层帧，实时接收时会自动跨包重组"),
                                ParsedField.Text("frame.payload", Convert.ToHexString(payloadSlice))
                            ]);
                        return true;
                    }
                }
            }

            // 如果样包长度刚好是整帧但校验不通过，也允许直接走一次 parser 以便向用户反馈“校验失败”原因。
            return parser.TryParse(
                new RawFrame("sample", PacketDirection.Rx, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), bytes),
                out parsed);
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
        private readonly bool _allowInnerOnly;
        private readonly List<byte> _buffer = new(512);
        private readonly Dictionary<string, BinaryFramer> _innerFramers = new(StringComparer.Ordinal);

        public BinaryFramer(Func<IReadOnlyList<CustomProtocolRule>> rulesProvider, bool allowInnerOnly = false)
        {
            _rulesProvider = rulesProvider ?? throw new ArgumentNullException(nameof(rulesProvider));
            _allowInnerOnly = allowInnerOnly;
        }

        public BinaryFramer(IReadOnlyList<CustomProtocolRule> rules, bool allowInnerOnly = false)
            : this(() => rules, allowInnerOnly)
        {
        }

        public void Feed(RawDataPacket packet, List<RawFrame> output)
        {
            if (packet.Direction != PacketDirection.Rx || packet.Payload.Length == 0)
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
            var allRules = _rulesProvider();
            var binaryRules = allRules
                .Where(r => r.Enabled && r.Kind == CustomProtocolKind.BinaryFrame && (_allowInnerOnly || !r.IsInnerOnly))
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
                var matchedFrameLen = 0;
                var matchedPayloadLen = 0;
                CustomProtocolRule? matchedRule = null;
                var needMoreBytes = false;

                var span = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_buffer)[cursor..];
                for (var rIdx = 0; rIdx < binaryRules.Length; rIdx++)
                {
                    var rule = binaryRules[rIdx];
                    if (rule.BinaryNodes.Count > 0)
                    {
                        if (!BinaryTreeCodec.TryDetermineFrameLength(rule.BinaryNodes, span, out var treeLen, out var invalidHeader))
                        {
                            if (!invalidHeader)
                            {
                                needMoreBytes = true;
                            }

                            continue;
                        }

                        if (span.Length < treeLen)
                        {
                            needMoreBytes = true;
                            continue;
                        }

                        var treeDecode = BinaryTreeCodec.Decode(rule.BinaryNodes, span[..treeLen]);
                        if (treeDecode.Success)
                        {
                            matchedFrameLen = treeLen;
                            matchedPayloadLen = treeLen;
                            matchedRule = rule;
                            break;
                        }

                        continue;
                    }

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
                    else if (rule.CmdSize > 0 && rule.CommandRules.Count > 0)
                    {
                        // 无帧头协议滑窗同步时，优先按已配置的 cmd 白名单过滤，避免将补零或脏字节误判为合法帧。
                        if (span.Length < rule.CmdOffset + rule.CmdSize)
                        {
                            needMoreBytes = true;
                            continue;
                        }

                        if (!CustomBinaryProtocolEngine.TryReadUnsigned(span, rule.CmdOffset, rule.CmdSize, false, out var candidateCmd)
                            || !rule.CommandRules.Any(c => c.CommandId == candidateCmd))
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

                    if (!CustomBinaryProtocolEngine.TryReadPayloadLength(rule, span, out var payloadLen)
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
                        matchedPayloadLen = payloadLen;
                        matchedRule = rule;
                        break;
                    }
                }

                if (matchedFrameLen > 0 && matchedRule is not null)
                {
                    var frameBytes = new byte[matchedFrameLen];
                    _buffer.CopyTo(cursor, frameBytes, 0, matchedFrameLen);
                    cursor += matchedFrameLen;

                    // 检查是否需要剥离外层包头并将净载荷转发至内层流式规则（支持跨包重组）。
                    string? forwardRuleId = null;
                    if (matchedRule.CmdSize > 0
                        && CustomBinaryProtocolEngine.TryReadUnsigned(frameBytes, matchedRule.CmdOffset, matchedRule.CmdSize, false, out var cmdId))
                    {
                        var cmdRule = matchedRule.CommandRules.FirstOrDefault(c => c.CommandId == cmdId);
                        if (!string.IsNullOrWhiteSpace(cmdRule?.ForwardToRuleId))
                        {
                            forwardRuleId = cmdRule.ForwardToRuleId;
                        }
                    }

                    if (forwardRuleId is not null
                        && allRules.Any(r => r.Enabled && string.Equals(r.Id, forwardRuleId, StringComparison.Ordinal)))
                    {
                        var innerFramer = GetOrCreateInnerFramer(forwardRuleId);
                        var innerFrames = innerFramer.Feed(
                            frameBytes.AsSpan(matchedRule.PayloadOffset, matchedPayloadLen),
                            timestampMs,
                            channelId);
                        for (var f = 0; f < innerFrames.Count; f++)
                        {
                            frames.Add(innerFrames[f]);
                        }
                    }
                    else
                    {
                        frames.Add(new RawFrame(channelId, PacketDirection.Rx, timestampMs, frameBytes));
                    }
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

        private BinaryFramer GetOrCreateInnerFramer(string targetRuleId)
        {
            if (!_innerFramers.TryGetValue(targetRuleId, out var framer))
            {
                framer = new BinaryFramer(
                    () => _rulesProvider()
                        .Where(r => string.Equals(r.Id, targetRuleId, StringComparison.Ordinal))
                        .ToArray(),
                    allowInnerOnly: true);
                _innerFramers[targetRuleId] = framer;
            }

            return framer;
        }

        public void Reset()
        {
            _buffer.Clear();
            foreach (var inner in _innerFramers.Values)
            {
                inner.Reset();
            }
        }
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

            // 优先匹配带同步帧头的规则，避免无帧头外层规则抢先误匹配内层帧。
            var ordered = rules
                .Where(r => r.Enabled && r.Kind == CustomProtocolKind.BinaryFrame)
                .OrderByDescending(r => r.BinaryNodes.Count > 0
                    ? BinaryTreeCodec.GetLeadingSyncBytes(r.BinaryNodes).Length > 0
                    : CustomBinaryProtocolEngine.ParseSyncHeader(r.SyncHeaderHex).Length > 0)
                .ToArray();

            ParsedFrame? firstChecksumError = null;

            for (var i = 0; i < ordered.Length; i++)
            {
                var rule = ordered[i];
                if (rule.BinaryNodes.Count > 0)
                {
                    var treeResult = BinaryTreeCodec.Decode(rule.BinaryNodes, span);
                    if (!treeResult.Success && treeResult.ChecksumValid)
                    {
                        continue;
                    }

                    // 实时整帧匹配要求规则完整消耗当前帧，避免短规则误吃同帧头长帧的前半段。
                    if (treeResult.ConsumedBytes != span.Length)
                    {
                        continue;
                    }

                    var treeRawHex = BitConverter.ToString(span.ToArray()).Replace("-", " ", StringComparison.Ordinal);
                    var treeFrame = new ParsedFrame(
                        ProtocolName: string.IsNullOrWhiteSpace(rule.Name) ? "CustomBinary" : rule.Name,
                        FrameType: treeResult.Success ? rule.Name : "CRC_ERR",
                        TimestampMs: frame.TimestampMs,
                        ChannelId: frame.ChannelId,
                        RawText: treeRawHex,
                        IsValid: treeResult.Success,
                        ErrorMessage: treeResult.ErrorMessage,
                        Fields: treeResult.Fields);

                    if (!treeResult.Success)
                    {
                        firstChecksumError ??= treeFrame;
                        continue;
                    }

                    parsed = treeFrame;
                    return true;
                }

                var sync = CustomBinaryProtocolEngine.ParseSyncHeader(rule.SyncHeaderHex);
                if (sync.Length > 0 && (span.Length < sync.Length || !span[..sync.Length].SequenceEqual(sync)))
                {
                    continue;
                }

                if (!CustomBinaryProtocolEngine.TryReadPayloadLength(rule, span, out var payloadLen))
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
                    firstChecksumError ??= new ParsedFrame(
                        ProtocolName: rule.Name,
                        FrameType: "CRC_ERR",
                        TimestampMs: frame.TimestampMs,
                        ChannelId: frame.ChannelId,
                        RawText: rawHex,
                        IsValid: false,
                        ErrorMessage: $"{rule.ChecksumKind} 校验失败",
                        Fields: []);
                    continue;
                }

                var payload = span.Slice(rule.PayloadOffset, payloadLen);
                var fields = new List<ParsedField>();

                // 先提取帧头字段（相对整帧偏移 0）。
                if (rule.HeaderFields.Count > 0)
                {
                    CustomBinaryProtocolEngine.ExtractFields(span, rule.HeaderFields, fields);
                }

                BinaryCommandRule? cmdRule = null;
                string frameType;
                if (rule.CmdSize > 0)
                {
                    if (!CustomBinaryProtocolEngine.TryReadUnsigned(span, rule.CmdOffset, rule.CmdSize, false, out var cmdId))
                    {
                        continue;
                    }

                    cmdRule = rule.CommandRules.FirstOrDefault(c => c.CommandId == cmdId);
                    if (!string.IsNullOrWhiteSpace(cmdRule?.ForwardToRuleId))
                    {
                        continue;
                    }

                    fields.Insert(0, ParsedField.Text("frame.cmd", $"0x{cmdId:X2}"));
                    frameType = string.IsNullOrWhiteSpace(cmdRule?.Name) ? $"CMD 0x{cmdId:X2}" : cmdRule.Name;
                }
                else
                {
                    cmdRule = rule.CommandRules.FirstOrDefault();
                    frameType = string.IsNullOrWhiteSpace(cmdRule?.Name) ? rule.Name : cmdRule.Name;
                }

                if (cmdRule is not null && cmdRule.Fields.Count > 0)
                {
                    CustomBinaryProtocolEngine.ExtractFields(payload, cmdRule.Fields, fields);
                }
                else if (fields.Count == 0 || (rule.CmdSize > 0 && fields.Count == 1))
                {
                    fields.Add(ParsedField.Text("frame.payload", Convert.ToHexString(payload)));
                }

                parsed = new ParsedFrame(
                    ProtocolName: string.IsNullOrWhiteSpace(rule.Name) ? "CustomBinary" : rule.Name,
                    FrameType: frameType,
                    TimestampMs: frame.TimestampMs,
                    ChannelId: frame.ChannelId,
                    RawText: rawHex,
                    IsValid: true,
                    ErrorMessage: null,
                    Fields: fields);
                return true;
            }

            if (firstChecksumError is not null)
            {
                parsed = firstChecksumError;
                return true;
            }

            return false;
        }
    }
}
