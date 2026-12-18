using System.Text.Json;

namespace OpticalBench.Core.Updates;

/// <summary>发布里的一个可下载附件。<see cref="Digest"/> 为 GitHub 返回的 <c>sha256:&lt;hex&gt;</c>，缺失为 null。</summary>
public sealed record UpdateAsset(string Name, string DownloadUrl, long Size, string? Digest = null);

/// <summary>GitHub Release（最新版）的信息。</summary>
public sealed record ReleaseInfo(
    string TagName,
    AppVersion Version,
    string Name,
    string Notes,
    DateTimeOffset? PublishedAt,
    IReadOnlyList<UpdateAsset> Assets,
    bool Prerelease = false,
    string? PrereleaseSuffix = null)
{
    /// <summary>这个发布是否是预发布（JSON 的 prerelease=true，或 tag 带 - 后缀，如 v2.0.0-beta）。</summary>
    public bool IsPrerelease => Prerelease || !string.IsNullOrEmpty(PrereleaseSuffix);

    /// <summary>
    /// 挑 Windows 的更新包：名字含 win-x64 且以 .zip 结尾的资产；找不到返回 null。
    /// 不再退回到"第一个 .zip"（GitHub 自动附带的 Source code.zip 不是更新包）。
    /// </summary>
    public UpdateAsset? PickWindowsAsset()
    {
        foreach (var a in Assets)
            if (a.Name.Contains("win-x64", StringComparison.OrdinalIgnoreCase) &&
                a.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                return a;
        return null;
    }
}

/// <summary>
/// GitHub Releases 读取（更新检查用）：GET https://api.github.com/repos/{owner}/{repo}/releases/latest
/// → 解析 tag_name（v1.2.3）/ body / assets。纯解析，不发网络请求。
/// </summary>
public static class GitHubReleases
{
    /// <summary>本项目的 GitHub 仓库（owner/repo）。</summary>
    public const string DefaultRepo = "ZhangRuijie66/optical-bench-native";

    /// <summary>请求 GitHub API 用的 User-Agent（GitHub 要求必须带）。</summary>
    public const string UserAgent = "OpticalBench";

    public static string LatestApiUrl(string repo = DefaultRepo) =>
        $"https://api.github.com/repos/{repo}/releases/latest";

    /// <summary>
    /// 从 tag 里取预发布后缀（第一个 <c>-</c> 之后的部分，如 <c>v2.0.0-beta.1</c> → <c>beta.1</c>）；
    /// 无后缀 / 空后缀返回 null。<see cref="AppVersion.TryParse"/> 会丢掉后缀，所以预发布判定走这里。
    /// </summary>
    public static string? PrereleaseSuffixFromTag(string? tag)
    {
        if (string.IsNullOrWhiteSpace(tag)) return null;
        string s = tag.Trim();
        int dash = s.IndexOf('-');
        if (dash < 0 || dash == s.Length - 1) return null;
        string suffix = s[(dash + 1)..];
        return suffix.Length > 0 ? suffix : null;
    }

    /// <summary>解析 /releases/latest 的 JSON；不是对象 / 没有可解析的 tag_name → null。</summary>
    public static ReleaseInfo? ParseLatest(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;

            string? tag = root.TryGetProperty("tag_name", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
            if (string.IsNullOrWhiteSpace(tag)) return null;
            if (!AppVersion.TryParse(tag, out var version)) return null;

            string name = root.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? (n.GetString() ?? string.Empty) : string.Empty;
            string notes = root.TryGetProperty("body", out var b) && b.ValueKind == JsonValueKind.String ? (b.GetString() ?? string.Empty) : string.Empty;
            DateTimeOffset? published = null;
            if (root.TryGetProperty("published_at", out var p) && p.ValueKind == JsonValueKind.String &&
                DateTimeOffset.TryParse(p.GetString(), out var parsed))
                published = parsed;

            bool prerelease = root.TryGetProperty("prerelease", out var pre) && pre.ValueKind == JsonValueKind.True;
            string? prereleaseSuffix = PrereleaseSuffixFromTag(tag);

            var assets = new List<UpdateAsset>();
            if (root.TryGetProperty("assets", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var a in arr.EnumerateArray())
                {
                    if (a.ValueKind != JsonValueKind.Object) continue;
                    string an = a.TryGetProperty("name", out var x) && x.ValueKind == JsonValueKind.String ? (x.GetString() ?? string.Empty) : string.Empty;
                    string url = a.TryGetProperty("browser_download_url", out var u) && u.ValueKind == JsonValueKind.String ? (u.GetString() ?? string.Empty) : string.Empty;
                    long size = a.TryGetProperty("size", out var sz) && sz.ValueKind == JsonValueKind.Number && sz.TryGetInt64(out var s) ? s : 0;
                    string? digest = a.TryGetProperty("digest", out var dg) && dg.ValueKind == JsonValueKind.String
                        ? (string.IsNullOrWhiteSpace(dg.GetString()) ? null : dg.GetString())
                        : null;
                    if (an.Length > 0 && url.Length > 0) assets.Add(new UpdateAsset(an, url, size, digest));
                }
            }

            return new ReleaseInfo(tag!, version, name, notes, published, assets, prerelease, prereleaseSuffix);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>这个发布比当前版本新吗？预发布（prerelease=true 或 tag 带 - 后缀）一律不算更新。</summary>
    public static bool IsNewer(ReleaseInfo release, AppVersion current)
    {
        if (release.IsPrerelease) return false;
        return release.Version.CompareTo(current) > 0;
    }
}
