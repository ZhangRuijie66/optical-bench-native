using Microsoft.UI.Xaml;

namespace OpticalBench.App;

/// <summary>应用窗口。承载 MainPage，统一标题与初始尺寸。</summary>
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
    }
}
