using System.IO.Ports;
using LinkStudio.Core.Models;
using LinkStudio.Core.Services;

namespace LinkStudio.UI.State
{
    /// <summary>
    /// 串口终端接收区的文本显示模式（精简为 UTF-8 中文 / HEX 两档）。
    /// </summary>
    public enum TerminalDisplayMode
    {
        Utf8,
        Hex
    }

    /// <summary>
    /// 界面外观主题（包含亮色、淡色系、清淡护眼与柔和暗色共 11 套）。
    /// </summary>
    public enum AppTheme
    {
        Light,
        WarmPaper,
        SageEye,
        MistBlue,
        LavenderMist,
        SakuraBlush,
        MintBreeze,
        SepiaPaper,
        ForestDark,
        SlateDark,
        Midnight
    }

    /// <summary>
    /// LinkStudio 全局设置（由左下角「设置」页管理：仅放真正属于整个软件的配置）。
    /// </summary>
    public sealed class StudioSettings
    {
        public AppTheme Theme { get; set; } = AppTheme.Light;

        // 应用运行日志（Serilog 诊断与故障记录，独立于串口收发数据日志）
        public bool AutoSaveAppLogOnStartup { get; set; } = true;
        public string AppLogDirectory { get; set; } = AppsSettings.DefaultAppLogRelativePath;
        public bool AutoCleanupAppLogs { get; set; }
        public int AppLogRetentionDays { get; set; } = LogRetentionCleaner.DefaultRetentionDays;

        // 应用更新策略（关闭自动检查 / 仅提示新版本 / 自动下载更新）、尝鲜版通道与更新包下载目录
        public AppUpdateMode UpdateMode { get; set; } = AppUpdateMode.NotifyOnly;
        public bool IncludePrereleaseUpdates { get; set; }
        public string UpdateDownloadDirectory { get; set; } = AppsSettings.DefaultUpdateDownloadRelativePath;

        public string GetResolvedUpdateDownloadDirectory() =>
            AppsSettings.ResolvePortablePath(UpdateDownloadDirectory, AppsSettings.DefaultUpdateDownloadRelativePath);

        public string GetResolvedAppLogDirectory() =>
            AppsSettings.ResolvePortablePath(AppLogDirectory, AppsSettings.DefaultAppLogRelativePath);

        // 桌面端主窗口尺寸与位置记忆
        public double? WindowWidth { get; set; }
        public double? WindowHeight { get; set; }
        public double? WindowLeft { get; set; }
        public double? WindowTop { get; set; }
        public bool WindowMaximized { get; set; }
        public WindowBoundsConfig? PresetWindowBounds { get; set; }
        public WindowBoundsConfig? FilterWindowBounds { get; set; }
        public WindowBoundsConfig? BleWindowBounds { get; set; }

        // 记住终端上次停留的设备模式页（Serial / UsbHid / VirtualMcu / LogReplay）
        public string LastTerminalMode { get; set; } = "Serial";
    }

    /// <summary>
    /// 串口终端工作区专属设置（由串口终端右上角设置抽屉管理）。
    /// </summary>
    public sealed class SerialWorkspaceSettings
    {
        // 串口连接与高级参数
        public string LastPortName { get; set; } = string.Empty;
        public int DefaultBaudRate { get; set; } = 1_000_000;
        public int DataBits { get; set; } = 8;
        public StopBits StopBits { get; set; } = StopBits.One;
        public Parity Parity { get; set; } = Parity.None;
        public Handshake FlowControl { get; set; } = Handshake.None;
        public bool DtrEnable { get; set; } = true;
        public bool RtsEnable { get; set; } = true;

        // 串口终端显示与列控制
        public int FontSizePx { get; set; } = 16;
        public TerminalDisplayMode DisplayMode { get; set; } = TerminalDisplayMode.Utf8;
        public bool ShowTimestamp { get; set; } = true;
        public bool ShowDateInTimestamp { get; set; }
        public bool ShowDirection { get; set; } = false;
        public bool ShowPayload { get; set; } = true;
        public bool SplitByNewLine { get; set; } = true;
        public bool AutoScroll { get; set; } = true;
        public bool DoubleClearClearsFilters { get; set; }
        public int MaxDisplayLines { get; set; } = 500;

        public string GetTimestampFormat() => ShowDateInTimestamp ? "yyyy-MM-dd HH:mm:ss.fff" : "HH:mm:ss.fff";

