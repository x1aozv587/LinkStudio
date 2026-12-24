using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using LinkStudio.Core.Helper;

namespace LinkStudio.Core.Protocols.Custom
{
    /// <summary>
    /// 二进制协议 2.0 对称树状编解码引擎：
    /// 同一棵 List&lt;BinaryNode&gt; 同时驱动：
    /// 1) RX 解码（产出 ParsedField 与每个字段的原始字节区间 BinaryDecodedSpan，供 HEX 双向高亮）；
    /// 2) TX 反向封包（自动回填嵌套 Length 与 Checksum）；
    /// 3) 流式分帧（TryDetermineFrameLength，供 BinaryFramer 处理粘包/半包/脏字节）。
    /// </summary>
    public static class BinaryTreeCodec
    {
        private const int MaxFrameBytes = 4608;

        private sealed class DecodeContext
        {
            public List<ParsedField> Fields { get; } = [];
            public List<BinaryDecodedSpan> Spans { get; } = [];
            public Dictionary<string, long> IntValues { get; } = new(StringComparer.OrdinalIgnoreCase);
            public Dictionary<string, (int Start, int Length)> NodeRanges { get; } = new(StringComparer.OrdinalIgnoreCase);
            public List<(BinaryNode Node, int Offset, int Size)> PendingChecksums { get; } = [];
        }

        private sealed class EncodeContext
        {
            public List<byte> Buffer { get; } = new(128);
            public Dictionary<string, long> WrittenIntValues { get; } = new(StringComparer.OrdinalIgnoreCase);
            public Dictionary<string, (int Start, int Length)> NodeRanges { get; } = new(StringComparer.OrdinalIgnoreCase);
            public List<(BinaryNode Node, int Offset, string ScopePrefix)> PendingLengths { get; } = [];
            public List<(BinaryNode Node, int Offset, int Depth)> PendingChecksums { get; } = [];
        }

        /// <summary>
        /// 返回顶层前导 Const 节点的同步帧头字节（无前导 Const 时返回空数组）。
        /// </summary>
        public static byte[] GetLeadingSyncBytes(IReadOnlyList<BinaryNode> nodes)
        {
            var list = new List<byte>(8);
            foreach (var node in nodes)
            {
                if (node.Kind != BinaryNodeKind.Const)
                {
                    break;
                }

                var bytes = CustomBinaryProtocolEngine.ParseSyncHeader(node.ConstHex);
                if (bytes.Length == 0)
                {
                    break;
                }

                list.AddRange(bytes);
            }

            return list.ToArray();
        }

        /// <summary>
        /// 在流式接收缓冲中尝试依据树状定义计算从 offset 0 开始的完整帧长。
        /// 返回 true 且 frameLength > 0 表示已确定完整帧长；返回 false 表示当前字节不足以确定帧长。
        /// </summary>
        public static bool TryDetermineFrameLength(
            IReadOnlyList<BinaryNode> nodes,
            ReadOnlySpan<byte> buffer,
            out int frameLength,
            out bool invalidHeader)
        {
            frameLength = 0;
            invalidHeader = false;
            if (nodes.Count == 0)
            {
                return false;
            }

            var cursor = 0;
            var lengthValues = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            if (!TryAdvanceFrameLength(nodes, buffer, ref cursor, lengthValues, out invalidHeader))
            {
                return false;
            }

            if (cursor <= 0 || cursor > MaxFrameBytes)
            {
                invalidHeader = true;
                return false;
            }

            frameLength = cursor;
            return true;
        }

        private static bool TryAdvanceFrameLength(
            IReadOnlyList<BinaryNode> nodes,
            ReadOnlySpan<byte> buffer,
            ref int cursor,
            Dictionary<string, long> lengthValues,
            out bool invalidHeader)
        {
            invalidHeader = false;

            for (var i = 0; i < nodes.Count; i++)
            {
                var node = nodes[i];
                switch (node.Kind)
                {
                    case BinaryNodeKind.Const:
                    {
                        var expected = CustomBinaryProtocolEngine.ParseSyncHeader(node.ConstHex);
                        if (cursor + expected.Length > buffer.Length)
                        {
                            return false;
                        }

                        if (!buffer.Slice(cursor, expected.Length).SequenceEqual(expected))
                        {
                            invalidHeader = true;
                            return false;
                        }

                        cursor += expected.Length;
                        break;
                    }

                    case BinaryNodeKind.Scalar:
                    {
                        var size = BinaryNode.GetScalarSize(node.ScalarType);
                        if (cursor + size > buffer.Length)
                        {
                            return false;
                        }

                        if (!string.IsNullOrWhiteSpace(node.Key) &&
                            TryReadScalarAsInt64(buffer.Slice(cursor, size), node.ScalarType, node.IsBigEndian, out var val))
                        {
                            // 保留原始整数值，避免 Switch 判别字（如 0x8001）被帧长上限截断；
                            // 仅在真正作为 LengthRefKey 或 RepeatCountRefKey 使用时再做范围校验。
                            lengthValues[node.Key] = val;
                        }

                        cursor += size;
                        break;
                    }

                    case BinaryNodeKind.BitGroup:
                    {
                        var size = ClampBitGroupSize(node.ByteSize);
                        if (cursor + size > buffer.Length)
                        {
                            return false;
                        }

                        var raw = ReadUnsignedContainer(buffer.Slice(cursor, size), node.IsBigEndian);
                        if (!string.IsNullOrWhiteSpace(node.Key))
                        {
                            lengthValues[node.Key] = (long)raw;
                        }

                        foreach (var bit in node.Bits)
                        {
                            if (string.IsNullOrWhiteSpace(bit.Key))
                            {
                                continue;
                            }

                            var bitOffset = Math.Clamp(bit.BitOffset, 0, size * 8 - 1);
                            var bitLen = Math.Clamp(bit.BitLength, 1, size * 8 - bitOffset);
                            var mask = bitLen >= 32 ? 0xFFFF_FFFFUL : (1UL << bitLen) - 1UL;
                            lengthValues[bit.Key] = (long)((raw >> bitOffset) & mask);
                        }

                        cursor += size;
                        break;
                    }

                    case BinaryNodeKind.Length:
                    {
                        var size = BinaryNode.GetScalarSize(node.ScalarType);
                        if (cursor + size > buffer.Length)
                        {
                            return false;
                        }

                        if (!TryReadLengthField(buffer.Slice(cursor, size), node, out var lenVal))
                        {
                            invalidHeader = true;
                            return false;
                        }

                        if (!string.IsNullOrWhiteSpace(node.Key))
                        {
                            lengthValues[node.Key] = lenVal;
                        }

                        cursor += size;
                        break;
                    }

                    case BinaryNodeKind.Checksum:
                    {
                        var size = BinaryChecksum.GetSize(node.ChecksumKind);
                        cursor += size;
                        break;
                    }

                    case BinaryNodeKind.Bytes:
                    case BinaryNodeKind.Struct:
                    {
                        if (!string.IsNullOrWhiteSpace(node.LengthRefKey) &&
                            lengthValues.TryGetValue(node.LengthRefKey, out var refLen))
                        {
                            if (refLen < 0 || refLen > MaxFrameBytes || cursor + refLen > MaxFrameBytes)
                            {
                                invalidHeader = true;
                                return false;
                            }

                            cursor += (int)refLen;
                        }
                        else if (node.FixedLength > 0)
                        {
                            cursor += node.FixedLength;
                        }
                        else if (node.Kind == BinaryNodeKind.Struct && node.Children.Count > 0)
                        {
                            if (TryComputeFixedSize(node.Children, out var fixedSub))
                            {
                                cursor += fixedSub;
                            }
                            else if (!TryAdvanceFrameLength(node.Children, buffer, ref cursor, lengthValues, out invalidHeader))
                            {
                                return false;
                            }
                        }
                        else
                        {
                            // 无界 ReadToEnd 顶层节点无法仅靠流式前瞻定长。
                            return false;
                        }

                        break;
                    }

                    case BinaryNodeKind.Switch:
                    {
                        IReadOnlyList<BinaryNode>? branch = null;
                        if (!string.IsNullOrWhiteSpace(node.DiscriminatorKey) &&
                            lengthValues.TryGetValue(node.DiscriminatorKey, out var discVal))
                        {
                            foreach (var c in node.Cases)
                            {
                                if (TryParseMatchInt(c.MatchValue, out var matchNum) && matchNum == discVal)
                                {
                                    branch = c.Children;
                                    break;
                                }
                            }
                        }

                        branch ??= node.DefaultChildren;
                        if (branch.Count > 0 && !TryAdvanceFrameLength(branch, buffer, ref cursor, lengthValues, out invalidHeader))
                        {
                            return false;
                        }

                        break;
                    }

                    case BinaryNodeKind.Repeat:
                    {
                        int repeatCount;
                        if (!string.IsNullOrWhiteSpace(node.RepeatCountRefKey) &&
                            lengthValues.TryGetValue(node.RepeatCountRefKey, out var refCount))
                        {
                            if (refCount < 0 || refCount > 1024)
                            {
                                invalidHeader = true;
                                return false;
                            }

                            repeatCount = (int)refCount;
                        }
                        else if (node.RepeatFixedCount > 0)
                        {
                            repeatCount = Math.Min(node.RepeatFixedCount, 1024);
                        }
                        else
                        {
                            // 顶层无界 Repeat（既无固定次数也无次数字段，且不在限长 Struct 内）无法唯一确定帧尾。
                            return false;
                        }

                        for (var r = 0; r < repeatCount; r++)
                        {
                            if (!TryAdvanceFrameLength(node.Children, buffer, ref cursor, lengthValues, out invalidHeader))
                            {
                                return false;
                            }

                            if (cursor > MaxFrameBytes)
                            {
                                invalidHeader = true;
                                return false;
                            }
                        }

                        break;
                    }

                    default:
                        return false;
                }
            }

            return true;
        }

