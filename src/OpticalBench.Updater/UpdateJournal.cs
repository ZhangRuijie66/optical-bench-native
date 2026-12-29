using OpticalBench.Core.Updates;

namespace OpticalBench.Updater;

/// <summary>
/// 更新日志与备份目录的更新器侧入口：读写语义在 <see cref="UpdateJournalStore"/>（Core），
/// 这里只补两件只属于更新器的操作——「只保留最近一份备份」与「从备份恢复未完成的更新」。
/// </summary>
internal static class UpdateJournal
{
    public const string StateApplying = UpdateJournalStore.StateApplying;

    /// <summary>测试用：覆盖备份根目录（转发到 Core 的同一开关）。</summary>
    internal static string? RootOverride
    {
        get => UpdateJournalStore.BackupsRootOverride;
        set => UpdateJournalStore.BackupsRootOverride = value;
    }

    public static string BackupsRoot => UpdateJournalStore.BackupsRoot;

    public static string JournalPath => UpdateJournalStore.JournalPath;

    public static void WriteApplying(string targetDir, string backupRoot, IEnumerable<string> newFiles) =>
        UpdateJournalStore.WriteApplying(targetDir, backupRoot, newFiles);

    public static void Delete() => UpdateJournalStore.Delete();

    public static bool TryRead(out UpdateJournalEntry? entry) => UpdateJournalStore.TryRead(out entry);

    /// <summary>只保留最近一份备份：删除备份根目录下除 <paramref name="keepBackupRoot"/> 外的全部目录。</summary>
    public static void PruneOldBackups(string keepBackupRoot)
    {
        try
        {
            if (!Directory.Exists(BackupsRoot)) return;
            string keep = Path.GetFullPath(keepBackupRoot).TrimEnd('\\', '/');
            foreach (string dir in Directory.GetDirectories(BackupsRoot))
            {
                if (string.Equals(Path.GetFullPath(dir).TrimEnd('\\', '/'), keep, StringComparison.OrdinalIgnoreCase)) continue;
                try { DeleteTree(dir); } catch { }
            }
        }
        catch
        {
            // 清理旧备份失败不影响本次更新
        }
    }

    private static void DeleteTree(string dir)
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
}

/// <summary>恢复尝试的三种结果。</summary>
internal enum RecoveryOutcome
{
    /// <summary>没有未完成的更新（无日志，或日志不是 applying）。</summary>
    None,

    /// <summary>已从备份恢复，journal 已删除。</summary>
    Recovered,

    /// <summary>存在未完成的更新但无法恢复（备份缺失 / 为空 / 路径异常 / 拷贝失败）；journal 保留。</summary>
    Failed,
}

/// <summary>下次启动检测未完成的更新（journal 仍为 applying）并从备份恢复目标目录。</summary>
internal static class UpdateRecovery
{
    /// <summary>
    /// 返回 <see cref="RecoveryOutcome.Failed"/> 时，调用方**必须中止**本次更新：
    /// 安装目录处于未知的半更新状态，再往上叠加一次替换只会让问题更难收拾。
    /// </summary>
    public static RecoveryOutcome TryRecoverPending(Action<string> log, out string detail)
    {
        detail = string.Empty;
        if (!UpdateJournal.TryRead(out UpdateJournalEntry? data) || data is null) return RecoveryOutcome.None;
        if (!string.Equals(data.State, UpdateJournal.StateApplying, StringComparison.Ordinal))
        {
            UpdateJournal.Delete();
            return RecoveryOutcome.None;
        }
        if (string.IsNullOrWhiteSpace(data.BackupRoot) || string.IsNullOrWhiteSpace(data.TargetDir))
        {
            log("发现未完成的更新日志但内容不完整，已丢弃。");
            UpdateJournal.Delete();
            return RecoveryOutcome.None;
        }

        string backupRoot = Path.GetFullPath(data.BackupRoot);
        string backupsRoot = Path.GetFullPath(UpdateJournal.BackupsRoot);
        if (!backupRoot.StartsWith(backupsRoot, StringComparison.OrdinalIgnoreCase))
        {
            detail = "更新日志中的备份目录不在预期位置，拒绝恢复：" + backupRoot;
            log(detail);
            return RecoveryOutcome.Failed;
        }
        if (!Directory.Exists(backupRoot))
        {
            detail = "备份目录不存在，无法自动恢复：" + backupRoot;
            log(detail);
            return RecoveryOutcome.Failed;
        }
        if (!Directory.EnumerateFiles(backupRoot, "*", SearchOption.AllDirectories).Any())
        {
            detail = "备份目录为空，无法自动恢复：" + backupRoot;
            log(detail);
            return RecoveryOutcome.Failed;
        }

        try
        {
            int restored = 0;
            foreach (string f in Directory.EnumerateFiles(backupRoot, "*", SearchOption.AllDirectories))
            {
                string rel = Path.GetRelativePath(backupRoot, f);
                string dst = Path.Combine(data.TargetDir, rel);
                string? parent = Path.GetDirectoryName(dst);
                if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
                if (File.Exists(dst))
                {
                    try { File.SetAttributes(dst, FileAttributes.Normal); } catch { }
                }
                File.Copy(f, dst, overwrite: true);
                restored++;
            }
            int removed = 0;
            foreach (string nf in data.NewFiles)
            {
                try
                {
                    if (File.Exists(nf))
                    {
                        File.SetAttributes(nf, FileAttributes.Normal);
                        File.Delete(nf);
                        removed++;
                    }
                }
                catch { }
            }
            UpdateJournal.Delete();
            detail = $"检测到未完成的更新，已从备份恢复 {restored} 个文件并移除 {removed} 个新增文件。";
            log(detail);
            return RecoveryOutcome.Recovered;
        }
        catch (Exception ex)
        {
            detail = "从备份恢复失败：" + ex.Message;
            log(detail);
            return RecoveryOutcome.Failed;
        }
    }
}
