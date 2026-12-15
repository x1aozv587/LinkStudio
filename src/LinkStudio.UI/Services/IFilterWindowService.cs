namespace LinkStudio.UI.Services
{
    /// <summary>
    /// 独立搜索/过滤窗口管理服务。
    /// Windows 桌面端打开独立的 WPF 窗口，与主窗口共享同一份日志与过滤规则状态。
    /// </summary>
    public interface IFilterWindowService
    {
        bool IsSupported { get; }

        int OpenCount { get; }

        event Action? Changed;

        void OpenOrActivate();

        /// <summary>
        /// 新开一个独立的搜索/过滤窗口（支持同时多开，各窗口规则与命中缓存彼此独立）。
        /// </summary>
        void OpenNew(string? initialPattern = null, bool isRegex = false, bool matchCase = false, bool wholeWord = false);

        void Close();
    }
}
