using System.Numerics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using OpticalBench.Core.Assembly;
using OpticalBench.Core.Model;

namespace OpticalBench.App;

/// <summary>
/// 装配相关的界面胶水：螺丝拧入 / 拧出动画、拖放装配、拆下、属性面板用的高度行与配色跟随。
/// </summary>
public sealed partial class MainPage
{
    // ── 压块 / 螺丝 ─────────────────────────────────────────────────────────

    private DispatcherTimer? _screwTimer;
    private readonly List<(Part Clamp, Part Screw)> _screwActive = new();
    private readonly System.Diagnostics.Stopwatch _screwClock = new();

    /// <summary>点螺丝：没拧进去就拧进去，拧进去了就拧出来。</summary>
    private void ToggleScrew(Part screw)
    {
        MarkDirty();
        var clamp = screw.ParentId is null ? null : _scene.FindPart(screw.ParentId);
        if (clamp is null || clamp.Kind != PartKind.Clamp)
        {
            _statusExtra = "螺丝要先装到压块上才能拧";
            UpdateStatus();
            return;
        }

        var axis = AssemblyResolver.Resolve(_scene).Part(clamp.Id)?.Axis ?? Vector3.Zero;
        if (screw.GetBool("fixed", false)) ClampRig.BeginUnload(clamp, screw);
        else ClampRig.BeginFix(clamp, screw, axis, _scene.Table);

        if (!ClampRig.IsAnimating(screw))
        {
            _statusExtra = "压块附近没有可用的孔位";
            UpdateStatus();
            return;
        }
        StartScrewLoop(clamp, screw);
    }

    private void StartScrewLoop(Part clamp, Part screw)
    {
        if (!_screwActive.Any(p => ReferenceEquals(p.Screw, screw))) _screwActive.Add((clamp, screw));
        if (_screwTimer is null)
        {
            _screwTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
            _screwTimer.Tick += ScrewTimer_Tick;
        }
        _screwClock.Restart();
        if (!_screwTimer.IsEnabled) _screwTimer.Start();
        RequestRefresh();
    }

    private void ScrewTimer_Tick(object? sender, object e)
    {
        double dt = _screwClock.Elapsed.TotalSeconds;
        _screwClock.Restart();
        if (dt <= 0) return;
        if (dt > 0.1) dt = 0.1;

        bool any = false;
        bool finished = false;
        for (int i = _screwActive.Count - 1; i >= 0; i--)
        {
            var (clamp, screw) = _screwActive[i];
            any = true;
            if (!ClampRig.Advance(clamp, screw, dt))
            {
                _screwActive.RemoveAt(i);
                finished = true;
            }
        }
        // 动画结束后状态变了（螺丝拧入 / 拧出）：属性面板要跟着重建，否则按钮与文字停在旧状态。
        if (finished)
        {
            Refresh(true);
            CommitChange();   // 拧入 / 拧出的最终状态（fixed / angle / screwR）在动画结束时才落定，此处记一步
        }
        else if (any) RequestRefresh();
        if (_screwActive.Count == 0) _screwTimer?.Stop();
    }

    /// <summary>已拧紧的压块随装配体移动重新对齐最近孔位。</summary>
    private void RealignFixedClamps()
    {
        var resolved = AssemblyResolver.Resolve(_scene);
        foreach (var clamp in _scene.Parts)
        {
            if (clamp.Kind != PartKind.Clamp) continue;
            var screw = _scene.ChildrenOf(clamp.Id).FirstOrDefault(p => p.Kind == PartKind.Screw);
            if (screw is null || !screw.GetBool("fixed", false)) continue;
            var state = resolved.Part(clamp.Id);
            if (state is null) continue;
            ClampRig.Realign(clamp, screw, state.Axis, _scene.Table);
        }
    }

    // ── 拖放装配 ────────────────────────────────────────────────────────────

    /// <summary>拖动过程中找出松手处的装配目标（用于高亮与松手装配）。</summary>
    private void UpdateAttachCandidate(Vector3 dropWorld)
    {
        _attachCandidateId = null;
        if (_dragId is null) return;

        // 复用本帧已有的解析结果，别在每个指针移动事件里再解析一次（P0-6）。
        var resolved = _resolved ?? AssemblyResolver.Resolve(_scene);
        if (_dragIsPart)
        {
            _attachCandidateId = AssemblyResolver.FindAttachTargetForPart(_scene, resolved, _dragId, dropWorld);
            return;
        }
        var el = _scene.FindById(_dragId);
        if (el is not null && el.MountPartId is null)
        {
            _attachCandidateId = AssemblyResolver.FindMountTargetForOptic(_scene, resolved, _dragId, dropWorld);
            // 没有现成镜架可落？附近若有一根还没装镜架的接杆，就落到它上面（松手时自动配一个镜架）。
            if (_attachCandidateId is null)
                _attachCandidateId = AutoMount.FindBarePostTarget(_scene, resolved, _dragId, dropWorld);
        }
    }

