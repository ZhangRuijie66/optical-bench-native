using System.Diagnostics;
using System.IO.Compression;
using OpticalBench.Core.Updates;

namespace OpticalBench.Updater;

/// <summary>
/// 光学平台自动更新器（控制台，不引用 WinUI）。
/// 由 App 在退出前以子进程方式启动：等主进程退出 → 校验更新包 SHA-256 → 安全解压到临时目录 →
/// 备份目标目录中将被覆盖/新增的文件 → 覆盖 → 失败回滚 → 成功重启 App。
/// 必须支持从任意路径运行（App 会先把它复制到临时目录再执行，因为它自己所在的安装目录会被覆盖）。
///
/// 命令行契约：
///   OpticalBench.Updater.exe --zip &lt;包&gt; --target &lt;安装目录&gt; --digest sha256:&lt;hex&gt;
///                           --restart &lt;App exe&gt; --wait-pid &lt;pid&gt; --log &lt;日志&gt;
/// 退出码：成功 0；校验失败 2；其它失败 1。
/// </summary>
public static class Program
{
    public const int ExitOk = 0;
    public const int ExitFailure = 1;
    public const int ExitVerifyFailed = 2;

    /// <summary>等主进程退出的最长秒数（超时继续并记日志）。</summary>
    public const int DefaultWaitSeconds = 60;

    /// <summary>备份目录相对目标目录的名字。</summary>
    public const string BackupDirName = ".update-backup";

    public static int Main(string[] args)
    {
        var opt = UpdateOptions.Parse(args);
        if (opt.Error is not null)
        {
            // 参数都不对就没法知道日志路径（也许刚好有 --log 能凑出来）——尽量写一行。
            if (!string.IsNullOrWhiteSpace(opt.LogPath)) UpdateLog.Append(opt.LogPath, "错误：" + opt.Error);
            Console.Error.WriteLine("OpticalBench.Updater: " + opt.Error);
            return ExitFailure;
        }

        return Run(opt);
    }

    /// <summary>核心流程（独立出来便于测试/阅读）。</summary>
    public static int Run(UpdateOptions opt)
    {
        string log = opt.LogPath ?? string.Empty;
        void Log(string s) => UpdateLog.Append(log, s);
        string zipPath = opt.Zip;
        string targetDir = opt.Target;
        string digest = opt.DigestText;

        Log($"开始：pid={Environment.ProcessId} zip={zipPath} target={targetDir} digest={digest}");

        // 0) 等主进程退出（最多 60 秒；超时继续并记日志）。
        try
        {
            if (opt.WaitPid is int pid && pid > 0)
            {
                bool exited = WaitForExit(pid, TimeSpan.FromSeconds(opt.WaitSeconds));
                if (exited) Log($"主进程 {pid} 已退出。");
                else Log($"等待主进程 {pid} 超时（{opt.WaitSeconds} 秒），继续执行。");
            }
            else Log("未指定 --wait-pid，跳过等待。");
        }
        catch (Exception ex)
        {
            Log("等待主进程时出错（继续）：" + ex.Message);
        }

        // 1) 校验（fail-closed）：VerifyFile 失败即中止，不动任何文件。退出码 2。
        Log("校验更新包 SHA-256 …");
        if (!UpdateIntegrity.VerifyFile(zipPath, digest, out string verifyError))
        {
            Log("错误：校验失败，未改动任何文件：" + verifyError);
            return ExitVerifyFailed;
        }
        Log("校验通过。");

        // 2) 解压到临时目录（也在 target 同盘下，方便之后移动；用 %TEMP% 也可以——失败也不污染 target）。
        string tempDir = Path.Combine(Path.GetTempPath(), "OpticalBench.Update." + Guid.NewGuid().ToString("N"));
        string backupRoot = Path.Combine(targetDir, BackupDirName, DateTime.Now.ToString("yyyyMMdd-HHmmss-fff"));
        try
        {
            Directory.CreateDirectory(tempDir);
            Log("解压到临时目录：" + tempDir);
            if (!UpdateIntegrity.ExtractZipSafely(zipPath, tempDir, out string extractError))
            {
                Log("错误：解压失败：" + extractError);
                return ExitFailure;
            }

            // 3) 备份 → 覆盖；任何一步失败都回滚。
            try
            {
                ApplyUpdate(tempDir, targetDir, backupRoot, Log);
            }
            catch (Exception ex)
            {
                Log("错误：覆盖失败，开始回滚：" + ex.Message);
                try
                {
                    Rollback(tempDir, targetDir, backupRoot, Log);
                    Log("回滚完成。");
                }
                catch (Exception rex)
                {
                    Log("严重：回滚失败：" + rex.Message);
                }
                return ExitFailure;
            }

            Log("更新完成。备份在：" + backupRoot);
        }
        catch (Exception ex)
        {
            Log("错误：" + ex.Message);
            return ExitFailure;
        }
        finally
        {
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }
        }

