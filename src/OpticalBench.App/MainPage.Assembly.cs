using System.Numerics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using OpticalBench.Core.Assembly;
using OpticalBench.Core.Model;
using OpticalBench.Render;

namespace OpticalBench.App;

/// <summary>
/// 高度装配 / 压块与螺丝交互 / 波长→颜色跟随（界面侧的胶水层）。
/// <para>
/// Core 的 <see cref="HeightAssembly"/> / <see cref="ForkClamp"/> / <see cref="ColorFollow"/> 只算状态与几何数据；
/// 这里负责：把属性面板与键盘/浮动条的步进接到这些 API 上，驱动约 60 fps 的压块动画定时器，
/// 以及「固定」按钮浮层的显示/定位。
/// </para>
/// </summary>
public sealed partial class MainPage
{
    // ── 高度装配 ────────────────────────────────────────────────────────────

    /// <summary>
    /// 预设载入后的光轴对齐：取预设第一个元件的请求高度，用 <see cref="HeightAssembly.AlignAxis"/> 对齐共同光轴
    /// （网站 loadPreset → alignHeights(els, reqZ, true)）。
    /// </summary>
    private void AlignAfterPresetOrLegacyLoad()
    {
        if (_scene.Elements.Count == 0) return;
        double requestedZ = _scene.Elements[0].Pos.Z;
        HeightAssembly.AlignAxis(_scene, requestedZ);
    }

    /// <summary>
    /// 读档后的光轴对齐（按存档形态分流）：
    /// 新存档（每个元件都带 postSlide）→ 逐元素 <see cref="HeightAssembly.ResyncHeight"/>（保持各自插入深度）；
    /// 旧存档（缺 postSlide）→ 取读到的原高度作请求值，<see cref="HeightAssembly.AlignAxis"/> 对齐共同光轴后反推插入深度。
    /// <para>
    /// 新/旧判定的主依据是原始 JSON 里 elements 是否每项都有数值型 postSlide（网站口径）；
    /// 同时交叉验证 el.Params.Contains("postSlide")（Core 的 SceneJson.Load 现已读回该字段）。
    /// 二者任一成立走「新存档」分支。ResyncHeight 在缺 postSlide 时会由 pos.z 反推 slide（ComputeStack），
    /// 与存档里的插入深度等价。
    /// </para>
    /// </summary>
    private void AlignAfterArchiveLoad(bool everyElementHasPostSlide)
    {
        if (_scene.Elements.Count == 0) return;
        bool everyHasSlide = everyElementHasPostSlide;
        if (!everyHasSlide)
        {
            // 交叉验证：核心层已把 postSlide 放进 Params（将来 Core 修好时）也认。
            everyHasSlide = true;
            foreach (var el in _scene.Elements)
                if (!el.Params.Contains("postSlide")) { everyHasSlide = false; break; }
        }
        if (everyHasSlide)
        {
            foreach (var el in _scene.Elements) HeightAssembly.ResyncHeight(el);
        }
        else
        {
            double requestedZ = _scene.Elements[0].Pos.Z;
            HeightAssembly.AlignAxis(_scene, requestedZ);
        }
    }

    /// <summary>原始存档 JSON 的 elements 是否每一项都带数值型 postSlide（网站「新存档」判据）。</summary>
    private static bool JsonEveryElementHasPostSlide(string json)
    {
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("elements", out var arr) ||
                arr.ValueKind != System.Text.Json.JsonValueKind.Array) return false;
            int n = 0;
            foreach (var item in arr.EnumerateArray())
            {
                n++;
                if (item.ValueKind != System.Text.Json.JsonValueKind.Object) return false;
                if (!item.TryGetProperty("postSlide", out var v) ||
                    v.ValueKind != System.Text.Json.JsonValueKind.Number) return false;
            }
            return n > 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>属性面板的「高度」输入框：走 <see cref="HeightAssembly.SetElementHeight"/>（改滑动量），显示可调范围。</summary>
    private void AddHeightRow(OpticalElement el)
    {
        var row = FieldRow("高度");
        var range = HeightAssembly.HeightRange(el);
        double lo = range?.Min ?? HeightAssembly.TableZ0;
        double hi = range?.Max ?? HeightAssembly.TableZ1;

        var box = new NumberBox
        {
            Value = el.Pos.Z,
            SmallChange = 1,
            LargeChange = 0.1,
            Height = (double)App.Current.Resources["ObHeightControl"],
        };
        // mount == "none" 的元件没有装配堆栈：可调范围就是台面 [TableZ0, TableZ1]。
        box.Minimum = lo;
        box.Maximum = hi;
        bool guard = false;
        box.ValueChanged += (_, e) =>
        {
            if (guard) return;
            double actual = HeightAssembly.SetElementHeight(el, e.NewValue);
            // 被 slide 范围钳制后回填实际高度（触发一次重画）。
            if (Math.Abs(actual - e.NewValue) > 1e-6)
            {
                guard = true;
                box.Value = actual;
                guard = false;
            }
            Refresh(false);
        };
        row.Children.Add(box);
        row.Children.Add(new TextBlock
        {
            Text = "mm",
            FontSize = (double)App.Current.Resources["ObFontSizeBase200"],
            Foreground = TBrush("ObNeutralForeground3"),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness((double)App.Current.Resources["ObSpacingXS"], 0, 0, 0),
        });
        PropsHost.Children.Add(row);

        // 可调范围提示（slideMin..slideMax 换算到元件高度；无装配堆栈时不显示）。
        if (range is not null)
        {
            PropsHost.Children.Add(new TextBlock
            {
                Text = $"可调 {lo:0.0}–{hi:0.0} mm（接杆在支架内滑动）",
                FontSize = (double)App.Current.Resources["ObFontSizeBase100"],
                Foreground = TBrush("ObNeutralForeground3"),
                Margin = new Thickness((double)App.Current.Resources["ObPropLabelWidth"], 0, 0,
                    (double)App.Current.Resources["ObSpacingXS"]),
            });
        }
    }

