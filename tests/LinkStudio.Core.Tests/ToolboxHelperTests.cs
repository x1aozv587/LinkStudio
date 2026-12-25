using LinkStudio.Core.Helper;
using LinkStudio.Core.Protocols.Custom;
using Xunit;

namespace LinkStudio.Core.Tests;

public sealed class ToolboxHelperTests
{
    [Fact]
    public void TryParseFlexibleHex_AcceptsSpacedCommaPrefixAndCArray()
    {
        Assert.True(ToolboxHelper.TryParseFlexibleHex("{ 0x01, 0x2, 0x03 }", out var bytes, out var err));
        Assert.Null(err);
        Assert.Equal([0x01, 0x02, 0x03], bytes);
        Assert.Equal("01 02 03", ToolboxHelper.FormatSpacedHex(bytes));
        Assert.Equal("0x01, 0x02, 0x03", ToolboxHelper.FormatCArrayHex(bytes));

        Assert.True(ToolboxHelper.TryParseFlexibleHex("AA-BB-CC", out var dashBytes, out var dashErr));
        Assert.Null(dashErr);
        Assert.Equal([0xAA, 0xBB, 0xCC], dashBytes);

        Assert.True(ToolboxHelper.TryParseFlexibleHex("010203", out var compactBytes, out var compactErr));
        Assert.Null(compactErr);
        Assert.Equal([0x01, 0x02, 0x03], compactBytes);
    }

    [Theory]
    [InlineData("-1 -2 -3- 4")]
    [InlineData("1 2 3 4")]
    [InlineData("AA--BB")]
    [InlineData("0x123")]
    public void TryParseFlexibleHex_RejectsNegativeNumbersAndOddBareTokens(string invalid)
    {
        Assert.False(ToolboxHelper.TryParseFlexibleHex(invalid, out var bytes, out var err));
        Assert.Empty(bytes);
        Assert.False(string.IsNullOrWhiteSpace(err));
    }

    [Fact]
    public void ComputeAllChecksums_MatchesKnownXmodemAndModbusVectors()
    {
        // 标准测试向量 "123456789"：CRC16-XMODEM = 0x31C3，CRC16-Modbus = 0x4B37
        var standardVec = System.Text.Encoding.ASCII.GetBytes("123456789");
        var results = ToolboxHelper.ComputeAllChecksums(standardVec);

        var xmodem = Assert.Single(results, r => r.Kind == BinaryChecksumKind.Crc16Xmodem);
        Assert.Equal(0x31C3u, xmodem.Value);
        Assert.Equal("31 C3", xmodem.BigEndianHex);
        Assert.Equal("C3 31", xmodem.LittleEndianHex);
        Assert.True(ToolboxHelper.ChecksumMatchesExpected(xmodem, "C3 31"));
        Assert.True(ToolboxHelper.ChecksumMatchesExpected(xmodem, "0x31C3"));

        var modbus = Assert.Single(results, r => r.Kind == BinaryChecksumKind.Crc16Modbus);
        Assert.Equal(0x4B37u, modbus.Value);
    }

    [Fact]
    public void DecodeAndEncodeNumericScalars_HandlesEndianAndFloat()
    {
        // IEEE 754 float 1.0 = 0x3F800000 -> LE: 00 00 80 3F
        var decoded = ToolboxHelper.DecodeNumericScalars([0x00, 0x00, 0x80, 0x3F]);
        var f32 = Assert.Single(decoded, r => r.TypeName == "Float32");
        Assert.Equal("1", f32.LittleEndianValue);

        var encoded = ToolboxHelper.EncodeNumericScalar("1");
        var f32Enc = Assert.Single(encoded, r => r.TypeName == "Float32");
        Assert.Equal("00 00 80 3F", f32Enc.LittleEndianHex);
        Assert.Equal("3F 80 00 00", f32Enc.BigEndianHex);
    }

    [Fact]
    public void TryParseUnixTimestamp_AutoDetectsSecondsVsMilliseconds()
    {
        Assert.True(ToolboxHelper.TryParseUnixTimestamp("1700000000", null, out var secDto, out var isMs1));
        Assert.False(isMs1);
        Assert.Equal(1700000000L, secDto.ToUnixTimeSeconds());

        Assert.True(ToolboxHelper.TryParseUnixTimestamp("1700000000123", null, out var msDto, out var isMs2));
        Assert.True(isMs2);
        Assert.Equal(1700000000123L, msDto.ToUnixTimeMilliseconds());
    }

    [Fact]
    public void FormatJson_PrettyMinifyEscapeUnescapeAndErrorLine()
    {
        var pretty = ToolboxHelper.FormatJson("{\"a\":1,\"b\":\"中文\"}", indented: true);
        Assert.True(pretty.Success);
        Assert.Contains("\"b\": \"中文\"", pretty.Output);

        var minified = ToolboxHelper.FormatJson(pretty.Output, indented: false);
        Assert.True(minified.Success);
        Assert.Equal("{\"a\":1,\"b\":\"中文\"}", minified.Output);

        var escaped = ToolboxHelper.EscapeJsonString(minified.Output);
        var unescaped = ToolboxHelper.UnescapeJsonString(escaped);
        Assert.True(unescaped.Success);
        Assert.Equal(minified.Output, unescaped.Output);

        var bad = ToolboxHelper.FormatJson("{\n  \"a\": \n}", indented: true);
        Assert.False(bad.Success);
        Assert.Equal(3, bad.ErrorLine);
        Assert.Contains("第 3 行", bad.ErrorMessage);

        var unclosed = ToolboxHelper.FormatJson("{\n  \"a\": 1\n", indented: true);
        Assert.False(unclosed.Success);
        Assert.Equal(3, unclosed.ErrorLine);
        Assert.Contains("缺少闭合括号", unclosed.ErrorMessage);
    }

    [Fact]
    public void ReverseByteOrder32_SwapsBytes()
    {
        Assert.Equal(0x78563412u, ToolboxHelper.ReverseByteOrder32(0x12345678u));
    }
}
