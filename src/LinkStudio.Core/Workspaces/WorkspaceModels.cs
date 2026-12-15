using LinkStudio.Core.Protocols.Custom;

namespace LinkStudio.Core.Workspaces
{
    /// <summary>
    /// 自定义画板中可自由组合的可视化组件类型。
    /// </summary>
    public enum WidgetKind
    {
        /// <summary>
        /// 多通道实时波形图（含十字准心与底部缩略图时间轴）。
        /// </summary>
        Waveform = 0,

        /// <summary>
        /// 数据指标组（支持绑定多个数值字段并以紧凑小格平铺）。
        /// </summary>
        KpiCard = 1,

        /// <summary>
        /// GNSS 极坐标卫星天空图。
        /// </summary>
        Skyplot = 2,

        /// <summary>
        /// GNSS 多星座卫星载噪比柱状图。
        /// </summary>
        SatelliteSnr = 3,

        /// <summary>
        /// 实时结构化字段表（可按关键词筛选）。
        /// </summary>
        FieldTable = 4,

        /// <summary>
        /// 自定义列结构化日志表（支持自定义表头、字段绑定、条件着色与内置搜索）。
        /// </summary>
        LogTable = 5,

        /// <summary>
        /// 快捷指令按钮组（支持文本 / HEX 一键下发到当前画板绑定的数据源）。
        /// </summary>
        CommandDeck = 6,

        /// <summary>
        /// 协议表单 / 设备参数配置面板（与 .lp 协议双向 READ/WRITE 联动）。
        /// </summary>
        ConfigForm = 7
    }

    public sealed class CommandButtonConfig
    {
        public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];

        public string Label { get; set; } = "发送指令";

        public string Payload { get; set; } = string.Empty;

        public bool IsHex { get; set; }

        public bool AppendCrLf { get; set; } = true;

        // 可选颜色键：sky / emerald / amber / danger / violet / muted
        public string ColorKey { get; set; } = "sky";

        // 可选：绑定当前画板的 .lp 协议规则 Id 与命令字；设置后点击按钮自动按协议封包并计算 CRC 发送。
        public string? ProtocolRuleId { get; set; }

