using OpticalBench.Updater;
using Xunit;

namespace OpticalBench.Updater.Tests;

/// <summary>
/// 更新器的端到端测试（D6）：命令行解析、磁盘空间预检、替换 / 回滚、更新日志与崩溃后恢复、备份保留策略。
/// 只测纯文件系统逻辑；弹窗（user32 MessageBoxW）与进程重启不在测试范围内（会阻塞或依赖桌面会话）。
/// </summary>
public class UpdaterTests
{
    private sealed class TempTree : IDisposable
    {
        public string Root { get; }

        public TempTree(string name)
        {
            Root = Path.Combine(Path.GetTempPath(), "ob-updater-tests", name + "-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
        }

        public string Dir(string rel)
        {
            string p = Path.Combine(Root, rel);
            Directory.CreateDirectory(p);
            return p;
        }

        public void Dispose()
        {
            try
            {
                foreach (string f in Directory.EnumerateFiles(Root, "*", SearchOption.AllDirectories))
                {
                    try { File.SetAttributes(f, FileAttributes.Normal); } catch { }
                }
                Directory.Delete(Root, recursive: true);
            }
            catch { }
        }
    }

    private static string Hex64 => new('a', 64);

    // ------------------------------------------------------------------ 命令行解析

    [Fact]
    public void Parse_MissingZip_ReportsMissingArgument()
    {
        UpdateOptions o = UpdateOptions.Parse(new[] { "--target", "t", "--digest", "sha256:" + Hex64 });
        Assert.NotNull(o.Error);
        Assert.Contains("--zip", o.Error);
    }

    [Fact]
    public void Parse_AcceptsBothSeparatedAndEqualsForms()
    {
        UpdateOptions o = UpdateOptions.Parse(new[]
        {
            "--zip=z.zip", "--target", "t", "--digest=sha256:" + Hex64, "--wait-seconds=5", "--min-free-bytes=1024",
        });
        Assert.Null(o.Error);
        Assert.Equal("z.zip", o.Zip);
        Assert.Equal("t", o.Target);
        Assert.Equal(5, o.WaitSeconds);
        Assert.Equal(1024UL, o.MinFreeBytes);
    }

    [Fact]
    public void Parse_UnknownArgument_IsRejected()
    {
        UpdateOptions o = UpdateOptions.Parse(new[] { "--zip", "z", "--target", "t", "--digest", "sha256:" + Hex64, "--nope", "x" });
        Assert.NotNull(o.Error);
        Assert.Contains("--nope", o.Error);
    }

    // ------------------------------------------------------------------ 磁盘空间预检

    [Fact]
    public void FormatBytes_UsesInvariantUnits()
    {
        Assert.Equal("0 B", DiskSpaceGuard.FormatBytes(0));
        Assert.Equal("1 KB", DiskSpaceGuard.FormatBytes(1024));
        Assert.Equal("1.5 MB", DiskSpaceGuard.FormatBytes(1572864));
    }

    [Fact]
    public void DiskSpaceGuard_InsufficientReserve_FailsWithChineseReason()
    {
        using var t = new TempTree("disk");
        string target = t.Dir("target");
        File.WriteAllText(Path.Combine(target, "a.bin"), new string('x', 4096));
        string payload = t.Dir("payload");
        File.WriteAllText(Path.Combine(payload, "a.bin"), new string('y', 8192));
        string backup = Path.Combine(t.Dir("backups"), "20260101-000000-000");
        var log = new List<string>();

        bool tooTight = DiskSpaceGuard.Check(string.Empty, payload, target, backup, ulong.MaxValue, log.Add, out string error);
        Assert.False(tooTight);
        Assert.Contains("磁盘空间不足", error);

        bool ok = DiskSpaceGuard.Check(string.Empty, payload, target, backup, 0, log.Add, out string okError);
        Assert.True(ok, okError);
        Assert.Equal(string.Empty, okError);
        Assert.Contains(log, s => s.Contains("历史备份"));
    }

    // ------------------------------------------------------------------ 替换与回滚

