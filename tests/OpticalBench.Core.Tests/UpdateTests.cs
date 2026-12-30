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
        Assert.Equal(new AppVersion(1, 14, 0), AppVersion.Current);   // 发版时与 AppVersion.cs 同步改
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

    // ───────────────────────── digest 解析 ─────────────────────────

    private const string SampleReleaseWithDigest = """
        {
          "tag_name": "v1.3.0",
          "prerelease": false,
          "assets": [
            { "name": "OpticalBench-win-x64-v1.3.0.zip",
              "browser_download_url": "https://example.com/OpticalBench-win-x64-v1.3.0.zip",
              "size": 100,
              "digest": "sha256:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef" },
            { "name": "no-digest.zip", "browser_download_url": "https://example.com/a.zip", "size": 1 },
            { "name": "empty-digest.zip", "browser_download_url": "https://example.com/b.zip", "size": 1, "digest": "" }
          ]
        }
        """;

    [Fact]
    public void ParseLatest_ReadsAssetDigest()
    {
        var info = GitHubReleases.ParseLatest(SampleReleaseWithDigest);
        Assert.NotNull(info);
        Assert.Equal(3, info!.Assets.Count);
        Assert.Equal("sha256:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef", info.Assets[0].Digest);
        Assert.Null(info.Assets[1].Digest);   // 缺失 → null
        Assert.Null(info.Assets[2].Digest);   // 空串 → null
    }

    [Fact]
    public void ParseLatest_MissingDigest_IsNull_NotInferred()
    {
        var info = GitHubReleases.ParseLatest(SampleRelease);
        Assert.NotNull(info);
        Assert.All(info!.Assets, a => Assert.Null(a.Digest));
    }

    [Theory]
    [InlineData("sha256:0123456789ABCDEF0123456789abcdef0123456789abcdef0123456789ABCDEF", true)]
    [InlineData("SHA256:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef", true)]
    [InlineData("md5:0123456789abcdef0123456789abcdef", false)]
    [InlineData("sha256:1234", false)]
    [InlineData("sha256:", false)]
    [InlineData("0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef", false)]
    [InlineData("sha256:zz23456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef", false)]
    [InlineData(null, false)]
    [InlineData("", false)]
    public void TryParseDigest_ValidatesFormat(string? digest, bool expected)
    {
        Assert.Equal(expected, UpdateIntegrity.TryParseDigest(digest, out _));
    }

    // ───────────────────────── 资产挑选 ─────────────────────────

    private static ReleaseInfo ReleaseWith(params string[] assetNames) =>
        new("v1.0.0", new AppVersion(1, 0, 0), "", "", null,
            assetNames.Select(n => new UpdateAsset(n, "https://example.com/" + n, 1)).ToList());

    [Fact]
    public void PickWindowsAsset_OnlyNonWinX64Zip_ReturnsNull()
    {
        // 旧行为会把第一个 .zip 当更新包（GitHub 自动附的 Source code.zip 由此被误选）。
        var rel = ReleaseWith("Source code.zip", "OpticalBench-osx-x64.zip");
        Assert.Null(rel.PickWindowsAsset());
    }

    [Fact]
    public void PickWindowsAsset_PicksWinX64Zip_NotSourceCode()
    {
        var rel = ReleaseWith("Source code.zip", "OpticalBench-win-x64-v1.0.1.zip", "OpticalBench-win-arm64.zip");
        var a = rel.PickWindowsAsset();
        Assert.NotNull(a);
        Assert.Equal("OpticalBench-win-x64-v1.0.1.zip", a!.Name);
    }

    [Fact]
    public void PickWindowsAsset_WinX64NonZip_IsNotPicked()
    {
        var rel = ReleaseWith("OpticalBench-win-x64-v1.0.1.7z", "OpticalBench-win-x64-v1.0.1.zip.tar");
        Assert.Null(rel.PickWindowsAsset());
    }

    // ───────────────────────── 预发布不推送 ─────────────────────────

    private const string PrereleaseTagRelease = """
        { "tag_name": "v2.0.0-beta", "prerelease": false,
          "assets": [ { "name": "OpticalBench-win-x64-v2.0.0-beta.zip", "browser_download_url": "https://example.com/x.zip", "size": 1 } ] }
        """;

    [Fact]
    public void Prerelease_TagSuffix_IsNotAnUpdate()
    {
        var info = GitHubReleases.ParseLatest(PrereleaseTagRelease);
        Assert.NotNull(info);
        Assert.Equal(new AppVersion(2, 0, 0), info!.Version);   // TryParse 仍取 2.0.0（旧行为不变）
        Assert.True(info.IsPrerelease);
        Assert.Equal("beta", info.PrereleaseSuffix);
        Assert.False(GitHubReleases.IsNewer(info, new AppVersion(1, 0, 0)));
    }

    private const string PrereleaseFlagRelease = """
        { "tag_name": "v2.0.0", "prerelease": true,
          "assets": [ { "name": "OpticalBench-win-x64-v2.0.0.zip", "browser_download_url": "https://example.com/x.zip", "size": 1 } ] }
        """;

    [Fact]
    public void Prerelease_JsonFlag_IsNotAnUpdate()
    {
        var info = GitHubReleases.ParseLatest(PrereleaseFlagRelease);
        Assert.NotNull(info);
        Assert.True(info!.Prerelease);
        Assert.True(info.IsPrerelease);
        Assert.False(GitHubReleases.IsNewer(info, new AppVersion(1, 0, 0)));
    }

    [Fact]
    public void StableRelease_IsNewer_WhenVersionHigher()
    {
        var info = GitHubReleases.ParseLatest(SampleReleaseWithDigest);
        Assert.NotNull(info);
        Assert.False(info!.IsPrerelease);
        Assert.Null(info.PrereleaseSuffix);
        Assert.True(GitHubReleases.IsNewer(info, new AppVersion(1, 0, 0)));
        Assert.False(GitHubReleases.IsNewer(info, new AppVersion(1, 3, 0)));
    }

    [Theory]
    [InlineData("v2.0.0-beta", "beta")]
    [InlineData("2.0.0-rc.1", "rc.1")]
    [InlineData("v1.0.0", null)]
    [InlineData("v1.0.0+build5", null)]
    [InlineData("v1.0.0-", null)]
    [InlineData(null, null)]
    public void PrereleaseSuffixFromTag_ExtractsSuffix(string? tag, string? expected)
    {
        Assert.Equal(expected, GitHubReleases.PrereleaseSuffixFromTag(tag));
    }

    // ───────────────────────── VerifyFile ─────────────────────────

    private static string Sha256OfFile(string path) => UpdateIntegrity.Sha256Hex(path);

    [Fact]
    public void VerifyFile_CorrectDigest_Passes()
    {
        string path = Path.Combine(Path.GetTempPath(), "ob-verify-" + Guid.NewGuid().ToString("N") + ".bin");
        try
        {
            File.WriteAllBytes(path, [1, 2, 3, 4, 5]);
            string hex = Sha256OfFile(path);
            Assert.True(UpdateIntegrity.VerifyFile(path, "sha256:" + hex, out string err), err);
            Assert.Equal(string.Empty, err);
            // 十六进制大小写不敏感
            Assert.True(UpdateIntegrity.VerifyFile(path, "sha256:" + hex.ToUpperInvariant(), out _));
        }
        finally { if (File.Exists(path)) File.Delete(path); }
    }

    [Fact]
    public void VerifyFile_WrongDigest_Fails()
    {
        string path = Path.Combine(Path.GetTempPath(), "ob-verify-" + Guid.NewGuid().ToString("N") + ".bin");
        try
        {
            File.WriteAllBytes(path, [1, 2, 3, 4, 5]);
            Assert.False(UpdateIntegrity.VerifyFile(path, "sha256:" + new string('0', 64), out string err));
            Assert.False(string.IsNullOrWhiteSpace(err));
        }
        finally { if (File.Exists(path)) File.Delete(path); }
    }

    [Fact]
    public void VerifyFile_NullDigest_Fails()
    {
        string path = Path.Combine(Path.GetTempPath(), "ob-verify-" + Guid.NewGuid().ToString("N") + ".bin");
        try
        {
            File.WriteAllBytes(path, [1, 2, 3]);
            Assert.False(UpdateIntegrity.VerifyFile(path, null, out string err));
            Assert.False(string.IsNullOrWhiteSpace(err));
            Assert.False(UpdateIntegrity.VerifyFile(path, "not-a-digest", out _));
        }
        finally { if (File.Exists(path)) File.Delete(path); }
    }

    [Fact]
    public void VerifyFile_MissingFile_Fails()
    {
        Assert.False(UpdateIntegrity.VerifyFile(Path.Combine(Path.GetTempPath(), "ob-no-such-" + Guid.NewGuid().ToString("N")),
            "sha256:" + new string('a', 64), out string err));
        Assert.False(string.IsNullOrWhiteSpace(err));
    }

    // ───────────────────────── ExtractZipSafely ─────────────────────────

    /// <summary>造一个 zip，条目名可以带 .. / 绝对路径 / 盘符（ZipArchive 允许写任意 FullName）。</summary>
    private static string MakeZip(params (string Name, string Content)[] entries)
    {
        string zip = Path.Combine(Path.GetTempPath(), "ob-zip-" + Guid.NewGuid().ToString("N") + ".zip");
        using var fs = File.Create(zip);
        using var za = new System.IO.Compression.ZipArchive(fs, System.IO.Compression.ZipArchiveMode.Create);
        foreach (var (name, content) in entries)
        {
            var e = za.CreateEntry(name);
            using var s = e.Open();
            using var w = new StreamWriter(s);
            w.Write(content);
        }
        return zip;
    }

    // 语义（全有或全无）：解压前先逐条校验全部条目；**发现任何一条越界就把整个 zip 拒掉**（返回 false），
    // 一条也不解。不采用"跳过坏条目、把其余解出来"的宽松做法。
    [Fact]
    public void ExtractZipSafely_BadZip_RejectedEntirely_NothingLandsOutside()
    {
        string root = Path.Combine(Path.GetTempPath(), "ob-extract-" + Guid.NewGuid().ToString("N"));
        string dest = Path.Combine(root, "dest");
        Directory.CreateDirectory(dest);
        string zip = MakeZip(
            ("..\\..\\evil.txt", "evil"),
            ("/absolute.txt", "evil2"),
            ("C:\\drive.txt", "evil3"),
            ("good\\normal.txt", "hello"));
        try
        {
            bool ok = UpdateIntegrity.ExtractZipSafely(zip, dest, out string err);
            Assert.False(ok);                               // 有越界条目 → 整体拒绝
            Assert.False(string.IsNullOrWhiteSpace(err));
            // 目标目录外没有任何东西落盘
            Assert.False(File.Exists(Path.Combine(root, "evil.txt")));
            Assert.False(File.Exists(Path.Combine(Path.GetTempPath(), "evil.txt")));
            Assert.False(File.Exists("/absolute.txt"));
            Assert.False(File.Exists("C:\\drive.txt"));
            // 全有或全无：同 zip 里那个正常条目也不解（zip 已整体拒绝）
            Assert.Empty(Directory.GetFiles(dest, "*", SearchOption.AllDirectories));
        }
        finally
        {
            try { if (File.Exists(zip)) File.Delete(zip); } catch { }
            try { Directory.Delete(root, true); } catch { }
        }
    }

    [Theory]
    [InlineData("../evil.txt")]
    [InlineData("..\\evil.txt")]
    [InlineData("a/../../evil.txt")]
    [InlineData("/abs.txt")]
    [InlineData("\\abs.txt")]
    [InlineData("C:evil.txt")]
    [InlineData("C:\\evil.txt")]
    [InlineData("C:/evil.txt")]
    [InlineData("a/../../b/evil.txt")]
    public void ExtractZipSafely_EachBadEntryForm_IsRejected(string badName)
    {
        string root = Path.Combine(Path.GetTempPath(), "ob-extract-" + Guid.NewGuid().ToString("N"));
        string dest = Path.Combine(root, "dest");
        Directory.CreateDirectory(dest);
        string zip = MakeZip((badName, "x"), ("ok.txt", "ok"));
        try
        {
            Assert.False(UpdateIntegrity.ExtractZipSafely(zip, dest, out string err));
            Assert.False(string.IsNullOrWhiteSpace(err));
            Assert.Empty(Directory.GetFiles(dest, "*", SearchOption.AllDirectories));
            Assert.False(File.Exists(Path.Combine(root, "evil.txt")));
        }
        finally
        {
            try { if (File.Exists(zip)) File.Delete(zip); } catch { }
            try { Directory.Delete(root, true); } catch { }
        }
    }

    [Fact]
    public void ExtractZipSafely_GoodZip_Extracts()
    {
        string root = Path.Combine(Path.GetTempPath(), "ob-extract-" + Guid.NewGuid().ToString("N"));
        string dest = Path.Combine(root, "dest");
        Directory.CreateDirectory(dest);
        string zip = MakeZip(("sub\\a.txt", "A"), ("b.txt", "B"), ("dir/", ""));
        try
        {
            Assert.True(UpdateIntegrity.ExtractZipSafely(zip, dest, out string err), err);
            Assert.Equal("A", File.ReadAllText(Path.Combine(dest, "sub", "a.txt")));
            Assert.Equal("B", File.ReadAllText(Path.Combine(dest, "b.txt")));
        }
        finally
        {
            try { File.Delete(zip); } catch { }
            try { Directory.Delete(root, true); } catch { }
        }
    }
}
