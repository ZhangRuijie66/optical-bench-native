using System.Security.Cryptography;

namespace OpticalBench.Updater;

/// <summary>动目标程序文件之前的干净中止（安装目录未被改动，无需回滚）。</summary>
internal sealed class UpdateAbortedException : Exception
{
    public UpdateAbortedException(string message) : base(message) { }
}

/// <summary>替换阶段失败（已尽力回滚；<see cref="RollbackOk"/> 表示旧文件是否全部恢复并校验一致）。</summary>
internal sealed class UpdateApplyException : Exception
{
    public bool RollbackOk { get; }
    public string RollbackDetail { get; }
    public string BackupRoot { get; }
    public string OriginalMessage { get; }

    public UpdateApplyException(string originalMessage, bool rollbackOk, string rollbackDetail, string backupRoot, Exception inner)
        : base(originalMessage, inner)
    {
        OriginalMessage = originalMessage;
        RollbackOk = rollbackOk;
        RollbackDetail = rollbackDetail;
        BackupRoot = backupRoot;
    }
}

/// <summary>
/// 安装目录的文件事务：
///   1) 预检：目标目录/目标文件只读属性 + 每个落点目录写探针（ACL 只读/拒绝写入在这里就失败，目标分毫不动）；
///   2) 备份：把将被覆盖的旧文件逐个复制到 .update-backup\&lt;时间戳&gt; 并校验 SHA-256；
///   3) 替换：新文件先复制到同目录临时名并校验，再用 File.Move(overwrite) 原子替换目标（不会留下半截文件）；
///   4) 任何一步失败：只回滚“已真正替换过”的文件（旧文件从备份拷回并校验哈希，新文件删除，新建空目录清理），
///      回滚成功即清掉本次备份；回滚失败则保留备份目录供恢复，并把问题带回给调用方提示用户。
/// </summary>
internal static class UpdateTransaction
{
    private sealed class PlanItem
    {
        public string Rel { get; }
        public string Src { get; }
        public string Dst { get; }
        public bool Existed { get; set; }
        public FileAttributes OldAttributes { get; set; }
        public string? BackupPath { get; set; }
        public string? BackupHash { get; set; }

        public PlanItem(string rel, string src, string dst)
        {
            Rel = rel;
            Src = src;
            Dst = dst;
        }
    }

