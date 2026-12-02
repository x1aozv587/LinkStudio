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
    }
}
