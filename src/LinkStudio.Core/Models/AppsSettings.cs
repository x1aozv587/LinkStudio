using System.Collections.Generic;
using System.IO.Ports;

namespace LinkStudio.Core.Models
{
    /// <summary>
    /// 应用程序持久化配置的根对象。
    /// </summary>
    public class AppsSettings
    {
        public const int CurrentVersion = 2;

        /// <summary>
        /// 配置格式版本号。
        /// </summary>
        public int Version { get; set; } = CurrentVersion;

        /// <summary>
        /// LinkStudio 全局设置（外观主题与应用运行日志）。
        /// </summary>
        public StudioConfig Studio { get; set; } = new();

        /// <summary>
        /// 串口连接配置。
        /// </summary>
        public SerialPortConfig Connection { get; set; } = new();

        /// <summary>
        /// 串口接收区与串口日志设置。
        /// </summary>
        public ReceiveConfig Receive { get; set; } = new();

        /// <summary>
        /// 发送区设置。
        /// </summary>
        public SendConfig Send { get; set; } = new();

        /// <summary>
        /// USB HID 设备配置（记住上次连接的设备码与自动重连偏好）。
        /// </summary>
        public HidConfig Hid { get; set; } = new();

        /// <summary>
        /// 蓝牙 BLE 调试工作台配置（窗口弹出偏好、收藏与置顶设备）。
        /// </summary>
        public BleConfig Ble { get; set; } = new();

        /// <summary>
        /// 预设发送项集合。
        /// </summary>
        public List<SendPresetConfig> SendPreset { get; set; } = new();

        public static readonly string DefaultAppLogRelativePath = Path.Combine("logs", "app");
        public static readonly string DefaultSerialLogRelativePath = Path.Combine("logs", "serial");
        public static readonly string DefaultUpdateDownloadRelativePath = "updates";

