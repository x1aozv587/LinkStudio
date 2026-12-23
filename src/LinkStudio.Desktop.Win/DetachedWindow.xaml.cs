using System.Windows;
using System.Windows.Media;
using LinkStudio.UI;
using LinkStudio.UI.State;
using Microsoft.AspNetCore.Components.WebView.Wpf;
using Microsoft.Extensions.DependencyInjection;

namespace LinkStudio.Desktop.Win;

/// <summary>
/// 独立弹出窗口（副屏/多窗口），用于承载整张自定义画板或单个组件。
/// 与主窗口共享同一个 DI 容器，支持 8 套主题实时联动、窗口置顶与 8 方向缩放。
/// </summary>
public partial class DetachedWindow : Window
{
    private readonly WorkbenchSettings _workbenchSettings;
    private readonly bool _isWidget;
    private readonly bool _isProtocol;

    public DetachedWindow(
        IServiceProvider serviceProvider,
        string workspaceId,
        string? widgetId,
        string displayTitle,
        bool isProtocolMode = false)
    {
        _workbenchSettings = serviceProvider.GetRequiredService<WorkbenchSettings>();
        _isProtocol = isProtocolMode;
        _isWidget = !isProtocolMode && !string.IsNullOrEmpty(widgetId);

        Resources.Add("services", serviceProvider);
        InitializeComponent();

        if (_isProtocol)
        {
            Width = 1160;
            Height = 780;
            MinWidth = 780;
            MinHeight = 540;
            KindText.Text = "协议";
        }
        else if (_isWidget)
        {
            Width = 760;
            Height = 520;
            MinWidth = 420;
            MinHeight = 300;
            KindText.Text = "组件";
        }
        else
        {
            Width = 1120;
            Height = 740;
            MinWidth = 680;
            MinHeight = 460;
            KindText.Text = "画板";
        }

        SetDisplayTitle(displayTitle);

        DetachedWebView.RootComponents.Add(new RootComponent
        {
            Selector = "#app",
            ComponentType = typeof(DetachedWindowRoot),
            Parameters = new Dictionary<string, object?>
            {
                [nameof(DetachedWindowRoot.WorkspaceId)] = workspaceId,
                [nameof(DetachedWindowRoot.WidgetId)] = widgetId,
                [nameof(DetachedWindowRoot.IsProtocolMode)] = isProtocolMode
            }
        });

        ApplyTitleBarTheme(_workbenchSettings.Studio.Theme);
        _workbenchSettings.Changed += HandleWorkbenchSettingsChanged;
        StateChanged += (_, _) => SyncWindowStateChrome();
        Closed += (_, _) => _workbenchSettings.Changed -= HandleWorkbenchSettingsChanged;
        SyncWindowStateChrome();
    }

    public void SetDisplayTitle(string displayTitle)
    {
        var fallback = _isProtocol ? "协议规则" : (_isWidget ? "独立组件" : "未命名画板");
        var clean = string.IsNullOrWhiteSpace(displayTitle) ? fallback : displayTitle.Trim();
        var shown = _isProtocol ? $"{clean} - 协议规则" : clean;
        TitleText.Text = shown;
        Title = $"{shown} - LinkStudio";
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
        RootChromeBorder.Padding = isMax ? new Thickness(7) : new Thickness(4, 0, 4, 4);
        RootChromeBorder.BorderThickness = isMax ? new Thickness(0) : new Thickness(1);
        MaximizeButton.Content = isMax ? "\uE923" : "\uE922";
        MaximizeButton.ToolTip = isMax ? "还原" : "最大化";
    }

    private void UpdatePinButtonVisual()
    {
        if (Topmost)
        {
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
