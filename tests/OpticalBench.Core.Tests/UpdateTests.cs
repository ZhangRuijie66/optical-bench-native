using OpticalBench.Core.Updates;

namespace OpticalBench.Core.Tests;

/// <summary>更新模块（Core 部分）：版本号解析 / 比较，GitHub Release JSON 解析与更新包挑选。</summary>
public class UpdateTests
{
    [Theory]
    [InlineData("1.2.3", 1, 2, 3)]
    [InlineData("v1.2.3", 1, 2, 3)]
    [InlineData("V2.0", 2, 0, 0)]
    [InlineData("1.2.3-beta.1", 1, 2, 3)]
    [InlineData("3", 3, 0, 0)]
    public void AppVersion_ParsesCommonForms(string text, int major, int minor, int patch)
    {
        Assert.True(AppVersion.TryParse(text, out var v));
        Assert.Equal(new AppVersion(major, minor, patch), v);
    }

    [Theory]
    [InlineData("")]
    [InlineData("abc")]
    [InlineData("1.2.3.4")]
    [InlineData("1..2")]
    [InlineData("v")]
    public void AppVersion_RejectsGarbage(string text)
    {
        Assert.False(AppVersion.TryParse(text, out _));
    }

    [Fact]
    public void AppVersion_Ordering_IsSemantic()
    {
        Assert.True(new AppVersion(1, 10, 0).CompareTo(new AppVersion(1, 9, 0)) > 0);
        Assert.True(new AppVersion(2, 0, 0).CompareTo(new AppVersion(1, 99, 99)) > 0);
        Assert.Equal(0, new AppVersion(1, 0, 0).CompareTo(new AppVersion(1, 0, 0)));
        Assert.Equal("1.2.3", new AppVersion(1, 2, 3).ToString());
        Assert.Equal(new AppVersion(1, 0, 0), AppVersion.Current);
    }

    private const string SampleRelease = """
        {
          "tag_name": "v1.2.0",
          "name": "光学平台 v1.2.0",
          "body": "更新说明\n- 修了一个问题\n- 加了更新模块",
          "published_at": "2026-12-18T08:00:00Z",
          "assets": [
            { "name": "notes.txt", "browser_download_url": "https://example.com/notes.txt", "size": 10 },
            { "name": "OpticalBench-win-x64-v1.2.0.zip", "browser_download_url": "https://example.com/OpticalBench-win-x64-v1.2.0.zip", "size": 255013683 }
          ]
        }
        """;

    [Fact]
    public void ParseLatest_ReadsVersionNotesAndAssets()
    {
        var info = GitHubReleases.ParseLatest(SampleRelease);
        Assert.NotNull(info);
        Assert.Equal("v1.2.0", info!.TagName);
        Assert.Equal(new AppVersion(1, 2, 0), info.Version);
        Assert.Contains("加了更新模块", info.Notes);
        Assert.NotNull(info.PublishedAt);
        Assert.Equal(2, info.Assets.Count);

        var asset = info.PickWindowsAsset();
        Assert.NotNull(asset);
        Assert.Equal("OpticalBench-win-x64-v1.2.0.zip", asset!.Name);
        Assert.Equal(255013683, asset.Size);
        Assert.StartsWith("https://example.com/", asset.DownloadUrl);

        Assert.True(GitHubReleases.IsNewer(info, new AppVersion(1, 0, 0)));
        Assert.False(GitHubReleases.IsNewer(info, new AppVersion(1, 2, 0)));
        Assert.False(GitHubReleases.IsNewer(info, new AppVersion(1, 3, 0)));
    }

    [Fact]
    public void ParseLatest_NoZipAsset_PickWindowsAssetReturnsNull()
    {
        const string json = """{ "tag_name": "v1.0.1", "assets": [ { "name": "readme.md", "browser_download_url": "https://example.com/readme.md" } ] }""";
        var info = GitHubReleases.ParseLatest(json);
        Assert.NotNull(info);
        Assert.Null(info!.PickWindowsAsset());
        Assert.Equal(new AppVersion(1, 0, 1), info.Version);
    }

    [Fact]
    public void ParseLatest_BadJson_OrMissingTag_ReturnsNull()
    {
        Assert.Null(GitHubReleases.ParseLatest("not json"));
        Assert.Null(GitHubReleases.ParseLatest("[]"));
        Assert.Null(GitHubReleases.ParseLatest("""{ "name": "no tag" }"""));
        Assert.Null(GitHubReleases.ParseLatest("""{ "tag_name": "hello" }"""));
    }

    [Fact]
    public void LatestApiUrl_PointsAtRepoReleasesLatest()
    {
        Assert.Equal("https://api.github.com/repos/ZhangRuijie66/optical-bench-native/releases/latest",
            GitHubReleases.LatestApiUrl());
        Assert.Equal("ZhangRuijie66/optical-bench-native", GitHubReleases.DefaultRepo);
    }
}