        /// <summary>
        /// 按 BinaryNode 树正向解码一帧完整字节数据，产出结构化字段与精确字节区间。
        /// </summary>
        public static BinaryTreeDecodeResult Decode(IReadOnlyList<BinaryNode> nodes, ReadOnlySpan<byte> frame)
        {
            if (nodes.Count == 0)
            {
                return new BinaryTreeDecodeResult(false, 0, true, [], [], "协议树为空。");
            }

            var ctx = new DecodeContext();
            var cursor = 0;
            if (!DecodeNodeList(nodes, frame, ref cursor, frame.Length, string.Empty, ctx, out var error))
            {
                // 尚未进入校验阶段（帧头/结构/长度不匹配），标记 ChecksumValid=true 以便多规则引擎继续尝试下一条规则。
                return new BinaryTreeDecodeResult(false, cursor, true, ctx.Fields, ctx.Spans, error);
            }

            var checksumValid = true;
            foreach (var (node, offset, size) in ctx.PendingChecksums)
            {
                if (!ValidateChecksumNode(frame, node, offset, size, ctx))
                {
                    checksumValid = false;
                    break;
                }
            }

            if (!checksumValid)
            {
                return new BinaryTreeDecodeResult(false, cursor, false, ctx.Fields, ctx.Spans, "校验和 / CRC 校验失败。");
            }

            return new BinaryTreeDecodeResult(true, cursor, true, ctx.Fields, ctx.Spans, null);
        }

        /// <summary>
        /// 按 BinaryNode 树反向编码封包（TX），自动回填所有嵌套 Length 字段与 Checksum 字段。
        /// </summary>
        public static ProtocolEncodeResult Encode(
            IReadOnlyList<BinaryNode> nodes,
            IReadOnlyDictionary<string, string>? fieldValues = null)
        {
            if (nodes.Count == 0)
            {
                return new ProtocolEncodeResult(false, [], string.Empty, "协议树为空。");
            }

            var values = fieldValues ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var ctx = new EncodeContext();

            if (!EncodeNodeList(nodes, values, string.Empty, 0, ctx, out var error))
            {
                return new ProtocolEncodeResult(false, [], string.Empty, error ?? "编码失败。");
            }

            if (ctx.Buffer.Count == 0 || ctx.Buffer.Count > MaxFrameBytes)
            {
                return new ProtocolEncodeResult(false, [], string.Empty, $"封包总长度 {ctx.Buffer.Count} 超出允许范围（1~{MaxFrameBytes} 字节）。");
            }

            var bytes = ctx.Buffer.ToArray();

            // Pass 2: 从内到外回填所有 Length 节点
            for (var i = ctx.PendingLengths.Count - 1; i >= 0; i--)
            {
                var (lenNode, offset, scopePrefix) = ctx.PendingLengths[i];
                var targetLen = ResolveTargetLength(lenNode, scopePrefix, ctx);
                var encodedVal = Math.Max(0, targetLen + lenNode.LengthAdjustment);
                WriteLengthField(bytes.AsSpan(offset, BinaryNode.GetScalarSize(lenNode.ScalarType)), lenNode, encodedVal);
            }

            // Pass 3: 按嵌套深度从深到浅（由内向外）计算并回填所有 Checksum 节点，
            // 确保多层嵌套协议中（即使外层校验位于帧头）先写入内层校验值，再计算外层校验值。
            foreach (var (csNode, offset, _) in ctx.PendingChecksums.OrderByDescending(static item => item.Depth))
            {
                var csSize = BinaryChecksum.GetSize(csNode.ChecksumKind);
                if (csSize <= 0)
                {
                    continue;
                }

                var (start, end) = ResolveChecksumBounds(bytes.Length, csNode, ctx.NodeRanges);
                var slice = bytes.AsSpan(start, end - start);
                var relSkip = offset >= start && offset + csSize <= end ? offset - start : -1;
                var checksum = BinaryChecksum.ComputeUInt32(slice, csNode.ChecksumKind, relSkip, relSkip >= 0 ? csSize : 0);
                WriteUnsigned(bytes.AsSpan(offset, csSize), checksum, csNode.IsBigEndian);
            }

            var hex = BitConverter.ToString(bytes).Replace("-", " ", StringComparison.Ordinal);
            return new ProtocolEncodeResult(true, bytes, hex, null);
        }

