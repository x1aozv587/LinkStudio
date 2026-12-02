using System.Text;
using LinkStudio.Core.Bus;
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
    }
}
