using System.Diagnostics;
using System.Net.Http;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using OpticalBench.Core.Updates;

namespace OpticalBench.App;

/// <summary>
/// 更新模块：从 GitHub Releases 查最新版 → 比较版本 → 下载 win-x64 的 zip → App 内校验 SHA-256
/// → 复制自包含的单文件更新器到临时目录并启动 → 本进程退出，由更新器覆盖安装目录并重启。
/// 入口：门户页的「检查更新」按钮；每次进门户还会静默查一次（有新版就把按钮改成「发现新版本 vX.Y.Z，点此更新」）。
/// </summary>
public sealed partial class MainPage
{
    private static readonly HttpClient UpdateHttp = CreateUpdateHttp();

    private ReleaseInfo? _latestRelease;
    // 检查与下载分用两个标志：否则「检查 → 弹窗 → 点下载并更新」会被检查阶段的 busy 自锁。
    private bool _checking;
    private bool _downloading;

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
        if (_checking || _downloading) return;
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
        if (_checking || _downloading) return;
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
        if (_checking || _downloading) return;
        _checking = true;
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
            _checking = false;
            if (!_downloading) PortalUpdateButton.IsEnabled = true;
        }
    }

    private async Task ShowUpdateMessageAsync(string title, string text)
    {
        var dialog = new ContentDialog
        {
            Title = title,
            Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap },
            CloseButtonText = "好",
            RequestedTheme = App.CurrentApp.DialogTheme,   // B7b：对话框跟随应用主题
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
                $"这个发布里没有 Windows 更新包（含 win-x64 的 .zip）。\n\n{notes}");
            return;
        }

        var dialog = new ContentDialog
        {
            Title = $"发现新版本 v{info.Version}",
            Content = new TextBlock
            {
                Text = $"当前版本 v{AppVersion.Current} → 新版本 v{info.Version}\n" +
                       $"下载包：{asset.Name}（{asset.Size / 1048576.0:0.0} MB）\n\n{notes}\n\n" +
                       "下载完成后会先校验 SHA-256，再由更新器替换文件并重新启动。",
                TextWrapping = TextWrapping.Wrap,
                MaxHeight = 360,
            },
            PrimaryButtonText = "下载并更新",
            CloseButtonText = "稍后",
            DefaultButton = ContentDialogButton.Primary,
            RequestedTheme = App.CurrentApp.DialogTheme,   // B7b：对话框跟随应用主题
            XamlRoot = RootGrid.XamlRoot,
        };
        if (await dialog.ShowAsync() == ContentDialogResult.Primary)
            await DownloadAndApplyUpdateAsync(info, asset);
    }

    private async Task DownloadAndApplyUpdateAsync(ReleaseInfo info, UpdateAsset asset)
    {
        if (_downloading) return;
        _downloading = true;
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

            string? err = StartUpdaterAndExit(zip, asset.Digest);
            if (err is not null)
                await ShowUpdateMessageAsync("自动更新不可用", err);
        }
        catch (Exception ex)
        {
            await ShowUpdateMessageAsync("下载更新失败", ex.Message);
        }
        finally
        {
            _downloading = false;
            PortalUpdateButton.IsEnabled = true;
        }
    }

    /// <summary>
    /// 先在 App 内用 Core 的 fail-closed 校验核对更新包；再把发布包里与 App 同级的
    /// 单文件更新器复制到临时目录（安装目录马上会被它覆盖，不能从原地运行），按契约启动后退出本进程。
    /// 开发构建（bin\ 下）仅提示更新包位置，不自动覆盖。成功返回 null（进程即将退出）。
    /// </summary>
    private static string? StartUpdaterAndExit(string zipPath, string? digest)
    {
        if (string.IsNullOrWhiteSpace(digest))
            return "该发布没有提供校验值，无法保证完整性，请到发布页手动下载。";

        if (!UpdateIntegrity.VerifyFile(zipPath, digest, out string verifyError))
        {
            // 校验失败说明这份缓存包已经坏了：必须删掉，否则下次还按「大小相同」复用同一份坏包
            // （缓存复用只比大小），永远重试不成功。更新器里也有删坏缓存的逻辑，但 App 预校验失败时
            // 根本不会启动更新器，所以这里必须自己删。
            string? deleted = null;
            try
            {
                if (File.Exists(zipPath)) { File.Delete(zipPath); deleted = "已删除这份坏缓存，下次会重新下载。"; }
            }
            catch (Exception ex)
            {
                deleted = $"（删除坏缓存失败：{ex.Message}）";
            }
            return $"更新包校验失败，已停止更新：{verifyError}{(deleted is null ? "" : "\n" + deleted)}";
        }

        string appDir = AppContext.BaseDirectory.TrimEnd('\\', '/');
        if (appDir.Contains("\\bin\\", StringComparison.OrdinalIgnoreCase) ||
            appDir.EndsWith("\\bin", StringComparison.OrdinalIgnoreCase))
            return $"当前是开发构建（{appDir}），不自动覆盖。\n更新包已下载到：{zipPath}";

        string? normalized = UpdateIntegrity.NormalizeDigest(digest);
        if (normalized is null)
            return $"校验值格式不对，已停止更新：{digest}";

        string sourceExe = Path.Combine(appDir, "OpticalBench.Updater.exe");
        if (!File.Exists(sourceExe))
            return $"找不到更新器：{sourceExe}。请到发布页手动下载安装。";

        string tempExe = Path.Combine(Path.GetTempPath(), $"OpticalBench.Updater.{Guid.NewGuid():N}.exe");
        string logPath = Path.Combine(UpdateCacheDir, "apply-update.log");
        try
        {
            File.Copy(sourceExe, tempExe, overwrite: true);
        }
        catch (Exception ex)
        {
            return $"把更新器复制到临时目录失败：{ex.Message}";
        }

        UpdateLog.Append(logPath, $"App: 启动更新器 pid={Environment.ProcessId} zip={zipPath} target={appDir}");
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = tempExe,
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
            };
            psi.ArgumentList.Add("--zip");
            psi.ArgumentList.Add(zipPath);
            psi.ArgumentList.Add("--target");
            psi.ArgumentList.Add(appDir);
            psi.ArgumentList.Add("--digest");
            psi.ArgumentList.Add(normalized);
            psi.ArgumentList.Add("--restart");
            psi.ArgumentList.Add(Path.Combine(appDir, "OpticalBench.App.exe"));
            psi.ArgumentList.Add("--wait-pid");
            psi.ArgumentList.Add(Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
            psi.ArgumentList.Add("--log");
            psi.ArgumentList.Add(logPath);
            Process.Start(psi);
        }
        catch (Exception ex)
        {
            UpdateLog.Append(logPath, $"App: 启动更新器失败：{ex}");
            return $"启动更新器失败：{ex.Message}";
        }

        // 主动退出：后面的 Exit() 会触发 MainWindow.Closing，不能让未保存确认框把更新拦住。
        // 更新包已下载并校验，退出是预期行为；未保存的场景改动不是「丢失」而是跟随更新重启前的正常关闭。
        App.SuppressClosePrompt = true;
        Application.Current.Exit();
        return null;
    }
}
