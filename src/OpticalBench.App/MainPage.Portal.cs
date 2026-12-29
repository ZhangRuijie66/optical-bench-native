using System.IO;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using OpticalBench.Core.Assembly;
using OpticalBench.Core.Model;
using OpticalBench.Core.Projects;
using OpticalBench.Core.Serialization;
using OpticalBench.Core.Updates;
using Windows.Storage;
using Windows.Storage.Pickers;

namespace OpticalBench.App;

/// <summary>
/// 项目管理 + 入口门户：启动先到门户（项目列表），可新建 / 打开 / 重命名 / 删除项目、导入存档 JSON；
/// 编辑器顶栏「保存」写回当前项目，「门户」自动保存后回到首页。
/// 项目库是 Core 的 <see cref="ProjectStore"/>（默认 我的文档\OpticalBench\Projects）。
/// </summary>
public sealed partial class MainPage
{
    private readonly ProjectStore _projectStore = new();
    private string? _currentProjectId;
    private string? _currentProjectName;

    // ── 门户 ────────────────────────────────────────────────────────────────

    private void ShowPortal()
    {
        RefreshPortalList();
        PortalOverlay.Visibility = Visibility.Visible;
        _ = AutoCheckUpdateAsync();   // 静默查一次更新（有新版就把「检查更新」按钮改成提示）
    }

    private void RefreshPortalList()
    {
        PortalList.Children.Clear();
        IReadOnlyList<ProjectInfo> projects;
        try
        {
            projects = _projectStore.List();
        }
        catch (Exception ex)
        {
            PortalFooter.Text = $"读取项目目录失败：{ex.Message}（{_projectStore.RootDirectory}）";
            return;
        }

        string footer = $"项目目录：{_projectStore.RootDirectory}　·　共 {projects.Count} 个项目　·　版本 v{AppVersion.Current}";
        // D6：上次更新没有正常结束（journal 残留）时明确告诉用户，而不是让「程序怪怪的」无从解释。
        if (UpdateJournalStore.HasPendingApplying())
            footer += "　·　⚠ 上次更新未正常结束：再次检查更新时会自动从备份恢复；若程序异常，请下载安装包覆盖安装";
        PortalFooter.Text = footer;

        if (projects.Count == 0)
        {
            PortalList.Children.Add(new TextBlock
            {
                Text = "还没有项目。点上面的「＋ 新建项目」开始一个吧。",
                FontSize = 16,
                Foreground = (Brush)App.Current.Resources["ObNeutralForeground3"],
                Margin = new Thickness(0, 24, 0, 0),
            });
            return;
        }

        foreach (var p in projects) PortalList.Children.Add(BuildProjectCard(p));
    }