    /// <summary>已固定（螺丝在孔里）时，XY 移动/步进之后把压块重新对齐到最近孔位（网站 syncForkToBase）。</summary>
    private static void RealignForkIfFixed(OpticalElement el)
    {
        if (ForkClamp.ReadState(el).Fixed) ForkClamp.Realign(el);
    }

    /// <summary>属性面板改了某个参数后：波长→颜色跟随；结构件/尺寸变化→ResyncHeight；随后重画。</summary>
    private void AfterSpecChange(OpticalElement el, string key)
    {
        if (key is "wavelength" or "emWL") ColorFollow.Apply(el);
        HeightAssembly.ResyncHeight(el);
        Refresh(false);
        if (key is "wavelength" or "emWL")
        {
            RebuildElementList();
            if (_huds.TryGetValue(el.Id, out var hud)) hud.SetDot(DotBrush(el));
            if (_colorBox is not null)
            {
                string hex = el.GetString("color", string.Empty);
                if (!string.Equals(_colorBox.Text, hex, StringComparison.Ordinal)) _colorBox.Text = hex;
            }
        }
        if (key is "holder" or "post" or "stage" or "mount" or "tube")
        {
            // 结构件变了 → 可调范围/高度都会变，属性面板要重建（含高度输入框的最小/最大值）。
            SchedulePropsRebuild();
        }
    }

    private bool _propsRebuildQueued;

    /// <summary>在下一个 UI 回合重建属性面板，避免在控件自身的事件回调里直接把它清掉。</summary>
    private void SchedulePropsRebuild()
    {
        if (_propsRebuildQueued) return;
        _propsRebuildQueued = true;
        DispatcherQueue.TryEnqueue(() =>
        {
            _propsRebuildQueued = false;
            RebuildProps();
            UpdateHudValues();
        });
    }

    // ── 压块 / 螺丝交互 ──────────────────────────────────────────────────────

    private string? _forkPopId;
    private TextBox? _colorBox;

    /// <summary>把拾取到的 Tag 切成（元件 id, 结构件角色）。角色为 "#screw" / "#clamp"（几何层约定）。</summary>
    private static (string? Id, string? Role) SplitPickTag(string? tag)
    {
        if (string.IsNullOrEmpty(tag)) return (null, null);
        int i = tag.IndexOf('#');
        if (i < 0) return (tag, null);
        return (tag[..i], tag[i..]);
    }

    /// <summary>点螺丝 → 开始卸下动画（旋转上升淡出）。</summary>
    private void BeginForkUnload(OpticalElement el)
    {
        ForkClamp.BeginUnload(el);
        StartForkLoop(el);
    }

    /// <summary>点「固定」→ 压块转到最近孔位 + 螺丝拧入。</summary>
    private void BeginForkFix(OpticalElement el)
    {
        ForkClamp.BeginFix(el);
        StartForkLoop(el);
    }

    // ── 压块动画循环（DispatcherTimer，约 60 fps） ─────────────────────────

    private DispatcherTimer? _forkTimer;
    private readonly List<OpticalElement> _forkActive = new();
    private readonly System.Diagnostics.Stopwatch _forkClock = new();

    private void StartForkLoop(OpticalElement el)
    {
        if (!ForkClamp.IsAnimating(el)) return;
        if (!_forkActive.Contains(el)) _forkActive.Add(el);
        if (_forkTimer is null)
        {
            _forkTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
            _forkTimer.Tick += ForkTimer_Tick;
        }
        _forkClock.Restart();
        if (!_forkTimer.IsEnabled) _forkTimer.Start();
        Refresh(false); // 立刻画第一帧
    }

