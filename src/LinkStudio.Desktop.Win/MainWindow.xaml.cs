using System.ComponentModel;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shell;
using LinkStudio.Core;
using LinkStudio.Core.Ble;
using LinkStudio.Core.Services;
using LinkStudio.Core.Services.Interfaces;
using LinkStudio.Core.Workspaces;
using LinkStudio.Desktop.Win.Ble;
using LinkStudio.Desktop.Win.Services;
using LinkStudio.UI.Services;
using LinkStudio.UI.State;
using Microsoft.Extensions.DependencyInjection;

namespace LinkStudio.Desktop.Win;

/// <summary>
/// LinkStudio Windows 桌面端主窗口：采用 WindowChrome 无边框自定义标题栏承载 BlazorWebView。
/// </summary>
public partial class MainWindow : Window
{
    private readonly IFilterWindowService _filterWindowService;
    private readonly IPresetWindowService _presetWindowService;
    private readonly IDetachedWindowService _detachedWindowService;
    private readonly IBleWindowService _bleWindowService;
    private readonly BleSessionHub _bleSessionHub;
    private readonly WindowsDeviceChangeMonitor _deviceChangeMonitor;
    private readonly WindowsAppUpdateService _appUpdateService;
    private readonly WorkbenchSettings _workbenchSettings;
    private readonly IAppsSettingsService _settingsService;
    private readonly TerminalSessionHub _sessionHub;
    private readonly WorkspaceChannelManager _workspaceChannels;
    private readonly WorkspaceStateService _workspaceState;
    private readonly ImageSource _idleIcon;
    private readonly ImageSource _connectedIcon;
    private readonly ImageSource _connectedOverlayIcon;
    private bool _lastIconConnected;

