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

        [Fact]
        public void MultipleTreeRulesEnabledSimultaneously_DoNotFalseMatchEarlierRuleAsCrcErr()
        {
            var modbusRule = new CustomProtocolRule
            {
                Name = "Modbus03",
                Enabled = true,
                Kind = CustomProtocolKind.BinaryFrame,
                BinaryNodes =
                [
                    new BinaryNode { Key = "hdr", Kind = BinaryNodeKind.Const, ConstHex = "01 03" },
                    new BinaryNode { Key = "len", Kind = BinaryNodeKind.Length, ScalarType = BinaryScalarType.UInt8, TargetNodeKey = "data" },
                    new BinaryNode { Key = "data", Kind = BinaryNodeKind.Bytes, LengthRefKey = "len" },
                    new BinaryNode { Key = "crc", Kind = BinaryNodeKind.Checksum, ChecksumKind = BinaryChecksumKind.Crc16Modbus }
                ]
            };

            var tfminiRule = new CustomProtocolRule
            {
                Name = "TFmini",
                Enabled = true,
                Kind = CustomProtocolKind.BinaryFrame,
                BinaryNodes =
                [
                    new BinaryNode { Key = "hdr", Kind = BinaryNodeKind.Const, ConstHex = "59 59" },
                    new BinaryNode { Key = "dist", Kind = BinaryNodeKind.Scalar, ScalarType = BinaryScalarType.UInt16 },
                    new BinaryNode { Key = "strength", Kind = BinaryNodeKind.Scalar, ScalarType = BinaryScalarType.UInt16 },
                    new BinaryNode { Key = "temp", Kind = BinaryNodeKind.Scalar, ScalarType = BinaryScalarType.UInt16, Scale = 0.125, Offset = -256.0, Unit = "℃" },
                    new BinaryNode { Key = "sum", Kind = BinaryNodeKind.Checksum, ChecksumKind = BinaryChecksumKind.Sum8 }
                ]
            };

            var tuyaRule = new CustomProtocolRule
            {
                Name = "Tuya",
                Enabled = true,
                Kind = CustomProtocolKind.BinaryFrame,
                BinaryNodes =
                [
                    new BinaryNode { Key = "hdr", Kind = BinaryNodeKind.Const, ConstHex = "55 AA" },
                    new BinaryNode { Key = "ver", Kind = BinaryNodeKind.Scalar, ScalarType = BinaryScalarType.UInt8 },
                    new BinaryNode { Key = "cmd", Kind = BinaryNodeKind.Scalar, ScalarType = BinaryScalarType.UInt8 },
                    new BinaryNode { Key = "len", Kind = BinaryNodeKind.Length, ScalarType = BinaryScalarType.UInt16, IsBigEndian = true, TargetNodeKey = "payload" },
                    new BinaryNode { Key = "payload", Kind = BinaryNodeKind.Bytes, LengthRefKey = "len" },
                    new BinaryNode { Key = "sum", Kind = BinaryNodeKind.Checksum, ChecksumKind = BinaryChecksumKind.Sum8 }
                ]
            };

            var parser = new ConfigurableBinaryParser(() => [modbusRule, tfminiRule, tuyaRule]);

            // TFmini 报文：59 59 64 00 C8 00 00 08 E6（dist=100, strength=200, tempRaw=2048 -> 2048*0.125-256 = 0℃）
            var tfFrame = new RawFrame("ch1", PacketDirection.Rx, 1, new byte[] { 0x59, 0x59, 0x64, 0x00, 0xC8, 0x00, 0x00, 0x08, 0xE6 });
            Assert.True(parser.TryParse(tfFrame, out var tfParsed));
            Assert.NotNull(tfParsed);
            Assert.True(tfParsed!.IsValid, tfParsed.ErrorMessage);
            Assert.Equal("TFmini", tfParsed.ProtocolName);
            Assert.Equal(100, tfParsed.Fields.First(f => f.Key == "dist").NumberValue!.Value, 3);
            Assert.Equal(0.0, tfParsed.Fields.First(f => f.Key == "temp").NumberValue!.Value, 3);

            // Tuya 报文：55 AA 00 00 00 00 FF
            var tuyaFrame = new RawFrame("ch1", PacketDirection.Rx, 2, new byte[] { 0x55, 0xAA, 0x00, 0x00, 0x00, 0x00, 0xFF });
            Assert.True(parser.TryParse(tuyaFrame, out var tuyaParsed));
            Assert.NotNull(tuyaParsed);
            Assert.True(tuyaParsed!.IsValid, tuyaParsed.ErrorMessage);
            Assert.Equal("Tuya", tuyaParsed.ProtocolName);
        }

        [Fact]
        public void TryDetermineFrameLength_SupportsTopLevelRepeatAndSwitch()
        {
            List<BinaryNode> repeatTree =
            [
                new BinaryNode { Key = "hdr", Kind = BinaryNodeKind.Const, ConstHex = "AA" },
                new BinaryNode
                {
                    Key = "items",
                    Kind = BinaryNodeKind.Repeat,
                    RepeatFixedCount = 2,
                    Children =
                    [
                        new BinaryNode { Key = "v", Kind = BinaryNodeKind.Scalar, ScalarType = BinaryScalarType.UInt8 }
                    ]
                }
            ];

            Assert.True(BinaryTreeCodec.TryDetermineFrameLength(repeatTree, new byte[] { 0xAA, 0x01, 0x02 }, out var repeatLen, out var invalid));
            Assert.False(invalid);
            Assert.Equal(3, repeatLen);

            // 声明 2 项但报文仅包含 1 项时，Decode 应严格判失败
            var truncatedRepeat = BinaryTreeCodec.Decode(repeatTree, new byte[] { 0xAA, 0x01 });
            Assert.False(truncatedRepeat.Success);
            Assert.Contains("期望 2 项", truncatedRepeat.ErrorMessage);

            List<BinaryNode> switchTree =
            [
                new BinaryNode { Key = "hdr", Kind = BinaryNodeKind.Const, ConstHex = "BB" },
                new BinaryNode { Key = "cmd", Kind = BinaryNodeKind.Scalar, ScalarType = BinaryScalarType.UInt8 },
                new BinaryNode
                {
                    Key = "body",
                    Kind = BinaryNodeKind.Switch,
                    DiscriminatorKey = "cmd",
                    Cases =
                    [
                        new BinarySwitchCase
                        {
                            MatchValue = "1",
                            Children = [new BinaryNode { Key = "u16", Kind = BinaryNodeKind.Scalar, ScalarType = BinaryScalarType.UInt16 }]
                        },
                        new BinarySwitchCase
                        {
                            MatchValue = "2",
                            Children = [new BinaryNode { Key = "u32", Kind = BinaryNodeKind.Scalar, ScalarType = BinaryScalarType.UInt32 }]
                        }
                    ]
                }
            ];

            Assert.True(BinaryTreeCodec.TryDetermineFrameLength(switchTree, new byte[] { 0xBB, 0x01, 0x10, 0x20 }, out var swLen1, out _));
            Assert.Equal(4, swLen1);
            Assert.True(BinaryTreeCodec.TryDetermineFrameLength(switchTree, new byte[] { 0xBB, 0x02, 0x01, 0x02, 0x03, 0x04 }, out var swLen2, out _));
            Assert.Equal(6, swLen2);
        }

        [Fact]
        public void EncodeAndDecode_ScalarOffset_UbxFletcher16_AndCrc32_WorkSymmetrically()
        {
            // 1. Scalar Scale + Offset（Y = X * 0.125 - 256）
            List<BinaryNode> offsetTree =
            [
                new BinaryNode { Key = "hdr", Kind = BinaryNodeKind.Const, ConstHex = "B5 62" },
                new BinaryNode { Key = "temp", Kind = BinaryNodeKind.Scalar, ScalarType = BinaryScalarType.UInt16, Scale = 0.125, Offset = -256.0, Unit = "℃" },
                new BinaryNode
                {
                    Key = "ck",
                    Kind = BinaryNodeKind.Checksum,
                    ChecksumKind = BinaryChecksumKind.UbxFletcher16,
                    ChecksumStartNodeKey = "temp",
                    ChecksumEndNodeKey = "temp"
                }
            ];

            var ubxEnc = BinaryTreeCodec.Encode(offsetTree, new Dictionary<string, string> { ["temp"] = "25.0" });
            Assert.True(ubxEnc.Success, ubxEnc.ErrorMessage);
            var ubxDec = BinaryTreeCodec.Decode(offsetTree, ubxEnc.Bytes);
            Assert.True(ubxDec.Success, ubxDec.ErrorMessage);
            Assert.Equal(25.0, ubxDec.Fields.First(f => f.Key == "temp").NumberValue!.Value, 3);

            // 2. IEEE 802.3 CRC-32（4 字节校验）
            List<BinaryNode> crc32Tree =
            [
                new BinaryNode { Key = "hdr", Kind = BinaryNodeKind.Const, ConstHex = "AA 55" },
                new BinaryNode { Key = "val", Kind = BinaryNodeKind.Scalar, ScalarType = BinaryScalarType.UInt32 },
                new BinaryNode { Key = "crc32", Kind = BinaryNodeKind.Checksum, ChecksumKind = BinaryChecksumKind.Crc32 }
            ];

            var c32Enc = BinaryTreeCodec.Encode(crc32Tree, new Dictionary<string, string> { ["val"] = "305419896" });
            Assert.True(c32Enc.Success, c32Enc.ErrorMessage);
            Assert.Equal(10, c32Enc.Bytes.Length);
            var c32Dec = BinaryTreeCodec.Decode(crc32Tree, c32Enc.Bytes);
            Assert.True(c32Dec.Success, c32Dec.ErrorMessage);
            Assert.Equal(305419896, c32Dec.Fields.First(f => f.Key == "val").NumberValue!.Value, 0);
        }

        [Fact]
        public void Decode_RejectsTruncatedLengthRef_And_SwitchSupportsLargeCommandId_And_LegacyCrc32Works()
        {
            // 1. 残帧：TLV 声明 3 字节但仅剩 2 字节（AA 07 01 01 AB 02 03 CD EF）必须严格拒绝
            List<BinaryNode> tlvTree =
            [
                new BinaryNode { Key = "hdr", Kind = BinaryNodeKind.Const, ConstHex = "AA" },
                new BinaryNode { Key = "total", Kind = BinaryNodeKind.Length, ScalarType = BinaryScalarType.UInt8, TargetNodeKey = "payload" },
                new BinaryNode
                {
                    Key = "payload",
                    Kind = BinaryNodeKind.Struct,
                    LengthRefKey = "total",
                    Children =
                    [
                        new BinaryNode
                        {
                            Key = "items",
                            Kind = BinaryNodeKind.Repeat,
                            IndexRepeatKeys = true,
                            Children =
                            [
                                new BinaryNode { Key = "t", Kind = BinaryNodeKind.Scalar, ScalarType = BinaryScalarType.UInt8 },
                                new BinaryNode { Key = "l", Kind = BinaryNodeKind.Length, ScalarType = BinaryScalarType.UInt8, TargetNodeKey = "v" },
                                new BinaryNode { Key = "v", Kind = BinaryNodeKind.Bytes, LengthRefKey = "l" }
                            ]
                        }
                    ]
                }
            ];

            var truncatedInner = BinaryTreeCodec.Decode(tlvTree, new byte[] { 0xAA, 0x07, 0x01, 0x01, 0xAB, 0x02, 0x03, 0xCD, 0xEF });
            Assert.False(truncatedInner.Success);

            var truncatedOuter = BinaryTreeCodec.Decode(tlvTree, new byte[] { 0xAA, 0x07, 0x01, 0x01, 0xAB });
            Assert.False(truncatedOuter.Success);

            // 2. Switch 大命令字（0x8001 > MaxFrameBytes=4608）流式帧长计算与解码均正常
            List<BinaryNode> largeCmdTree =
            [
                new BinaryNode { Key = "hdr", Kind = BinaryNodeKind.Const, ConstHex = "AA" },
                new BinaryNode { Key = "cmd", Kind = BinaryNodeKind.Scalar, ScalarType = BinaryScalarType.UInt16, IsBigEndian = false },
                new BinaryNode
                {
                    Key = "body",
                    Kind = BinaryNodeKind.Switch,
                    DiscriminatorKey = "cmd",
                    Cases =
                    [
                        new BinarySwitchCase
                        {
                            MatchValue = "0x8001",
                            Children = [new BinaryNode { Key = "val", Kind = BinaryNodeKind.Scalar, ScalarType = BinaryScalarType.UInt8 }]
                        }
                    ]
                }
            ];

            var largeCmdFrame = new byte[] { 0xAA, 0x01, 0x80, 0xAB };
            Assert.True(BinaryTreeCodec.TryDetermineFrameLength(largeCmdTree, largeCmdFrame, out var largeCmdLen, out var invalid));
            Assert.False(invalid);
            Assert.Equal(4, largeCmdLen);
            var largeCmdDec = BinaryTreeCodec.Decode(largeCmdTree, largeCmdFrame);
            Assert.True(largeCmdDec.Success, largeCmdDec.ErrorMessage);
            Assert.Equal(0xAB, largeCmdDec.Fields.First(f => f.Key == "val").NumberValue!.Value, 0);

            // 3. 标准 CRC32 向量 "123456789" -> 0xCBF43926，且旧版编码器/校验器完整支持 32 位校验
            Assert.Equal(0xCBF4_3926U, BinaryChecksum.ComputeUInt32("123456789"u8, BinaryChecksumKind.Crc32));
            var legacyCrc32Rule = new CustomProtocolRule
            {
                Name = "LegacyCrc32",
                Kind = CustomProtocolKind.BinaryFrame,
                SyncHeaderHex = "AA 55",
                LengthOffset = 2,
                LengthSize = 1,
                PayloadOffset = 3,
                ChecksumKind = BinaryChecksumKind.Crc32,
                ChecksumAtEnd = true,
                CommandRules =
                [
                    new BinaryCommandRule
                    {
                        CommandId = 0,
                        Fields = [new BinaryFieldRule { Key = "v", Offset = 0, DataType = BinaryFieldType.UInt16 }]
                    }
                ]
            };

            var legacyEnc = CustomProtocolEncoder.EncodeBinary(legacyCrc32Rule, 0, new Dictionary<string, string> { ["v"] = "4660" });
            Assert.True(legacyEnc.Success, legacyEnc.ErrorMessage);
            Assert.Equal(9, legacyEnc.Bytes.Length);
            Assert.True(CustomBinaryProtocolEngine.ValidateChecksum(legacyCrc32Rule, legacyEnc.Bytes));
        }

        [Fact]
        public void BitGroupSubBitDrivesSwitchFraming_And_SameHeaderMultiRulePrefersValidChecksum()
        {
            // 1. BitGroup 子位段作为 Switch 判别字：AA 81 AB（0x81 低 2 位为 1 -> 命中 case 1 的 UInt8，总长 3 字节）
            List<BinaryNode> bitSwitchTree =
            [
                new BinaryNode { Key = "hdr", Kind = BinaryNodeKind.Const, ConstHex = "AA" },
                new BinaryNode
                {
                    Key = "status",
                    Kind = BinaryNodeKind.BitGroup,
                    ByteSize = 1,
                    Bits =
                    [
                        new BinaryBitSlice { Key = "cmd", Name = "命令", BitOffset = 0, BitLength = 2 },
                        new BinaryBitSlice { Key = "flags", Name = "标志", BitOffset = 2, BitLength = 6 }
                    ]
                },
                new BinaryNode
                {
                    Key = "body",
                    Kind = BinaryNodeKind.Switch,
                    DiscriminatorKey = "cmd",
                    Cases =
                    [
                        new BinarySwitchCase
                        {
                            MatchValue = "1",
                            Children = [new BinaryNode { Key = "val", Kind = BinaryNodeKind.Scalar, ScalarType = BinaryScalarType.UInt8 }]
                        }
                    ]
                }
            ];

            var bitFrame = new byte[] { 0xAA, 0x81, 0xAB };
            Assert.True(BinaryTreeCodec.TryDetermineFrameLength(bitSwitchTree, bitFrame, out var bitFrameLen, out var invalid));
            Assert.False(invalid);
            Assert.Equal(3, bitFrameLen);

            // 2. 同帧头（AA）但不同校验算法（Sum8 vs Xor8）的两条规则同时开启，优先命中校验通过的那条
            var ruleSum = new CustomProtocolRule
            {
                Name = "RuleSum8",
                Enabled = true,
                Kind = CustomProtocolKind.BinaryFrame,
                BinaryNodes =
                [
                    new BinaryNode { Key = "hdr", Kind = BinaryNodeKind.Const, ConstHex = "AA" },
                    new BinaryNode { Key = "val", Kind = BinaryNodeKind.Scalar, ScalarType = BinaryScalarType.UInt8 },
                    new BinaryNode { Key = "ck", Kind = BinaryNodeKind.Checksum, ChecksumKind = BinaryChecksumKind.Sum8 }
                ]
            };
            var ruleXor = new CustomProtocolRule
            {
                Name = "RuleXor8",
                Enabled = true,
                Kind = CustomProtocolKind.BinaryFrame,
                BinaryNodes =
                [
                    new BinaryNode { Key = "hdr", Kind = BinaryNodeKind.Const, ConstHex = "AA" },
                    new BinaryNode { Key = "val", Kind = BinaryNodeKind.Scalar, ScalarType = BinaryScalarType.UInt8 },
                    new BinaryNode { Key = "ck", Kind = BinaryNodeKind.Checksum, ChecksumKind = BinaryChecksumKind.Xor8 }
                ]
            };

            var parser = new ConfigurableBinaryParser(() => [ruleSum, ruleXor]);
            // AA ^ 02 = A8（命中 RuleXor8），而 AA + 02 = AC（RuleSum8 校验失败）
            Assert.True(parser.TryParse(new RawFrame("ch1", PacketDirection.Rx, 1, new byte[] { 0xAA, 0x02, 0xA8 }), out var parsed));
            Assert.NotNull(parsed);
            Assert.True(parsed!.IsValid, parsed.ErrorMessage);
            Assert.Equal("RuleXor8", parsed.ProtocolName);
        }

        [Fact]
        public void SameHeaderDifferentLengthRules_RequireFullFrameConsumption_And_BitGroupEncodeMatchesSwitch()
        {
            // 1. 同帧头（AA 55）不同帧长（4B vs 5B）规则并存：5B 合法帧不能被 4B 短规则抢走
            var shortRule = new CustomProtocolRule
            {
                Name = "Short4B",
                Enabled = true,
                Kind = CustomProtocolKind.BinaryFrame,
                BinaryNodes =
                [
                    new BinaryNode { Key = "hdr", Kind = BinaryNodeKind.Const, ConstHex = "AA 55" },
                    new BinaryNode { Key = "d1", Kind = BinaryNodeKind.Scalar, ScalarType = BinaryScalarType.UInt8 },
                    new BinaryNode { Key = "ck", Kind = BinaryNodeKind.Checksum, ChecksumKind = BinaryChecksumKind.Sum8 }
                ]
            };
            var longRule = new CustomProtocolRule
            {
                Name = "Long5B",
                Enabled = true,
                Kind = CustomProtocolKind.BinaryFrame,
                BinaryNodes =
                [
                    new BinaryNode { Key = "hdr", Kind = BinaryNodeKind.Const, ConstHex = "AA 55" },
                    new BinaryNode { Key = "d1", Kind = BinaryNodeKind.Scalar, ScalarType = BinaryScalarType.UInt8 },
                    new BinaryNode { Key = "d2", Kind = BinaryNodeKind.Scalar, ScalarType = BinaryScalarType.UInt8 },
                    new BinaryNode { Key = "ck", Kind = BinaryNodeKind.Checksum, ChecksumKind = BinaryChecksumKind.Sum8 }
                ]
            };

            // AA + 55 + 01 = 0x100 (Sum8=0x00), AA + 55 + 01 + 12 = 0x112 (Sum8=0x12)
            // 构造 d2 = 0x00 时：AA 55 01 00 00 的前 4 字节 Sum8 也恰好是 0x00，专测完整帧长约束！
            var parser = new ConfigurableBinaryParser(() => [shortRule, longRule]);
            var frame5B = new RawFrame("ch1", PacketDirection.Rx, 1, new byte[] { 0xAA, 0x55, 0x01, 0x00, 0x00 });
            Assert.True(parser.TryParse(frame5B, out var parsed5B));
            Assert.NotNull(parsed5B);
            Assert.True(parsed5B!.IsValid);
            Assert.Equal("Long5B", parsed5B.ProtocolName);
            Assert.Contains(parsed5B.Fields, f => f.Key == "d2");

            // 2. BitGroup 未填值（默认 0）及超位宽输入（2-bit 填 5 -> 实际写入 1）封包后，均能被自身解码通过
            List<BinaryNode> bitSwitchTree =
            [
                new BinaryNode { Key = "hdr", Kind = BinaryNodeKind.Const, ConstHex = "AA" },
                new BinaryNode
                {
                    Key = "ctrl",
                    Kind = BinaryNodeKind.BitGroup,
                    ByteSize = 1,
                    Bits = [new BinaryBitSlice { Key = "cmd", BitOffset = 0, BitLength = 2 }]
                },
                new BinaryNode
                {
                    Key = "body",
                    Kind = BinaryNodeKind.Switch,
                    DiscriminatorKey = "cmd",
                    Cases =
                    [
                        new BinarySwitchCase
                        {
                            MatchValue = "0",
                            Children = [new BinaryNode { Key = "v0", Kind = BinaryNodeKind.Scalar, ScalarType = BinaryScalarType.UInt8, DefaultValue = "0x11" }]
                        },
                        new BinarySwitchCase
                        {
                            MatchValue = "1",
                            Children = [new BinaryNode { Key = "v1", Kind = BinaryNodeKind.Scalar, ScalarType = BinaryScalarType.UInt8, DefaultValue = "0x22" }]
                        }
                    ]
                }
            ];

            // 未填写 cmd -> 默认写入 0 -> 应走 case 0 生成 3 字节 [AA 00 11]
            var encDefault = BinaryTreeCodec.Encode(bitSwitchTree);
            Assert.True(encDefault.Success, encDefault.ErrorMessage);
            Assert.Equal(new byte[] { 0xAA, 0x00, 0x11 }, encDefault.Bytes);
            Assert.True(BinaryTreeCodec.Decode(bitSwitchTree, encDefault.Bytes).Success);

            // 2-bit 填写 5 -> 掩码写入 1 -> 应走 case 1 生成 3 字节 [AA 01 22]
            var encMasked = BinaryTreeCodec.Encode(bitSwitchTree, new Dictionary<string, string> { ["cmd"] = "5" });
            Assert.True(encMasked.Success, encMasked.ErrorMessage);
            Assert.Equal(new byte[] { 0xAA, 0x01, 0x22 }, encMasked.Bytes);
            Assert.True(BinaryTreeCodec.Decode(bitSwitchTree, encMasked.Bytes).Success);
        }

        [Fact]
        public void Encode_NestedHeaderChecksums_ComputesInnerBeforeOuter()
        {
            // 双层嵌套协议：外层校验位于帧头（覆盖 outer_payload），内层校验位于载荷内部（覆盖 inner_body）。
            // 编码时必须先回填内层 CRC（0x7363 -> 63 73），再计算外层 CRC（0xED36 -> 36 ED）。
            List<BinaryNode> nestedTree =
            [
                new BinaryNode { Key = "outer_head", Kind = BinaryNodeKind.Const, ConstHex = "01" },
                new BinaryNode
                {
                    Key = "outer_crc",
                    Kind = BinaryNodeKind.Checksum,
                    ChecksumKind = BinaryChecksumKind.Crc16Xmodem,
                    ChecksumStartNodeKey = "outer_payload",
                    ChecksumEndNodeKey = "outer_payload",
                    IsBigEndian = false
                },
                new BinaryNode
                {
                    Key = "outer_len",
                    Kind = BinaryNodeKind.Length,
                    ScalarType = BinaryScalarType.UInt8,
                    TargetNodeKey = "outer_payload"
                },
                new BinaryNode
                {
                    Key = "outer_payload",
                    Kind = BinaryNodeKind.Struct,
                    LengthRefKey = "outer_len",
                    Children =
                    [
                        new BinaryNode { Key = "inner_head", Kind = BinaryNodeKind.Const, ConstHex = "AB" },
                        new BinaryNode { Key = "flag", Kind = BinaryNodeKind.Scalar, ScalarType = BinaryScalarType.UInt8, DefaultValue = "0" },
                        new BinaryNode
                        {
                            Key = "inner_len",
                            Kind = BinaryNodeKind.Length,
                            ScalarType = BinaryScalarType.UInt16,
                            TargetNodeKey = "inner_body"
                        },
                        new BinaryNode
                        {
                            Key = "inner_crc",
                            Kind = BinaryNodeKind.Checksum,
                            ChecksumKind = BinaryChecksumKind.Crc16Xmodem,
                            ChecksumStartNodeKey = "inner_body",
                            ChecksumEndNodeKey = "inner_body",
                            IsBigEndian = false
                        },
                        new BinaryNode { Key = "seq", Kind = BinaryNodeKind.Scalar, ScalarType = BinaryScalarType.UInt16, DefaultValue = "1" },
                        new BinaryNode
                        {
                            Key = "inner_body",
                            Kind = BinaryNodeKind.Struct,
                            LengthRefKey = "inner_len",
                            Children =
                            [
                                new BinaryNode { Key = "cmd_payload", Kind = BinaryNodeKind.Const, ConstHex = "02 01 75" }
                            ]
                        }
                    ]
                }
            ];

            var encoded = BinaryTreeCodec.Encode(nestedTree);
            Assert.True(encoded.Success, encoded.ErrorMessage);
            Assert.Equal(
                new byte[] { 0x01, 0x36, 0xED, 0x0B, 0xAB, 0x00, 0x03, 0x00, 0x63, 0x73, 0x01, 0x00, 0x02, 0x01, 0x75 },
                encoded.Bytes);

            var decoded = BinaryTreeCodec.Decode(nestedTree, encoded.Bytes);
            Assert.True(decoded.Success, decoded.ErrorMessage);
            Assert.True(decoded.ChecksumValid);
        }
    }
}
