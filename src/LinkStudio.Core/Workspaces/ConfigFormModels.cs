using System.Text.Json.Serialization;

namespace LinkStudio.Core.Workspaces
{
    public enum ConfigSectionLayout
    {
        Form = 0,
        BitMatrix = 1,
        RepeatCards = 2,
        RepeatTable = 3
    }

    public enum ConfigFieldKind
    {
        ReadOnlyText = 0,
        Text = 1,
        Number = 2,
        Slider = 3,
        Select = 4,
        Checkbox = 5,
        BitGroupInline = 6,
        TimeHHmm = 7
    }

    public enum ConfigDisplayFormat
    {
        Raw = 0,
        UtcTimestamp = 1,
        LocalTimestamp = 2,
        DurationSeconds = 3
    }

    public sealed class ConfigOptionItem
    {
        public string Value { get; set; } = string.Empty;

        public string Label { get; set; } = string.Empty;
    }

    /// <summary>
    /// 协议表单中单次下发步骤：支持绑定 .lp 协议规则封包，或直接发送 HEX / 文本指令。
    /// </summary>
    public sealed class ConfigActionStep
    {
        public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];

        public string? ProtocolRuleId { get; set; }

        public int? ProtocolCommandId { get; set; }

        public string Payload { get; set; } = string.Empty;

        public bool IsHex { get; set; } = true;

        public bool AppendCrLf { get; set; }

        public Dictionary<string, string> FixedFieldValues { get; set; } = new(StringComparer.OrdinalIgnoreCase);

        public int DelayAfterMs { get; set; } = 120;
    }

    /// <summary>
    /// 分组卡片的 READ / WRITE / 自定义动作配置。
    /// </summary>
    public sealed class ConfigActionSpec
    {
        public string Label { get; set; } = "READ";

        public List<ConfigActionStep> Steps { get; set; } = [];

        public string? ExpectRuleName { get; set; }

        public string? ExpectFieldKey { get; set; }

        public string? ExpectFieldValue { get; set; }

        public int TimeoutMs { get; set; } = 3000;

        public bool ReadBackAfterWrite { get; set; }

        public int ReadBackDelayMs { get; set; } = 300;
    }

    public sealed class ConfigFormField
    {
        public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];

        public string Label { get; set; } = string.Empty;

        public string FieldKey { get; set; } = string.Empty;

        public ConfigFieldKind Kind { get; set; } = ConfigFieldKind.Text;

        public ConfigDisplayFormat DisplayFormat { get; set; } = ConfigDisplayFormat.Raw;

        public string? Unit { get; set; }

        public string? Placeholder { get; set; }

        public string? DefaultValue { get; set; }

        public int MaxLength { get; set; }

        public double Min { get; set; }

        public double Max { get; set; } = 100;

        public double Step { get; set; } = 1;

        public bool ShowDurationHint { get; set; }

        /// <summary>
        /// 可选位偏移（0..31）。设置后，Checkbox / BitMatrix 项将按位读写同一整数 FieldKey 的指定 bit。
        /// </summary>
        public int? BitOffset { get; set; }

        public List<ConfigOptionItem> Options { get; set; } = [];

        public int ColSpan { get; set; } = 1;
    }

    public sealed class ConfigFormSection
    {
        public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];

        public string Title { get; set; } = "参数分组";

        public bool Collapsible { get; set; } = true;

        public bool DefaultCollapsed { get; set; }

        public ConfigSectionLayout Layout { get; set; } = ConfigSectionLayout.Form;

        public int Columns { get; set; } = 2;

        public string? RepeatKeyPrefix { get; set; }

        public int RepeatCount { get; set; } = 4;

        public string? RepeatItemTitlePrefix { get; set; } = "Item-";

        /// <summary>可选响应规则名过滤；留空则任意包含匹配 FieldKey 的 ParsedFrame 均可增量回填本分组。</summary>
        public string? ResponseRuleName { get; set; }

        public ConfigActionSpec? ReadAction { get; set; }

        public ConfigActionSpec? WriteAction { get; set; }

        public ConfigActionSpec? ExtraAction { get; set; }

        public List<ConfigFormField> Fields { get; set; } = [];
    }

    public sealed class ConfigFormSpec
    {
        public bool ShowGlobalToolbar { get; set; } = true;

        public List<ConfigFormSection> Sections { get; set; } = [];

        [JsonIgnore]
        public bool HasAnySection => Sections.Count > 0;
    }
}