        // 串口发送与快捷键行为
        public bool EnterToSend { get; set; } = true;
        public bool SendAsHex { get; set; }
        public bool AppendCr { get; set; }
        public bool AppendLf { get; set; }

        // 串口收发数据日志（与全局应用运行日志完全独立）
        public bool AutoSaveSerialLogOnOpen { get; set; }
        public string SerialLogDirectory { get; set; } = AppsSettings.DefaultSerialLogRelativePath;
        public string SerialLogFormat { get; set; } = ".log";
        public bool AutoCleanupSerialLogs { get; set; }
        public int SerialLogRetentionDays { get; set; } = LogRetentionCleaner.DefaultRetentionDays;

        public string GetResolvedSerialLogDirectory() =>
            AppsSettings.ResolvePortablePath(SerialLogDirectory, AppsSettings.DefaultSerialLogRelativePath);

        // USB HID 记住上次设备与自动重连设置
        public string LastHidDevicePath { get; set; } = string.Empty;
        public string LastHidVidPid { get; set; } = string.Empty;
        public string HidReportIdHex { get; set; } = "00";
        public bool HidTrimTrailingZeros { get; set; }
        public bool HidAutoReconnect { get; set; } = true;
    }

    /// <summary>
    /// 蓝牙 BLE 调试工作区偏好设置（独立窗口弹出记忆、收藏列表与置顶列表）。
    /// </summary>
    public sealed class BleWorkspaceSettings
    {
        public bool PopoutPreferred { get; set; }
        public List<BleFavoriteDeviceConfig> Favorites { get; set; } = [];
        public List<string> PinnedAddresses { get; set; } = [];

        public bool IsFavorite(string addressText, string? name = null) =>
            FindFavoriteIndex(addressText, name) >= 0;

        public int FindFavoriteIndex(string addressText, string? name = null)
        {
            var normalizedAddr = addressText?.Trim() ?? string.Empty;
            var normalizedName = name?.Trim() ?? string.Empty;
            for (var i = 0; i < Favorites.Count; i++)
            {
                var f = Favorites[i];
                if (f.MatchByName)
                {
                    if (!string.IsNullOrEmpty(normalizedName) &&
                        string.Equals(f.Name, normalizedName, StringComparison.OrdinalIgnoreCase))
                    {
                        return i;
                    }
                }
                else if (!string.IsNullOrEmpty(normalizedAddr) &&
                         string.Equals(f.Address, normalizedAddr, StringComparison.OrdinalIgnoreCase))
                {
                    return i;
                }
            }

            return -1;
        }

        public bool IsPinnedInAll(string addressText) =>
            PinnedAddresses.Any(a => string.Equals(a, addressText, StringComparison.OrdinalIgnoreCase));

        public void ToggleFavorite(string addressText, string? displayName, bool preferMatchByName = false)
        {
            var normalized = addressText.Trim().ToUpperInvariant();
            var cleanName = string.IsNullOrWhiteSpace(displayName) ? string.Empty : displayName.Trim();
            var idx = FindFavoriteIndex(normalized, cleanName);
            if (idx >= 0)
            {
                Favorites.RemoveAt(idx);
            }
            else
            {
                Favorites.Add(new BleFavoriteDeviceConfig
                {
                    Address = normalized,
                    Name = cleanName,
                    IsPinned = false,
                    MatchByName = preferMatchByName && !string.IsNullOrEmpty(cleanName)
                });
            }
        }

        public void RemoveFavorite(BleFavoriteDeviceConfig fav)
        {
            Favorites.Remove(fav);
        }

        public void ToggleFavoriteMatchMode(BleFavoriteDeviceConfig fav)
        {
            if (!fav.MatchByName && string.IsNullOrWhiteSpace(fav.Name))
            {
                return;
            }

            fav.MatchByName = !fav.MatchByName;
        }

        public void UpdateFavoriteLiveInfo(BleFavoriteDeviceConfig fav, string? liveAddress, string? liveName)
        {
            if (!string.IsNullOrWhiteSpace(liveAddress))
            {
                fav.Address = liveAddress.Trim().ToUpperInvariant();
            }

            if (!string.IsNullOrWhiteSpace(liveName))
            {
                fav.Name = liveName.Trim();
            }
        }

        public void ToggleFavoritePin(BleFavoriteDeviceConfig fav)
        {
            fav.IsPinned = !fav.IsPinned;
        }

