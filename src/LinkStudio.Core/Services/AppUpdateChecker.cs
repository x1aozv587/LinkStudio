using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;

namespace LinkStudio.Core.Services;

/// <summary>
/// 远端可更新版本描述信息（由 GitHub Releases 解析得到）。
/// </summary>
public sealed record AppReleaseInfo(
    string TagName,
    Version ParsedVersion,
    string Title,
    string ReleaseNotes,
    bool IsPrerelease,
    DateTimeOffset? PublishedAt,
    string HtmlUrl,
    string? AssetName,
    string? AssetDownloadUrl,
    long AssetSizeBytes);

/// <summary>
/// 检查更新结果。
/// </summary>
public sealed record AppUpdateCheckResult(
    bool Success,
    AppReleaseInfo? LatestRelease,
    string? ErrorMessage);

/// <summary>
/// 应用更新检查器：拉取 GitHub Releases 并筛选高于当前版本的最新可用发行包。
/// </summary>
public static class AppUpdateChecker
{
    public const string ReleasesApiUrl = "https://api.github.com/repos/x1aozv587/LinkStudio/releases?per_page=15";
    public const string ReleasesPageUrl = "https://github.com/x1aozv587/LinkStudio/releases";

    /// <summary>
    /// 将 tag 或版本号文本（如 v1.2.0、1.2.2.0、v1.2.3-rc1）规范化为 4 段 Version 以便精确比较。
    /// </summary>
    public static bool TryParseVersion(string? raw, out Version version)
    {
        version = new Version(0, 0, 0, 0);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        var text = raw.Trim();
        if (text.StartsWith('v') || text.StartsWith('V'))
        {
            text = text[1..];
        }

        var suffixIdx = text.IndexOfAny(['-', '+']);
        if (suffixIdx >= 0)
        {
            text = text[..suffixIdx];
        }

        var parts = text.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length is < 2 or > 4)
        {
            return false;
        }

        var nums = new int[4];
        for (var i = 0; i < parts.Length; i++)
        {
            if (!int.TryParse(parts[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out var val) || val < 0)
            {
                return false;
            }

            nums[i] = val;
        }

        version = new Version(nums[0], nums[1], nums[2], nums[3]);
        return true;
    }

    /// <summary>
    /// 从 GitHub Releases JSON 数组中筛选高于当前版本的最新可用发行版。
    /// </summary>
    public static AppReleaseInfo? SelectLatestRelease(
        string releasesJson,
        string currentVersionText,
        bool includePrerelease)
    {
        if (string.IsNullOrWhiteSpace(releasesJson) || !TryParseVersion(currentVersionText, out var currentVersion))
        {
            return null;
        }

        using var doc = JsonDocument.Parse(releasesJson);
        if (doc.RootElement.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        AppReleaseInfo? best = null;
        foreach (var item in doc.RootElement.EnumerateArray())
        {
            if (GetBool(item, "draft"))
            {
                continue;
            }

            var isPre = GetBool(item, "prerelease");
            if (isPre && !includePrerelease)
            {
                continue;
            }

            var tagName = GetString(item, "tag_name");
            if (!TryParseVersion(tagName, out var candidateVersion) || candidateVersion <= currentVersion)
            {
                continue;
            }

            DateTimeOffset? publishedAt = null;
            var pubText = GetString(item, "published_at");
            if (!string.IsNullOrWhiteSpace(pubText) &&
                DateTimeOffset.TryParse(pubText, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsedPub))
            {
                publishedAt = parsedPub;
            }

            var (assetName, assetUrl, assetSize) = SelectWindowsZipAsset(item);
            var title = GetString(item, "name");
            if (string.IsNullOrWhiteSpace(title))
            {
                title = tagName;
            }

            var htmlUrl = GetString(item, "html_url");
            if (string.IsNullOrWhiteSpace(htmlUrl))
            {
                htmlUrl = ReleasesPageUrl;
            }

            var candidate = new AppReleaseInfo(
                TagName: tagName,
                ParsedVersion: candidateVersion,
                Title: title,
                ReleaseNotes: GetString(item, "body"),
                IsPrerelease: isPre,
                PublishedAt: publishedAt,
                HtmlUrl: htmlUrl,
                AssetName: assetName,
                AssetDownloadUrl: assetUrl,
                AssetSizeBytes: assetSize);

            if (best is null ||
                candidate.ParsedVersion > best.ParsedVersion ||
                (candidate.ParsedVersion == best.ParsedVersion && (candidate.PublishedAt ?? DateTimeOffset.MinValue) > (best.PublishedAt ?? DateTimeOffset.MinValue)))
            {
                best = candidate;
            }
        }

        return best;
    }

    /// <summary>
    /// 异步请求 GitHub Releases API 检查最新版本，网络异常时安全返回失败结果而不抛异常。
    /// </summary>
    public static async Task<AppUpdateCheckResult> CheckLatestAsync(
        HttpClient httpClient,
        string currentVersionText,
        bool includePrerelease,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(httpClient);

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, ReleasesApiUrl);
            req.Headers.UserAgent.Add(new ProductInfoHeaderValue(LinkStudioMetadata.AppName, string.IsNullOrWhiteSpace(currentVersionText) ? "1.0" : currentVersionText));
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));

            using var resp = await httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (!resp.IsSuccessStatusCode)
            {
                return new AppUpdateCheckResult(false, null, $"GitHub 返回 HTTP {(int)resp.StatusCode}，可稍后重试或手动前往 Release 页面。");
            }

            var json = await resp.Content.ReadAsStringAsync(cancellationToken);
            var latest = SelectLatestRelease(json, currentVersionText, includePrerelease);
            return new AppUpdateCheckResult(true, latest, null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new AppUpdateCheckResult(false, null, "检查更新已取消。");
        }
        catch (TaskCanceledException)
        {
            return new AppUpdateCheckResult(false, null, "连接 GitHub 超时，请检查网络或稍后重试。");
        }
        catch (Exception ex)
        {
            return new AppUpdateCheckResult(false, null, $"连接 GitHub 失败：{ex.Message}");
        }
    }

    private static (string? Name, string? Url, long Size) SelectWindowsZipAsset(JsonElement releaseItem)
    {
        if (!releaseItem.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array)
        {
            return (null, null, 0);
        }

        (string Name, string Url, long Size)? best = null;
        var bestScore = -1;

        foreach (var asset in assets.EnumerateArray())
        {
            var name = GetString(asset, "name");
            var url = GetString(asset, "browser_download_url");
            if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(url))
            {
                continue;
            }

            if (!name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var size = asset.TryGetProperty("size", out var sizeProp) && sizeProp.TryGetInt64(out var parsedSize)
                ? parsedSize
                : 0;

            var score = 1;
            if (name.Contains("win-x64", StringComparison.OrdinalIgnoreCase))
            {
                score = name.Contains("-fx", StringComparison.OrdinalIgnoreCase) ? 2 : 3;
            }

            if (score > bestScore)
            {
                bestScore = score;
                best = (name, url, size);
            }
        }

        return best.HasValue ? (best.Value.Name, best.Value.Url, best.Value.Size) : (null, null, 0);
    }

    private static bool GetBool(JsonElement element, string prop) =>
        element.TryGetProperty(prop, out var value) && value.ValueKind == JsonValueKind.True;

    private static string GetString(JsonElement element, string prop) =>
        element.TryGetProperty(prop, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;
}
