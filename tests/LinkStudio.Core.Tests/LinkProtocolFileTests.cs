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
        public void EvsdkTwoLayerProtocol_ReassemblesAll19ConsecutiveLogRecordsAcross9RealHidPackets()
        {
            var rules = ProtocolPresetLibrary.LoadPresetRules("evsdk-pack.lp");
            Assert.Equal(2, rules.Count);

            // 验证重新生成 Id 后，外层 cmd=0x06 的 ForwardToRuleId 依然准确指向内层规则 Id。
            var outer = rules[0];
            var inner = rules[1];
            Assert.Equal(inner.Id, outer.CommandRules.First(c => c.CommandId == 6).ForwardToRuleId);

            string[] realHidPacketsHex =
            [
                "06 C0 4D 28 00 80 0F 00 00 00 A5 FE EB F8 00 B4 0F 6B 2C 02 5D D7 49 00 08 08 4C 24 00 80 A5 FE A7 04 00 B4 0F 6B 2C 02 5E D7 89 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00",
                "06 23 D6 3B 08 00 C4 55 01 80 19 F9 02 00 A5 FE 93 AE 00 B4 0F 6B 2C 02 5F D7 C9 00 08 08 34 2F 00 80 03 00 00 00 34 2E 00 80 A5 FE 80 2A 00 B4 0F 6B 2C 02 60 D7 89 00 08 08 B4 2B 00 80 0F",
                "06 BC D4 3B 00 00 00 A5 FE 08 77 00 B4 0F 6B 2C 02 61 D7 C8 00 08 08 5C 3F 00 80 10 00 00 00 0A 00 00 00 A5 FE C8 20 00 B4 0F 6B 2C 02 62 D7 89 00 08 00 C4 55 01 80 D9 E8 02 00 A5 FE FC 8A",
                "06 4E 02 3B 00 B4 0F 6B 2C 02 63 D7 C9 00 08 08 A4 18 00 80 04 00 00 00 68 15 00 80 A5 FE 09 34 00 B4 0F 6B 2C 02 64 D7 C8 00 08 08 D8 32 00 80 10 00 00 00 0D 00 00 00 A5 FE A9 71 00 B4 0F",
                "06 D7 A5 3B 6B 2C 02 65 D7 C8 00 08 08 D8 32 00 80 10 00 00 00 0F 00 00 00 A5 FE 61 A7 00 B4 0F 6B 2C 02 66 D7 89 00 08 08 C4 35 00 80 10 00 00 00 A5 FE 5D 8C 00 B4 0F 6B 2C 02 67 D7 C9 00",
                "06 6A 49 3B 08 08 30 10 00 80 04 00 00 00 03 00 00 00 A5 FE EA 3F 00 B4 0F 6B 2C 02 68 D7 C8 00 08 08 E0 13 00 80 04 00 00 00 0A 00 00 00 A5 FE 62 62 00 B4 0F 6B 2C 02 69 D7 89 00 08 08 90",
                "06 B0 DA 3B 14 00 80 04 00 00 00 A5 FE 8A 2D 00 B4 0F 6B 2C 02 6A D7 89 00 08 00 C4 55 01 80 23 08 03 00 A5 FE 2A 68 00 B4 0F 6B 2C 02 6B D7 89 00 08 00 C4 55 01 80 23 08 03 00 A5 FE 6B A0",
                "06 E7 04 3B 00 B4 0F 6B 2C 02 6C D7 89 00 08 00 C4 55 01 80 23 08 03 00 A5 FE 18 A2 00 B4 0F 6B 2D 02 6D D7 89 00 08 00 C4 55 01 80 23 08 03 00 A5 FE F8 6C 00 B4 0F 6B 2D 02 6E D7 89 00 08",
                "06 C6 24 21 00 C4 55 01 80 23 08 03 00 A5 FE 58 29 00 B4 0F 6B 2D 02 6F D7 89 00 08 00 C4 55 01 80 23 06 03 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00"
            ];

            var framer = new BinaryFramer(rules);
            var parser = new ConfigurableBinaryParser(rules);
            var decodedIds = new List<int>();
            var parsedRecords = new List<ParsedFrame>();

            for (var i = 0; i < realHidPacketsHex.Length; i++)
            {
                Assert.True(DataHelper.TryParseHex(realHidPacketsHex[i], out var bytes, out _));
                var frames = framer.Feed(bytes, 1000 + i, "hid-1");
                foreach (var frame in frames)
                {
                    Assert.True(parser.TryParse(frame, out var parsed));
                    Assert.NotNull(parsed);
                    Assert.True(parsed!.IsValid);
                    parsedRecords.Add(parsed);

                    var idField = parsed.Fields.First(f => f.Key == "log.id");
                    decodedIds.Add((int)idField.NumberValue!.Value);
                }
            }

            // 9 包真实抓包应无缝跨包重组出 0xD75D ~ 0xD76F 共 19 条连续日志记录，一条不丢。
            Assert.Equal(19, decodedIds.Count);
            for (var k = 0; k < 19; k++)
            {
                Assert.Equal(0xD75D + k, decodedIds[k]);
            }

            // 核对首条记录 0xD75D 的关键字段：ms=556, lvl=DEBUG_EX(9), size=4, tag=0x0808, fmtAddr=4C240080。
            var firstMap = parsedRecords[0].Fields.ToDictionary(f => f.Key);
            Assert.Equal(556, firstMap["log.ms"].NumberValue);
            Assert.Equal("DEBUG_EX", firstMap["log.lvl"].DisplayValue);
            Assert.Equal(4, firstMap["log.size"].NumberValue);
            Assert.Equal(0x0808, firstMap["log.tag"].NumberValue);
            Assert.Equal("4C240080", firstMap["log.fmtAddr"].DisplayValue);
        }

        [Fact]
        public void CustomProtocolEncoder_EvsdkShellCommandMatchesCrc16XmodemAndRoundTrips()
        {
            var rules = ProtocolPresetLibrary.LoadPresetRules("evsdk-pack.lp");
            var outer = rules[0];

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
            var framer = new BinaryFramer(rules);
            var parser = new ConfigurableBinaryParser(rules);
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
