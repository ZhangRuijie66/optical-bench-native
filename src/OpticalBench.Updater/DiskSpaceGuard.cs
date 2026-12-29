using System.ComponentModel;
using System.Globalization;
using System.IO.Compression;
using System.Runtime.InteropServices;

namespace OpticalBench.Updater;

/// <summary>
/// 替换前的磁盘空间预检。按卷统计峰值需求：
///   目标卷 = 安装新文件（解压后大小） + 更新包本身 + 安全余量；
///   备份卷 = 备份将要被覆盖的旧文件 + 已有历史备份 + 安全余量（备份在 %LOCALAPPDATA%，可能不在目标卷）；
///   临时卷 = 解压出的临时文件 + 安全余量；
///   若临时目录与安装目录在同一卷，两项会累加（解压期间临时文件与安装目录新文件同时存在）。
/// 不够就返回 false 并给出带明细的中文原因，调用方在动任何目标文件之前中止。
/// 安全余量由 --min-free-bytes 指定（默认 0），调大即可在测试里模拟“磁盘空间不足”。
/// </summary>
internal static class DiskSpaceGuard
{
    private sealed class VolumeNeed
    {
        public string Root = string.Empty;
        public ulong TempExtract;
        public ulong NewFiles;
        public ulong Backup;
        public ulong History;
        public ulong Zip;
        public ulong Reserve;

        public ulong Total => SatAdd(SatAdd(SatAdd(SatAdd(SatAdd(TempExtract, NewFiles), Backup), History), Zip), Reserve);
    }

