using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Windows;
using LinkStudio.Core;
using LinkStudio.Core.Models;
using LinkStudio.Core.Services;
using LinkStudio.UI.Services;

namespace LinkStudio.Desktop.Win.Services;

/// <summary>
/// Windows 便携版桌面端应用更新服务：
/// - 通过 GitHub Releases 检查更新（支持稳定版 / 尝鲜版双通道）；
/// - 流式下载 zip 安装包并校验内含 LinkStudio.exe；
/// - 拉起独立 PowerShell 脚本等待进程退出后覆盖程序文件，严格保留 config/、logs/ 与 WebView2 缓存，并自动重启新版。
/// </summary>
public sealed class WindowsAppUpdateService : IAppUpdateService, IDisposable
{
    private static readonly HttpClient SharedHttpClient = CreateHttpClient();
    private readonly SemaphoreSlim _operationLock = new(1, 1);
    private CancellationTokenSource? _downloadCts;
    private string? _downloadedZipPath;
    private string? _downloadedTag;
    private string? _lastDownloadRoot;
    private int _startupTriggered;
    private bool _disposed;

    public bool CanSelfUpdate => true;

    public bool IsDevelopmentBuild { get; } = DetectDevelopmentBuild();

    public AppUpdateStatus Status { get; private set; } = AppUpdateStatus.Idle;

    public AppReleaseInfo? LatestRelease { get; private set; }

    public string StatusMessage { get; private set; } = string.Empty;

    public double DownloadProgress { get; private set; }

    public long DownloadedBytes { get; private set; }

    public long TotalBytes { get; private set; }

    public DateTimeOffset? LastCheckedAt { get; private set; }

    public bool HasUpdateNotification =>
        LatestRelease is not null &&
        Status is AppUpdateStatus.UpdateAvailable or AppUpdateStatus.Downloading or AppUpdateStatus.ReadyToInstall;

    public event Action? StateChanged;

