using System.Diagnostics;
using System.Net.Http;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using OpticalBench.Core.Updates;

namespace OpticalBench.App;

/// <summary>
/// 更新模块：从 GitHub Releases 查最新版 → 比较版本 → 下载 win-x64 的 zip → 退出后由 PowerShell 脚本解压覆盖并重启。
/// 入口：门户页的「检查更新」按钮；每次进门户还会静默查一次（有新版就把按钮改成「发现新版本 vX.Y.Z，点此更新」）。
/// </summary>
public sealed partial class MainPage
{
    private static readonly HttpClient UpdateHttp = CreateUpdateHttp();

    private ReleaseInfo? _latestRelease;
    private bool _updateBusy;

    private static HttpClient CreateUpdateHttp()
    {
        // 下载 98 MB 的更新包可能要几分钟：HttpClient.Timeout 会管到读完响应体，所以不设总超时；
        // 元数据请求在 FetchLatestAsync 里用 20 秒的 CancellationToken 兜底。
        var c = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        c.DefaultRequestHeaders.UserAgent.ParseAdd(GitHubReleases.UserAgent);
        c.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return c;
    }

    /// <summary>更新包缓存目录：%LOCALAPPDATA%\OpticalBench\updates。</summary>
    private static string UpdateCacheDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OpticalBench", "updates");

    private async void PortalUpdateButton_Click(object sender, RoutedEventArgs e)
    {
        if (_updateBusy) return;
        if (_latestRelease is not null && GitHubReleases.IsNewer(_latestRelease, AppVersion.Current))
        {
            await PromptInstallUpdateAsync(_latestRelease);
            return;
        }
        await CheckUpdateAsync(verbose: true);
    }

    /// <summary>进门户时静默查一次：有新版就把按钮改成提示文案；离线 / 出错都不打扰。</summary>
    private async Task AutoCheckUpdateAsync()
    {
        if (_updateBusy) return;
        try
        {
            var info = await FetchLatestAsync();
            _latestRelease = info;
            if (info is not null && GitHubReleases.IsNewer(info, AppVersion.Current))
                PortalUpdateButton.Content = $"发现新版本 v{info.Version}，点此更新";
        }
        catch
        {
            // 静默：没网 / 被墙 / 限流都不打扰
        }
    }

