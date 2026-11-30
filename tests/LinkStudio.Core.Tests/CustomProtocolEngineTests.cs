using System.Buffers.Binary;
using System.Text;
using System.Threading.Channels;
using LinkStudio.Core.Bus;
using LinkStudio.Core.Devices.Virtual;
using LinkStudio.Core.Protocols;
using LinkStudio.Core.Protocols.Custom;
using Xunit;

namespace LinkStudio.Core.Tests
{
    public sealed class CustomProtocolEngineTests
    {
        [Fact]
        public void CustomTextProtocolParser_ParsesLoraAtLineAndUnpacksHexSubFields()
        {
            var rule = CustomProtocolRule.CreateLoraAtExample();
            var line = "+LORADATA:-83, -6, 62421E066457, AA5F16EF008301000042621E066457414EC46CE45FDF, 2363";

            var ok = CustomTextProtocolParser.TryParseSampleText(rule, line, out var parsed);

            Assert.True(ok);
            Assert.NotNull(parsed);
            Assert.True(parsed!.IsValid);
            Assert.Equal(-83, parsed.Fields.First(f => f.Key == "lora.rssi").NumberValue);
            Assert.Equal(-6, parsed.Fields.First(f => f.Key == "lora.snr").NumberValue);
            Assert.Equal("62421E066457", parsed.Fields.First(f => f.Key == "lora.mac").TextValue);
            Assert.Equal(2363, parsed.Fields.First(f => f.Key == "lora.seq").NumberValue);
            Assert.Equal("AA5F", parsed.Fields.First(f => f.Key == "lora.head").TextValue);
            Assert.Equal(1, parsed.Fields.First(f => f.Key == "lora.pktType").NumberValue);
        }

        [Fact]
        public void CustomTextProtocolParser_SupportsPerSegmentEndDelimiterAndLivePreview()
        {
            var rule = new CustomProtocolRule
            {
                Name = "逐段裁剪示例",
                Kind = CustomProtocolKind.TextDelimited,
                LinePrefix = "\"temp\":",
                Delimiter = ",",
                TextColumns =
                [
                    new CustomTextColumnRule { Index = 0, Key = "temp", Type = TextColumnType.Number, EndDelimiter = "}", Unit = "°C" }
                ]
            };

            var line = "{\"imu\":{\"ax\":0.149},\"temp\": 36.74}";
            var preview = CustomTextProtocolParser.PreviewTextDelimited(rule, line);

            Assert.True(preview.PrefixMatched);
            Assert.Equal(" 36.74}", preview.RemainderAfterPrefix);
            Assert.Single(preview.Steps);
            Assert.Equal("36.74", preview.Steps[0].Extracted);
            Assert.Equal(string.Empty, preview.Steps[0].RemainderAfter);

            Assert.True(CustomTextProtocolParser.TryParseSampleText(rule, line, out var parsed));
            Assert.Equal(36.74, parsed!.Fields.First(f => f.Key == "temp").NumberValue);
        }

        [Fact]
        public void CustomTextProtocolParser_ExtractsRegexNamedGroups()
        {
            var rule = new CustomProtocolRule
            {
                Name = "正则日志",
                Kind = CustomProtocolKind.RegexExtract,
                RegexPattern = @"\[(?<level>INFO|WARN|ERROR)\]\s+temp=(?<temp>-?\d+\.?\d*)C\s+msg=(?<msg>.+)"
            };

            var ok = CustomTextProtocolParser.TryParseSampleText(
                rule,
                "[WARN] temp=41.25C msg=overheat detected",
                out var parsed);

            Assert.True(ok);
            Assert.NotNull(parsed);
            Assert.Equal("WARN", parsed!.Fields.First(f => f.Key == "level").TextValue);
            Assert.Equal(41.25, parsed.Fields.First(f => f.Key == "temp").NumberValue);
            Assert.Equal("overheat detected", parsed.Fields.First(f => f.Key == "msg").TextValue);
        }

