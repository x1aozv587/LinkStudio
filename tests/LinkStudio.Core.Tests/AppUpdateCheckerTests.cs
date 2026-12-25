using LinkStudio.Core.Services;
using Xunit;

namespace LinkStudio.Core.Tests;

public sealed class AppUpdateCheckerTests
{
    private const string SampleReleasesJson = """
    [
      {
        "tag_name": "v1.3.0-draft",
        "name": "Draft Release",
        "draft": true,
        "prerelease": false,
        "published_at": "2026-12-26T00:00:00Z",
        "html_url": "https://github.com/x1aozv587/LinkStudio/releases/tag/v1.3.0-draft",
        "body": "Draft",
        "assets": []
      },
      {
        "tag_name": "v1.2.2.0",
        "name": "LinkStudio v1.2.2.0 Pre-release",
        "draft": false,
        "prerelease": true,
        "published_at": "2026-12-25T03:00:00Z",
        "html_url": "https://github.com/x1aozv587/LinkStudio/releases/tag/v1.2.2.0",
        "body": "Pre-release notes",
        "assets": [
          {
            "name": "LinkStudio-v1.2.2.0-win-x64-fx.zip",
            "browser_download_url": "https://example.com/fx.zip",
            "size": 12000000
          },
          {
            "name": "LinkStudio-v1.2.2.0-win-x64.zip",
            "browser_download_url": "https://example.com/sc.zip",
            "size": 70000000
          }
        ]
      },
      {
        "tag_name": "v1.2.0",
        "name": "LinkStudio v1.2.0",
        "draft": false,
        "prerelease": false,
        "published_at": "2026-12-24T00:00:00Z",
        "html_url": "https://github.com/x1aozv587/LinkStudio/releases/tag/v1.2.0",
        "body": "Stable notes",
        "assets": [
          {
            "name": "LinkStudio-v1.2.0.0-win-x64.zip",
            "browser_download_url": "https://example.com/v120.zip",
            "size": 68000000
          }
        ]
      }
    ]
    """;

    [Theory]
    [InlineData("v1.2.0", 1, 2, 0, 0)]
    [InlineData("1.2.2.0", 1, 2, 2, 0)]
    [InlineData("V2.0.1-rc1", 2, 0, 1, 0)]
    public void TryParseVersion_NormalizesToFourParts(string raw, int major, int minor, int build, int rev)
    {
        Assert.True(AppUpdateChecker.TryParseVersion(raw, out var ver));
        Assert.Equal(new Version(major, minor, build, rev), ver);
    }

    [Fact]
    public void SelectLatestRelease_RespectsPrereleaseFlagAndSkipsDrafts()
    {
        // 当前为 1.1.6.0，仅稳定版应选中 v1.2.0
        var stableOnly = AppUpdateChecker.SelectLatestRelease(SampleReleasesJson, "1.1.6.0", includePrerelease: false);
        Assert.NotNull(stableOnly);
        Assert.Equal("v1.2.0", stableOnly!.TagName);
        Assert.False(stableOnly.IsPrerelease);

        // 当前为 1.2.0.0，仅稳定版应视为已是最新
        Assert.Null(AppUpdateChecker.SelectLatestRelease(SampleReleasesJson, "1.2.0.0", includePrerelease: false));

        // 开启尝鲜版后，应选中 v1.2.2.0，且优先挑选非 -fx 的自包含 win-x64.zip
        var withPre = AppUpdateChecker.SelectLatestRelease(SampleReleasesJson, "1.2.0.0", includePrerelease: true);
        Assert.NotNull(withPre);
        Assert.Equal("v1.2.2.0", withPre!.TagName);
        Assert.True(withPre.IsPrerelease);
        Assert.Equal("LinkStudio-v1.2.2.0-win-x64.zip", withPre.AssetName);
        Assert.Equal("https://example.com/sc.zip", withPre.AssetDownloadUrl);

        // 当前已是 1.2.2.0 时不应再提示旧版本或草稿
        Assert.Null(AppUpdateChecker.SelectLatestRelease(SampleReleasesJson, "1.2.2.0", includePrerelease: true));
    }
}