    private static async Task<ReleaseInfo?> FetchLatestAsync()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        string json = await UpdateHttp.GetStringAsync(GitHubReleases.LatestApiUrl(), cts.Token);
        return GitHubReleases.ParseLatest(json);
    }

    /// <summary>检查更新：verbose=true 时用弹窗报告结果（已是最新 / 有新版本 / 失败）。</summary>
    private async Task CheckUpdateAsync(bool verbose)
    {
        if (_updateBusy) return;
        _updateBusy = true;
        PortalUpdateButton.IsEnabled = false;
        if (verbose) PortalUpdateButton.Content = "正在检查更新…";
        try
        {
            var info = await FetchLatestAsync();
            _latestRelease = info;
            if (info is null)
            {
                PortalUpdateButton.Content = "检查更新";
                if (verbose) await ShowUpdateMessageAsync("检查更新", "这个仓库还没有发布版本。");
                return;
            }
            if (GitHubReleases.IsNewer(info, AppVersion.Current))
            {
                PortalUpdateButton.Content = $"发现新版本 v{info.Version}，点此更新";
                if (verbose) await PromptInstallUpdateAsync(info);
            }
            else
            {
                PortalUpdateButton.Content = $"已是最新 v{AppVersion.Current}";
                if (verbose)
                    await ShowUpdateMessageAsync($"已是最新版本 v{AppVersion.Current}",
                        $"GitHub 上最新的是 v{info.Version}，没有可用的更新。");
            }
        }
        catch (Exception ex)
        {
            PortalUpdateButton.Content = "检查更新";
            if (verbose) await ShowUpdateMessageAsync("检查更新失败", ex.Message);
        }
        finally
        {
            _updateBusy = false;
            PortalUpdateButton.IsEnabled = true;
        }
    }

    private async Task ShowUpdateMessageAsync(string title, string text)
    {
        var dialog = new ContentDialog
        {
            Title = title,
            Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap },
            CloseButtonText = "好",
            XamlRoot = RootGrid.XamlRoot,
        };
        await dialog.ShowAsync();
    }

    /// <summary>发现新版本：说明版本 / 更新包大小 / 更新说明，问「下载并更新」。</summary>
    private async Task PromptInstallUpdateAsync(ReleaseInfo info)
    {
        var asset = info.PickWindowsAsset();
        string notes = string.IsNullOrWhiteSpace(info.Notes) ? "（没有更新说明）" : info.Notes.Trim();
        if (notes.Length > 600) notes = notes[..600] + "…";

        if (asset is null)
        {
            await ShowUpdateMessageAsync($"发现新版本 v{info.Version}",
                $"v{info.Version} 的发布里没有可下载的 Windows 更新包（*.zip）。\n\n{notes}");
            return;
        }

        var dialog = new ContentDialog
        {
            Title = $"发现新版本 v{info.Version}",
            Content = new TextBlock
            {
                Text = $"当前版本 v{AppVersion.Current} → 新版本 v{info.Version}\n" +
                       $"下载包：{asset.Name}（{asset.Size / 1048576.0:0.0} MB）\n\n{notes}\n\n" +
                       "下载完成后程序会自动退出、替换文件并重新启动。",
                TextWrapping = TextWrapping.Wrap,
                MaxHeight = 360,
            },
            PrimaryButtonText = "下载并更新",
            CloseButtonText = "稍后",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = RootGrid.XamlRoot,
        };
        if (await dialog.ShowAsync() == ContentDialogResult.Primary)
            await DownloadAndApplyUpdateAsync(info, asset);
    }

    private async Task DownloadAndApplyUpdateAsync(ReleaseInfo info, UpdateAsset asset)
    {
        if (_updateBusy) return;
        _updateBusy = true;
        PortalUpdateButton.IsEnabled = false;
        try
        {
            Directory.CreateDirectory(UpdateCacheDir);
            string zip = Path.Combine(UpdateCacheDir, $"{info.TagName}-{asset.Name}");
            if (!(File.Exists(zip) && new FileInfo(zip).Length == asset.Size && asset.Size > 0))
            {
                PortalFooter.Text = $"正在连接下载服务器（v{info.Version}）…";
                using var headCts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
                using var resp = await UpdateHttp.GetAsync(asset.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, headCts.Token);
                resp.EnsureSuccessStatusCode();
                long total = resp.Content.Headers.ContentLength ?? asset.Size;
                await using var src = await resp.Content.ReadAsStreamAsync();
                await using var dst = File.Create(zip);
                var buf = new byte[81920];
                long done = 0;
                int n;
                int lastPct = -1;
                // 单次读取 60 秒没动静就算超时（避免网络断了永远挂住）
                while ((n = await src.ReadAsync(buf).AsTask().WaitAsync(TimeSpan.FromSeconds(60))) > 0)
                {
                    await dst.WriteAsync(buf.AsMemory(0, n));
                    done += n;
                    int pct = total > 0 ? (int)(done * 100 / total) : 0;
                    if (pct != lastPct && pct % 2 == 0)
                    {
                        lastPct = pct;
                        PortalFooter.Text = $"正在下载更新 v{info.Version} … {pct}%";
                    }
                }
            }

            string? err = ApplyUpdateAndRestart(zip);
            if (err is not null)
            {
                await ShowUpdateMessageAsync("自动更新不可用", err);
            }
        }
        catch (Exception ex)
        {
            await ShowUpdateMessageAsync("下载更新失败", ex.Message);
        }
        finally
        {
            _updateBusy = false;
            PortalUpdateButton.IsEnabled = true;
        }
    }

    /// <summary>
    /// 启动外部脚本：等本进程退出 → 把 zip 解压覆盖到程序目录 → 重新启动 OpticalBench.App.exe；然后本进程退出。
    /// 开发构建（bin\ 下）不自动覆盖，直接返回提示。成功返回 null。
    /// </summary>
    private static string? ApplyUpdateAndRestart(string zipPath)
    {
        string appDir = AppContext.BaseDirectory.TrimEnd('\\', '/');
        if (appDir.Contains("\\bin\\", StringComparison.OrdinalIgnoreCase) ||
            appDir.EndsWith("\\bin", StringComparison.OrdinalIgnoreCase))
            return $"当前是开发构建（{appDir}），不自动覆盖。\n更新包已下载到：{zipPath}";

        string script = Path.Combine(UpdateCacheDir, "apply-update.ps1");
        string log = Path.Combine(UpdateCacheDir, "apply-update.log");
        static string Q(string s) => s.Replace("'", "''");
        string body = string.Join("\n", new[]
        {
            "$ErrorActionPreference = 'Stop'",
            $"$log = '{Q(log)}'",
            "try {",
            "  \"start $(Get-Date -Format o) pid=$PID\" | Out-File -Encoding utf8 -Append -FilePath $log",
            $"  $zip = '{Q(zipPath)}'",
            $"  $dir = '{Q(appDir)}'",
            $"  $waitPid = {Environment.ProcessId}",
            "  try { Wait-Process -Id $waitPid -Timeout 60 -ErrorAction SilentlyContinue } catch {}",
            "  Start-Sleep -Milliseconds 800",
            "  Add-Type -AssemblyName System.IO.Compression.FileSystem",
            "  $z = [System.IO.Compression.ZipFile]::OpenRead($zip)",
            "  try {",
            "    foreach ($e in $z.Entries) {",
            "      if ($e.FullName.EndsWith('/') -or $e.FullName.EndsWith('\\')) { continue }",
            "      $dest = Join-Path $dir $e.FullName",
            "      $parent = Split-Path -Parent $dest",
            "      if (-not (Test-Path $parent)) { New-Item -ItemType Directory -Force -Path $parent | Out-Null }",
            "      [System.IO.Compression.ZipFileExtensions]::ExtractToFile($e, $dest, $true)",
            "    }",
            "  } finally { $z.Dispose() }",
            "  Start-Process -FilePath (Join-Path $dir 'OpticalBench.App.exe')",
            "  \"done $(Get-Date -Format o)\" | Out-File -Encoding utf8 -Append -FilePath $log",
            "} catch { \"ERR: $_\" | Out-File -Encoding utf8 -Append -FilePath $log }",
        });
        // powershell.exe（5.1）对无 BOM 的 UTF-8 会按 ANSI 解码 → 中文路径乱码；必须带 BOM。
        File.WriteAllText(script, body, new System.Text.UTF8Encoding(true));

        Process.Start(new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{script}\"",
            UseShellExecute = true,
            WindowStyle = ProcessWindowStyle.Hidden,
        });
        Application.Current.Exit();
        return null;
    }
}
