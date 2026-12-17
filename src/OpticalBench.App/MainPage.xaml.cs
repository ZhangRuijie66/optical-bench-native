using System.Numerics;
using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using OpticalBench.App.Controls;
using OpticalBench.Core.Assembly;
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
/// </summary>
public sealed partial class MainPage : Page
{
    private Scene _scene = new();
    private Renderer _renderer = null!;
    private RendererHost? _host;
    private CameraState _camera = new();
    private RenderScene? _renderScene;
    private TraceResult? _trace;
    private string? _selectedId;
    private string? _currentPresetId;
    private double _traceMs;
    private string _statusExtra = "";
    private bool _ready;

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
    private enum DragMode { None, Element, Orbit, Pan }
    private DragMode _mode;
    private string? _dragId;
    private Windows.Foundation.Point _pressPoint;
    private Vector3 _startPos;
    private Vector3? _planeStart;
    private string? _lockAxis;
    private bool _pressMoved;
    private bool _pressWasEmpty;
    private Windows.Foundation.Point _orbitLast;

    private readonly Dictionary<string, FloatingElementControl> _huds = new(StringComparer.Ordinal);

    public MainPage()
    {
        InitializeComponent();

        _renderer = new Renderer();
        _host = new RendererHost(_renderer, Viewport);
        _host.RenderFailed += (_, msg) => StatusTip.Text = msg;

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
        RootGrid.Loaded += (_, _) =>
        {
            _ready = true;
            ApplyTheme();
            LoadPreset(PresetLibrary.All.Count > 0 ? PresetLibrary.All[0].Id : string.Empty);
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

    private void BuildLibrary()
    {
        var entries = ElementLibrary.All;
        const int cols = 2;
        int rows = (entries.Count + cols - 1) / cols;
        for (int c = 0; c < cols; c++)
            LibraryGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        for (int r = 0; r < rows; r++)
            LibraryGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength((double)App.Current.Resources["ObHeightControl"]) });

        for (int i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            var b = new Button
            {
                Content = entry.Label,
                Height = (double)App.Current.Resources["ObHeightControl"],
                Margin = new Thickness((double)App.Current.Resources["ObSpacingXXS"]),
                FontSize = (double)App.Current.Resources["ObFontSizeBase200"],
                Padding = new Thickness((double)App.Current.Resources["ObSpacingXS"]),
            };
            AutomationProperties.SetName(b, entry.Label);
            b.Click += (_, _) => AddElement(entry.Key);
            Grid.SetColumn(b, i % cols);
            Grid.SetRow(b, i / cols);
            LibraryGrid.Children.Add(b);
        }
    }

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
        // 列宽变化后 SwapChainPanel 会触发 SizeChanged；这里额外请求一次渲染确保不留白。
        _host?.Invalidate();
        UpdateHudPositions();
    }

    private void Toggle_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox box) return;
        bool on = box.IsChecked == true;
        switch (box.Name)
        {
            case "ToggleInc":
                _showInc = on;
                break;
            case "ToggleEm":
                _showEm = on;
                break;
            case "ToggleBeams":
                _showBeams = on;
                break;
            case "ToggleRays":
                _showRays = on;
                break;
            case "ToggleHud":
                _showHud = on;
                if (!on) ClearHuds();
                break;
            case "ToggleSnap":
                _snap = on;
                break;
            case "ToggleInset":
                _showInset = on;
                InsetCard.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
                break;
        }
        if (_ready) Refresh(false);
    }

    /// <summary>
    /// 顶栏三个文字按钮统一用 TBrush 取当前主题资源，避免 ThemeResource 在
    /// RequestedTheme 运行时切换后仍解析到旧主题色（深色下正文会变得不可读）。
    /// </summary>
    private void ApplyToolButtons()
    {
        SaveButton.Foreground = TBrush("ObNeutralForeground1");
        LoadButton.Foreground = TBrush("ObNeutralForeground1");
        // 「清空」保持危险色语义：品牌红在深色为 #E86D60、浅色为 #94070A，均满足正文对比度。
        ClearButton.Foreground = TBrush("ObBrandForeground1");
        SaveButton.Background = TBrush("ObNeutralBackground1");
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
        if (_ready) Refresh(true);
    }

    // ── 场景操作 ────────────────────────────────────────────────────────────

    private void LoadPreset(string id)
    {
        if (string.IsNullOrEmpty(id)) return;
        try
        {
            _scene = PresetLibrary.Load(id);
            AlignAfterPresetOrLegacyLoad();
            _currentPresetId = id;
            _selectedId = null;
            ResetCamera();
            Refresh(true);
            _statusExtra = $"已载入预设（{_scene.Elements.Count} 个元件）";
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
        // 以场景包围盒中心为轨道中心，并据包围球计算初始距离（不再停在台面原点）。
        var scene = SceneGeometry.Build(_scene, new GeometryOptions
        {
            IsDark = App.CurrentApp.IsDark,
            ShowBeams = false,
            ShowIncidentRays = _showInc,
            ShowEmissionRays = _showEm,
        });
        var (center, radius) = SceneBounds(scene);
        _camera.Target = center;
        _camera.Distance = FitDistance(radius);
        _host?.SetScene(scene, _camera);
    }

    /// <summary>元件 + 结构件（网格，排除光束）的包围盒中心与包围球半径。</summary>
    private static (Vector3 Center, float Radius) SceneBounds(RenderScene scene)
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
        if (float.IsPositiveInfinity(minX)) return (Vector3.Zero, 600f);
        var center = new Vector3((minX + maxX) / 2f, (minY + maxY) / 2f, (minZ + maxZ) / 2f);
        float radius = 0f;
        foreach (float x in new[] { minX, maxX })
            foreach (float y in new[] { minY, maxY })
                foreach (float z in new[] { minZ, maxZ })
                    radius = MathF.Max(radius, (new Vector3(x, y, z) - center).Length());
        return (center, MathF.Max(radius, 100f));
    }

    private float FitDistance(float radius)
    {
        float fov = Math.Clamp(_camera.FovDeg, 1f, 170f) * (MathF.PI / 180f);
        return (float)Math.Clamp(radius / MathF.Max(0.1f, MathF.Sin(fov / 2f)) * 1.1f, 200d, 12000d);
    }

    /// <summary>把相机同步到渲染宿主并刷新浮动条投影。</summary>
    private void ApplyCamera()
    {
        _host?.Camera = _camera;
        UpdateHudPositions();
    }

    /// <summary>适应窗口：按包围球重设轨道中心和距离。</summary>
    private void FitView()
    {
        if (_renderScene is null) return;
        var (center, radius) = SceneBounds(_renderScene);
        _camera.Target = center;
        _camera.Distance = FitDistance(radius);
        ApplyCamera();
    }

    /// <summary>视口右上角视角按钮：等轴测 / 俯视 / 正视 / 侧视 / 适应窗口。</summary>
    private void ViewPreset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button b) return;
        switch (b.Tag as string)
        {
            case "iso":
                _camera.YawDeg = -35f; _camera.PitchDeg = 28f; break;
            case "top":
                _camera.YawDeg = 0f; _camera.PitchDeg = 89f; break;
            case "front":
                _camera.YawDeg = 0f; _camera.PitchDeg = 0f; break;
            case "side":
                _camera.YawDeg = 90f; _camera.PitchDeg = 0f; break;
            case "fit":
                FitView(); return;
            default: return;
        }
        FitView();
    }

    private void Viewport_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        // 双击空白 = 适应窗口；双击元件仍保留选中语义，不打断拖拽。
        if (PickAt(e.GetPosition(Viewport)) is null) FitView();
        e.Handled = true;
    }

    private void AddElement(string key)
    {
        try
        {
            var el = ElementLibrary.Create(key, _scene);
            // 新元件默认对齐现有光轴高度（网站 setElementHeight(el, axisZ)）：取现有元件高度的中位数，
            // 超出自身接杆可调范围时由 SetElementHeight 自动钳制。
            var zs = _scene.Elements.Select(e => (double)e.Pos.Z).Where(double.IsFinite).OrderBy(z => z).ToArray();
            double axisZ = zs.Length > 0 ? zs[zs.Length / 2] : 100d;
            HeightAssembly.SetElementHeight(el, axisZ);
            _scene.Add(el);
            _selectedId = el.Id;
            Refresh(true);
            RecenterCamera();
            _statusExtra = $"已添加 {el.Name}";
            UpdateStatus();
        }
        catch (Exception ex)
        {
            _statusExtra = $"添加失败：{ex.Message}";
            UpdateStatus();
        }
    }

    private void DeleteElement(string id)
    {
        if (!_scene.Remove(id)) return;
        if (_selectedId == id) _selectedId = null;
        Refresh(true);
        RecenterCamera();
        _statusExtra = "已删除元件";
        UpdateStatus();
    }

    /// <summary>增删元件后重新以场景包围盒中心为轨道中心（保留当前角度与距离）。</summary>
    private void RecenterCamera()
    {
        if (_renderScene is null) return;
        _camera.Target = SceneBounds(_renderScene).Center;
        ApplyCamera();
    }

    private void ToggleVisibility(string id)
    {
        var el = _scene.FindById(id);
        if (el is null) return;
        el.Visible = !el.Visible;
        if (!el.Visible && _selectedId == id) _selectedId = null;
        Refresh(true);
        _statusExtra = el.Visible ? "已显示元件" : "已隐藏元件";
        UpdateStatus();
    }

    private void Select(string? id)
    {
        if (_selectedId == id) return;
        _selectedId = id;
        if (_forkPopId is not null && _forkPopId != id) HideForkPop();
        Refresh(false);
        RebuildElementList();
        RebuildProps();
        RebuildImaging();
    }

    // ── 刷新管线 ────────────────────────────────────────────────────────────

    private void Refresh(bool full)
    {
        if (!_ready) return;
        try
        {
            // 物理高度装配先行：SceneGeometry.Build 也会调 ComputeStack 并改写 el.Pos.Z，
            // 但追迹在它之前 → 这里先同步一遍，保证 RayTracer 与几何层用同一高度。
            foreach (var el in _scene.Elements) HeightAssembly.ComputeStack(el);

            var sw = System.Diagnostics.Stopwatch.StartNew();
            var options = new TraceOptions
            {
                MaxSegments = 48,
                Patterns = PatternBinder.Build(_scene),
            };
            _trace = RayTracer.Trace(_scene, options);
            _traceMs = sw.Elapsed.TotalMilliseconds;

            var hits = new Dictionary<string, GeometryHitSides>(StringComparer.Ordinal);
            foreach (var kv in _trace.ElemHits)
                hits[kv.Key] = new GeometryHitSides(kv.Value.Plus, kv.Value.Minus);

            _renderScene = SceneGeometry.Build(_scene, new GeometryOptions
            {
                SelectedId = _selectedId,
                IsDark = App.CurrentApp.IsDark,
                ShowIncidentRays = _showInc,
                ShowEmissionRays = _showEm,
                ShowBeams = _showBeams,
                Beams = _trace.Beams,
                HitSides = hits,
            });
            // 光束默认开、光线默认关；只有「光线」开关打开时才叠加光线段。
            if (_showRays) SceneGeometry.AppendRays(_renderScene, _trace.Rays);
            _host?.SetScene(_renderScene, _camera);

            if (full)
            {
                RebuildElementList();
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
        StatusText.Text = $"显示：{mode} · {rays} 条光线 · {seg} 段 · 追迹 {_traceMs:0.0}ms";
        StatusTip.Text = $"{_scene.Elements.Count} 个元件{(string.IsNullOrEmpty(_statusExtra) ? "" : " · " + _statusExtra)}";
    }

    // ── 视口指针交互 ────────────────────────────────────────────────────────

    private void Viewport_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (!_ready) return;
        var p = e.GetCurrentPoint(Viewport);
        _pressPoint = p.Position;
        _orbitLast = p.Position;
        _pressMoved = false;
        _pressWasEmpty = false;
        _lockAxis = null;
        Viewport.CapturePointer(e.Pointer);

        if (p.Properties.IsRightButtonPressed)
        {
            _mode = DragMode.Pan;
            SetCursor(InputSystemCursorShape.SizeAll);
            e.Handled = true;
            return;
        }
        if (p.Properties.IsMiddleButtonPressed)
        {
            _mode = DragMode.Pan;
            SetCursor(InputSystemCursorShape.SizeAll);
            e.Handled = true;
            return;
        }
        if (!p.Properties.IsLeftButtonPressed) return;

        var hit = PickAt(p.Position);
        var (hitId, role) = SplitPickTag(hit);
        var el = hitId is null ? null : _scene.FindById(hitId);
        if (el is not null && role == "#screw")
        {
            // 点螺丝：卸下（旋转上升淡出）。不进入拖拽态。
            _mode = DragMode.None;
            HideForkPop();
            Select(el.Id);
            BeginForkUnload(el);
            Viewport.ReleasePointerCapture(e.Pointer);
            e.Handled = true;
            return;
        }
        if (el is not null && role == "#clamp")
        {
            // 点压块：在压块旁弹出「固定」按钮。不进入拖拽态。
            _mode = DragMode.None;
            Select(el.Id);
            ShowForkPop(el);
            Viewport.ReleasePointerCapture(e.Pointer);
            e.Handled = true;
            return;
        }
        HideForkPop();
        if (el is not null)
        {
            // 网站 pointerdown 即选中：视口里单击（或起拖）元件就选中它，属性面板与浮动条同步展开。
            Select(el.Id);
            _mode = DragMode.Element;
            _dragId = el.Id;
            _startPos = el.Pos;
            _planeStart = CameraMath.ScreenToPlane(_camera, (float)p.Position.X, (float)p.Position.Y,
                (float)Viewport.ActualWidth, (float)Viewport.ActualHeight, el.Pos.Z);
            SetCursor(InputSystemCursorShape.SizeAll);
        }
        else
        {
            _mode = DragMode.Orbit;
            _pressWasEmpty = true;
            SetCursor(InputSystemCursorShape.SizeAll);
        }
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
            case DragMode.Element when _dragId is not null:
            {
                var el = _scene.FindById(_dragId);
                if (el is null || _planeStart is null) break;
                var hit = CameraMath.ScreenToPlane(_camera, (float)p.X, (float)p.Y,
                    (float)Viewport.ActualWidth, (float)Viewport.ActualHeight, _startPos.Z);
                if (hit is null) break;
                var raw = hit.Value - _planeStart.Value;
                bool shift = IsModifierDown(VirtualKey.Shift);
                if (!shift) _lockAxis = null;
                else if (_lockAxis is null && (Math.Abs(raw.X) > 1 || Math.Abs(raw.Y) > 1))
                    _lockAxis = Math.Abs(raw.X) >= Math.Abs(raw.Y) ? "x" : "y";

                double nx = _lockAxis == "y" ? _startPos.X : _startPos.X + raw.X;
                double ny = _lockAxis == "x" ? _startPos.Y : _startPos.Y + raw.Y;
                if (_snap) { nx = Snap(nx); ny = Snap(ny); }
                nx = Math.Clamp(Math.Round(nx, 2), -600d, 600d);
                ny = Math.Clamp(Math.Round(ny, 2), -400d, 400d);
                el.Pos = new Vector3((float)nx, (float)ny, _startPos.Z);
                RealignForkIfFixed(el); // 已固定的压块随之重新对齐到最近孔位
                Refresh(false); // 轻量刷新：位姿 + 重追迹 + 重画
                break;
            }
            case DragMode.Orbit:
            {
                float ox = (float)(p.X - _orbitLast.X);
                float oy = (float)(p.Y - _orbitLast.Y);
                _orbitLast = p;
                // 抓着场景转：向右拖场景跟向右、向下拖场景跟向下翻（相机升高）。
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
                var hoverTag = PickAt(p);
                var (_, hoverRole) = SplitPickTag(hoverTag);
                SetCursor(hoverTag is null ? InputSystemCursorShape.Arrow : InputSystemCursorShape.Hand);
                if (hoverRole is not null) UpdateForkPopPosition();
                break;
            }
        }
    }

    private void Viewport_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_mode == DragMode.None) return;
        var p = e.GetCurrentPoint(Viewport).Position;
        if (_mode == DragMode.Element && _pressMoved)
        {
            Refresh(true); // 拖拽结束补一次全量重建
            _statusExtra = "已移动元件";
            UpdateStatus();
        }
        else if (_pressWasEmpty && !_pressMoved)
        {
            Select(null); // 点空白取消选中
        }
        _mode = DragMode.None;
        _dragId = null;
        _pressWasEmpty = false;
        SetCursor(InputSystemCursorShape.Arrow);
        Viewport.ReleasePointerCapture(e.Pointer);
        e.Handled = true;
    }

    private void Viewport_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        int delta = e.GetCurrentPoint(Viewport).Properties.MouseWheelDelta;
        var pos = e.GetCurrentPoint(Viewport).Position;
        float w = (float)Viewport.ActualWidth, h = (float)Viewport.ActualHeight;
        // 以光标下的世界点为锚：改距离前后各取一次平面交点，补偿 Target 使该点不动。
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

    private void SetCursor(InputSystemCursorShape shape)
    {
        // ProtectedCursor 是 UIElement 的保护成员，只能在 Page 自身上设置（对子树生效）。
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

    private void Page_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        var focused = FocusManager.GetFocusedElement() as FrameworkElement;
        if (focused is TextBox or ComboBox or NumberBox or PasswordBox or AutoSuggestBox) return;

        bool shift = IsModifierDown(VirtualKey.Shift);
        bool alt = IsModifierDown(VirtualKey.Menu);
        bool ctrl = IsModifierDown(VirtualKey.Control);

        if (ctrl)
        {
            if (e.Key == VirtualKey.S) { Save(); e.Handled = true; }
            else if (e.Key == VirtualKey.O) { Load(); e.Handled = true; }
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
            if (e.Key == VirtualKey.Escape) { e.Handled = true; }
            return;
        }

        if (e.Key == VirtualKey.Escape) { Select(null); e.Handled = true; return; }
        if (e.Key == VirtualKey.Delete) { DeleteElement(_selectedId); e.Handled = true; return; }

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

    /// <summary>浮动条的六自由度步进；key 与 FloatingElementControl.DOFS 一致。</summary>
    private void Step(string id, string key, double sign, bool fine = false)
    {
        var el = _scene.FindById(id);
        if (el is null) return;
        double d = sign * (fine ? 0.1d : 1d);
        switch (key)
        {
            case "pos.x": el.Pos = new Vector3((float)Math.Clamp(el.Pos.X + d, -600d, 600d), el.Pos.Y, el.Pos.Z); break;
            case "pos.y": el.Pos = new Vector3(el.Pos.X, (float)Math.Clamp(el.Pos.Y + d, -400d, 400d), el.Pos.Z); break;
            // 高度步进 = 滑动接杆（HeightAssembly.StepHeight）：改 postSlide，钳制在支架的可调范围；
            // mount == "none"（无堆栈）时该方法退化为直接改 pos.z 并钳制到 [TableZ0, TableZ1]。
            case "pos.z": HeightAssembly.StepHeight(el, d); break;
            case "yaw": el.Yaw += d; break;
            case "pitch": el.Pitch += d; break;
            case "roll": el.Roll += d; break;
        }
        // 已固定的压块跟着 XY 重新对齐最近孔位（网站 syncForkToBase）。
        if (key == "pos.x" || key == "pos.y") RealignForkIfFixed(el);
        Refresh(false);
    }

    // ── 存档 / 读档 / 清空 ──────────────────────────────────────────────────

    private static void InitPicker(object picker)
    {
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(App.RootWindow!);
        // WinUI 3 必须用 WinRT.Interop 帮助类；手写 ComImport 接口在 CsWinRT 下无法从
        // FileSavePicker / FileOpenPicker 的运行时对象转换（会抛 Invalid cast）。
        WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);
    }

    private async void Save()
    {
        try
        {
            var picker = new FileSavePicker();
            InitPicker(picker);
            picker.SuggestedStartLocation = PickerLocationId.DocumentsLibrary;
            picker.FileTypeChoices.Add("JSON", new List<string> { ".json" });
            picker.SuggestedFileName = "光路方案.json";
            var file = await picker.PickSaveFileAsync();
            if (file is null) return;
            await FileIO.WriteTextAsync(file, SceneJson.Save(_scene));
            _statusExtra = "已导出方案 JSON";
            UpdateStatus();
        }
        catch (Exception ex)
        {
            _statusExtra = $"存档失败：{ex.Message}";
            UpdateStatus();
        }
    }

    private async void Load()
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
            _scene = SceneJson.Load(json);
            AlignAfterArchiveLoad(JsonEveryElementHasPostSlide(json));
            _selectedId = null;
            _currentPresetId = null;
            ResetCamera();
            Refresh(true);
            _statusExtra = $"已载入 {_scene.Elements.Count} 个元件";
            UpdateStatus();
        }
        catch (Exception ex)
        {
            _statusExtra = $"读档失败：{ex.Message}";
            UpdateStatus();
        }
    }

    private void SaveButton_Click(object sender, RoutedEventArgs e) => Save();

    private void LoadButton_Click(object sender, RoutedEventArgs e) => Load();

    private async void ClearButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new ContentDialog
        {
            Title = "清空",
            Content = "清空所有元件？",
            PrimaryButtonText = "确定",
            CloseButtonText = "取消",
            XamlRoot = RootGrid.XamlRoot,
        };
        var result = await dialog.ShowAsync();
        if (result != ContentDialogResult.Primary) return;
        _scene.Elements.Clear();
        _selectedId = null;
        _currentPresetId = null;
        Refresh(true);
        _statusExtra = "已清空所有元件";
        UpdateStatus();
    }
}
