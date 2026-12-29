using System.Diagnostics;
using System.Globalization;
using System.Text;
using OpticalBench.Core.Updates;

namespace OpticalBench.Updater;

/// <summary>
/// 光学平台自动更新器（控制台，不引用 WinUI）。
/// 由 App 在退出前以子进程方式启动：等主进程退出 → 校验更新包 SHA-256 → 磁盘空间预检 →
/// 安全解压到临时目录 → 预检目标可写 → 备份旧文件 → 原子替换（失败回滚）→ 成功重启 App。
/// 必须支持从任意路径运行（App 会先把它复制到临时目录再执行，因为它自己所在的安装目录会被覆盖）。
///
/// 失败处理：App 已经退出，所以**任何**失败分支都必须让用户看见并保留可用应用：
///   1) 尽力重新拉起 --restart 指定的旧版应用（若主进程仍在运行则跳过，避免重复启动）；
///   2) 用系统 MessageBox（user32!MessageBoxW，不引入任何 UI 框架）弹出独立提示，说明原因与现状；
///   3) 只有校验失败才删除坏缓存（--zip 指向的坏包），其余失败保留原安装目录不动或回滚。
///
/// 命令行契约：
///   OpticalBench.Updater.exe --zip &lt;包&gt; --target &lt;安装目录&gt; --digest sha256:&lt;hex&gt;
///                           --restart &lt;App exe&gt; --wait-pid &lt;pid&gt; --log &lt;日志&gt;
///                           [--wait-seconds &lt;秒，默认 60&gt;] [--min-free-bytes &lt;安全余量字节，默认 0&gt;]
/// 退出码：成功 0；校验失败 2；其它失败 1。
/// </summary>
public static class Program
{
    public const int ExitOk = 0;
    public const int ExitFailure = 1;
    public const int ExitVerifyFailed = 2;

    /// <summary>等主进程退出的最长秒数。超时即中止更新并保留原状（不再继续）。</summary>
    public const int DefaultWaitSeconds = 60;

    /// <summary>备份目录相对目标目录的名字。</summary>
    public const string BackupDirName = ".update-backup";

    /// <summary>失败提示窗口（MessageBox）的标题。</summary>
    public const string FailureCaption = "光学平台更新未完成";

    public static int Main(string[] args)
    {
        UpdateOptions? opt = null;
        try
        {
            opt = UpdateOptions.Parse(args);
            if (opt.Error is not null)
            {
                // 参数都不对也要让用户看见：能拉起 --restart 就拉起，否则至少弹提示（写日志尽力而为）。
                string badLog = opt.LogPath ?? string.Empty;
                UpdateLog.Append(badLog, "错误：" + opt.Error);
                try { Console.Error.WriteLine("OpticalBench.Updater: " + opt.Error); } catch { }
                return Fail(opt, badLog, "更新器参数错误：" + opt.Error, ExitFailure,
                    relaunch: true,
                    lead: "更新没有开始，安装目录未被改动，原来的版本仍可正常使用。");
            }

            return Run(opt);
        }
        catch (Exception ex)
        {
            // D6 兜底：任何未捕获异常（畸形参数、预检抛错等）都走统一失败出口，
            // 绝不让更新器「悄悄消失」而用户看不到任何提示。
            try
            {
                string log = opt?.LogPath ?? string.Empty;
                UpdateLog.Append(log, "未捕获异常：" + ex);
                try { Console.Error.WriteLine("OpticalBench.Updater: " + ex); } catch { }
                return Fail(opt ?? new UpdateOptions(), log, "更新器内部错误：" + ex.Message, ExitFailure,
                    relaunch: opt is not null && !string.IsNullOrWhiteSpace(opt.RestartPath),
                    lead: "更新已中止，安装目录未被替换，原来的版本仍可正常使用。",
                    relaunchOkText: "已重新启动更新前的应用，可以继续使用。");
            }
            catch
            {
                return ExitFailure;
            }
        }
    }

