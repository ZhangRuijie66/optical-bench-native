using Microsoft.UI.Xaml;
using Microsoft.UI;
using Microsoft.UI.Text;
using Windows.UI.Text;

namespace OpticalBench.App;

/// <summary>主题三态：跟随系统 / 浅色 / 深色。</summary>
public enum ThemeChoice
{
    System,
    Light,
    Dark,
}

/// <summary>
/// 应用入口：负责主题三态与 token 桥接（把生成的 x:Double token 转成 XAML 可直接用的类型化资源）。
/// </summary>
public partial class App : Application
{
    private Window? _window;

    public App()
    {
        InitializeComponent();
        UnhandledException += (_, e) => CrashLog("UnhandledException", e.Exception);
    }

    internal static void CrashLog(string tag, Exception ex)
    {
        try
        {
            // 崩溃日志写 %LOCALAPPDATA%\OpticalBench\logs：不能硬编码开发机路径
            // （发布版在别人机器上写 D:\光学\... 会失败，等于完全没有日志）。
            string dir = System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "OpticalBench", "logs");
            System.IO.Directory.CreateDirectory(dir);
            string path = System.IO.Path.Combine(dir, "crash.txt");
            // 简单轮转：超过 512 KB 就把旧日志挪成 crash.old.txt，避免无限增长。
            try
            {
                var info = new System.IO.FileInfo(path);
                if (info.Exists && info.Length > 512 * 1024)
                    System.IO.File.Copy(path, System.IO.Path.Combine(dir, "crash.old.txt"), overwrite: true);
            }
            catch { /* 轮转失败不影响写日志 */ }
            System.IO.File.AppendAllText(path,
                $"=== {tag} ===\n{ex}\n\n");
        }
        catch { /* ignore */ }
    }

    public static App CurrentApp => (App)Current;

    /// <summary>根窗口（文件选择器需要它的 hwnd）。</summary>
    public static Window? RootWindow => CurrentApp._window;

    /// <summary>
    /// 程序主动退出（自动更新已下载并校验完成，按契约启动 updater 后退出）时置位：
    /// MainWindow 的关窗钩子看到它就直接放行，不再弹「有未保存改动」确认，避免把自己拦住。
    /// </summary>
    internal static bool SuppressClosePrompt { get; set; }

    /// <summary>用户选择的主题模式，默认跟随系统。</summary>
    public ThemeChoice ThemeMode { get; private set; } = ThemeChoice.System;

    /// <summary>当前生效的深浅色，3D 渲染侧用它取 ScenePalette。</summary>
    public bool IsDark => ThemeMode switch
    {
        ThemeChoice.Dark => true,
        ThemeChoice.Light => false,
        _ => Current.RequestedTheme == ApplicationTheme.Dark,
    };

    /// <summary>
    /// B7b：对话框用的应用主题。ContentDialog 在独立弹层里，不继承页面 RootGrid.RequestedTheme，
    /// 必须显式指定；口径与 <see cref="IsDark"/> 相同（跟随系统 / 浅色 / 深色）。
    /// </summary>
    public ElementTheme DialogTheme => IsDark ? ElementTheme.Dark : ElementTheme.Light;

    /// <summary>主题变化时触发（XAML 侧由各页面自行设置 RequestedTheme）。</summary>
    public event EventHandler? ThemeChanged;

    public void SetTheme(ThemeChoice mode)
    {
        if (ThemeMode == mode) return;
        ThemeMode = mode;
        ThemeChanged?.Invoke(this, EventArgs.Empty);
    }

    protected override void OnLaunched(Microsoft.UI.Xaml.LaunchActivatedEventArgs args)
    {
        try
        {
            BridgeTypedTokens();
            _window = new MainWindow();
            _window.Activate();
        }
        catch (Exception ex)
        {
            CrashLog("OnLaunched", ex);
            throw;
        }
    }

    /// <summary>
    /// 把 Tokens.g.xaml 中的 x:Double token 转成 Thickness / CornerRadius / FontWeight / 尺寸资源，
    /// 使 XAML 里只引用资源、不出现硬编码数字。
    /// </summary>
    private static void BridgeTypedTokens()
    {
        var r = Current.Resources;

        static double Num(ResourceDictionary dict, string key) =>
            dict.TryGetValue(key, out var v) && v is double d ? d : 0d;

        double D(string key) => Num(r, key);

        // 间距 → Thickness（值全部来自 token）
        r["ObPadNone"] = new Thickness(D("ObSpacingNone"));
        r["ObPadXXS"] = new Thickness(D("ObSpacingXXS"));
        r["ObPadXS"] = new Thickness(D("ObSpacingXS"));
        r["ObPadSNudge"] = new Thickness(D("ObSpacingSNudge"));
        // 只留左侧的 nudge：ObPadMNudge 是四边各 10 DIP，用在顶栏工具栏上会把上下也扣掉 20 DIP，
        // 把按钮挤成 11 DIP（实测：48 − 内边距 8×2 − 上下 10×2 = 11）。见 P0-2。
        r["ObPadLeftMNudge"] = new Thickness(D("ObSpacingMNudge"), 0, 0, 0);
        r["ObPadS"] = new Thickness(D("ObSpacingS"));
        r["ObPadMNudge"] = new Thickness(D("ObSpacingMNudge"));
        r["ObPadM"] = new Thickness(D("ObSpacingM"));
        r["ObPadL"] = new Thickness(D("ObSpacingL"));
        r["ObPadXL"] = new Thickness(D("ObSpacingXL"));
        r["ObPadXXL"] = new Thickness(D("ObSpacingXXL"));
        r["ObPadXXXL"] = new Thickness(D("ObSpacingXXXL"));

        // 方向性细描边（1 px = ObStrokeThin）
        double thin = D("ObStrokeThin");
        r["ObBorderBottom"] = new Thickness(0, 0, 0, thin);
        r["ObBorderTop"] = new Thickness(0, thin, 0, 0);
        r["ObBorderRight"] = new Thickness(0, 0, thin, 0);
        r["ObBorderAll"] = new Thickness(thin);

        // 圆角
        r["ObCornerSmall"] = new CornerRadius(D("ObRadiusSmall"));
        r["ObCornerMedium"] = new CornerRadius(D("ObRadiusMedium"));
        r["ObCornerLarge"] = new CornerRadius(D("ObRadiusLarge"));
        r["ObCornerXLarge"] = new CornerRadius(D("ObRadiusXLarge"));
        r["ObCornerPill"] = new CornerRadius(D("ObRadiusCircular"));

        // 字重
        r["ObWeightRegular"] = new FontWeight(400);
        r["ObWeightMedium"] = new FontWeight(500);
        r["ObWeightSemibold"] = new FontWeight(600);
        r["ObWeightBold"] = new FontWeight(700);

        // 规范 §6 / §7 定义的布局尺寸（非 spacing token，集中在此避免 XAML 硬编码）
        r["ObHeightBar"] = 48d;
        r["ObHeightStatus"] = 28d;
        r["ObHeightControl"] = 32d;
        r["ObHeightRow"] = 28d;
        r["ObWidthLeft"] = 260d;
        r["ObWidthRight"] = 300d;
        r["ObWidthCollapsed"] = 32d;
        r["ObInsetWidth"] = 210d;
        r["ObInsetHeight"] = 162d;
        r["ObInsetTitleHeight"] = 24d;
        r["ObHudWidth"] = 212d;
        r["ObPropLabelWidth"] = 96d;
        // 浮动控制条内部规格（规范 §7）
        r["ObHudLabelWidth"] = 30d;
        r["ObHudButtonSize"] = 28d;
        r["ObHudValueWidth"] = 64d;
        r["ObHudUnitWidth"] = 24d;
    }
}