    public MainWindow()
    {
        _deviceChangeMonitor = new WindowsDeviceChangeMonitor();
        _appUpdateService = new WindowsAppUpdateService();

        var serviceCollection = new ServiceCollection();
        serviceCollection.AddWpfBlazorWebView();
        serviceCollection.AddSingleton<IFolderPickerService, WindowsFolderPickerService>();
        serviceCollection.AddSingleton<IFilePickerService, WindowsFilePickerService>();
        serviceCollection.AddSingleton<IFilterWindowService, WindowsFilterWindowService>();
        serviceCollection.AddSingleton<IPresetWindowService, WindowsPresetWindowService>();
        serviceCollection.AddSingleton<IDetachedWindowService, WindowsDetachedWindowService>();
        serviceCollection.AddSingleton<IBleBackend, WinRtBleBackend>();
        serviceCollection.AddSingleton<BleSessionHub>();
        serviceCollection.AddSingleton<IBleWindowService, WindowsBleWindowService>();
        serviceCollection.AddSingleton<IDeviceChangeMonitor>(_deviceChangeMonitor);
        serviceCollection.AddSingleton<IAppUpdateService>(_appUpdateService);
        serviceCollection.AddSingleton<IAppsSettingsService>(_ => new AppsSettingsService());
        serviceCollection.AddSingleton<IWorkspaceStore>(_ => new JsonWorkspaceStore());
        serviceCollection.AddSingleton<WorkbenchSettings>();
        serviceCollection.AddSingleton<TerminalSessionHub>();
        serviceCollection.AddSingleton<WorkspaceChannelManager>();
        serviceCollection.AddSingleton<WorkspaceStateService>();

        var serviceProvider = serviceCollection.BuildServiceProvider();
        _filterWindowService = serviceProvider.GetRequiredService<IFilterWindowService>();
        _presetWindowService = serviceProvider.GetRequiredService<IPresetWindowService>();
        _detachedWindowService = serviceProvider.GetRequiredService<IDetachedWindowService>();
        _bleWindowService = serviceProvider.GetRequiredService<IBleWindowService>();
        _bleSessionHub = serviceProvider.GetRequiredService<BleSessionHub>();
        _workbenchSettings = serviceProvider.GetRequiredService<WorkbenchSettings>();
        _settingsService = serviceProvider.GetRequiredService<IAppsSettingsService>();
        _sessionHub = serviceProvider.GetRequiredService<TerminalSessionHub>();
        _workspaceChannels = serviceProvider.GetRequiredService<WorkspaceChannelManager>();
        _workspaceState = serviceProvider.GetRequiredService<WorkspaceStateService>();

        // 必须在 InitializeComponent() 之前把 DI 容器放入窗口 Resources：
        // XAML 解析器实例化 BlazorWebView 时会立刻查找 {DynamicResource services}。
        Resources.Add("services", serviceProvider);

        InitializeComponent();
        _idleIcon = BitmapFrame.Create(new Uri("pack://application:,,,/Assets/linkstudio.ico", UriKind.Absolute));
        _connectedIcon = BitmapFrame.Create(new Uri("pack://application:,,,/Assets/linkstudio-connected.ico", UriKind.Absolute));
        _connectedOverlayIcon = CreateConnectedOverlayIcon();
        Icon = _idleIcon;
        TaskbarItemInfo = new TaskbarItemInfo();

        Title = $"{LinkStudioMetadata.AppName} {LinkStudioMetadata.DisplayVersion}";
        VersionText.Text = LinkStudioMetadata.DisplayVersion;

        ApplyTitleBarTheme(_workbenchSettings.Studio.Theme);
        _workbenchSettings.Changed += HandleWorkbenchSettingsChanged;
        _sessionHub.ConnectionStateChanged += HandleConnectionStateChanged;
        _workspaceChannels.ConnectionStateChanged += HandleConnectionStateChanged;
        UpdateTaskbarConnectionIcon();

        StateChanged += (_, _) => SyncWindowStateChrome();
        Loaded += HandleWindowLoaded;
        Closing += HandleWindowClosing;

        // 挂载 Win32 WM_DEVICECHANGE 监听，插拔 USB 串口自动刷新列表。
        _deviceChangeMonitor.Attach(this);

        // 主窗口关闭时同步关闭所有独立子窗口、释放热插拔监听并主动断开主终端及所有画板设备句柄。
        Closed += (_, _) =>
        {
            _workbenchSettings.Changed -= HandleWorkbenchSettingsChanged;
            _sessionHub.ConnectionStateChanged -= HandleConnectionStateChanged;
            _workspaceChannels.ConnectionStateChanged -= HandleConnectionStateChanged;
            _filterWindowService.Close();
            _presetWindowService.Close();
            _detachedWindowService.CloseAll();
            _bleWindowService.Close();
            _deviceChangeMonitor.Dispose();
            _appUpdateService.Dispose();
            _ = _workspaceState.FlushPendingSavesAsync();
            _ = _sessionHub.CloseActiveDeviceAsync();
            _ = _workspaceChannels.DisposeAsync();
            _ = _bleSessionHub.DisposeAsync();
        };
    }

    private void HandleConnectionStateChanged()
    {
        if (Dispatcher.CheckAccess())
        {
            UpdateTaskbarConnectionIcon();
        }
        else
        {
            _ = Dispatcher.BeginInvoke(UpdateTaskbarConnectionIcon);
        }
    }

    private void UpdateTaskbarConnectionIcon()
    {
        var connected = _sessionHub.IsDeviceOpen || _workspaceChannels.HasAnyConnected;
        if (connected == _lastIconConnected && Icon is not null)
        {
            return;
        }

        _lastIconConnected = connected;
        Icon = connected ? _connectedIcon : _idleIcon;
        if (TaskbarItemInfo is not null)
        {
            // Windows 11 任务栏经常缓存 exe 主图标而忽略运行时 Window.Icon 切换，
            // 通过标准 TaskbarItemInfo.Overlay (ITaskbarList3::SetOverlayIcon) 可稳定显示/隐藏连接绿灯。
            TaskbarItemInfo.Overlay = connected ? _connectedOverlayIcon : null;
            TaskbarItemInfo.Description = connected ? "LinkStudio（已连接）" : "LinkStudio";
        }
    }

