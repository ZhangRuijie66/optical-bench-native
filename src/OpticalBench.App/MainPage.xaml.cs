using System.Numerics;
using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using OpticalBench.App.Controls;
using OpticalBench.Core.Assembly;
using OpticalBench.Core.Catalog;
using OpticalBench.Core.Geometry;
using OpticalBench.Core.Model;
using OpticalBench.Core.Patterns;
using OpticalBench.Core.Presets;
using OpticalBench.Core.Render;
using OpticalBench.Core.Serialization;
using OpticalBench.Core.Tracing;
using OpticalBench.Render;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.System;
using Windows.UI.Core;
using GeometryHitSides = OpticalBench.Core.Geometry.HitSides;
using RayPolyline = OpticalBench.Core.Render.RayPolyline;

namespace OpticalBench.App;

/// <summary>
/// 主页面：顶栏 / 左栏 / 3D 视口 / 右栏 / 状态栏。
/// 场景与追迹在 CPU 侧，渲染通过 RendererHost + SwapChainPanel。
/// <para>
/// 自由装配模型：光学件与结构件都是场景里独立的实体，零件之间靠「挂在谁身上」组装；
/// 装配位姿由 <see cref="AssemblyResolver"/> 解析，只有装到接杆上的光学件才参与追迹。
/// </para>
/// </summary>
public sealed partial class MainPage : Page
{
    private Scene _scene = new();
    private Renderer _renderer = null!;
    private RendererHost? _host;
    private CameraState _camera = new();
    private RenderScene? _renderScene;
    private TraceResult? _trace;
    private ResolvedScene? _resolved;
    private string? _selectedId;
    private string? _attachCandidateId;
    private string? _currentPresetId;
    private double _traceMs;
    private string _statusExtra = "";
    private bool _ready;

    // 存档脏判定。_cleanSignature = 上次保存（显式 / 自动）或新建 / 打开 / 导入时的「存档签名」（SceneJson.Save 只读正文）。
    // IsDirty 用当前场景的存档签名与它比较：撤销回上次保存的状态会重新变干净，改到别的状态就变脏。
    // _dirty 只是改动入口的廉价提示（拖动途中置位，避免每次改动都序列化整个场景），不再单独代表脏。
    private bool _dirty;
    private string _cleanSignature = "";

    /// <summary>
    /// 几何 memo 缓存（P0-6）：未变实体复用同一批网格数组，渲染层的 GPU 网格缓存才不会被全量失效。
    /// 场景整体替换（新建 / 打开 / 导入 / 载入预设）时必须 <see cref="GeometryCache.Clear"/>。
    /// 只在 UI 线程使用。
    /// </summary>
    private readonly GeometryCache _geometryCache = new();

    /// <summary>
    /// 追迹结果 memo 缓存（B5）：按输入签名（scene.Elements + TraceOptions + 贴图）复用上一次 TraceResult。
    /// 只保留最近一条；内容签名，无需每次刷新清空。场景整体替换处 Clear 释放旧结果。
    /// </summary>
    private readonly TraceCache _traceCache = new();

    // 指针拖动时的合并刷新：一帧内多次移动只跑一次 Refresh(false)。
    private bool _refreshQueued;
    private bool _rebuildingRenderer;

    // 顶栏显示开关（光束默认开、光线默认关）
    private bool _showInc = true;
    private bool _showEm = true;
    private bool _showBeams = true;
    private bool _showRays = false;
    private bool _showHud = true;
    private bool _snap = true;
    private bool _showInset = true;
    private bool _hudFrozen;

    // 指针交互
    private enum DragMode { None, Entity, Orbit, Pan, Adjust, ClampRotate, ScrewSlide }
    private DragMode _mode;
    private string? _dragId;
    private bool _dragIsPart;
    private Vector3 _dragStartPos;
    private readonly Dictionary<string, Vector3> _dragGroupStarts = new(StringComparer.Ordinal);   // 同轴组其它成员的起点位置
    private Vector3? _planeStart;
    private string? _lockAxis;
    private bool _pressMoved;
    private bool _pressWasEmpty;
    private bool _clampRotating;     // 正在拖动压块转动：此时不让「已拧紧的螺丝自动对孔」把角度拽回去
    private double? _clampStartAngle; // B13：按下时的压块转角（取消 / 捕获丢失时还原用）
    private double? _screwStartR;    // B13：按下时的螺丝槽位 r（同上）
    private Windows.Foundation.Point _pressPoint;
    private Windows.Foundation.Point _orbitLast;
    private Vector3 _dragDropWorld;                 // 最近一次实体拖动的落点（每帧 Refresh 里更新装配高亮用）

    // B6：悬停拾取节流（只用于 Viewport_PointerMoved 的空闲分支）。距上次悬停拾取不足 16 ms 的移动
    // 只记下最后一点，由一次性定时器补一次尾随拾取，保证停在原地时高亮仍是最新位置。
    private const long HoverPickIntervalMs = 16;
    private long _hoverPickTick;
    private Windows.Foundation.Point _hoverPendingPoint;
    private bool _hoverPickPending;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _hoverPickTimer;

    // 从零件库拖到桌面
    private string? _pendingLibraryKey;
    private Windows.Foundation.Point _libraryPressPoint;
    private bool _libraryDragging;
    private bool _libraryDragAborted;   // B16：拖放被撤销中止 → 松手那次 Button.Click 不再放置零件

    private readonly Dictionary<string, FloatingElementControl> _huds = new(StringComparer.Ordinal);

    public MainPage()
    {
        InitializeComponent();
        InitSimPanel();

        // 启动时的空场景就是第 0 个状态，也是初始的「已保存」基线；打开 / 新建项目时 ApplyOpenedProject 会再清空并重建基线。
        ResetHistoryBaseline();
        MarkClean();   // 记下初始空场景的存档签名：从未改动过就不算脏

        _renderer = new Renderer();
        _host = new RendererHost(_renderer, Viewport);
        _host.RenderFailed += OnRenderFailed;
        _host.DeviceLost += OnDeviceLost;

        App.CurrentApp.ThemeChanged += (_, _) => ApplyTheme();

        BuildPresetButtons();
        BuildLibrary();

        Viewport.SizeChanged += (_, _) =>
        {
            if (!_ready) return;
            UpdateHudPositions();
            UpdateInset();
        };

        RootGrid.AddHandler(KeyDownEvent, new KeyEventHandler(Page_KeyDown), true);
        // 库按钮拖出到桌面：指针事件冒泡到根网格统一处理（视口会标记已处理，故 handledEventsToo=true）。
        RootGrid.AddHandler(PointerMovedEvent, new PointerEventHandler(Root_PointerMoved), true);
        RootGrid.AddHandler(PointerReleasedEvent, new PointerEventHandler(Root_PointerReleased), true);
        RootGrid.AddHandler(PointerCanceledEvent, new PointerEventHandler(Root_PointerCanceled), true);

        RootGrid.Loaded += (_, _) =>
        {
            _ready = true;
            ApplyTheme();
            ShowPortal();   // 启动先到项目门户（新建 / 打开项目）
        };
    }

    // ── 顶栏与库 ────────────────────────────────────────────────────────────

    private void BuildPresetButtons()
    {
        foreach (var preset in PresetLibrary.All)
        {
            var b = new Button
            {
                Content = preset.Label,
                Height = (double)App.Current.Resources["ObHeightControl"],
                Tag = preset.Id,
            };
            ToolTipService.SetToolTip(b, preset.Title);
            AutomationProperties.SetName(b, preset.Label);
            b.Click += (_, _) => LoadPreset(preset.Id);
            PresetHost.Children.Add(b);
        }
    }

    // ── 零件库：分类抽屉 + 缩略图瓦片 ────────────────────────────────────────

    /// <summary>各抽屉的展开状态（键 = LibraryGroup.Key）。</summary>
    private readonly Dictionary<string, bool> _drawerOpen = new(StringComparer.Ordinal);

    /// <summary>已建好的抽屉：折叠时直接改可见性与箭头，不重建整列（避免滚动位置被重置）。</summary>
    private readonly Dictionary<string, (FrameworkElement Body, TextBlock Chevron, TextBlock Count)> _drawerRefs = new(StringComparer.Ordinal);

    /// <summary>库瓦片（按条目 Key）：搜索过滤时只改可见性，不重建整列（预览图不会重新加载）。</summary>
    private readonly Dictionary<string, FrameworkElement> _tileRefs = new(StringComparer.Ordinal);

    /// <summary>左栏搜索框的当前关键字（空表示不过滤）。</summary>
    private string _filter = string.Empty;

    /// <summary>默认展开状态：只有「光学元件」默认展开；子抽屉默认展开，只有 16 根透镜套管的抽屉默认收起。</summary>
    private static bool DefaultOpen(string key) => key switch
    {
        "optic" => true,
        "mount" or "support" or "fastener" => false,
        "mount.tube" => false,
        _ => true,
    };

    private bool IsDrawerOpen(LibraryGroup group) =>
        _drawerOpen.TryGetValue(group.Key, out var open) ? open : DefaultOpen(group.Key);

