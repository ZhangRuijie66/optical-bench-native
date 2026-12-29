using System.Globalization;
using System.Numerics;
using System.Text.RegularExpressions;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using OpticalBench.App.Controls;
using OpticalBench.Core.Assembly;
using OpticalBench.Core.Catalog;
using OpticalBench.Core.Model;
using OpticalBench.Core.Render;
using OpticalBench.Core.Tracing;
using OpticalBench.Render;
using Windows.Globalization.NumberFormatting;
using Windows.UI;
using Windows.UI.Text;

namespace OpticalBench.App;

/// <summary>界面面板部分：光学件列表、零件列表、数据驱动属性、理想成像、光屏取景、浮动控制条。</summary>
public sealed partial class MainPage
{
    // 属性面板数值框统一宽度（P0-5）：宽度不再随内容变化。
    private const double PropNumberWidth = 120d;

    /// <summary>固定两位小数显示；Value 本身仍是 double 全精度，不改数据。</summary>
    private static DecimalFormatter PropNumberFormatter() => new()
    {
        FractionDigits = 2,
        IsGrouped = false,
    };

    private static ResourceDictionary? _tokens;

    private static ResourceDictionary Tokens =>
        _tokens ??= new ResourceDictionary { Source = new Uri("ms-appx:///Themes/Tokens.g.xaml") };

    /// <summary>按当前页面主题解析 Ob* 画刷（ObFoo → ObColorFoo），避免 Application.Resources 的默认主题偏差。</summary>
    private static Brush TBrush(string key)
    {
        string theme = App.CurrentApp.ThemeMode switch
        {
            ThemeChoice.Light => "Light",
            ThemeChoice.Dark => "Dark",
            _ => Application.Current.RequestedTheme == ApplicationTheme.Dark ? "Dark" : "Light",
        };
        var dict = (ResourceDictionary)Tokens.ThemeDictionaries[theme];
        var color = (Color)dict["ObColor" + key.Substring(2)];
        return new SolidColorBrush(color);
    }

    private Brush TypeBrush(ElementType type) => TBrush(type switch
    {
        ElementType.Laser => "ObBrandForeground1",
        ElementType.Collimated or ElementType.Point or ElementType.Diverging => "ObMountBrass",
        ElementType.Lens or ElementType.Prism or ElementType.BeamSplitter
            or ElementType.Dichroic or ElementType.Filter => "ObGlassTint",
        ElementType.Mirror => "ObMirrorCoating",
        ElementType.Aperture or ElementType.Dump => "ObMountAnodized",
        ElementType.Grating => "ObBrandStroke1",
        ElementType.Screen or ElementType.Fluorophore => "ObNeutralStrokeAccessible",
        _ => "ObNeutralForeground2",
    });

    private Brush KindBrush(PartKind kind) => TBrush(kind switch
    {
        PartKind.Mount => "ObGlassTint",
        PartKind.Post => "ObMountSteel",
        PartKind.Holder or PartKind.Base => "ObMountAnodized",
        _ => "ObMountBrass",
    });

    // ── 列表行（光学件 / 零件共用） ─────────────────────────────────────────

    private Border EntityRow(string name, Brush dot, bool selected, bool visible,
        Action onSelect, Action onToggleVisible, Action onDelete, string deleteTip,
        string? meta = null, bool metaPositive = false)
    {
        double thin = (double)App.Current.Resources["ObStrokeThin"];
        double xs = (double)App.Current.Resources["ObSpacingXS"];
        double s = (double)App.Current.Resources["ObSpacingS"];
        double fs200 = (double)App.Current.Resources["ObFontSizeBase200"];
        double fs300 = (double)App.Current.Resources["ObFontSizeBase300"];

        var row = new Border
        {
            Height = (double)App.Current.Resources["ObHeightRow"],
            CornerRadius = (CornerRadius)App.Current.Resources["ObCornerMedium"],
            Padding = new Thickness(s, 0, xs, 0),
            Background = selected ? TBrush("ObBrandBackground2") : new SolidColorBrush(Colors.Transparent),
            BorderBrush = selected ? TBrush("ObBrandStroke1") : new SolidColorBrush(Colors.Transparent),
            BorderThickness = selected ? new Thickness(thin) : new Thickness(0),
        };

        var g = new Grid { ColumnSpacing = xs };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(s) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        g.Children.Add(new Ellipse
        {
            Width = s,
            Height = s,
            Fill = dot,
            VerticalAlignment = VerticalAlignment.Center,
        });

        var nameBlock = new TextBlock
        {
            Text = name,
            FontSize = fs300,
            FontWeight = selected ? new FontWeight(600) : new FontWeight(400),
            Foreground = visible ? TBrush("ObNeutralForeground1") : TBrush("ObNeutralForegroundDisabled"),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        Grid.SetColumn(nameBlock, 1);
        g.Children.Add(nameBlock);

        // 行内状态徽标（「追迹」「已装」）：比把状态拼进名称更省宽度，扫描时也不用逐行读文字。
        if (!string.IsNullOrEmpty(meta))
        {
            var metaBlock = new TextBlock
            {
                Text = meta,
                FontSize = fs200,
                Foreground = metaPositive ? TBrush("ObBrandForeground1") : TBrush("ObNeutralForeground3"),
                VerticalAlignment = VerticalAlignment.Center,
                MaxWidth = 64,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(xs, 0, 0, 0),
            };
            AutomationProperties.SetName(metaBlock, meta);
            Grid.SetColumn(metaBlock, 2);
            g.Children.Add(metaBlock);
        }

        var vis = new Button
        {
            Content = visible ? "隐" : "显",
            FontSize = fs200,
            Padding = new Thickness(xs, 0, xs, 0),
            Background = new SolidColorBrush(Colors.Transparent),
            BorderThickness = new Thickness(0),
        };
        AutomationProperties.SetName(vis, "显示/隐藏");
        vis.Click += (_, _) => onToggleVisible();
        Grid.SetColumn(vis, 3);
        g.Children.Add(vis);

        // B3：行内危险操作默认中性色，悬停 / 键盘聚焦时才变红。
        // 颜色设在 TextBlock 上（不是 Button.Foreground）：Button 的 PointerOver 视觉状态会把
        // ContentPresenter.Foreground 顶成主题色，盖掉 Button 上的本地 Foreground。
        var delText = new TextBlock
        {
            Text = "删",
            FontSize = fs200,
            Foreground = TBrush("ObNeutralForeground3"),
        };
        var del = new Button
        {
            Content = delText,
            FontSize = fs200,
            Padding = new Thickness(xs, 0, xs, 0),
            Background = new SolidColorBrush(Colors.Transparent),
            BorderThickness = new Thickness(0),
        };
        AutomationProperties.SetName(del, deleteTip);
        ToolTipService.SetToolTip(del, deleteTip);
        void SetDanger(bool hot) => delText.Foreground = TBrush(hot ? "ObBrandForeground1" : "ObNeutralForeground3");
        del.PointerEntered += (_, _) => SetDanger(true);
        del.PointerExited += (_, _) => SetDanger(del.FocusState != FocusState.Unfocused);
        del.GotFocus += (_, _) => SetDanger(true);
        del.LostFocus += (_, _) => SetDanger(del.IsPointerOver);
        del.Click += (_, _) => onDelete();
        Grid.SetColumn(del, 4);
        g.Children.Add(del);

        row.Child = g;
        row.Tapped += (_, e) => { onSelect(); e.Handled = true; };
        return row;
    }

    // ── 光学件列表 ──────────────────────────────────────────────────────────

    private void RebuildElementList()
    {
        ElementListHost.Children.Clear();
        int shown = 0;

        foreach (var el in _scene.Elements)
        {
            if (!MatchesFilter(el.Name, el.Id, el.Type.ToString())) continue;
            shown++;
            bool traced = _resolved?.Optic(el.Id)?.Traced == true;
            ElementListHost.Children.Add(EntityRow(
                el.Name, DotBrush(el), el.Id == _selectedId, el.Visible,
                () => Select(el.Id),
                () => ToggleVisibility(el.Id),
                () => DeleteEntity(el.Id),
                "删除（Delete）",
                meta: traced ? "追迹" : null,
                metaPositive: traced));
        }

        ElementCount.Text = _filter.Length > 0
            ? $"{shown}/{_scene.Elements.Count}"
            : _scene.Elements.Count.ToString(CultureInfo.InvariantCulture);
        ElementCount.Foreground = _filter.Length > 0 ? TBrush("ObNeutralForeground3") : TBrush("ObBrandForeground1");
    }

    // ── 零件列表 ────────────────────────────────────────────────────────────

    /// <summary>已展开的装配体根零件 id（默认折叠：显微预设 12 套 → 12 行组头，而不是 72 行零件平铺）。</summary>
    private readonly HashSet<string> _expandedAssemblyGroups = new(StringComparer.Ordinal);

    private void RebuildPartList()
    {
        PartListHost.Children.Clear();
        bool filtering = _filter.Length > 0;

        // 每套装配体的成员总数（过滤时组头显示「命中/总数」）。
        var totalByRoot = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var part in _scene.Parts)
        {
            string r = AssemblyResolver.RootOf(_scene, part.Id);
            totalByRoot[r] = totalByRoot.TryGetValue(r, out int c) ? c + 1 : 1;
        }

        // B1：零件按装配体分组 —— ParentId 链最顶上的根零件为一套，同根的全部零件归一组。
        var byRoot = new Dictionary<string, List<Part>>(StringComparer.Ordinal);
        var rootOrder = new List<string>();
        foreach (var part in _scene.Parts)
        {
            if (!MatchesFilter(part.Name, part.ModelKey, part.Kind.ToString())) continue;
            string rootId = AssemblyResolver.RootOf(_scene, part.Id);
            if (!byRoot.TryGetValue(rootId, out var members))
            {
                members = new List<Part>();
                byRoot[rootId] = members;
                rootOrder.Add(rootId);
            }
            members.Add(part);
        }

        // 选中零件所在的装配体自动展开：否则会出现「选中了却在折叠组里看不见」。
        if (_selectedId is not null && _scene.FindPart(_selectedId) is not null)
            _expandedAssemblyGroups.Add(AssemblyResolver.RootOf(_scene, _selectedId));

        int groupNo = 0;
        int shownParts = 0;
        foreach (var rootId in rootOrder)
        {
            var members = byRoot[rootId];
            shownParts += members.Count;
            if (members.Count <= 1) AddPartRow(PartListHost, members[0]);   // 散件：仍是一行，不包组
            else AddAssemblyGroup(++groupNo, rootId, members,
                totalByRoot.TryGetValue(rootId, out int total) ? total : members.Count, filtering);
        }

        PartCount.Text = filtering
            ? $"{shownParts}/{_scene.Parts.Count}"
            : _scene.Parts.Count.ToString(CultureInfo.InvariantCulture);
        PartCount.Foreground = filtering ? TBrush("ObNeutralForeground3") : TBrush("ObBrandForeground1");
    }

