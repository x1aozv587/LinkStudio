using System.Text.Json.Serialization;

namespace LinkStudio.Core.Protocols.Custom
{
    /// <summary>
    /// 二进制协议 2.0 树状节点类型（覆盖常量、数值、位段组、长度、校验、字节/文本、复合体、分支与重复数组/TLV）。
    /// </summary>
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum BinaryNodeKind
    {
        /// <summary>固定同步字节/魔数（如 0x55、AA 55）。</summary>
        Const = 0,

        /// <summary>标量数值（u8/i8/u16/i16/u32/i32/f32/f64），支持缩放、单位与枚举映射。</summary>
        Scalar = 1,

        /// <summary>位段容器（1/2/4 字节按 bit 拆分为多个子字段，支持跨 16/32 bit 混用）。</summary>
        BitGroup = 2,

        /// <summary>长度字段，关联后续指定节点的字节长度（RX 自动切界，TX 自动回填）。</summary>
        Length = 3,

        /// <summary>校验和/CRC 字段（RX 自动验证，TX 自动计算回填）。</summary>
        Checksum = 4,

        /// <summary>原始 HEX 字节或 UTF-8 字符串（支持定长、引用长度字段或读取剩余全部）。</summary>
        Bytes = 5,

        /// <summary>复合嵌套结构体，可无限层级展开子字段。</summary>
        Struct = 6,

        /// <summary>条件分支，按前置字段（如命令字、TLV Key）的值选择不同子结构。</summary>
        Switch = 7,

        /// <summary>重复数组 / TLV 列表（支持固定次数、引用计数或重复到当前作用域末尾）。</summary>
        Repeat = 8
    }

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum BinaryScalarType
    {
        UInt8 = 0,
        Int8 = 1,
        UInt16 = 2,
        Int16 = 3,
        UInt32 = 4,
        Int32 = 5,
        Float32 = 6,
        Float64 = 7
    }

    /// <summary>
    /// BitGroup 内的单个位段定义（从 LSB bit0 起算，支持 1~32 bit）。
    /// </summary>
    public sealed class BinaryBitSlice
    {
        public string Key { get; set; } = string.Empty;

        public string Name { get; set; } = string.Empty;

        public int BitOffset { get; set; }

        public int BitLength { get; set; } = 1;

        public string? DefaultValue { get; set; }