        // ==================== RX 解码内部实现 ====================

        private static bool DecodeNodeList(
            IReadOnlyList<BinaryNode> nodes,
            ReadOnlySpan<byte> frame,
            ref int cursor,
            int limit,
            string keyPrefix,
            DecodeContext ctx,
            out string? error)
        {
            error = null;
            for (var i = 0; i < nodes.Count; i++)
            {
                var node = nodes[i];
                var fullKey = CombineKey(keyPrefix, node.Key);
                var displayName = string.IsNullOrWhiteSpace(node.Name) ? node.Key : node.Name;
                var nodeStart = cursor;

                switch (node.Kind)
                {
                    case BinaryNodeKind.Const:
                    {
                        var expected = CustomBinaryProtocolEngine.ParseSyncHeader(node.ConstHex);
                        if (cursor + expected.Length > limit)
                        {
                            error = $"常量节点 '{displayName}' 超出报文长度。";
                            return false;
                        }

                        var actual = frame.Slice(cursor, expected.Length);
                        if (!actual.SequenceEqual(expected))
                        {
                            error = $"常量节点 '{displayName}' 不匹配，期望 {node.ConstHex}。";
                            return false;
                        }

                        var hexText = BitConverter.ToString(actual.ToArray()).Replace("-", " ", StringComparison.Ordinal);
                        ctx.Spans.Add(new BinaryDecodedSpan(node.Id, fullKey, displayName, node.Kind, cursor, expected.Length, hexText));
                        RecordNodeRange(ctx.NodeRanges, node.Key, fullKey, nodeStart, expected.Length);
                        cursor += expected.Length;
                        break;
                    }

                    case BinaryNodeKind.Scalar:
                    {
                        var size = BinaryNode.GetScalarSize(node.ScalarType);
                        if (cursor + size > limit)
                        {
                            error = $"字段 '{displayName}' 超出报文长度。";
                            return false;
                        }

                        var slice = frame.Slice(cursor, size);
                        if (!TryReadScalar(slice, node.ScalarType, node.IsBigEndian, out var doubleVal, out var intVal, out var isInt))
                        {
                            error = $"无法读取字段 '{displayName}'。";
                            return false;
                        }

                        if (isInt)
                        {
                            RecordIntValue(ctx.IntValues, node.Key, fullKey, intVal);
                        }

                        var display = EmitScalarField(ctx.Fields, fullKey, node, doubleVal, intVal, isInt);
                        ctx.Spans.Add(new BinaryDecodedSpan(node.Id, fullKey, displayName, node.Kind, cursor, size, display));
                        RecordNodeRange(ctx.NodeRanges, node.Key, fullKey, nodeStart, size);
                        cursor += size;
                        break;
                    }

                    case BinaryNodeKind.BitGroup:
                    {
                        var size = ClampBitGroupSize(node.ByteSize);
                        if (cursor + size > limit)
                        {
                            error = $"位段容器 '{displayName}' 超出报文长度。";
                            return false;
                        }

                        var raw = ReadUnsignedContainer(frame.Slice(cursor, size), node.IsBigEndian);
                        RecordIntValue(ctx.IntValues, node.Key, fullKey, (long)raw);
                        var containerHex = $"0x{raw.ToString($"X{size * 2}", CultureInfo.InvariantCulture)}";
                        ctx.Spans.Add(new BinaryDecodedSpan(node.Id, fullKey, displayName, node.Kind, cursor, size, containerHex));
                        RecordNodeRange(ctx.NodeRanges, node.Key, fullKey, nodeStart, size);

                        foreach (var bit in node.Bits)
                        {
                            var bitOffset = Math.Clamp(bit.BitOffset, 0, size * 8 - 1);
                            var bitLen = Math.Clamp(bit.BitLength, 1, size * 8 - bitOffset);
                            var mask = bitLen >= 32 ? 0xFFFF_FFFFUL : (1UL << bitLen) - 1UL;
                            var extracted = (long)((raw >> bitOffset) & mask);
                            var bitFullKey = CombineKey(keyPrefix, bit.Key);
                            RecordIntValue(ctx.IntValues, bit.Key, bitFullKey, extracted);

                            var rawStr = extracted.ToString(CultureInfo.InvariantCulture);
                            string bitDisplay;
                            if (bit.EnumMap.Count > 0 && bit.EnumMap.TryGetValue(rawStr, out var mapped))
                            {
                                bitDisplay = mapped;
                                if (!string.IsNullOrWhiteSpace(bitFullKey))
                                {
                                    ctx.Fields.Add(ParsedField.Text(bitFullKey, mapped));
                                }
                            }
                            else
                            {
                                bitDisplay = rawStr;
                                if (!string.IsNullOrWhiteSpace(bitFullKey))
                                {
                                    ctx.Fields.Add(ParsedField.Number(bitFullKey, extracted));
                                }
                            }

                            var bitName = string.IsNullOrWhiteSpace(bit.Name) ? bit.Key : bit.Name;
                            ctx.Spans.Add(new BinaryDecodedSpan(node.Id, bitFullKey, bitName, BinaryNodeKind.BitGroup, cursor, size, bitDisplay, bitOffset, bitLen));
                        }

                        cursor += size;
                        break;
                    }

                    case BinaryNodeKind.Length:
                    {
                        var size = BinaryNode.GetScalarSize(node.ScalarType);
                        if (cursor + size > limit)
                        {
                            error = $"长度字段 '{displayName}' 超出报文长度。";
                            return false;
                        }

                        if (!TryReadLengthField(frame.Slice(cursor, size), node, out var lenVal))
                        {
                            error = $"长度字段 '{displayName}' 解析失败。";
                            return false;
                        }

                        RecordIntValue(ctx.IntValues, node.Key, fullKey, lenVal);
                        var lenStr = lenVal.ToString(CultureInfo.InvariantCulture);
                        if (!string.IsNullOrWhiteSpace(fullKey))
                        {
                            ctx.Fields.Add(ParsedField.Number(fullKey, lenVal, "B"));
                        }

                        ctx.Spans.Add(new BinaryDecodedSpan(node.Id, fullKey, displayName, node.Kind, cursor, size, lenStr));
                        RecordNodeRange(ctx.NodeRanges, node.Key, fullKey, nodeStart, size);
                        cursor += size;
                        break;
                    }

                    case BinaryNodeKind.Checksum:
                    {
                        var size = BinaryChecksum.GetSize(node.ChecksumKind);
                        if (size > 0)
                        {
                            if (cursor + size > limit)
                            {
                                error = $"校验字段 '{displayName}' 超出报文长度。";
                                return false;
                            }

                            var hexVal = BitConverter.ToString(frame.Slice(cursor, size).ToArray()).Replace("-", " ", StringComparison.Ordinal);
                            ctx.PendingChecksums.Add((node, cursor, size));
                            ctx.Spans.Add(new BinaryDecodedSpan(node.Id, fullKey, displayName, node.Kind, cursor, size, hexVal));
                            RecordNodeRange(ctx.NodeRanges, node.Key, fullKey, nodeStart, size);
                            cursor += size;
                        }

                        break;
                    }

                    case BinaryNodeKind.Bytes:
                    {
                        var byteLen = ResolveBoundedByteLength(node, cursor, limit, nodes, i, ctx);
                        if (byteLen < 0 || cursor + byteLen > limit)
                        {
                            error = $"字节字段 '{displayName}' 长度越界。";
                            return false;
                        }

                        var slice = frame.Slice(cursor, byteLen);
                        string display;
                        if (node.IsUtf8)
                        {
                            display = Encoding.UTF8.GetString(slice).TrimEnd('\0', '\r', '\n');
                            if (!string.IsNullOrWhiteSpace(fullKey))
                            {
                                ctx.Fields.Add(ParsedField.Text(fullKey, display));
                            }
                        }
                        else
                        {
                            display = BitConverter.ToString(slice.ToArray()).Replace("-", " ", StringComparison.Ordinal);
                            if (!string.IsNullOrWhiteSpace(fullKey))
                            {
                                ctx.Fields.Add(ParsedField.Text(fullKey, display));
                            }
                        }

                        ctx.Spans.Add(new BinaryDecodedSpan(node.Id, fullKey, displayName, node.Kind, cursor, byteLen, display));
                        RecordNodeRange(ctx.NodeRanges, node.Key, fullKey, nodeStart, byteLen);
                        cursor += byteLen;
                        break;
                    }

                    case BinaryNodeKind.Struct:
                    {
                        var hasBound = !string.IsNullOrWhiteSpace(node.LengthRefKey) || node.FixedLength > 0 || node.ReadToEnd;
                        var subLimit = limit;
                        if (hasBound)
                        {
                            var boundLen = ResolveBoundedByteLength(node, cursor, limit, nodes, i, ctx);
                            if (boundLen < 0 || cursor + boundLen > limit)
                            {
                                error = $"复合节点 '{displayName}' 长度越界。";
                                return false;
                            }

                            subLimit = cursor + boundLen;
                        }

                        var subCursor = cursor;
                        if (!DecodeNodeList(node.Children, frame, ref subCursor, subLimit, keyPrefix, ctx, out error))
                        {
                            return false;
                        }

                        var actualEnd = hasBound ? subLimit : subCursor;
                        var totalSpanLen = actualEnd - nodeStart;
                        ctx.Spans.Add(new BinaryDecodedSpan(node.Id, fullKey, displayName, node.Kind, nodeStart, totalSpanLen, $"{totalSpanLen} B"));
                        RecordNodeRange(ctx.NodeRanges, node.Key, fullKey, nodeStart, totalSpanLen);
                        cursor = actualEnd;
                        break;
                    }

                    case BinaryNodeKind.Switch:
                    {
                        IReadOnlyList<BinaryNode>? branch = null;
                        if (!string.IsNullOrWhiteSpace(node.DiscriminatorKey) &&
                            ctx.IntValues.TryGetValue(node.DiscriminatorKey, out var discVal))
                        {
                            foreach (var c in node.Cases)
                            {
                                if (TryParseMatchInt(c.MatchValue, out var matchNum) && matchNum == discVal)
                                {
                                    branch = c.Children;
                                    break;
                                }
                            }
                        }

                        branch ??= node.DefaultChildren;
                        if (branch.Count > 0 && !DecodeNodeList(branch, frame, ref cursor, limit, keyPrefix, ctx, out error))
                        {
                            return false;
                        }

                        RecordNodeRange(ctx.NodeRanges, node.Key, fullKey, nodeStart, cursor - nodeStart);
                        break;
                    }

                    case BinaryNodeKind.Repeat:
                    {
                        var itemIdx = 0;
                        var targetCount = -1;
                        if (!string.IsNullOrWhiteSpace(node.RepeatCountRefKey) &&
                            ctx.IntValues.TryGetValue(node.RepeatCountRefKey, out var refCnt))
                        {
                            targetCount = (int)Math.Clamp(refCnt, 0, 1024);
                        }
                        else if (node.RepeatFixedCount > 0)
                        {
                            targetCount = node.RepeatFixedCount;
                        }

                        while (cursor < limit)
                        {
                            if (targetCount >= 0 && itemIdx >= targetCount)
                            {
                                break;
                            }

                            var beforeItem = cursor;
                            var itemPrefix = node.IndexRepeatKeys && !string.IsNullOrWhiteSpace(node.Key)
                                ? $"{fullKey}[{itemIdx}]"
                                : keyPrefix;

                            if (!DecodeNodeList(node.Children, frame, ref cursor, limit, itemPrefix, ctx, out error))
                            {
                                return false;
                            }

                            if (cursor <= beforeItem)
                            {
                                // 防止空模板导致死循环。
                                break;
                            }

                            itemIdx++;
                        }

                        if (targetCount > 0 && itemIdx < targetCount)
                        {
                            error = $"重复节点 '{displayName}' 期望 {targetCount} 项，但报文仅包含 {itemIdx} 项。";
                            return false;
                        }

                        RecordNodeRange(ctx.NodeRanges, node.Key, fullKey, nodeStart, cursor - nodeStart);
                        break;
                    }
                }
            }

            return true;
        }

