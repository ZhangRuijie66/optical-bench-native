using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace OpticalBench.Core.Updates;

/// <summary>
/// 更新包的完整性校验与安全解压（fail-closed：任何不确定都算失败，绝不降级）。
/// 更新的 Updater 进程和测试都走这里，保证「同一个实现、同一套语义」。
/// </summary>
public static class UpdateIntegrity
{
    /// <summary>digest 要求的格式：<c>sha256:</c> + 64 位十六进制（大小写不敏感）。</summary>
    private const string DigestPrefix = "sha256:";

    /// <summary>
    /// 流式计算 <paramref name="path"/> 的 SHA-256，与 <paramref name="digest"/>（<c>sha256:&lt;hex&gt;</c>，十六进制大小写不敏感）比对。
    /// digest 为 null / 空 / 格式不对 / 不匹配 / 文件不存在 / 读取失败 → 一律 false 并给出中文 error。不降级为只比大小。
    /// </summary>
    public static bool VerifyFile(string path, string? digest, out string error)
    {
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(digest))
        {
            error = "缺少校验值（digest 为空），拒绝继续。";
            return false;
        }
        if (!TryParseDigest(digest, out string expectedHex))
        {
            error = $"校验值格式不对（应为 sha256:<64 位十六进制>）：{digest}";
            return false;
        }
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            error = $"要校验的文件不存在：{path}";
            return false;
        }

        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.SequentialScan);
            using var sha = SHA256.Create();
            byte[] hash = sha.ComputeHash(stream);
            string actualHex = Convert.ToHexString(hash);
            if (!string.Equals(actualHex, expectedHex, StringComparison.OrdinalIgnoreCase))
            {
                error = $"SHA-256 不匹配：期望 {expectedHex}，实际 {actualHex}。";
                return false;
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = $"读取文件计算 SHA-256 失败：{ex.Message}";
            return false;
        }
    }

    /// <summary>解析 <c>sha256:&lt;hex&gt;</c>（hex 为 64 位十六进制，大小写不敏感）；返回去掉前缀并统一大写的纯 hex。</summary>
    public static bool TryParseDigest(string? digest, out string hex)
    {
        hex = string.Empty;
        if (string.IsNullOrWhiteSpace(digest)) return false;
        string s = digest.Trim();
        if (!s.StartsWith(DigestPrefix, StringComparison.OrdinalIgnoreCase)) return false;
        string body = s[DigestPrefix.Length..];
        if (body.Length != 64) return false;
        foreach (char c in body)
        {
            bool ok = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
            if (!ok) return false;
        }
        hex = body.ToUpperInvariant();
        return true;
    }

    /// <summary>
    /// 安全解压 <paramref name="zipPath"/> 到 <paramref name="destDir"/>。
    /// 语义：**全有或全无** —— 先逐条校验全部条目，发现任何越界条目（绝对路径 / 盘符 / <c>..</c> 段 / 解出后落在 destDir 之外）
    /// 就返回 false，**整个 zip 一个字节都不解**（不跳过坏条目继续解）。
    /// 条目名按 <c>/</c> 与 <c>\</c> 都当分隔符处理；目录条目（以分隔符结尾）跳过；空条目名跳过。
    /// 解压前若条目名的路径段为空（如 <c>a//b</c>）也按路径规范化处理（Path.GetFullPath 会折叠）。
    /// </summary>
    public static bool ExtractZipSafely(string zipPath, string destDir, out string error)
    {
        error = string.Empty;
        try
        {
            if (string.IsNullOrWhiteSpace(zipPath) || !File.Exists(zipPath))
            {
                error = $"更新包不存在：{zipPath}";
                return false;
            }
            if (string.IsNullOrWhiteSpace(destDir))
            {
                error = "解压目标目录为空。";
                return false;
            }

            string destRoot = Path.GetFullPath(destDir);
            if (!destRoot.EndsWith(Path.DirectorySeparatorChar)) destRoot += Path.DirectorySeparatorChar;
            string destRootNoSep = destRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

            using var zip = ZipFile.OpenRead(zipPath);

            // 第一遍：全部条目先校验。任一越界 → 失败，整个 zip 不解。
            var entries = new List<(ZipArchiveEntry Entry, string FullPath)>();
            foreach (var e in zip.Entries)
            {
                string name = e.FullName;
                if (string.IsNullOrEmpty(name)) continue;
                if (name.EndsWith('/') || name.EndsWith('\\')) continue; // 目录条目跳过

                string? full = ResolveSafeEntryPath(name, destRoot, destRootNoSep);
                if (full is null)
                {
                    error = $"更新包条目越界，拒绝解压：{name}";
                    return false;
                }
                entries.Add((e, full));
            }

            // 第二遍：校验全过才落盘。
            Directory.CreateDirectory(destRootNoSep);
            foreach (var (e, full) in entries)
            {
                string? parent = Path.GetDirectoryName(full);
                if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
                e.ExtractToFile(full, overwrite: true);
            }
            return true;
        }
        catch (InvalidDataException ex)
        {
            error = $"更新包不是有效的 zip：{ex.Message}";
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = $"解压失败：{ex.Message}";
            return false;
        }
    }

    /// <summary>
    /// 判断条目名是否是安全相对路径；安全则返回 destDir 下的绝对路径，否则 null。
    /// 拒绝：绝对路径、带盘符（含 UNC）、任何 <c>..</c> 段、或规范化后不在 destDir 之内。
    /// </summary>
    private static string? ResolveSafeEntryPath(string entryName, string destRootWithSep, string destRootNoSep)
    {
        // 统一把 '\' 当分隔符（Windows 两种都算目录分隔符；这里显式统一，避免不同平台行为差异）。
        string normalized = entryName.Replace('\\', '/');

        if (normalized.StartsWith('/')) return null;                 // 绝对路径（含 UNC 的 //server/share）
        if (normalized.Length >= 2 && normalized[1] == ':') return null; // 盘符：C:... 或 C:\...
        if (normalized.Contains('\0')) return null;

        string[] segments = normalized.Split('/');
        foreach (string seg in segments)
        {
            if (seg == "..") return null;        // 任何 .. 段一律拒绝（不靠 GetFullPath 兜）
            if (seg.Contains(':')) return null;   // 中间段带盘符也拒（ADS 之类）
        }

        // 再用 Path.GetFullPath + 前缀校验做兜底（防其它规范化花样）。
        string candidate = Path.GetFullPath(Path.Combine(destRootNoSep, normalized.Replace('/', Path.DirectorySeparatorChar)));
        if (!candidate.StartsWith(destRootWithSep, StringComparison.OrdinalIgnoreCase)) return null;
        if (string.Equals(candidate, destRootNoSep, StringComparison.OrdinalIgnoreCase)) return null;
        return candidate;
    }

    /// <summary>计算文件的 SHA-256，返回小写十六进制（不含 <c>sha256:</c> 前缀）。供 Updater 写日志 / 诊断用。</summary>
    public static string Sha256Hex(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.SequentialScan);
        using var sha = SHA256.Create();
        byte[] hash = sha.ComputeHash(stream);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    /// <summary>把 digest（<c>sha256:&lt;hex&gt;</c>）规范成统一的 <c>sha256:&lt;小写hex&gt;</c> 形式；格式不对返回 null。</summary>
    public static string? NormalizeDigest(string? digest) =>
        TryParseDigest(digest, out string hex) ? DigestPrefix + hex.ToLowerInvariant() : null;
}

/// <summary>UTF-8 日志追加器（Updater 用；多行写入同一次打开，不丢行）。</summary>
public static class UpdateLog
{
    public static void Append(string? logPath, string line)
    {
        if (string.IsNullOrWhiteSpace(logPath)) return;
        try
        {
            string? dir = Path.GetDirectoryName(logPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            string text = $"[{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff zzz}] {line}{Environment.NewLine}";
            File.AppendAllText(logPath, text, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        }
        catch
        {
            // 日志写失败不能影响主流程
        }
    }
}
