using LinkStudio.Core.Protocols;
using LinkStudio.Core.Protocols.Custom;
using LinkStudio.Core.Workspaces;
using Xunit;

namespace LinkStudio.Core.Tests
{
    public sealed class ConfigFormMapperTests
    {
        [Fact]
        public void ApplyParsedFrame_MergesIncrementallyWithoutClearingOtherFields()
        {
            var section = new ConfigFormSection
            {
                Title = "Device Info",
                Layout = ConfigSectionLayout.Form,
                Fields =
                [
                    new ConfigFormField { Label = "IMEI", FieldKey = "imei", Kind = ConfigFieldKind.ReadOnlyText },
                    new ConfigFormField { Label = "Version", FieldKey = "ver", Kind = ConfigFieldKind.ReadOnlyText }
                ]
            };

            var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            var f1 = new ParsedFrame(ProtocolName: "Info", FrameType: "Info", TimestampMs: 1, ChannelId: "ch1", RawText: "01", IsValid: true, ErrorMessage: null, Fields: [ParsedField.Text("imei", "860123456789012")]);
            var f2 = new ParsedFrame(ProtocolName: "Info", FrameType: "Info", TimestampMs: 2, ChannelId: "ch1", RawText: "02", IsValid: true, ErrorMessage: null, Fields: [ParsedField.Text("ver", "2.1.0")]);

            Assert.Equal(1, ConfigFormMapper.ApplyParsedFrame(section, f1, values));
            Assert.Equal(1, ConfigFormMapper.ApplyParsedFrame(section, f2, values));
            Assert.Equal("860123456789012", values["imei"]);
            Assert.Equal("2.1.0", values["ver"]);
        }

        [Fact]
        public void BitOffsetMatrix_UnpacksAndPacksSymmetrically()
        {
            var section = new ConfigFormSection
            {
                Title = "Function Control",
                Layout = ConfigSectionLayout.BitMatrix,
                Columns = 3,
                Fields =
                [
                    new ConfigFormField { Label = "0 - LED", FieldKey = "func_mask", BitOffset = 0, Kind = ConfigFieldKind.Checkbox },
                    new ConfigFormField { Label = "2 - Vibrate", FieldKey = "func_mask", BitOffset = 2, Kind = ConfigFieldKind.Checkbox },
                    new ConfigFormField { Label = "31 - AGPS", FieldKey = "func_mask", BitOffset = 31, Kind = ConfigFieldKind.Checkbox }
                ]
            };

            var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var rxMask = (1UL << 0) | (1UL << 31);
            var frame = new ParsedFrame(ProtocolName: "Ctrl", FrameType: "Ctrl", TimestampMs: 1, ChannelId: "ch1", RawText: "00", IsValid: true, ErrorMessage: null, Fields: [ParsedField.Number("func_mask", rxMask)]);

            Assert.Equal(3, ConfigFormMapper.ApplyParsedFrame(section, frame, values));
            Assert.Equal("1", values["func_mask@bit0"]);
            Assert.Equal("0", values["func_mask@bit2"]);
            Assert.Equal("1", values["func_mask@bit31"]);

            // 开启 bit2 后重新打包写入
            values["func_mask@bit2"] = "1";
            var txFields = ConfigFormMapper.BuildWriteFieldValues(section, values);
            var expectedMask = (1UL << 0) | (1UL << 2) | (1UL << 31);
            Assert.Equal(expectedMask.ToString(), txFields["func_mask"]);
        }