    /// <summary>核心流程（独立出来便于测试/阅读）。</summary>
    public static int Run(UpdateOptions opt)
    {
        string log = opt.LogPath ?? string.Empty;
        void Log(string s) => UpdateLog.Append(log, s);
        string zipPath = opt.Zip;
        string targetDir = opt.Target;
        string digest = opt.DigestText;

        Log($"开始：pid={Environment.ProcessId} zip={zipPath} target={targetDir} digest={digest} minFreeBytes={opt.MinFreeBytes}");

        // 0a) 先检查上次是否有未完成的更新（强杀 / 断电导致 journal 残留）：有就先从备份恢复。
        //     恢复失败必须中止本次更新——安装目录处于未知状态，再叠加一次替换只会更糟。
        try
        {
            RecoveryOutcome recovery = UpdateRecovery.TryRecoverPending(Log, out string recoveryDetail);
            if (recovery == RecoveryOutcome.Failed)
            {
                Log("错误：上次更新未完成且无法自动恢复，已中止本次更新：" + recoveryDetail);
                return Fail(opt, log, "上次更新未完成且无法自动恢复：" + recoveryDetail, ExitFailure,
                    relaunch: true,
                    lead: "上次更新没有正常结束，备份也无法自动恢复，已中止本次更新。安装目录可能不完整，建议重新下载安装包覆盖安装。",
                    note: "备份目录：" + UpdateJournal.BackupsRoot);
            }
        }
        catch (Exception rex)
        {
            Log("恢复检测出错，已中止本次更新：" + rex.Message);
            return Fail(opt, log, "检查上次未完成更新时出错，已中止：" + rex.Message, ExitFailure,
                relaunch: true,
                lead: "无法确认上次更新是否完整结束，已中止本次更新。安装目录未被改动，原来的版本仍可正常使用。");
        }

        // 0) 等主进程退出（最多 opt.WaitSeconds 秒）。超时/出错一律中止并保留原状，不进入半更新状态。
        try
        {
            if (opt.WaitPid is int pid && pid > 0)
            {
                bool exited = WaitForExit(pid, TimeSpan.FromSeconds(opt.WaitSeconds));
                if (exited) Log($"主进程 {pid} 已退出。");
                else
                {
                    bool stillRunning = IsProcessAlive(pid);
                    Log($"等待主进程 {pid} 退出超时（{opt.WaitSeconds} 秒），中止更新，未改动任何文件。");
                    return Fail(opt, log, $"等待主程序退出超时（{opt.WaitSeconds} 秒），已中止更新，未改动任何文件。", ExitFailure,
                        relaunch: !stillRunning,
                        lead: stillRunning
                            ? "更新已中止，安装目录未被改动；原程序仍在运行。"
                            : "更新已中止，安装目录未被改动，原来的版本仍可正常使用。",
                        relaunchOkText: "已重新启动更新前的应用，可以继续使用。",
                        relaunchAliveText: "原程序仍在运行，无需重新打开。");
                }
            }
            else Log("未指定 --wait-pid，跳过等待。");
        }
        catch (Exception ex)
        {
            bool stillRunning = opt.WaitPid is int wpid && wpid > 0 && IsProcessAlive(wpid);
            Log("等待主进程时出错，中止更新：" + ex.Message);
            return Fail(opt, log, $"等待主程序退出时出错，已中止更新：{ex.Message}", ExitFailure,
                relaunch: !stillRunning,
                lead: stillRunning
                    ? "更新已中止，安装目录未被改动；原程序仍在运行。"
                    : "更新已中止，安装目录未被改动，原来的版本仍可正常使用。",
                relaunchOkText: "已重新启动更新前的应用，可以继续使用。",
                relaunchAliveText: "原程序仍在运行，无需重新打开。");
        }

        // 1) 校验（fail-closed）：VerifyFile 失败即中止，不动安装目录任何文件。退出码 2。
        //    校验值格式正确但内容不符（或读包失败）时，--zip 就是坏缓存：删除它，避免下次重试永远命中同一份坏包。
        Log("校验更新包 SHA-256 …");
        if (!UpdateIntegrity.VerifyFile(zipPath, digest, out string verifyError))
        {
            Log("错误：校验失败，未改动任何文件：" + verifyError);
            string? cacheNote = null;
            if (UpdateIntegrity.TryParseDigest(digest, out _))
            {
                if (File.Exists(zipPath))
                {
                    try
                    {
                        File.SetAttributes(zipPath, FileAttributes.Normal);
                        File.Delete(zipPath);
                        Log("已删除校验失败的坏缓存：" + zipPath);
                        cacheNote = "校验失败的更新包缓存已删除，下次更新会重新下载。";
                    }
                    catch (Exception dex)
                    {
                        Log("警告：删除坏缓存失败：" + dex.Message);
                        cacheNote = $"删除校验失败的坏缓存失败：{dex.Message}。请手动删除后重试：{zipPath}";
                    }
                }
            }
            return Fail(opt, log, "更新包完整性校验失败：" + verifyError, ExitVerifyFailed,
                relaunch: true,
                lead: "更新已中止，安装目录未被改动，原来的版本仍可正常使用。",
                note: cacheNote,
                relaunchOkText: "已重新启动更新前的应用，可以继续使用。");
        }
        Log("校验通过。");

        // 2) 磁盘空间预检（解压前，按 zip 目录估算）。不够就失败并保留原状，不写任何文件。
        string backupRoot = Path.Combine(UpdateJournal.BackupsRoot, DateTime.Now.ToString("yyyyMMdd-HHmmss-fff"));
        if (!DiskSpaceGuard.Check(zipPath, tempDir: null, targetDir, backupRoot, opt.MinFreeBytes, Log, out string diskError))
        {
            Log("错误：磁盘空间预检未通过，未改动任何文件：" + diskError);
            return Fail(opt, log, diskError, ExitFailure,
                relaunch: true,
                lead: "更新已中止，安装目录未被改动，原来的版本仍可正常使用。",
                relaunchOkText: "已重新启动更新前的应用，可以继续使用。");
        }

        // 3) 解压到临时目录（%TEMP% 下独立目录——失败也不污染 target）。
        string tempDir = Path.Combine(Path.GetTempPath(), "OpticalBench.Update." + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(tempDir);
            Log("解压到临时目录：" + tempDir);
            if (!UpdateIntegrity.ExtractZipSafely(zipPath, tempDir, out string extractError))
            {
                Log("错误：解压失败：" + extractError);
                return Fail(opt, log, "更新包解压失败：" + extractError, ExitFailure,
                    relaunch: true,
                    lead: "更新已中止，安装目录未被改动，原来的版本仍可正常使用。",
                    relaunchOkText: "已重新启动更新前的应用，可以继续使用。");
            }

            // 3b) 替换前按实际解压结果再查一次磁盘空间（可用空间可能在解压期间变化）。
            if (!DiskSpaceGuard.Check(zipPath, tempDir, targetDir, backupRoot, opt.MinFreeBytes, Log, out diskError))
            {
                Log("错误：替换前磁盘空间复核未通过，未改动安装目录：" + diskError);
                return Fail(opt, log, diskError, ExitFailure,
                    relaunch: true,
                    lead: "更新已中止，安装目录未被改动，原来的版本仍可正常使用。",
                    relaunchOkText: "已重新启动更新前的应用，可以继续使用。");
            }

            // 4) 目标只读/可写性预检 → 备份 → 原子替换；替换阶段任何一步失败都回滚。
            try
            {
                UpdateTransaction.PreflightTarget(tempDir, targetDir, Log);
                // 写更新日志（State=applying）后再动目标文件：若中途强杀 / 断电，下次启动可据此从备份恢复。
                var newFiles = new List<string>();
                foreach (string src in Directory.GetFiles(tempDir, "*", SearchOption.AllDirectories))
                {
                    string rel = Path.GetRelativePath(tempDir, src);
                    string dst = Path.Combine(Path.GetFullPath(targetDir), rel);
                    if (!File.Exists(dst)) newFiles.Add(dst);
                }
                UpdateJournal.WriteApplying(targetDir, backupRoot, newFiles);
                UpdateTransaction.Apply(tempDir, targetDir, backupRoot, Log);
            }
            catch (UpdateAbortedException aex)
            {
                Log("错误：更新前检查未通过，未改动安装目录：" + aex.Message);
                UpdateJournal.Delete();
                return Fail(opt, log, aex.Message, ExitFailure,
                    relaunch: true,
                    lead: "更新已中止，安装目录未被改动，原来的版本仍可正常使用。",
                    relaunchOkText: "已重新启动更新前的应用，可以继续使用。");
            }
            catch (UpdateApplyException uex)
            {
                Log("错误：" + uex.Message + (uex.RollbackOk ? "（已回滚）" : "（回滚未完全成功）"));
                if (uex.RollbackOk)
                {
                    UpdateJournal.Delete();
                    return Fail(opt, log, "替换文件失败，已自动回滚到更新前的版本：" + uex.OriginalMessage, ExitFailure,
                        relaunch: true,
                        lead: "更新失败，已回滚到更新前的版本，原版本仍可正常使用。",
                        relaunchOkText: "已重新启动更新前的应用，可以继续使用。");
                }
                // 回滚未完全成功：安装目录可能半新半旧，**不再自动拉起**可能损坏的应用；
                // 保留 journal，下次启动时由 UpdateRecovery 尝试从备份恢复。
                return Fail(opt, log,
                    "替换文件失败，且自动回滚未完全成功：" + uex.OriginalMessage +
                    (string.IsNullOrWhiteSpace(uex.RollbackDetail) ? "" : "；回滚问题：" + uex.RollbackDetail), ExitFailure,
                    relaunch: false,
                    lead: "更新失败，安装目录可能不完整，已停止自动重启以免运行损坏的程序。旧文件备份已保留，请按提示恢复或重新下载完整安装包覆盖安装。",
                    note: "旧文件备份目录：" + uex.BackupRoot,
                    relaunchNote: "未自动启动应用：请先恢复或重新安装后再打开。");
            }

            Log("更新完成。备份在：" + backupRoot);
            UpdateJournal.Delete();
            UpdateJournal.PruneOldBackups(backupRoot);   // 只保留最近一份备份
            // 清理旧版本留在安装目录内的 .update-backup（只清理，不动其他文件）。
            try
            {
                string legacy = Path.Combine(targetDir, BackupDirName);
                if (Directory.Exists(legacy)) Directory.Delete(legacy, recursive: true);
            }
            catch { }
        }
        catch (Exception ex)
        {
            Log("错误：" + ex.Message);
            UpdateJournal.Delete();
            return Fail(opt, log, "更新过程中出错：" + ex.Message, ExitFailure,
                relaunch: true,
                lead: "更新已中止，安装目录未被替换，原来的版本仍可正常使用。",
                relaunchOkText: "已重新启动更新前的应用，可以继续使用。");
        }
        finally
        {
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }
        }

