using LinkStudio.Core.Bus;
using LinkStudio.Core.Protocols;
using LinkStudio.Core.Protocols.Custom;
using Xunit;

namespace LinkStudio.Core.Tests
{
    public sealed class BinaryTreeCodecTests
    {
        private static List<BinaryNode> BuildNestedTlvTree() =>
        [
            new BinaryNode { Key = "sync", Name = "帧头", Kind = BinaryNodeKind.Const, ConstHex = "55" },
            new BinaryNode
            {
                Key = "perm",
                Name = "权限",
                Kind = BinaryNodeKind.BitGroup,
                ByteSize = 1,
                Bits =
                [
                    new BinaryBitSlice { Key = "perm.enc", Name = "加密", BitOffset = 0, BitLength = 1 },
                    new BinaryBitSlice { Key = "perm.ack", Name = "ACK", BitOffset = 1, BitLength = 1 }
                ]
            },
            new BinaryNode
            {
                Key = "len",
                Name = "长度",
                Kind = BinaryNodeKind.Length,
                ScalarType = BinaryScalarType.UInt16,
                TargetNodeKey = "payload"
            },
            new BinaryNode { Key = "sn", Name = "滚码", Kind = BinaryNodeKind.Scalar, ScalarType = BinaryScalarType.UInt16 },
            new BinaryNode { Key = "cmd", Name = "命令", Kind = BinaryNodeKind.Scalar, ScalarType = BinaryScalarType.UInt8 },
            new BinaryNode
            {
                Key = "payload",
                Name = "载荷",
                Kind = BinaryNodeKind.Struct,
                LengthRefKey = "len",
                Children =
                [
                    new BinaryNode
                    {
                        Key = "tlv",
                        Name = "TLV 列表",
                        Kind = BinaryNodeKind.Repeat,
                        IndexRepeatKeys = true,
                        Children =
                        [
                            new BinaryNode
                            {
                                Key = "tlen",
                                Name = "子长度",
                                Kind = BinaryNodeKind.Length,
                                ScalarType = BinaryScalarType.UInt8,
                                TargetNodeKey = "val"
                            },
                            new BinaryNode
                            {
                                Key = "tkey",
                                Name = "Key",
                                Kind = BinaryNodeKind.Scalar,
                                ScalarType = BinaryScalarType.UInt8,
                                EnumMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                                {
                                    ["1"] = "TEMP",
                                    ["2"] = "NOTE"
                                }
                            },
                            new BinaryNode
                            {
                                Key = "val",
                                Name = "内容",
                                Kind = BinaryNodeKind.Struct,
                                LengthRefKey = "tlen",
                                Children =
                                [
                                    new BinaryNode
                                    {
                                        Key = "val_branch",
                                        Name = "按 Key 分支",
                                        Kind = BinaryNodeKind.Switch,
                                        DiscriminatorKey = "tkey",
                                        Cases =
                                        [
                                            new BinarySwitchCase
                                            {
                                                MatchValue = "0x01",
                                                Name = "温度",
                                                Children =
                                                [
                                                    new BinaryNode
                                                    {
                                                        Key = "temp",
                                                        Name = "温度",
                                                        Kind = BinaryNodeKind.Scalar,
                                                        ScalarType = BinaryScalarType.Int16,
                                                        Scale = 0.1,
                                                        Unit = "℃"
                                                    }
                                                ]
                                            },
                                            new BinarySwitchCase
                                            {
                                                MatchValue = "0x02",
                                                Name = "备注",
                                                Children =
                                                [
                                                    new BinaryNode
                                                    {
                                                        Key = "note",
                                                        Name = "文本",
                                                        Kind = BinaryNodeKind.Bytes,
                                                        IsUtf8 = true,
                                                        ReadToEnd = true
                                                    }
                                                ]
                                            }
                                        ]
                                    }
                                ]
                            }
                        ]
                    }
                ]
            },
            new BinaryNode
            {
                Key = "crc",
                Name = "CRC16",
                Kind = BinaryNodeKind.Checksum,
                ChecksumKind = BinaryChecksumKind.Crc16Modbus
            }
        ];

