namespace LinkStudio.Core.Protocols.Custom
{
    /// <summary>
    /// 常用嵌入式二进制帧校验算法（支持跳过嵌在帧头内部的校验字段本身）。
    /// </summary>
    public static class BinaryChecksum
    {
        public static int GetSize(BinaryChecksumKind kind) => kind switch
        {
            BinaryChecksumKind.Sum8
            or BinaryChecksumKind.Xor8
            or BinaryChecksumKind.Crc8
            or BinaryChecksumKind.Crc8Maxim => 1,
            BinaryChecksumKind.Crc16Modbus
            or BinaryChecksumKind.Crc16Ccitt
            or BinaryChecksumKind.Crc16Xmodem
            or BinaryChecksumKind.Crc16Kermit
            or BinaryChecksumKind.Sum16
            or BinaryChecksumKind.UbxFletcher16 => 2,
            BinaryChecksumKind.Crc32 => 4,
            _ => 0
        };

        public static ushort Compute(
            ReadOnlySpan<byte> frame,
            BinaryChecksumKind kind,
            int skipOffset = -1,
            int skipLength = 0) => unchecked((ushort)ComputeUInt32(frame, kind, skipOffset, skipLength));

        public static uint ComputeUInt32(
            ReadOnlySpan<byte> frame,
            BinaryChecksumKind kind,
            int skipOffset = -1,
            int skipLength = 0) => kind switch
            {
                BinaryChecksumKind.Sum8 => ComputeSum8(frame, skipOffset, skipLength),
                BinaryChecksumKind.Xor8 => ComputeXor8(frame, skipOffset, skipLength),
                BinaryChecksumKind.Crc8 => ComputeCrc8(frame, skipOffset, skipLength),
                BinaryChecksumKind.Crc8Maxim => ComputeCrc8Maxim(frame, skipOffset, skipLength),
                BinaryChecksumKind.Sum16 => ComputeSum16(frame, skipOffset, skipLength),
                BinaryChecksumKind.Crc16Modbus => ComputeCrc16Modbus(frame, skipOffset, skipLength),
                BinaryChecksumKind.Crc16Ccitt => ComputeCrc16Ccitt(frame, skipOffset, skipLength),
                BinaryChecksumKind.Crc16Xmodem => ComputeCrc16Xmodem(frame, skipOffset, skipLength),
                BinaryChecksumKind.Crc16Kermit => ComputeCrc16Kermit(frame, skipOffset, skipLength),
                BinaryChecksumKind.UbxFletcher16 => ComputeUbxFletcher16(frame, skipOffset, skipLength),
                BinaryChecksumKind.Crc32 => ComputeCrc32(frame, skipOffset, skipLength),
                _ => 0
            };

        private static bool ShouldSkip(int index, int skipOffset, int skipLength) =>
            skipOffset >= 0 && skipLength > 0 && index >= skipOffset && index < skipOffset + skipLength;

        public static byte ComputeSum8(ReadOnlySpan<byte> data, int skipOffset = -1, int skipLength = 0)
        {
            byte sum = 0;
            for (var i = 0; i < data.Length; i++)
            {
                if (ShouldSkip(i, skipOffset, skipLength))
                {
                    continue;
                }

                sum = unchecked((byte)(sum + data[i]));
            }

            return sum;
        }

        public static byte ComputeXor8(ReadOnlySpan<byte> data, int skipOffset = -1, int skipLength = 0)
        {
            byte xor = 0;
            for (var i = 0; i < data.Length; i++)
            {
                if (ShouldSkip(i, skipOffset, skipLength))
                {
                    continue;
                }

                xor ^= data[i];
            }

            return xor;
        }

        public static ushort ComputeCrc16Modbus(ReadOnlySpan<byte> data, int skipOffset = -1, int skipLength = 0)
        {
            ushort crc = 0xFFFF;
            for (var i = 0; i < data.Length; i++)
            {
                if (ShouldSkip(i, skipOffset, skipLength))
                {
                    continue;
                }

                crc ^= data[i];
                for (var bit = 0; bit < 8; bit++)
                {
                    crc = (crc & 0x0001) != 0
                        ? (ushort)((crc >> 1) ^ 0xA001)
                        : (ushort)(crc >> 1);
                }
            }

            return crc;
        }

        public static ushort ComputeCrc16Ccitt(ReadOnlySpan<byte> data, int skipOffset = -1, int skipLength = 0)
        {
            ushort crc = 0xFFFF;
            for (var i = 0; i < data.Length; i++)
            {
                if (ShouldSkip(i, skipOffset, skipLength))
                {
                    continue;
                }

                crc ^= (ushort)(data[i] << 8);
                for (var bit = 0; bit < 8; bit++)
                {
                    crc = (crc & 0x8000) != 0
                        ? (ushort)((crc << 1) ^ 0x1021)
                        : (ushort)(crc << 1);
                }
            }

            return crc;
        }