    private void AddPartRow(StackPanel host, Part part)
    {
        host.Children.Add(EntityRow(
            part.Name, KindBrush(part.Kind), part.Id == _selectedId, part.Visible,
            () => Select(part.Id),
            () => ToggleVisibility(part.Id),
            () => DeleteEntity(part.Id),
            "删除零件（挂在它上面的零件会留在原地）",
            meta: part.ParentId is null ? null : "已装"));
    }

    /// <summary>一套装配体（根零件 + 它的全部子零件）的折叠组：组头 + 可折叠的成员行。</summary>
    private void AddAssemblyGroup(int index, string rootId, IReadOnlyList<Part> members, int totalInGroup, bool filtering)
    {
        double xs = (double)App.Current.Resources["ObSpacingXS"];
        bool open = _expandedAssemblyGroups.Contains(rootId);
        string rootModel = _scene.FindPart(rootId)?.ModelKey ?? string.Empty;
        string countText = filtering
            ? $"{members.Count}/{totalInGroup}"
            : members.Count.ToString(CultureInfo.InvariantCulture);
        string groupTitle = rootModel.Length > 0
            ? $"装配体 {index} · {rootModel} · {countText} 件"
            : $"装配体 {index} · {countText} 件";

        var chevron = new TextBlock
        {
            Text = open ? "▾" : "▸",
            FontSize = (double)App.Current.Resources["ObFontSizeBase200"],
            Foreground = TBrush("ObNeutralForeground3"),
            VerticalAlignment = VerticalAlignment.Center,
            Width = 12,
        };
        var title = new TextBlock
        {
            Text = groupTitle,
            FontSize = (double)App.Current.Resources["ObFontSizeBase200"],
            FontWeight = new FontWeight(600),
            Foreground = TBrush("ObNeutralForeground2"),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        var grid = new Grid { ColumnSpacing = xs };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.Children.Add(chevron);
        Grid.SetColumn(title, 1);
        grid.Children.Add(title);

        var header = new Button
        {
            Content = grid,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Height = 28,
            Padding = new Thickness(xs, 0, xs, 0),
            Background = new SolidColorBrush(Colors.Transparent),
            BorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(4),
        };
        AutomationProperties.SetName(header, $"装配体 {index}（{countText} 件）");
        ToolTipService.SetToolTip(header,
            "一套装配体（支架 → 接杆 → 镜架）：点击折叠 / 展开\n" +
            string.Join(" → ", members.Select(m => m.ModelKey)));

        var body = new StackPanel { Visibility = open ? Visibility.Visible : Visibility.Collapsed };
        header.Click += (_, _) =>
        {
            bool next = !_expandedAssemblyGroups.Contains(rootId);
            if (next) _expandedAssemblyGroups.Add(rootId);
            else _expandedAssemblyGroups.Remove(rootId);
            chevron.Text = next ? "▾" : "▸";
            body.Visibility = next ? Visibility.Visible : Visibility.Collapsed;
        };
        foreach (var part in members) AddPartRow(body, part);

        PartListHost.Children.Add(header);
        PartListHost.Children.Add(body);
    }

    // ── 属性面板（数据驱动） ────────────────────────────────────────────────

    // B2：可折叠子区块。GroupHeader 只打标记，FinalizePropSections 再统一包成「标题按钮 + 可折叠 body」。
    private static readonly object PropSectionTag = new();
    private readonly Dictionary<string, bool> _propSectionExpanded = new(StringComparer.Ordinal);

    /// <summary>默认展开的区块：选中元件后位姿、参数直接可见（验收要求「不滚动即可看到」）。</summary>
    private static bool PropSectionDefaultExpanded(string title) =>
        title is "位姿" or "参数" or "平台底板" or "装配";

    private bool IsPropSectionExpanded(string title) =>
        _propSectionExpanded.TryGetValue(title, out var open) ? open : PropSectionDefaultExpanded(title);

    private TextBlock GroupHeader(string text) => new()
    {
        Text = text,
        FontSize = (double)App.Current.Resources["ObFontSizeBase300"],
        FontWeight = new FontWeight(600),
        Foreground = TBrush("ObNeutralForeground2"),
        Tag = PropSectionTag,
        Margin = new Thickness(0, (double)App.Current.Resources["ObSpacingS"], 0,
            (double)App.Current.Resources["ObSpacingXS"]),
    };

    private void TogglePropSection(string title, TextBlock chevron, StackPanel body)
    {
        bool open = !IsPropSectionExpanded(title);
        _propSectionExpanded[title] = open;
        chevron.Text = open ? "▾" : "▸";
        body.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>
    /// 把本轮 RebuildProps 摊平加进来的 GroupHeader + 后续内容包成「折叠标题按钮 + 可折叠 body」。
    /// 折叠 / 展开只改 Visibility，不重建控件：正在输入的 NumberBox / TextBox 不会失焦、会话键也不会重置（A10）。
    /// </summary>
    private void FinalizePropSections()
    {
        var items = PropsHost.Children.ToList();
        PropsHost.Children.Clear();

        StackPanel? body = null;
        foreach (var child in items)
        {
            if (child is TextBlock head && ReferenceEquals(head.Tag, PropSectionTag))
            {
                string title = head.Text;
                bool open = IsPropSectionExpanded(title);
                var chevron = new TextBlock
                {
                    Text = open ? "▾" : "▸",
                    FontSize = (double)App.Current.Resources["ObFontSizeBase200"],
                    Foreground = TBrush("ObNeutralForeground3"),
                    VerticalAlignment = VerticalAlignment.Center,
                    Width = 12,
                };
                var caption = new TextBlock
                {
                    Text = title,
                    FontSize = (double)App.Current.Resources["ObFontSizeBase300"],
                    FontWeight = new FontWeight(600),
                    Foreground = TBrush("ObNeutralForeground2"),
                    VerticalAlignment = VerticalAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                };
                var grid = new Grid { ColumnSpacing = (double)App.Current.Resources["ObSpacingXS"] };
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                grid.Children.Add(chevron);
                Grid.SetColumn(caption, 1);
                grid.Children.Add(caption);

                var header = new Button
                {
                    Content = grid,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Stretch,
                    Height = 32,
                    Padding = new Thickness(0),
                    Margin = new Thickness(0, (double)App.Current.Resources["ObSpacingS"], 0,
                        (double)App.Current.Resources["ObSpacingXS"]),
                    Background = new SolidColorBrush(Colors.Transparent),
                    BorderThickness = new Thickness(0),
                    CornerRadius = (CornerRadius)App.Current.Resources["ObCornerMedium"],
                };
                AutomationProperties.SetName(header, title);
                AutomationProperties.SetHelpText(header, "点击折叠或展开这一块");

                var sectionBody = new StackPanel { Visibility = open ? Visibility.Visible : Visibility.Collapsed };
                header.Click += (_, _) => TogglePropSection(title, chevron, sectionBody);
                PropsHost.Children.Add(header);
                PropsHost.Children.Add(sectionBody);
                body = sectionBody;
                continue;
            }
            if (body is null) PropsHost.Children.Add(child);
            else body.Children.Add(child);
        }
    }

    private StackPanel FieldRow(string label)
    {
        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(0, 0, 0, (double)App.Current.Resources["ObSpacingXS"]),
        };
        row.Children.Add(new TextBlock
        {
            Text = label,
            Width = (double)App.Current.Resources["ObPropLabelWidth"],
            FontSize = (double)App.Current.Resources["ObFontSizeBase200"],
            Foreground = TBrush("ObNeutralForeground3"),
            VerticalAlignment = VerticalAlignment.Center,
        });
        return row;
    }

    private void NoteLine(string text) => PropsHost.Children.Add(new TextBlock
    {
        Text = text,
        FontSize = (double)App.Current.Resources["ObFontSizeBase200"],
        Foreground = TBrush("ObNeutralForeground3"),
        TextWrapping = TextWrapping.Wrap,
        Margin = new Thickness(0, 0, 0, (double)App.Current.Resources["ObSpacingXS"]),
    });

    private Button MakeActionButton(string text, Action onClick)
    {
        var b = new Button
        {
            Content = text,
            Height = (double)App.Current.Resources["ObHeightControl"],
        };
        AutomationProperties.SetName(b, text);
        b.Click += (_, _) => onClick();
        return b;
    }

    private void ActionButton(string text, Action onClick)
    {
        var b = MakeActionButton(text, onClick);
        b.Margin = new Thickness(0, 0, (double)App.Current.Resources["ObSpacingXS"], 0);
        PropsHost.Children.Add(b);
    }

    /// <summary>B2：并排的一组操作按钮（「从镜架取出」与「删除」）。</summary>
    private void ActionButtonRow(params (string Text, Action OnClick)[] items)
    {
        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = (double)App.Current.Resources["ObSpacingXS"],
        };
        foreach (var (text, onClick) in items) row.Children.Add(MakeActionButton(text, onClick));
        PropsHost.Children.Add(row);
    }