        // ==================== TX 编码内部实现 ====================

        private static bool EncodeNodeList(
            IReadOnlyList<BinaryNode> nodes,
            IReadOnlyDictionary<string, string> fieldValues,
            string keyPrefix,
            int depth,
            EncodeContext ctx,
            out string? error)
        {
            error = null;
            for (var i = 0; i < nodes.Count; i++)
            {
                var node = nodes[i];
                var fullKey = CombineKey(keyPrefix, node.Key);
                var startOffset = ctx.Buffer.Count;

                switch (node.Kind)
                {
                    case BinaryNodeKind.Const:
                    {
                        var bytes = CustomBinaryProtocolEngine.ParseSyncHeader(node.ConstHex);
                        ctx.Buffer.AddRange(bytes);
                        RecordNodeRange(ctx.NodeRanges, node.Key, fullKey, startOffset, bytes.Length);
                        break;
                    }

                    case BinaryNodeKind.Scalar:
                    {
                        var size = BinaryNode.GetScalarSize(node.ScalarType);
                        var rawText = LookupFieldValue(fieldValues, fullKey, node.Key, node.DefaultValue);
                        Span<byte> buf = stackalloc byte[8];
                        if (!TryEncodeScalar(rawText, node, buf[..size], out var intVal, out error))
                        {
                            return false;
                        }

                        for (var b = 0; b < size; b++)
                        {
                            ctx.Buffer.Add(buf[b]);
                        }

                        RecordIntValue(ctx.WrittenIntValues, node.Key, fullKey, intVal);
                        RecordNodeRange(ctx.NodeRanges, node.Key, fullKey, startOffset, size);
                        break;
                    }

                    case BinaryNodeKind.BitGroup:
                    {
                        var size = ClampBitGroupSize(node.ByteSize);
                        ulong container = 0;
                        foreach (var bit in node.Bits)
                        {
                            var bitFullKey = CombineKey(keyPrefix, bit.Key);
                            var rawText = LookupFieldValue(fieldValues, bitFullKey, bit.Key, bit.DefaultValue);
                            if (string.IsNullOrWhiteSpace(rawText))
                            {
                                // 未填值时容器默认写 0，同步登记 0 使后续 Switch/Repeat 与实际报文一致。
                                RecordIntValue(ctx.WrittenIntValues, bit.Key, bitFullKey, 0);
                                continue;
                            }

                            var mapped = ReverseEnumOrRaw(rawText, bit.EnumMap);
                            if (!TryParseInt64Flexible(mapped, out var bitVal))
                            {
                                error = $"位段 '{bit.Key}' 数值 '{rawText}' 无效。";
                                return false;
                            }

                            var bitOffset = Math.Clamp(bit.BitOffset, 0, size * 8 - 1);
                            var bitLen = Math.Clamp(bit.BitLength, 1, size * 8 - bitOffset);
                            var mask = bitLen >= 32 ? 0xFFFF_FFFFUL : (1UL << bitLen) - 1UL;
                            var maskedVal = (long)((ulong)bitVal & mask);
                            container |= (ulong)maskedVal << bitOffset;
                            RecordIntValue(ctx.WrittenIntValues, bit.Key, bitFullKey, maskedVal);
                        }

                        Span<byte> buf = stackalloc byte[4];
                        WriteUnsignedContainer(buf[..size], container, node.IsBigEndian);
                        for (var b = 0; b < size; b++)
                        {
                            ctx.Buffer.Add(buf[b]);
                        }

                        RecordIntValue(ctx.WrittenIntValues, node.Key, fullKey, (long)container);
                        RecordNodeRange(ctx.NodeRanges, node.Key, fullKey, startOffset, size);
                        break;
                    }

                    case BinaryNodeKind.Length:
                    {
                        var size = BinaryNode.GetScalarSize(node.ScalarType);
                        ctx.PendingLengths.Add((node, startOffset, keyPrefix));
                        for (var b = 0; b < size; b++)
                        {
                            ctx.Buffer.Add(0);
                        }

                        RecordNodeRange(ctx.NodeRanges, node.Key, fullKey, startOffset, size);
                        break;
                    }

                    case BinaryNodeKind.Checksum:
                    {
                        var size = BinaryChecksum.GetSize(node.ChecksumKind);
                        if (size > 0)
                        {
                            ctx.PendingChecksums.Add((node, startOffset, depth));
                            for (var b = 0; b < size; b++)
                            {
                                ctx.Buffer.Add(0);
                            }

                            RecordNodeRange(ctx.NodeRanges, node.Key, fullKey, startOffset, size);
                        }

                        break;
                    }

                    case BinaryNodeKind.Bytes:
                    {
                        var rawText = LookupFieldValue(fieldValues, fullKey, node.Key, node.DefaultValue) ?? string.Empty;
                        byte[] encoded;
                        if (node.IsUtf8)
                        {
                            encoded = Encoding.UTF8.GetBytes(rawText);
                        }
                        else if (string.IsNullOrWhiteSpace(rawText))
                        {
                            encoded = [];
                        }
                        else if (!DataHelper.TryParseHex(rawText, out encoded, out var hexErr))
                        {
                            error = $"字段 '{node.Key}' HEX 无效：{hexErr}";
                            return false;
                        }

                        if (node.FixedLength > 0)
                        {
                            var fixedBuf = new byte[node.FixedLength];
                            Buffer.BlockCopy(encoded, 0, fixedBuf, 0, Math.Min(encoded.Length, node.FixedLength));
                            ctx.Buffer.AddRange(fixedBuf);
                            RecordNodeRange(ctx.NodeRanges, node.Key, fullKey, startOffset, fixedBuf.Length);
                        }
                        else
                        {
                            ctx.Buffer.AddRange(encoded);
                            RecordNodeRange(ctx.NodeRanges, node.Key, fullKey, startOffset, encoded.Length);
                        }

                        break;
                    }

                    case BinaryNodeKind.Struct:
                    {
                        if (!EncodeNodeList(node.Children, fieldValues, keyPrefix, depth + 1, ctx, out error))
                        {
                            return false;
                        }

                        RecordNodeRange(ctx.NodeRanges, node.Key, fullKey, startOffset, ctx.Buffer.Count - startOffset);
                        break;
                    }

                    case BinaryNodeKind.Switch:
                    {
                        IReadOnlyList<BinaryNode>? branch = null;
                        if (!string.IsNullOrWhiteSpace(node.DiscriminatorKey))
                        {
                            long discVal = 0;
                            var found = ctx.WrittenIntValues.TryGetValue(CombineKey(keyPrefix, node.DiscriminatorKey), out discVal) ||
                                        ctx.WrittenIntValues.TryGetValue(node.DiscriminatorKey, out discVal);
                            if (!found)
                            {
                                var rawDisc = LookupFieldValue(fieldValues, CombineKey(keyPrefix, node.DiscriminatorKey), node.DiscriminatorKey, null);
                                if (!string.IsNullOrWhiteSpace(rawDisc) && TryParseInt64Flexible(rawDisc, out var parsedDisc))
                                {
                                    discVal = parsedDisc;
                                    found = true;
                                }
                            }

                            if (found)
                            {
                                foreach (var c in node.Cases)
                                {
                                    if (TryParseMatchInt(c.MatchValue, out var matchNum) && matchNum == discVal)
                                    {
                                        branch = c.Children;
                                        break;
                                    }
                                }
                            }
                        }

                        branch ??= node.DefaultChildren;
                        if (branch.Count > 0 && !EncodeNodeList(branch, fieldValues, keyPrefix, depth + 1, ctx, out error))
                        {
                            return false;
                        }

                        RecordNodeRange(ctx.NodeRanges, node.Key, fullKey, startOffset, ctx.Buffer.Count - startOffset);
                        break;
                    }

                    case BinaryNodeKind.Repeat:
                    {
                        var count = ResolveRepeatEncodeCount(node, fullKey, fieldValues, ctx);
                        for (var idx = 0; idx < count; idx++)
                        {
                            var itemPrefix = node.IndexRepeatKeys && !string.IsNullOrWhiteSpace(node.Key)
                                ? $"{fullKey}[{idx}]"
                                : keyPrefix;
                            if (!EncodeNodeList(node.Children, fieldValues, itemPrefix, depth + 1, ctx, out error))
                            {
                                return false;
                            }
                        }

                        RecordNodeRange(ctx.NodeRanges, node.Key, fullKey, startOffset, ctx.Buffer.Count - startOffset);
                        break;
                    }
                }
            }

            return true;
        }