    private void ForkTimer_Tick(object? sender, object e)
    {
        double dt = _forkClock.Elapsed.TotalSeconds;
        _forkClock.Restart();
        if (dt <= 0) return;
        if (dt > 0.1) dt = 0.1; // 窗口被卡住时别让一步跳太远

        bool any = false;
        for (int i = _forkActive.Count - 1; i >= 0; i--)
        {
            var el = _forkActive[i];
            bool still = ForkClamp.Advance(el, dt);
            any = true;
            if (!still) _forkActive.RemoveAt(i);
        }
        if (any) Refresh(false);       // 几何层读 TryGetAnim 的 lift/spin/opacity/visible，重建后重画
        UpdateForkPopText();
        if (_forkActive.Count == 0) _forkTimer?.Stop();
    }

    // ── 「固定」浮层按钮（点压块后在压块旁出现） ─────────────────────────

    private void ShowForkPop(OpticalElement el)
    {
        _forkPopId = el.Id;
        UpdateForkPopText();
        ForkPop.Visibility = Visibility.Visible;
        Canvas.SetZIndex(ForkPop, 3);
        UpdateForkPopPosition();
    }

    private void HideForkPop()
    {
        _forkPopId = null;
        if (ForkPop is not null) ForkPop.Visibility = Visibility.Collapsed;
    }

    private void UpdateForkPopText()
    {
        if (_forkPopId is null) return;
        var el = _scene.FindById(_forkPopId);
        if (el is null) { HideForkPop(); return; }
        var st = ForkClamp.ReadState(el);
        ForkFixButton.Content = st.Fixed ? "已固定 · 重新固定" : "固定";
    }

    /// <summary>压块旁弹层：投影压块/螺丝所在的世界点（网站 forkPopWorldPoint 的复刻）。</summary>
    private void UpdateForkPopPosition()
    {
        if (_forkPopId is null || ForkPop.Visibility != Visibility.Visible) return;
        var el = _scene.FindById(_forkPopId);
        if (el is null || !el.Visible) { HideForkPop(); return; }

        var anim = ForkClamp.TryGetAnim(el);
        var st = ForkClamp.ReadState(el);
        double angDeg = anim?.AngleDeg ?? st.AngleDeg;
        double rad = Math.Clamp(anim?.ScrewR ?? st.ScrewR, 20, 62);
        var center = ForkClamp.AxisCenter(el);
        double a = angDeg * Math.PI / 180.0;
        var world = new Vector3(
            center.X + (float)(Math.Cos(a) * rad),
            center.Y + (float)(Math.Sin(a) * rad),
            22f);

        float w = (float)Viewport.ActualWidth, h = (float)Viewport.ActualHeight;
        if (w <= 0 || h <= 0) return;
        if (CameraMath.ClipW(_camera, world, w / h) <= 0f) { ForkPop.Visibility = Visibility.Collapsed; return; }

        var pt = CameraMath.WorldToScreen(_camera, world, w, h);
        double sx = Math.Clamp(pt.X, 36, Math.Max(36, w - 36));
        double sy = Math.Clamp(pt.Y, 26, Math.Max(26, h - 12));
        ForkPop.Visibility = Visibility.Visible;
        // 以按钮中心对准该点。
        double bw = ForkPop.ActualWidth > 0 ? ForkPop.ActualWidth : 96;
        double bh = ForkPop.ActualHeight > 0 ? ForkPop.ActualHeight : 32;
        Canvas.SetLeft(ForkPop, sx - bw / 2);
        Canvas.SetTop(ForkPop, sy - bh / 2);
    }

    private void ForkFixButton_Click(object sender, RoutedEventArgs e)
    {
        if (_forkPopId is null) return;
        var el = _scene.FindById(_forkPopId);
        if (el is null) { HideForkPop(); return; }
        if (ForkClamp.IsAnimating(el)) return;
        BeginForkFix(el);
    }

    // ── 列表色点：光源取 el.color（波长→颜色跟随），其余沿用类型色 ─────────

    private Microsoft.UI.Xaml.Media.Brush DotBrush(OpticalElement el)
    {
        if (Scene.IsSource(el.Type))
        {
            var hex = el.GetString("color", string.Empty);
            if (hex.Length >= 7 && hex[0] == '#' &&
                HexColor(hex) is { } c)
                return new Microsoft.UI.Xaml.Media.SolidColorBrush(c);
        }
        return TypeBrush(el.Type);
    }

    private static Windows.UI.Color? HexColor(string hex)
    {
        try
        {
            if (hex.Length >= 7 &&
                byte.TryParse(hex.AsSpan(1, 2), System.Globalization.NumberStyles.HexNumber, null, out var r) &&
                byte.TryParse(hex.AsSpan(3, 2), System.Globalization.NumberStyles.HexNumber, null, out var g) &&
                byte.TryParse(hex.AsSpan(5, 2), System.Globalization.NumberStyles.HexNumber, null, out var b))
                return Windows.UI.Color.FromArgb(255, r, g, b);
        }
        catch { }
        return null;
    }
}
