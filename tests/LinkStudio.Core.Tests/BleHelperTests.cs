using LinkStudio.Core.Ble;
using Xunit;

namespace LinkStudio.Core.Tests
{
    public class BleHelperTests
    {
        [Fact]
        public void BleUuidCatalog_RecognizesSig16AndNusUuids()
        {
            var batteryService = Guid.Parse("0000180F-0000-1000-8000-00805F9B34FB");
            var batteryLevel = Guid.Parse("00002A19-0000-1000-8000-00805F9B34FB");
            var nusService = Guid.Parse("6E400001-B5A3-F393-E0A9-E50E24DCCA9E");
            var customUuid = Guid.Parse("12345678-ABCD-4000-8000-000000000001");

            Assert.True(BleUuidCatalog.TryExtractSig16(batteryService, out var svc16));
            Assert.Equal((ushort)0x180F, svc16);
            Assert.Equal("180F", BleUuidCatalog.FormatShortUuid(batteryService));
            Assert.Equal("Battery Service", BleUuidCatalog.GetServiceName(batteryService));

            Assert.Equal("2A19", BleUuidCatalog.FormatShortUuid(batteryLevel));
            Assert.Equal("Battery Level", BleUuidCatalog.GetCharacteristicName(batteryLevel));
            Assert.Equal("电池百分比", BleUuidCatalog.GetCharacteristicName(batteryLevel, "电池百分比"));

            Assert.False(BleUuidCatalog.TryExtractSig16(nusService, out _));
            Assert.Equal("6E400001", BleUuidCatalog.FormatShortUuid(nusService));
            Assert.Contains("Nordic UART", BleUuidCatalog.GetServiceName(nusService));

            Assert.Equal("12345678", BleUuidCatalog.FormatShortUuid(customUuid));
            Assert.Equal("自定义特征", BleUuidCatalog.GetCharacteristicName(customUuid));
        }

        [Fact]
        public void BleChunkHelper_FormatsMacAndSplitsByMtu()
        {
            Assert.Equal("11:22:33:44:55:66", BleChunkHelper.FormatMacAddress(0x112233445566UL));
            Assert.Equal(20, BleChunkHelper.GetMaxWritePayloadLength(0));
            Assert.Equal(20, BleChunkHelper.GetMaxWritePayloadLength(23));
            Assert.Equal(244, BleChunkHelper.GetMaxWritePayloadLength(247));

            Assert.Empty(BleChunkHelper.SplitPayloadByMtu(ReadOnlyMemory<byte>.Empty, 23));

            var payload50 = Enumerable.Range(0, 50).Select(i => (byte)i).ToArray();
            var chunks = BleChunkHelper.SplitPayloadByMtu(payload50, 23);
            Assert.Equal(3, chunks.Count);
            Assert.Equal(20, chunks[0].Length);
            Assert.Equal(20, chunks[1].Length);
            Assert.Equal(10, chunks[2].Length);
            Assert.Equal(payload50, chunks.SelectMany(c => c.ToArray()).ToArray());

            var singleChunk = BleChunkHelper.SplitPayloadByMtu(payload50, 247);
            Assert.Single(singleChunk);
            Assert.Equal(50, singleChunk[0].Length);
        }

        [Fact]
        public void BleChunkHelper_FormatsVendorAndUtf8Preview()
        {
            Assert.Equal("Nordic Semiconductor", BleChunkHelper.GetCompanyName(0x0059));
            Assert.Equal("Espressif", BleChunkHelper.GetCompanyName(0x02E5));
            Assert.Equal("0x9999", BleChunkHelper.GetCompanyName(0x9999));

            Assert.Equal("AA 55 01", BleChunkHelper.ToHexString([0xAA, 0x55, 0x01]));
            Assert.Equal("OK\\r\\n", BleChunkHelper.FormatUtf8Safe("OK\r\n"u8));
        }

        [Fact]
        public async Task NullBleBackend_ReportsUnsupportedAndReservesPairingSeam()
        {
            await using var backend = new NullBleBackend();
            var info = await backend.GetAdapterInfoAsync();

            Assert.Equal(BleAdapterStatus.Unsupported, info.Status);
            Assert.False(info.IsReady);
            await Assert.ThrowsAsync<NotSupportedException>(() => backend.StartScanAsync());
            await Assert.ThrowsAsync<NotSupportedException>(() =>
                backend.PairAsync(0x112233445566UL, new BleConnectOptions { PairingMode = BlePairingMode.PinCode }));
        }

        [Fact]
        public void BleAdvParser_BuildsRawLkvAndAnnotatesCommonSections()
        {
            var sections = new List<BleAdvDataSection>
            {
                new(0x01, [0x06]),
                new(0x09, "Sensor01"u8.ToArray()),
                new(0x03, [0x0F, 0x18]),
                new(0x0A, [0x04]),
                new(0xFF, [0x59, 0x00, 0xAA, 0xBB])
            };

            var raw = BleAdvParser.BuildRawAdvBytes(sections);
            Assert.Equal([0x02, 0x01, 0x06], raw[..3]);

            var rows = BleAdvParser.ParseSections(sections);
            Assert.Equal(5, rows.Count);

            Assert.Equal((byte)2, rows[0].Length);
            Assert.Equal("0x01", rows[0].TypeHex);
            Assert.Contains("LE 通用可发现", rows[0].Annotation);
            Assert.Contains("仅 BLE", rows[0].Annotation);

            Assert.Equal("0x09", rows[1].TypeHex);
            Assert.Contains("Sensor01", rows[1].Annotation);

            Assert.Equal("0x03", rows[2].TypeHex);
            Assert.Contains("0x180F", rows[2].Annotation);
            Assert.Contains("Battery Service", rows[2].Annotation);

            Assert.Equal("0x0A", rows[3].TypeHex);
            Assert.Contains("+4 dBm", rows[3].Annotation);

            Assert.Equal("0xFF", rows[4].TypeHex);
            Assert.Contains("Nordic Semiconductor", rows[4].Annotation);
            Assert.Contains("2 字节", rows[4].Annotation);
        }

        [Fact]
        public void BleAdvParser_BuildsWiresharkHexDumpLines()
        {
            var data = "Hello BLE 1234567890"u8.ToArray();
            var lines = BleAdvParser.BuildHexDump(data);

            Assert.Equal(2, lines.Count);
            Assert.Equal("0000", lines[0].OffsetHex);
            Assert.Equal("Hello BLE 123456", lines[0].AsciiColumn);
            Assert.Equal("0010", lines[1].OffsetHex);
            Assert.StartsWith("7890", lines[1].AsciiColumn);
        }
    }
}