    [Fact]
    public void Apply_ReplacesFiles_BacksUpOverwrittenOnly_AndLeavesNewFiles()
    {
        using var t = new TempTree("ok");
        string target = t.Dir("target");
        File.WriteAllText(Path.Combine(target, "a.txt"), "old-a");
        File.WriteAllText(Path.Combine(target, "keep.txt"), "keep");
        string payload = t.Dir("payload");
        File.WriteAllText(Path.Combine(payload, "a.txt"), "new-a");
        File.WriteAllText(Path.Combine(payload, "c.txt"), "new-c");
        string backup = Path.Combine(t.Dir("backups"), "20260101-000001");

        UpdateTransaction.PreflightTarget(payload, target, _ => { });
        UpdateTransaction.Apply(payload, target, backup, _ => { });

        Assert.Equal("new-a", File.ReadAllText(Path.Combine(target, "a.txt")));
        Assert.Equal("new-c", File.ReadAllText(Path.Combine(target, "c.txt")));
        Assert.Equal("keep", File.ReadAllText(Path.Combine(target, "keep.txt")));
        Assert.Equal("old-a", File.ReadAllText(Path.Combine(backup, "a.txt")));
        Assert.False(File.Exists(Path.Combine(backup, "c.txt")), "新增文件不应进入备份");
        Assert.Empty(Directory.GetFiles(target, "*.ob-new-*"));
    }