    private void RebuildProps()
    {
        PropsHost.Children.Clear();
        _colorBox = null;

        var part = _selectedId is null ? null : _scene.FindPart(_selectedId);
        var el = _selectedId is null ? null : _scene.FindById(_selectedId);

        if (part is null && el is null)
        {
            SelNameText.Text = string.Empty;
            AddEmptyStateHint("\uE946", "点选：在左栏列表或 3D 视口里点一下元件");
            AddEmptyStateHint("\uE713", "微调：拖动元件，或在右侧面板里改数值、角度");
            AddEmptyStateHint("\uE7A7", "快捷键：Esc 取消选中 · Delete 删除 · Ctrl+Z 撤销");
            AddTableSection();
            FinalizePropSections();
            return;
        }

        if (part is not null) BuildPartProps(part);
        else if (el is not null) BuildOpticProps(el);
    }

    /// <summary>B2：空态的一条带图标的短提示。</summary>
    private void AddEmptyStateHint(string glyph, string text)
    {
        var row = new Grid
        {
            ColumnSpacing = (double)App.Current.Resources["ObSpacingS"],
            Margin = new Thickness(0, 0, 0, (double)App.Current.Resources["ObSpacingS"]),
        };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.Children.Add(new FontIcon
        {
            Glyph = glyph,
            FontFamily = new FontFamily("Segoe Fluent Icons"),
            FontSize = (double)App.Current.Resources["ObFontSizeBase300"],
            Foreground = TBrush("ObNeutralForeground3"),
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, (double)App.Current.Resources["ObSpacingXXS"], 0, 0),
        });
        var tip = new TextBlock
        {
            Text = text,
            FontSize = (double)App.Current.Resources["ObFontSizeBase300"],
            Foreground = TBrush("ObNeutralForeground2"),
            TextWrapping = TextWrapping.Wrap,
        };
        Grid.SetColumn(tip, 1);
        row.Children.Add(tip);
        PropsHost.Children.Add(row);
    }

    /// <summary>
    /// 平台底板：长宽可改（300–6000 mm，步进 50）或选常用尺寸。
    /// 改完台面网格 / 孔阵 / 光束裁剪盒 / 拖动边界 / 对孔格点一起跟着变（隐藏在没有选中时的属性面板里）。
    /// </summary>
    private void AddTableSection()
    {
        var table = _scene.Table;
        PropsHost.Children.Add(GroupHeader("平台底板"));
        // B15：宽 X / 深 Y 输入框回调不重建属性面板（rebuildProps:false），否则正在输入的 NumberBox 被销毁、
        // 焦点丢失、会话键也没了，A10 的「一次输入一步」在这两个字段上不成立。
        AddNumber(PropsHost, "宽 X", table.SizeX, "mm", 50, TableSpec.MinSize, TableSpec.MaxSize,
            (v, key) => ApplyTableSize(v, _scene.Table.SizeY, key, rebuildProps: false));
        AddNumber(PropsHost, "深 Y", table.SizeY, "mm", 50, TableSpec.MinSize, TableSpec.MaxSize,
            (v, key) => ApplyTableSize(_scene.Table.SizeX, v, key, rebuildProps: false));

        var presets = new (string Label, double W, double H)[]
        {
            ("600×400", 600, 400), ("900×600", 900, 600), ("1200×800", 1200, 800),
            ("1500×1000", 1500, 1000), ("1800×1200", 1800, 1200), ("2400×1200", 2400, 1200),
        };
        for (int row = 0; row < 2; row++)
        {
            var strip = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
            for (int i = row * 3; i < row * 3 + 3 && i < presets.Length; i++)
            {
                var p = presets[i];
                var b = new Button
                {
                    Content = p.Label,
                    FontSize = (double)App.Current.Resources["ObFontSizeBase300"],
                    Padding = new Thickness(6, 2, 6, 2),
                    MinHeight = 0,
                };
                AutomationProperties.SetName(b, $"平台底板预设 {p.Label}");
                b.Click += (_, _) => ApplyTableSize(p.W, p.H);
                strip.Children.Add(b);
            }
            PropsHost.Children.Add(strip);
        }

        NoteLine($"孔距 {table.HolePitch:0} mm、板厚 {table.Thickness:0.#} mm；孔阵随尺寸居中铺满（四边各留半个孔距），对孔格点同步变化");
        NoteLine("取消选中（Esc）时在这里改平台尺寸；改完相机会自动适应新板面");
    }

    /// <summary>
    /// 改平台底板长宽：更新规格 → 挪回越界散件 → 刷新 → 相机适应。
    /// <paramref name="rebuildProps"/> 为 false 时不重建属性面板（B15：宽 X / 深 Y 输入框回调要保住
    /// 正在输入的 NumberBox 与焦点会话键），台面网格 / 孔阵 / 光束裁剪盒 / 相机适应 / 状态栏照常更新。
    /// 预设按钮仍用默认的 true（全量刷新）。
    /// </summary>
    private void ApplyTableSize(double w, double h, string? coalesceKey = null, bool rebuildProps = true)
    {
        var old = _scene.Table;
        var next = old.WithSize(w, h);
        if (next.SizeX == old.SizeX && next.SizeY == old.SizeY) return;
        MarkDirty();
        _scene.Table = next;

        // 缩小时把独立摆在桌面上的（根零件 / 未装光学件）挪回板内
        float hx = (float)Math.Max(10d, next.SizeX * 0.5 - 10d), hy = (float)Math.Max(10d, next.SizeY * 0.5 - 10d);
        foreach (var p in _scene.Parts)
            if (p.ParentId is null)
                p.Pos = new Vector3(Math.Clamp(p.Pos.X, -hx, hx), Math.Clamp(p.Pos.Y, -hy, hy), p.Pos.Z);
        foreach (var e in _scene.Elements)
            if (e.MountPartId is null)
                e.Pos = new Vector3(Math.Clamp(e.Pos.X, -hx, hx), Math.Clamp(e.Pos.Y, -hy, hy), e.Pos.Z);

        _statusExtra = $"平台底板改成 {next.SizeX:0}×{next.SizeY:0} mm（孔距 {next.HolePitch:0} mm）";
        Refresh(rebuildProps);
        FitView();
        UpdateStatus();
        CommitChange(coalesceKey);
    }

    private void BuildPartProps(Part part)
    {
        SelNameText.Text = part.Name;
        var state = _resolved?.Part(part.Id);

        // B2：「名称」与其它字段同一套对齐：标签在左（FieldRow），控件在右，不再单独占一个区块标题。
        var nameBox = new TextBox
        {
            Text = part.Name,
            Width = PropNumberWidth,
            Height = (double)App.Current.Resources["ObHeightControl"],
        };
        AutomationProperties.SetAutomationId(nameBox, "NameBox");
        // 同一输入会话（获得焦点到失焦）同 key：逐字输入只替换栈顶，整次改名 = 一步。
        string? nameEditKey = null;
        nameBox.GotFocus += (_, _) => nameEditKey = NewGestureKey($"name:part:{part.Id}");
        nameBox.TextChanged += (_, _) =>
        {
            MarkDirty();
            part.Name = nameBox.Text;
            RebuildPartList();
            CommitChange(nameEditKey ??= NewGestureKey($"name:part:{part.Id}"));
        };
        var nameRow = FieldRow("名称");
        nameRow.Children.Add(nameBox);
        PropsHost.Children.Add(nameRow);

        // 型号：同种零件之间可以换型号（换完由解析器重新对位）
        PropsHost.Children.Add(GroupHeader("型号"));
        var options = PartLibrary.All.Where(e => e.Kind == part.Kind).ToArray();
        var combo = new ComboBox
        {
            ItemsSource = options.Select(o => o.Label).ToArray(),
            SelectedIndex = Array.FindIndex(options, o => string.Equals(o.Key, part.ModelKey, StringComparison.Ordinal)),
            Height = (double)App.Current.Resources["ObHeightControl"],
        };
        combo.SelectionChanged += (_, _) =>
        {
            if (combo.SelectedIndex < 0 || combo.SelectedIndex >= options.Length) return;
            string next = options[combo.SelectedIndex].Key;
            if (string.Equals(next, part.ModelKey, StringComparison.Ordinal)) return;
            if (!TryChangePartModel(part, next))
            {
                combo.SelectedIndex = Array.FindIndex(options,
                    o => string.Equals(o.Key, part.ModelKey, StringComparison.Ordinal));
            }
        };
        var modelRow = FieldRow("");
        modelRow.Children.Add(combo);
        PropsHost.Children.Add(modelRow);

        AddAttachSection(part);

        // 位置：只有根零件的桌面坐标有意义
        if (part.ParentId is null)
        {
            PropsHost.Children.Add(GroupHeader("桌面位置"));
            AddNumber(PropsHost, "X", part.Pos.X, "mm", 1, -TableHalfX, TableHalfX, (v, key) =>
            {
                double d = v - part.Pos.X;
                double ddx = d, ddy = 0d;
                // 同轴组：只能沿光轴（笼杆）方向滑 → 位移投影到轴方向
                if (part.ParentId is null && _resolved is not null && CoaxialGroup.GroupIdOf(_scene, part.Id) is not null)
                    (ddx, ddy) = CoaxialGroup.AlongAxis(_scene, _resolved, part.Id, d, 0d);
                part.Pos = new Vector3(
                    (float)Math.Clamp(part.Pos.X + ddx, -TableHalfX, TableHalfX),
                    (float)Math.Clamp(part.Pos.Y + ddy, -TableHalfY, TableHalfY), 0f);
                if (part.ParentId is null) ShiftCoaxialGroupPeers(part.Id, ddx, ddy);
                RealignFixedClamps();
                Refresh(false);
                CommitChange(key);
            });
            AddNumber(PropsHost, "Y", part.Pos.Y, "mm", 1, -TableHalfY, TableHalfY, (v, key) =>
            {
                double d = v - part.Pos.Y;
                double ddx = 0d, ddy = d;
                // 同轴组：只能沿光轴（笼杆）方向滑 → 位移投影到轴方向
                if (part.ParentId is null && _resolved is not null && CoaxialGroup.GroupIdOf(_scene, part.Id) is not null)
                    (ddx, ddy) = CoaxialGroup.AlongAxis(_scene, _resolved, part.Id, 0d, d);
                part.Pos = new Vector3(
                    (float)Math.Clamp(part.Pos.X + ddx, -TableHalfX, TableHalfX),
                    (float)Math.Clamp(part.Pos.Y + ddy, -TableHalfY, TableHalfY), 0f);
                if (part.ParentId is null) ShiftCoaxialGroupPeers(part.Id, ddx, ddy);
                RealignFixedClamps();
                Refresh(false);
                CommitChange(key);
            });
        }

        // 接杆：插入深度（装在套筒里时可调）
        if (part.Kind == PartKind.Post && state is not null && part.ParentId is not null)
        {
            PropsHost.Children.Add(GroupHeader("高度"));
            bool locked = AssemblyResolver.IsPostLocked(_scene, part.Id);
            AddNumber(PropsHost, "插入深度", state.Slide, "mm", 1, state.SlideMin, state.SlideMax, (v, key) =>
            {
                if (locked) return;
                CoaxialAxis.SetPostSlide(_scene, _resolved!, part.Id, v);   // 同轴的同伴一起动
                Refresh(false);
                CommitChange(key);
            });
            NoteLine(locked
                ? "支架的锁紧螺丝拧着：先松开才能调高度"
                : $"可调 {state.SlideMin:0.0}–{state.SlideMax:0.0} mm（接杆在支架内滑动，同轴的接杆一起等高）");
        }

        if (part.Kind == PartKind.Mount && state is not null && state.OpticId is null)
        {
            PropsHost.Children.Add(GroupHeader("朝向"));
            AddNumber(PropsHost, "方位角", part.GetDouble("yaw", 0d), "°", 1, null, null, (v, key) =>
            {
                part.Params.Set("yaw", v);
                Refresh(false);
                CommitChange(key);
            });
        }

        if (part.Kind == PartKind.Clamp)
        {
            PropsHost.Children.Add(GroupHeader("压块"));
            AddNumber(PropsHost, "转角", part.GetDouble("angle", ForkClamp.DefaultForkAngle), "°", 1, null, null, (v, key) =>
            {
                part.Params.Set("angle", v);
                Refresh(false);
                CommitChange(key);
            });
        }

        if (part.Kind == PartKind.Screw)
        {
            PropsHost.Children.Add(GroupHeader("螺丝"));
            bool fixedNow = part.GetBool("fixed", false);
            NoteLine(fixedNow ? "已拧入" : "还没拧进去");
            var clamp = part.ParentId is null ? null : _scene.FindPart(part.ParentId);
            if (clamp is not null && clamp.Kind == PartKind.Clamp)
                ActionButton(fixedNow ? "拧出" : "拧上", () => ToggleScrew(part));
            else
                NoteLine("先把螺丝拖到压块上，再点它拧入");
        }

        AddAdjustSection(part);

        // 装配关系
        PropsHost.Children.Add(GroupHeader("装配"));
        if (part.ParentId is not null && _scene.FindPart(part.ParentId) is { } parent)
            NoteLine($"装在：{parent.Name}");
        else
            NoteLine("单独摆在桌面上");

        if (part.Kind == PartKind.Mount)
        {
            var optic = _scene.OpticIn(part.Id);
            NoteLine(optic is null ? "镜架里还没有光学件" : $"装着：{optic.Name}");
        }

        AddCoaxialGroupSection(part.Id);
        AddCageChainSection(part);
        FinalizePropSections();

        if (part.ParentId is not null) ActionButton("拆下", DetachSelected);
        ActionButton("删除", () => DeleteEntity(part.Id));
    }

    /// <summary>
    /// 同轴组：同高（同轴）的几条「支架→接杆→镜架→光学件」装配体可以编成一组系统 —— 拖动 / 步进其中任意一条，
    /// 整组一起平移（<see cref="CoaxialGroup"/>）。高度 / 接杆插入深度本来就已同轴联动。
    /// </summary>
    private void AddCoaxialGroupSection(string entityId)
    {
        var resolved = AssemblyResolver.Resolve(_scene);
        var roots = CoaxialGroup.CoaxialRoots(_scene, resolved, entityId);
        string? gid = CoaxialGroup.GroupIdOf(_scene, entityId);
        int members = gid is null ? 0 : CoaxialGroup.RootsInGroup(_scene, gid).Count;
        if (roots.Count < 2 && gid is null) return;

        PropsHost.Children.Add(GroupHeader("同轴组"));
        if (gid is not null)
        {
            NoteLine($"已编为一组：{members} 条装配体（默认拖动只动当前这一条）");
            var linkBox = new CheckBox
            {
                Content = "拖动 / 步进时整组联动（可选，默认关）",
                IsChecked = CoaxialGroup.IsLinked(_scene, entityId),
                FontSize = (double)App.Current.Resources["ObFontSizeBase200"],
            };
            linkBox.Click += (_, _) =>
            {
                bool on = linkBox.IsChecked == true;
                MarkDirty();
                CoaxialGroup.SetLinked(_scene, entityId, on);
                _statusExtra = on ? "同轴联动已开：拖动 / 步进任一条，整组一起平移" : "同轴联动已关：只动当前这一条装配体";
                UpdateStatus();
                CommitChange();   // 联动开关存在零件参数里（随快照走）：开 / 关都可撤销
            };
            PropsHost.Children.Add(linkBox);

            // 整组绕竖直轴旋转：转轴 = 松开锁紧螺丝的那条支架的接杆轴线（它原地自转，其它装配体绕它摆过去）
            if (!CoaxialGroup.AnyUnlockedHolder(_scene, gid))
                NoteLine("⚠ 组里的接杆支架全锁着：整组旋转要有支点 —— 先把一条支架的锁紧螺丝松开（松开的那条就是转轴）");
            ActionButton("整组绕竖直轴转 −5°", () => RotateCoaxialGroup(entityId, -5));
            ActionButton("整组绕竖直轴转 ＋5°", () => RotateCoaxialGroup(entityId, +5));
            NoteLine("编组后只能沿光轴 / 笼杆方向滑动；整组旋转绕「松开锁紧螺丝的那条支架」（转轴 = 它的接杆轴线；选中的这条松开时优先绕它转）");
        }

        if (roots.Count >= 2 && (gid is null || roots.Count > members))
        {
            string label = gid is null ? $"编为同轴组（{roots.Count} 条装配体）" : $"把同轴的 {roots.Count} 条并入本组";
            ActionButton(label, () =>
            {
                int n = CoaxialGroup.Group(_scene, AssemblyResolver.Resolve(_scene), entityId, gid);
                if (n > 0) MarkDirty();
                _statusExtra = n > 0 ? $"已把 {n} 条同轴装配体编成一组（联动默认关：要整组动请勾选「整组联动」）" : "没有可以编组的同轴装配体";
                Refresh(true);
                if (n > 0) CommitChange();
            });
        }
        if (gid is not null)
        {
            ActionButton("解散同轴组", () =>
            {
                int n = CoaxialGroup.Ungroup(_scene, entityId);
                MarkDirty();
                _statusExtra = $"已解散同轴组（{n} 条装配体各自独立）";
                Refresh(true);
                if (n > 0) CommitChange();
            });
        }
    }

    /// <summary>整组绕竖直轴旋转 ±deg（绕组中心）；受接杆支架锁紧约束（有锁着的支架就转不动并提示）。</summary>
    private void RotateCoaxialGroup(string entityId, double deg)
    {
        if (!CoaxialGroup.Rotate(_scene, AssemblyResolver.Resolve(_scene), entityId, deg, out var reason))
        {
            _statusExtra = reason ?? "整组旋转失败";
            UpdateStatus();
            return;
        }
        MarkDirty();
        _statusExtra = $"整组绕竖直轴转了 {deg:+0;-0}°";
        Refresh(true);
        CommitChange();
    }

    /// <summary>
    /// 笼式链：同一条光轴上串起来的笼板共用 4 根笼杆（穿过全部笼板）。这里给「笼杆伸出」调节 ——
    /// 调小 = 杆缩回板面，调大 = 从最后一块板穿出来一截。
    /// </summary>
    private void AddCageChainSection(Part part)
    {
        var chain = CageChain.ChainOf(_scene, AssemblyResolver.Resolve(_scene), part.Id);
        if (chain.Count < 2) return;

        PropsHost.Children.Add(GroupHeader("笼式链"));
        NoteLine($"{chain.Count} 块笼板串在同一条光轴上：4 根笼杆穿过全部笼板（共用一套杆）");
        double ext = CageChain.RodExtension(_scene, chain);
        AddNumber(PropsHost, "笼杆伸出", ext, "mm", 5, 0, 300, (v, key) =>
        {
            CageChain.SetRodExtension(_scene, AssemblyResolver.Resolve(_scene), part.Id, v);
            _statusExtra = $"笼杆两端各伸出 {v:0.#} mm（穿进去 / 穿出来）";
            Refresh(false);
            UpdateStatus();
            CommitChange(key);
        });
    }

    /// <summary>
    /// 装配到指定目标（与拖放等价）：列出当前能装的零件 / 镜架，选一个装上去。
    /// 拖放仍是主要方式，这里给键盘与精确选择留一条路。
    /// </summary>
    private void AddAttachSection(Part part)
    {
        var targets = _scene.Parts
            .Where(p => AssemblyRules.CanAttach(_scene, part, p, out _))
            .ToArray();
        if (targets.Length == 0) return;

        PropsHost.Children.Add(GroupHeader("装到"));
        var row = FieldRow("目标");
        var combo = new ComboBox
        {
            ItemsSource = targets.Select(t => t.Name).ToArray(),
            SelectedIndex = 0,
            Height = (double)App.Current.Resources["ObHeightControl"],
        };
        row.Children.Add(combo);
        PropsHost.Children.Add(row);

        ActionButton("装上", () =>
        {
            if (combo.SelectedIndex < 0 || combo.SelectedIndex >= targets.Length) return;
            var target = targets[combo.SelectedIndex];
            if (!AssemblyRules.CanAttach(_scene, part, target, out var reason))
            {
                _statusExtra = reason ?? "装配失败";
                UpdateStatus();
                return;
            }
            AssemblyRules.Attach(part, target);
            MarkDirty();
            _statusExtra = $"已把 {part.Name} 装到 {target.Name} 上";
            SnapNewlyTraced(TracedOpticIds());
            Refresh(true);
            CommitChange();
        });
    }

    /// <summary>
    /// 螺丝微调区：列出这个零件上的每颗可调螺丝（各管一个自由度），给 −/＋ 步进按钮与「归零」。
    /// 和在 3D 里点螺丝拧是同一套逻辑（单击一格、按住连续）。
    /// </summary>
    private void AddAdjustSection(Part part)
    {
        var defs = PartAdjustments.For(part);
        if (defs.Count == 0) return;

        PropsHost.Children.Add(GroupHeader("螺丝微调"));
        foreach (var def in defs)
        {
            double value = PartAdjustments.Value(part, def);
            var row = FieldRow(def.Label);

            if (def.Kind == AdjustmentKind.Toggle)
            {
                string state = def.Role switch
                {
                    "lock" => value > 0.5 ? "锁紧（高度锁定）" : "松开（可调高度）",
                    _ => value > 0.5 ? "拧紧（光学件锁住）" : "松开（可取出）",
                };
                var btn = new Button
                {
                    Content = state,
                    FontSize = (double)App.Current.Resources["ObFontSizeBase200"],
                    Padding = new Thickness((double)App.Current.Resources["ObSpacingXS"], 2,
                        (double)App.Current.Resources["ObSpacingXS"], 2),
                };
                AutomationProperties.SetName(btn, $"{def.Label}：{state}");
                btn.Click += (_, _) => ApplyAdjust(part, def, 1);
                row.Children.Add(btn);
            }
            else
            {
                var minus = SmallStepButton("−", $"{def.Label} 减一格", () => ApplyAdjust(part, def, -1));
                var plus = SmallStepButton("＋", $"{def.Label} 加一格", () => ApplyAdjust(part, def, 1));
                row.Children.Add(minus);
                row.Children.Add(new TextBlock
                {
                    Text = $"{value.ToString("0.00", CultureInfo.InvariantCulture)}{def.Unit}",
                    Width = 62,
                    TextAlignment = TextAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    FontFamily = (FontFamily)App.Current.Resources["ObNumericFont"],
                    FontSize = (double)App.Current.Resources["ObFontSizeBase200"],
                    Foreground = Math.Abs(value - def.Default) > 1e-9
                        ? TBrush("ObBrandForeground1")
                        : TBrush("ObNeutralForeground2"),
                });
                row.Children.Add(plus);
                var reset = SmallStepButton("归零", $"{def.Label} 归零", () =>
                {
                    double before = PartAdjustments.Value(part, def);
                    PartAdjustments.Reset(part, def);
                    double after = PartAdjustments.Value(part, def);
                    MarkDirty();
                    _statusExtra = DescribeAdjust(part, def, after);
                    Refresh(true);
                    if (after != before) CommitChange();   // 本来就在出厂值时不记空步
                });
                reset.Margin = new Thickness((double)App.Current.Resources["ObSpacingXS"], 0, 0, 0);
                row.Children.Add(reset);
                NoteLine($"{def.Label}：每格 {def.Step:0.##}{def.Unit}，量程 ±{(def.Max - def.Min) / 2:0.##}{def.Unit}");
            }
            PropsHost.Children.Add(row);
        }
        NoteLine("在 3D 里点螺丝也能拧：左键顺时针（＋）、右键或 Shift+左键逆时针（−）；按住上下拖动可跟手拧（上＋下−），按住不动 0.4 秒连续转；滚轮上滚加、下滚减");
    }

    private Button SmallStepButton(string text, string name, Action onClick)
    {
        var b = new Button
        {
            Content = text,
            MinWidth = 0,
            Width = text.Length > 1 ? 44 : 28,
            Height = 26,
            Padding = new Thickness(0),
            FontSize = (double)App.Current.Resources["ObFontSizeBase200"],
        };
        AutomationProperties.SetName(b, name);
        b.Click += (_, _) => onClick();
        return b;
    }

    /// <summary>面板上拧一格（与在 3D 里点螺丝同一个入口）。</summary>
    private void ApplyAdjust(Part part, AdjustmentDef def, int steps)
    {
        double before = PartAdjustments.Value(part, def);
        double value = PartAdjustments.Nudge(part, def, steps);
        MarkDirty();
        _statusExtra = DescribeAdjust(part, def, value);
        Refresh(true);
        if (value != before) CommitChange();   // −/＋ 每点一下是一步；已到量程边界没变时不记空步
    }

    /// <summary>
    /// 换型号：先无条件过装配守卫（含能否独立摆放、光学件与子零件兼容，B10），通过后清掉旧型号的调节参数
    /// （避免五轴 Z 的 adjAxial 残留成套管调焦等），再解析、刷新并记一步。
    /// </summary>
    private bool TryChangePartModel(Part part, string nextKey)
    {
        string before = part.ModelKey;
        if (!AssemblyRules.ValidateModelChange(_scene, part, nextKey, out var why))
        {
            _statusExtra = why ?? "不能换成这个型号";
            UpdateStatus();
            return false;
        }

        part.ModelKey = nextKey;
        PartAdjustments.ClearAdjustments(part, before);

        MarkDirty();
        _statusExtra = $"已换成 {PartLibrary.Get(nextKey).Label}";
        Refresh(true);
        CommitChange();
        return true;
    }

    private void BuildOpticProps(OpticalElement el)
    {
        SelNameText.Text = el.Name;
        var state = _resolved?.Optic(el.Id);

        // B2：「名称」与其它字段同一套对齐：标签在左（FieldRow），控件在右。
        var nameBox = new TextBox
        {
            Text = el.Name,
            Width = PropNumberWidth,
            Height = (double)App.Current.Resources["ObHeightControl"],
        };
        AutomationProperties.SetAutomationId(nameBox, "NameBox");
        string? nameEditKey = null;
        nameBox.GotFocus += (_, _) => nameEditKey = NewGestureKey($"name:optic:{el.Id}");
        nameBox.TextChanged += (_, _) =>
        {
            MarkDirty();
            el.Name = nameBox.Text;
            if (_huds.TryGetValue(el.Id, out var hud)) hud.SetName(el.Name);
            RebuildElementList();
            CommitChange(nameEditKey ??= NewGestureKey($"name:optic:{el.Id}"));
        };
        var nameRow = FieldRow("名称");
        nameRow.Children.Add(nameBox);
        PropsHost.Children.Add(nameRow);

        // 装配状态
        PropsHost.Children.Add(GroupHeader("装配"));
        if (el.MountPartId is not null && _scene.FindPart(el.MountPartId) is { } mount)
        {
            NoteLine($"装在：{mount.Name}");
            NoteLine(state?.Traced == true ? "已装到接杆上，参与追迹" : "镜架还没装到接杆上，暂时不追迹");
            // B2：「从镜架取出」与「删除」并排
            ActionButtonRow(("从镜架取出", DetachSelected), ("删除", () => DeleteEntity(el.Id)));
        }
        else
        {
            NoteLine("还没装进镜架：把它拖到镜架上即可装配（装到接杆上之后才参与追迹）");
            AddMountSection(el);
            AddAutoMountSection(el);
            // 删除也放在面板顶部：选中 3D 里的元件后不用回到左侧列表，这里直接删（Delete 键同样可用）
            ActionButton("删除", () => DeleteEntity(el.Id));
        }
        AddCoaxialGroupSection(el.Id);

        // 位姿
        PropsHost.Children.Add(GroupHeader("位姿"));
        if (el.MountPartId is null)
        {
            AddNumber(PropsHost, "X 位置", el.Pos.X, "mm", 1, -TableHalfX, TableHalfX, (v, key) =>
            {
                el.Pos = new Vector3((float)v, el.Pos.Y, el.Pos.Z);
                Refresh(false);
                CommitChange(key);
            });
            AddNumber(PropsHost, "Y 位置", el.Pos.Y, "mm", 1, -TableHalfY, TableHalfY, (v, key) =>
            {
                el.Pos = new Vector3(el.Pos.X, (float)v, el.Pos.Z);
                Refresh(false);
                CommitChange(key);
            });
        }
        AddOpticHeightRow(el);
        AddNumber(PropsHost, "方位角", el.Yaw, "°", 1, null, null, (v, key) =>
        {
            el.Yaw = v;
            Refresh(false);
            CommitChange(key);
        });
        AddNumber(PropsHost, "俯仰角", el.Pitch, "°", 1, null, null, (v, key) =>
        {
            el.Pitch = v;
            Refresh(false);
            CommitChange(key);
        });
        AddNumber(PropsHost, "滚转", el.Roll, "°", 1, null, null, (v, key) =>
        {
            el.Roll = v;
            Refresh(false);
            CommitChange(key);
        });

        // 光学参数（结构件现在由零件决定，不再出现在这里）
        var schema = ElementSchemas.Get(el.Type);
        foreach (var group in schema.Params
                     .Where(p => p.Group != "引擎" && p.Group != "结构件")
                     .GroupBy(p => p.Group))
        {
            PropsHost.Children.Add(GroupHeader(group.Key));
            foreach (var spec in group) AddSpec(PropsHost, el, spec);
        }

        if (!Scene.IsSource(el.Type))
        {
            var chk = new CheckBox
            {
                Content = "理想像标记",
                IsChecked = el.GetBool("showImage", true),
                FontSize = (double)App.Current.Resources["ObFontSizeBase200"],
            };
            chk.Click += (_, _) =>
            {
                MarkDirty();
                el.Params.Set("showImage", chk.IsChecked == true);
                Refresh(false);
                CommitChange();
            };
            PropsHost.Children.Add(chk);
        }
        FinalizePropSections();
    }

    /// <summary>已装到接杆上的光学件：高度 = 接杆在支架里的插入深度。</summary>
    private void AddOpticHeightRow(OpticalElement el)
    {
        if (_resolved is null) return;
        var range = AssemblyResolver.OpticHeightRange(_scene, _resolved, el.Id);
        if (range is null) return;

        string? postId = PostOfOptic(el);
        bool locked = postId is not null && AssemblyResolver.IsPostLocked(_scene, postId);
        AddNumber(PropsHost, "高度", el.Pos.Z, "mm", 1, range.Value.Min, range.Value.Max, (v, key) =>
        {
            if (locked) return;
            CoaxialAxis.SetHeight(_scene, _resolved!, el.Id, v);   // 同轴的接杆一起等高
            Refresh(false);
            CommitChange(key);
        });
        NoteLine(locked
            ? "接杆支架的锁紧螺丝拧着：先松开才能调高度"
            : $"可调 {range.Value.Min:0.0}–{range.Value.Max:0.0} mm（接杆在支架内滑动，同轴的接杆一起等高）");
    }

    /// <summary>把光学件装进指定镜架（与拖放等价）。</summary>
    private void AddMountSection(OpticalElement el)
    {
        var mounts = _scene.Parts
            .Where(p => AssemblyRules.CanMountOptic(_scene, p, el, out _))
            .ToArray();
        if (mounts.Length == 0) return;

        PropsHost.Children.Add(GroupHeader("装进镜架"));
        var row = FieldRow("镜架");
        var combo = new ComboBox
        {
            ItemsSource = mounts.Select(m => m.Name).ToArray(),
            SelectedIndex = 0,
            Height = (double)App.Current.Resources["ObHeightControl"],
        };
        row.Children.Add(combo);
        PropsHost.Children.Add(row);

        ActionButton("装进", () =>
        {
            if (combo.SelectedIndex < 0 || combo.SelectedIndex >= mounts.Length) return;
            var mount = mounts[combo.SelectedIndex];
            if (!AssemblyRules.CanMountOptic(_scene, mount, el, out var reason))
            {
                _statusExtra = reason ?? "装配失败";
                UpdateStatus();
                return;
            }
            AssemblyRules.MountOptic(el, mount);
            MarkDirty();
            _statusExtra = $"已把 {el.Name} 装进 {mount.Name}";
            SnapNewlyTraced(TracedOpticIds());
            Refresh(true);
            CommitChange();
        });
    }

    /// <summary>
    /// 还有没装镜架的接杆时：给一个「装到接杆」入口——自动配默认镜架（激光 → 光源壳体托架）装上，
    /// 和把光学件拖到空接杆上是同一条路（AutoMount）。
    /// </summary>
    private void AddAutoMountSection(OpticalElement el)
    {
        string? defaultKey = AutoMount.DefaultMountKeyFor(el);
        if (defaultKey is null) return;

        var posts = _scene.Parts
            .Where(p => p.Kind == PartKind.Post && p.Visible &&
                        !_scene.ChildrenOf(p.Id).Any(c => c.Kind == PartKind.Mount))
            .ToArray();
        if (posts.Length == 0) return;

        PropsHost.Children.Add(GroupHeader("装到接杆"));
        var row = FieldRow("接杆");
        var combo = new ComboBox
        {
            ItemsSource = posts.Select(p => p.Name).ToArray(),
            SelectedIndex = 0,
            Height = (double)App.Current.Resources["ObHeightControl"],
        };
        row.Children.Add(combo);
        PropsHost.Children.Add(row);
        NoteLine($"空接杆上会自动配 {PartLibrary.Get(defaultKey).Label}");

        ActionButton("装到接杆", () =>
        {
            if (combo.SelectedIndex < 0 || combo.SelectedIndex >= posts.Length) return;
            var post = posts[combo.SelectedIndex];
            var tracedBefore = TracedOpticIds();
            var created = AutoMount.TryMountOnPost(_scene, el.Id, post.Id);
            if (created is null)
            {
                _statusExtra = $"{el.Name} 没有能配上的默认镜架";
                UpdateStatus();
                return;
            }
            MarkDirty();
            _statusExtra = $"已把 {el.Name} 装进新配的 {created.Name}，并接到 {post.Name} 上";
            SnapNewlyTraced(tracedBefore);
            Refresh(true);
            CommitChange();
        });
    }

    private void AddNumber(StackPanel host, string label, double value, string unit,
        double step, double? min, double? max, Action<double, string?> onChanged)
    {
        var row = FieldRow(label);
        var box = new NumberBox
        {
            Value = value,
            NumberFormatter = PropNumberFormatter(),
            Width = PropNumberWidth,
            SmallChange = step,
            LargeChange = 0.1,
            Height = (double)App.Current.Resources["ObHeightControl"],
        };
        if (min.HasValue) box.Minimum = min.Value;
        if (max.HasValue) box.Maximum = max.Value;
        // 同一输入会话共用合并键（A10）：文本框内的 Ctrl+Z 文本撤销回写 ValueChanged 时替换栈顶，
        // 不往场景历史里新增一步（场景历史步数不变）。
        string? editKey = null;
        box.GotFocus += (_, _) => editKey = NewGestureKey($"num:{label}");
        box.ValueChanged += (_, e) =>
        {
            if (!double.IsFinite(e.NewValue)) return;
            MarkDirty();
            editKey ??= NewGestureKey($"num:{label}");
            onChanged(e.NewValue, editKey);
        };
        row.Children.Add(box);
        row.Children.Add(new TextBlock
        {
            Text = unit,
            FontSize = (double)App.Current.Resources["ObFontSizeBase200"],
            Foreground = TBrush("ObNeutralForeground3"),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness((double)App.Current.Resources["ObSpacingXS"], 0, 0, 0),
        });
        host.Children.Add(row);
    }

    private void AddSpec(StackPanel host, OpticalElement el, ParamSpec spec)
    {
        var row = FieldRow(spec.Label);
        switch (spec.Kind)
        {
            case ParamKind.Number:
            {
                double step = spec.Step ?? 0.01;
                var box = new NumberBox
                {
                    Value = el.GetDouble(spec.Key, spec.Default is double d ? d : 0d),
                    NumberFormatter = PropNumberFormatter(),
                    Width = PropNumberWidth,
                    SmallChange = step,
                    LargeChange = 0.1,
                    Height = (double)App.Current.Resources["ObHeightControl"],
                };
                if (spec.Min.HasValue) box.Minimum = spec.Min.Value;
                if (spec.Max.HasValue) box.Maximum = spec.Max.Value;
                // 同一焦点会话同 key：文本框内 Ctrl+Z 触发的 ValueChanged 只替换栈顶，不新增场景历史步（A10）。
                string? numEditKey = null;
                box.GotFocus += (_, _) => numEditKey = NewGestureKey($"spec:{spec.Key}:{el.Id}");
                box.ValueChanged += (_, e) =>
                {
                    if (!double.IsFinite(e.NewValue)) return;
                    MarkDirty();
                    el.Params.Set(spec.Key, e.NewValue);
                    AfterSpecChange(el, spec.Key, numEditKey ??= NewGestureKey($"spec:{spec.Key}:{el.Id}"));
                };
                row.Children.Add(box);
                if (spec.Unit.Length > 0)
                    row.Children.Add(new TextBlock
                    {
                        Text = spec.Unit,
                        FontSize = (double)App.Current.Resources["ObFontSizeBase200"],
                        Foreground = TBrush("ObNeutralForeground3"),
                        VerticalAlignment = VerticalAlignment.Center,
                        Margin = new Thickness((double)App.Current.Resources["ObSpacingXS"], 0, 0, 0),
                    });
                break;
            }
            case ParamKind.Checkbox:
            {
                var chk = new CheckBox
                {
                    IsChecked = el.GetBool(spec.Key, spec.Default is bool b && b),
                    FontSize = (double)App.Current.Resources["ObFontSizeBase200"],
                };
                chk.Click += (_, _) =>
                {
                    el.Params.Set(spec.Key, chk.IsChecked == true);
                    AfterSpecChange(el, spec.Key);
                };
                row.Children.Add(chk);
                break;
            }
            case ParamKind.Select:
            {
                var options = (spec.Options ?? Array.Empty<string>()).ToArray();
                var combo = new ComboBox
                {
                    ItemsSource = options.Select(o => Labels.Option(spec.Key, o)).ToArray(),
                    SelectedIndex = Array.IndexOf(options,
                        el.GetString(spec.Key, spec.Default as string ?? options.FirstOrDefault() ?? "")),
                    Height = (double)App.Current.Resources["ObHeightControl"],
                };
                combo.SelectionChanged += (_, _) =>
                {
                    if (combo.SelectedIndex < 0 || combo.SelectedIndex >= options.Length) return;
                    string before = el.GetString(spec.Key, string.Empty);
                    string next = options[combo.SelectedIndex];
                    if (string.Equals(before, next, StringComparison.Ordinal)) return;
                    el.Params.Set(spec.Key, next);
                    AfterSpecChange(el, spec.Key);
                };
                row.Children.Add(combo);
                break;
            }
            case ParamKind.Text:
            {
                var text = new TextBox
                {
                    Text = el.GetString(spec.Key, spec.Default as string ?? string.Empty),
                    Height = (double)App.Current.Resources["ObHeightControl"],
                };
                if (spec.Key == "color") _colorBox = text;
                // 文本参数（如颜色十六进制）逐字输入：同一焦点会话同 key，整次输入只占一步。
                string? textEditKey = null;
                text.GotFocus += (_, _) => textEditKey = NewGestureKey($"spec:{spec.Key}:{el.Id}");
                text.TextChanged += (_, _) =>
                {
                    el.Params.Set(spec.Key, text.Text);
                    AfterSpecChange(el, spec.Key, textEditKey ??= NewGestureKey($"spec:{spec.Key}:{el.Id}"));
                };
                row.Children.Add(text);
                break;
            }
        }
        host.Children.Add(row);
    }

    // ── 理想成像面板 ────────────────────────────────────────────────────────

    private static string FmtS(double x) => double.IsFinite(x)
        ? x.ToString("0.0", CultureInfo.InvariantCulture)
        : x < 0 ? "-∞" : "∞";

    private static string FmtM(double x) => double.IsFinite(x)
        ? (Math.Abs(x) > 999 ? "∞" : x.ToString("0.000", CultureInfo.InvariantCulture))
        : x < 0 ? "-∞" : "∞";

    private void RebuildImaging()
    {
        ImagingHost.Children.Clear();
        var traced = _resolved?.TraceScene ?? _scene;
        var imgs = Imaging.ComputeImaging(traced);
        if (imgs.Count == 0)
        {
            ImagingHost.Children.Add(new TextBlock
            {
                Text = "无透镜",
                FontSize = (double)App.Current.Resources["ObFontSizeBase200"],
                Foreground = TBrush("ObNeutralForeground3"),
            });
            return;
        }

        var grid = new Grid { ColumnSpacing = (double)App.Current.Resources["ObSpacingXS"] };
        for (int i = 0; i < 4; i++)
            grid.ColumnDefinitions.Add(new ColumnDefinition
            {
                Width = i == 0 ? new GridLength(1, GridUnitType.Star) : GridLength.Auto,
            });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        string[] heads = ["透镜", "物距 s", "像距 s′", "放大率 m"];
        for (int c = 0; c < heads.Length; c++)
        {
            var tb = new TextBlock
            {
                Text = heads[c],
                FontSize = (double)App.Current.Resources["ObFontSizeBase200"],
                FontWeight = new FontWeight(500),
                Foreground = TBrush("ObNeutralForeground2"),
            };
            Grid.SetColumn(tb, c);
            grid.Children.Add(tb);
        }

        int r = 1;
        foreach (var img in imgs)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            string name = Regex.Replace(traced.FindById(img.LensId)?.Name ?? string.Empty, @"^薄透镜 ?", "透");
            string[] cells =
            [
                name,
                FmtS(img.S),
                img.Real ? FmtS(img.Sp) : FmtS(img.Sp) + " (虚)",
                FmtM(img.M),
            ];
            for (int c = 0; c < cells.Length; c++)
            {
                var tb = new TextBlock
                {
                    Text = cells[c],
                    FontSize = (double)App.Current.Resources["ObFontSizeBase200"],
                    Foreground = !img.Real && c == 2 ? TBrush("ObMountBrass") : TBrush("ObNeutralForeground1"),
                    TextWrapping = TextWrapping.Wrap,
                };
                if (c > 0) tb.FontFamily = (FontFamily)App.Current.Resources["ObNumericFont"];
                Grid.SetColumn(tb, c);
                Grid.SetRow(tb, r);
                grid.Children.Add(tb);
            }
            r++;
        }
        ImagingHost.Children.Add(grid);
    }

    // ── 光屏取景窗 ──────────────────────────────────────────────────────────

    private void UpdateInset()
    {
        InsetCanvas.Children.Clear();
        var traced = _resolved?.TraceScene ?? _scene;
        var screens = traced.Elements.Where(e => e.Type == ElementType.Screen && e.Visible).ToList();
        var target = _selectedId is not null
            ? screens.FirstOrDefault(e => string.Equals(e.Id, _selectedId, StringComparison.Ordinal))
            : null;
        target ??= screens
            .OrderByDescending(e => _trace is not null && _trace.ScreenHits.TryGetValue(e.Id, out var sh)
                ? sh.Count
                : -1)
            .FirstOrDefault();
        if (target is null)
        {
            InsetLabel.Text = "无光屏";
            return;
        }

        var spots = _trace is not null && _trace.ScreenHits.TryGetValue(target.Id, out var sh2)
            ? sh2
            : (IReadOnlyList<ScreenHit>)Array.Empty<ScreenHit>();
        InsetLabel.Text = $"{target.Name} · {spots.Count} 光斑（原始）";

        float cw = (float)(InsetCanvas.ActualWidth > 0
            ? InsetCanvas.ActualWidth
            : (double)App.Current.Resources["ObInsetWidth"] - 4);
        float ch = (float)(InsetCanvas.ActualHeight > 0
            ? InsetCanvas.ActualHeight
            : (double)App.Current.Resources["ObInsetHeight"]
              - (double)App.Current.Resources["ObInsetTitleHeight"] - 4);
        float sw = (float)target.GetDouble("width", 80);
        float sh3 = (float)target.GetDouble("height", 80);
        float scale = Math.Min((cw - 28f) / Math.Max(sw, 1f), (ch - 28f) / Math.Max(sh3, 1f));
        float cx = cw / 2f, cy = ch / 2f;

        var frame = new Rectangle
        {
            Width = sw * scale,
            Height = sh3 * scale,
            Stroke = TBrush("ObNeutralStroke1"),
            StrokeThickness = (double)App.Current.Resources["ObStrokeThin"],
        };
        Canvas.SetLeft(frame, cx - frame.Width / 2);
        Canvas.SetTop(frame, cy - frame.Height / 2);
        InsetCanvas.Children.Add(frame);

        foreach (var hit in spots)
        {
            double alpha = Math.Clamp(Math.Sqrt(hit.Intensity), 0.15, 1.0);
            var c = hit.Color;
            var brush = new SolidColorBrush(Color.FromArgb(
                (byte)Math.Round(alpha * 255),
                (byte)Math.Clamp(c.R * 255f, 0f, 255f),
                (byte)Math.Clamp(c.G * 255f, 0f, 255f),
                (byte)Math.Clamp(c.B * 255f, 0f, 255f)));
            var dot = new Ellipse { Width = 4.4, Height = 4.4, Fill = brush };
            Canvas.SetLeft(dot, cx + hit.Uv.X * scale - 2.2);
            Canvas.SetTop(dot, cy - hit.Uv.Y * scale - 2.2);
            InsetCanvas.Children.Add(dot);
        }
    }

    // ── 浮动控制条 ──────────────────────────────────────────────────────────

    private void EnsureHuds()
    {
        var visible = _scene.Elements.Where(e => e.Visible).Select(e => e.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var dead in _huds.Keys.Where(k => !visible.Contains(k)).ToArray())
        {
            HudCanvas.Children.Remove(_huds[dead]);
            _huds.Remove(dead);
        }
        foreach (var el in _scene.Elements.Where(e => e.Visible))
        {
            if (!_huds.TryGetValue(el.Id, out var hud))
            {
                hud = new FloatingElementControl { ElementId = el.Id };
                hud.DeselectRequested += id => { if (_selectedId == id) Select(null); };
                hud.StepRequested += (id, key, delta, fine) => Step(id, key, delta, fine, _hudGestureKey);
                hud.HoldChanged += holding =>
                {
                    _hudFrozen = holding;
                    if (holding)
                    {
                        // 按住步进（RepeatButton 连发）= 一个手势：同一 key 连续替换栈顶，松手只占一步。
                        _hudGestureKey = NewGestureKey($"hud:{el.Id}");
                        _hudGestureChanged = false;
                    }
                    else
                    {
                        Refresh(false);
                        if (_hudGestureChanged && _hudGestureKey is not null) CommitChange(_hudGestureKey);   // 松手终态压入同一步
                        _hudGestureKey = null;
                        _hudGestureChanged = false;
                    }
                };
                HudCanvas.Children.Add(hud);
                _huds[el.Id] = hud;
            }
            hud.SetName(el.Name);
        }
    }

    private void ClearHuds()
    {
        foreach (var hud in _huds.Values) hud.Visibility = Visibility.Collapsed;
    }

    private void UpdateHudValues()
    {
        foreach (var kv in _huds)
        {
            var el = _scene.FindById(kv.Key);
            if (el is not null) kv.Value.UpdateValues(el);
        }
    }

    private void UpdateHudSelection()
    {
        foreach (var kv in _huds)
        {
            bool selected = kv.Key == _selectedId;
            kv.Value.SetSelected(selected);
            // 只有选中的元件才有浮动面板（未选中的「选中」胶囊已去掉）
            kv.Value.Visibility = _showHud && selected ? Visibility.Visible : Visibility.Collapsed;
            Canvas.SetZIndex(kv.Value, selected ? 2 : 1);
        }
    }

    /// <summary>把每个光学件的包围盒 8 角投影到屏幕，摆放浮动条；相机背面/画布外则隐藏。</summary>
    private void UpdateHudPositions()
    {
        if (!_ready || _hudFrozen || _renderScene is null) return;
        float w = (float)Viewport.ActualWidth, h = (float)Viewport.ActualHeight;
        if (w <= 0 || h <= 0) return;
        float aspect = w / h;

        foreach (var kv in _huds)
        {
            var control = kv.Value;
            if (control.Visibility != Visibility.Visible) continue;

            float minX = float.PositiveInfinity, maxX = float.NegativeInfinity;
            float minY = float.PositiveInfinity, maxY = float.NegativeInfinity;
            float minZ = float.PositiveInfinity, maxZ = float.NegativeInfinity;
            foreach (var mesh in _renderScene.Meshes)
            {
                if (!string.Equals(mesh.Tag, kv.Key, StringComparison.Ordinal)) continue;
                foreach (var p in mesh.Positions)
                {
                    minX = MathF.Min(minX, p.X); maxX = MathF.Max(maxX, p.X);
                    minY = MathF.Min(minY, p.Y); maxY = MathF.Max(maxY, p.Y);
                    minZ = MathF.Min(minZ, p.Z); maxZ = MathF.Max(maxZ, p.Z);
                }
            }
            if (float.IsPositiveInfinity(minX))
            {
                control.Visibility = Visibility.Collapsed;
                continue;
            }

            float cx = 0f, top = float.PositiveInfinity, bottom = float.NegativeInfinity;
            bool front = false;
            int count = 0;
            foreach (float x in new[] { minX, maxX })
                foreach (float yy in new[] { minY, maxY })
                    foreach (float z in new[] { minZ, maxZ })
                    {
                        var corner = new Vector3(x, yy, z);
                        if (CameraMath.ClipW(_camera, corner, aspect) > 0f) front = true;
                        var pt = CameraMath.WorldToScreen(_camera, corner, w, h);
                        cx += pt.X;
                        top = MathF.Min(top, pt.Y);
                        bottom = MathF.Max(bottom, pt.Y);
                        count++;
                    }
            cx /= Math.Max(1, count);
            if (!front || cx < -40f || cx > w + 40f)
            {
                control.Visibility = Visibility.Collapsed;
                continue;
            }
            control.Visibility = Visibility.Visible;

            bool selected = kv.Key == _selectedId;
            float bw = selected ? (float)(double)App.Current.Resources["ObHudWidth"] : 60f;
            float bh = selected ? 230f : 32f;
            double left = Math.Clamp(cx - bw / 2f, 4f, Math.Max(4f, w - bw - 4f));
            double topPos = top - 10f - bh;
            if (topPos < 4f) topPos = Math.Min(h - bh - 4f, bottom + 10f);
            Canvas.SetLeft(control, left);
            Canvas.SetTop(control, topPos);
        }
    }
}