    private static ImageSource CreateConnectedOverlayIcon()
    {
        var group = new DrawingGroup();
        // 透明 16x16 画布占位，确保绿灯居中偏右下、尺寸清晰。
        group.Children.Add(new GeometryDrawing(Brushes.Transparent, null, new RectangleGeometry(new Rect(0, 0, 16, 16))));
        var outerPen = new Pen(Brushes.White, 2.0);
        outerPen.Freeze();
        var greenBrush = new SolidColorBrush(Color.FromRgb(0x22, 0xC5, 0x5E));
        greenBrush.Freeze();
        group.Children.Add(new GeometryDrawing(greenBrush, outerPen, new EllipseGeometry(new Point(8, 8), 6.2, 6.2)));
        group.Freeze();

        var drawingImage = new DrawingImage(group);
        drawingImage.Freeze();
        return drawingImage;
    }

    private async void HandleWindowLoaded(object sender, RoutedEventArgs e)
    {
        try
        {
            var loaded = await _settingsService.LoadSettingsAsync();
            RestoreWindowBounds(loaded.Studio.WindowWidth, loaded.Studio.WindowHeight, loaded.Studio.WindowLeft, loaded.Studio.WindowTop, loaded.Studio.WindowMaximized);
            if (Enum.TryParse<AppTheme>(loaded.Studio.Theme, ignoreCase: true, out var theme))
            {
                ApplyTitleBarTheme(theme);
            }
        }
        catch (Exception error)
        {
            Serilog.Log.Warning(error, "恢复主窗口尺寸与位置失败");
        }
    }

    private void HandleWindowClosing(object? sender, CancelEventArgs e)
    {
        try
        {
            var bounds = WindowState == WindowState.Normal
                ? new Rect(Left, Top, Width, Height)
                : RestoreBounds;

            if (bounds.Width >= MinWidth && bounds.Height >= MinHeight)
            {
                _workbenchSettings.Studio.WindowWidth = Math.Round(bounds.Width);
                _workbenchSettings.Studio.WindowHeight = Math.Round(bounds.Height);
                _workbenchSettings.Studio.WindowLeft = Math.Round(bounds.Left);
                _workbenchSettings.Studio.WindowTop = Math.Round(bounds.Top);
            }

            _workbenchSettings.Studio.WindowMaximized = WindowState == WindowState.Maximized;
            _ = _settingsService.SaveSettingsAsync(_workbenchSettings.ToAppsSettings());
        }
        catch (Exception error)
        {
            Serilog.Log.Warning(error, "保存主窗口尺寸与位置失败");
        }
    }

    private void RestoreWindowBounds(double? width, double? height, double? left, double? top, bool maximized)
    {
        if (width is double w && height is double h && w >= MinWidth && h >= MinHeight)
        {
            Width = Math.Min(w, SystemParameters.VirtualScreenWidth);
            Height = Math.Min(h, SystemParameters.VirtualScreenHeight);
        }

        if (left is double x && top is double y)
        {
            // 多屏拔出副屏时做越界保护，确保窗口标题栏始终位于可见虚拟桌面内。
            var minX = SystemParameters.VirtualScreenLeft;
            var minY = SystemParameters.VirtualScreenTop;
            var maxX = minX + SystemParameters.VirtualScreenWidth - 160;
            var maxY = minY + SystemParameters.VirtualScreenHeight - 80;
            if (x >= minX - 40 && x <= maxX && y >= minY && y <= maxY)
            {
                WindowStartupLocation = WindowStartupLocation.Manual;
                Left = x;
                Top = y;
            }
        }

        if (maximized)
        {
            WindowState = WindowState.Maximized;
        }

        SyncWindowStateChrome();
    }

    private void HandleWorkbenchSettingsChanged()
    {
        Dispatcher.InvokeAsync(() => ApplyTitleBarTheme(_workbenchSettings.Studio.Theme));
    }