        public void TogglePinInAll(string addressText)
        {
            var normalized = addressText.Trim().ToUpperInvariant();
            var idx = PinnedAddresses.FindIndex(a => string.Equals(a, normalized, StringComparison.OrdinalIgnoreCase));
            if (idx >= 0)
            {
                PinnedAddresses.RemoveAt(idx);
            }
            else
            {
                PinnedAddresses.Add(normalized);
            }
        }
    }

    /// <summary>
    /// 运行时共享设置容器：Studio 全局设置与串口工作区设置严格分离，并与 Core 的 AppsSettings 双向同步。
    /// </summary>
    public sealed class WorkbenchSettings
    {
        public const int SliderMinFontSize = 10;
        public const int SliderMaxFontSize = 30;
        public const int InputMinFontSize = 7;
        public const int InputMaxFontSize = 40;

        public StudioSettings Studio { get; } = new();
        public SerialWorkspaceSettings Serial { get; } = new();
        public BleWorkspaceSettings Ble { get; } = new();
        public List<SendPresetConfig> SendPresets { get; private set; } = AppsSettings.CreateDefault().SendPreset;

        public event Action? Changed;

        public void SetFontSize(int size)
        {
            var clamped = Math.Clamp(size, InputMinFontSize, InputMaxFontSize);
            if (Serial.FontSizePx != clamped)
            {
                Serial.FontSizePx = clamped;
                NotifyChanged();
            }
        }

        public string GetThemeKey() => Studio.Theme switch
        {
            AppTheme.WarmPaper => "warm",
            AppTheme.SageEye => "sage",
            AppTheme.MistBlue => "mist",
            AppTheme.LavenderMist => "lavender",
            AppTheme.SakuraBlush => "sakura",
            AppTheme.MintBreeze => "mint",
            AppTheme.SepiaPaper => "sepia",
            AppTheme.ForestDark => "forest",
            AppTheme.SlateDark => "slate",
            AppTheme.Midnight => "midnight",
            _ => "light"
        };

        public SerialPortConfig CreateSerialConfig(string portName, int baudRate)
        {
            return new SerialPortConfig
            {
                PortName = portName,
                BaudRate = baudRate,
                DataBits = Serial.DataBits,
                StopBits = Serial.StopBits,
                Parity = Serial.Parity,
                FlowControl = Serial.FlowControl,
                DtrEnable = Serial.DtrEnable,
                RtsEnable = Serial.RtsEnable
            };
        }

        public SerialLogOptions CreateSerialLogOptions(IReadOnlyList<ISerialLogColumn>? extraColumns = null)
        {
            return new SerialLogOptions(
                IsBinary: string.Equals(Serial.SerialLogFormat, ".bin", StringComparison.OrdinalIgnoreCase),
                ShowTimestamp: Serial.ShowTimestamp,
                ShowDirection: Serial.ShowDirection,
                ShowPayload: Serial.ShowPayload,
                FormatPayloadAsHex: Serial.DisplayMode == TerminalDisplayMode.Hex,
                ExtraColumns: extraColumns,
                SplitByNewLine: Serial.SplitByNewLine,
                ShowDateInTimestamp: Serial.ShowDateInTimestamp);
        }