        // 5) 成功后启动 --restart 指定的 exe。
        if (!string.IsNullOrWhiteSpace(opt.RestartPath))
        {
            if (!TryStartApp(opt.RestartPath, out string startError))
            {
                Log("错误：启动新版本失败：" + startError);
                return Fail(opt, log, "更新文件已替换完成，但启动新版本失败：" + startError, ExitFailure,
                    relaunch: true,
                    lead: "更新文件已经替换完成，但新版本没有自动启动。",
                    note: "请手动启动：" + opt.RestartPath,
                    relaunchOkText: "已重新尝试启动应用。");
            }
            Log("已启动：" + opt.RestartPath);
        }
        else Log("未指定 --restart，未启动程序。");

        Log("完成：退出码 0。");
        return ExitOk;
    }

    /// <summary>
    /// 统一的失败出口：记录日志 → 尽力重新拉起应用 → 弹独立提示窗口说明原因 → 返回退出码。
    /// <paramref name="relaunch"/> 为 false 表示主进程仍在运行（超时），不重复拉起。
    /// </summary>
    private static int Fail(UpdateOptions opt, string log, string reason, int exitCode, bool relaunch, string lead,
        string? note = null, string relaunchOkText = "已重新启动更新前的应用，可以继续使用。", string relaunchAliveText = "原程序仍在运行，无需重新打开。",
        string? relaunchNote = null)
    {
        UpdateLog.Append(log, "失败（退出码 " + exitCode + "）：" + reason);
        try { Console.Error.WriteLine("OpticalBench.Updater: " + reason); } catch { }

        string relaunchLine;
        if (relaunch)
        {
            if (TryRelaunch(opt, log, out string? launchError))
                relaunchLine = relaunchOkText;
            else
                relaunchLine = "自动重新启动应用失败：" + launchError +
                    (string.IsNullOrWhiteSpace(opt.RestartPath) ? "。" : "。请手动启动：" + opt.RestartPath + "。");
        }
        else relaunchLine = relaunchNote ?? relaunchAliveText;

        var sb = new StringBuilder();
        sb.AppendLine(lead);
        sb.AppendLine();
        sb.AppendLine("原因：" + reason);
        sb.AppendLine();
        sb.AppendLine(relaunchLine);
        if (!string.IsNullOrWhiteSpace(note)) sb.AppendLine(note);
        if (!string.IsNullOrWhiteSpace(log)) sb.AppendLine("详细日志：" + log);
        string text = sb.ToString().TrimEnd();

        UpdateLog.Append(log, "向用户显示失败提示窗口。");
        if (!PromptWindow.Show(FailureCaption, text, out string promptError))
        {
            // 连提示窗口都弹不出来（极少见：无交互桌面等）：至少写日志与 stderr，不静默。
            UpdateLog.Append(log, "警告：失败提示窗口未能显示：" + promptError);
            try { Console.Error.WriteLine(FailureCaption + Environment.NewLine + text); } catch { }
        }
        UpdateLog.Append(log, "结束：退出码 " + exitCode + "。");
        return exitCode;
    }

    /// <summary>失败时重新拉起更新前的应用：优先 --restart；不存在时退回目标目录下的 OpticalBench.App.exe。</summary>
    private static bool TryRelaunch(UpdateOptions opt, string log, out string? error)
    {
        error = null;
        string? exe = opt.RestartPath;
        if (string.IsNullOrWhiteSpace(exe) || !File.Exists(exe))
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(opt.TargetDir))
                {
                    string candidate = Path.Combine(opt.TargetDir, "OpticalBench.App.exe");
                    if (File.Exists(candidate)) exe = candidate;
                }
            }
            catch { /* 忽略路径非法 */ }
        }
        if (string.IsNullOrWhiteSpace(exe))
        {
            error = "未指定 --restart，找不到可重新启动的应用";
            UpdateLog.Append(log, "失败处理：" + error);
            return false;
        }
        if (!TryStartApp(exe, out string err))
        {
            error = err;
            UpdateLog.Append(log, "失败处理：重新拉起应用失败：" + err);
            return false;
        }
        UpdateLog.Append(log, "失败处理：已重新拉起应用：" + exe);
        return true;
    }

    /// <summary>用 ShellExecute 启动 exe（与更新成功后的重启方式一致）。</summary>
    private static bool TryStartApp(string exe, out string error)
    {
        error = string.Empty;
        try
        {
            if (!File.Exists(exe))
            {
                error = "找不到程序：" + exe;
                return false;
            }
            var psi = new ProcessStartInfo
            {
                FileName = exe,
                WorkingDirectory = Path.GetDirectoryName(exe) ?? string.Empty,
                UseShellExecute = true,
            };
            Process.Start(psi);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>等 pid 退出；到点还没退出返回 false。进程不存在视为已退出。</summary>
    private static bool WaitForExit(int pid, TimeSpan timeout)
    {
        Process p;
        try { p = Process.GetProcessById(pid); }
        catch (ArgumentException) { return true; }   // 进程已不存在
        using (p)
        {
            if (p.HasExited) return true;
            double ms = timeout.TotalMilliseconds;
            int waitMs = ms >= int.MaxValue ? int.MaxValue : (int)Math.Max(0, ms);
            if (p.WaitForExit(waitMs)) return true;
            return p.HasExited;
        }
    }

    /// <summary>进程是否还活着（拿不准时按“活着”处理，避免与仍运行的主进程重复启动）。</summary>
    private static bool IsProcessAlive(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            return !p.HasExited;
        }
        catch (ArgumentException) { return false; }
        catch { return true; }
    }
}