        // ==================== 辅助方法 ====================

        private static int ResolveBoundedByteLength(
            BinaryNode node,
            int cursor,
            int limit,
            IReadOnlyList<BinaryNode> siblings,
            int siblingIndex,
            DecodeContext ctx)
        {
            if (!string.IsNullOrWhiteSpace(node.LengthRefKey) &&
                ctx.IntValues.TryGetValue(node.LengthRefKey, out var refLen))
            {
                if (refLen < 0 || refLen > limit - cursor)
                {
                    return -1;
                }

                return (int)refLen;
            }

            if (node.FixedLength > 0)
            {
                return node.FixedLength;
            }

            // ReadToEnd：扣除同一层级后续固定宽度节点（如尾部 Checksum）的字节数。
            var trailingFixed = 0;
            for (var j = siblingIndex + 1; j < siblings.Count; j++)
            {
                if (TryComputeNodeFixedSize(siblings[j], out var sz))
                {
                    trailingFixed += sz;
                }
            }

            return Math.Max(0, limit - cursor - trailingFixed);
        }

        private static bool TryComputeFixedSize(IReadOnlyList<BinaryNode> nodes, out int total)
        {
            total = 0;
            foreach (var n in nodes)
            {
                if (!TryComputeNodeFixedSize(n, out var sz))
                {
                    return false;
                }

                total += sz;
            }

            return true;
        }

