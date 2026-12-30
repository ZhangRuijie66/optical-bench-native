using System.Globalization;

namespace OpticalBench.Core.Updates;

/// <summary>
/// 应用版本（语义化版本 major.minor.patch）。
/// <para>
/// 发版时：改这里（<see cref="Current"/>）→ 提交并推送 → git tag vX.Y.Z → GitHub Release 的 tag 与它一致，
/// 上传的 asset 用 <c>OpticalBench-win-x64-vX.Y.Z.zip</c>（publish 目录的打包）。
/// </para>
/// </summary>
public readonly record struct AppVersion(int Major, int Minor, int Patch) : IComparable<AppVersion>
{
    /// <summary>当前应用版本。</summary>
    public static AppVersion Current { get; } = new(1, 12, 0);

    /// <summary>解析 "1.2.3" / "v1.2.3" / "1.2"（缺的段按 0）；"-beta" 之类的后缀忽略。失败返回 false。</summary>
    public static bool TryParse(string? text, out AppVersion version)
    {
        version = default;
        if (string.IsNullOrWhiteSpace(text)) return false;
        string s = text.Trim();
        if (s.Length > 0 && (s[0] == 'v' || s[0] == 'V')) s = s[1..];
        int cut = s.IndexOfAny(['-', '+']);
        if (cut >= 0) s = s[..cut];
        var parts = s.Split('.');
        if (parts.Length == 0 || parts.Length > 3) return false;

        if (!int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out int major)) return false;
        int minor = 0, patch = 0;
        if (parts.Length > 1 && !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out minor)) return false;
        if (parts.Length > 2 && !int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out patch)) return false;
        version = new AppVersion(major, minor, patch);
        return true;
    }

    public static AppVersion Parse(string text) =>
        TryParse(text, out var v) ? v : throw new FormatException($"无法解析版本号：{text}");

    public int CompareTo(AppVersion other)
    {
        int c = Major.CompareTo(other.Major);
        if (c != 0) return c;
        c = Minor.CompareTo(other.Minor);
        return c != 0 ? c : Patch.CompareTo(other.Patch);
    }

    public override string ToString() => $"{Major}.{Minor}.{Patch}";
}