/// <summary>解析下来的命令行参数（--zip/--target/--digest/--restart/--wait-pid/--wait-seconds/--log/--min-free-bytes）。</summary>
public sealed class UpdateOptions
{
    public string? ZipPath { get; set; }
    public string? TargetDir { get; set; }
    public string? Digest { get; set; }
    public string? RestartPath { get; set; }
    public int? WaitPid { get; set; }
    public string? LogPath { get; set; }
    public int WaitSeconds { get; set; } = Program.DefaultWaitSeconds;

    /// <summary>磁盘空间预检要求的最低剩余空间（安全余量，字节；默认 0；调大可用于模拟空间不足）。</summary>
    public ulong MinFreeBytes { get; set; }

    /// <summary>解析失败的原因（null 表示 OK）。</summary>
    public string? Error { get; set; }

    /// <summary>解析 <c>--key value</c> 形式（也接受 <c>--key=value</c>）。未知参数报错。</summary>
    public static UpdateOptions Parse(string[] args)
    {
        var o = new UpdateOptions();
        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            string key = a;
            string? val = null;
            if (a.StartsWith("--", StringComparison.Ordinal))
            {
                int eq = a.IndexOf('=');
                if (eq > 0) { key = a[..eq]; val = a[(eq + 1)..]; }
            }
            string Need(string k)
            {
                if (val is not null) return val;
                if (i + 1 < args.Length) return args[++i];
                o.Error ??= $"参数 {k} 缺少取值";
                return string.Empty;
            }

            switch (key)
            {
                case "--zip": o.ZipPath = Need(key); break;
                case "--target": o.TargetDir = Need(key); break;
                case "--digest": o.Digest = Need(key); break;
                case "--restart": o.RestartPath = Need(key); break;
                case "--log": o.LogPath = Need(key); break;
                case "--wait-pid":
                    string s = Need(key);
                    if (!int.TryParse(s, out int pid)) o.Error ??= $"--wait-pid 不是整数：{s}";
                    else o.WaitPid = pid;
                    break;
                case "--wait-seconds":
                    string ws = Need(key);
                    if (!int.TryParse(ws, out int wsec) || wsec < 0) o.Error ??= $"--wait-seconds 不是非负整数：{ws}";
                    else o.WaitSeconds = wsec;
                    break;
                case "--min-free-bytes":
                    string mf = Need(key);
                    if (!ulong.TryParse(mf, NumberStyles.None, CultureInfo.InvariantCulture, out ulong mfb))
                        o.Error ??= $"--min-free-bytes 不是非负整数（字节）：{mf}";
                    else o.MinFreeBytes = mfb;
                    break;
                default:
                    o.Error ??= $"未知参数：{a}";
                    break;
            }
        }

        if (o.Error is not null) return o;
        if (string.IsNullOrWhiteSpace(o.ZipPath)) o.Error = "缺少 --zip";
        else if (string.IsNullOrWhiteSpace(o.TargetDir)) o.Error = "缺少 --target";
        else if (string.IsNullOrWhiteSpace(o.Digest)) o.Error = "缺少 --digest（必须提供 sha256:<hex>）";
        return o;
    }

    /// <summary>解析成功后保证非空的必填项（调用前须确认 <see cref="Error"/> 为 null）。</summary>
    public string Zip => ZipPath ?? string.Empty;
    public string Target => TargetDir ?? string.Empty;
    public string DigestText => Digest ?? string.Empty;
}