        private static bool TryComputeNodeFixedSize(BinaryNode node, out int size)
        {
            size = 0;
            switch (node.Kind)
            {
                case BinaryNodeKind.Const:
                    size = CustomBinaryProtocolEngine.ParseSyncHeader(node.ConstHex).Length;
                    return true;
                case BinaryNodeKind.Scalar:
                case BinaryNodeKind.Length:
                    size = BinaryNode.GetScalarSize(node.ScalarType);
                    return true;
                case BinaryNodeKind.BitGroup:
                    size = ClampBitGroupSize(node.ByteSize);
                    return true;
                case BinaryNodeKind.Checksum:
                    size = BinaryChecksum.GetSize(node.ChecksumKind);
                    return true;
                case BinaryNodeKind.Bytes when node.FixedLength > 0:
                    size = node.FixedLength;
                    return true;
                case BinaryNodeKind.Struct when node.FixedLength > 0:
                    size = node.FixedLength;
                    return true;
                default:
                    return false;
            }
        }

        private static bool ValidateChecksumNode(
            ReadOnlySpan<byte> frame,
            BinaryNode node,
            int offset,
            int size,
            DecodeContext ctx)
        {
            if (offset < 0 || size <= 0 || offset + size > frame.Length)
            {
                return false;
            }

            var expected = (uint)ReadUnsignedContainer(frame.Slice(offset, size), node.IsBigEndian);
            var (start, end) = ResolveChecksumBounds(frame.Length, node, ctx.NodeRanges);
            var slice = frame.Slice(start, end - start);
            var relSkip = offset >= start && offset + size <= end ? offset - start : -1;
            var actual = BinaryChecksum.ComputeUInt32(slice, node.ChecksumKind, relSkip, relSkip >= 0 ? size : 0);
            return actual == expected;
        }

        private static (int Start, int End) ResolveChecksumBounds(
            int frameLength,
            BinaryNode csNode,
            Dictionary<string, (int Start, int Length)> ranges)
        {
            var start = 0;
            if (!string.IsNullOrWhiteSpace(csNode.ChecksumStartNodeKey) &&
                ranges.TryGetValue(csNode.ChecksumStartNodeKey, out var startRange))
            {
                start = Math.Clamp(startRange.Start, 0, frameLength);
            }

            var end = frameLength;
            if (!string.IsNullOrWhiteSpace(csNode.ChecksumEndNodeKey) &&
                ranges.TryGetValue(csNode.ChecksumEndNodeKey, out var endRange))
            {
                end = Math.Clamp(endRange.Start + endRange.Length, start, frameLength);
            }

            return (start, end);
        }

        private static int ResolveTargetLength(BinaryNode lenNode, string scopePrefix, EncodeContext ctx)
        {
            if (!string.IsNullOrWhiteSpace(lenNode.TargetNodeKey))
            {
                var scopedTarget = CombineKey(scopePrefix, lenNode.TargetNodeKey);
                if (ctx.NodeRanges.TryGetValue(scopedTarget, out var scopedRange))
                {
                    return scopedRange.Length;
                }

                if (ctx.NodeRanges.TryGetValue(lenNode.TargetNodeKey, out var globalRange))
                {
                    return globalRange.Length;
                }
            }

            return 0;
        }