        public static byte ComputeCrc8(ReadOnlySpan<byte> data, int skipOffset = -1, int skipLength = 0)
        {
            byte crc = 0x00;
            for (var i = 0; i < data.Length; i++)
            {
                if (ShouldSkip(i, skipOffset, skipLength))
                {
                    continue;
                }

                crc ^= data[i];
                for (var bit = 0; bit < 8; bit++)
                {
                    crc = (crc & 0x80) != 0
                        ? (byte)((crc << 1) ^ 0x07)
                        : (byte)(crc << 1);
                }
            }

            return crc;
        }

        public static byte ComputeCrc8Maxim(ReadOnlySpan<byte> data, int skipOffset = -1, int skipLength = 0)
        {
            byte crc = 0x00;
            for (var i = 0; i < data.Length; i++)
            {
                if (ShouldSkip(i, skipOffset, skipLength))
                {
                    continue;
                }

                crc ^= data[i];
                for (var bit = 0; bit < 8; bit++)
                {
                    crc = (crc & 0x01) != 0
                        ? (byte)((crc >> 1) ^ 0x8C)
                        : (byte)(crc >> 1);
                }
            }

            return crc;
        }

        public static ushort ComputeSum16(ReadOnlySpan<byte> data, int skipOffset = -1, int skipLength = 0)
        {
            ushort sum = 0;
            for (var i = 0; i < data.Length; i++)
            {
                if (ShouldSkip(i, skipOffset, skipLength))
                {
                    continue;
                }

                sum = unchecked((ushort)(sum + data[i]));
            }

            return sum;
        }

        public static ushort ComputeCrc16Xmodem(ReadOnlySpan<byte> data, int skipOffset = -1, int skipLength = 0)
        {
            ushort crc = 0x0000;
            for (var i = 0; i < data.Length; i++)
            {
                if (ShouldSkip(i, skipOffset, skipLength))
                {
                    continue;
                }

                crc ^= (ushort)(data[i] << 8);
                for (var bit = 0; bit < 8; bit++)
                {
                    crc = (crc & 0x8000) != 0
                        ? (ushort)((crc << 1) ^ 0x1021)
                        : (ushort)(crc << 1);
                }
            }

            return crc;
        }

        public static ushort ComputeCrc16Kermit(ReadOnlySpan<byte> data, int skipOffset = -1, int skipLength = 0)
        {
            ushort crc = 0x0000;
            for (var i = 0; i < data.Length; i++)
            {
                if (ShouldSkip(i, skipOffset, skipLength))
                {
                    continue;
                }

                crc ^= data[i];
                for (var bit = 0; bit < 8; bit++)
                {
                    crc = (crc & 0x0001) != 0
                        ? (ushort)((crc >> 1) ^ 0x8408)
                        : (ushort)(crc >> 1);
                }
            }

            return crc;
        }

        /// <summary>
        /// u-blox UBX 8-bit Fletcher 双累加校验（CK_A, CK_B）。
        /// 按小端（默认）写入报文时字节序即为 [CK_A, CK_B]，与 UBX 规范完全一致。
        /// </summary>
        public static ushort ComputeUbxFletcher16(ReadOnlySpan<byte> data, int skipOffset = -1, int skipLength = 0)
        {
            byte ckA = 0;
            byte ckB = 0;
            for (var i = 0; i < data.Length; i++)
            {
                if (ShouldSkip(i, skipOffset, skipLength))
                {
                    continue;
                }

                ckA = unchecked((byte)(ckA + data[i]));
                ckB = unchecked((byte)(ckB + ckA));
            }

            return (ushort)((ckB << 8) | ckA);
        }

        /// <summary>
        /// 标准 IEEE 802.3 CRC-32（多项式 0xEDB88320，初值 0xFFFFFFFF，结果异或 0xFFFFFFFF）。
        /// </summary>
        public static uint ComputeCrc32(ReadOnlySpan<byte> data, int skipOffset = -1, int skipLength = 0)
        {
            uint crc = 0xFFFF_FFFF;
            for (var i = 0; i < data.Length; i++)
            {
                if (ShouldSkip(i, skipOffset, skipLength))
                {
                    continue;
                }

                crc ^= data[i];
                for (var bit = 0; bit < 8; bit++)
                {
                    crc = (crc & 1U) != 0
                        ? (crc >> 1) ^ 0xEDB8_8320U
                        : crc >> 1;
                }
            }

            return crc ^ 0xFFFF_FFFF;
        }
    }
}
