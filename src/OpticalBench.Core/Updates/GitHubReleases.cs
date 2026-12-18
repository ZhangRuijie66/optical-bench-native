using System.Text.Json;

namespace OpticalBench.Core.Updates;

/// <summary>发布里的一个可下载附件。</summary>
public sealed record UpdateAsset(string Name, string DownloadUrl, long Size);

/// <summary>GitHub Release（最新版）的信息。</summary>
public sealed record ReleaseInfo(
    string TagName,
    AppVersion Version,
    string Name,
    string Notes,
    DateTimeOffset? PublishedAt,
    IReadOnlyList<UpdateAsset> Assets)
{
    /// <summary>挑 Windows 的更新包：名字带 win-x64 的 .zip 优先，其次第一个 .zip；没有返回 null。</summary>
    public UpdateAsset? PickWindowsAsset()
    {
        foreach (var a in Assets)
            if (a.Name.Contains("win-x64", StringComparison.OrdinalIgnoreCase) &&
                a.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                return a;
        foreach (var a in Assets)
            if (a.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) return a;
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

            var assets = new List<UpdateAsset>();
            if (root.TryGetProperty("assets", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var a in arr.EnumerateArray())
                {
                    if (a.ValueKind != JsonValueKind.Object) continue;
                    string an = a.TryGetProperty("name", out var x) && x.ValueKind == JsonValueKind.String ? (x.GetString() ?? string.Empty) : string.Empty;
                    string url = a.TryGetProperty("browser_download_url", out var u) && u.ValueKind == JsonValueKind.String ? (u.GetString() ?? string.Empty) : string.Empty;
                    long size = a.TryGetProperty("size", out var sz) && sz.ValueKind == JsonValueKind.Number && sz.TryGetInt64(out var s) ? s : 0;
                    if (an.Length > 0 && url.Length > 0) assets.Add(new UpdateAsset(an, url, size));
                }
            }

            return new ReleaseInfo(tag!, version, name, notes, published, assets);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>这个发布比当前版本新吗？</summary>
    public static bool IsNewer(ReleaseInfo release, AppVersion current) =>
        release.Version.CompareTo(current) > 0;
}