    private void ApplyTitleBarTheme(AppTheme theme)
    {
        var (bg, border, fg, mutedFg, accent, hoverBg) = theme switch
        {
            AppTheme.WarmPaper => ("#F0EBE1", "#E4DDD0", "#2B2620", "#62584C", "#C26D2D", "#E7E0D3"),
            AppTheme.SageEye => ("#E4EFE6", "#D1E0D4", "#1E2E24", "#486051", "#1F7A54", "#DAE8DD"),
            AppTheme.MistBlue => ("#E6EFF7", "#D4E1EC", "#1B2A3A", "#4D6278", "#0284C7", "#DCE8F2"),
            AppTheme.LavenderMist => ("#EFEAF8", "#DDD4EC", "#251E36", "#5A4F73", "#7C3AED", "#E5DDF3"),
            AppTheme.SakuraBlush => ("#F7EBF0", "#EAD5DD", "#331F28", "#6B4E5B", "#DB2777", "#F0DCE4"),
            AppTheme.MintBreeze => ("#E4F3EF", "#CCE3DD", "#1A2F2B", "#486660", "#0D9488", "#D8ECE7"),
            AppTheme.SepiaPaper => ("#EAE1D0", "#DDD1BC", "#342B22", "#685A4B", "#B45309", "#E1D6C2"),
            AppTheme.ForestDark => ("#22282B", "#3A454B", "#DCE5E0", "#9EAEA6", "#68B89A", "#333D42"),
            AppTheme.SlateDark => ("#161A22", "#2D3647", "#E2E8F0", "#94A3B8", "#60A5FA", "#283040"),
            AppTheme.Midnight => ("#090C11", "#1E2736", "#E6EDF3", "#98A6B8", "#38BDF8", "#1A2230"),
            _ => ("#F1F5F9", "#E2E8F0", "#0F172A", "#475569", "#2563EB", "#E2E8F0")
        };

        var bgBrush = CreateBrush(bg);
        Resources["TitleBarBg"] = bgBrush;
        Resources["TitleBarBorder"] = CreateBrush(border);
        Resources["TitleBarFg"] = CreateBrush(fg);
        Resources["TitleBarMutedFg"] = CreateBrush(mutedFg);
        Resources["TitleBarAccent"] = CreateBrush(accent);
        Resources["TitleBarHoverBg"] = CreateBrush(hoverBg);
        Background = bgBrush;
        UpdatePinButtonVisual();
    }

    private static SolidColorBrush CreateBrush(string hex)
    {
        var brush = (SolidColorBrush)new BrushConverter().ConvertFromString(hex)!;
        brush.Freeze();
        return brush;
    }

    private void SyncWindowStateChrome()
    {
        var isMax = WindowState == WindowState.Maximized;
        // 非最大化时左/右/下保留 4px 外框让 WindowChrome 露出缩放命中区（避免被 WebView2 HWND 吞掉）；
        // 最大化时补齐 7px 系统外扩边框并隐藏 1px 描边。
        RootChromeBorder.Padding = isMax ? new Thickness(7) : new Thickness(4, 0, 4, 4);
        RootChromeBorder.BorderThickness = isMax ? new Thickness(0) : new Thickness(1);
        MaximizeButton.Content = isMax ? "\uE923" : "\uE922";
        MaximizeButton.ToolTip = isMax ? "还原" : "最大化";
    }

    private void UpdatePinButtonVisual()
    {
        if (Topmost)
        {
            // 已置顶：图钉竖直向下钉住，填充主题强调色并带淡色胶囊底。
            PinRotate.Angle = 0;
            var accent = (SolidColorBrush)Resources["TitleBarAccent"];
            PinIconPath.Stroke = accent;
            PinIconPath.Fill = accent;
            var softBg = new SolidColorBrush(Color.FromArgb(38, accent.Color.R, accent.Color.G, accent.Color.B));
            softBg.Freeze();
            PinButton.Background = softBg;
            PinButton.ToolTip = "已置顶（点击取消）";
        }
        else
        {
            // 未置顶：图钉横卧，空心淡灰。
            PinRotate.Angle = 90;
            PinIconPath.Stroke = (Brush)Resources["TitleBarMutedFg"];
            PinIconPath.Fill = Brushes.Transparent;
            PinButton.Background = Brushes.Transparent;
            PinButton.ToolTip = "窗口置顶";
        }
    }

    private void OnPinClick(object sender, RoutedEventArgs e)
    {
        Topmost = !Topmost;
        UpdatePinButtonVisual();
    }

    private void OnMinimizeClick(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void OnMaximizeClick(object sender, RoutedEventArgs e)
        => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();
}