        [Fact]
        public void BinaryFramerAndParser_HandlesDirtyPrefixSplitPacketsAndEmbeddedCrc16()
        {
            var rule = CustomProtocolRule.CreateBinaryPackExample();
            var framer = new BinaryFramer([rule]);
            var parser = new ConfigurableBinaryParser([rule]);

            // 构造一帧 cmd=0x01 二进制日志：level=3(ERROR), ts=123456, tag=2(GNSS), msg="fix lost"
            var msgBytes = Encoding.UTF8.GetBytes("fix lost");
            var data = new byte[7 + msgBytes.Length];
            data[0] = 3;
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(1, 4), 123456u);
            BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(5, 2), 2);
            Buffer.BlockCopy(msgBytes, 0, data, 7, msgBytes.Length);

            var frame = new byte[6 + data.Length];
            frame[0] = 0xAA;
            frame[1] = 0x55;
            frame[2] = 0x01;
            frame[5] = (byte)data.Length;
            Buffer.BlockCopy(data, 0, frame, 6, data.Length);
            var crc = BinaryChecksum.ComputeCrc16Modbus(frame, skipOffset: 3, skipLength: 2);
            BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(3, 2), crc);

            // 前置 3 个脏字节并分成两段喂入，验证滑动同步与跨包重组。
            var noisy = new byte[3 + frame.Length];
            noisy[0] = 0xFF;
            noisy[1] = 0x00;
            noisy[2] = 0xAA;
            Buffer.BlockCopy(frame, 0, noisy, 3, frame.Length);

            var part1 = framer.Feed(noisy.AsSpan(0, 8), 1000, "test");
            Assert.Empty(part1);

            var part2 = framer.Feed(noisy.AsSpan(8), 1010, "test");
            var rawFrame = Assert.Single(part2);

            Assert.True(parser.TryParse(rawFrame, out var parsed));
            Assert.NotNull(parsed);
            Assert.True(parsed!.IsValid);
            Assert.Equal("二进制日志", parsed.FrameType);
            Assert.Equal("ERROR", parsed.Fields.First(f => f.Key == "log.level").TextValue);
            Assert.Equal(123456, parsed.Fields.First(f => f.Key == "log.ts").NumberValue);
            Assert.Equal("GNSS", parsed.Fields.First(f => f.Key == "log.tag").TextValue);
            Assert.Equal("fix lost", parsed.Fields.First(f => f.Key == "log.msg").TextValue);
        }

        [Fact]
        public async Task VirtualMcuDevice_SimulatedBinaryPack_ProducesBothLogAndImuFrames()
        {
            await using var bus = new RawDataBus();
            await using var device = new VirtualMcuDevice(bus);

            var rules = new[] { CustomProtocolRule.CreateBinaryPackExample() };
            var frames = Channel.CreateUnbounded<ParsedFrame>();

            await using var pipeline = new ProtocolPipeline(
                bus,
                device.Id,
                new BinaryFramer(rules),
                [new ConfigurableBinaryParser(rules)],
                parsed =>
                {
                    frames.Writer.TryWrite(parsed);
                    return ValueTask.CompletedTask;
                });

            await device.SetSimulationModeAsync(VirtualMcuSimulationMode.SimulatedBinaryPack);
            await device.OpenAsync();
            await device.AutoSendAsync(enabled: true, interval: 40);

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            var f1 = await frames.Reader.ReadAsync(timeout.Token);
            var f2 = await frames.Reader.ReadAsync(timeout.Token);
            await device.CloseAsync();

            var pair = new[] { f1, f2 };
            Assert.All(pair, f => Assert.True(f.IsValid));
            Assert.Contains(pair, f => f.FrameType == "二进制日志" && f.Fields.Any(x => x.Key == "log.msg"));
            Assert.Contains(pair, f => f.FrameType == "二进制 IMU" && f.Fields.Any(x => x.Key == "bin.ax" && x.Kind == ParsedFieldKind.Number));
        }

        [Fact]
        public async Task VirtualMcuDevice_SimulatedLoraAt_ParsesThroughCustomTextParser()
        {
            await using var bus = new RawDataBus();
            await using var device = new VirtualMcuDevice(bus);

            var rules = new[] { CustomProtocolRule.CreateLoraAtExample() };
            var parsedTcs = new TaskCompletionSource<ParsedFrame>(TaskCreationOptions.RunContinuationsAsynchronously);

            await using var pipeline = new ProtocolPipeline(
                bus,
                device.Id,
                new LineFramer(),
                [new CustomTextProtocolParser(rules)],
                parsed =>
                {
                    parsedTcs.TrySetResult(parsed);
                    return ValueTask.CompletedTask;
                });

            await device.SetSimulationModeAsync(VirtualMcuSimulationMode.SimulatedLoraAt);
            await device.OpenAsync();
            await device.AutoSendAsync(enabled: true, interval: 40);

            var frame = await parsedTcs.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await device.CloseAsync();

            Assert.True(frame.IsValid);
            Assert.Contains(frame.Fields, f => f.Key == "lora.rssi" && f.Kind == ParsedFieldKind.Number);
            Assert.Contains(frame.Fields, f => f.Key == "lora.mac" && f.TextValue == "62421E066457");
        }

        [Fact]
        public void CustomTextParser_ShouldComputeHexChecksumColumnAndCompareTarget()
        {
            byte[] sampleBytes = [0xAA, 0x5F, 0x16, 0xEF];
            var expectedCrc = BinaryChecksum.ComputeCrc16Modbus(sampleBytes);

            var rule = new CustomProtocolRule
            {
                Name = "LoRaCRC",
                Kind = CustomProtocolKind.TextDelimited,
                LinePrefix = "+LORADATA:",
                Delimiter = ",",
                TextColumns =
                [
                    new CustomTextColumnRule
                    {
                        Index = 0,
                        Key = "lora.payload",
                        Type = TextColumnType.Hex,
                        Checksum = new HexChecksumConfig
                        {
                            Algorithm = BinaryChecksumKind.Crc16Modbus,
                            StartOffset = 0,
                            OutputKey = "lora.crc",
                            CompareTarget = "lora.seq"
                        }
                    },
                    new CustomTextColumnRule { Index = 1, Key = "lora.seq", Type = TextColumnType.Number }
                ]
            };

            var okLine = $"+LORADATA:AA5F16EF, {expectedCrc}";
            Assert.True(CustomTextProtocolParser.TryParseSampleText(rule, okLine, out var okFrame));
            Assert.NotNull(okFrame);
            Assert.Contains(okFrame!.Fields, f => f.Key == "lora.crc" && f.DisplayValue == $"0x{expectedCrc:X4}");
            Assert.Contains(okFrame.Fields, f => f.Key == "lora.crc_ok" && f.TextValue == "OK");

            var badLine = "+LORADATA:AA5F16EF, 1234";
            Assert.True(CustomTextProtocolParser.TryParseSampleText(rule, badLine, out var badFrame));
            Assert.NotNull(badFrame);
            Assert.Contains(badFrame!.Fields, f => f.Key == "lora.crc_ok" && f.TextValue == "ERR");
        }

        [Fact]
        public void BinaryChecksum_ExtendedAlgorithms_ShouldMatchStandardVectors()
        {
            // 标准 ASCII 测试向量 "123456789" 的各类 CRC 权威校验值。
            byte[] vector = "123456789"u8.ToArray();

            Assert.Equal(0xF4, BinaryChecksum.ComputeCrc8(vector));
            Assert.Equal(0xA1, BinaryChecksum.ComputeCrc8Maxim(vector));
            Assert.Equal(0x4B37, BinaryChecksum.ComputeCrc16Modbus(vector));
            Assert.Equal(0x29B1, BinaryChecksum.ComputeCrc16Ccitt(vector));
            Assert.Equal(0x31C3, BinaryChecksum.ComputeCrc16Xmodem(vector));
            Assert.Equal(0x2189, BinaryChecksum.ComputeCrc16Kermit(vector));
            Assert.Equal((ushort)477, BinaryChecksum.ComputeSum16(vector));
        }
    }
}
