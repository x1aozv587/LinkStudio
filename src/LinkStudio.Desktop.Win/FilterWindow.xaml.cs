using System.Windows;
using LinkStudio.UI;
using Microsoft.AspNetCore.Components.WebView.Wpf;

namespace LinkStudio.Desktop.Win;

/// <summary>
/// 独立搜索/过滤窗口，与主窗口共享同一个 DI 容器与实时日志中心。
/// 支持同时多开，每个实例拥有独立的规则列表与防刷丢命中缓存。
/// </summary>
public partial class FilterWindow : Window
{
    public Guid WindowId { get; }

    public FilterWindow(
        IServiceProvider serviceProvider,
        Guid windowId,
        int windowNumber,
        string? initialPattern = null,
        bool isRegex = false,
        bool matchCase = false,
        bool wholeWord = false)
    {
        WindowId = windowId;
        Resources.Add("services", serviceProvider);
        InitializeComponent();

        Title = windowNumber <= 1
            ? "LinkStudio - 搜索与过滤"
            : $"LinkStudio - 搜索与过滤 #{windowNumber}";

        FilterWebView.RootComponents.Add(new RootComponent
        {
            Selector = "#app",
            ComponentType = typeof(FilterWindowRoot),
            Parameters = new Dictionary<string, object?>
            {
                [nameof(FilterWindowRoot.WindowId)] = windowId,
                [nameof(FilterWindowRoot.InitialPattern)] = initialPattern,
                [nameof(FilterWindowRoot.InitialIsRegex)] = isRegex,
                [nameof(FilterWindowRoot.InitialMatchCase)] = matchCase,
                [nameof(FilterWindowRoot.InitialWholeWord)] = wholeWord
            }
        });
    }
}
