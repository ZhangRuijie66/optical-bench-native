using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace OpticalBench.App;

/// <summary>应用窗口。承载 MainPage，统一标题与初始尺寸；负责未保存修改的关窗确认与失焦自动保存。</summary>
public sealed partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        AppWindow.Title = "光学平台 · 光路仿真";
        AppWindow.Resize(new Windows.Graphics.SizeInt32(2880, 1660));
        if (AppWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter presenter)
            presenter.Maximize();

        AppWindow.Closing += OnAppWindowClosing;
        Activated += OnActivated;
    }

    /// <summary>标题栏 / 任务栏显示「项目名 — 光学平台 · 光路仿真」（无项目时用默认标题）。</summary>
    public void SetProjectTitle(string title)
    {
        AppTitleBar.Title = title;
        AppWindow.Title = title;
    }

    /// <summary>失焦即自动保存（有当前项目且场景有改动时）；失败只由 MainPage 在状态栏提示。</summary>
    private void OnActivated(object? sender, WindowActivatedEventArgs e)
    {
        if (App.SuppressClosePrompt) return;   // 主动更新退出过程中不做任何自动保存
        if (e.WindowActivationState == WindowActivationState.Deactivated && Page.HasCurrentProject)
            Page.AutoSaveOnLostFocus();
    }

    private bool _closeAllowed;
    private bool _confirmingClose;

    /// <summary>
    /// 关窗：脏时先 Cancel，异步弹「保存 / 不保存 / 取消」后再显式 AppWindow.Close()。
    /// WinAppSDK 2.7.2 的 AppWindowClosingEventArgs 只有 Cancel、没有 GetDeferral，
    /// 因此用 _closeAllowed 标记让确认后的第二次 Closing 直接放行。
    /// <para>
    /// _confirmingClose 防重入：确认框开着时用户再点一次关闭，必须同样 Cancel 拦住本次关闭，
    /// 不能绕过确认框直接关窗（即使场景此时已被失焦自动保存变干净，也要让原确认框继续有效）；
    /// 同时不能再起一个确认框（WinUI 同时只允许一个 ContentDialog，第二个会抛异常）。
    /// </para>
    /// </summary>
    private void OnAppWindowClosing(object? sender, AppWindowClosingEventArgs args)
    {
        // 主动更新退出、或确认流程已走完并显式 Close()：放行，不弹框、不自动保存。
        if (App.SuppressClosePrompt || _closeAllowed) return;

        // 确认框开着：本次关闭一律拦住，窗口保持打开，不再依赖 IsDirty，也不重入确认流程。
        if (_confirmingClose)
        {
            args.Cancel = true;
            return;
        }

        // 没有未保存修改且未在确认中：放行。
        if (!Page.IsDirty) return;

        // 脏且未在确认中：拦住本次关闭，异步起确认框。
        args.Cancel = true;
        _confirmingClose = true;
        _ = ConfirmCloseAsync();
    }

    private async Task ConfirmCloseAsync()
    {
        try
        {
            while (true)
            {
                var dialog = new ContentDialog
                {
                    Title = "未保存的修改",
                    Content = "当前项目有未保存的修改。",
                    PrimaryButtonText = "保存",
                    SecondaryButtonText = "不保存",
                    CloseButtonText = "取消",
                    DefaultButton = ContentDialogButton.Primary,
                    RequestedTheme = App.CurrentApp.DialogTheme,   // B7b：对话框跟随应用主题
                    XamlRoot = Page.DialogXamlRoot,
                };
                var result = await dialog.ShowAsync();
                if (result == ContentDialogResult.None) return;       // 取消：保持窗口
                if (result == ContentDialogResult.Secondary) break;   // 不保存：明确放弃修改
                if (await Page.TrySaveAsync()) break;                 // 保存成功

                // 保存失败：提示并重新让用户选择，绝不静默丢数据。
                var failed = new ContentDialog
                {
                    Title = "保存失败",
                    Content = "保存没有成功，当前修改还在。请重试保存，或选择「不保存」放弃修改。",
                    CloseButtonText = "返回",
                    RequestedTheme = App.CurrentApp.DialogTheme,   // B7b：对话框跟随应用主题
                    XamlRoot = Page.DialogXamlRoot,
                };
                await failed.ShowAsync();
            }
            _closeAllowed = true;
            Close();   // Microsoft.UI.Xaml.Window.Close()：确认后的第二次 Closing 由 _closeAllowed 放行
        }
        catch
        {
            // 弹窗异常时保持窗口打开，不静默丢数据
        }
        finally
        {
            _confirmingClose = false;
        }
    }
}