        public void ApplyFrom(AppsSettings source)
        {
            ArgumentNullException.ThrowIfNull(source);

            if (Enum.TryParse<AppTheme>(source.Studio.Theme, ignoreCase: true, out var theme))
            {
                Studio.Theme = theme;
            }

            Studio.AutoSaveAppLogOnStartup = source.Studio.AutoSaveAppLogOnStartup;
            if (!string.IsNullOrWhiteSpace(source.Studio.AppLogDirectory))
            {
                Studio.AppLogDirectory = source.Studio.AppLogDirectory;
            }

            Studio.AutoCleanupAppLogs = source.Studio.AutoCleanupAppLogs;
            Studio.AppLogRetentionDays = source.Studio.AppLogRetentionDays >= 1
                ? source.Studio.AppLogRetentionDays
                : LogRetentionCleaner.DefaultRetentionDays;

            Studio.UpdateMode = Enum.TryParse<AppUpdateMode>(source.Studio.UpdateMode, ignoreCase: true, out var parsedUpdateMode)
                ? parsedUpdateMode
                : AppUpdateMode.NotifyOnly;
            Studio.IncludePrereleaseUpdates = source.Studio.IncludePrereleaseUpdates;
            if (!string.IsNullOrWhiteSpace(source.Studio.UpdateDownloadDirectory))
            {
                Studio.UpdateDownloadDirectory = source.Studio.UpdateDownloadDirectory;
            }

            Studio.WindowWidth = source.Studio.WindowWidth;
            Studio.WindowHeight = source.Studio.WindowHeight;
            Studio.WindowLeft = source.Studio.WindowLeft;
            Studio.WindowTop = source.Studio.WindowTop;
            Studio.WindowMaximized = source.Studio.WindowMaximized;
            Studio.PresetWindowBounds = source.Studio.PresetWindowBounds;
            Studio.FilterWindowBounds = source.Studio.FilterWindowBounds;
            Studio.BleWindowBounds = source.Studio.BleWindowBounds;
            if (!string.IsNullOrWhiteSpace(source.Studio.LastTerminalMode))
            {
                Studio.LastTerminalMode = source.Studio.LastTerminalMode;
            }

            Serial.LastPortName = source.Connection.PortName ?? string.Empty;
            Serial.DefaultBaudRate = source.Connection.BaudRate > 0 ? source.Connection.BaudRate : 1_000_000;
            Serial.DataBits = source.Connection.DataBits;
            Serial.StopBits = source.Connection.StopBits;
            Serial.Parity = source.Connection.Parity;
            Serial.FlowControl = source.Connection.FlowControl;
            Serial.DtrEnable = source.Connection.DtrEnable;
            Serial.RtsEnable = source.Connection.RtsEnable;

            Serial.FontSizePx = Math.Clamp(source.Receive.FontSize, InputMinFontSize, InputMaxFontSize);
            if (Enum.TryParse<TerminalDisplayMode>(source.Receive.DisplayMode, ignoreCase: true, out var displayMode))
            {
                Serial.DisplayMode = displayMode;
            }

            Serial.ShowTimestamp = source.Receive.ShowTimestamp;
            Serial.ShowDateInTimestamp = source.Receive.ShowDateInTimestamp;
            Serial.ShowDirection = source.Receive.ShowDirection;
            Serial.ShowPayload = source.Receive.ShowPayload;
            Serial.SplitByNewLine = source.Receive.SplitByNewLine;
            Serial.AutoScroll = source.Receive.IsAutoScroll;
            Serial.DoubleClearClearsFilters = source.Receive.DoubleClearClearsFilters;
            Serial.MaxDisplayLines = source.Receive.MaxDisplayLines >= 50 ? source.Receive.MaxDisplayLines : 500;
            Serial.AutoSaveSerialLogOnOpen = source.Receive.AutoSaveSerialLogOnOpen;
            if (!string.IsNullOrWhiteSpace(source.Receive.SerialLogDirectory))
            {
                Serial.SerialLogDirectory = source.Receive.SerialLogDirectory;
            }

            Serial.SerialLogFormat = source.Receive.SerialLogFormat is ".bin" ? ".bin" : ".log";
            Serial.AutoCleanupSerialLogs = source.Receive.AutoCleanupSerialLogs;
            Serial.SerialLogRetentionDays = source.Receive.SerialLogRetentionDays >= 1
                ? source.Receive.SerialLogRetentionDays
                : LogRetentionCleaner.DefaultRetentionDays;

            Serial.SendAsHex = source.Send.IsHex;
            Serial.AppendCr = source.Send.AppendCr;
            Serial.AppendLf = source.Send.AppendLf;
            Serial.EnterToSend = source.Send.EnterToSend;

            if (source.Hid is not null)
            {
                Serial.LastHidDevicePath = source.Hid.LastDevicePath ?? string.Empty;
                Serial.LastHidVidPid = source.Hid.LastVidPid ?? string.Empty;
                Serial.HidReportIdHex = string.IsNullOrWhiteSpace(source.Hid.ReportIdHex) ? "00" : source.Hid.ReportIdHex;
                Serial.HidTrimTrailingZeros = source.Hid.TrimTrailingZeros;
                Serial.HidAutoReconnect = source.Hid.AutoReconnect;
            }

            if (source.Ble is not null)
            {
                Ble.PopoutPreferred = source.Ble.PopoutPreferred;
                Ble.Favorites = source.Ble.Favorites?
                    .Where(f => !string.IsNullOrWhiteSpace(f.Address) || !string.IsNullOrWhiteSpace(f.Name))
                    .Select(f => new BleFavoriteDeviceConfig
                    {
                        Address = f.Address?.Trim().ToUpperInvariant() ?? string.Empty,
                        Name = f.Name?.Trim() ?? string.Empty,
                        IsPinned = f.IsPinned,
                        MatchByName = f.MatchByName && !string.IsNullOrWhiteSpace(f.Name)
                    })
                    .ToList() ?? [];
                Ble.PinnedAddresses = source.Ble.PinnedAddresses?
                    .Where(a => !string.IsNullOrWhiteSpace(a))
                    .Select(a => a.Trim().ToUpperInvariant())
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList() ?? [];
            }

            SendPresets = source.SendPreset is { Count: > 0 }
                ? source.SendPreset
                : AppsSettings.CreateDefault().SendPreset;
        }