    /// <summary>动任何目标文件之前检查目标目录/文件是否只读或不可写。失败抛 <see cref="UpdateAbortedException"/>。</summary>
    public static void PreflightTarget(string tempDir, string targetDir, Action<string> log)
    {
        try
        {
            string targetFull = Path.GetFullPath(targetDir);
            if (!Directory.Exists(targetFull))
                throw new UpdateAbortedException("目标安装目录不存在：" + targetFull);
            FileAttributes dirAttr = File.GetAttributes(targetFull);
            if ((dirAttr & FileAttributes.ReadOnly) != 0)
                throw new UpdateAbortedException("目标安装目录被设为只读，无法写入：" + targetFull);

            string[] files = Directory.GetFiles(tempDir, "*", SearchOption.AllDirectories);
            if (files.Length == 0)
                throw new UpdateAbortedException("更新包里没有可安装的文件。");

            var probedDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string src in files)
            {
                string rel = Path.GetRelativePath(tempDir, src);
                string dst = Path.Combine(targetFull, rel);
                if (File.Exists(dst))
                {
                    FileAttributes a = File.GetAttributes(dst);
                    if ((a & FileAttributes.ReadOnly) != 0)
                        throw new UpdateAbortedException("目标文件是只读的，无法替换：" + dst);
                }

                // 找到落点目录的最近存在祖先（新子目录会被创建），在它里面做写探针。
                string existing = Path.GetDirectoryName(dst) ?? targetFull;
                while (!Directory.Exists(existing))
                {
                    string? parent = Path.GetDirectoryName(existing);
                    if (string.IsNullOrEmpty(parent) || string.Equals(parent, existing, StringComparison.OrdinalIgnoreCase)) break;
                    existing = parent;
                }
                if (!Directory.Exists(existing))
                    throw new UpdateAbortedException("找不到可写入的目标目录：" + existing);
                if (!probedDirs.Add(existing)) continue;

                if (!string.Equals(existing, targetFull, StringComparison.OrdinalIgnoreCase))
                {
                    FileAttributes da = File.GetAttributes(existing);
                    if ((da & FileAttributes.ReadOnly) != 0)
                        throw new UpdateAbortedException("目标目录被设为只读，无法写入：" + existing);
                }

                string probe = Path.Combine(existing, ".ob-update-probe-" + Guid.NewGuid().ToString("N"));
                try
                {
                    using (var fs = new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        fs.WriteByte(0);
                    }
                }
                catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
                {
                    throw new UpdateAbortedException($"目标目录不可写（只读或权限不足）：{existing}（{ex.Message}）");
                }
                finally
                {
                    try { if (File.Exists(probe)) File.Delete(probe); } catch { }
                }
            }

            log($"目标目录可写性预检通过（{files.Length} 个文件，{probedDirs.Count} 个目录）。");
        }
        catch (UpdateAbortedException) { throw; }
        catch (Exception ex)
        {
            throw new UpdateAbortedException("检查目标目录时出错：" + ex.Message);
        }
    }

    /// <summary>
    /// 备份旧文件并原子替换。干净中止（备份阶段失败、目标未改）抛 <see cref="UpdateAbortedException"/>；
    /// 替换阶段失败抛 <see cref="UpdateApplyException"/>，其中带回滚结果。
    /// </summary>
    public static void Apply(string tempDir, string targetDir, string backupRoot, Action<string> log)
    {
        string targetFull = Path.GetFullPath(targetDir);
        string[] files = Directory.GetFiles(tempDir, "*", SearchOption.AllDirectories);
        var plan = new List<PlanItem>(files.Length);
        foreach (string src in files)
        {
            string rel = Path.GetRelativePath(tempDir, src);
            plan.Add(new PlanItem(rel, src, Path.Combine(targetFull, rel)));
        }

        var overwritten = new List<PlanItem>();
        var createdDirs = new List<string>();
        string? stagingPath = null;
        string token = Guid.NewGuid().ToString("N")[..8];
        bool backupDone = false;

        try
        {
            // ---- 备份阶段：只读旧文件/写备份，不碰任何目标程序文件 ----
            try
            {
                Directory.CreateDirectory(backupRoot);
                foreach (var item in plan)
                {
                    if (!File.Exists(item.Dst)) { item.Existed = false; continue; }
                    item.Existed = true;
                    item.OldAttributes = File.GetAttributes(item.Dst);
                    item.BackupPath = Path.Combine(backupRoot, item.Rel);
                    string? bdir = Path.GetDirectoryName(item.BackupPath);
                    if (!string.IsNullOrEmpty(bdir)) Directory.CreateDirectory(bdir);
                    File.Copy(item.Dst, item.BackupPath, overwrite: true);
                    long dstLen = new FileInfo(item.Dst).Length;
                    long bakLen = new FileInfo(item.BackupPath).Length;
                    if (dstLen != bakLen) throw new IOException("备份文件长度不一致：" + item.Rel);
                    string oldHash = Sha256(item.Dst);
                    string bakHash = Sha256(item.BackupPath);
                    if (!string.Equals(oldHash, bakHash, StringComparison.OrdinalIgnoreCase))
                        throw new IOException("备份文件校验不一致：" + item.Rel);
                    item.BackupHash = bakHash;
                }
            }
            catch (Exception bex)
            {
                // 备份阶段失败：目标程序文件一个都没动。清掉本次半成品备份目录，保持原状。
                try { DeleteTreeForce(backupRoot); } catch { }
                try { TryRemoveEmptyParentOf(backupRoot); } catch { }
                throw new UpdateAbortedException("备份旧文件失败，未改动任何程序文件：" + bex.Message);
            }
            backupDone = true;
            log($"备份完成：{plan.Count(i => i.Existed)} 个旧文件 → {backupRoot}；新增 {plan.Count(i => !i.Existed)} 个文件。");

            // ---- 替换阶段：每个文件先写同目录临时文件并校验，再原子替换 ----
            foreach (var item in plan)
            {
                string? parent = Path.GetDirectoryName(item.Dst);
                if (!string.IsNullOrEmpty(parent) && !Directory.Exists(parent))
                {
                    var missing = new List<string>();
                    string? cur = parent;
                    while (!string.IsNullOrEmpty(cur) && !Directory.Exists(cur) &&
                           !string.Equals(cur, targetFull, StringComparison.OrdinalIgnoreCase))
                    {
                        missing.Add(cur);
                        cur = Path.GetDirectoryName(cur);
                    }
                    Directory.CreateDirectory(parent);
                    foreach (string d in missing)
                    {
                        if (!createdDirs.Contains(d, StringComparer.OrdinalIgnoreCase)) createdDirs.Add(d);
                    }
                }

                stagingPath = item.Dst + ".ob-new-" + token;
                if (File.Exists(stagingPath)) File.Delete(stagingPath);
                File.Copy(item.Src, stagingPath, overwrite: false);
                long srcLen = new FileInfo(item.Src).Length;
                long stLen = new FileInfo(stagingPath).Length;
                if (srcLen != stLen) throw new IOException("写入临时文件长度不一致：" + item.Rel);
                if (!string.Equals(Sha256(item.Src), Sha256(stagingPath), StringComparison.OrdinalIgnoreCase))
                    throw new IOException("写入临时文件校验不一致：" + item.Rel);

                if (item.Existed) File.Move(stagingPath, item.Dst, overwrite: true);
                else File.Move(stagingPath, item.Dst);
                stagingPath = null;
                overwritten.Add(item);
                log("已覆盖：" + item.Rel);
            }
        }
        catch (UpdateAbortedException)
        {
            throw;
        }
        catch (Exception ex)
        {
            if (stagingPath is not null)
            {
                try
                {
                    if (File.Exists(stagingPath))
                    {
                        File.SetAttributes(stagingPath, FileAttributes.Normal);
                        File.Delete(stagingPath);
                    }
                }
                catch { }
            }

            if (!backupDone)
            {
                // 理论上前面已包装；兜底保证“目标未改”的语义。
                try { DeleteTreeForce(backupRoot); } catch { }
                try { TryRemoveEmptyParentOf(backupRoot); } catch { }
                throw new UpdateAbortedException("备份旧文件失败，未改动任何程序文件：" + ex.Message);
            }

            // ---- 回滚：只碰真正替换过的文件 ----
            var problems = new List<string>();
            for (int i = overwritten.Count - 1; i >= 0; i--)
            {
                var item = overwritten[i];
                try { RestoreItem(item); }
                catch (Exception rex) { problems.Add(item.Rel + "：" + rex.Message); }
            }
            foreach (string d in createdDirs.OrderByDescending(s => s.Length))
            {
                try
                {
                    if (Directory.Exists(d) && !Directory.EnumerateFileSystemEntries(d).Any()) Directory.Delete(d);
                }
                catch { }
            }

            bool rollbackOk = problems.Count == 0;
            string rollbackDetail = string.Join("；", problems);
            if (rollbackOk)
            {
                try
                {
                    DeleteTreeForce(backupRoot);
                    TryRemoveEmptyParentOf(backupRoot);
                    log("回滚完成，已清理本次备份目录。");
                }
                catch (Exception cex)
                {
                    log("回滚完成；清理备份目录失败（不影响使用）：" + cex.Message);
                }
            }
            else
            {
                log("严重：回滚未完全成功：" + rollbackDetail + "；旧文件备份保留在：" + backupRoot);
            }

            throw new UpdateApplyException(ex.Message, rollbackOk, rollbackDetail, backupRoot, ex);
        }
    }

    /// <summary>恢复一个已替换过的文件：旧文件从备份拷回并校验，新文件直接删除。</summary>
    private static void RestoreItem(PlanItem item)
    {
        if (item.Existed)
        {
            if (File.Exists(item.Dst))
            {
                FileAttributes cur = File.GetAttributes(item.Dst);
                if ((cur & FileAttributes.ReadOnly) != 0) File.SetAttributes(item.Dst, cur & ~FileAttributes.ReadOnly);
            }
            string? parent = Path.GetDirectoryName(item.Dst);
            if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    File.Copy(item.BackupPath!, item.Dst, overwrite: true);
                    break;
                }
                catch (Exception ex) when ((ex is IOException || ex is UnauthorizedAccessException) && attempt < 2)
                {
                    Thread.Sleep(100);
                }
            }
            try { File.SetAttributes(item.Dst, item.OldAttributes); } catch { }
            string restoredHash = Sha256(item.Dst);
            if (!string.Equals(restoredHash, item.BackupHash, StringComparison.OrdinalIgnoreCase))
                throw new IOException("回滚后文件校验与旧版本备份不一致");
        }
        else
        {
            if (!File.Exists(item.Dst)) return;
            FileAttributes cur = File.GetAttributes(item.Dst);
            if ((cur & FileAttributes.ReadOnly) != 0) File.SetAttributes(item.Dst, cur & ~FileAttributes.ReadOnly);
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    File.Delete(item.Dst);
                    break;
                }
                catch (Exception ex) when ((ex is IOException || ex is UnauthorizedAccessException) && attempt < 2)
                {
                    Thread.Sleep(100);
                }
            }
        }
    }

    private static string Sha256(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.SequentialScan);
        byte[] hash = SHA256.HashData(stream);
        return Convert.ToHexString(hash);
    }

    /// <summary>递归删目录：先清掉只读属性，避免备份里的只读文件让清理失败。</summary>
    private static void DeleteTreeForce(string dir)
    {
        if (!Directory.Exists(dir)) return;
        foreach (string f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
        {
            try { File.SetAttributes(f, FileAttributes.Normal); } catch { }
        }
        foreach (string d in Directory.EnumerateDirectories(dir, "*", SearchOption.AllDirectories))
        {
            try { File.SetAttributes(d, FileAttributes.Normal); } catch { }
        }
        try { File.SetAttributes(dir, FileAttributes.Normal); } catch { }
        Directory.Delete(dir, recursive: true);
    }

    private static void TryRemoveEmptyParentOf(string dir)
    {
        try
        {
            string? parent = Path.GetDirectoryName(dir);
            if (!string.IsNullOrEmpty(parent) && Directory.Exists(parent) && !Directory.EnumerateFileSystemEntries(parent).Any())
                Directory.Delete(parent);
        }
        catch { }
    }
}