    private void SetDrawerOpen(string key, bool open)
    {
        _drawerOpen[key] = open;
        if (_drawerRefs.TryGetValue(key, out var refs))
        {
            refs.Chevron.Text = open ? "▾" : "▸";
            refs.Body.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private void ToggleDrawer(string key) =>
        SetDrawerOpen(key, !(_drawerOpen.TryGetValue(key, out var open) ? open : DefaultOpen(key)));

    /// <summary>B1：载入场景后自动折叠元件库（收起顶层抽屉）——把场景列表让回可视区，瓦片仍一点即开。</summary>
    private void CollapseLibraryForScene()
    {
        foreach (var group in PartLibrary.Groups) SetDrawerOpen(group.Key, false);
    }

    /// <summary>「收起」：折叠全部装配体（散件仍是一行，不受影响）。</summary>
    private void PartsCollapseButton_Click(object sender, RoutedEventArgs e)
    {
        _expandedAssemblyGroups.Clear();
        RebuildPartList();
    }

    /// <summary>「展开」：展开全部装配体。</summary>
    private void PartsExpandButton_Click(object sender, RoutedEventArgs e)
    {
        foreach (var part in _scene.Parts)
            _expandedAssemblyGroups.Add(AssemblyResolver.RootOf(_scene, part.Id));
        RebuildPartList();
    }

    /// <summary>零件库：分类抽屉（大类 → 子类），每个条目是一块带预览图的瓦片。</summary>
    private void BuildLibrary()
    {
        LibraryHost.Children.Clear();
        _drawerRefs.Clear();
        _tileRefs.Clear();
        foreach (var group in PartLibrary.Groups)
            LibraryHost.Children.Add(BuildDrawer(group, 0));
    }

    // ── 左栏搜索：库瓦片 / 场景光学件 / 场景零件统一过滤 ─────────────────────

    /// <summary>关键字是否命中（空关键字视为全部命中；大小写不敏感）。</summary>
    private bool MatchesFilter(params string?[] fields)
    {
        if (_filter.Length == 0) return true;
        foreach (string? f in fields)
        {
            if (!string.IsNullOrEmpty(f) && f.Contains(_filter, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    private bool MatchesLibraryItem(LibraryItem item) =>
        MatchesFilter(item.Key, item.Label, item.Short);

    private int CountLibraryMatches(LibraryGroup group) =>
        group.Items.Count(MatchesLibraryItem) + group.Children.Sum(CountLibraryMatches);

    private void FilterBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        _filter = (sender as TextBox)?.Text?.Trim() ?? string.Empty;
        // 只重建三个列表宿主，不重建属性面板（保住 A10 的输入会话合并键）。
        RebuildElementList();
        RebuildPartList();
        ApplyLibraryFilter();
    }

    /// <summary>
    /// 按关键字过滤元件库：只改可见性与计数，不重建瓦片。
    /// 过滤时命中抽屉强制展开并显示「命中/总数」；清空关键字后恢复用户原先的折叠状态。
    /// </summary>
    private void ApplyLibraryFilter()
    {
        foreach (var group in PartLibrary.Groups) ApplyDrawerFilter(group);
    }

    private void ApplyDrawerFilter(LibraryGroup group)
    {
        bool filtering = _filter.Length > 0;
        int matches = filtering ? CountLibraryMatches(group) : group.TotalCount;
        bool open = filtering ? matches > 0 : IsDrawerOpen(group);

        if (_drawerRefs.TryGetValue(group.Key, out var refs))
        {
            refs.Body.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
            refs.Chevron.Text = open ? "▾" : "▸";
            refs.Count.Text = filtering
                ? $"{matches}/{group.TotalCount}"
                : group.TotalCount.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        foreach (var item in group.Items)
        {
            if (_tileRefs.TryGetValue(item.Key, out var tile))
                tile.Visibility = MatchesLibraryItem(item) ? Visibility.Visible : Visibility.Collapsed;
        }
        foreach (var child in group.Children) ApplyDrawerFilter(child);
    }

    private FrameworkElement BuildDrawer(LibraryGroup group, int depth)
    {
        double xs = (double)App.Current.Resources["ObSpacingXS"];
        double fs200 = (double)App.Current.Resources["ObFontSizeBase200"];
        bool open = IsDrawerOpen(group);

        var chevron = new TextBlock
        {
            Text = open ? "▾" : "▸",
            FontSize = fs200,
            Foreground = TBrush("ObNeutralForeground3"),
            VerticalAlignment = VerticalAlignment.Center,
            Width = 12,
        };
        var title = new TextBlock
        {
            Text = group.Title,
            FontSize = depth == 0 ? fs200 : fs200 - 1,
            FontWeight = new Windows.UI.Text.FontWeight(depth == 0 ? (ushort)600 : (ushort)500),
            Foreground = TBrush(depth == 0 ? "ObNeutralForeground1" : "ObNeutralForeground2"),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        var count = new TextBlock
        {
            Text = group.TotalCount.ToString(),
            FontSize = fs200,
            Foreground = TBrush("ObNeutralForeground3"),
            VerticalAlignment = VerticalAlignment.Center,
        };

        var grid = new Grid { ColumnSpacing = xs };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.Children.Add(chevron);
        Grid.SetColumn(title, 1);
        grid.Children.Add(title);
        Grid.SetColumn(count, 2);
        grid.Children.Add(count);

        var header = new Button
        {
            Content = grid,
            Tag = group.Key,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Height = depth == 0 ? 32 : 28,
            Padding = new Thickness(depth == 0 ? xs : xs * 2, 0, xs, 0),
            Margin = new Thickness(0, depth == 0 ? 4 : 0, 0, 0),
            Background = new SolidColorBrush(Colors.Transparent),
            BorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(4),
        };
        AutomationProperties.SetName(header, $"{group.Title}（{group.TotalCount}）");
        header.Click += (_, _) => ToggleDrawer(group.Key);

        var body = new StackPanel { Visibility = open ? Visibility.Visible : Visibility.Collapsed };
        if (group.Items.Count > 0)
        {
            var wrap = new WrapPanel { Margin = new Thickness(0, 2, 0, 4) };
            foreach (var item in group.Items)
            {
                var tile = BuildTile(item);
                _tileRefs[item.Key] = tile;
                wrap.Children.Add(tile);
            }
            body.Children.Add(wrap);
        }
        foreach (var child in group.Children)
            body.Children.Add(BuildDrawer(child, depth + 1));

        _drawerRefs[group.Key] = (body, chevron, count);

        var container = new StackPanel();
        container.Children.Add(header);
        container.Children.Add(body);
        return container;
    }

    /// <summary>库条目瓦片：预览缩略图（随主题换深/浅） + 短名；悬停提示给完整型号说明。</summary>
    private FrameworkElement BuildTile(LibraryItem item)
    {
        var stack = new StackPanel
        {
            Orientation = Orientation.Vertical,
            Spacing = 2,
            HorizontalAlignment = HorizontalAlignment.Center,
        };

        var preview = new Image
        {
            Width = 52,
            Height = 52,
            Stretch = Stretch.Uniform,
            Source = PreviewSource(item.Key),
        };
        AutomationProperties.SetName(preview, $"{item.Short} 预览图");
        stack.Children.Add(preview);
        stack.Children.Add(new TextBlock
        {
            Text = item.Short,
            FontSize = 11,
            Width = 92,
            MaxLines = 2,
            TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Foreground = TBrush("ObNeutralForeground2"),
        });

        var tile = new Button
        {
            Content = stack,
            Tag = item.Key,
            Width = 100,
            Padding = new Thickness(2, 4, 2, 4),
            Margin = new Thickness(2),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            Background = new SolidColorBrush(Colors.Transparent),
            BorderThickness = new Thickness(0),
        };
        ToolTipService.SetToolTip(tile, MountSpecs.IsInsertKey(item.Key)
            ? $"{item.Label}\n滤光片插片：拖到 {MountSpecs.InsertHostKey} 立方体上装配（不能单独摆在桌面）"
            : $"{item.Label}\n单击放到桌面空位 · 或拖到桌面指定位置");
        AutomationProperties.SetName(tile, item.Label);
        tile.Click += (_, _) =>
        {
            if (_libraryDragging) return;   // 拖放已由 Root_PointerReleased 处理
            if (_libraryDragAborted) { _libraryDragAborted = false; return; }   // B16：被撤销中止的拖放，松手的 Click 不再放置
            PlaceLibraryItem(item.Key, null);
        };
        // Button 的类处理会把 PointerPressed 标成已处理（普通的 += 收不到），
        // 必须用 AddHandler + handledEventsToo，否则「从抽屉拖出元件」永远不会开始。
        tile.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(LibraryItem_PointerPressed), true);
        return tile;
    }

    /// <summary>元件预览图：应用自带 Assets/previews/&lt;型号&gt;.(dark|light).png，由 tools/PreviewGen 离屏渲染生成。</summary>
    private static BitmapImage PreviewSource(string key) =>
        new(new Uri($"ms-appx:///Assets/previews/{key}.{(App.CurrentApp.IsDark ? "dark" : "light")}.png"));

    private void LibraryItem_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (sender is not Button b || b.Tag is not string key) return;
        if (!e.GetCurrentPoint(b).Properties.IsLeftButtonPressed) return;
        _pendingLibraryKey = key;
        _libraryPressPoint = e.GetCurrentPoint(RootGrid).Position;
        _libraryDragging = false;
        _libraryDragAborted = false;
        // 抓住指针：拖出按钮范围、一路拖进 3D 视口松手，移动与松手事件都还送得到我们这里。
        b.CapturePointer(e.Pointer);
    }

    private void Root_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_pendingLibraryKey is null) return;
        var p = e.GetCurrentPoint(RootGrid).Position;
        if (!_libraryDragging &&
            Math.Abs(p.X - _libraryPressPoint.X) < 6 && Math.Abs(p.Y - _libraryPressPoint.Y) < 6) return;

        _libraryDragging = true;
        var item = PartLibrary.Catalog.FirstOrDefault(i => i.Key == _pendingLibraryKey);
        DragGhostText.Text = item?.Label ?? _pendingLibraryKey;
        DragGhost.Visibility = Visibility.Visible;
        Canvas.SetLeft(DragGhost, p.X + 12);
        Canvas.SetTop(DragGhost, p.Y + 12);

        // 指针在视口上方：跟拖动场景里的零件一样找装配目标（接杆→接杆支架、镜架→接杆、光学件→镜架……），
        // 找到了就高亮目标、改写幽灵标签；松手即装上去。
        string? candidate = null;
        if (_pendingLibraryKey is not null &&
            TryGetViewportWorld(e.GetCurrentPoint(Viewport).Position, out var world))
            candidate = FindLibraryAttachTarget(_pendingLibraryKey, world);

        if (candidate != _attachCandidateId)
        {
            _attachCandidateId = candidate;
            RequestRefresh();
        }
        if (candidate is not null && _scene.FindPart(candidate) is { } target)
            DragGhostText.Text = $"{item?.Label ?? _pendingLibraryKey} → 装到 {target.Name} 上";
    }

    private void Root_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_pendingLibraryKey is null) return;
        string key = _pendingLibraryKey;
        bool dragging = _libraryDragging;
        _pendingLibraryKey = null;
        _libraryDragging = false;
        DragGhost.Visibility = Visibility.Collapsed;
        if (!dragging) { ClearLibraryAttachPreview(); return; }   // 没拖动 → 交给按钮 Click

        var p = e.GetCurrentPoint(Viewport).Position;
        float w = (float)Viewport.ActualWidth, h = (float)Viewport.ActualHeight;
        if (p.X < 0 || p.Y < 0 || p.X > w || p.Y > h) { ClearLibraryAttachPreview(); return; }   // 拖到视口外 → 丢弃

        var world = CameraMath.ScreenToPlane(_camera, (float)p.X, (float)p.Y, w, h, 0f);
        if (world is null) { ClearLibraryAttachPreview(); return; }

        string? attachTo = _attachCandidateId;   // 拖动中高亮的装配目标（没有则落到桌面）
        _attachCandidateId = null;
        PlaceLibraryItem(key, world.Value, attachTo);
    }

    private void Root_PointerCanceled(object sender, PointerRoutedEventArgs e)
    {
        bool wasLibraryDrag = _pendingLibraryKey is not null;
        _pendingLibraryKey = null;
        _libraryDragging = false;
        DragGhost.Visibility = Visibility.Collapsed;
        if (wasLibraryDrag) ClearLibraryAttachPreview();
    }

    /// <summary>清掉「从元件库拖出时」的装配目标高亮。</summary>
    private void ClearLibraryAttachPreview()
    {
        if (_attachCandidateId is null) return;
        _attachCandidateId = null;
        RequestRefresh();
    }

    /// <summary>视口内的一点 → 桌面（z=0 平面）上的世界坐标；视口外 / 投影失败时返回 false。</summary>
    private bool TryGetViewportWorld(Windows.Foundation.Point p, out Vector3 world)
    {
        world = default;
        float w = (float)Viewport.ActualWidth, h = (float)Viewport.ActualHeight;
        if (w <= 0 || h <= 0) return false;
        if (p.X < 0 || p.Y < 0 || p.X > w || p.Y > h) return false;
        var hit = CameraMath.ScreenToPlane(_camera, (float)p.X, (float)p.Y, w, h, 0f);
        if (hit is null) return false;
        world = hit.Value;
        return true;
    }

    // 探针：从库里拖出来、还没放进场景的新件，用「空场景里造一个同型号的探针」来问装配规则。
    // 不进本场景、也不消耗本场景的编号序列（否则每动一下鼠标就把后面要放的件号往后推）。
    private readonly Scene _probeScene = new();
    private readonly Dictionary<string, Part> _partProbes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, OpticalElement> _opticProbes = new(StringComparer.Ordinal);

    private Part LibraryPartProbe(LibraryItem item)
    {
        if (!_partProbes.TryGetValue(item.Key, out var probe))
        {
            probe = PartLibrary.Create(item.Part!.Key, _probeScene);
            _partProbes[item.Key] = probe;
        }
        return probe;
    }

    private OpticalElement LibraryOpticProbe(LibraryItem item)
    {
        if (!_opticProbes.TryGetValue(item.Key, out var probe))
        {
            probe = ElementLibrary.Create(item.Optic!.Key, _probeScene);
            _opticProbes[item.Key] = probe;
        }
        return probe;
    }

    /// <summary>
    /// 从元件库拖出的新件能装到当前场景里的谁身上（按落点找最近的可装配目标）。
    /// 零件：探针零件走 <see cref="AssemblyResolver.FindAttachTargetForPart(Scene, ResolvedScene, Part, Vector3, double)"/>；
    /// 光学件：先找现成镜架，找不到再找还没装镜架的空接杆（松手时自动配镜架）。
    /// </summary>
    private string? FindLibraryAttachTarget(string key, Vector3 dropWorld)
    {
        var item = PartLibrary.Catalog.FirstOrDefault(i => string.Equals(i.Key, key, StringComparison.Ordinal));
        if (item is null) return null;
        var resolved = AssemblyResolver.Resolve(_scene);
        if (item.Part is not null)
            return AssemblyResolver.FindAttachTargetForPart(_scene, resolved, LibraryPartProbe(item), dropWorld);
        if (item.Optic is not null)
        {
            var probe = LibraryOpticProbe(item);
            return AssemblyResolver.FindMountTargetForOptic(_scene, resolved, probe, dropWorld)
                   ?? AutoMount.FindBarePostTarget(_scene, resolved, probe, dropWorld);
        }
        return null;
    }

    /// <summary>把库里的一个条目放到桌面上：单击给个空位，拖放落在指针位置；<paramref name="attachTo"/> 给了就顺手装上去。</summary>
    private void PlaceLibraryItem(string key, Vector3? worldPos, string? attachTo = null)
    {
        try
        {
            var item = PartLibrary.Catalog.FirstOrDefault(i => string.Equals(i.Key, key, StringComparison.Ordinal));
            if (item is null) return;

            // 插片（DFM1T3）只能插进 C4W 立方体：落点不是立方体（单击瓦片 → attachTo 为 null；
            // 拖到空桌面上也一样）时拒绝放到桌面，并给出中文原因（不新建零件、不改场景）。
            if (attachTo is null && MountSpecs.IsInsertKey(key))
            {
                _statusExtra = $"{key} 是滤光片插片，需要装到 {MountSpecs.InsertHostKey} 立方体里";
                UpdateStatus();
                return;
            }

            Vector3 pos = worldPos ?? FreeSpot();
            string newId;
            if (item.Optic is not null)
            {
                var el = ElementLibrary.Create(item.Optic.Key, _scene);
                el.Pos = new Vector3(pos.X, pos.Y, 0f);   // 还没装上镜架：平躺在桌面上
                _scene.Add(el);
                _selectedId = el.Id;
                newId = el.Id;
                _statusExtra = $"已把 {el.Name} 放到桌面（拖到镜架上装配）";
            }
            else
            {
                // 压块自带松不脱螺丝（一起挂在压块下，尚未拧入）。
                var part = PartLibrary.CreateWithAttachments(item.Part!.Key, _scene);
                part.Pos = new Vector3(pos.X, pos.Y, 0f);
                _scene.AddPart(part);
                _selectedId = part.Id;
                newId = part.Id;
                _statusExtra = part.Kind == PartKind.Clamp
                    ? $"已把 {part.Name}（自带螺丝，尚未拧入）放到桌面"
                    : $"已把 {part.Name} 放到桌面";
            }
            if (attachTo is not null)
            {
                // 落点上有兼容的装配目标：复用场景内拖动松手的同一套 TryAttach（装到 / 装进 / 自动配镜架）。
                _dragId = newId;
                _dragIsPart = item.Part is not null;
                _attachCandidateId = attachTo;
                TryAttach();
                _dragId = null;
                _dragIsPart = false;
                _attachCandidateId = null;
            }
            MarkDirty();
            Refresh(true);
            CommitChange();   // 放置（以及附带的自动装配 / 自动配镜架）完成后记一步
        }
        catch (Exception ex)
        {
            _statusExtra = $"放置失败：{ex.Message}";
            UpdateStatus();
        }
    }

    /// <summary>单击放置时的落点：以相机注视点为中心，找一个离现有实体 60 mm 以上的空位。</summary>
    private Vector3 FreeSpot()
    {
        double x = Math.Round(_camera.Target.X / 25d) * 25d;
        double y = Math.Round(_camera.Target.Y / 25d) * 25d;

        bool Occupied(double px, double py)
        {
            foreach (var part in _scene.Parts)
            {
                if (part.ParentId is not null) continue;
                if (Math.Abs(part.Pos.X - px) < 60 && Math.Abs(part.Pos.Y - py) < 60) return true;
            }
            foreach (var el in _scene.Elements)
            {
                if (el.MountPartId is not null) continue;
                if (Math.Abs(el.Pos.X - px) < 60 && Math.Abs(el.Pos.Y - py) < 60) return true;
            }
            return false;
        }

        for (int ring = 0; ring < 8; ring++)
            for (int dx = -ring; dx <= ring; dx++)
                for (int dy = -ring; dy <= ring; dy++)
                {
                    if (Math.Max(Math.Abs(dx), Math.Abs(dy)) != ring) continue;
                    double px = Math.Clamp(x + dx * 75d, -TableHalfX, TableHalfX);
                    double py = Math.Clamp(y + dy * 75d, -TableHalfY, TableHalfY);
                    if (!Occupied(px, py)) return new Vector3((float)px, (float)py, 0f);
                }
        return new Vector3((float)x, (float)y, 0f);
    }

    /// <summary>当前平台底板的可用半宽 / 半深（离板边留 10 mm）。底板改尺寸后拖动 / 步进 / 落位边界自动跟着变。</summary>
    private double TableHalfX => Math.Max(20d, _scene.Table.SizeX * 0.5 - 10d);
    private double TableHalfY => Math.Max(20d, _scene.Table.SizeY * 0.5 - 10d);

    private void LeftToggle_Click(object sender, RoutedEventArgs e)
    {
        bool collapse = LeftCol.Width.Value > (double)App.Current.Resources["ObWidthCollapsed"];
        LeftCol.Width = new GridLength(collapse
            ? (double)App.Current.Resources["ObWidthCollapsed"]
            : (double)App.Current.Resources["ObWidthLeft"]);
        LeftToggle.Content = collapse ? "▶" : "◀";
        LeftBody.Visibility = collapse ? Visibility.Collapsed : Visibility.Visible;
        Viewport_InvalidateLayout();
    }

    private void RightToggle_Click(object sender, RoutedEventArgs e)
    {
        bool collapse = RightCol.Width.Value > (double)App.Current.Resources["ObWidthCollapsed"];
        RightCol.Width = new GridLength(collapse
            ? (double)App.Current.Resources["ObWidthCollapsed"]
            : (double)App.Current.Resources["ObWidthRight"]);
        RightToggle.Content = collapse ? "◀" : "▶";
        RightBody.Visibility = collapse ? Visibility.Collapsed : Visibility.Visible;
        Viewport_InvalidateLayout();
    }

    private void Viewport_InvalidateLayout()
    {
        _host?.Invalidate();
        UpdateHudPositions();
    }

    private void Toggle_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox box) return;
        bool on = box.IsChecked == true;
        switch (box.Name)
        {
            case "ToggleInc": _showInc = on; break;
            case "ToggleEm": _showEm = on; break;
            case "ToggleBeams": _showBeams = on; break;
            case "ToggleRays": _showRays = on; break;
            case "ToggleHud":
                _showHud = on;
                if (!on) ClearHuds();
                break;
            case "ToggleSnap": _snap = on; break;
            case "ToggleInset":
                _showInset = on;
                InsetCard.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
                break;
        }
        if (_ready) Refresh(false);
    }

    private void ApplyToolButtons()
    {
        // P0-2：ObToolButton / ObViewButton 的 Setter 引用 BridgeTypedTokens() 运行时注入的
        // token（ObHeightControl / ObPadSNudge / ObCornerMedium / ObBorderAll / ObHeightRow / ObPadXXS），
        // XAML 编译期的 StaticResource 找不到这些键、Setter 被静默丢弃；代码里按 App.Current.Resources
        // 直接查活动字典才拿得到真值（预设按钮就是这么做的）。这里显式设成本地值，本地值优先于样式。
        double height = (double)App.Current.Resources["ObHeightControl"];
        double fontSize = (double)App.Current.Resources["ObFontSizeBase300"];
        var padding = (Thickness)App.Current.Resources["ObPadSNudge"];
        var corner = (CornerRadius)App.Current.Resources["ObCornerMedium"];
        var border = (Thickness)App.Current.Resources["ObBorderAll"];
        var stroke = (Brush)App.Current.Resources["ObNeutralStroke1"];
        foreach (var b in new[] { PortalButton, SaveButton, UndoButton, RedoButton, LoadButton, ClearButton, ExportButton, SimOpenButton })
        {
            b.Height = height;
            b.FontSize = fontSize;
            b.Padding = padding;
            b.CornerRadius = corner;
            b.BorderThickness = border;
            b.BorderBrush = stroke;
            b.VerticalAlignment = VerticalAlignment.Center;
        }
        // ObViewButton 同病：只有 Width=48 与 FontSize（来自 Tokens.g.xaml）生效。
        double viewHeight = (double)App.Current.Resources["ObHeightRow"];
        var viewPadding = (Thickness)App.Current.Resources["ObPadXXS"];
        foreach (var child in ViewButtons.Children)
            if (child is Button vb)
            {
                vb.Height = viewHeight;
                vb.Padding = viewPadding;
                vb.CornerRadius = corner;
                vb.BorderThickness = border;
            }
        // ObToolToggle 无此问题：MinWidth=0 / VerticalAlignment 是字面量，FontSize 来自编译期 token。

        SaveButton.Foreground = TBrush("ObNeutralForeground1");
        UndoButton.Foreground = TBrush("ObNeutralForeground1");
        RedoButton.Foreground = TBrush("ObNeutralForeground1");
        LoadButton.Foreground = TBrush("ObNeutralForeground1");
        ClearButton.Foreground = TBrush("ObBrandForeground1");
        SaveButton.Background = TBrush("ObNeutralBackground1");
        UndoButton.Background = TBrush("ObNeutralBackground1");
        RedoButton.Background = TBrush("ObNeutralBackground1");
        LoadButton.Background = TBrush("ObNeutralBackground1");
        ClearButton.Background = TBrush("ObNeutralBackground1");
    }

    private void ToolButton_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (sender is Button b) b.Background = TBrush("ObNeutralBackground1Hover");
    }

    private void ToolButton_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (sender is Button b) b.Background = TBrush("ObNeutralBackground1");
    }

    private void ThemeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready) return;
        App.CurrentApp.SetTheme((ThemeChoice)ThemeCombo.SelectedIndex);
    }

    private void ApplyTheme()
    {
        RootGrid.RequestedTheme = App.CurrentApp.ThemeMode switch
        {
            ThemeChoice.Light => ElementTheme.Light,
            ThemeChoice.Dark => ElementTheme.Dark,
            _ => ElementTheme.Default,
        };
        ApplyToolButtons();
        if (_host is not null) _host.IsDark = App.CurrentApp.IsDark;
        if (_ready)
        {
            BuildLibrary();   // 重新取图：预览缩略图跟着深 / 浅主题换一套
            Refresh(true);
        }
    }

    private void OnRenderFailed(object? sender, string message) => StatusTip.Text = message;

    /// <summary>
    /// 设备丢失：按 RendererHost 契约重建。用 DispatcherQueue 投递到下一轮，绝不在回调里同步
    /// Dispose / 重入渲染；重建后重新订阅两个事件、重设 IsDark 与场景（P0-7）。
    /// </summary>
    private void OnDeviceLost(object? sender, string message)
    {
        if (_rebuildingRenderer) return;
        _rebuildingRenderer = true;
        DispatcherQueue.TryEnqueue(() =>
        {
            try
            {
                if (_host is { } old)
                {
                    old.DeviceLost -= OnDeviceLost;
                    old.RenderFailed -= OnRenderFailed;
                    old.Dispose();
                }
                _renderer.Dispose();
                _renderer = new Renderer();
                _host = new RendererHost(_renderer, Viewport);
                _host.RenderFailed += OnRenderFailed;
                _host.DeviceLost += OnDeviceLost;
                _host.IsDark = App.CurrentApp.IsDark;
                if (_renderScene is not null) _host.SetScene(_renderScene, _camera);
                StatusTip.Text = "显卡设备已重置，已重建渲染器";
            }
            catch (Exception ex)
            {
                StatusTip.Text = $"重建渲染器失败：{ex.Message}";
                App.CrashLog("RendererRebuild", ex);
            }
            finally { _rebuildingRenderer = false; }
        });
    }

    // ── 存档脏标记 / 保存 ────────────────────────────────────────────────────

    /// <summary>
    /// 是否有未保存的修改：<b>当前场景的存档签名</b>是否偏离<b>上次保存（显式 / 自动）或新建 / 打开 / 导入时的存档签名</b>。
    /// 显式保存与自动保存都只更新保存签名、标历史保存点而不清历史（A11），所以只能靠签名比对判断脏。
    /// <para>
    /// 签名就是只读 <see cref="SceneJson.Save"/> 写出的正文（与落盘内容同一口径；旧模型派生参数只叠加在导出副本上，
    /// 不改活场景，A7）。撤销 / 重做还原出来的新对象、派生参数在内存里是否回写都不影响签名：
    /// 回到上次保存的那个状态不脏，撤到更早的状态或重做越过保存点重新变脏。
    /// </para>
    /// <para>
    /// <see cref="_dirty"/> 只是改动入口留下的廉价提示：置过位、或已经打开项目（兜底漏标入口）时才去比对签名；
    /// 无项目又没报过改动的门户初始空场景直接算干净（否则空场景与空的初始签名永不相等，一关窗就误报）。
    /// 签名算不出来时保守按脏处理，绝不因为判定失败而放走未保存的修改。
    /// </para>
    /// </summary>
    internal bool IsDirty
    {
        get
        {
            if (!_dirty && _currentProjectId is null) return false;
            string? current = TrySaveSignature();
            return current is null || !string.Equals(_cleanSignature, current, StringComparison.Ordinal);
        }
    }
    internal bool HasCurrentProject => _currentProjectId is not null;
    internal Microsoft.UI.Xaml.XamlRoot DialogXamlRoot => RootGrid.XamlRoot;

    /// <summary>改动入口的廉价提示：只置位、不做序列化；真正的脏判定在 <see cref="IsDirty"/> 里按存档签名比对。</summary>
    private void MarkDirty() => _dirty = true;

    /// <summary>当前场景的存档签名（<see cref="SceneJson.Save"/> 正文）；序列化失败时记日志并返回 null，调用方按「脏」处理。</summary>
    private string? TrySaveSignature()
    {
        try
        {
            return SceneJson.Save(_scene);
        }
        catch (Exception ex)
        {
            App.CrashLog("SaveSignatureFailed", ex);
            return null;
        }
    }

    /// <summary>保存成功（显式 / 自动）或新建 / 打开 / 导入后：把当前场景的只读存档签名记为新的已保存签名，并清掉脏提示。</summary>
    private void MarkClean()
    {
        _dirty = false;
        _cleanSignature = TrySaveSignature() ?? string.Empty;
    }

    /// <summary>
    /// 窗口失焦时自动保存：失败只在状态栏提示，不弹窗、不阻塞。
    /// 自动保存只更新已保存签名、标干净并在历史里标保存点，<b>不重置撤销历史</b>（与显式保存一致，A11）。
    /// </summary>
    internal void AutoSaveOnLostFocus()
    {
        if (!IsDirty || _currentProjectId is null) return;
        try
        {
            FlushGestureBeforeSave();   // A12：半途手势先落一步，保证保存点与落盘内容一致
            var info = _projectStore.Save(_currentProjectId, _currentProjectName ?? "未命名项目", _scene);
            _currentProjectName = info.Name;
            UpdateProjectTitle();
            MarkClean();               // 只更新已保存签名、标干净；历史保留
            MarkHistorySavePoint();    // 在历史里标出保存点（不 ResetHistoryBaseline）
            _statusExtra = $"已自动保存（{info.ModifiedText}）";
        }
        catch (Exception ex)
        {
            _statusExtra = $"自动保存失败：{ex.Message}";
        }
        UpdateStatus();
    }

    /// <summary>
    /// 顶栏保存 / 关窗确认里的「保存」（显式保存）：成功返回 true。
    /// 显式保存与自动保存口径一致：更新已保存签名并在现有历史里标保存点（保留撤销历史）；只有新建 / 打开 / 导入才重置基线。
    /// </summary>
    internal async Task<bool> TrySaveAsync()
    {
        if (_currentProjectId is null)
        {
            string? name = await PromptProjectName("保存为新项目", "未命名项目");
            if (name is null) return false;
            try
            {
                FlushGestureBeforeSave();   // A12：保存前补一步，保存点才对应磁盘内容
                var created = _projectStore.Create(name, _scene);
                _currentProjectId = created.Id;
                _currentProjectName = created.Name;
                UpdateProjectTitle();
                MarkClean();
                MarkHistorySavePoint();
                _statusExtra = $"已保存为新项目「{name}」";
            }
            catch (Exception ex)
            {
                _statusExtra = $"保存失败：{ex.Message}";
                UpdateStatus();
                return false;
            }
            UpdateStatus();
            return true;
        }

        try
        {
            FlushGestureBeforeSave();   // A12：保存前补一步，保存点才对应磁盘内容
            var info = _projectStore.Save(_currentProjectId, _currentProjectName ?? "未命名项目", _scene);
            _currentProjectName = info.Name;
            UpdateProjectTitle();
            MarkClean();
            MarkHistorySavePoint();
            _statusExtra = $"已保存项目「{info.Name}」（{info.ModifiedText}）";
        }
        catch (Exception ex)
        {
            _statusExtra = $"保存失败：{ex.Message}";
            UpdateStatus();
            return false;
        }
        UpdateStatus();
        return true;
    }

    // ── 场景操作 ────────────────────────────────────────────────────────────

    private void LoadPreset(string id)
    {
        if (string.IsNullOrEmpty(id)) return;
        try
        {
            // 先在局部变量上完成预设装载 / 转换 / 对齐，成功后再替换当前场景：
            // 中途抛异常时旧场景与历史栈仍保持一致。
            var loaded = PresetLibrary.Load(id);
            // 预设仍是旧模型定义：转换成零件装配体并对齐共同光轴（网站 loadPreset → alignHeights）。
            double requestedZ = loaded.Elements.Count > 0 ? loaded.Elements[0].Pos.Z : 100d;
            LegacyAssembly.Convert(loaded);
            AssemblyResolver.AlignAxis(loaded, requestedZ);

            AbortTransientInteractions();
            _scene = loaded;
            _geometryCache.Clear();   // 场景整体替换：几何 memo 缓存必须丢弃（P0-6）

            _currentPresetId = id;
            _selectedId = null;
            _attachCandidateId = null;
            MarkDirty();
            ResetCamera();
            Refresh(true);
            CollapseLibraryForScene();
            // 计数由 UpdateStatus() 固定拼一次，这里不再重复（P0-3 的预设路径，实机已验证）。
            _statusExtra = "已载入预设";
            UpdateStatus();
            foreach (var child in PresetHost.Children)
                if (child is Button b && b.Tag is string tag)
                {
                    b.Background = tag == id
                        ? (Brush)App.Current.Resources["ObBrandBackground"]
                        : (Brush)App.Current.Resources["ObNeutralBackground1"];
                    b.Foreground = tag == id
                        ? (Brush)App.Current.Resources["ObScreenWhite"]
                        : (Brush)App.Current.Resources["ObNeutralForeground1"];
                }
            // 载入预设是普通的一步修改（可撤回到载入前），不是新基线：基线仍由新建 / 打开 / 保存决定。
            CommitChange();
        }
        catch (Exception ex)
        {
            _statusExtra = $"载入预设失败：{ex.Message}";
            UpdateStatus();
        }
    }

    private void ResetCamera()
    {
        _camera = new CameraState();
        _traceCache.Clear();   // B5：载入预设 / 打开（新建 / 导入）后场景整体替换，释放旧追迹结果
        var scene = SceneGeometry.Build(_scene, new GeometryOptions
        {
            IsDark = App.CurrentApp.IsDark,
            ShowBeams = false,
            ShowIncidentRays = _showInc,
            ShowEmissionRays = _showEm,
        }, _geometryCache);
        // B4：载入预设 / 打开项目的自动取景按元件包围盒（不含台面）贴合视场，元件才能占满视口。
        FitElementsCamera(scene);
        _host?.SetScene(scene, _camera);
    }

    /// <summary>「适应」用的整板包围盒中心与包围球半径：元件 + 零件（网格，排除光束）+ 台面。</summary>
    private static (Vector3 Center, float Radius) SceneBounds(RenderScene scene) => BoundsOf(scene, includeTable: true);

    /// <summary>元件 + 零件（网格，排除光束）的包围盒中心与包围球半径；<paramref name="includeTable"/> 为真时把台面矩形也算进去。</summary>
    private static (Vector3 Center, float Radius) BoundsOf(RenderScene scene, bool includeTable)
    {
        var (min, max) = ExtentsOf(scene, includeTable);
        if (float.IsPositiveInfinity(min.X)) return (Vector3.Zero, 600f);
        var center = (min + max) / 2f;
        float radius = 0f;
        foreach (float x in new[] { min.X, max.X })
            foreach (float y in new[] { min.Y, max.Y })
                foreach (float z in new[] { min.Z, max.Z })
                    radius = MathF.Max(radius, (new Vector3(x, y, z) - center).Length());
        return (center, MathF.Max(radius, 100f));
    }

    /// <summary>元件 + 零件（网格，排除光束）的轴对齐包围盒；<paramref name="includeTable"/> 为真时把台面矩形也算进去。</summary>
    private static (Vector3 Min, Vector3 Max) ExtentsOf(RenderScene scene, bool includeTable)
    {
        float minX = float.PositiveInfinity, minY = float.PositiveInfinity, minZ = float.PositiveInfinity;
        float maxX = float.NegativeInfinity, maxY = float.NegativeInfinity, maxZ = float.NegativeInfinity;
        foreach (var mesh in scene.Meshes)
        {
            if (string.Equals(mesh.Tag, "beam", StringComparison.Ordinal)) continue;
            foreach (var p in mesh.Positions)
            {
                minX = MathF.Min(minX, p.X); maxX = MathF.Max(maxX, p.X);
                minY = MathF.Min(minY, p.Y); maxY = MathF.Max(maxY, p.Y);
                minZ = MathF.Min(minZ, p.Z); maxZ = MathF.Max(maxZ, p.Z);
            }
        }
        // 台面是程序化网格（不在 scene.Meshes 里），但「适应」要看到整块底板 → 把它的矩形也算进包围盒
        if (includeTable && scene.Table is { } table)
        {
            float hx = table.SizeX * 0.5f, hy = table.SizeY * 0.5f;
            minX = MathF.Min(minX, -hx); maxX = MathF.Max(maxX, hx);
            minY = MathF.Min(minY, -hy); maxY = MathF.Max(maxY, hy);
            minZ = MathF.Min(minZ, -table.Thickness); maxZ = MathF.Max(maxZ, 0f);
        }
        return (new Vector3(minX, minY, minZ), new Vector3(maxX, maxY, maxZ));
    }

    /// <summary>
    /// B4：按当前相机朝向，把元件（网格顶点）都框进水平 / 垂直视场所需的最小距离（×1.1 余量）。
    /// 水平半视角 = atan(tan(垂直半视角) × 宽高比)；逐顶点取两个方向所需距离的最大值。
    /// </summary>
    private float FitDistanceForElements(RenderScene scene, Vector3 center)
    {
        var forward = CameraMath.Forward(_camera);
        var right = Vector3.Cross(forward, Vector3.UnitZ);
        if (right.LengthSquared() < 1e-12f) right = Vector3.UnitX;
        right = Vector3.Normalize(right);
        var up = Vector3.Normalize(Vector3.Cross(right, forward));
        float fov = Math.Clamp(_camera.FovDeg, 1f, 170f) * (MathF.PI / 180f);
        float aspect = Viewport.ActualHeight > 0 ? (float)(Viewport.ActualWidth / Viewport.ActualHeight) : 1f;
        if (!(aspect > 0f) || float.IsInfinity(aspect)) aspect = 1f;
        float tanV = MathF.Max(1e-4f, MathF.Tan(fov / 2f));
        float tanH = tanV * aspect;
        float need = 0f;
        foreach (var mesh in scene.Meshes)
        {
            if (string.Equals(mesh.Tag, "beam", StringComparison.Ordinal)) continue;
            foreach (var p in mesh.Positions)
            {
                var o = p - center;
                float oz = Vector3.Dot(o, forward);
                need = MathF.Max(need, MathF.Abs(Vector3.Dot(o, right)) / tanH - oz);
                need = MathF.Max(need, MathF.Abs(Vector3.Dot(o, up)) / tanV - oz);
            }
        }
        return (float)Math.Clamp(need * 1.1f, 200d, 12000d);
    }

    private float FitDistance(float radius)
    {
        float fov = Math.Clamp(_camera.FovDeg, 1f, 170f) * (MathF.PI / 180f);
        // B4：同时约束垂直与水平视场（水平半视角 = atan(tan(垂直半视角) × 宽高比)），取较小者免得左右被裁。
        float aspect = Viewport.ActualHeight > 0 ? (float)(Viewport.ActualWidth / Viewport.ActualHeight) : 1f;
        if (!(aspect > 0f) || float.IsInfinity(aspect)) aspect = 1f;
        float halfV = fov / 2f;
        float halfH = MathF.Atan(MathF.Tan(halfV) * aspect);
        float half = MathF.Min(halfV, halfH);
        return (float)Math.Clamp(radius / MathF.Max(0.1f, MathF.Sin(half)) * 1.1f, 200d, 12000d);
    }

    /// <summary>B4：把相机设到元件包围盒的取景（目标点 + 贴合视场的距离）；空场景回退到 600 的兜底半径。</summary>
    private void FitElementsCamera(RenderScene scene)
    {
        var (min, max) = ExtentsOf(scene, includeTable: false);
        if (float.IsPositiveInfinity(min.X))
        {
            _camera.Target = Vector3.Zero;
            _camera.Distance = FitDistance(600f);
            return;
        }
        _camera.Target = (min + max) / 2f;
        _camera.Distance = FitDistanceForElements(scene, _camera.Target);
    }

    private void ApplyCamera()
    {
        _host?.Camera = _camera;
        UpdateHudPositions();
    }

    private void FitView()
    {
        if (_renderScene is null) return;
        var (center, radius) = SceneBounds(_renderScene);
        _camera.Target = center;
        _camera.Distance = FitDistance(radius);
        ApplyCamera();
    }

    /// <summary>B4：视角预设的取景——按元件包围盒（不含台面）取景。</summary>
    private void FitElementsView()
    {
        if (_renderScene is null) return;
        FitElementsCamera(_renderScene);
        ApplyCamera();
    }

    private void ViewPreset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button b) return;
        switch (b.Tag as string)
        {
            case "iso": _camera.YawDeg = -35f; _camera.PitchDeg = 28f; break;
            case "top": _camera.YawDeg = 0f; _camera.PitchDeg = 89f; break;
            case "front": _camera.YawDeg = 0f; _camera.PitchDeg = 0f; break;
            case "side": _camera.YawDeg = 90f; _camera.PitchDeg = 0f; break;
            case "fit": FitView(); return;
            default: return;
        }
        FitElementsView();   // B4：四个视角预设按元件包围盒取景；「适应」（case "fit"）仍是整板的 FitView
    }

    private void Viewport_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (PickAt(e.GetPosition(Viewport)) is null) FitView();
        e.Handled = true;
    }

    private void DeleteEntity(string id)
    {
        if (_scene.FindPart(id) is not null)
        {
            var part = _scene.FindPart(id)!;
            bool isMount = part.Kind == PartKind.Mount;
            var mountedOptics = _scene.Elements
                .Where(e => string.Equals(e.MountPartId, id, StringComparison.Ordinal))
                .ToArray();
            // 用解析结果先回填子零件 / 光学件坐标再删，才是真正的「留在原地」（P0-3）。
            var resolved = _resolved ?? AssemblyResolver.Resolve(_scene);
            if (!AssemblyResolver.RemovePart(_scene, resolved, id)) return;
            _statusExtra = isMount && mountedOptics.Length > 0
                ? $"已删除镜架；里面的 {string.Join("、", mountedOptics.Select(o => o.Name))} 已取出并留在原位（未装镜架，不再追迹）"
                : "已删除零件（挂在它上面的零件留在原地）";
        }
        else if (_scene.Remove(id))
        {
            _statusExtra = "已删除光学件";
        }
        else return;

        MarkDirty();
        if (_selectedId == id) _selectedId = null;
        _attachCandidateId = null;
        Refresh(true);
        CommitChange();
    }

    private void ToggleVisibility(string id)
    {
        var el = _scene.FindById(id);
        if (el is not null) el.Visible = !el.Visible;
        else if (_scene.FindPart(id) is { } part) part.Visible = !part.Visible;
        else return;

        MarkDirty();
        if (_selectedId == id) _selectedId = null;
        Refresh(true);
        _statusExtra = "已切换显示";
        UpdateStatus();
        CommitChange();
    }

    private void Select(string? id)
    {
        if (_selectedId == id) return;
        _selectedId = id;
        _attachCandidateId = null;
        Refresh(false);
        RebuildElementList();
        RebuildPartList();
        RebuildProps();
        RebuildImaging();
    }

    // ── 刷新管线 ────────────────────────────────────────────────────────────

    /// <summary>指针拖动 / 动画的合并刷新：一帧内多次请求只跑一次 Refresh(false)。</summary>
    private void RequestRefresh()
    {
        if (_refreshQueued) return;
        _refreshQueued = true;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!_refreshQueued) return;   // 已被同步的全量刷新吃掉
            _refreshQueued = false;
            Refresh(false);
        });
    }

    private void Refresh(bool full, bool realignClamps = true)
    {
        if (!_ready) return;
        if (full) _refreshQueued = false;   // 同步全量刷新后不必再跑排队的增量刷新
        try
        {
            // 已拧紧的螺丝先对齐到最近孔位（装配 / 读档 / 换型号之后都要重新对孔）；撤销 / 重做跳过对孔以免改写还原状态。
            if (realignClamps && !_clampRotating) RealignFixedClamps();

            // 装配解析先行：零件树 → 世界位姿，并挑出「已装到接杆上」的光学件。
            _resolved = AssemblyResolver.Resolve(_scene);
            // 实体拖动中：用本帧最新解析结果更新松手落点处的装配候选（每帧最多一次，不随指针事件重复 Resolve）。
            if (_mode == DragMode.Entity && _pressMoved && _dragId is not null)
                UpdateAttachCandidate(_dragDropWorld);
            var traced = _resolved.TraceScene;

            var sw = System.Diagnostics.Stopwatch.StartNew();
            var options = new TraceOptions
            {
                MaxSegments = 48,
                Patterns = PatternBinder.Build(traced),
            };
            _trace = TraceCache.TraceCached(traced, options, _traceCache);   // B5：按输入签名复用上次追迹结果
            _traceMs = sw.Elapsed.TotalMilliseconds;

            var hits = new Dictionary<string, GeometryHitSides>(StringComparer.Ordinal);
            foreach (var kv in _trace.ElemHits)
                hits[kv.Key] = new GeometryHitSides(kv.Value.Plus, kv.Value.Minus);

            _renderScene = SceneGeometry.Build(_scene, new GeometryOptions
            {
                Resolved = _resolved,
                SelectedId = _selectedId,
                HighlightId = _attachCandidateId,
                IsDark = App.CurrentApp.IsDark,
                ShowIncidentRays = _showInc,
                ShowEmissionRays = _showEm,
                ShowBeams = _showBeams,
                Beams = _trace.Beams,
                HitSides = hits,
            }, _geometryCache);
            if (_showRays) SceneGeometry.AppendRays(_renderScene, _trace.Rays);
            _host?.SetScene(_renderScene, _camera);

            if (full)
            {
                RebuildElementList();
                RebuildPartList();
                RebuildProps();
                RebuildImaging();
            }
            EnsureHuds();
            UpdateHudValues();
            UpdateHudSelection();
            if (!_hudFrozen) UpdateHudPositions();
            UpdateInset();
            UpdateStatus();
        }
        catch (Exception ex)
        {
            _statusExtra = $"刷新失败：{ex.Message}";
            App.CrashLog("RefreshFailed", ex);
            UpdateStatus();
        }
    }

    private void UpdateStatus()
    {
        int rays = _trace?.Rays.Count ?? 0;
        int seg = 0;
        if (_trace is not null)
            foreach (var r in _trace.Rays)
                seg += Math.Max(0, r.Points.Length - 1);
        string mode = _showBeams && _showRays ? "光束+光线" : _showBeams ? "光束" : _showRays ? "光线" : "无";
        bool truncated = _trace is { Truncated: true };
        string warning = truncated
            ? $" · ⚠ 结果被截断，已丢弃 {_trace!.DroppedPaths} 条路径"
            : "";
        StatusText.Text = $"显示：{mode} · {rays} 条光线 · {seg} 段 · 追迹 {_traceMs:0.0}ms{warning}";
        // 警示色取现有品牌红 token，不硬编码颜色（P0-4 统一后它也是强调色）。
        StatusText.Foreground = TBrush(truncated ? "ObBrandForeground1" : "ObNeutralForeground3");   // B7b：按页面主题解析

        int untraced = _resolved?.Optics.Values.Count(o => !o.Traced) ?? 0;
        string pending = untraced > 0 ? $" · {untraced} 个还没装到接杆上（不追迹）" : "";
        string extra = string.IsNullOrEmpty(_statusExtra) ? "" : " · " + _statusExtra;
        StatusTip.Text = $"{_scene.Elements.Count} 个光学件 · {_scene.Parts.Count} 个零件{pending}{extra}";
    }

    // ── 视口指针交互 ────────────────────────────────────────────────────────

    private void Viewport_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (!_ready) return;
        _gestureKey = null;
        _gestureChanged = false;
        var p = e.GetCurrentPoint(Viewport);
        _pressPoint = p.Position;
        _orbitLast = p.Position;
        _pressMoved = false;
        _pressWasEmpty = false;
        _lockAxis = null;
        _dragDropWorld = default;
        _clampStartAngle = null;
        _screwStartR = null;
        Viewport.CapturePointer(e.Pointer);

        if (p.Properties.IsRightButtonPressed || p.Properties.IsMiddleButtonPressed)
        {
            // 右键点在可调螺丝 / 锁紧环 / 滑环上：逆时针拧（反向），不进入平移。
            if (p.Properties.IsRightButtonPressed && PickAt(p.Position) is { } rightTag)
            {
                var (rightId, rightRole) = SplitPickTag(rightTag);
                // 先查调节表：像可动座 #cell 这种带 # 但无调节角色的标签不按螺丝处理（B11）
                // B14：滑环标签 slide → 调节角色 focus 的映射在 ResolveAdjustRole 里统一做。
                if (rightRole is not null && rightId is not null && _scene.FindPart(rightId) is { } rightPart)
                {
                    string rightAdjustRole = ResolveAdjustRole(rightPart, rightRole);
                    if (PartAdjustments.TryGet(rightPart, rightAdjustRole, out _))
                    {
                        _mode = DragMode.None;
                        Select(rightPart.Id);
                        BeginAdjustHold(rightPart, rightAdjustRole, reverse: true);
                        e.Handled = true;
                        return;
                    }
                }
            }
            _mode = DragMode.Pan;
            SetCursor(InputSystemCursorShape.SizeAll);
            e.Handled = true;
            return;
        }
        if (!p.Properties.IsLeftButtonPressed) return;

        var hit = PickAt(p.Position);
        if (hit is null)
        {
            _mode = DragMode.Orbit;
            _pressWasEmpty = true;
            SetCursor(InputSystemCursorShape.SizeAll);
            e.Handled = true;
            return;
        }

        // 点微调螺丝 / 锁紧环 / 滑环（拾取标签形如 零件id#角色，且角色在调节表里）：拧动它，不进入拖拽态。
        // 非调节角色（如可动座 #cell）落到下面按普通零件拖动装配体（B11）。
        var (hitId, role) = SplitPickTag(hit);
        if (role is not null && hitId is not null && _scene.FindPart(hitId) is { } adjustable)
        {
            string adjustRole = ResolveAdjustRole(adjustable, role);   // B14：滑环标签 slide → 调节角色 focus
            if (PartAdjustments.TryGet(adjustable, adjustRole, out _))
            {
                // 按住不动 = 连续拧（0.4 秒后连发）；按住上下拖 = 跟手拧（上 +、下 −）。
                _mode = DragMode.Adjust;
                Select(adjustable.Id);
                // Shift + 左键 = 逆时针（反向拧），和右键等价
                BeginAdjustHold(adjustable, adjustRole, reverse: IsModifierDown(VirtualKey.Shift));
                e.Handled = true;
                return;
            }
        }
        hit = hitId ?? hit;

        // 松不脱螺丝（挂在压块上）：单击 = 拧入 / 拧出（松开时没拖动才算单击）；
        // 按住拖 = 沿压块的腰形槽径向滑动（不拖动整套装配体）。
        if (_scene.FindPart(hit) is { Kind: PartKind.Screw } screw)
        {
            Select(screw.Id);
            if (screw.ParentId is not null && _scene.FindPart(screw.ParentId) is { Kind: PartKind.Clamp })
            {
                _mode = DragMode.ScrewSlide;
                _dragId = screw.Id;
                _screwStartR = screw.GetDouble("screwR", ForkClamp.DefaultScrewR);   // B13：取消时还原槽位
                SetCursor(InputSystemCursorShape.SizeAll);
                e.Handled = true;
                return;
            }
            // 还没装到压块上：点一下给提示（照旧）
            _mode = DragMode.None;
            ToggleScrew(screw);
            Viewport.ReleasePointerCapture(e.Pointer);
            e.Handled = true;
            return;
        }

        // 压块：拖动只让它绕装配体轴线转动，不移动整套装配体。
        if (_scene.FindPart(hit) is { Kind: PartKind.Clamp } clampPart)
        {
            Select(clampPart.Id);
            _mode = DragMode.ClampRotate;
            _dragId = clampPart.Id;
            _clampRotating = false;
            _clampStartAngle = clampPart.GetDouble("angle", ForkClamp.DefaultForkAngle);   // B13：取消时还原转角
            _gestureKey = NewGestureKey($"clampAngle:{clampPart.Id}");
            _gestureChanged = false;
            SetCursor(InputSystemCursorShape.SizeAll);
            e.Handled = true;
            return;
        }

        // 其余实体：选中并开始拖拽。拖着装配体上的零件 = 移动整个装配体（拆装用属性面板的「拆下」）。
        Select(hit);
        var (targetId, isPart) = DragTargetFor(hit);
        _mode = DragMode.Entity;
        _dragId = targetId;
        _dragIsPart = isPart;
        _gestureKey = NewGestureKey($"move:{targetId}");
        _gestureChanged = false;
        _dragStartPos = isPart
            ? _scene.FindPart(targetId)?.Pos ?? Vector3.Zero
            : _scene.FindById(targetId)?.Pos ?? Vector3.Zero;
        // A8：落点初值取拖动起点（XY 台面坐标）；移动中每帧更新，松手时按最终落点重新判定装配候选。
        _dragDropWorld = new Vector3(_dragStartPos.X, _dragStartPos.Y, 0f);
        // 同轴组：记下组内其它装配体根的起点位置（拖动时一起平移，保持相对位置）
        _dragGroupStarts.Clear();
        if (isPart && CoaxialGroup.IsLinked(_scene, targetId) && CoaxialGroup.GroupIdOf(_scene, targetId) is { } dragGroupId)
            foreach (var rid in CoaxialGroup.RootsInGroup(_scene, dragGroupId))
                if (rid != targetId && _scene.FindPart(rid) is { } rp0) _dragGroupStarts[rid] = rp0.Pos;
        _planeStart = CameraMath.ScreenToPlane(_camera, (float)p.Position.X, (float)p.Position.Y,
            (float)Viewport.ActualWidth, (float)Viewport.ActualHeight, 0f);
        SetCursor(InputSystemCursorShape.SizeAll);
        e.Handled = true;
    }

    private void Viewport_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_ready) return;
        var p = e.GetCurrentPoint(Viewport).Position;
        float dx = (float)(p.X - _pressPoint.X);
        float dy = (float)(p.Y - _pressPoint.Y);
        if (Math.Abs(dx) > 4 || Math.Abs(dy) > 4) _pressMoved = true;

        switch (_mode)
        {
            case DragMode.Adjust:
                HandleAdjustDrag(p);
                break;

            case DragMode.ClampRotate when _dragId is not null:
            {
                var clamp = _scene.FindPart(_dragId);
                if (clamp is null) break;
                var state = (_resolved ?? AssemblyResolver.Resolve(_scene)).Part(clamp.Id);
                if (state is null) break;
                var hitP = CameraMath.ScreenToPlane(_camera, (float)p.X, (float)p.Y,
                    (float)Viewport.ActualWidth, (float)Viewport.ActualHeight, 0f);
                if (hitP is null) break;
                _clampRotating = true;
                double ang = Math.Atan2(hitP.Value.Y - state.Axis.Y, hitP.Value.X - state.Axis.X) * 180.0 / Math.PI;
                bool angleChanged = Math.Abs(ang - clamp.GetDouble("angle", ForkClamp.DefaultForkAngle)) > 1e-9;
                clamp.Params.Set("angle", ang);   // 压块长臂跟着指针绕轴线转
                _statusExtra = $"压块转角 {ang:0}°（松开后可把螺丝沿槽拖到孔位再拧入）";
                MarkDirty();
                // A8：拖动途中不做全量快照（不压历史栈），只记「改过」；松手时统一 Resolve 并压入一步。
                if (angleChanged) _gestureChanged = true;
                RequestRefresh();
                break;
            }

            case DragMode.ScrewSlide when _dragId is not null:
            {
                if (!_pressMoved) break;   // 还没拖动：保持「单击 = 拧入/拧出」的语义
                var screw = _scene.FindPart(_dragId);
                var clamp = screw?.ParentId is null ? null : _scene.FindPart(screw.ParentId);
                if (screw is null || clamp is null) break;
                if (screw.GetBool("fixed", false))
                {
                    _statusExtra = "螺丝已拧入：先单击它拧出，再沿压块腰形槽拖动";
                    UpdateStatus();
                    break;
                }
                var state = (_resolved ?? AssemblyResolver.Resolve(_scene)).Part(clamp.Id);
                if (state is null) break;
                var hitP = CameraMath.ScreenToPlane(_camera, (float)p.X, (float)p.Y,
                    (float)Viewport.ActualWidth, (float)Viewport.ActualHeight, 0f);
                if (hitP is null) break;
                // 螺丝沿腰形槽滑动：只取「到轴线」的径向距离，钳在槽口可滑范围 [27.6, 57.5] mm。
                double rx = hitP.Value.X - state.Axis.X, ry = hitP.Value.Y - state.Axis.Y;
                double r = Math.Clamp(Math.Sqrt(rx * rx + ry * ry), ForkClamp.SlotRange.Min, ForkClamp.SlotRange.Max);
                bool radiusChanged = Math.Abs(r - screw.GetDouble("screwR", ForkClamp.DefaultScrewR)) > 1e-9;
                screw.Params.Set("screwR", r);
                _statusExtra = $"螺丝沿槽滑到 r = {r:0.0} mm";
                MarkDirty();
                if (radiusChanged) _gestureChanged = true;   // A8：途中不压栈，松手统一记一步
                RequestRefresh();
                break;
            }

            case DragMode.Entity when _dragId is not null:
            {
                if (_planeStart is null) break;
                var hit = CameraMath.ScreenToPlane(_camera, (float)p.X, (float)p.Y,
                    (float)Viewport.ActualWidth, (float)Viewport.ActualHeight, 0f);
                if (hit is null) break;
                var raw = hit.Value - _planeStart.Value;
                bool shift = IsModifierDown(VirtualKey.Shift);
                if (!shift) _lockAxis = null;
                else if (_lockAxis is null && (Math.Abs(raw.X) > 1 || Math.Abs(raw.Y) > 1))
                    _lockAxis = Math.Abs(raw.X) >= Math.Abs(raw.Y) ? "x" : "y";

                double nx = _lockAxis == "y" ? _dragStartPos.X : _dragStartPos.X + raw.X;
                double ny = _lockAxis == "x" ? _dragStartPos.Y : _dragStartPos.Y + raw.Y;
                if (_snap) { nx = Snap(nx); ny = Snap(ny); }
                nx = Math.Clamp(Math.Round(nx, 2), -TableHalfX, TableHalfX);
                ny = Math.Clamp(Math.Round(ny, 2), -TableHalfY, TableHalfY);
                bool positionChanged = false;

                if (_dragIsPart)
                {
                    // 同轴组：编了组的装配体只能沿着笼杆 / 光轴方向滑动（把位移投影到轴方向，垂直分量丢掉）
                    if (_resolved is not null && CoaxialGroup.GroupIdOf(_scene, _dragId) is not null)
                    {
                        var (ax, ay) = CoaxialGroup.AlongAxis(_scene, _resolved, _dragId, nx - _dragStartPos.X, ny - _dragStartPos.Y);
                        nx = Math.Clamp(Math.Round(_dragStartPos.X + ax, 2), -TableHalfX, TableHalfX);
                        ny = Math.Clamp(Math.Round(_dragStartPos.Y + ay, 2), -TableHalfY, TableHalfY);
                    }
                    if (_scene.FindPart(_dragId) is { } part)
                    {
                        var nextPos = new Vector3((float)nx, (float)ny, 0f);
                        if (part.Pos != nextPos) { part.Pos = nextPos; positionChanged = true; }
                    }
                    // 同轴组：组内其它装配体根按同一位移（以拖动起点快照算）一起平移
                    if (_dragGroupStarts.Count > 0)
                    {
                        double gdx = nx - _dragStartPos.X, gdy = ny - _dragStartPos.Y;
                        foreach (var (gid2, start) in _dragGroupStarts)
                            if (_scene.FindPart(gid2) is { } peerPart)
                            {
                                var peerNext = new Vector3(
                                    (float)Math.Clamp(start.X + gdx, -TableHalfX, TableHalfX),
                                    (float)Math.Clamp(start.Y + gdy, -TableHalfY, TableHalfY), 0f);
                                if (peerPart.Pos != peerNext) { peerPart.Pos = peerNext; positionChanged = true; }
                            }
                    }
                }
                else if (_scene.FindById(_dragId) is { } el)
                {
                    var nextPos = new Vector3((float)nx, (float)ny, el.Pos.Z);
                    if (el.Pos != nextPos) { el.Pos = nextPos; positionChanged = true; }
                }

                // A8：移动途中不 Realign / 不 Resolve / 不快照；对孔与装配候选都在每帧 Refresh(false) 里做一次，
                // 这里只存落点与脏提示。整段拖动在松手时统一压入一步。
                _dragDropWorld = new Vector3((float)nx, (float)ny, 0f);
                if (positionChanged)
                {
                    _gestureChanged = true;
                    MarkDirty();
                }
                RequestRefresh();
                break;
            }
            case DragMode.Orbit:
            {
                float ox = (float)(p.X - _orbitLast.X);
                float oy = (float)(p.Y - _orbitLast.Y);
                _orbitLast = p;
                _camera.YawDeg -= ox * 0.3f;
                _camera.PitchDeg = Math.Clamp(_camera.PitchDeg + oy * 0.3f, -89f, 89f);
                ApplyCamera();
                break;
            }
            case DragMode.Pan:
            {
                float ox = (float)(p.X - _orbitLast.X);
                float oy = (float)(p.Y - _orbitLast.Y);
                _orbitLast = p;
                float k = _camera.Distance * 0.0015f;
                var forward = CameraMath.Forward(_camera);
                var right = Vector3.Normalize(Vector3.Cross(forward, Vector3.UnitZ));
                var up = Vector3.Cross(right, forward);
                _camera.Target -= right * (ox * k);
                _camera.Target += up * (oy * k);
                ApplyCamera();
                break;
            }
            default:
            {
                HoverPick(p);   // B6：悬停路径 16 ms 节流（其它路径仍直调 PickAt）
                break;
            }
        }
    }

    private void Viewport_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        StopAdjustHold();
        if (_mode == DragMode.None)
        {
            Viewport.ReleasePointerCapture(e.Pointer);
            return;
        }
        var p = e.GetCurrentPoint(Viewport).Position;

        if (_mode == DragMode.ClampRotate)
        {
            // 压块转动结束：复位标志并全量刷新（若螺丝已拧紧，会按最近孔位重新对齐）。
            _clampRotating = false;
            bool moved = _pressMoved;
            _mode = DragMode.None;
            _dragId = null;
            SetCursor(InputSystemCursorShape.Arrow);
            Viewport.ReleasePointerCapture(e.Pointer);
            e.Handled = true;
            Refresh(true);
            if (moved)
            {
                _statusExtra = "已转动压块";
                UpdateStatus();
            }
            if (_gestureChanged) CommitChange();   // A8：松手统一记一步（终态已解析、对孔完毕）
            _gestureKey = null;
            _gestureChanged = false;
            return;
        }

        if (_mode == DragMode.ScrewSlide)
        {
            // 没拖动 = 单击螺丝：拧入 / 拧出；拖动过 = 停在新槽位。
            bool moved = _pressMoved;
            string? screwId = _dragId;
            _mode = DragMode.None;
            _dragId = null;
            SetCursor(InputSystemCursorShape.Arrow);
            Viewport.ReleasePointerCapture(e.Pointer);
            e.Handled = true;
            if (!moved && screwId is not null && _scene.FindPart(screwId) is { } sc)
            {
                Select(sc.Id);
                ToggleScrew(sc);
            }
            else
            {
                Refresh(true);
                if (_gestureChanged) CommitChange();   // A8：停在新槽位，整段滑动只记一步
            }
            _gestureKey = null;
            _gestureChanged = false;
            return;
        }

        if (_mode == DragMode.Entity && _pressMoved)
        {
            bool attached = false;
            // A8：装配候选以松手这一刻为准——用最终落点与最新解析结果重算，不依赖最后一份排队刷新是否已执行。
            _resolved = AssemblyResolver.Resolve(_scene);
            UpdateAttachCandidate(_dragDropWorld);
            if (_attachCandidateId is not null) attached = TryAttach();
            _attachCandidateId = null;
            bool changed = _gestureChanged || attached;
            if (changed) MarkDirty();
            // B12：先复位拖动模式与拖动对象（以及 _pressMoved），再 Refresh(true)。
            // 否则 Refresh 里的装配候选钩子（_mode == Entity && _pressMoved && _dragId 都还在）会用同一落点
            // 把刚装上的目标重新算成候选，松手后目标持续高亮到下一次选中。
            _mode = DragMode.None;
            _dragId = null;
            _dragIsPart = false;
            _pressMoved = false;
            _planeStart = null;
            _lockAxis = null;
            _gestureKey = null;
            _gestureChanged = false;
            Refresh(true);
            if (string.IsNullOrEmpty(_statusExtra)) _statusExtra = "已移动";
            UpdateStatus();
            // A8：途中零快照；松手 Refresh(true) 已解析 + 对孔，这里压入唯一一步终态（没动过位置也不记空步）。
            if (changed) CommitChange();
        }
        else if (_pressWasEmpty && !_pressMoved)
        {
            Select(null);
        }

        _mode = DragMode.None;
        _dragId = null;
        _pressWasEmpty = false;
        _gestureKey = null;
        _gestureChanged = false;
        SetCursor(InputSystemCursorShape.Arrow);
        Viewport.ReleasePointerCapture(e.Pointer);
        e.Handled = true;
    }

    /// <summary>
    /// B13：指针被系统取消（触控取消 / 被别的手势打断）→ 按「复位」处理，不走松手装配、也不记一步历史。
    /// </summary>
    private void Viewport_PointerCanceled(object sender, PointerRoutedEventArgs e)
    {
        if (!_ready) return;
        CancelViewportGesture();
        e.Handled = true;
    }

    /// <summary>
    /// B13：指针捕获被抢走（窗口失活、弹出层抢捕获等）→ 同取消处理。
    /// 正常松手末尾的 <c>ReleasePointerCapture</c> 也会触发本事件，但那时临时状态已复位（<see cref="CancelViewportGesture"/> 会直接返回）。
    /// </summary>
    private void Viewport_LostPointerCapture(object sender, PointerRoutedEventArgs e)
    {
        if (!_ready) return;
        CancelViewportGesture();
    }

    /// <summary>
    /// B13：把进行中的指针手势按「复位」处理：停掉按住连发 / 连续微调，把被拖的零件（含同轴组员）、压块转角、
    /// 螺丝槽位、微调量还原到按下时的状态，清空装配候选高亮并释放捕获，然后 Refresh 重画。不装配、不写历史。
    /// </summary>
    private void CancelViewportGesture()
    {
        // 没有任何进行中的临时手势（比如正常松手后触发的 PointerCaptureLost）→ 什么都不做。
        if (_mode == DragMode.None && _adjustPart is null) return;

        // 1) 按住微调（3D 里按住螺丝 / 拖动拧）：停表并还原到按下那一格之前的值。
        _adjustTimer?.Stop();
        if (_adjustPart is not null && _adjustDef is not null)
            PartAdjustments.Set(_adjustPart, _adjustDef, _adjustStartValue);
        _adjustPart = null;
        _adjustDef = null;
        _adjustDragging = false;
        _adjustKey = null;
        _adjustGestureChanged = false;

        // 2) 按模式把被改动的状态还原到拖动起点。
        if (_dragId is not null)
        {
            if (_mode == DragMode.Entity)
            {
                if (_dragIsPart)
                {
                    if (_scene.FindPart(_dragId) is { } dragged) dragged.Pos = _dragStartPos;
                    foreach (var (gid, start) in _dragGroupStarts)
                        if (_scene.FindPart(gid) is { } peer) peer.Pos = start;
                }
                else if (_scene.FindById(_dragId) is { } el)
                {
                    el.Pos = new Vector3(_dragStartPos.X, _dragStartPos.Y, el.Pos.Z);
                }
            }
            else if (_mode == DragMode.ClampRotate && _clampStartAngle is { } startAngle &&
                     _scene.FindPart(_dragId) is { } clamp)
            {
                clamp.Params.Set("angle", startAngle);
            }
            else if (_mode == DragMode.ScrewSlide && _screwStartR is { } startR &&
                     _scene.FindPart(_dragId) is { } slideScrew)
            {
                slideScrew.Params.Set("screwR", startR);
            }
        }

        // 3) 复位全部临时状态（与 AbortTransientInteractions 同口径，不动场景内容）。
        _clampRotating = false;
        _mode = DragMode.None;
        _dragId = null;
        _dragIsPart = false;
        _dragStartPos = default;
        _dragGroupStarts.Clear();
        _planeStart = null;
        _lockAxis = null;
        _pressMoved = false;
        _pressWasEmpty = false;
        _dragDropWorld = default;
        _attachCandidateId = null;
        _gestureKey = null;
        _gestureChanged = false;
        _clampStartAngle = null;
        _screwStartR = null;

        if (_ready)
        {
            try { Viewport.ReleasePointerCaptures(); } catch { /* 视口已释放时忽略 */ }
            SetCursor(InputSystemCursorShape.Arrow);
            Refresh(true);   // 复位后重画（几何 / 命中 / 属性面板都回到拖动前）；不 CommitChange
        }
    }

    private void Viewport_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        int delta = e.GetCurrentPoint(Viewport).Properties.MouseWheelDelta;
        var pos = e.GetCurrentPoint(Viewport).Position;

        // 滚轮悬停在可调螺丝 / 锁紧环 / 滑环上：上滚加一格、下滚减一格（不缩放视角）。
        if (_ready && PickAt(pos) is { } wheelTag)
        {
            var (wheelId, wheelRole) = SplitPickTag(wheelTag);
            if (wheelRole is not null && wheelId is not null && _scene.FindPart(wheelId) is { } wheelPart &&
                PartAdjustments.TryGet(wheelPart, ResolveAdjustRole(wheelPart, wheelRole), out var wheelDef))
            {
                double beforeValue = PartAdjustments.Value(wheelPart, wheelDef);
                double v = PartAdjustments.Nudge(wheelPart, wheelDef, delta > 0 ? 1 : -1);
                _statusExtra = DescribeAdjust(wheelPart, wheelDef, v);
                MarkDirty();
                Refresh(true);
                if (v != beforeValue) CommitChange();   // 每一格滚轮是一步；到量程边界没变时不记空步
                e.Handled = true;
                return;
            }
        }

        float w = (float)Viewport.ActualWidth, h = (float)Viewport.ActualHeight;
        var before = CameraMath.ScreenToPlane(_camera, (float)pos.X, (float)pos.Y, w, h, _camera.Target.Z);
        _camera.Distance = (float)Math.Clamp(_camera.Distance * Math.Exp(-delta * 0.001), 200d, 12000d);
        if (before is not null)
        {
            var after = CameraMath.ScreenToPlane(_camera, (float)pos.X, (float)pos.Y, w, h, _camera.Target.Z);
            if (after is not null) _camera.Target += before.Value - after.Value;
        }
        ApplyCamera();
        e.Handled = true;
    }

    private string? PickAt(Windows.Foundation.Point p)
    {
        if (_renderScene is null || Viewport.ActualWidth <= 0 || Viewport.ActualHeight <= 0) return null;
        float w = (float)Viewport.ActualWidth, h = (float)Viewport.ActualHeight;
        float ndcX = 2f * (float)p.X / w - 1f;
        float ndcY = 1f - 2f * (float)p.Y / h;
        return Renderer.Pick(_renderScene, _camera, ndcX, ndcY, w / h);
    }

    /// <summary>
    /// B6：悬停拾取节流。距上次悬停拾取不足 16 ms 的移动先记下最后一点，
    /// 由一次性定时器在间隔结束时补一次尾随拾取（停在原地时高亮仍落在最新位置）。
    /// 只由 Viewport_PointerMoved 的 default（悬停）分支调用，按下 / 拖动 / 滚轮 / 右键不经过这里。
    /// </summary>
    private void HoverPick(Windows.Foundation.Point p)
    {
        long now = Environment.TickCount64;
        if (now - _hoverPickTick >= HoverPickIntervalMs)
        {
            _hoverPickTick = now;
            _hoverPickPending = false;
            ApplyHoverPick(p);
            return;
        }

        _hoverPendingPoint = p;
        _hoverPickPending = true;
        if (_hoverPickTimer is null)
        {
            _hoverPickTimer = DispatcherQueue.CreateTimer();
            _hoverPickTimer.Interval = TimeSpan.FromMilliseconds(HoverPickIntervalMs);
            _hoverPickTimer.IsRepeating = false;
            _hoverPickTimer.Tick += (_, _) =>
            {
                if (!_hoverPickPending) return;
                _hoverPickPending = false;
                if (!_ready || _mode != DragMode.None) return;   // 期间进入拖动 / 已退出：不抢光标
                _hoverPickTick = Environment.TickCount64;
                ApplyHoverPick(_hoverPendingPoint);
            };
        }
        _hoverPickTimer.Stop();
        _hoverPickTimer.Start();
    }

    private void ApplyHoverPick(Windows.Foundation.Point p)
    {
        var hoverTag = PickAt(p);
        SetCursor(hoverTag is null ? InputSystemCursorShape.Arrow : InputSystemCursorShape.Hand);
    }

    private void SetCursor(InputSystemCursorShape shape)
    {
        ProtectedCursor = InputSystemCursor.Create(shape);
    }

    private static double Snap(double v)
    {
        double n = Math.Round(v / 25d) * 25d;
        return Math.Abs(v - n) <= 6d ? n : v;
    }

    private static bool IsModifierDown(VirtualKey key)
    {
        var s = InputKeyboardSource.GetKeyStateForCurrentThread(key);
        return (s & CoreVirtualKeyStates.Down) != 0;
    }

    // ── 键盘 ────────────────────────────────────────────────────────────────

    /// <summary>
    /// 焦点是否在文本输入控件内（含 NumberBox / 可编辑 ComboBox 的内部 TextBox）。
    /// 必须沿可视树向上查祖先：RootGrid 的 KeyDown 监听用了 handledEventsToo=true，控件自己处理完 Ctrl+Z / Delete
    /// 后事件仍会冒泡到这里；只按焦点元素自身的类型判断，或用过时的无参 GetFocusedElement()，都会误判成非输入态
    /// 从而再跑一次场景撤销 / 删除（A10 实机验证抓到的问题）。
    /// </summary>
    private bool IsTextEntryFocused(out bool isCombo)
    {
        isCombo = false;
        object? raw = null;
        try { raw = FocusManager.GetFocusedElement(RootGrid.XamlRoot); } catch { }
        raw ??= FocusManager.GetFocusedElement();
        if (raw is not DependencyObject obj) return false;

        for (int i = 0; obj is not null && i < 32; i++)
        {
            if (obj is TextBox or NumberBox or PasswordBox or AutoSuggestBox or RichEditBox) return true;
            if (obj is ComboBox combo)
            {
                isCombo = true;
                if (combo.IsEditable) return true;
            }
            try { obj = VisualTreeHelper.GetParent(obj); }
            catch { break; }   // 非视觉 DependencyObject（如 TextElement）不能再沿视觉树向上走
        }
        return false;
    }

    private void Page_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        bool textEntry = IsTextEntryFocused(out bool comboFocused);
        bool shift = IsModifierDown(VirtualKey.Shift);
        bool alt = IsModifierDown(VirtualKey.Menu);
        bool ctrl = IsModifierDown(VirtualKey.Control);

        // 撤销 / 重做：在普通快捷键分流之前单独处理，焦点在按钮 / 复选框 / 不可编辑的下拉框上都生效
        // （例如换完型号焦点还在 ComboBox 上，Ctrl+Z 仍应撤销）。
        // 正在文本输入控件里编辑时（属性面板里的 TextBox / NumberBox 内部输入框等）不抢：
        // 直接返回、不标记 Handled，把 Ctrl+Z / Ctrl+Y / Ctrl+Shift+Z 留给控件默认的文本撤销 / 重做。
        if (ctrl && (e.Key == VirtualKey.Z || e.Key == VirtualKey.Y))
        {
            if (!textEntry)
            {
                if (PortalOverlay.Visibility != Visibility.Visible)
                {
                    if (e.Key == VirtualKey.Y || shift) Redo(); else Undo();
                }
                e.Handled = true;
            }
            return;
        }

        if (textEntry || comboFocused) return;

        if (ctrl)
        {
            if (e.Key == VirtualKey.S) { SaveProject(); e.Handled = true; }
            else if (e.Key == VirtualKey.O) { _ = ImportProjectFromFileAsync(); e.Handled = true; }
            else if (e.Key == VirtualKey.Left) { _camera.YawDeg += 15f; ApplyCamera(); e.Handled = true; }
            else if (e.Key == VirtualKey.Right) { _camera.YawDeg -= 15f; ApplyCamera(); e.Handled = true; }
            else if (e.Key == VirtualKey.Up)
            { _camera.PitchDeg = Math.Clamp(_camera.PitchDeg - 15f, -89f, 89f); ApplyCamera(); e.Handled = true; }
            else if (e.Key == VirtualKey.Down)
            { _camera.PitchDeg = Math.Clamp(_camera.PitchDeg + 15f, -89f, 89f); ApplyCamera(); e.Handled = true; }
            else if (e.Key == VirtualKey.Number0) { FitView(); e.Handled = true; }
            return;
        }

        if (_selectedId is null)
        {
            if (e.Key == VirtualKey.Escape) e.Handled = true;
            return;
        }

        if (e.Key == VirtualKey.Escape) { Select(null); e.Handled = true; return; }
        if (e.Key == VirtualKey.Delete) { DeleteEntity(_selectedId); e.Handled = true; return; }

        if (shift)
        {
            switch (e.Key)
            {
                case VirtualKey.Left: Step(_selectedId, "yaw", -1); e.Handled = true; return;
                case VirtualKey.Right: Step(_selectedId, "yaw", +1); e.Handled = true; return;
                case VirtualKey.Up: Step(_selectedId, "pitch", +1); e.Handled = true; return;
                case VirtualKey.Down: Step(_selectedId, "pitch", -1); e.Handled = true; return;
            }
            return;
        }
        if (alt)
        {
            if (e.Key == VirtualKey.Left) { Step(_selectedId, "roll", -1); e.Handled = true; }
            else if (e.Key == VirtualKey.Right) { Step(_selectedId, "roll", +1); e.Handled = true; }
            return;
        }
        switch (e.Key)
        {
            case VirtualKey.Left: Step(_selectedId, "pos.x", -1); e.Handled = true; break;
            case VirtualKey.Right: Step(_selectedId, "pos.x", +1); e.Handled = true; break;
            case VirtualKey.Up: Step(_selectedId, "pos.y", +1); e.Handled = true; break;
            case VirtualKey.Down: Step(_selectedId, "pos.y", -1); e.Handled = true; break;
            case VirtualKey.PageUp: Step(_selectedId, "pos.z", +1); e.Handled = true; break;
            case VirtualKey.PageDown: Step(_selectedId, "pos.z", -1); e.Handled = true; break;
        }
    }

    /// <summary>
    /// 浮动条 / 键盘的步进。位姿现在按实体类型分流：
    /// XY 移动的是装配体的根零件（散件移自己），高度改接杆插入深度，角度改光学件朝向。
    /// <paramref name="coalesceKey"/> 非空（浮动条按住连发）时同一步不断替换栈顶；键盘单次步进为空，每次按键记一步。
    /// </summary>
    private void Step(string id, string key, double sign, bool fine = false, string? coalesceKey = null)
    {
        MarkDirty();
        double d = sign * (fine ? 0.1d : 1d);
        var el = _scene.FindById(id);
        var part = _scene.FindPart(id);
        bool changed = false;

        switch (key)
        {
            case "pos.x":
            case "pos.y":
                changed = MoveEntityXY(id, key == "pos.x" ? d : 0d, key == "pos.y" ? d : 0d);
                break;

            case "pos.z":
            {
                string? postId = part?.Kind == PartKind.Post ? part.Id : PostOfOptic(el);
                if (postId is not null && _resolved is not null)
                {
                    if (AssemblyResolver.IsPostLocked(_scene, postId))
                    {
                        _statusExtra = "接杆支架的锁紧螺丝拧着：先松开再调高度";
                    }
                    else if (part?.Kind == PartKind.Post)
                    {
                        // 直接调接杆：同轴的同伴一起走
                        double beforeSlide = part.Params.Contains("slide")
                            ? part.GetDouble("slide")
                            : (_resolved.Part(postId)?.Slide ?? 0d);
                        double afterSlide = CoaxialAxis.StepPostSlide(_scene, _resolved, postId, d);
                        changed = Math.Abs(afterSlide - beforeSlide) > 1e-9;
                    }
                    else if (el is not null && _resolved.Optic(el.Id)?.Traced == true)
                    {
                        // 调已装到接杆上的光学件高度：同轴联动
                        double beforeZ = _resolved.Optic(el.Id)!.Pos.Z;
                        double afterZ = CoaxialAxis.StepHeight(_scene, _resolved, el.Id, d);
                        changed = Math.Abs(afterZ - beforeZ) > 1e-9;
                    }
                }
                break;
            }

            case "yaw":
                // 编了同轴组的：方位角步进 = 整组绕竖直轴转（受接杆支架锁紧约束）
                if (_resolved is not null && CoaxialGroup.GroupIdOf(_scene, id) is not null)
                {
                    if (!CoaxialGroup.Rotate(_scene, _resolved, id, d, out var rotReason))
                        _statusExtra = rotReason ?? "整组转不动";
                    else
                        changed = true;
                    break;
                }
                if (el is not null) { el.Yaw += d; changed = true; }
                else if (part?.Kind == PartKind.Mount) { part.Params.Set("yaw", part.GetDouble("yaw", 0d) + d); changed = true; }
                break;
            case "pitch":
                if (el is not null) { el.Pitch += d; changed = true; }
                break;
            case "roll":
                if (el is not null) { el.Roll += d; changed = true; }
                break;
        }

        RealignFixedClamps();
        Refresh(false);
        if (changed)
        {
            // B17：按住连发期间只累积终态、不逐帧做全量快照；松手时由 HoldChanged 统一压入一步（与 A8 对齐）。
            if (coalesceKey is not null) _hudGestureChanged = true;
            else CommitChange();
        }
    }

    /// <summary>平移一个实体：装配体上的零件 / 光学件移动的是装配体根零件，散件移动自己。</summary>
    private bool MoveEntityXY(string id, double dx, double dy)
    {
        var (targetId, isPart) = DragTargetFor(id);
        if (isPart)
        {
            if (_scene.FindPart(targetId) is not { } part) return false;
            // 同轴组：只能沿光轴（笼杆）方向滑 → 位移投影到轴方向
            if (_resolved is not null && CoaxialGroup.GroupIdOf(_scene, targetId) is not null)
                (dx, dy) = CoaxialGroup.AlongAxis(_scene, _resolved, targetId, dx, dy);
            double ox = part.Pos.X, oy = part.Pos.Y;
            part.Pos = new Vector3(
                (float)Math.Clamp(part.Pos.X + dx, -TableHalfX, TableHalfX),
                (float)Math.Clamp(part.Pos.Y + dy, -TableHalfY, TableHalfY),
                0f);
            bool moved = part.Pos.X != (float)ox || part.Pos.Y != (float)oy;
            // 同轴组：主根实际挪了多少，组内其它装配体根跟着挪多少
            ShiftCoaxialGroupPeers(targetId, part.Pos.X - ox, part.Pos.Y - oy);
            return moved;
        }
        else if (_scene.FindById(targetId) is { } el)
        {
            double ox = el.Pos.X, oy = el.Pos.Y;
            el.Pos = new Vector3(
                (float)Math.Clamp(el.Pos.X + dx, -TableHalfX, TableHalfX),
                (float)Math.Clamp(el.Pos.Y + dy, -TableHalfY, TableHalfY),
                el.Pos.Z);
            return el.Pos.X != (float)ox || el.Pos.Y != (float)oy;
        }
        return false;
    }

    /// <summary>同轴组：主根挪了 (dx, dy) 之后，组内其它装配体根也按同一位移平移（钳在板内）。</summary>
    private void ShiftCoaxialGroupPeers(string rootId, double dx, double dy)
    {
        if (dx == 0 && dy == 0) return;
        if (!CoaxialGroup.IsLinked(_scene, rootId)) return;   // 联动是可选项：默认关 → 只动当前这一条
        if (CoaxialGroup.GroupIdOf(_scene, rootId) is not { } gid) return;
        foreach (var rid in CoaxialGroup.RootsInGroup(_scene, gid))
        {
            if (rid == rootId) continue;
            if (_scene.FindPart(rid) is not { } rp) continue;
            rp.Pos = new Vector3(
                (float)Math.Clamp(rp.Pos.X + dx, -TableHalfX, TableHalfX),
                (float)Math.Clamp(rp.Pos.Y + dy, -TableHalfY, TableHalfY),
                0f);
        }
    }

    /// <summary>拖动 / 步进时真正移动的对象：装配体里的零件或已装光学件 → 根零件；散件 → 自己。</summary>
    private (string Id, bool IsPart) DragTargetFor(string pickedId)
    {
        if (_scene.FindPart(pickedId) is { } part)
            return (AssemblyResolver.RootOf(_scene, part.Id), true);

        var el = _scene.FindById(pickedId);
        if (el?.MountPartId is not null)
            return (AssemblyResolver.RootOf(_scene, el.MountPartId), true);

        return (pickedId, false);
    }

    /// <summary>光学件所在装配体里的接杆 id（没装到接杆上时返回 null）。</summary>
    private string? PostOfOptic(OpticalElement? el)
    {
        if (el?.MountPartId is null) return null;
        var mount = _scene.FindPart(el.MountPartId);
        var post = mount?.ParentId is null ? null : _scene.FindPart(mount.ParentId);
        return post?.Kind == PartKind.Post ? post.Id : null;
    }

    // ── 存档 / 读档 / 清空 ──────────────────────────────────────────────────

    private static void InitPicker(object picker)
    {
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(App.RootWindow!);
        WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);
    }

    private void SaveButton_Click(object sender, RoutedEventArgs e) => SaveProject();

    private void LoadButton_Click(object sender, RoutedEventArgs e) => _ = ImportProjectFromFileAsync();


    private async void ClearButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new ContentDialog
        {
            Title = "清空",
            Content = "清空所有光学件与零件？",
            PrimaryButtonText = "确定",
            CloseButtonText = "取消",
            RequestedTheme = App.CurrentApp.DialogTheme,   // B7b：对话框跟随应用主题
            XamlRoot = RootGrid.XamlRoot,
        };
        var result = await dialog.ShowAsync();
        if (result != ContentDialogResult.Primary) return;
        AbortTransientInteractions();   // 清空后旧的零件实例不在场景里：先停掉抓住旧实例的螺丝动画 / 连续微调
        bool hadAny = _scene.Elements.Count > 0 || _scene.Parts.Count > 0;
        _scene.Elements.Clear();
        _scene.Parts.Clear();
        _selectedId = null;
        _attachCandidateId = null;
        _currentPresetId = null;
        MarkDirty();
        Refresh(true);
        _statusExtra = "已清空";
        UpdateStatus();
        if (hadAny) CommitChange();   // 清空是可撤销的一步（本来就没有东西时不记空步）
    }
}