        public AppsSettings ToAppsSettings()
        {
            return new AppsSettings
            {
                Version = AppsSettings.CurrentVersion,
                Studio = new StudioConfig
                {
                    Theme = Studio.Theme.ToString(),
                    AutoSaveAppLogOnStartup = Studio.AutoSaveAppLogOnStartup,
                    AppLogDirectory = Studio.AppLogDirectory,
                    AutoCleanupAppLogs = Studio.AutoCleanupAppLogs,
                    AppLogRetentionDays = Studio.AppLogRetentionDays,
                    UpdateMode = Studio.UpdateMode.ToString(),
                    IncludePrereleaseUpdates = Studio.IncludePrereleaseUpdates,
                    UpdateDownloadDirectory = Studio.UpdateDownloadDirectory,
                    WindowWidth = Studio.WindowWidth,
                    WindowHeight = Studio.WindowHeight,
                    WindowLeft = Studio.WindowLeft,
                    WindowTop = Studio.WindowTop,
                    WindowMaximized = Studio.WindowMaximized,
                    PresetWindowBounds = Studio.PresetWindowBounds,
                    FilterWindowBounds = Studio.FilterWindowBounds,
                    BleWindowBounds = Studio.BleWindowBounds,
                    LastTerminalMode = Studio.LastTerminalMode
                },
                Connection = new SerialPortConfig
                {
                    PortName = Serial.LastPortName,
                    BaudRate = Serial.DefaultBaudRate,
                    DataBits = Serial.DataBits,
                    StopBits = Serial.StopBits,
                    Parity = Serial.Parity,
                    FlowControl = Serial.FlowControl,
                    DtrEnable = Serial.DtrEnable,
                    RtsEnable = Serial.RtsEnable
                },
                Receive = new ReceiveConfig
                {
                    FontSize = Serial.FontSizePx,
                    DisplayMode = Serial.DisplayMode.ToString(),
                    ShowTimestamp = Serial.ShowTimestamp,
                    ShowDateInTimestamp = Serial.ShowDateInTimestamp,
                    ShowDirection = Serial.ShowDirection,
                    ShowPayload = Serial.ShowPayload,
                    SplitByNewLine = Serial.SplitByNewLine,
                    IsAutoScroll = Serial.AutoScroll,
                    DoubleClearClearsFilters = Serial.DoubleClearClearsFilters,
                    MaxDisplayLines = Serial.MaxDisplayLines,
                    AutoSaveSerialLogOnOpen = Serial.AutoSaveSerialLogOnOpen,
                    SerialLogDirectory = Serial.SerialLogDirectory,
                    SerialLogFormat = Serial.SerialLogFormat,
                    AutoCleanupSerialLogs = Serial.AutoCleanupSerialLogs,
                    SerialLogRetentionDays = Serial.SerialLogRetentionDays
                },
                Send = new SendConfig
                {
                    IsHex = Serial.SendAsHex,
                    AppendCr = Serial.AppendCr,
                    AppendLf = Serial.AppendLf,
                    EnterToSend = Serial.EnterToSend
                },
                Hid = new HidConfig
                {
                    LastDevicePath = Serial.LastHidDevicePath,
                    LastVidPid = Serial.LastHidVidPid,
                    ReportIdHex = Serial.HidReportIdHex,
                    TrimTrailingZeros = Serial.HidTrimTrailingZeros,
                    AutoReconnect = Serial.HidAutoReconnect
                },
                Ble = new BleConfig
                {
                    PopoutPreferred = Ble.PopoutPreferred,
                    Favorites = Ble.Favorites
                        .Select(f => new BleFavoriteDeviceConfig
                        {
                            Address = f.Address,
                            Name = f.Name,
                            IsPinned = f.IsPinned,
                            MatchByName = f.MatchByName
                        })
                        .ToList(),
                    PinnedAddresses = Ble.PinnedAddresses.ToList()
                },
                SendPreset = SendPresets
            };
        }

        public void NotifyChanged() => Changed?.Invoke();
    }
}