    public static bool Check(string zipPath, string? tempDir, string targetDir, string backupDir, ulong reserveBytes, Action<string> log, out string error)
    {
        error = string.Empty;
        try
        {
            string targetFull = Path.GetFullPath(targetDir);
            string backupFull = Path.GetFullPath(backupDir);
            string backupParent = Path.GetDirectoryName(backupFull.TrimEnd('\\', '/')) ?? backupFull;

            // 待安装文件清单（相对路径 + 解压后大小）：解压前取自 zip 目录，解压后取自实际临时文件。
            var items = new List<(string Rel, ulong Size)>();
            if (tempDir is not null)
            {
                if (!Directory.Exists(tempDir))
                {
                    error = "临时解压目录不存在，无法核算磁盘空间：" + tempDir;
                    return false;
                }
                foreach (string f in Directory.EnumerateFiles(tempDir, "*", SearchOption.AllDirectories))
                {
                    string rel = Path.GetRelativePath(tempDir, f);
                    items.Add((rel, (ulong)new FileInfo(f).Length));
                }
            }
            else
            {
                if (!File.Exists(zipPath))
                {
                    error = "更新包不存在，无法核算磁盘空间：" + zipPath;
                    return false;
                }
                using var zip = ZipFile.OpenRead(zipPath);
                foreach (var e in zip.Entries)
                {
                    if (string.IsNullOrEmpty(e.FullName)) continue;
                    if (e.FullName.EndsWith('/') || e.FullName.EndsWith('\\')) continue; // 目录条目
                    items.Add((e.FullName, (ulong)e.Length));
                }
            }

            ulong newBytes = 0;
            ulong backupBytes = 0;
            foreach (var (rel, size) in items)
            {
                newBytes = SatAdd(newBytes, size);
                string? dst = TryResolveTargetPath(targetFull, rel);
                if (dst is null) continue;
                try
                {
                    if (File.Exists(dst)) backupBytes = SatAdd(backupBytes, (ulong)new FileInfo(dst).Length);
                }
                catch
                {
                    // 单个旧文件读不到大小时忽略该文件（后面的真实备份阶段还会再校验）
                }
            }
            ulong zipBytes = 0;
            try { if (File.Exists(zipPath)) zipBytes = (ulong)new FileInfo(zipPath).Length; } catch { }

            string targetRoot = NormalizeRoot(targetFull);
            string tempRoot = NormalizeRoot(Path.GetTempPath());
            var volumes = new Dictionary<string, VolumeNeed>(StringComparer.OrdinalIgnoreCase);
            VolumeNeed GetVolume(string root)
            {
                if (!volumes.TryGetValue(root, out var v))
                {
                    v = new VolumeNeed { Root = root };
                    volumes[root] = v;
                }
                return v;
            }

            var tv = GetVolume(targetRoot);
            tv.NewFiles = SatAdd(tv.NewFiles, newBytes);
            tv.Zip = SatAdd(tv.Zip, zipBytes);

            // 备份落在 %LOCALAPPDATA%\OpticalBench\updater-backups\<时间戳>，按备份所在卷计；
            // 同一备份根目录下已存在的历史备份（更新成功后才清理）也要算进需求。
            var bv = GetVolume(NormalizeRoot(backupFull));
            bv.Backup = SatAdd(bv.Backup, backupBytes);
            ulong historyBytes = 0;
            try
            {
                if (Directory.Exists(backupParent))
                {
                    foreach (string f in Directory.EnumerateFiles(backupParent, "*", SearchOption.AllDirectories))
                    {
                        try { historyBytes = SatAdd(historyBytes, (ulong)new FileInfo(f).Length); } catch { }
                    }
                }
            }
            catch { }
            bv.History = SatAdd(bv.History, historyBytes);

            var tmpv = GetVolume(tempRoot);
            tmpv.TempExtract = SatAdd(tmpv.TempExtract, newBytes);

            foreach (var v in volumes.Values) v.Reserve = reserveBytes;

            log($"磁盘空间预检（{(tempDir is null ? "按更新包目录估算" : "按实际解压结果")}）：待安装 {items.Count} 个文件，解压后 {FormatBytes(newBytes)}，需备份旧文件 {FormatBytes(backupBytes)}，已有历史备份 {FormatBytes(historyBytes)}，更新包 {FormatBytes(zipBytes)}，安全余量 {FormatBytes(reserveBytes)}。");

            foreach (var v in volumes.Values)
            {
                ulong free = GetFreeBytes(v.Root, targetFull);
                ulong need = v.Total;
                log($"  卷 {v.Root}：可用 {FormatBytes(free)}，需求 {FormatBytes(need)}" +
                    $"（解压临时文件 {FormatBytes(v.TempExtract)} + 安装新文件 {FormatBytes(v.NewFiles)} + 备份旧文件 {FormatBytes(v.Backup)} + 历史备份 {FormatBytes(v.History)} + 更新包 {FormatBytes(v.Zip)} + 安全余量 {FormatBytes(v.Reserve)}）");
                if (free < need)
                {
                    var parts = new List<string>();
                    if (v.TempExtract > 0) parts.Add("解压临时文件 " + FormatBytes(v.TempExtract));
                    if (v.NewFiles > 0) parts.Add("安装新文件 " + FormatBytes(v.NewFiles));
                    if (v.Backup > 0) parts.Add("备份旧文件 " + FormatBytes(v.Backup));
                    if (v.History > 0) parts.Add("历史备份 " + FormatBytes(v.History));
                    if (v.Zip > 0) parts.Add("更新包 " + FormatBytes(v.Zip));
                    if (v.Reserve > 0) parts.Add("安全余量 " + FormatBytes(v.Reserve));
                    error = $"磁盘空间不足：卷 {v.Root} 可用 {FormatBytes(free)}，至少需要 {FormatBytes(need)}（{string.Join(" + ", parts)}）。";
                    return false;
                }
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            error = "磁盘空间预检失败：" + ex.Message;
            return false;
        }
    }

    /// <summary>把容量格式化成人类可读的 B/KB/MB/GB/TB/PB/EB（用 InvariantCulture，保证小数点为点）。</summary>
    internal static string FormatBytes(ulong bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB", "PB", "EB"];
        double v = bytes;
        int i = 0;
        while (v >= 1024 && i < units.Length - 1)
        {
            v /= 1024;
            i++;
        }
        if (i == 0) return bytes.ToString(CultureInfo.InvariantCulture) + " B";
        return v.ToString("0.##", CultureInfo.InvariantCulture) + " " + units[i];
    }

    private static ulong SatAdd(ulong a, ulong b) => a > ulong.MaxValue - b ? ulong.MaxValue : a + b;

    /// <summary>把路径根的盘符（如 D:\）统一成大写用于分卷；非盘符路径（UNC）保留原样。</summary>
    private static string NormalizeRoot(string path)
    {
        string root;
        try { root = Path.GetPathRoot(Path.GetFullPath(path)) ?? string.Empty; }
        catch { root = string.Empty; }
        if (root.Length == 0) root = path;
        return root.ToUpperInvariant();
    }

    /// <summary>只对“会落在目标目录内”的相对路径返回目标绝对路径；越界/可疑条目返回 null（交给安全解压去拒绝）。</summary>
    private static string? TryResolveTargetPath(string targetFull, string rel)
    {
        try
        {
            string normalized = rel.Replace('\\', '/');
            if (normalized.Length == 0 || normalized.StartsWith('/')) return null;
            if (normalized.Length >= 2 && normalized[1] == ':') return null;
            foreach (string seg in normalized.Split('/'))
            {
                if (seg == ".." || seg.Contains(':')) return null;
            }
            string rootWithSep = targetFull.EndsWith(Path.DirectorySeparatorChar) ? targetFull : targetFull + Path.DirectorySeparatorChar;
            string candidate = Path.GetFullPath(Path.Combine(targetFull, normalized.Replace('/', Path.DirectorySeparatorChar)));
            if (!candidate.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase)) return null;
            return candidate;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>读取卷可用空间（GetDiskFreeSpaceEx：对本地盘/UNC/配额都有效，返回当前用户实际可用字节数）。</summary>
    private static ulong GetFreeBytes(string root, string fallbackPath)
    {
        string probe = string.IsNullOrEmpty(root) ? fallbackPath : root;
        if (GetDiskFreeSpaceExW(probe, out ulong free, out _, out _)) return free;
        int err = Marshal.GetLastWin32Error();
        // 某些路径 GetDiskFreeSpaceEx 不接受路径根，退回到实际目录再试一次。
        if (!string.Equals(probe, fallbackPath, StringComparison.OrdinalIgnoreCase) &&
            GetDiskFreeSpaceExW(fallbackPath, out free, out _, out _)) return free;
        throw new IOException("无法读取磁盘可用空间（Win32 错误 " + err + "：" + new Win32Exception(err).Message + "）：" + probe);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetDiskFreeSpaceExW(string lpDirectoryName, out ulong lpFreeBytesAvailable, out ulong lpTotalNumberOfBytes, out ulong lpTotalNumberOfFreeBytes);
}