        [Fact]
        public void EncodeAndDecode_NestedTlvWithBitGroupLengthAndChecksum_RoundTripsAndTracksSpans()
        {
            var tree = BuildNestedTlvTree();
            var values = new Dictionary<string, string>
            {
                ["perm.enc"] = "1",
                ["perm.ack"] = "1",
                ["sn"] = "1024",
                ["cmd"] = "0x05",
                ["tlv[0].tkey"] = "1",
                ["tlv[0].temp"] = "36.5",
                ["tlv[1].tkey"] = "2",
                ["tlv[1].note"] = "OK"
            };

            var encoded = BinaryTreeCodec.Encode(tree, values);
            Assert.True(encoded.Success, encoded.ErrorMessage);
            Assert.Equal(0x55, encoded.Bytes[0]);
            Assert.Equal(0x03, encoded.Bytes[1]); // bit0=1, bit1=1

            var decoded = BinaryTreeCodec.Decode(tree, encoded.Bytes);
            Assert.True(decoded.Success, decoded.ErrorMessage);
            Assert.True(decoded.ChecksumValid);
            Assert.Equal(encoded.Bytes.Length, decoded.ConsumedBytes);

            Assert.Equal("1", decoded.Fields.First(f => f.Key == "perm.enc").DisplayValue);
            Assert.Equal("1", decoded.Fields.First(f => f.Key == "perm.ack").DisplayValue);
            Assert.Equal("1024", decoded.Fields.First(f => f.Key == "sn").DisplayValue);
            Assert.Equal("5", decoded.Fields.First(f => f.Key == "cmd").DisplayValue);
            Assert.Equal("TEMP", decoded.Fields.First(f => f.Key == "tlv[0].tkey").DisplayValue);
            Assert.Equal(36.5, decoded.Fields.First(f => f.Key == "tlv[0].temp").NumberValue!.Value, 2);
            Assert.Equal("NOTE", decoded.Fields.First(f => f.Key == "tlv[1].tkey").DisplayValue);
            Assert.Equal("OK", decoded.Fields.First(f => f.Key == "tlv[1].note").DisplayValue);

            // 验证字节区间跟踪（供 HEX 双向高亮）
            var snSpan = decoded.Spans.First(s => s.Key == "sn");
            Assert.Equal(4, snSpan.StartByte);
            Assert.Equal(2, snSpan.ByteLength);
        }

        [Fact]
        public void EncodeAndDecode_16BitCrossByteBitGroup_WorksSymmetrically()
        {
            List<BinaryNode> tree =
            [
                new BinaryNode
                {
                    Key = "ctrl",
                    Name = "16位控制字",
                    Kind = BinaryNodeKind.BitGroup,
                    ByteSize = 2,
                    IsBigEndian = false,
                    Bits =
                    [
                        new BinaryBitSlice { Key = "ctrl.ver", Name = "版本", BitOffset = 0, BitLength = 4 },
                        new BinaryBitSlice { Key = "ctrl.ch", Name = "通道", BitOffset = 4, BitLength = 8 },
                        new BinaryBitSlice { Key = "ctrl.mode", Name = "模式", BitOffset = 12, BitLength = 4 }
                    ]
                }
            ];

            var enc = BinaryTreeCodec.Encode(tree, new Dictionary<string, string>
            {
                ["ctrl.ver"] = "5",
                ["ctrl.ch"] = "170",
                ["ctrl.mode"] = "9"
            });
            Assert.True(enc.Success, enc.ErrorMessage);
            Assert.Equal(2, enc.Bytes.Length);

            var dec = BinaryTreeCodec.Decode(tree, enc.Bytes);
            Assert.True(dec.Success, dec.ErrorMessage);
            Assert.Equal("5", dec.Fields.First(f => f.Key == "ctrl.ver").DisplayValue);
            Assert.Equal("170", dec.Fields.First(f => f.Key == "ctrl.ch").DisplayValue);
            Assert.Equal("9", dec.Fields.First(f => f.Key == "ctrl.mode").DisplayValue);
        }