        // 4) 成功后启动 --restart 指定的 exe。
        if (!string.IsNullOrWhiteSpace(opt.RestartPath))
        {
            try
            {
                if (!File.Exists(opt.RestartPath))
                {
                    Log("错误：--restart 指定的程序不存在：" + opt.RestartPath);
                    return ExitFailure;
                }
                var psi = new ProcessStartInfo
                {
                    FileName = opt.RestartPath,
                    WorkingDirectory = Path.GetDirectoryName(opt.RestartPath) ?? targetDir,
                    UseShellExecute = true,
                };
                Process.Start(psi);
                Log("已启动：" + opt.RestartPath);
            }
            catch (Exception ex)
            {
                Log("错误：启动失败：" + ex.Message);
                return ExitFailure;
            }
        }
        else Log("未指定 --restart，未启动程序。");

        Log("完成：退出码 0。");
        return ExitOk;
    }

    /// <summary>等 pid 退出；到点还没退出返回 false。进程不存在视为已退出。</summary>
    private static bool WaitForExit(int pid, TimeSpan timeout)
    {
        Process p;
        try { p = Process.GetProcessById(pid); }
        catch (ArgumentException) { return true; }   // 进程已不存在
        try
        {
            using (p)
            {
                if (p.HasExited) return true;
                if (p.WaitForExit((int)timeout.TotalMilliseconds)) return true;
                return p.HasExited;
            }
        }
        catch (Exception) { return false; }
    }

    /// <summary>把 tempDir（已解压）的内容备份后覆盖进 targetDir。任何一步失败抛异常（由调用方回滚）。</summary>
    private static void ApplyUpdate(string tempDir, string targetDir, string backupRoot, Action<string> log)
    {
        var files = Directory.GetFiles(tempDir, "*", SearchOption.AllDirectories);
        log($"待覆盖文件 {files.Length} 个；备份到 {backupRoot}");

        foreach (string src in files)
        {
            string rel = Path.GetRelativePath(tempDir, src);
            string dst = Path.Combine(targetDir, rel);

            // 备份要被覆盖的旧文件（存在才算）；覆盖前先记下它。
            if (File.Exists(dst))
            {
                string bak = Path.Combine(backupRoot, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(bak)!);
                File.Copy(dst, bak, overwrite: true);
            }
            else
            {
                // 新文件：记一个标记，回滚时删掉（备份目录里放个 .new 清单）。
                string marker = Path.Combine(backupRoot, ".new.txt");
                Directory.CreateDirectory(backupRoot);
                File.AppendAllText(marker, rel + "\n");
            }
        }

        foreach (string src in files)
        {
            string rel = Path.GetRelativePath(tempDir, src);
            string dst = Path.Combine(targetDir, rel);
            string? parent = Path.GetDirectoryName(dst);
            if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
            File.Copy(src, dst, overwrite: true);
            log("已覆盖：" + rel);
        }
    }

    /// <summary>从备份恢复：被覆盖的文件拷回去；新增的文件删掉。</summary>
    private static void Rollback(string tempDir, string targetDir, string backupRoot, Action<string> log)
    {
        if (Directory.Exists(backupRoot))
        {
            foreach (string bak in Directory.GetFiles(backupRoot, "*", SearchOption.AllDirectories))
            {
                string rel = Path.GetRelativePath(backupRoot, bak);
                if (rel == ".new.txt") continue;
                string dst = Path.Combine(targetDir, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
                File.Copy(bak, dst, overwrite: true);
                log("已恢复：" + rel);
            }
            string newList = Path.Combine(backupRoot, ".new.txt");
            if (File.Exists(newList))
            {
                foreach (string line in File.ReadAllLines(newList))
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    string dst = Path.Combine(targetDir, line);
                    try { if (File.Exists(dst)) File.Delete(dst); } catch { }
                    log("已删除新增：" + line);
                }
            }
        }
    }
}

/// <summary>解析下来的命令行参数（--zip/--target/--digest/--restart/--wait-pid/--log）。</summary>
public sealed class UpdateOptions
{
    public string? ZipPath { get; set; }
    public string? TargetDir { get; set; }
    public string? Digest { get; set; }
    public string? RestartPath { get; set; }
    public int? WaitPid { get; set; }
    public string? LogPath { get; set; }
    public int WaitSeconds { get; set; } = Program.DefaultWaitSeconds;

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