    /// <summary>
    /// 松手：把拖着的零件 / 光学件装到高亮的目标上。返回场景是否真的发生了装配改动。
    /// 本方法只改场景、不记历史：调用方在同一次手势的终态刷新后统一 <c>CommitChange</c>
    /// （从零件库拖放时 Placement 与装配合并为一步；在场景里拖动时移动与松手装配合并为一步）。
    /// </summary>
    private bool TryAttach()
    {
        if (_dragId is null || _attachCandidateId is null) return false;
        MarkDirty();
        var tracedBefore = TracedOpticIds();

        if (_dragIsPart)
        {
            var child = _scene.FindPart(_dragId);
            var parent = _scene.FindPart(_attachCandidateId);
            if (child is null || parent is null) return false;
            if (AssemblyRules.CanAttach(_scene, child, parent, out var reason))
            {
                AssemblyRules.Attach(child, parent);
                _statusExtra = $"已把 {child.Name} 装到 {parent.Name} 上";
                SnapNewlyTraced(tracedBefore);
                return true;
            }
            _statusExtra = reason ?? "装配失败";
            return false;
        }

        var el = _scene.FindById(_dragId);
        var target = _scene.FindPart(_attachCandidateId);
        if (el is null || target is null) return false;

        // 落在空接杆上：自动配一个默认镜架（激光 → 光源壳体托架）装上，再把光学件装进它。
        if (target.Kind == PartKind.Post)
        {
            var created = AutoMount.TryMountOnPost(_scene, el.Id, target.Id);
            if (created is not null)
            {
                _statusExtra = $"已把 {el.Name} 装进新配的 {created.Name}，并接到 {target.Name} 上";
                SnapNewlyTraced(tracedBefore);
                return true;
            }
            _statusExtra = $"{el.Name} 没有能配上的默认镜架";
            return false;
        }

        var mount = target;
        if (AssemblyRules.CanMountOptic(_scene, mount, el, out var why))
        {
            AssemblyRules.MountOptic(el, mount);
            _statusExtra = $"已把 {el.Name} 装进 {mount.Name}";
            SnapNewlyTraced(tracedBefore);
            return true;
        }
        _statusExtra = why ?? "装配失败";
        return false;
    }

    /// <summary>当前参与追迹（已装到接杆上）的光学件 id 集合。</summary>
    private HashSet<string> TracedOpticIds() =>
        _resolved?.Optics.Values.Where(o => o.Traced).Select(o => o.Id).ToHashSet(StringComparer.Ordinal)
        ?? new HashSet<string>(StringComparer.Ordinal);

    /// <summary>装配之后：新装到接杆上的光学件自动对齐到其余元件的共同光轴高度（同轴接杆）。</summary>
    private void SnapNewlyTraced(HashSet<string> tracedBefore)
    {
        MarkDirty();
        var resolved = AssemblyResolver.Resolve(_scene);
        foreach (var optic in resolved.Optics.Values.Where(o => o.Traced && !tracedBefore.Contains(o.Id)).ToArray())
        {
            if (CoaxialAxis.CommonAxisZ(_scene, resolved, optic.Id) is null) continue;   // 台上还没有别的光学件
            if (CoaxialAxis.SnapToCommonAxis(_scene, resolved, optic.Id))
            {
                _statusExtra += " · 已对齐到共同光轴";
                resolved = AssemblyResolver.Resolve(_scene);
            }
            else
            {
                _statusExtra += " · 高度够不到共同光轴（未对齐）";
            }
        }
    }

    /// <summary>把选中的零件 / 光学件从装配体上拆下来，留在原地。</summary>
    private void DetachSelected()
    {
        if (_selectedId is null || _resolved is null) return;
        MarkDirty();

        if (_scene.FindPart(_selectedId) is { } part)
        {
            if (part.ParentId is null)
            {
                _statusExtra = $"{part.Name} 已经单独摆在桌面上";
                UpdateStatus();
                return;
            }
            if (AssemblyRules.IsInsertPart(part))
            {
                // 插片不能单独摆到桌面上：它没有接杆孔，离开立方体就无处可插。
                _statusExtra = AssemblyRules.InsertHostReason(part) + "（不能单独拆下来摆在桌面）";
                UpdateStatus();
                return;
            }
            AssemblyResolver.DetachPart(_scene, _resolved, part.Id);
            _statusExtra = $"已拆下 {part.Name}";
        }
        else if (_scene.FindById(_selectedId) is { } el)
        {
            if (el.MountPartId is null)
            {
                _statusExtra = $"{el.Name} 还没装进镜架";
                UpdateStatus();
                return;
            }
            if (!AssemblyResolver.UnmountOptic(_scene, _resolved, el.Id))
            {
                _statusExtra = $"{el.Name} 被锁紧环锁着：先松开镜架上的锁紧环";
                UpdateStatus();
                return;
            }
            _statusExtra = $"已把 {el.Name} 从镜架里取出来";
        }
        else return;

        Refresh(true);
        CommitChange();   // 拆下零件 / 从镜架取出光学件：解析完成后记一步
    }