        /// <summary>
        /// 将相对路径按当前程序目录解析为绝对路径；若已是自定义绝对路径则原样返回。
        /// </summary>
        public static string ResolvePortablePath(string? path, string defaultRelativePath)
        {
            var effective = string.IsNullOrWhiteSpace(path) ? defaultRelativePath : path.Trim();
            return Path.IsPathRooted(effective)
                ? effective
                : Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, effective));
        }

        /// <summary>
        /// 规范化日志目录：若旧版 settings.json 中写死了当前程序目录或其他 LinkStudio-v* 便携版目录的默认 logs 子目录，
        /// 自动转为相对路径（logs\serial / logs\app），确保升级或拷贝 config 后日志始终落盘到当前程序目录。
        /// </summary>
        public static string NormalizePortableLogPath(string? path, string defaultRelativePath)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return defaultRelativePath;
            }

            var trimmed = path.Trim();
            if (!Path.IsPathRooted(trimmed))
            {
                return trimmed;
            }

            var suffix = Path.DirectorySeparatorChar + defaultRelativePath;
            var altSuffix = Path.AltDirectorySeparatorChar + defaultRelativePath.Replace(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var trimmedNoEnd = trimmed.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

            if (trimmedNoEnd.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) ||
                trimmedNoEnd.EndsWith(altSuffix, StringComparison.OrdinalIgnoreCase))
            {
                var rootPart = trimmedNoEnd[..^suffix.Length].TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                var currentBase = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                var rootFolderName = Path.GetFileName(rootPart);

                if (string.Equals(rootPart, currentBase, StringComparison.OrdinalIgnoreCase) ||
                    rootFolderName.StartsWith("LinkStudio-v", StringComparison.OrdinalIgnoreCase))
                {
                    return defaultRelativePath;
                }
            }

            return trimmed;
        }

        /// <summary>
        /// 创建一份完整的默认配置。
        /// </summary>
        public static AppsSettings CreateDefault()
        {
            var settings = new AppsSettings
            {
                Version = CurrentVersion,
                Studio = new StudioConfig
                {
                    Theme = "Light",
                    AutoSaveAppLogOnStartup = true,
                    AppLogDirectory = DefaultAppLogRelativePath,
                    AutoCleanupAppLogs = false,
                    AppLogRetentionDays = 7,
                    UpdateMode = nameof(AppUpdateMode.NotifyOnly),
                    IncludePrereleaseUpdates = false,
                    UpdateDownloadDirectory = DefaultUpdateDownloadRelativePath
                },
                Connection = new SerialPortConfig
                {
                    PortName = string.Empty,
                    BaudRate = 1000000,
                    DataBits = 8,
                    StopBits = StopBits.One,
                    Parity = Parity.None,
                    FlowControl = Handshake.None
                },
                Receive = new ReceiveConfig
                {
                    FontSize = 16,
                    DisplayMode = "Utf8",
                    ShowTimestamp = true,
                    ShowDateInTimestamp = false,
                    ShowDirection = false,
                    ShowPayload = true,
                    SplitByNewLine = true,
                    IsAutoScroll = true,
                    DoubleClearClearsFilters = false,
                    MaxDisplayLines = 500,
                    AutoSaveSerialLogOnOpen = false,
                    SerialLogDirectory = DefaultSerialLogRelativePath,
                    SerialLogFormat = ".log",
                    AutoCleanupSerialLogs = false,
                    SerialLogRetentionDays = 7
                },
                Send = new SendConfig
                {
                    IsHex = false,
                    AppendCr = false,
                    AppendLf = false,
                    EnterToSend = true
                }
            };

            settings.SendPreset.Add(new SendPresetConfig
            {
                Id = 1,
                Name = "AT 测试",
                Text = "AT",
                Interval = 1000,
                IsHex = false,
                AppendCr = true,
                AppendLf = true,
                IsSelectedForCycle = false
            });
            settings.SendPreset.Add(new SendPresetConfig
            {
                Id = 2,
                Name = "HEX 心跳",
                Text = "AA 55 01 00",
                Interval = 1000,
                IsHex = true,
                AppendCr = false,
                AppendLf = false,
                IsSelectedForCycle = false
            });

            return settings;
        }
    }

    /// <summary>
    /// 应用更新策略：关闭自动检查、仅提示新版本、或自动后台下载等待一键重启更新。
    /// </summary>
    public enum AppUpdateMode
    {
        Disabled = 0,
        NotifyOnly = 1,
        AutoDownload = 2
    }

    /// <summary>
    /// LinkStudio 全局配置。
    /// </summary>
    public class StudioConfig
    {
        public string Theme { get; set; } = "Light";
        public bool AutoSaveAppLogOnStartup { get; set; } = true;
        public string AppLogDirectory { get; set; } = AppsSettings.DefaultAppLogRelativePath;
        public bool AutoCleanupAppLogs { get; set; }
        public int AppLogRetentionDays { get; set; } = 7;
        public string UpdateMode { get; set; } = nameof(AppUpdateMode.NotifyOnly);
        public bool IncludePrereleaseUpdates { get; set; }
        public string UpdateDownloadDirectory { get; set; } = AppsSettings.DefaultUpdateDownloadRelativePath;
        public double? WindowWidth { get; set; }
        public double? WindowHeight { get; set; }
        public double? WindowLeft { get; set; }
        public double? WindowTop { get; set; }
        public bool WindowMaximized { get; set; }
        public WindowBoundsConfig? PresetWindowBounds { get; set; }
        public WindowBoundsConfig? FilterWindowBounds { get; set; }
        public WindowBoundsConfig? BleWindowBounds { get; set; }
        public string LastTerminalMode { get; set; } = "Serial";
    }

    /// <summary>
    /// 独立子窗体（预设发送窗、搜索过滤窗）的位置与尺寸记忆。
    /// </summary>
    public sealed class WindowBoundsConfig
    {
        public double Left { get; set; }
        public double Top { get; set; }
        public double Width { get; set; }
        public double Height { get; set; }
    }

    /// <summary>
    /// 串口接收区显示与串口数据日志设置。
    /// </summary>
    public class ReceiveConfig
    {
        public bool IsAutoScroll { get; set; } = true;
        public bool DoubleClearClearsFilters { get; set; }
        public int FontSize { get; set; } = 16;
        public string DisplayMode { get; set; } = "Utf8";
        public bool ShowTimestamp { get; set; } = true;
        public bool ShowDateInTimestamp { get; set; }
        public bool ShowDirection { get; set; } = false;
        public bool ShowPayload { get; set; } = true;
        public bool SplitByNewLine { get; set; } = true;
        public int MaxDisplayLines { get; set; } = 500;
        public bool AutoSaveSerialLogOnOpen { get; set; }
        public string SerialLogDirectory { get; set; } = AppsSettings.DefaultSerialLogRelativePath;
        public string SerialLogFormat { get; set; } = ".log";
        public bool AutoCleanupSerialLogs { get; set; }
        public int SerialLogRetentionDays { get; set; } = 7;
    }

    /// <summary>
    /// 发送区设置。
    /// </summary>
    public class SendConfig
    {
        public bool IsHex { get; set; }
        public bool AppendCr { get; set; }
        public bool AppendLf { get; set; }
        public bool EnterToSend { get; set; } = true;
    }

    /// <summary>
    /// USB HID 设备持久化配置。
    /// </summary>
    public class HidConfig
    {
        public string LastDevicePath { get; set; } = string.Empty;
        public string LastVidPid { get; set; } = string.Empty;
        public string ReportIdHex { get; set; } = "00";
        public bool TrimTrailingZeros { get; set; }
        public bool AutoReconnect { get; set; } = true;
    }

    /// <summary>
    /// 蓝牙 BLE 调试工作台持久化配置。
    /// </summary>
    public class BleConfig
    {
        public bool PopoutPreferred { get; set; }
        public List<BleFavoriteDeviceConfig> Favorites { get; set; } = new();
        public List<string> PinnedAddresses { get; set; } = new();
    }

    /// <summary>
    /// 已收藏的 BLE 设备条目（支持按 MAC 或按设备名匹配，兼容安卓/iOS 随机 MAC 设备）。
    /// </summary>
    public class BleFavoriteDeviceConfig
    {
        public string Address { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public bool IsPinned { get; set; }
        public bool MatchByName { get; set; }
    }

    /// <summary>
    /// 预设发送项。
    /// </summary>
    public class SendPresetConfig
    {
        public int Id { get; set; }
        public string Name { get; set; } = string.Empty;
        public string Text { get; set; } = string.Empty;
        public int Interval { get; set; } = 1000;
        public bool IsHex { get; set; }
        public bool AppendCr { get; set; }
        public bool AppendLf { get; set; }
        public bool IsSelectedForCycle { get; set; }
    }
}
