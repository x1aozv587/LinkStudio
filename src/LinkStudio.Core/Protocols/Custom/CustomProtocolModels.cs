namespace LinkStudio.Core.Protocols.Custom
{
    /// <summary>
    /// 自定义协议解析规则类型。
    /// </summary>
    public enum CustomProtocolKind
    {
        /// <summary>
        /// 文本分隔 / AT 前缀提取（例如 +LORADATA:-83, -6, 62421E066457, AA5F..., 2363）。
        /// </summary>
        TextDelimited = 0,

        /// <summary>
        /// 正则表达式命名分组提取（例如 [WARN] temp=(?&lt;temp&gt;-?\d+\.?\d*)）。
        /// </summary>
        RegexExtract = 1,

        /// <summary>
        /// 二进制结构体帧解析（支持帧头、命令字分流、长度、CRC/Sum/Xor 校验、大小端、缩放与枚举映射）。
        /// </summary>
        BinaryFrame = 2,

        /// <summary>
        /// JSON 对象解析（支持行内提取 {...}、可选根路径裁剪、键前缀与嵌套对象展平）。
        /// </summary>
        JsonObject = 3,

        /// <summary>
        /// NMEA 0183 卫星定位语句解析（支持 GGA / RMC / GSV / GSA 及可选语句白名单过滤）。
        /// </summary>
        Nmea = 4
    }

    public enum TextColumnType
    {
        Text = 0,
        Number = 1,
        Hex = 2
    }

    public enum BinaryChecksumKind
    {
        None = 0,
        Sum8 = 1,
        Xor8 = 2,
        Crc16Modbus = 3,
        Crc16Ccitt = 4,
        Crc8 = 5,
        Crc8Maxim = 6,
        Crc16Xmodem = 7,
        Crc16Kermit = 8,
        Sum16 = 9,
        UbxFletcher16 = 10,
        Crc32 = 11
    }

    public enum BinaryFieldType
    {
        UInt8 = 0,
        Int8 = 1,
        UInt16 = 2,
        Int16 = 3,
        UInt32 = 4,
        Int32 = 5,
        Float32 = 6,
        Utf8String = 7,
        RestUtf8 = 8,
        HexBytes = 9,
        BitField = 10
    }

    /// <summary>
    /// 文本分隔模式下的单列映射规则；当 Type 为 Hex 时，还可通过 SubBinaryFields 继续对十六进制载荷按字节偏移解包。
    /// </summary>
    public sealed class CustomTextColumnRule
    {
        public int Index { get; set; }

        public string Key { get; set; } = string.Empty;

        public TextColumnType Type { get; set; } = TextColumnType.Text;

        public string? Unit { get; set; }

        // 每段可选的独立收尾分隔符（如 ","、"}"、"]"）；留空时默认沿用规则的全局 Delimiter。
        public string? EndDelimiter { get; set; }

        public double Scale { get; set; } = 1.0;

        public Dictionary<string, string> EnumMap { get; set; } = new(StringComparer.OrdinalIgnoreCase);

        public List<BinaryFieldRule> SubBinaryFields { get; set; } = [];

        // 高级配置：对 HEX 载荷按字节范围自动计算校验值并产出字段，可选与同帧字段或末尾字节比对。
        public HexChecksumConfig? Checksum { get; set; }
    }

    /// <summary>
    /// HEX 列高级校验配置（如计算 CRC16 并直接作为独立字段列展示到日志表，或与同帧字段比对输出 OK/ERR）。
    /// </summary>
    public sealed class HexChecksumConfig
    {
        public BinaryChecksumKind Algorithm { get; set; } = BinaryChecksumKind.None;

        public int StartOffset { get; set; }

        // 留空表示到末尾；支持负数表示从末尾倒数排除（如 -2 表示不含最后 2 字节）。
        public int? EndOffset { get; set; }

        public string OutputKey { get; set; } = string.Empty;

        // 可选比对目标：填同帧另一字段名（如 lora.seq），或填 "$tail" 表示与 HEX 末尾 1/2 字节比对。
        public string? CompareTarget { get; set; }
    }

    /// <summary>
    /// 二进制载荷中的单个字段定义（偏移相对于载荷起始位置）。
    /// </summary>
    public sealed class BinaryFieldRule
    {
        public string Key { get; set; } = string.Empty;

        public int Offset { get; set; }

        // 仅 Utf8String / HexBytes 需要指定固定长度；RestUtf8 自动读取到载荷末尾；BitField 可选指定容器字节数（1/2/4，默认自动按位宽推导）。
        public int Length { get; set; }

        // 仅 BitField 使用：从该字节/字最低有效位（LSB, bit0）起的位偏移（0~31）与位宽（1~32）。
        public int BitOffset { get; set; }

        public int BitLength { get; set; } = 1;

        public BinaryFieldType DataType { get; set; } = BinaryFieldType.UInt8;

        public bool IsBigEndian { get; set; }

        public double Scale { get; set; } = 1.0;

        public string? Unit { get; set; }

        public Dictionary<string, string> EnumMap { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 二进制帧按命令字（cmd）条件分流的单条子规则。
    /// </summary>
    public sealed class BinaryCommandRule
    {
        public int CommandId { get; set; }

        public string Name { get; set; } = string.Empty;

        // 可选：命中该命令后，将剥离外层包头的纯载荷喂入指定内层规则 Id 进行跨包流式重组与二次解包。
        public string? ForwardToRuleId { get; set; }

        public List<BinaryFieldRule> Fields { get; set; } = [];
    }

    /// <summary>
    /// 归属于自定义工作空间的通用协议解析规则（随 .linkworkspace 一起保存和分享）。
    /// </summary>
    public sealed class CustomProtocolRule
    {
        public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];

        public string Name { get; set; } = "自定义协议";

        public bool Enabled { get; set; } = true;

        public CustomProtocolKind Kind { get; set; } = CustomProtocolKind.TextDelimited;

        // ---- TextDelimited 配置 ----
        public string LinePrefix { get; set; } = string.Empty;

        public string Delimiter { get; set; } = ",";

        public bool TrimWhitespace { get; set; } = true;

        public List<CustomTextColumnRule> TextColumns { get; set; } = [];

        // ---- RegexExtract 配置 ----
        public string RegexPattern { get; set; } = string.Empty;

        // ---- BinaryFrame 配置 ----
        public string SyncHeaderHex { get; set; } = "AA 55";

        public int CmdOffset { get; set; } = 2;

        public int CmdSize { get; set; } = 1;

        public int LengthOffset { get; set; } = 5;

        public int LengthSize { get; set; } = 1;

        public bool LengthIsBigEndian { get; set; }

        // 可选位域长度提取（如长度嵌在 32 位位域的 bit4..15）；LengthBitLength 为 0 时读取完整整字节。
        public int LengthBitOffset { get; set; }

        public int LengthBitLength { get; set; }

        public int PayloadOffset { get; set; } = 6;

        public BinaryChecksumKind ChecksumKind { get; set; } = BinaryChecksumKind.Crc16Modbus;

        // 当 ChecksumAtEnd 为 false 时，校验和嵌在帧头固定偏移 ChecksumOffset 处；
        // 当 ChecksumAtEnd 为 true 时，校验和附加在载荷末尾。
        public bool ChecksumAtEnd { get; set; }

        public int ChecksumOffset { get; set; } = 3;

        public bool ChecksumIsBigEndian { get; set; }

        // 可选校验计算区间（相对帧起始偏移，左闭右开）；均留空时沿用默认整帧（跳过校验字段自身）。
        public int? ChecksumStartOffset { get; set; }

        public int? ChecksumEndOffset { get; set; }

        // 标记为 true 表示仅作为外层命令 ForwardToRuleId 转发的内层流规则，不直接扫描原始通道字节流。
        public bool IsInnerOnly { get; set; }

        // 可选：相对于整帧偏移 0 提取的帧头字段（例如时间戳、序号、位域标志、Tag 等）。
        public List<BinaryFieldRule> HeaderFields { get; set; } = [];

        public List<BinaryCommandRule> CommandRules { get; set; } = [];

        /// <summary>
        /// 二进制协议 2.0 树状节点定义（非空时优先使用对称树状编解码引擎，替代旧版扁平字段配置）。
        /// </summary>
        public List<BinaryNode> BinaryNodes { get; set; } = [];

        // ---- JsonObject 配置 ----
        public string JsonRootPath { get; set; } = string.Empty;

        public string JsonKeyPrefix { get; set; } = string.Empty;

        public bool JsonFlattenNested { get; set; } = true;

        // ---- Nmea 配置 ----
        // 可选语句类型白名单（如 ["GGA", "RMC", "GSV", "GSA"]）；留空表示解析全部支持的 NMEA 语句。
        public List<string> NmeaSentenceTypes { get; set; } = [];

        /// <summary>
        /// 生成一份通用 JSON 解析规则。
        /// </summary>
        public static CustomProtocolRule CreateJsonExample() => new()
        {
            Name = "JSON 通用解析",
            Kind = CustomProtocolKind.JsonObject,
            JsonFlattenNested = true
        };

        /// <summary>
        /// 生成一份标准 NMEA 0183 解析规则。
        /// </summary>
        public static CustomProtocolRule CreateNmeaExample() => new()
        {
            Name = "NMEA 0183 定位协议",
            Kind = CustomProtocolKind.Nmea
        };

        /// <summary>
        /// 生成一份 LoRa AT 文本报文示例规则（可直接解析 +LORADATA:-83, -6, 62421E066457, AA5F..., 2363）。
        /// </summary>
        public static CustomProtocolRule CreateLoraAtExample() => new()
        {
            Name = "LoRa AT 数据",
            Kind = CustomProtocolKind.TextDelimited,
            LinePrefix = "+LORADATA:",
            Delimiter = ",",
            TrimWhitespace = true,
            TextColumns =
            [
                new CustomTextColumnRule { Index = 0, Key = "lora.rssi", Type = TextColumnType.Number, Unit = "dBm" },
                new CustomTextColumnRule { Index = 1, Key = "lora.snr", Type = TextColumnType.Number, Unit = "dB" },
                new CustomTextColumnRule { Index = 2, Key = "lora.mac", Type = TextColumnType.Text },
                new CustomTextColumnRule
                {
                    Index = 3,
                    Key = "lora.payload",
                    Type = TextColumnType.Hex,
                    SubBinaryFields =
                    [
                        new BinaryFieldRule { Key = "lora.head", Offset = 0, Length = 2, DataType = BinaryFieldType.HexBytes },
                        new BinaryFieldRule { Key = "lora.pktType", Offset = 6, DataType = BinaryFieldType.UInt8 }
                    ]
                },
                new CustomTextColumnRule { Index = 4, Key = "lora.seq", Type = TextColumnType.Number }
            ]
        };

        /// <summary>
        /// 生成一份二进制打包帧示例规则（AA 55 + cmd(1) + crc16(2) + len(1) + data[len]）。
        /// </summary>
        public static CustomProtocolRule CreateBinaryPackExample() => new()
        {
            Name = "二进制打包协议",
            Kind = CustomProtocolKind.BinaryFrame,
            SyncHeaderHex = "AA 55",
            CmdOffset = 2,
            CmdSize = 1,
            ChecksumKind = BinaryChecksumKind.Crc16Modbus,
            ChecksumAtEnd = false,
            ChecksumOffset = 3,
            ChecksumIsBigEndian = false,
            LengthOffset = 5,
            LengthSize = 1,
            PayloadOffset = 6,
            CommandRules =
            [
                new BinaryCommandRule
                {
                    CommandId = 0x01,
                    Name = "二进制日志",
                    Fields =
                    [
                        new BinaryFieldRule
                        {
                            Key = "log.level",
                            Offset = 0,
                            DataType = BinaryFieldType.UInt8,
                            EnumMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                            {
                                ["0"] = "DEBUG",
                                ["1"] = "INFO",
                                ["2"] = "WARN",
                                ["3"] = "ERROR"
                            }
                        },
                        new BinaryFieldRule { Key = "log.ts", Offset = 1, DataType = BinaryFieldType.UInt32, Unit = "ms" },
                        new BinaryFieldRule
                        {
                            Key = "log.tag",
                            Offset = 5,
                            DataType = BinaryFieldType.UInt16,
                            EnumMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                            {
                                ["1"] = "SYS",
                                ["2"] = "GNSS",
                                ["3"] = "BLE",
                                ["4"] = "SENSOR"
                            }
                        },
                        new BinaryFieldRule { Key = "log.msg", Offset = 7, DataType = BinaryFieldType.RestUtf8 }
                    ]
                },
                new BinaryCommandRule
                {
                    CommandId = 0x03,
                    Name = "二进制 IMU",
                    Fields =
                    [
                        new BinaryFieldRule { Key = "bin.ax", Offset = 0, DataType = BinaryFieldType.Int16, Scale = 0.001, Unit = "g" },
                        new BinaryFieldRule { Key = "bin.ay", Offset = 2, DataType = BinaryFieldType.Int16, Scale = 0.001, Unit = "g" },
                        new BinaryFieldRule { Key = "bin.az", Offset = 4, DataType = BinaryFieldType.Int16, Scale = 0.001, Unit = "g" },
                        new BinaryFieldRule { Key = "bin.temp", Offset = 6, DataType = BinaryFieldType.Int16, Scale = 0.01, Unit = "°C" }
                    ]
                }
            ]
        };
    }
}