        public int? ProtocolCommandId { get; set; }
    }

    /// <summary>
    /// 日志表内嵌协议发送栏的单条快捷预设（随 .lw 画板持久化）。
    /// </summary>
    public sealed class LogTxPresetConfig
    {
        public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];

        public string Name { get; set; } = string.Empty;

        public string TargetId { get; set; } = string.Empty;

        public string RawInput { get; set; } = string.Empty;

        public bool AppendCrLf { get; set; } = true;

        public Dictionary<string, string> FieldValues { get; set; } = new(StringComparer.Ordinal);
    }

    /// <summary>
    /// 自定义画板的数据来源模式。
    /// 后续扩展 TCP / UDP / MQTT / HTTP / USB / BLE 时，只需在此追加枚举值与工厂分支，无需修改组件与解析器。
    /// </summary>
    public enum WorkspaceSourceMode
    {
        FollowTerminal = 0,
        DedicatedSerial = 1,
        DedicatedHid = 2
    }

    /// <summary>
    /// 自定义画板的数据源配置（随 .linkworkspace 持久化；启动时默认不自动抢占串口）。
    /// </summary>
    public sealed class WorkspaceDataSourceConfig
    {
        public WorkspaceSourceMode Mode { get; set; } = WorkspaceSourceMode.FollowTerminal;

        public string? PortName { get; set; }

        public int BaudRate { get; set; } = 115200;

        // 预留给未来 TCP / UDP / MQTT / HTTP / USB 等传输层的通用连接参数字典。
        public Dictionary<string, string> Options { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    }

    public sealed class LogColumnConfig
    {
        public string Header { get; set; } = string.Empty;

        public string FieldKey { get; set; } = string.Empty;

        public int WidthPx { get; set; }
    }

    public enum ColorMatchOperator
    {
        Equals = 0,
        Contains = 1,
        LessThan = 2,
        LessOrEqual = 3,
        GreaterThan = 4,
        GreaterOrEqual = 5,
        Between = 6
    }

    public sealed class LogColorRule
    {
        public string FieldKey { get; set; } = string.Empty;

        public ColorMatchOperator Operator { get; set; } = ColorMatchOperator.Equals;

        public string MatchValue { get; set; } = string.Empty;

        // 可选颜色键：sky / emerald / amber / danger / violet / muted
        public string ColorKey { get; set; } = "sky";
    }

    /// <summary>
    /// 单个画板组件的持久化配置。
    /// 预留 DataSourceId 字段（默认 "*" 表示跟随当前活跃设备），以便后续平滑扩展 COM + TCP + BLE 多源并发绑定。
    /// </summary>
    public sealed class WidgetConfig
    {
        public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];

        public WidgetKind Type { get; set; } = WidgetKind.Waveform;

        public string Title { get; set; } = string.Empty;

        // 基于 12 列网格布局的跨度：4（1/3 宽）、6（半宽）、8（2/3 宽）、12（整行）。
        public int ColSpan { get; set; } = 6;

        // 逻辑数据源标识；"*" 表示订阅当前活跃或全部来源，未来可绑定具体串口/TCP/BLE 逻辑源。
        public string DataSourceId { get; set; } = "*";

        // 绑定的数值字段名列表（如 imu.ax、temp、gga.altitude）。
        public List<string> BoundFields { get; set; } = [];

        // 字段表组件可选的筛选关键词。
        public string? FieldFilter { get; set; }

        // 日志表组件的自定义列、条件着色规则与可选帧类型过滤。
        public List<LogColumnConfig> LogColumns { get; set; } = [];

        public List<LogColorRule> LogColorRules { get; set; } = [];

        public string? LogFrameTypeFilter { get; set; }

        // 快捷指令组组件的按钮列表。
        public List<CommandButtonConfig> CommandButtons { get; set; } = [];

        // 日志表协议发送栏的快捷预设列表（随 .lw 持久化与分享）。
        public List<LogTxPresetConfig> LogTxPresets { get; set; } = [];

        // 协议表单组件的分组与控件配置（随 .lw 持久化与分享）。
        public ConfigFormSpec? ConfigForm { get; set; }

        public static WidgetConfig CreateDefault(WidgetKind type) => type switch
        {
            WidgetKind.Waveform => new WidgetConfig
            {
                Type = WidgetKind.Waveform,
                Title = "实时波形",
                ColSpan = 12
            },
            WidgetKind.KpiCard => new WidgetConfig
            {
                Type = WidgetKind.KpiCard,
                Title = "数据指标",
                ColSpan = 12
            },
            WidgetKind.Skyplot => new WidgetConfig
            {
                Type = WidgetKind.Skyplot,
                Title = "GNSS 天空图",
                ColSpan = 6
            },
            WidgetKind.SatelliteSnr => new WidgetConfig
            {
                Type = WidgetKind.SatelliteSnr,
                Title = "卫星载噪比",
                ColSpan = 6
            },
            WidgetKind.FieldTable => new WidgetConfig
            {
                Type = WidgetKind.FieldTable,
                Title = "实时字段表",
                ColSpan = 6
            },
            WidgetKind.LogTable => new WidgetConfig
            {
                Type = WidgetKind.LogTable,
                Title = "自定义日志表",
                ColSpan = 12,
                LogColumns =
                [
                    new LogColumnConfig { Header = "级别", FieldKey = "log.level", WidthPx = 76 },
                    new LogColumnConfig { Header = "时间戳", FieldKey = "log.ts", WidthPx = 104 },
                    new LogColumnConfig { Header = "模块", FieldKey = "log.tag", WidthPx = 88 },
                    new LogColumnConfig { Header = "内容", FieldKey = "log.msg" }
                ],
                LogColorRules =
                [
                    new LogColorRule { FieldKey = "log.level", MatchValue = "DEBUG", ColorKey = "muted" },
                    new LogColorRule { FieldKey = "log.level", MatchValue = "INFO", ColorKey = "sky" },
                    new LogColorRule { FieldKey = "log.level", MatchValue = "WARN", ColorKey = "amber" },
                    new LogColorRule { FieldKey = "log.level", MatchValue = "ERROR", ColorKey = "danger" }
                ]
            },
            WidgetKind.CommandDeck => new WidgetConfig
            {
                Type = WidgetKind.CommandDeck,
                Title = "快捷指令组",
                ColSpan = 12,
                CommandButtons =
                [
                    new CommandButtonConfig { Label = "查询状态", Payload = "AT+STATUS?", IsHex = false, AppendCrLf = true, ColorKey = "sky" },
                    new CommandButtonConfig { Label = "开始采集", Payload = "AT+START", IsHex = false, AppendCrLf = true, ColorKey = "emerald" },
                    new CommandButtonConfig { Label = "停止采集", Payload = "AT+STOP", IsHex = false, AppendCrLf = true, ColorKey = "amber" }
                ]
            },
            WidgetKind.ConfigForm => new WidgetConfig
            {
                Type = WidgetKind.ConfigForm,
                Title = "协议配置面板",
                ColSpan = 12,
                ConfigForm = new ConfigFormSpec
                {
                    ShowGlobalToolbar = true,
                    Sections =
                    [
                        new ConfigFormSection
                        {
                            Title = "设备信息（示例只读卡）",
                            Layout = ConfigSectionLayout.Form,
                            Columns = 2,
                            ReadAction = new ConfigActionSpec
                            {
                                Label = "READ",
                                Steps = [new ConfigActionStep { Payload = "AT+INFO?", IsHex = false, AppendCrLf = true }]
                            },
                            Fields =
                            [
                                new ConfigFormField { Label = "设备名称", FieldKey = "device.name", Kind = ConfigFieldKind.ReadOnlyText },
                                new ConfigFormField { Label = "固件版本", FieldKey = "device.version", Kind = ConfigFieldKind.ReadOnlyText },
                                new ConfigFormField { Label = "UTC 时间", FieldKey = "device.utc", Kind = ConfigFieldKind.ReadOnlyText, DisplayFormat = ConfigDisplayFormat.UtcTimestamp },
                                new ConfigFormField { Label = "运行时长", FieldKey = "device.uptime", Kind = ConfigFieldKind.ReadOnlyText, DisplayFormat = ConfigDisplayFormat.DurationSeconds }
                            ]
                        },
                        new ConfigFormSection
                        {
                            Title = "上传间隔配置（示例读写卡）",
                            Layout = ConfigSectionLayout.Form,
                            Columns = 1,
                            ReadAction = new ConfigActionSpec
                            {
                                Label = "READ",
                                Steps = [new ConfigActionStep { Payload = "AT+CFG?", IsHex = false, AppendCrLf = true }]
                            },
                            WriteAction = new ConfigActionSpec
                            {
                                Label = "WRITE",
                                Steps = [new ConfigActionStep { Payload = "AT+CFG", IsHex = false, AppendCrLf = true }]
                            },
                            Fields =
                            [
                                new ConfigFormField
                                {
                                    Label = "心跳间隔 (secs)",
                                    FieldKey = "upload.hb_interval",
                                    Kind = ConfigFieldKind.Slider,
                                    Min = 10,
                                    Max = 3600,
                                    Step = 10,
                                    DefaultValue = "180",
                                    ShowDurationHint = true
                                }
                            ]
                        }
                    ]
                }
            },
            _ => new WidgetConfig { Type = type }
        };
    }

    /// <summary>
    /// 可保存与分享的自定义调试工作空间文档（对应磁盘上的 .linkworkspace JSON 文件）。
    /// 与具体 COM 端口号解耦，导入到其他机器后可直接绑定新串口运行。
    /// </summary>
    public sealed class WorkspaceDocument
    {
        public const int CurrentSchemaVersion = 1;

        public int SchemaVersion { get; set; } = CurrentSchemaVersion;

        public string Id { get; set; } = Guid.NewGuid().ToString("N")[..10];

        public string Name { get; set; } = "自定义画板";

        public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

        public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;

        public List<WidgetConfig> Widgets { get; set; } = [];

        // 归属于当前画板的自定义协议解析规则（随 .linkworkspace 一同保存与导出分享）。
        public List<CustomProtocolRule> ProtocolRules { get; set; } = [];

        // 归属于当前画板的数据来源配置（默认跟随主终端，也可切换为独立串口或未来扩展的 TCP/MQTT/USB 等）。
        public WorkspaceDataSourceConfig Source { get; set; } = new();

        public static WorkspaceDocument CreateBlank(string? name = null) => new()
        {
            Name = string.IsNullOrWhiteSpace(name) ? "空白画板" : name.Trim(),
            Widgets = []
        };

        public static WorkspaceDocument CreateCommandConsoleTemplate(string? name = null) => new()
        {
            Name = string.IsNullOrWhiteSpace(name) ? "收发控制台" : name.Trim(),
            Widgets =
            [
                WidgetConfig.CreateDefault(WidgetKind.CommandDeck),
                WidgetConfig.CreateDefault(WidgetKind.LogTable),
                new WidgetConfig
                {
                    Type = WidgetKind.FieldTable,
                    Title = "实时字段表",
                    ColSpan = 12
                }
            ]
        };

        public static WorkspaceDocument CreateImuTemplate(string? name = null) => new()
        {
            Name = string.IsNullOrWhiteSpace(name) ? "IMU 调试" : name.Trim(),
            ProtocolRules = ProtocolPresetLibrary.LoadPresetRules("json.lp"),
            Widgets =
            [
                new WidgetConfig
                {
                    Type = WidgetKind.KpiCard,
                    Title = "IMU 核心指标",
                    ColSpan = 12,
                    BoundFields = ["imu.ax", "imu.ay", "imu.az", "temp"]
                },
                new WidgetConfig
                {
                    Type = WidgetKind.Waveform,
                    Title = "三轴加速度波形",
                    ColSpan = 12,
                    BoundFields = ["imu.ax", "imu.ay", "imu.az"]
                }
            ]
        };

        public static WorkspaceDocument CreateGnssTemplate(string? name = null) => new()
        {
            Name = string.IsNullOrWhiteSpace(name) ? "GNSS 监控" : name.Trim(),
            ProtocolRules = ProtocolPresetLibrary.LoadPresetRules("nmea.lp"),
            Widgets =
            [
                new WidgetConfig
                {
                    Type = WidgetKind.Skyplot,
                    Title = "卫星天空图",
                    ColSpan = 6
                },
                new WidgetConfig
                {
                    Type = WidgetKind.SatelliteSnr,
                    Title = "卫星载噪比",
                    ColSpan = 6
                },
                new WidgetConfig
                {
                    Type = WidgetKind.Waveform,
                    Title = "海拔与 HDOP 趋势",
                    ColSpan = 12,
                    BoundFields = ["gga.altitude", "gga.hdop"]
                }
            ]
        };

        public static WorkspaceDocument CreateLoraAtTemplate(string? name = null) => new()
        {
            Name = string.IsNullOrWhiteSpace(name) ? "LoRa AT 监控" : name.Trim(),
            ProtocolRules = ProtocolPresetLibrary.LoadPresetRules("lora-at.lp"),
            Widgets =
            [
                new WidgetConfig
                {
                    Type = WidgetKind.KpiCard,
                    Title = "LoRa 信号指标",
                    ColSpan = 12,
                    BoundFields = ["lora.rssi", "lora.snr", "lora.seq"]
                },
                new WidgetConfig
                {
                    Type = WidgetKind.LogTable,
                    Title = "LoRa 报文表",
                    ColSpan = 12,
                    LogColumns =
                    [
                        new LogColumnConfig { Header = "RSSI", FieldKey = "lora.rssi", WidthPx = 86 },
                        new LogColumnConfig { Header = "SNR", FieldKey = "lora.snr", WidthPx = 76 },
                        new LogColumnConfig { Header = "设备 MAC", FieldKey = "lora.mac", WidthPx = 136 },
                        new LogColumnConfig { Header = "包头", FieldKey = "lora.head", WidthPx = 76 },
                        new LogColumnConfig { Header = "载荷 HEX", FieldKey = "lora.payload" },
                        new LogColumnConfig { Header = "序号", FieldKey = "lora.seq", WidthPx = 80 }
                    ],
                    LogColorRules =
                    [
                        new LogColorRule { FieldKey = "lora.snr", Operator = ColorMatchOperator.LessThan, MatchValue = "-4", ColorKey = "danger" },
                        new LogColorRule { FieldKey = "lora.rssi", Operator = ColorMatchOperator.LessThan, MatchValue = "-86", ColorKey = "amber" }
                    ]
                },
                new WidgetConfig
                {
                    Type = WidgetKind.Waveform,
                    Title = "RSSI / SNR 趋势",
                    ColSpan = 12,
                    BoundFields = ["lora.rssi", "lora.snr"]
                }
            ]
        };

        public static WorkspaceDocument CreateBinaryLogTemplate(string? name = null) => new()
        {
            Name = string.IsNullOrWhiteSpace(name) ? "二进制日志助手" : name.Trim(),
            ProtocolRules = ProtocolPresetLibrary.LoadPresetRules("binary-pack.lp"),
            Widgets =
            [
                new WidgetConfig
                {
                    Type = WidgetKind.LogTable,
                    Title = "结构化日志（cmd=0x01）",
                    ColSpan = 12,
                    LogFrameTypeFilter = "二进制日志",
                    LogColumns =
                    [
                        new LogColumnConfig { Header = "级别", FieldKey = "log.level", WidthPx = 76 },
                        new LogColumnConfig { Header = "时间戳", FieldKey = "log.ts", WidthPx = 108 },
                        new LogColumnConfig { Header = "模块", FieldKey = "log.tag", WidthPx = 88 },
                        new LogColumnConfig { Header = "日志内容", FieldKey = "log.msg" }
                    ],
                    LogColorRules =
                    [
                        new LogColorRule { FieldKey = "log.level", MatchValue = "DEBUG", ColorKey = "muted" },
                        new LogColorRule { FieldKey = "log.level", MatchValue = "INFO", ColorKey = "sky" },
                        new LogColorRule { FieldKey = "log.level", MatchValue = "WARN", ColorKey = "amber" },
                        new LogColorRule { FieldKey = "log.level", MatchValue = "ERROR", ColorKey = "danger" }
                    ]
                },
                new WidgetConfig
                {
                    Type = WidgetKind.Waveform,
                    Title = "二进制 IMU 遥测（cmd=0x03）",
                    ColSpan = 12,
                    BoundFields = ["bin.ax", "bin.ay", "bin.az"]
                }
            ]
        };
    }
}
