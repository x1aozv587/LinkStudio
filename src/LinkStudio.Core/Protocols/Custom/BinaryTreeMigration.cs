namespace LinkStudio.Core.Protocols.Custom
{
    /// <summary>
    /// 旧版扁平 BinaryFrame 规则向二进制协议 2.0 树状节点（BinaryNode）的无损迁移助手。
    /// </summary>
    public static class BinaryTreeMigration
    {
        /// <summary>
        /// 将旧版扁平 BinaryFrame 规则转换为等价的 BinaryNode 树；
        /// 若规则已包含 BinaryNodes，则直接返回现有树。
        /// </summary>
        public static List<BinaryNode> ToTreeNodes(CustomProtocolRule rule)
        {
            ArgumentNullException.ThrowIfNull(rule);
            if (rule.BinaryNodes.Count > 0)
            {
                return rule.BinaryNodes;
            }

            var nodes = new List<BinaryNode>();
            var headerSlots = new SortedDictionary<int, (int Size, BinaryNode Node)>();

            // 1. 同步帧头
            var syncBytes = CustomBinaryProtocolEngine.ParseSyncHeader(rule.SyncHeaderHex);
            if (syncBytes.Length > 0)
            {
                headerSlots[0] = (syncBytes.Length, new BinaryNode
                {
                    Key = "sync",
                    Name = "帧头",
                    Kind = BinaryNodeKind.Const,
                    ConstHex = BitConverter.ToString(syncBytes).Replace("-", " ", StringComparison.Ordinal)
                });
            }

            // 2. 命令字
            if (rule.CmdSize > 0 && rule.CmdOffset >= 0 && rule.CmdOffset < rule.PayloadOffset)
            {
                headerSlots[rule.CmdOffset] = (rule.CmdSize, new BinaryNode
                {
                    Key = "cmd",
                    Name = "命令",
                    Kind = BinaryNodeKind.Scalar,
                    ScalarType = SizeToUnsignedScalar(rule.CmdSize),
                    IsBigEndian = false
                });
            }

            // 3. 载荷长度字段
            if (rule.LengthSize > 0 && rule.LengthOffset >= 0 && rule.LengthOffset < rule.PayloadOffset)
            {
                headerSlots[rule.LengthOffset] = (rule.LengthSize, new BinaryNode
                {
                    Key = "len",
                    Name = "长度",
                    Kind = BinaryNodeKind.Length,
                    ScalarType = SizeToUnsignedScalar(rule.LengthSize),
                    IsBigEndian = rule.LengthIsBigEndian,
                    LengthBitOffset = rule.LengthBitOffset,
                    LengthBitLength = rule.LengthBitLength,
                    TargetNodeKey = "payload"
                });
            }

            // 4. 帧头内嵌校验字段（ChecksumAtEnd == false）
            var checksumSize = BinaryChecksum.GetSize(rule.ChecksumKind);
            if (checksumSize > 0 && !rule.ChecksumAtEnd && rule.ChecksumOffset >= 0 && rule.ChecksumOffset < rule.PayloadOffset)
            {
                headerSlots[rule.ChecksumOffset] = (checksumSize, new BinaryNode
                {
                    Key = "checksum",
                    Name = "校验",
                    Kind = BinaryNodeKind.Checksum,
                    ChecksumKind = rule.ChecksumKind,
                    IsBigEndian = rule.ChecksumIsBigEndian
                });
            }

            // 按偏移顺序拼装帧头节点，中间空隙以保留字节填充，确保偏移与旧规则 100% 对齐。
            var cursor = 0;
            foreach (var (offset, (size, node)) in headerSlots)
            {
                if (offset > cursor)
                {
                    nodes.Add(new BinaryNode
                    {
                        Key = $"rsv_{cursor}",
                        Name = "保留",
                        Kind = BinaryNodeKind.Bytes,
                        FixedLength = offset - cursor
                    });
                    cursor = offset;
                }

                if (offset == cursor)
                {
                    nodes.Add(node);
                    cursor += size;
                }
            }

            if (rule.PayloadOffset > cursor)
            {
                nodes.Add(new BinaryNode
                {
                    Key = $"rsv_{cursor}",
                    Name = "保留",
                    Kind = BinaryNodeKind.Bytes,
                    FixedLength = rule.PayloadOffset - cursor
                });
            }

            // 5. 载荷节点（按 CommandRules 生成 Switch 或 Struct）
            var payloadNode = BuildPayloadNode(rule);
            nodes.Add(payloadNode);

            // 6. 尾部校验字段（ChecksumAtEnd == true）
            if (checksumSize > 0 && rule.ChecksumAtEnd)
            {
                nodes.Add(new BinaryNode
                {
                    Key = "checksum",
                    Name = "校验",
                    Kind = BinaryNodeKind.Checksum,
                    ChecksumKind = rule.ChecksumKind,
                    IsBigEndian = rule.ChecksumIsBigEndian
                });
            }

            return nodes;
        }

        private static BinaryNode BuildPayloadNode(CustomProtocolRule rule)
        {
            var lengthRef = rule.LengthSize > 0 ? "len" : null;

            if (rule.CommandRules.Count == 0)
            {
                return new BinaryNode
                {
                    Key = "payload",
                    Name = "载荷",
                    Kind = BinaryNodeKind.Bytes,
                    LengthRefKey = lengthRef,
                    ReadToEnd = lengthRef is null
                };
            }

            if (rule.CmdSize <= 0 || rule.CommandRules.Count == 1 && rule.CmdSize == 0)
            {
                return new BinaryNode
                {
                    Key = "payload",
                    Name = "载荷",
                    Kind = BinaryNodeKind.Struct,
                    LengthRefKey = lengthRef,
                    ReadToEnd = lengthRef is null,
                    Children = ConvertFieldList(rule.CommandRules[0].Fields)
                };
            }

            var switchNode = new BinaryNode
            {
                Key = "payload_body",
                Name = "命令分支",
                Kind = BinaryNodeKind.Switch,
                DiscriminatorKey = "cmd"
            };

            foreach (var cmd in rule.CommandRules)
            {
                switchNode.Cases.Add(new BinarySwitchCase
                {
                    MatchValue = $"0x{cmd.CommandId:X2}",
                    Name = string.IsNullOrWhiteSpace(cmd.Name) ? $"0x{cmd.CommandId:X2}" : cmd.Name,
                    Children = ConvertFieldList(cmd.Fields)
                });
            }

            return new BinaryNode
            {
                Key = "payload",
                Name = "载荷",
                Kind = BinaryNodeKind.Struct,
                LengthRefKey = lengthRef,
                ReadToEnd = lengthRef is null,
                Children = [switchNode]
            };
        }

        private static List<BinaryNode> ConvertFieldList(List<BinaryFieldRule> fields)
        {
            var ordered = fields.OrderBy(f => f.Offset).ToList();
            var result = new List<BinaryNode>();
            var cursor = 0;

            var i = 0;
            while (i < ordered.Count)
            {
                var f = ordered[i];
                if (f.Offset > cursor)
                {
                    result.Add(new BinaryNode
                    {
                        Key = $"pad_{cursor}",
                        Name = "保留",
                        Kind = BinaryNodeKind.Bytes,
                        FixedLength = f.Offset - cursor
                    });
                    cursor = f.Offset;
                }

                // 合并同偏移的多个 BitField 为同一个 BitGroup 节点。
                if (f.DataType == BinaryFieldType.BitField)
                {
                    var groupOffset = f.Offset;
                    var bitFields = new List<BinaryFieldRule>();
                    while (i < ordered.Count && ordered[i].Offset == groupOffset && ordered[i].DataType == BinaryFieldType.BitField)
                    {
                        bitFields.Add(ordered[i]);
                        i++;
                    }

                    var maxBit = bitFields.Max(b => Math.Clamp(b.BitOffset, 0, 31) + Math.Clamp(b.BitLength, 1, 32));
                    var explicitSize = bitFields.Max(b => b.Length);
                    var byteSize = explicitSize is 1 or 2 or 4
                        ? explicitSize
                        : (maxBit <= 8 ? 1 : maxBit <= 16 ? 2 : 4);

                    var bitGroup = new BinaryNode
                    {
                        Key = $"flags_{groupOffset}",
                        Name = "位段标志",
                        Kind = BinaryNodeKind.BitGroup,
                        ByteSize = byteSize,
                        IsBigEndian = bitFields[0].IsBigEndian
                    };

                    foreach (var bf in bitFields)
                    {
                        bitGroup.Bits.Add(new BinaryBitSlice
                        {
                            Key = bf.Key,
                            Name = bf.Key,
                            BitOffset = bf.BitOffset,
                            BitLength = bf.BitLength,
                            EnumMap = new Dictionary<string, string>(bf.EnumMap, StringComparer.OrdinalIgnoreCase)
                        });
                    }

                    result.Add(bitGroup);
                    cursor = groupOffset + byteSize;
                    continue;
                }

                i++;
                var (node, size) = ConvertSingleField(f);
                result.Add(node);
                if (size > 0)
                {
                    cursor = f.Offset + size;
                }
            }

            return result;
        }

        private static (BinaryNode Node, int Size) ConvertSingleField(BinaryFieldRule field)
        {
            return field.DataType switch
            {
                BinaryFieldType.UInt8 => (MakeScalar(field, BinaryScalarType.UInt8), 1),
                BinaryFieldType.Int8 => (MakeScalar(field, BinaryScalarType.Int8), 1),
                BinaryFieldType.UInt16 => (MakeScalar(field, BinaryScalarType.UInt16), 2),
                BinaryFieldType.Int16 => (MakeScalar(field, BinaryScalarType.Int16), 2),
                BinaryFieldType.UInt32 => (MakeScalar(field, BinaryScalarType.UInt32), 4),
                BinaryFieldType.Int32 => (MakeScalar(field, BinaryScalarType.Int32), 4),
                BinaryFieldType.Float32 => (MakeScalar(field, BinaryScalarType.Float32), 4),
                BinaryFieldType.Utf8String => (new BinaryNode
                {
                    Key = field.Key,
                    Name = field.Key,
                    Kind = BinaryNodeKind.Bytes,
                    IsUtf8 = true,
                    FixedLength = Math.Max(1, field.Length),
                    Unit = field.Unit
                }, Math.Max(1, field.Length)),
                BinaryFieldType.RestUtf8 => (new BinaryNode
                {
                    Key = field.Key,
                    Name = field.Key,
                    Kind = BinaryNodeKind.Bytes,
                    IsUtf8 = true,
                    ReadToEnd = true,
                    Unit = field.Unit
                }, 0),
                BinaryFieldType.HexBytes => (new BinaryNode
                {
                    Key = field.Key,
                    Name = field.Key,
                    Kind = BinaryNodeKind.Bytes,
                    IsUtf8 = false,
                    FixedLength = Math.Max(1, field.Length),
                    ReadToEnd = field.Length <= 0,
                    Unit = field.Unit
                }, Math.Max(0, field.Length)),
                _ => (MakeScalar(field, BinaryScalarType.UInt8), 1)
            };
        }

        private static BinaryNode MakeScalar(BinaryFieldRule field, BinaryScalarType scalarType) => new()
        {
            Key = field.Key,
            Name = field.Key,
            Kind = BinaryNodeKind.Scalar,
            ScalarType = scalarType,
            IsBigEndian = field.IsBigEndian,
            Scale = field.Scale,
            Unit = field.Unit,
            EnumMap = new Dictionary<string, string>(field.EnumMap, StringComparer.OrdinalIgnoreCase)
        };

        private static BinaryScalarType SizeToUnsignedScalar(int size) => size switch
        {
            2 => BinaryScalarType.UInt16,
            4 => BinaryScalarType.UInt32,
            _ => BinaryScalarType.UInt8
        };
    }
}