    [Fact]
    public void Apply_LockedTargetFile_RollsBackEveryReplacedFile()
    {
        using var t = new TempTree("rollback");
        string target = t.Dir("target");
        string a = Path.Combine(target, "a.txt");
        string b = Path.Combine(target, "b.txt");
        File.WriteAllText(a, "old-a");
        File.WriteAllText(b, "old-b");

        string payload = t.Dir("payload");
        File.WriteAllText(Path.Combine(payload, "a.txt"), "new-a");
        File.WriteAllText(Path.Combine(payload, "b.txt"), "new-b");
        File.WriteAllText(Path.Combine(payload, "c.txt"), "new-c");
        string backup = Path.Combine(t.Dir("backups"), "20260101-000002");

        UpdateTransaction.PreflightTarget(payload, target, _ => { });
        using (var hold = new FileStream(b, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            // 目标文件被独占打开（不允许删除共享）→ 替换阶段失败 → 必须回滚已替换的文件。
            var ex = Assert.Throws<UpdateApplyException>(
                () => UpdateTransaction.Apply(payload, target, backup, _ => { }));
            Assert.True(ex.RollbackOk, "回滚应成功：" + ex.RollbackDetail);
        }

        Assert.Equal("old-a", File.ReadAllText(a));
        Assert.Equal("old-b", File.ReadAllText(b));
        Assert.False(File.Exists(Path.Combine(target, "c.txt")), "回滚后不应留下本次新增的文件");
        Assert.Empty(Directory.GetFiles(target, "*.ob-new-*"));
        Assert.False(Directory.Exists(backup), "回滚成功后应清理本次备份目录");
    }

    [Fact]
    public void Preflight_ReadOnlyTargetFile_AbortsWithoutTouchingAnything()
    {
        using var t = new TempTree("readonly");
        string target = t.Dir("target");
        string a = Path.Combine(target, "a.txt");
        File.WriteAllText(a, "old-a");
        File.SetAttributes(a, FileAttributes.ReadOnly);
        string payload = t.Dir("payload");
        File.WriteAllText(Path.Combine(payload, "a.txt"), "new-a");
        string backup = Path.Combine(t.Dir("backups"), "20260101-000003");

        try
        {
            var ex = Assert.Throws<UpdateAbortedException>(() => UpdateTransaction.PreflightTarget(payload, target, _ => { }));
            Assert.Contains("只读", ex.Message);
        }
        finally
        {
            File.SetAttributes(a, FileAttributes.Normal);
        }
        Assert.Equal("old-a", File.ReadAllText(a));
        Assert.False(Directory.Exists(backup));
    }

    // ------------------------------------------------------------------ 更新日志与崩溃恢复

    [Fact]
    public void Recovery_PendingJournal_RestoresBackupAndRemovesNewFiles()
    {
        using var t = new TempTree("recover");
        string target = t.Dir("target");
        string a = Path.Combine(target, "a.txt");
        string c = Path.Combine(target, "c.txt");
        File.WriteAllText(a, "new-a");   // 半更新状态（已被替换）
        File.WriteAllText(c, "new-c");   // 本次新增

        string backupsRoot = t.Dir("backups");
        string backup = Path.Combine(backupsRoot, "20260101-000004");
        Directory.CreateDirectory(backup);
        File.WriteAllText(Path.Combine(backup, "a.txt"), "old-a");

        UpdateJournal.RootOverride = backupsRoot;
        try
        {
            UpdateJournal.WriteApplying(target, backup, new[] { c });
            Assert.True(File.Exists(UpdateJournal.JournalPath));

            RecoveryOutcome recovered = UpdateRecovery.TryRecoverPending(_ => { }, out string detail);
            Assert.Equal(RecoveryOutcome.Recovered, recovered);
            Assert.Contains("恢复", detail);
            Assert.Equal("old-a", File.ReadAllText(a));
            Assert.False(File.Exists(c), "恢复后应删掉本次新增的文件");
            Assert.False(File.Exists(UpdateJournal.JournalPath), "恢复后应删除 journal");
        }
        finally
        {
            UpdateJournal.RootOverride = null;
        }
    }

    [Fact]
    public void Recovery_NoJournal_DoesNothing()
    {
        using var t = new TempTree("recover-none");
        string root = t.Dir("backups");
        UpdateJournal.RootOverride = root;
        try
        {
            Assert.Equal(RecoveryOutcome.None, UpdateRecovery.TryRecoverPending(_ => { }, out string detail));
            Assert.Equal(string.Empty, detail);
        }
        finally
        {
            UpdateJournal.RootOverride = null;
        }
    }

    [Fact]
    public void Recovery_JournalOutsideBackupsRoot_IsRefused()
    {
        using var t = new TempTree("recover-outside");
        string root = t.Dir("backups");
        string target = t.Dir("target");
        string outside = t.Dir("outside-backup");
        File.WriteAllText(Path.Combine(outside, "a.txt"), "evil");

        UpdateJournal.RootOverride = root;
        try
        {
            // 直接构造一份指向备份根目录之外的日志：恢复必须拒绝，不能往任意目录写文件。
            Directory.CreateDirectory(root);
            File.WriteAllText(UpdateJournal.JournalPath,
                "{\"State\":\"applying\",\"TargetDir\":\"" + target.Replace("\\", "\\\\") +
                "\",\"BackupRoot\":\"" + outside.Replace("\\", "\\\\") + "\",\"NewFiles\":[]}");
            Assert.Equal(RecoveryOutcome.Failed, UpdateRecovery.TryRecoverPending(_ => { }, out _));
            Assert.False(File.Exists(Path.Combine(target, "a.txt")));
            Assert.True(File.Exists(UpdateJournal.JournalPath), "恢复失败时必须保留 journal，交给下次启动再试");
        }
        finally
        {
            UpdateJournal.RootOverride = null;
        }
    }

    [Fact]
    public void Recovery_MissingBackup_ReportsFailureAndKeepsJournal()
    {
        // 备份被人删掉 / 从未写成：绝不能当成「已恢复」继续更新，必须 Failed 且保留 journal。
        using var t = new TempTree("recover-missing-backup");
        string root = t.Dir("backups");
        string target = t.Dir("target");
        File.WriteAllText(Path.Combine(target, "a.txt"), "half-updated");
        UpdateJournal.RootOverride = root;
        try
        {
            UpdateJournal.WriteApplying(target, Path.Combine(root, "20260101-999999"), Array.Empty<string>());
            Assert.Equal(RecoveryOutcome.Failed, UpdateRecovery.TryRecoverPending(_ => { }, out string detail));
            Assert.Contains("备份目录不存在", detail);
            Assert.True(File.Exists(UpdateJournal.JournalPath));
            Assert.Equal("half-updated", File.ReadAllText(Path.Combine(target, "a.txt")));
        }
        finally
        {
            UpdateJournal.RootOverride = null;
        }
    }

    // ------------------------------------------------------------------ 备份保留策略

    [Fact]
    public void PruneOldBackups_KeepsOnlyTheGivenOne()
    {
        using var t = new TempTree("prune");
        string root = t.Dir("backups");
        string old1 = Path.Combine(root, "20260101-000001");
        string old2 = Path.Combine(root, "20260101-000002");
        string keep = Path.Combine(root, "20260101-000003");
        foreach (string d in new[] { old1, old2, keep })
        {
            Directory.CreateDirectory(d);
            File.WriteAllText(Path.Combine(d, "x.txt"), d);
        }

        UpdateJournal.RootOverride = root;
        try
        {
            UpdateJournal.PruneOldBackups(keep);
        }
        finally
        {
            UpdateJournal.RootOverride = null;
        }

        Assert.True(Directory.Exists(keep));
        Assert.False(Directory.Exists(old1));
        Assert.False(Directory.Exists(old2));
    }
}