        private static int ResolveRepeatEncodeCount(
            BinaryNode node,
            string fullKey,
            IReadOnlyDictionary<string, string> fieldValues,
            EncodeContext ctx)
        {
            if (!string.IsNullOrWhiteSpace(node.RepeatCountRefKey) &&
                ctx.WrittenIntValues.TryGetValue(node.RepeatCountRefKey, out var refCnt))
            {
                return (int)Math.Clamp(refCnt, 0, 1024);
            }

            if (node.RepeatFixedCount > 0)
            {
                return node.RepeatFixedCount;
            }

            // 自动探测 fieldValues 中类似 "tlv[0].*"、"tlv[1].*" 的最大索引。
            if (node.IndexRepeatKeys && !string.IsNullOrWhiteSpace(fullKey))
            {
                var prefix = $"{fullKey}[";
                var maxIdx = -1;
                foreach (var k in fieldValues.Keys)
                {
                    if (!k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var close = k.IndexOf(']', prefix.Length);
                    if (close > prefix.Length &&
                        int.TryParse(k.AsSpan(prefix.Length, close - prefix.Length), NumberStyles.Integer, CultureInfo.InvariantCulture, out var idx) &&
                        idx > maxIdx)
                    {
                        maxIdx = idx;
                    }
                }

                return maxIdx + 1;
            }

            return 0;
        }

        private static bool TryReadLengthField(ReadOnlySpan<byte> slice, BinaryNode node, out int length)
        {
            length = 0;
            if (!TryReadScalarAsInt64(slice, node.ScalarType, node.IsBigEndian, out var raw))
            {
                return false;
            }

            if (node.LengthBitLength > 0)
            {
                var bitOffset = Math.Clamp(node.LengthBitOffset, 0, 31);
                var bitLen = Math.Clamp(node.LengthBitLength, 1, 31);
                var mask = (1L << bitLen) - 1L;
                raw = (raw >> bitOffset) & mask;
            }

            length = (int)(raw - node.LengthAdjustment);
            return length >= 0;
        }

        private static void WriteLengthField(Span<byte> destination, BinaryNode node, int value)
        {
            if (node.LengthBitLength > 0)
            {
                var existing = ReadUnsignedContainer(destination, node.IsBigEndian);
                var bitOffset = Math.Clamp(node.LengthBitOffset, 0, 31);
                var bitLen = Math.Clamp(node.LengthBitLength, 1, 31);
                var mask = (1UL << bitLen) - 1UL;
                existing = (existing & ~(mask << bitOffset)) | (((ulong)value & mask) << bitOffset);
                WriteUnsignedContainer(destination, existing, node.IsBigEndian);
            }
            else
            {
                WriteUnsignedContainer(destination, (ulong)Math.Max(0, value), node.IsBigEndian);
            }
        }

        private static bool TryReadScalar(
            ReadOnlySpan<byte> slice,
            BinaryScalarType scalarType,
            bool isBigEndian,
            out double doubleVal,
            out long intVal,
            out bool isInt)
        {
            doubleVal = 0;
            intVal = 0;
            isInt = true;

            switch (scalarType)
            {
                case BinaryScalarType.UInt8:
                    intVal = slice[0];
                    doubleVal = intVal;
                    return true;
                case BinaryScalarType.Int8:
                    intVal = (sbyte)slice[0];
                    doubleVal = intVal;
                    return true;
                case BinaryScalarType.UInt16:
                    intVal = isBigEndian ? BinaryPrimitives.ReadUInt16BigEndian(slice) : BinaryPrimitives.ReadUInt16LittleEndian(slice);
                    doubleVal = intVal;
                    return true;
                case BinaryScalarType.Int16:
                    intVal = isBigEndian ? BinaryPrimitives.ReadInt16BigEndian(slice) : BinaryPrimitives.ReadInt16LittleEndian(slice);
                    doubleVal = intVal;
                    return true;
                case BinaryScalarType.UInt32:
                    intVal = isBigEndian ? BinaryPrimitives.ReadUInt32BigEndian(slice) : BinaryPrimitives.ReadUInt32LittleEndian(slice);
                    doubleVal = intVal;
                    return true;
                case BinaryScalarType.Int32:
                    intVal = isBigEndian ? BinaryPrimitives.ReadInt32BigEndian(slice) : BinaryPrimitives.ReadInt32LittleEndian(slice);
                    doubleVal = intVal;
                    return true;
                case BinaryScalarType.Float32:
                    isInt = false;
                    doubleVal = isBigEndian ? BinaryPrimitives.ReadSingleBigEndian(slice) : BinaryPrimitives.ReadSingleLittleEndian(slice);
                    return true;
                case BinaryScalarType.Float64:
                    isInt = false;
                    doubleVal = isBigEndian ? BinaryPrimitives.ReadDoubleBigEndian(slice) : BinaryPrimitives.ReadDoubleLittleEndian(slice);
                    return true;
                default:
                    return false;
            }
        }

        private static bool TryReadScalarAsInt64(ReadOnlySpan<byte> slice, BinaryScalarType scalarType, bool isBigEndian, out long value)
        {
            value = 0;
            if (!TryReadScalar(slice, scalarType, isBigEndian, out _, out var iv, out var isInt) || !isInt)
            {
                return false;
            }

            value = iv;
            return true;
        }

        private static string EmitScalarField(
            List<ParsedField> destination,
            string fullKey,
            BinaryNode node,
            double doubleVal,
            long intVal,
            bool isInt)
        {
            if (isInt && node.EnumMap.Count > 0)
            {
                var rawStr = intVal.ToString(CultureInfo.InvariantCulture);
                if (node.EnumMap.TryGetValue(rawStr, out var mapped) ||
                    node.EnumMap.TryGetValue($"0x{intVal:X}", out mapped) ||
                    node.EnumMap.TryGetValue($"0x{intVal:X2}", out mapped))
                {
                    if (!string.IsNullOrWhiteSpace(fullKey))
                    {
                        destination.Add(ParsedField.Text(fullKey, mapped));
                    }

                    return mapped;
                }
            }

            var scale = Math.Abs(node.Scale) < 1e-12 ? 1.0 : node.Scale;
            var hasTransform = Math.Abs(scale - 1.0) >= 1e-12 || Math.Abs(node.Offset) >= 1e-12;
            var scaled = doubleVal * scale + node.Offset;
            var display = !hasTransform && isInt
                ? intVal.ToString(CultureInfo.InvariantCulture)
                : scaled.ToString("G6", CultureInfo.InvariantCulture);

            if (!string.IsNullOrWhiteSpace(fullKey))
            {
                destination.Add(ParsedField.Number(fullKey, scaled, node.Unit));
            }

            return display;
        }

        private static bool TryEncodeScalar(
            string? rawText,
            BinaryNode node,
            Span<byte> destination,
            out long intVal,
            out string? error)
        {
            intVal = 0;
            error = null;
            var effective = string.IsNullOrWhiteSpace(rawText) ? "0" : ReverseEnumOrRaw(rawText.Trim(), node.EnumMap);
            var scale = Math.Abs(node.Scale) < 1e-12 ? 1.0 : node.Scale;

            if (node.ScalarType is BinaryScalarType.Float32 or BinaryScalarType.Float64)
            {
                if (!double.TryParse(effective, NumberStyles.Float, CultureInfo.InvariantCulture, out var f))
                {
                    error = $"字段 '{node.Key}' 浮点值 '{rawText}' 无效。";
                    return false;
                }

                var unscaled = (f - node.Offset) / scale;
                if (node.ScalarType == BinaryScalarType.Float32)
                {
                    if (node.IsBigEndian) BinaryPrimitives.WriteSingleBigEndian(destination, (float)unscaled);
                    else BinaryPrimitives.WriteSingleLittleEndian(destination, (float)unscaled);
                }
                else
                {
                    if (node.IsBigEndian) BinaryPrimitives.WriteDoubleBigEndian(destination, unscaled);
                    else BinaryPrimitives.WriteDoubleLittleEndian(destination, unscaled);
                }

                return true;
            }

            long rawInt;
            var hasTransform = Math.Abs(scale - 1.0) > 1e-12 || Math.Abs(node.Offset) > 1e-12;
            if (hasTransform &&
                double.TryParse(effective, NumberStyles.Float, CultureInfo.InvariantCulture, out var d))
            {
                rawInt = (long)Math.Round((d - node.Offset) / scale);
            }
            else if (!TryParseInt64Flexible(effective, out rawInt))
            {
                error = $"字段 '{node.Key}' 整数值 '{rawText}' 无效。";
                return false;
            }

            switch (node.ScalarType)
            {
                case BinaryScalarType.UInt8:
                    var u8 = (byte)Math.Clamp(rawInt, 0, byte.MaxValue);
                    destination[0] = u8;
                    intVal = u8;
                    return true;
                case BinaryScalarType.Int8:
                    var i8 = (sbyte)Math.Clamp(rawInt, sbyte.MinValue, sbyte.MaxValue);
                    destination[0] = unchecked((byte)i8);
                    intVal = i8;
                    return true;
                case BinaryScalarType.UInt16:
                    var u16 = (ushort)Math.Clamp(rawInt, 0, ushort.MaxValue);
                    if (node.IsBigEndian) BinaryPrimitives.WriteUInt16BigEndian(destination, u16);
                    else BinaryPrimitives.WriteUInt16LittleEndian(destination, u16);
                    intVal = u16;
                    return true;
                case BinaryScalarType.Int16:
                    var i16 = (short)Math.Clamp(rawInt, short.MinValue, short.MaxValue);
                    if (node.IsBigEndian) BinaryPrimitives.WriteInt16BigEndian(destination, i16);
                    else BinaryPrimitives.WriteInt16LittleEndian(destination, i16);
                    intVal = i16;
                    return true;
                case BinaryScalarType.UInt32:
                    var u32 = (uint)Math.Clamp(rawInt, 0, uint.MaxValue);
                    if (node.IsBigEndian) BinaryPrimitives.WriteUInt32BigEndian(destination, u32);
                    else BinaryPrimitives.WriteUInt32LittleEndian(destination, u32);
                    intVal = u32;
                    return true;
                case BinaryScalarType.Int32:
                    var i32 = (int)Math.Clamp(rawInt, int.MinValue, int.MaxValue);
                    if (node.IsBigEndian) BinaryPrimitives.WriteInt32BigEndian(destination, i32);
                    else BinaryPrimitives.WriteInt32LittleEndian(destination, i32);
                    intVal = i32;
                    return true;
                default:
                    return false;
            }
        }

        private static ulong ReadUnsignedContainer(ReadOnlySpan<byte> slice, bool isBigEndian) => slice.Length switch
        {
            1 => slice[0],
            2 => isBigEndian ? BinaryPrimitives.ReadUInt16BigEndian(slice) : BinaryPrimitives.ReadUInt16LittleEndian(slice),
            4 => isBigEndian ? BinaryPrimitives.ReadUInt32BigEndian(slice) : BinaryPrimitives.ReadUInt32LittleEndian(slice),
            _ => 0
        };

        private static void WriteUnsignedContainer(Span<byte> dest, ulong val, bool isBigEndian)
        {
            switch (dest.Length)
            {
                case 1:
                    dest[0] = (byte)(val & 0xFF);
                    break;
                case 2:
                    if (isBigEndian) BinaryPrimitives.WriteUInt16BigEndian(dest, (ushort)(val & 0xFFFF));
                    else BinaryPrimitives.WriteUInt16LittleEndian(dest, (ushort)(val & 0xFFFF));
                    break;
                case 4:
                    if (isBigEndian) BinaryPrimitives.WriteUInt32BigEndian(dest, (uint)(val & 0xFFFF_FFFF));
                    else BinaryPrimitives.WriteUInt32LittleEndian(dest, (uint)(val & 0xFFFF_FFFF));
                    break;
            }
        }

        private static void WriteUnsigned(Span<byte> dest, uint val, bool isBigEndian) =>
            WriteUnsignedContainer(dest, val, isBigEndian);

        private static int ClampBitGroupSize(int byteSize) => byteSize switch
        {
            2 => 2,
            4 => 4,
            _ => 1
        };

        private static string CombineKey(string prefix, string key)
        {
            if (string.IsNullOrWhiteSpace(key))
            {
                return string.Empty;
            }

            return string.IsNullOrWhiteSpace(prefix) ? key : $"{prefix}.{key}";
        }

        private static void RecordIntValue(Dictionary<string, long> map, string localKey, string fullKey, long value)
        {
            if (!string.IsNullOrWhiteSpace(localKey))
            {
                map[localKey] = value;
            }

            if (!string.IsNullOrWhiteSpace(fullKey))
            {
                map[fullKey] = value;
            }
        }

        private static void RecordNodeRange(Dictionary<string, (int Start, int Length)> map, string localKey, string fullKey, int start, int length)
        {
            if (!string.IsNullOrWhiteSpace(localKey))
            {
                map[localKey] = (start, length);
            }

            if (!string.IsNullOrWhiteSpace(fullKey))
            {
                map[fullKey] = (start, length);
            }
        }

        private static string? LookupFieldValue(
            IReadOnlyDictionary<string, string> values,
            string fullKey,
            string localKey,
            string? defaultValue)
        {
            if (!string.IsNullOrWhiteSpace(fullKey) && values.TryGetValue(fullKey, out var v))
            {
                return v;
            }

            if (!string.IsNullOrWhiteSpace(localKey) && values.TryGetValue(localKey, out var lv))
            {
                return lv;
            }

            return defaultValue;
        }

        private static string ReverseEnumOrRaw(string raw, Dictionary<string, string> enumMap)
        {
            foreach (var kv in enumMap)
            {
                if (string.Equals(kv.Value, raw, StringComparison.OrdinalIgnoreCase))
                {
                    return kv.Key;
                }
            }

            return raw;
        }

        private static bool TryParseMatchInt(string? text, out long value) => TryParseInt64Flexible(text, out value);

        private static bool TryParseInt64Flexible(string? text, out long value)
        {
            value = 0;
            if (string.IsNullOrWhiteSpace(text))
            {
                return false;
            }

            var trimmed = text.Trim();
            if (trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            {
                return long.TryParse(trimmed[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value);
            }

            return long.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
        }
    }
}