    // ── 可调螺丝：单击转一格，按住连续转 ─────────────────────────────────────

    /// <summary>把拾取标签切成（实体 id, 角色）："零件id#pitch" → (零件id, "pitch")；没有角色时 role 为 null。</summary>
    private static (string? Id, string? Role) SplitPickTag(string? tag)
    {
        if (string.IsNullOrEmpty(tag)) return (null, null);
        int i = tag.IndexOf('#');
        return i < 0 ? (tag, null) : (tag[..i], tag[(i + 1)..]);
    }

    /// <summary>
    /// B14：滑环的拾取标签后缀是 <c>slide</c>（PartMeshes.cs），而调节表的角色叫 <c>focus</c>。
    /// 交给 <see cref="PartAdjustments.TryGet(Part, string, out AdjustmentDef)"/> 之前先做映射：
    /// <c>slide</c> 本身查不到、而 <c>focus</c> 能查到 → 改用 <c>focus</c>（Core 把标签改成 focus 后也能原样通过）。
    /// 其它角色（如可动座 <c>cell</c>，B11）原样返回，查表不到就照常按普通零件处理。
    /// </summary>
    private static string ResolveAdjustRole(Part part, string role) =>
        role == "slide" && !PartAdjustments.TryGet(part, "slide", out _) && PartAdjustments.TryGet(part, "focus", out _)
            ? "focus"
            : role;

    private DispatcherTimer? _adjustTimer;
    private Part? _adjustPart;
    private AdjustmentDef? _adjustDef;
    private int _adjustSign = 1;
    private double _adjustStartY;
    private double _adjustStartValue;   // B13：按下时的调节量（取消 / 捕获丢失时还原用）
    private int _adjustDragSteps;
    private bool _adjustDragging;
    private readonly System.Diagnostics.Stopwatch _adjustClock = new();
    private double _adjustNextAt;

    /// <summary>
    /// 按下一颗可调螺丝 / 锁紧环 / 滑环：立刻拧一格；按住超过 0.4 秒后连续拧。
    /// 左键 = 顺时针（加），右键 / Shift+左键 = 逆时针（反向，减）；<paramref name="reverse"/> 为 true 时反向。
    /// </summary>
    private void BeginAdjustHold(Part part, string role, bool reverse = false)
    {
        if (!PartAdjustments.TryGet(part, role, out var def))
        {
            _statusExtra = $"{part.Name} 上没有这颗螺丝";
            UpdateStatus();
            return;
        }

        MarkDirty();
        _adjustPart = part;
        _adjustDef = def;
        _adjustSign = reverse ? -1 : 1;
        _adjustStartY = _pressPoint.Y;
        _adjustStartValue = PartAdjustments.Value(part, def);
        _adjustDragSteps = 0;
        _adjustDragging = false;
        _adjustClock.Restart();
        _adjustNextAt = 0.4;
        // 一次按住 / 拖动 / 连发是一个手势：同一个 key 不断替换栈顶，整段微调只占一步撤销。
        _adjustKey = NewGestureKey($"nudge:{part.Id}:{role}");
        _adjustGestureChanged = false;

        if (_adjustTimer is null)
        {
            _adjustTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(40) };
            _adjustTimer.Tick += AdjustTimer_Tick;
        }
        _adjustTimer.Start();