        [Fact]
        public void RepeatCardsAndBitGroupInline_MapIndexedProtocolKeys()
        {
            var section = new ConfigFormSection
            {
                Title = "Alarm Clocks",
                Layout = ConfigSectionLayout.RepeatCards,
                RepeatKeyPrefix = "ac",
                RepeatCount = 2,
                Fields =
                [
                    new ConfigFormField { Label = "Time", FieldKey = "time", Kind = ConfigFieldKind.TimeHHmm },
                    new ConfigFormField
                    {
                        Label = "Days",
                        FieldKey = "days",
                        Kind = ConfigFieldKind.BitGroupInline,
                        Options =
                        [
                            new ConfigOptionItem { Value = "0", Label = "0-MON" },
                            new ConfigOptionItem { Value = "1", Label = "1-TUE" },
                            new ConfigOptionItem { Value = "6", Label = "6-SUN" }
                        ]
                    }
                ]
            };

            var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var frame = new ParsedFrame(ProtocolName: "AC", FrameType: "AC", TimestampMs: 1, ChannelId: "ch1", RawText: "00", IsValid: true, ErrorMessage: null, Fields:
            [
                ParsedField.Text("ac[0].time", "07:30"),
                ParsedField.Number("ac[0].days", (1 << 0) | (1 << 6)),
                ParsedField.Text("ac[1].time", "21:00"),
                ParsedField.Number("ac[1].days", 1 << 1)
            ]);

            Assert.Equal(4, ConfigFormMapper.ApplyParsedFrame(section, frame, values));
            Assert.Equal("07:30", values["ac[0].time"]);
            Assert.Equal("0,6", values["ac[0].days"]);
            Assert.Equal("1", values["ac[1].days"]);

            var tx = ConfigFormMapper.BuildWriteFieldValues(section, values);
            Assert.Equal("07:30", tx["ac[0].time"]);
            Assert.Equal(((1 << 0) | (1 << 6)).ToString(), tx["ac[0].days"]);
            Assert.Equal((1 << 1).ToString(), tx["ac[1].days"]);
        }

        [Fact]
        public void FormatDisplayValue_And_GenerateSectionsFromProtocolRule_And_Snapshot_Work()
        {
            Assert.Equal("0 day(s) 00:03:20", ConfigFormMapper.FormatDurationSeconds(200));
            Assert.Equal("1970-01-01 00:00:00", ConfigFormMapper.FormatDisplayValue("0", ConfigDisplayFormat.UtcTimestamp));

            var rule = new CustomProtocolRule
            {
                Id = "r1",
                Name = "DeviceCfg",
                Kind = CustomProtocolKind.BinaryFrame,
                BinaryNodes =
                [
                    new BinaryNode { Key = "hdr", Kind = BinaryNodeKind.Const, ConstHex = "AA 55" },
                    new BinaryNode
                    {
                        Key = "mode",
                        Name = "工作模式",
                        Kind = BinaryNodeKind.Scalar,
                        ScalarType = BinaryScalarType.UInt8,
                        EnumMap = new Dictionary<string, string> { ["0"] = "低功耗", ["1"] = "连续" }
                    },
                    new BinaryNode
                    {
                        Key = "flags",
                        Name = "功能开关",
                        Kind = BinaryNodeKind.BitGroup,
                        ByteSize = 1,
                        Bits =
                        [
                            new BinaryBitSlice { Key = "flags.led", Name = "LED", BitOffset = 0, BitLength = 1 },
                            new BinaryBitSlice { Key = "flags.ble", Name = "BLE", BitOffset = 1, BitLength = 1 },
                            new BinaryBitSlice { Key = "flags.gps", Name = "GPS", BitOffset = 2, BitLength = 1 },
                            new BinaryBitSlice { Key = "flags.wifi", Name = "WiFi", BitOffset = 3, BitLength = 1 }
                        ]
                    }
                ]
            };

            var generated = ConfigFormMapper.GenerateSectionsFromProtocolRule(rule);
            Assert.Equal(2, generated.Count);
            Assert.Equal(ConfigSectionLayout.Form, generated[0].Layout);
            Assert.Equal(ConfigFieldKind.Select, generated[0].Fields[0].Kind);
            Assert.Equal(ConfigSectionLayout.BitMatrix, generated[1].Layout);
            Assert.Equal(4, generated[1].Fields.Count);

            var snapJson = ConfigFormMapper.SerializeSnapshot(new Dictionary<string, string> { ["mode"] = "1", ["flags.led"] = "1" });
            Assert.True(ConfigFormMapper.TryParseSnapshot(snapJson, out var restored));
            Assert.Equal("1", restored["mode"]);
            Assert.Equal("1", restored["flags.led"]);
        }