    private Border BuildProjectCard(ProjectInfo info)
    {
        var name = new TextBlock
        {
            Text = info.Name,
            FontSize = 20,
            FontWeight = FontWeights.SemiBold,
            Foreground = (Brush)App.Current.Resources["ObNeutralForeground1"],
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        var meta = new TextBlock
        {
            Text = info.IsCorrupt
                ? "文件损坏：主文件与备份都无法读取（可删除，删除只是移入 .trash）"
                : $"{info.ElementCount} 个光学件 · {info.PartCount} 个零件 · 底板 {info.TableSizeX:0}×{info.TableSizeY:0} mm · 修改于 {info.ModifiedText}",
            FontSize = 13,
            Foreground = (Brush)App.Current.Resources["ObNeutralForeground3"],
        };
        var left = new StackPanel { Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        left.Children.Add(name);
        left.Children.Add(meta);

        var open = new Button
        {
            Content = info.IsCorrupt ? "打开（文件损坏）" : "打开", Tag = info.Id,
            IsEnabled = !info.IsCorrupt,
            Background = (Brush)App.Current.Resources["ObBrandBackground"],
            Foreground = (Brush)App.Current.Resources["ObScreenWhite"],
            Padding = new Thickness(16, 6, 16, 6),
            CornerRadius = (CornerRadius)App.Current.Resources["ObCornerMedium"],
        };
        open.Click += PortalCardOpen_Click;
        AutomationProperties.SetName(open, $"打开项目 {info.Name}");
        if (info.IsCorrupt) ToolTipService.SetToolTip(open, "文件损坏，无法打开；可以删除此条目（删除只是移入 .trash）");

        var rename = new Button
        {
            Content = "重命名", Tag = info.Id,
            Padding = new Thickness(12, 6, 12, 6),
            CornerRadius = (CornerRadius)App.Current.Resources["ObCornerMedium"],
        };
        rename.Click += PortalCardRename_Click;
        AutomationProperties.SetName(rename, $"重命名项目 {info.Name}");

        var del = new Button
        {
            Content = "删除", Tag = info.Id,
            Padding = new Thickness(12, 6, 12, 6),
            CornerRadius = (CornerRadius)App.Current.Resources["ObCornerMedium"],
        };
        del.Click += PortalCardDelete_Click;
        AutomationProperties.SetName(del, $"删除项目 {info.Name}");

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Center,
        };
        buttons.Children.Add(open);
        buttons.Children.Add(rename);
        buttons.Children.Add(del);

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.Children.Add(left);
        Grid.SetColumn(buttons, 1);
        grid.Children.Add(buttons);

        return new Border
        {
            Background = (Brush)App.Current.Resources["ObNeutralBackground2"],
            BorderBrush = (Brush)App.Current.Resources["ObNeutralStroke1"],
            BorderThickness = new Thickness(1),
            CornerRadius = (CornerRadius)App.Current.Resources["ObCornerLarge"],
            Padding = new Thickness(20, 16, 20, 16),
            Child = grid,
        };
    }

    private async void PortalNewButton_Click(object sender, RoutedEventArgs e)
    {
        int count = 1;
        try { count = _projectStore.List().Count + 1; } catch { /* ignore */ }
        string? name = await PromptProjectName("新建项目", $"新项目 {count}");
        if (name is null) return;
        try
        {
            var info = _projectStore.Create(name);
            ApplyOpenedProject(info.Id, info.Name, new Scene());
        }
        catch (Exception ex)
        {
            PortalFooter.Text = $"新建项目失败：{ex.Message}";
        }
    }

    private async void PortalImportButton_Click(object sender, RoutedEventArgs e) => await ImportProjectFromFileAsync();

    private void PortalRefreshButton_Click(object sender, RoutedEventArgs e) => RefreshPortalList();

    private void PortalCardOpen_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string id }) OpenProjectById(id);
    }

    private async void PortalCardRename_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string id }) return;
        ProjectInfo? info = null;
        try { info = _projectStore.List().FirstOrDefault(p => p.Id == id); } catch { /* ignore */ }
        if (info is null) return;
        string? name = await PromptProjectName("重命名项目", info.Name);
        if (name is null || name == info.Name) return;
        try
        {
            _projectStore.Rename(id, name);
            if (_currentProjectId == id)
            {
                _currentProjectName = name;
                UpdateProjectTitle();
            }
            RefreshPortalList();
        }
        catch (Exception ex)
        {
            PortalFooter.Text = $"重命名失败：{ex.Message}";
        }
    }

    private async void PortalCardDelete_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string id }) return;
        ProjectInfo? info = null;
        try { info = _projectStore.List().FirstOrDefault(p => p.Id == id); } catch { /* ignore */ }
        if (info is null)
        {
            RefreshPortalList();
            return;
        }
        var dialog = new ContentDialog
        {
            Title = "删除项目",
            Content = $"删除项目「{info.Name}」？将移入回收站（可从项目目录的 .trash 恢复）。",
            PrimaryButtonText = "删除",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
            RequestedTheme = App.CurrentApp.DialogTheme,   // B7b：对话框跟随应用主题
            XamlRoot = RootGrid.XamlRoot,
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        try
        {
            _projectStore.Delete(id);
            if (_currentProjectId == id)
            {
                _currentProjectId = null;
                _currentProjectName = null;
                UpdateProjectTitle();
            }
            RefreshPortalList();
        }
        catch (Exception ex)
        {
            PortalFooter.Text = $"删除失败：{ex.Message}";
        }
    }

    private async Task<string?> PromptProjectName(string title, string initial)
    {
        var box = new TextBox
        {
            Text = initial,
            PlaceholderText = "项目名称",
            MaxLength = 80,
        };
        box.Loaded += (_, _) => { box.Focus(FocusState.Programmatic); box.SelectAll(); };
        var dialog = new ContentDialog
        {
            Title = title,
            Content = box,
            PrimaryButtonText = "确定",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            RequestedTheme = App.CurrentApp.DialogTheme,   // B7b：对话框跟随应用主题
            XamlRoot = RootGrid.XamlRoot,
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return null;
        string name = box.Text.Trim();
        return name.Length == 0 ? null : name;
    }

    // ── 打开 / 保存 ──────────────────────────────────────────────────────────

    private void OpenProjectById(string id)
    {
        try
        {
            var (info, scene, warnings) = _projectStore.OpenWithWarnings(id);
            ApplyOpenedProject(info.Id, info.Name, scene, warnings);
        }
        catch (Exception ex)
        {
            _statusExtra = $"打开项目失败：{ex.Message}";
            UpdateStatus();
            PortalFooter.Text = $"打开项目失败：{ex.Message}";
        }
    }

    /// <summary>读档告警：最多显示 3 条，多的归为「等 N 条」。</summary>
    private static string FormatWarnings(IReadOnlyList<string> warnings) => warnings.Count switch
    {
        0 => "",
        <= 3 => string.Join("；", warnings),
        _ => string.Join("；", warnings.Take(3)) + $" 等 {warnings.Count} 条",
    };

    private void ApplyOpenedProject(string id, string name, Scene scene, IReadOnlyList<string>? warnings = null)
    {
        AbortTransientInteractions();        // 上一个场景里的螺丝动画 / 按住微调抓着旧对象，先停掉
        CoaxialGroup.ClearAllLinks(scene);   // 联动是本次会话的可选项：打开项目一律默认关（只动当前这一条）
        _scene = scene;
        _geometryCache.Clear();              // 场景整体替换：几何 memo 缓存必须丢弃（P0-6）
        _currentProjectId = id;
        _currentProjectName = name;
        _selectedId = null;
        _attachCandidateId = null;
        _currentPresetId = null;
        ClearPresetHighlight();
        PortalOverlay.Visibility = Visibility.Collapsed;
        ResetCamera();
        Refresh(true);
        if (scene.Elements.Count > 0 || scene.Parts.Count > 0) CollapseLibraryForScene();
        UpdateProjectTitle();
        MarkClean();   // 打开 / 新建 / 导入后的初始状态是「已保存」
        ResetHistoryBaseline();   // 新建 / 打开 / 导入：清空历史，把当前（已解析的）场景记为基线
        // 计数由 UpdateStatus() 固定拼一次，这里不再重复（P0-3）。
        string warn = warnings is null ? "" : FormatWarnings(warnings);
        _statusExtra = $"已打开项目「{name}」" + (warn.Length > 0 ? $" · 读档提示：{warn}" : "");
        if (warn.Length > 0) PortalFooter.Text = $"读档提示：{warn}";
        UpdateStatus();
    }

    private void ClearPresetHighlight()
    {
        foreach (var child in PresetHost.Children)
            if (child is Button b && b.Tag is string)
            {
                b.Background = (Brush)App.Current.Resources["ObNeutralBackground1"];
                b.Foreground = (Brush)App.Current.Resources["ObNeutralForeground1"];
            }
    }

    private void UpdateProjectTitle()
    {
        string title = _currentProjectName is null
            ? "光学平台 · 光路仿真"
            : $"{_currentProjectName} — 光学平台 · 光路仿真";
        if (App.RootWindow is MainWindow mw) mw.SetProjectTitle(title);
        ProjectNameText.Text = _currentProjectName ?? string.Empty;
    }

    /// <summary>保存到当前项目（没有当前项目时：起个名字存成新项目）。</summary>
    private void SaveProject() => _ = TrySaveAsync();

    /// <summary>顶栏「门户」：先把当前项目存盘，再回门户。</summary>
    private void PortalButton_Click(object sender, RoutedEventArgs e)
    {
        if (_currentProjectId is not null)
        {
            try
            {
                var info = _projectStore.Save(_currentProjectId, _currentProjectName ?? "未命名项目", _scene);
                _currentProjectName = info.Name;
                FlushGestureBeforeSave();  // A12：回到门户前自动保存，先让保存点对应落盘内容
                MarkClean();               // 回到门户前自动保存：与显式保存一致，更新签名、标保存点、保留历史
                MarkHistorySavePoint();
            }
            catch (Exception ex)
            {
                _statusExtra = $"自动保存失败：{ex.Message}";
            }
        }
        _selectedId = null;
        _attachCandidateId = null;
        ShowPortal();
        UpdateStatus();
    }

    /// <summary>导入存档 JSON（旧的 存档 / Ctrl+O）：读进来当新项目（复制进项目库）。</summary>
    private async Task ImportProjectFromFileAsync()
    {
        try
        {
            var picker = new FileOpenPicker();
            InitPicker(picker);
            picker.SuggestedStartLocation = PickerLocationId.DocumentsLibrary;
            picker.FileTypeFilter.Add(".json");
            var file = await picker.PickSingleFileAsync();
            if (file is null) return;

            string json = await FileIO.ReadTextAsync(file);
            var (scene, warnings) = SceneJson.LoadAutoWithWarnings(json);
            string name = Path.GetFileNameWithoutExtension(file.Name);
            if (string.IsNullOrWhiteSpace(name)) name = "导入的存档";
            var info = _projectStore.Create(name, scene);
            ApplyOpenedProject(info.Id, info.Name, scene, warnings);
        }
        catch (Exception ex)
        {
            _statusExtra = $"导入失败：{ex.Message}";
            UpdateStatus();
            PortalFooter.Text = $"导入失败：{ex.Message}";
        }
    }
}
