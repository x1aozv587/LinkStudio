using LinkStudio.Core.Devices.Hid;
using Xunit;

namespace LinkStudio.Core.Tests
{
    public sealed class UsbHidDeviceTests
    {
        [Fact]
        public void BuildOutputReports_ShouldFrameAndZeroPad63BytePayloadWithReportId()
        {
            // 对应固件 PAL_USB_PACKET_MAX_SIZE = 63，加上 1 字节 ReportId = 64 字节完整输出报告。
            byte[] payload = [0xAA, 0x55, 0x01, 0x02];
            var reports = UsbHidDevice.BuildOutputReports(payload, maxOutputReportLength: 64, reportId: 0x00);

            var single = Assert.Single(reports);
            Assert.Equal(64, single.Length);
            Assert.Equal(0x00, single[0]);
            Assert.Equal(0xAA, single[1]);
            Assert.Equal(0x55, single[2]);
            Assert.Equal(0x01, single[3]);
            Assert.Equal(0x02, single[4]);
            Assert.Equal(0x00, single[63]);
        }

        [Fact]
        public void BuildOutputReports_ShouldSplitOversizedPayloadIntoMultipleReports()
        {
            var payload = new byte[100];
            for (var i = 0; i < payload.Length; i++)
            {
                payload[i] = (byte)(i + 1);
            }

            var reports = UsbHidDevice.BuildOutputReports(payload, maxOutputReportLength: 64, reportId: 0x05);

            Assert.Equal(2, reports.Count);
            Assert.Equal(0x05, reports[0][0]);
            Assert.Equal(1, reports[0][1]);
            Assert.Equal(63, reports[0][63]);
            Assert.Equal(0x05, reports[1][0]);
            Assert.Equal(64, reports[1][1]);
            Assert.Equal(100, reports[1][37]);
            Assert.Equal(0x00, reports[1][38]);
        }

        [Fact]
        public void ExtractInputPayload_ShouldStripReportIdAndOptionallyTrimTrailingZeros()
        {
            var raw = new byte[64];
            raw[0] = 0x00;
            raw[1] = 0x41;
            raw[2] = 0x54;
            raw[3] = 0x0D;
            raw[4] = 0x0A;

            var binaryPayload = UsbHidDevice.ExtractInputPayload(raw, raw.Length, stripLeadingReportId: true, trimTrailingZeros: false);
            Assert.Equal(63, binaryPayload.Length);
            Assert.Equal(0x41, binaryPayload[0]);

            var trimmedPayload = UsbHidDevice.ExtractInputPayload(raw, raw.Length, stripLeadingReportId: true, trimTrailingZeros: true);
            Assert.Equal(new byte[] { 0x41, 0x54, 0x0D, 0x0A }, trimmedPayload);
        }
    }
}