        [Fact]
        public void BinaryFramerAndParser_HandlesFragmentedNoisyStreamForTreeProtocol()
        {
            var rule = new CustomProtocolRule
            {
                Name = "TreeProto",
                Kind = CustomProtocolKind.BinaryFrame,
                BinaryNodes = BuildNestedTlvTree()
            };

            var enc1 = CustomProtocolEncoder.EncodeBinary(rule, 0, new Dictionary<string, string>
            {
                ["perm.enc"] = "0",
                ["perm.ack"] = "1",
                ["sn"] = "10",
                ["cmd"] = "1",
                ["tlv[0].tkey"] = "1",
                ["tlv[0].temp"] = "25.0"
            });
            var enc2 = CustomProtocolEncoder.EncodeBinary(rule, 0, new Dictionary<string, string>
            {
                ["perm.enc"] = "1",
                ["perm.ack"] = "0",
                ["sn"] = "11",
                ["cmd"] = "2",
                ["tlv[0].tkey"] = "2",
                ["tlv[0].note"] = "HI"
            });
            Assert.True(enc1.Success && enc2.Success);

            // 拼接脏字节 + 帧 1 + 帧 2，再按 3 字节分片喂入流式切帧器
            var stream = new byte[] { 0xFF, 0x00, 0x12 }
                .Concat(enc1.Bytes)
                .Concat(enc2.Bytes)
                .ToArray();

            var framer = new BinaryFramer([rule]);
            var parser = new ConfigurableBinaryParser([rule]);
            var rawFrames = new List<RawFrame>();
            for (var offset = 0; offset < stream.Length; offset += 3)
            {
                var slice = stream.AsSpan(offset, Math.Min(3, stream.Length - offset));
                rawFrames.AddRange(framer.Feed(slice, 1000 + offset, "ch1"));
            }

            Assert.Equal(2, rawFrames.Count);
            Assert.True(parser.TryParse(rawFrames[0], out var parsed1) && parsed1 is { IsValid: true });
            Assert.Equal("10", parsed1!.Fields.First(f => f.Key == "sn").DisplayValue);
            Assert.Equal(25.0, parsed1.Fields.First(f => f.Key == "tlv[0].temp").NumberValue!.Value, 2);

            Assert.True(parser.TryParse(rawFrames[1], out var parsed2) && parsed2 is { IsValid: true });
            Assert.Equal("11", parsed2!.Fields.First(f => f.Key == "sn").DisplayValue);
            Assert.Equal("HI", parsed2.Fields.First(f => f.Key == "tlv[0].note").DisplayValue);
        }

        [Fact]
        public void Decode_DetectsCorruptedChecksum()
        {
            var tree = BuildNestedTlvTree();
            var enc = BinaryTreeCodec.Encode(tree, new Dictionary<string, string>
            {
                ["sn"] = "42",
                ["cmd"] = "1",
                ["tlv[0].tkey"] = "1",
                ["tlv[0].temp"] = "12.3"
            });
            Assert.True(enc.Success);

            var corrupted = enc.Bytes.ToArray();
            corrupted[^1] ^= 0xFF;

            var dec = BinaryTreeCodec.Decode(tree, corrupted);
            Assert.False(dec.Success);
            Assert.False(dec.ChecksumValid);
        }

        [Fact]
        public void Migration_ConvertsLegacyBinaryRuleAndRoundTrips()
        {
            var legacy = new CustomProtocolRule
            {
                Name = "LegacyDemo",
                Kind = CustomProtocolKind.BinaryFrame,
                SyncHeaderHex = "AA 55",
                CmdOffset = 2,
                CmdSize = 1,
                LengthOffset = 3,
                LengthSize = 1,
                PayloadOffset = 4,
                ChecksumKind = BinaryChecksumKind.Crc16Modbus,
                ChecksumAtEnd = true,
                CommandRules =
                [
                    new BinaryCommandRule
                    {
                        CommandId = 0x10,
                        Name = "Sensor",
                        Fields =
                        [
                            new BinaryFieldRule { Key = "temp", Offset = 0, DataType = BinaryFieldType.Int16, Scale = 0.01, Unit = "℃" },
                            new BinaryFieldRule { Key = "flag.ok", Offset = 2, DataType = BinaryFieldType.BitField, BitOffset = 0, BitLength = 1 }
                        ]
                    }
                ]
            };

            var legacyEnc = CustomProtocolEncoder.EncodeBinary(legacy, 0x10, new Dictionary<string, string>
            {
                ["temp"] = "23.45",
                ["flag.ok"] = "1"
            });
            Assert.True(legacyEnc.Success, legacyEnc.ErrorMessage);

            var migratedNodes = BinaryTreeMigration.ToTreeNodes(legacy);
            var dec = BinaryTreeCodec.Decode(migratedNodes, legacyEnc.Bytes);
            Assert.True(dec.Success, dec.ErrorMessage);
            Assert.Equal(23.45, dec.Fields.First(f => f.Key == "temp").NumberValue!.Value, 2);
            Assert.Equal("1", dec.Fields.First(f => f.Key == "flag.ok").DisplayValue);

            var treeEnc = BinaryTreeCodec.Encode(migratedNodes, new Dictionary<string, string>
            {
                ["cmd"] = "0x10",
                ["temp"] = "23.45",
                ["flag.ok"] = "1"
            });
            Assert.True(treeEnc.Success, treeEnc.ErrorMessage);
            Assert.Equal(legacyEnc.Bytes, treeEnc.Bytes);
        }
    }
}