    public void TriggerStartupCheck(AppUpdateMode mode, bool includePrerelease, string? downloadDirectory = null)
    {
        if (mode == AppUpdateMode.Disabled || Interlocked.Exchange(ref _startupTriggered, 1) != 0)
        {
            return;
        }

        var autoDownload = mode == AppUpdateMode.AutoDownload;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(2500);
                if (_disposed)
                {
                    return;
                }

                await CheckForUpdatesAsync(includePrerelease, autoDownloadIfFound: autoDownload, silentOnError: true, downloadDirectory: downloadDirectory);
            }
            catch (Exception ex)
            {
                Serilog.Log.Warning(ex, "启动自动检查更新异常");
            }
        });
    }

    public async Task CheckForUpdatesAsync(bool includePrerelease, bool autoDownloadIfFound = false, bool silentOnError = false, string? downloadDirectory = null)
    {
        if (_disposed || !await _operationLock.WaitAsync(0))
        {
            return;
        }

        var shouldAutoDownload = false;
        try
        {
            Status = AppUpdateStatus.Checking;
            StatusMessage = "正在连接 GitHub 检查新版本…";
            NotifyStateChanged();

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var result = await AppUpdateChecker.CheckLatestAsync(
                SharedHttpClient,
                LinkStudioMetadata.Version,
                includePrerelease,
                cts.Token);

            LastCheckedAt = DateTimeOffset.Now;

            if (!result.Success)
            {
                if (silentOnError)
                {
                    Status = LatestRelease is not null ? AppUpdateStatus.UpdateAvailable : AppUpdateStatus.Idle;
                    StatusMessage = string.Empty;
                }
                else
                {
                    Status = AppUpdateStatus.Error;
                    StatusMessage = result.ErrorMessage ?? "检查更新失败，请稍后重试。";
                }

                NotifyStateChanged();
                return;
            }

            if (result.LatestRelease is null)
            {
                LatestRelease = null;
                Status = AppUpdateStatus.UpToDate;
                StatusMessage = $"当前已是最新版本（{LinkStudioMetadata.DisplayVersion}）。";
                Serilog.Log.Information("检查更新完成：当前已是最新 ({Current}, Pre={IncludePre})", LinkStudioMetadata.DisplayVersion, includePrerelease);
                NotifyStateChanged();
                return;
            }

            LatestRelease = result.LatestRelease;
            Serilog.Log.Information("检查更新发现新版本：{Tag} (Pre={IsPre}, Asset={Asset})", LatestRelease.TagName, LatestRelease.IsPrerelease, LatestRelease.AssetName ?? "无");

            // 若之前已下载过同一版本且本地 zip 仍完整，直接进入就绪状态。
            if (string.Equals(_downloadedTag, LatestRelease.TagName, StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(_downloadedZipPath) &&
                File.Exists(_downloadedZipPath))
            {
                Status = AppUpdateStatus.ReadyToInstall;
                DownloadProgress = 100;
                StatusMessage = $"新版本 {LatestRelease.TagName} 已下载就绪，可随时重启更新。";
                NotifyStateChanged();
                return;
            }

            Status = AppUpdateStatus.UpdateAvailable;
            StatusMessage = $"发现新版本 {LatestRelease.TagName}{(LatestRelease.IsPrerelease ? "（尝鲜版）" : "（正式版）")}。";
            NotifyStateChanged();

            if (autoDownloadIfFound && !string.IsNullOrWhiteSpace(LatestRelease.AssetDownloadUrl))
            {
                shouldAutoDownload = true;
            }
        }
        finally
        {
            _operationLock.Release();
        }

        if (shouldAutoDownload)
        {
            await DownloadUpdateAsync(silentOnError: silentOnError, downloadDirectory: downloadDirectory);
        }
    }

    public async Task DownloadUpdateAsync(bool silentOnError = false, string? downloadDirectory = null)
    {
        var release = LatestRelease;
        if (_disposed || release is null)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(release.AssetDownloadUrl))
        {
            Status = AppUpdateStatus.Error;
            StatusMessage = "当前版本未附带 Windows 压缩包，请点击「手动去浏览器下载」。";
            NotifyStateChanged();
            return;
        }

        if (!await _operationLock.WaitAsync(0))
        {
            return;
        }

        string? tempFilePath = null;
        try
        {
            _downloadCts?.Dispose();
            _downloadCts = new CancellationTokenSource();
            var ct = _downloadCts.Token;

            Status = AppUpdateStatus.Downloading;
            DownloadProgress = 0;
            DownloadedBytes = 0;
            TotalBytes = release.AssetSizeBytes;
            StatusMessage = $"正在下载 {release.AssetName ?? release.TagName}…";
            NotifyStateChanged();

            var downloadRoot = ResolveDownloadRoot(downloadDirectory);
            _lastDownloadRoot = downloadRoot;
            var updateDir = Path.Combine(downloadRoot, SanitizePathSegment(release.TagName));
            Directory.CreateDirectory(updateDir);

            var fileName = string.IsNullOrWhiteSpace(release.AssetName) ? $"LinkStudio-{release.TagName}.zip" : release.AssetName;
            var finalZipPath = Path.Combine(updateDir, fileName);
            tempFilePath = finalZipPath + ".part";
            Serilog.Log.Information("开始下载更新包 {Tag} -> {Path}", release.TagName, finalZipPath);

            using var req = new HttpRequestMessage(HttpMethod.Get, release.AssetDownloadUrl);
            req.Headers.UserAgent.Add(new ProductInfoHeaderValue(LinkStudioMetadata.AppName, LinkStudioMetadata.Version));

            using var resp = await SharedHttpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            resp.EnsureSuccessStatusCode();

            var contentLength = resp.Content.Headers.ContentLength ?? release.AssetSizeBytes;
            TotalBytes = Math.Max(0, contentLength);

            await using (var remoteStream = await resp.Content.ReadAsStreamAsync(ct))
            await using (var fileStream = new FileStream(tempFilePath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                var buffer = new byte[81920];
                long readTotal = 0;
                var lastUiTick = Environment.TickCount64;

                while (true)
                {
                    var read = await remoteStream.ReadAsync(buffer, ct);
                    if (read == 0)
                    {
                        break;
                    }

                    await fileStream.WriteAsync(buffer.AsMemory(0, read), ct);
                    readTotal += read;
                    DownloadedBytes = readTotal;

                    var nowTick = Environment.TickCount64;
                    if (nowTick - lastUiTick >= 120)
                    {
                        lastUiTick = nowTick;
                        DownloadProgress = TotalBytes > 0 ? Math.Clamp(readTotal * 100.0 / TotalBytes, 0, 99.5) : 0;
                        NotifyStateChanged();
                    }
                }
            }

            if (!VerifyUpdateZip(tempFilePath))
            {
                TryDeleteFile(tempFilePath);
                Status = AppUpdateStatus.Error;
                StatusMessage = "安装包校验失败（未检测到 LinkStudio.exe），请重试或手动下载。";
                NotifyStateChanged();
                return;
            }

            File.Move(tempFilePath, finalZipPath, overwrite: true);
            tempFilePath = null;

            _downloadedZipPath = finalZipPath;
            _downloadedTag = release.TagName;
            DownloadProgress = 100;
            Status = AppUpdateStatus.ReadyToInstall;
            StatusMessage = $"新版本 {release.TagName} 已下载完成，点击「重启并更新」将自动覆盖并保留 config 与 logs。";
            Serilog.Log.Information("更新包 {Tag} 下载并校验完成 ({Bytes} bytes)", release.TagName, DownloadedBytes);
            NotifyStateChanged();
        }
        catch (OperationCanceledException)
        {
            TryDeleteFile(tempFilePath);
            Status = LatestRelease is not null ? AppUpdateStatus.UpdateAvailable : AppUpdateStatus.Idle;
            DownloadProgress = 0;
            StatusMessage = "已取消下载。";
            NotifyStateChanged();
        }
        catch (Exception ex)
        {
            TryDeleteFile(tempFilePath);
            Serilog.Log.Warning(ex, "下载更新包失败");
            if (silentOnError)
            {
                Status = AppUpdateStatus.UpdateAvailable;
                StatusMessage = $"发现新版本 {release.TagName}（后台自动下载失败，可手动重试或打开网页下载）。";
            }
            else
            {
                Status = AppUpdateStatus.Error;
                StatusMessage = $"下载失败：{ex.Message}";
            }

            NotifyStateChanged();
        }
        finally
        {
            _operationLock.Release();
        }
    }

    public void CancelDownload()
    {
        try
        {
            _downloadCts?.Cancel();
        }
        catch
        {
            // 忽略取消时的状态竞争异常。
        }
    }

    public Task ApplyUpdateAndRestartAsync()
    {
        if (IsDevelopmentBuild)
        {
            Status = AppUpdateStatus.ReadyToInstall;
            StatusMessage = "当前为本地开发调试环境（bin 目录），已拦截自覆盖；便携发布版可正常一键覆盖并重启。";
            NotifyStateChanged();
            return Task.CompletedTask;
        }

        if (string.IsNullOrWhiteSpace(_downloadedZipPath) || !File.Exists(_downloadedZipPath))
        {
            Status = AppUpdateStatus.Error;
            StatusMessage = "未找到已下载的安装包，请重新下载。";
            NotifyStateChanged();
            return Task.CompletedTask;
        }

        try
        {
            Status = AppUpdateStatus.Applying;
            StatusMessage = "正在启动更新程序并准备重启 LinkStudio…";
            NotifyStateChanged();

            var installDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var scriptDir = ResolveDownloadRoot(_lastDownloadRoot);
            Directory.CreateDirectory(scriptDir);
            var scriptPath = Path.Combine(scriptDir, "apply-update.ps1");

            File.WriteAllText(scriptPath, BuildUpdaterScript(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

            var pid = Environment.ProcessId;
            var psi = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{scriptPath}\" -ProcessId {pid} -InstallDir \"{installDir}\" -ZipPath \"{_downloadedZipPath}\" -WorkBaseDir \"{scriptDir}\"",
                UseShellExecute = false,
                CreateNoWindow = true
            };

            Serilog.Log.Information("已启动外部更新脚本准备覆盖升级 | PID={Pid} | 目录={InstallDir} | 更新包={ZipPath}", pid, installDir, _downloadedZipPath);
            Process.Start(psi);

            Application.Current?.Dispatcher.BeginInvoke(() => Application.Current.Shutdown());
        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "启动外部更新脚本失败");
            Status = AppUpdateStatus.Error;
            StatusMessage = $"启动更新脚本失败：{ex.Message}";
            NotifyStateChanged();
        }

        return Task.CompletedTask;
    }

    public void OpenReleasePage(bool openListPage = false)
    {
        var url = openListPage
            ? AppUpdateChecker.ReleasesPageUrl
            : (string.IsNullOrWhiteSpace(LatestRelease?.HtmlUrl) ? AppUpdateChecker.ReleasesPageUrl : LatestRelease.HtmlUrl);

        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "打开 Release 网页失败: {Url}", url);
        }
    }

    private static bool VerifyUpdateZip(string zipPath)
    {
        try
        {
            using var archive = ZipFile.OpenRead(zipPath);
            return archive.Entries.Any(e =>
                e.Name.Equals("LinkStudio.exe", StringComparison.OrdinalIgnoreCase));
        }
        catch
        {
            return false;
        }
    }

    private static string BuildUpdaterScript() =>
        """
        param(
            [int]$ProcessId,
            [string]$InstallDir,
            [string]$ZipPath,
            [string]$WorkBaseDir
        )

        $ErrorActionPreference = "Stop"

        # 1. 等待主程序完全退出并释放文件句柄（最多 20 秒）
        for ($i = 0; $i -lt 80; $i++) {
            $proc = Get-Process -Id $ProcessId -ErrorAction SilentlyContinue
            if (-not $proc) { break }
            Start-Sleep -Milliseconds 250
        }
        Start-Sleep -Milliseconds 350

        if ([string]::IsNullOrWhiteSpace($WorkBaseDir)) {
            $WorkBaseDir = Split-Path -Parent $ZipPath
        }
        $workRoot = Join-Path $WorkBaseDir (".extract-" + [Guid]::NewGuid().ToString("N").Substring(0, 8))
        New-Item -ItemType Directory -Force -Path $workRoot | Out-Null

        try {
            Expand-Archive -Path $ZipPath -DestinationPath $workRoot -Force

            # 自动兼容顶层含 LinkStudio-v* 文件夹或直接平铺两种压缩结构
            $exeEntry = Get-ChildItem -Path $workRoot -Filter "LinkStudio.exe" -Recurse -File | Select-Object -First 1
            if (-not $exeEntry) {
                throw "更新包中未找到 LinkStudio.exe"
            }
            $sourceDir = $exeEntry.DirectoryName

            # 严格保留用户配置、日志、更新下载目录与 WebView2 本地缓存目录
            $preserveNames = @("config", "logs", "updates", "LinkStudio.exe.WebView2")

            Get-ChildItem -Path $sourceDir -Force | ForEach-Object {
                if ($preserveNames -contains $_.Name) {
                    return
                }

                $dest = Join-Path $InstallDir $_.Name
                for ($retry = 0; $retry -lt 6; $retry++) {
                    try {
                        if ($_.PSIsContainer) {
                            Copy-Item -Path $_.FullName -Destination $dest -Recurse -Force
                        } else {
                            Copy-Item -Path $_.FullName -Destination $dest -Force
                        }
                        break
                    } catch {
                        if ($retry -eq 5) { throw }
                        Start-Sleep -Milliseconds 300
                    }
                }
            }

            $newExe = Join-Path $InstallDir "LinkStudio.exe"
            if (Test-Path $newExe) {
                Start-Process -FilePath $newExe -WorkingDirectory $InstallDir
            }
        }
        finally {
            Remove-Item -Path $workRoot -Recurse -Force -ErrorAction SilentlyContinue
            Remove-Item -Path $ZipPath -Force -ErrorAction SilentlyContinue
        }
        """;

    private static string ResolveDownloadRoot(string? downloadDirectory) =>
        AppsSettings.ResolvePortablePath(downloadDirectory, AppsSettings.DefaultUpdateDownloadRelativePath);

    private static bool DetectDevelopmentBuild()
    {
        var baseDir = AppContext.BaseDirectory;
        return baseDir.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}Debug{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase) ||
               baseDir.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}Release{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase);
    }

    private static string SanitizePathSegment(string input)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var chars = input.Select(c => invalid.Contains(c) ? '_' : c).ToArray();
        return chars.Length == 0 ? "latest" : new string(chars);
    }

    private static void TryDeleteFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // 忽略临时文件清理异常。
        }
    }

    private static HttpClient CreateHttpClient()
    {
        var handler = new HttpClientHandler
        {
            AllowAutoRedirect = true,
            UseProxy = true
        };
        return new HttpClient(handler)
        {
            Timeout = TimeSpan.FromMinutes(10)
        };
    }

    private void NotifyStateChanged()
    {
        if (!_disposed)
        {
            StateChanged?.Invoke();
        }
    }

    public void Dispose()
    {
        _disposed = true;
        CancelDownload();
        _downloadCts?.Dispose();
        _operationLock.Dispose();
    }
}
