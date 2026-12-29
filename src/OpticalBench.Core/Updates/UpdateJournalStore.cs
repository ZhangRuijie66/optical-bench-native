using System.Text;
using System.Text.Json;

namespace OpticalBench.Core.Updates;

/// <summary>更新日志（journal）内容：写盘时 State=applying；更新成功或回滚成功后删除。</summary>
public sealed class UpdateJournalEntry
{
    public string State { get; set; } = UpdateJournalStore.StateApplying;
    public string TargetDir { get; set; } = string.Empty;
    public string BackupRoot { get; set; } = string.Empty;
    public string StartedAt { get; set; } = string.Empty;

    /// <summary>本次更新新增（目标目录原先不存在）的文件绝对路径；恢复时要删掉它们。</summary>
    public List<string> NewFiles { get; set; } = new();
}

/// <summary>
/// 更新日志的落盘位置与读写（放在 Core 里，更新器与 App 启动检测共用同一套语义）：
///   * 备份根目录为 <c>%LOCALAPPDATA%\OpticalBench\updater-backups</c>（不再放在安装目录内，
///     不会被更新过程本身覆盖，也不随安装目录一起留在用户可见位置）；
///   * 动目标文件前写 <c>journal.json</c>（State=applying），更新成功或回滚成功后删除；
///   * 若强杀 / 断电导致日志残留，下次更新器启动时会据此从备份恢复，App 启动时也会提示用户。
/// </summary>
public static class UpdateJournalStore
{
    public const string StateApplying = "applying";

    /// <summary>
    /// 备份根目录覆盖（仅供测试使用；生产环境保持 null）。
    /// App 与更新器共享同一实现，测试可把它指向临时目录。
    /// </summary>
    public static string? BackupsRootOverride { get; set; }

    public static string BackupsRoot =>
        BackupsRootOverride ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OpticalBench", "updater-backups");

    public static string JournalPath => Path.Combine(BackupsRoot, "journal.json");

    /// <summary>写入「正在更新」日志（原子替换：先写 .tmp 再改名）。</summary>
    public static void WriteApplying(string targetDir, string backupRoot, IEnumerable<string> newFiles)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(targetDir);
        ArgumentException.ThrowIfNullOrWhiteSpace(backupRoot);
        Directory.CreateDirectory(BackupsRoot);
        var data = new UpdateJournalEntry
        {
            State = StateApplying,
            TargetDir = Path.GetFullPath(targetDir),
            BackupRoot = Path.GetFullPath(backupRoot),
            StartedAt = DateTimeOffset.Now.ToString("O"),
            NewFiles = newFiles.Select(Path.GetFullPath).ToList(),
        };
        string tmp = JournalPath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(data, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
        File.Move(tmp, JournalPath, overwrite: true);
    }

    public static void Delete()
    {
        try
        {
            if (File.Exists(JournalPath)) File.Delete(JournalPath);
        }
        catch
        {
            // 删不掉日志不影响主流程（下次启动会再尝试恢复）
        }
    }

    /// <summary>读日志；不存在或内容损坏返回 false。</summary>
    public static bool TryRead(out UpdateJournalEntry? entry)
    {
        entry = null;
        try
        {
            if (!File.Exists(JournalPath)) return false;
            entry = JsonSerializer.Deserialize<UpdateJournalEntry>(File.ReadAllText(JournalPath));
            return entry is not null;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>是否存在「上次更新没有正常结束」的日志（App 启动检测用，只读，不修改任何文件）。</summary>
    public static bool HasPendingApplying() =>
        TryRead(out UpdateJournalEntry? entry) &&
        entry is not null &&
        string.Equals(entry.State, StateApplying, StringComparison.Ordinal);
}