        double before = PartAdjustments.Value(part, def);
        double v = PartAdjustments.Nudge(part, def, _adjustSign);
        _statusExtra = DescribeAdjust(part, def, v);
        if (v != before) _adjustGestureChanged = true;   // B17：按住期间只在内存里累积终态，松手 StopAdjustHold 统一记一步
        RequestRefresh();
    }

    private void AdjustTimer_Tick(object? sender, object e)
    {
        if (_adjustPart is null || _adjustDef is null) { _adjustTimer?.Stop(); return; }
        double t = _adjustClock.Elapsed.TotalSeconds;
        if (t < _adjustNextAt) return;

        double before = PartAdjustments.Value(_adjustPart, _adjustDef);
        double v = PartAdjustments.Nudge(_adjustPart, _adjustDef, _adjustSign);
        _adjustNextAt = t + 0.06;   // 约 16 格 / 秒
        _statusExtra = DescribeAdjust(_adjustPart, _adjustDef, v);
        MarkDirty();
        if (v != before) _adjustGestureChanged = true;   // B17：不逐次 CommitChange，松手统一记一步
        RequestRefresh();
    }

    /// <summary>
    /// 按住螺丝上下拖：每 5 px 一格（上 +、下 −），跟手；往回拖会退回去。开始拖时停掉「按住连发」。
    /// </summary>
    private void HandleAdjustDrag(Windows.Foundation.Point p)
    {
        if (_adjustPart is null || _adjustDef is null) return;
        double dy = _adjustStartY - p.Y;          // 屏幕 y 向下 → 上为正
        if (!_adjustDragging)
        {
            if (Math.Abs(dy) < 5) return;
            _adjustDragging = true;
            _adjustTimer?.Stop();                 // 拖动时不再自动连发
        }

        int want = (int)Math.Round(dy / 5.0);
        bool anyChanged = false;
        while (_adjustDragSteps < want)
        {
            _adjustDragSteps++;
            double before = PartAdjustments.Value(_adjustPart, _adjustDef);
            double v = PartAdjustments.Nudge(_adjustPart, _adjustDef, 1);
            if (v != before) anyChanged = true;
            _statusExtra = DescribeAdjust(_adjustPart, _adjustDef, v);
            MarkDirty();
            RequestRefresh();
        }
        while (_adjustDragSteps > want)
        {
            _adjustDragSteps--;
            double before = PartAdjustments.Value(_adjustPart, _adjustDef);
            double v = PartAdjustments.Nudge(_adjustPart, _adjustDef, -1);
            if (v != before) anyChanged = true;
            _statusExtra = DescribeAdjust(_adjustPart, _adjustDef, v);
            MarkDirty();
            RequestRefresh();
        }
        if (anyChanged) _adjustGestureChanged = true;   // B17：拖回一点也不单独记步，松手时与本次手势合并为一步
    }

    /// <summary>松开：停掉连续拧，重建属性面板把数值刷新到位。</summary>
    private void StopAdjustHold()
    {
        if (_adjustPart is null && _adjustTimer is null) return;
        _adjustTimer?.Stop();
        bool had = _adjustPart is not null;
        string? key = _adjustKey;
        bool changed = _adjustGestureChanged;
        _adjustPart = null;
        _adjustDef = null;
        _adjustDragging = false;
        _adjustKey = null;
        _adjustGestureChanged = false;
        if (had)
        {
            Refresh(true);
            if (changed && key is not null) CommitChange(key);   // 松手后的终态（属性面板 / 解析都刷新完）压入同一步
        }
    }

    private static string DescribeAdjust(Part part, AdjustmentDef def, double value)
    {
        if (def.Kind == AdjustmentKind.Toggle)
        {
            string word = def.Role switch
            {
                "lock" => value > 0.5 ? "锁紧（接杆高度锁定）" : "松开（接杆可调）",
                _ => value > 0.5 ? "拧紧（光学件锁住）" : "松开（可取出光学件）",
            };
            return $"{def.Label}：{word}";
        }
        return $"{def.Label} {value.ToString("+0.00;-0.00;0.00", System.Globalization.CultureInfo.InvariantCulture)}{def.Unit}";
    }

    // ── 属性面板辅助 ────────────────────────────────────────────────────────

    private TextBox? _colorBox;

    /// <summary>
    /// 属性面板改了某个参数后：波长 → 颜色跟随；随后重画；最后记一步历史。
    /// <paramref name="coalesceKey"/> 用于文本框逐字输入（同一输入会话同 key，只占一步）。
    /// </summary>
    private void AfterSpecChange(OpticalElement el, string key, string? coalesceKey = null)
    {
        MarkDirty();
        if (key is "wavelength" or "emWL") ColorFollow.Apply(el);
        Refresh(false);
        if (key is "wavelength" or "emWL")
        {
            RebuildElementList();
            if (_colorBox is not null)
            {
                string hex = el.GetString("color", string.Empty);
                if (!string.Equals(_colorBox.Text, hex, StringComparison.Ordinal))
                {
                    // 颜色框是程序回写的（颜色跟随波长）：它的 TextChanged 只做参数同步 / 重画，不再单独记一步；
                    // 外层这次波长修改会在返回后统一 CommitChange，避免一次修改记出两步。
                    bool previousSuppress = _suppressHistoryCommit;
                    _suppressHistoryCommit = true;
                    try { _colorBox.Text = hex; }
                    finally { _suppressHistoryCommit = previousSuppress; }
                }
            }
        }
        CommitChange(coalesceKey);
    }

    /// <summary>列表色点：光源取 el.color（波长→颜色跟随），其余沿用类型色。</summary>
    private Microsoft.UI.Xaml.Media.Brush DotBrush(OpticalElement el)
    {
        if (Scene.IsSource(el.Type))
        {
            var hex = el.GetString("color", string.Empty);
            if (hex.Length >= 7 && hex[0] == '#' && HexColor(hex) is { } c)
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
