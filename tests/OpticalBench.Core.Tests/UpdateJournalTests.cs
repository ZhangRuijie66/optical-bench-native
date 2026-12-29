using System.Text;
using OpticalBench.Core.Updates;
using Xunit;

namespace OpticalBench.Core.Tests;

/// <summary>
/// D6：更新日志（journal）的落盘与「上次更新未完成」检测。App 启动时的提示与更新器的恢复都读同一份文件，
/// 因此这里的语义必须与更新器侧一致：正在更新 → applying；成功或回滚成功 → 删除；损坏 → 视为没有。
/// </summary>
public class UpdateJournalTests
{
    private static string MakeTempRoot(string name)
    {
        string root = Path.Combine(Path.GetTempPath(), "ob-journal-tests", name + "-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }

    private static void Cleanup(string root)
    {
        try { Directory.Delete(root, recursive: true); } catch { }
    }

    [Fact]
    public void WriteApplying_Then_PendingIsTrue_AndEntryIsReadable()
    {
        string root = MakeTempRoot("pending");
        string target = Path.Combine(root, "target");
        string backup = Path.Combine(root, "backups", "20260101-000000");
        Directory.CreateDirectory(target);
        Directory.CreateDirectory(backup);
        UpdateJournalStore.BackupsRootOverride = Path.Combine(root, "backups");
        try
        {
            Assert.False(UpdateJournalStore.HasPendingApplying());

            UpdateJournalStore.WriteApplying(target, backup, new[] { Path.Combine(target, "c.txt") });
            Assert.True(UpdateJournalStore.HasPendingApplying());
            Assert.True(UpdateJournalStore.TryRead(out UpdateJournalEntry? entry));
            Assert.NotNull(entry);
            Assert.Equal(UpdateJournalStore.StateApplying, entry!.State);
            Assert.Equal(Path.GetFullPath(target), entry.TargetDir);
            Assert.Single(entry.NewFiles);

            UpdateJournalStore.Delete();
            Assert.False(UpdateJournalStore.HasPendingApplying());
            Assert.False(UpdateJournalStore.TryRead(out _));
        }
        finally
        {
            UpdateJournalStore.BackupsRootOverride = null;
            Cleanup(root);
        }
    }

    [Fact]
    public void CorruptJournal_IsTreatedAsNoPendingUpdate()
    {
        string root = MakeTempRoot("corrupt");
        UpdateJournalStore.BackupsRootOverride = root;
        try
        {
            Directory.CreateDirectory(root);
            File.WriteAllText(UpdateJournalStore.JournalPath, "{ 这不是 JSON", new UTF8Encoding(false));
            Assert.False(UpdateJournalStore.TryRead(out _));
            Assert.False(UpdateJournalStore.HasPendingApplying());
        }
        finally
        {
            UpdateJournalStore.BackupsRootOverride = null;
            Cleanup(root);
        }
    }

    [Fact]
    public void JournalWithNonApplyingState_IsNotPending()
    {
        string root = MakeTempRoot("done");
        UpdateJournalStore.BackupsRootOverride = root;
        try
        {
            Directory.CreateDirectory(root);
            File.WriteAllText(UpdateJournalStore.JournalPath,
                "{\"State\":\"done\",\"TargetDir\":\"C:\\\\x\",\"BackupRoot\":\"C:\\\\y\",\"NewFiles\":[]}",
                new UTF8Encoding(false));
            Assert.True(UpdateJournalStore.TryRead(out UpdateJournalEntry? entry));
            Assert.Equal("done", entry!.State);
            Assert.False(UpdateJournalStore.HasPendingApplying());
        }
        finally
        {
            UpdateJournalStore.BackupsRootOverride = null;
            Cleanup(root);
        }
    }
}