        public Dictionary<string, string> EnumMap { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Switch 分支节点的单个匹配分支。
    /// </summary>
    public sealed class BinarySwitchCase
    {
        /// <summary>匹配值（支持十进制或 0x 十六进制字符串，如 "0x03" 或 "3"）。</summary>
        public string MatchValue { get; set; } = string.Empty;

        public string Name { get; set; } = string.Empty;

        public List<BinaryNode> Children { get; set; } = [];
    }

    /// <summary>
    /// 二进制协议 2.0 树状字段节点（一份定义同时驱动 RX 解码、TX 封包、字节位图与树形编辑器）。
    /// </summary>
    public sealed class BinaryNode
    {
        public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];

        /// <summary>字段唯一键名（用于日志表/波形绑定、长度引用、分支引用与 TX 填值）。</summary>
        public string Key { get; set; } = string.Empty;

        /// <summary>人类可读显示名称（如“帧头”“权限”“滚码”“命令”）。</summary>
        public string Name { get; set; } = string.Empty;

        public BinaryNodeKind Kind { get; set; } = BinaryNodeKind.Scalar;

        // ---- Const ----
        public string? ConstHex { get; set; }

        // ---- Scalar / Length ----
        public BinaryScalarType ScalarType { get; set; } = BinaryScalarType.UInt8;

        public bool IsBigEndian { get; set; }

        public double Scale { get; set; } = 1.0;

        /// <summary>线性换算偏移量：显示值 = 原始值 × Scale + Offset。</summary>
        public double Offset { get; set; }

        public string? Unit { get; set; }

        public string? DefaultValue { get; set; }

        public Dictionary<string, string> EnumMap { get; set; } = new(StringComparer.OrdinalIgnoreCase);

        // ---- BitGroup ----
        /// <summary>BitGroup 容器字节数（1 / 2 / 4）。</summary>
        public int ByteSize { get; set; } = 1;

        public List<BinaryBitSlice> Bits { get; set; } = [];

        // ---- Length ----
        /// <summary>可选：长度值嵌套在位段内时的起始 bit 与位宽（BitLength == 0 表示整字节）。</summary>
        public int LengthBitOffset { get; set; }

        public int LengthBitLength { get; set; }

        /// <summary>关联目标节点的 Key（TX 封包时自动回填该目标节点的字节长度）。</summary>
        public string? TargetNodeKey { get; set; }

        /// <summary>长度换算偏移：目标字节数 = 长度字段值 - LengthAdjustment（例如长度字段包含 2 字节帧头时填 2）。</summary>
        public int LengthAdjustment { get; set; }

        // ---- Checksum ----
        public BinaryChecksumKind ChecksumKind { get; set; } = BinaryChecksumKind.Crc16Modbus;

        /// <summary>校验起始节点 Key（留空表示从帧字节 0 起算）。</summary>
        public string? ChecksumStartNodeKey { get; set; }

        /// <summary>校验结束节点 Key（包含该节点全部字节；留空表示到帧尾并自动跳过校验字段自身）。</summary>
        public string? ChecksumEndNodeKey { get; set; }

        // ---- Bytes / String / Struct ----
        public bool IsUtf8 { get; set; }

        /// <summary>定长字节数（大于 0 时生效）。</summary>
        public int FixedLength { get; set; }

        /// <summary>引用前置长度字段的 Key（如 "len"），按其值决定本节点字节长度。</summary>
        public string? LengthRefKey { get; set; }

        /// <summary>为 true 时读取当前作用域内剩余全部字节（如载荷末尾变长字符串或末尾 TLV 列表）。</summary>
        public bool ReadToEnd { get; set; }

        /// <summary>Struct 的子节点列表。</summary>
        public List<BinaryNode> Children { get; set; } = [];

        // ---- Switch ----
        /// <summary>前置判别字段的 Key（如 "cmd" 或 "tlv.key"）。</summary>
        public string? DiscriminatorKey { get; set; }

        public List<BinarySwitchCase> Cases { get; set; } = [];

        public List<BinaryNode> DefaultChildren { get; set; } = [];

        // ---- Repeat ----
        public int RepeatFixedCount { get; set; }

        public string? RepeatCountRefKey { get; set; }

        /// <summary>是否给重复项的字段 Key 自动加索引前缀（如 tlv[0].val）；为 false 时直接输出子节点 Key。</summary>
        public bool IndexRepeatKeys { get; set; } = true;

        /// <summary>返回标量类型的固定字节宽度。</summary>
        public static int GetScalarSize(BinaryScalarType scalarType) => scalarType switch
        {
            BinaryScalarType.UInt8 or BinaryScalarType.Int8 => 1,
            BinaryScalarType.UInt16 or BinaryScalarType.Int16 => 2,
            BinaryScalarType.UInt32 or BinaryScalarType.Int32 or BinaryScalarType.Float32 => 4,
            BinaryScalarType.Float64 => 8,
            _ => 1
        };
    }

    /// <summary>
    /// 单个已解码节点在原始报文中的字节位置与值（供可视化字节位图与 HEX 双向高亮使用）。
    /// </summary>
    public sealed record BinaryDecodedSpan(
        string NodeId,
        string Key,
        string Name,
        BinaryNodeKind Kind,
        int StartByte,
        int ByteLength,
        string DisplayValue,
        int? BitOffset = null,
        int? BitLength = null);

    /// <summary>
    /// 二进制树状解码结果。
    /// </summary>
    public sealed record BinaryTreeDecodeResult(
        bool Success,
        int ConsumedBytes,
        bool ChecksumValid,
        IReadOnlyList<ParsedField> Fields,
        IReadOnlyList<BinaryDecodedSpan> Spans,
        string? ErrorMessage = null);
}