        [Fact]
        public void ApplyParsedFrame_ShortKeyFallback_ImmuneToMissingOrReorderedTlvs()
        {
            var section = new ConfigFormSection
            {
                Title = "Device Info",
                Layout = ConfigSectionLayout.Form,
                Fields =
                [
                    new ConfigFormField { Label = "IMEI", FieldKey = "imei", Kind = ConfigFieldKind.ReadOnlyText },
                    new ConfigFormField { Label = "ICCID", FieldKey = "iccid", Kind = ConfigFieldKind.ReadOnlyText },
                    new ConfigFormField { Label = "MAC", FieldKey = "mac", Kind = ConfigFieldKind.ReadOnlyText }
                ]
            };

            // 设备省略了 iccid，且 mac 排在 imei 前面
            var frame = new ParsedFrame(
                ProtocolName: "Unified",
                FrameType: "Unified",
                TimestampMs: 1,
                ChannelId: "ch1",
                RawText: "01",
                IsValid: true,
                ErrorMessage: null,
                Fields:
                [
                    ParsedField.Text("items[0].mac", "BD 01 AB 00 00 C8"),
                    ParsedField.Text("items[1].imei", "016879000000603")
                ]);

            var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            Assert.Equal(2, ConfigFormMapper.ApplyParsedFrame(section, frame, values));
            Assert.Equal("BD 01 AB 00 00 C8", values["mac"]);
            Assert.Equal("016879000000603", values["imei"]);
            Assert.False(values.ContainsKey("iccid"));
        }

        [Fact]
        public void BitOffsetMatrix_PreservesUnmappedReservedHighBitsOnWrite()
        {
            var section = new ConfigFormSection
            {
                Title = "Extra Control",
                Layout = ConfigSectionLayout.BitMatrix,
                Fields =
                [
                    new ConfigFormField { Label = "Bit 0", FieldKey = "extraEnableLo", BitOffset = 0, Kind = ConfigFieldKind.Checkbox },
                    new ConfigFormField { Label = "Bit 7", FieldKey = "extraEnableLo", BitOffset = 7, Kind = ConfigFieldKind.Checkbox }
                ]
            };

            var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            const ulong rxMask = 0xFFFF6F7FUL; // bit 26..31 为保留高位 1，bit 0 = 1，bit 7 = 0
            var frame = new ParsedFrame(
                ProtocolName: "Ctrl",
                FrameType: "Ctrl",
                TimestampMs: 1,
                ChannelId: "ch1",
                RawText: "00",
                IsValid: true,
                ErrorMessage: null,
                Fields: [ParsedField.Number("items[0].extraEnableLo", rxMask)]);

            Assert.Equal(2, ConfigFormMapper.ApplyParsedFrame(section, frame, values));
            Assert.Equal("1", values["extraEnableLo@bit0"]);
            Assert.Equal("0", values["extraEnableLo@bit7"]);

            // 关闭 bit 0、开启 bit 7，高保留位（bit 26..31 等）必须原样保留
            values["extraEnableLo@bit0"] = "0";
            values["extraEnableLo@bit7"] = "1";

            var tx = ConfigFormMapper.BuildWriteFieldValues(section, values);
            const ulong expected = (rxMask & ~(1UL << 0)) | (1UL << 7);
            Assert.Equal(expected.ToString(), tx["extraEnableLo"]);
        }

        [Fact]
        public void ResolveProtocolRule_FallsBackToRuleNameWhenIdMissing()
        {
            var rules = new List<CustomProtocolRule>
            {
                new() { Id = "new-id-123", Name = "EV-07B USB · 0x02 通用配置" }
            };

            Assert.Same(rules[0], ConfigFormMapper.ResolveProtocolRule(rules, "new-id-123"));
            Assert.Same(rules[0], ConfigFormMapper.ResolveProtocolRule(rules, "old-id-999", "EV-07B USB · 0x02 通用配置"));
            Assert.Same(rules[0], ConfigFormMapper.ResolveProtocolRule(rules, "EV-07B USB · 0x02 通用配置"));
            Assert.Null(ConfigFormMapper.ResolveProtocolRule(rules, "unknown"));
        }
    }
}
