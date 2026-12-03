using System.Text;
using LinkStudio.Core.Bus;
using LinkStudio.Core.Helper;
using LinkStudio.Core.Protocols;
using LinkStudio.Core.Protocols.Custom;
using LinkStudio.Core.Workspaces;
using Xunit;

namespace LinkStudio.Core.Tests
{
    public sealed class LinkProtocolFileTests
    {
        [Fact]
        public void ProtocolPresetLibrary_LoadsAllBuiltInLpFilesFromOutputDirectory()
        {
            var presets = ProtocolPresetLibrary.LoadAll();

            Assert.Contains(presets, p => p.FileName.Equals("json.lp", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(presets, p => p.FileName.Equals("nmea.lp", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(presets, p => p.FileName.Equals("lora-at.lp", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(presets, p => p.FileName.Equals("binary-pack.lp", StringComparison.OrdinalIgnoreCase));
        }

        [Fact]
        public void LinkProtocolFile_RoundTripAndSingleRuleDeserializeWork()
        {
            var rule = new CustomProtocolRule
            {
                Name = "测试 JSON",
                Kind = CustomProtocolKind.JsonObject,
                JsonRootPath = "imu",
                JsonKeyPrefix = "dev"
            };

            var serialized = LinkProtocolFile.SerializeRule(rule);
            var parsed = LinkProtocolFile.TryDeserialize(serialized, regenerateRuleIds: true);

            Assert.NotNull(parsed);
            Assert.Single(parsed.Rules);
            Assert.Equal(CustomProtocolKind.JsonObject, parsed.Rules[0].Kind);
            Assert.Equal("imu", parsed.Rules[0].JsonRootPath);
            Assert.Equal("dev", parsed.Rules[0].JsonKeyPrefix);
            Assert.NotEqual(rule.Id, parsed.Rules[0].Id);
        }

        [Fact]
        public void CustomTextProtocolParser_JsonObjectAndNmeaRulesParseOnlyWhenEnabled()
        {
            var jsonRule = new CustomProtocolRule
            {
                Name = "JSON 子节点",
                Kind = CustomProtocolKind.JsonObject,
                JsonRootPath = "imu",
                JsonKeyPrefix = "sensor"
            };
            var nmeaRule = new CustomProtocolRule
            {
                Name = "仅 GGA",
                Kind = CustomProtocolKind.Nmea,
                NmeaSentenceTypes = ["GGA"]
            };

            var parser = new CustomTextProtocolParser([jsonRule, nmeaRule]);
            var jsonFrame = new RawFrame("ch1", PacketDirection.Rx, 1000, Encoding.UTF8.GetBytes("{\"imu\":{\"ax\":1.25},\"temp\":36.5}"));
            Assert.True(parser.TryParse(jsonFrame, out var parsedJson));
            Assert.NotNull(parsedJson);
            Assert.Single(parsedJson.Fields);
            Assert.Equal("sensor.ax", parsedJson.Fields[0].Key);
            Assert.Equal(1.25, parsedJson.Fields[0].NumberValue);

            var ggaFrame = new RawFrame("ch1", PacketDirection.Rx, 1001, Encoding.UTF8.GetBytes("$GPGGA,123519,4807.038,N,01131.000,E,1,08,0.9,545.4,M,46.9,M,,*47"));
            Assert.True(parser.TryParse(ggaFrame, out var parsedGga));
            Assert.NotNull(parsedGga);
            Assert.Equal("仅 GGA", parsedGga.ProtocolName);

            // 关闭全部规则后不再隐式解析 JSON 或 NMEA。
            jsonRule.Enabled = false;
            nmeaRule.Enabled = false;
            Assert.False(parser.TryParse(jsonFrame, out _));
            Assert.False(parser.TryParse(ggaFrame, out _));
        }

        [Fact]
        public void WorkspaceTemplates_AttachLpRulesOnlyToPresetTemplatesAndNotBlank()
        {
            var blank = WorkspaceDocument.CreateBlank();
            var imu = WorkspaceDocument.CreateImuTemplate();
            var gnss = WorkspaceDocument.CreateGnssTemplate();

            Assert.Empty(blank.ProtocolRules);
            Assert.Contains(imu.ProtocolRules, r => r.Kind == CustomProtocolKind.JsonObject);
            Assert.Contains(gnss.ProtocolRules, r => r.Kind == CustomProtocolKind.Nmea);
        }

        [Fact]
        public void BinaryFieldType_BitFieldExtractsSingleMultiBitAndCrossByteWithEnumMap()
        {
            // Byte 0 = 0b1011_0101 (0xB5): bit0=1, bit1..3=0b010(2), bit4..7=0b1011(11)
            // Byte 1..2 (LE u16 = 0x1234): bits 4..11 = 0x23 (35)
            byte[] payload = [0xB5, 0x34, 0x12];
            var fields = new List<BinaryFieldRule>
            {
                new()
                {
                    Key = "flag.en",
                    Offset = 0,
                    DataType = BinaryFieldType.BitField,
                    BitOffset = 0,
                    BitLength = 1,
                    EnumMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["0"] = "OFF", ["1"] = "ON" }
                },
                new()
                {
                    Key = "flag.mode",
                    Offset = 0,
                    DataType = BinaryFieldType.BitField,
                    BitOffset = 1,
                    BitLength = 3
                },
                new()
                {
                    Key = "flag.hi",
                    Offset = 0,
                    DataType = BinaryFieldType.BitField,
                    BitOffset = 4,
                    BitLength = 4
                },
                new()
                {
                    Key = "word.mid",
                    Offset = 1,
                    Length = 2,
                    DataType = BinaryFieldType.BitField,
                    BitOffset = 4,
                    BitLength = 8,
                    IsBigEndian = false
                }
            };

            var extracted = new List<ParsedField>();
            CustomBinaryProtocolEngine.ExtractFields(payload, fields, extracted);

            var map = extracted.ToDictionary(f => f.Key);
            Assert.Equal("ON", map["flag.en"].DisplayValue);
            Assert.Equal(2, map["flag.mode"].NumberValue);
            Assert.Equal(11, map["flag.hi"].NumberValue);
            Assert.Equal(0x23, map["word.mid"].NumberValue);
        }

        [Fact]
        public void NestedBinaryProtocol_ReassemblesCrossPacketFramesWithCustomChecksumAndBitFieldLength()
        {
            var outerRule = new CustomProtocolRule
            {
                Id = "outer-transport",
                Name = "外层传输帧",
                Kind = CustomProtocolKind.BinaryFrame,
                SyncHeaderHex = string.Empty,
                CmdOffset = 0,
                CmdSize = 1,
                ChecksumKind = BinaryChecksumKind.Crc16Xmodem,
                ChecksumAtEnd = false,
                ChecksumOffset = 1,
                ChecksumIsBigEndian = false,
                ChecksumStartOffset = 4,
                LengthOffset = 3,
                LengthSize = 1,
                PayloadOffset = 4,
                CommandRules =
                [
                    new BinaryCommandRule { CommandId = 0x06, Name = "嵌套流", ForwardToRuleId = "inner-record" },
                    new BinaryCommandRule
                    {
                        CommandId = 0x03,
                        Name = "文本指令",
                        Fields = [new BinaryFieldRule { Key = "cmd.text", Offset = 0, DataType = BinaryFieldType.RestUtf8 }]
                    }
                ]
            };

            var innerRule = new CustomProtocolRule
            {
                Id = "inner-record",
                Name = "内层位域记录",
                Kind = CustomProtocolKind.BinaryFrame,
                SyncHeaderHex = "A5 5A",
                CmdSize = 0,
                ChecksumKind = BinaryChecksumKind.Crc16Ccitt,
                ChecksumAtEnd = false,
                ChecksumOffset = 2,
                ChecksumIsBigEndian = false,
                ChecksumStartOffset = 4,
                ChecksumEndOffset = 10,
                LengthOffset = 6,
                LengthSize = 2,
                LengthIsBigEndian = false,
                LengthBitOffset = 4,
                LengthBitLength = 12,
                PayloadOffset = 10,
                IsInnerOnly = true,
                HeaderFields =
                [
                    new BinaryFieldRule { Key = "rec.id", Offset = 4, DataType = BinaryFieldType.UInt16 },
                    new BinaryFieldRule
                    {
                        Key = "rec.lvl",
                        Offset = 6,
                        DataType = BinaryFieldType.BitField,
                        BitOffset = 0,
                        BitLength = 4,
                        EnumMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["4"] = "INFO" }
                    },
                    new BinaryFieldRule { Key = "rec.size", Offset = 6, Length = 2, DataType = BinaryFieldType.BitField, BitOffset = 4, BitLength = 12 },
                    new BinaryFieldRule { Key = "rec.tag", Offset = 8, DataType = BinaryFieldType.UInt16 }
                ],
                CommandRules =
                [
                    new BinaryCommandRule
                    {
                        CommandId = 0,
                        Name = "合成日志",
                        Fields = [new BinaryFieldRule { Key = "rec.text", Offset = 0, DataType = BinaryFieldType.RestUtf8 }]
                    }
                ]
            };

            // 验证 .lp 反序列化重生成 Id 时自动重映射 ForwardToRuleId。
            var lpJson = LinkProtocolFile.SerializeRules("nested-demo", [outerRule, innerRule]);
            var doc = LinkProtocolFile.TryDeserialize(lpJson, regenerateRuleIds: true);
            Assert.NotNull(doc);
            Assert.Equal(2, doc!.Rules.Count);
            Assert.Equal(doc.Rules[1].Id, doc.Rules[0].CommandRules.First(c => c.CommandId == 0x06).ForwardToRuleId);

            // 构造 3 条合成内层记录并拼接成连续字节流，再人为按 19 字节切片并包上外层传输头 + 尾补零。
            static byte[] MakeInner(ushort id, byte lvl, ushort tag, string text)
            {
                var payload = Encoding.UTF8.GetBytes(text);
                var frame = new byte[10 + payload.Length];
                frame[0] = 0xA5;
                frame[1] = 0x5A;
                frame[4] = (byte)(id & 0xFF);
                frame[5] = (byte)(id >> 8);
                var packed = (ushort)((lvl & 0x0F) | ((payload.Length & 0x0FFF) << 4));
                frame[6] = (byte)(packed & 0xFF);
                frame[7] = (byte)(packed >> 8);
                frame[8] = (byte)(tag & 0xFF);
                frame[9] = (byte)(tag >> 8);
                var crc = BinaryChecksum.Compute(frame.AsSpan(4, 6), BinaryChecksumKind.Crc16Ccitt);
                frame[2] = (byte)(crc & 0xFF);
                frame[3] = (byte)(crc >> 8);
                Buffer.BlockCopy(payload, 0, frame, 10, payload.Length);
                return frame;
            }

            static byte[] WrapOuter(byte cmd, byte[] chunk, int padZeros)
            {
                var crc = BinaryChecksum.Compute(chunk, BinaryChecksumKind.Crc16Xmodem);
                var pkt = new byte[4 + chunk.Length + padZeros];
                pkt[0] = cmd;
                pkt[1] = (byte)(crc & 0xFF);
                pkt[2] = (byte)(crc >> 8);
                pkt[3] = (byte)chunk.Length;
                Buffer.BlockCopy(chunk, 0, pkt, 4, chunk.Length);
                return pkt;
            }

            var streamBytes = MakeInner(101, 4, 7, "hello-1")
                .Concat(MakeInner(102, 4, 7, "cross-packet-message-2"))
                .Concat(MakeInner(103, 4, 9, "tail-3"))
                .ToArray();

            var framer = new BinaryFramer(doc.Rules);
            var parser = new ConfigurableBinaryParser(doc.Rules);
            var parsedRecords = new List<ParsedFrame>();

            for (var offset = 0; offset < streamBytes.Length; offset += 19)
            {
                var slice = streamBytes.Skip(offset).Take(19).ToArray();
                var outerPkt = WrapOuter(0x06, slice, padZeros: 5);
                var frames = framer.Feed(outerPkt, 1000 + offset, "ch-1");
                foreach (var frame in frames)
                {
                    Assert.True(parser.TryParse(frame, out var parsed));
                    Assert.NotNull(parsed);
                    Assert.True(parsed!.IsValid);
                    parsedRecords.Add(parsed);
                }
            }

            Assert.Equal(3, parsedRecords.Count);
            Assert.Equal(101, parsedRecords[0].Fields.First(f => f.Key == "rec.id").NumberValue);
            Assert.Equal("INFO", parsedRecords[0].Fields.First(f => f.Key == "rec.lvl").DisplayValue);
            Assert.Equal("cross-packet-message-2", parsedRecords[1].Fields.First(f => f.Key == "rec.text").DisplayValue);
            Assert.Equal(103, parsedRecords[2].Fields.First(f => f.Key == "rec.id").NumberValue);
            Assert.Equal(9, parsedRecords[2].Fields.First(f => f.Key == "rec.tag").NumberValue);
        }

        [Fact]
        public void CustomProtocolEncoder_PayloadOnlyCrc16XmodemCommandRoundTrips()
        {
            var outer = new CustomProtocolRule
            {
                Id = "outer-tx-demo",
                Name = "外层载荷校验协议",
                Kind = CustomProtocolKind.BinaryFrame,
                SyncHeaderHex = string.Empty,
                CmdOffset = 0,
                CmdSize = 1,
                ChecksumKind = BinaryChecksumKind.Crc16Xmodem,
                ChecksumAtEnd = false,
                ChecksumOffset = 1,
                ChecksumIsBigEndian = false,
                ChecksumStartOffset = 4,
                LengthOffset = 3,
                LengthSize = 1,
                PayloadOffset = 4,
                CommandRules =
                [
                    new BinaryCommandRule
                    {
                        CommandId = 0x03,
                        Name = "文本指令",
                        Fields = [new BinaryFieldRule { Key = "shell.text", Offset = 0, DataType = BinaryFieldType.RestUtf8 }]
                    }
                ]
            };

            var encoded = CustomProtocolEncoder.EncodeBinary(
                outer,
                commandId: 0x03,
                fieldValues: new Dictionary<string, string> { ["shell.text"] = "help" });

            Assert.True(encoded.Success, encoded.ErrorMessage);
            Assert.Equal(8, encoded.Bytes.Length);
            Assert.Equal(0x03, encoded.Bytes[0]);
            Assert.Equal(4, encoded.Bytes[3]);
            Assert.Equal("help", Encoding.UTF8.GetString(encoded.Bytes, 4, 4));

            var expectedCrc = BinaryChecksum.Compute(Encoding.UTF8.GetBytes("help"), BinaryChecksumKind.Crc16Xmodem);
            Assert.Equal((byte)(expectedCrc & 0xFF), encoded.Bytes[1]);
            Assert.Equal((byte)(expectedCrc >> 8), encoded.Bytes[2]);

            // 反向喂回 BinaryFramer + ConfigurableBinaryParser，验证收发 100% 对称闭环。
            var framer = new BinaryFramer([outer]);
            var parser = new ConfigurableBinaryParser([outer]);
            var frames = framer.Feed(encoded.Bytes, 2000, "cdc-1");
            Assert.Single(frames);
            Assert.True(parser.TryParse(frames[0], out var parsed));
            Assert.NotNull(parsed);
            Assert.True(parsed!.IsValid);
            Assert.Equal("help", parsed.Fields.First(f => f.Key == "shell.text").DisplayValue);
        }

        [Fact]
        public void CustomProtocolEncoder_BinaryWithBitFieldEnumAndScaleRoundTrips()
        {
            var rule = new CustomProtocolRule
            {
                Name = "位域与缩放测试",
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
                        CommandId = 0x12,
                        Name = "控制命令",
                        Fields =
                        [
                            new BinaryFieldRule
                            {
                                Key = "ctrl.en",
                                Offset = 0,
                                DataType = BinaryFieldType.BitField,
                                BitOffset = 0,
                                BitLength = 1,
                                EnumMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["0"] = "OFF", ["1"] = "ON" }
                            },
                            new BinaryFieldRule
                            {
                                Key = "ctrl.mode",
                                Offset = 0,
                                DataType = BinaryFieldType.BitField,
                                BitOffset = 1,
                                BitLength = 3
                            },
                            new BinaryFieldRule
                            {
                                Key = "ctrl.ax",
                                Offset = 1,
                                DataType = BinaryFieldType.Int16,
                                Scale = 0.001
                            }
                        ]
                    }
                ]
            };

            var encoded = CustomProtocolEncoder.EncodeBinary(
                rule,
                commandId: 0x12,
                fieldValues: new Dictionary<string, string>
                {
                    ["ctrl.en"] = "ON",
                    ["ctrl.mode"] = "5",
                    ["ctrl.ax"] = "-1.25"
                });

            Assert.True(encoded.Success, encoded.ErrorMessage);
            var framer = new BinaryFramer([rule]);
            var parser = new ConfigurableBinaryParser([rule]);
            var frames = framer.Feed(encoded.Bytes, 3000, "com-1");
            Assert.Single(frames);
            Assert.True(parser.TryParse(frames[0], out var parsed));
            Assert.NotNull(parsed);
            Assert.True(parsed!.IsValid);

            var map = parsed.Fields.ToDictionary(f => f.Key);
            Assert.Equal("ON", map["ctrl.en"].DisplayValue);
            Assert.Equal(5, map["ctrl.mode"].NumberValue);
            Assert.Equal(-1.25, map["ctrl.ax"].NumberValue!.Value, 6);
        }
    }
}
