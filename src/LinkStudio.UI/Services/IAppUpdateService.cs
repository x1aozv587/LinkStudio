using LinkStudio.Core.Models;
using LinkStudio.Core.Services;

namespace LinkStudio.UI.Services;

/// <summary>
/// 应用更新状态机的当前阶段。
/// </summary>
public enum AppUpdateStatus
{
    Idle = 0,
    Checking = 1,
    UpToDate = 2,
    UpdateAvailable = 3,
    Downloading = 4,
    ReadyToInstall = 5,
    Applying = 6,
    Error = 7
}

/// <summary>
/// 应用更新服务抽象：支持 Windows 桌面端自动检查、后台下载、校验与保留 config/logs 的一键覆盖升级，
/// 浏览器/服务端模式提供只读检查降级实现。
/// </summary>
public interface IAppUpdateService
{
    bool CanSelfUpdate { get; }

    bool IsDevelopmentBuild { get; }

    AppUpdateStatus Status { get; }

    AppReleaseInfo? LatestRelease { get; }

    string StatusMessage { get; }

    double DownloadProgress { get; }

    long DownloadedBytes { get; }

    long TotalBytes { get; }

    DateTimeOffset? LastCheckedAt { get; }

    bool HasUpdateNotification { get; }

    event Action? StateChanged;

    void TriggerStartupCheck(AppUpdateMode mode, bool includePrerelease, string? downloadDirectory = null);

    Task CheckForUpdatesAsync(bool includePrerelease, bool autoDownloadIfFound = false, bool silentOnError = false, string? downloadDirectory = null);

    Task DownloadUpdateAsync(bool silentOnError = false, string? downloadDirectory = null);

    void CancelDownload();

    Task ApplyUpdateAndRestartAsync();

    void OpenReleasePage(bool openListPage = false);
}
