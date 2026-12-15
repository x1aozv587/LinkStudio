namespace LinkStudio.UI.Services
{
    /// <summary>
    /// 独立弹出窗口（副屏/多窗口）管理服务。
    /// 支持同时弹出多个整张画板或单个组件，与主窗口共享同一进程内的状态与设备通道。
    /// </summary>
    public interface IDetachedWindowService
    {
        bool IsSupported { get; }

        /// <summary>
        /// 任意独立窗口打开或关闭时触发，供主窗口导航栏与画板占位状态刷新。
        /// </summary>
        event Action? Changed;

        bool IsWorkspaceDetached(string workspaceId);

        bool IsWidgetDetached(string workspaceId, string widgetId);

        bool IsProtocolWindowOpen(string workspaceId);

        void OpenOrActivateWorkspace(string workspaceId, string title);

        void OpenOrActivateWidget(string workspaceId, string widgetId, string title);

        void OpenOrActivateProtocol(string workspaceId, string title);

        void UpdateWindowTitle(string workspaceId, string? widgetId, string title);

        void CloseWorkspace(string workspaceId);

        void CloseWidget(string workspaceId, string widgetId);

        void CloseWidgetsOfWorkspace(string workspaceId);

        void CloseAllForWorkspace(string workspaceId);

        void CloseAll();
    }
}
