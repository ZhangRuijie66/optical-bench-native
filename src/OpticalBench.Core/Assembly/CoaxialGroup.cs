using OpticalBench.Core.Model;

namespace OpticalBench.Core.Assembly;

/// <summary>
/// 同轴组：把几条光轴高度相同的「支架→接杆→镜架→光学件」装配体编成**一组系统**。
/// <para>
/// 高度 / 接杆插入深度本来就按 <see cref="CoaxialAxis"/> 同轴联动；编组之后，拉动 / 步进其中任意一条，
/// 整组一起平移（保持各条之间的相对位置）。组号记在各装配体根零件的 <c>axisGroup</c> 参数里（随存档保存）。
/// </para>
/// </summary>
public static class CoaxialGroup
{
    /// <summary>根零件上保存同轴组号的参数名。</summary>
    public const string ParamKey = "axisGroup";

    /// <summary>「拖动时整组联动」的可选开关（布尔，存在各根零件上；默认没有 = 关闭 → 拖动只动当前这一条）。</summary>
    public const string LinkParam = "axisLinked";

    /// <summary>某个实体（零件或光学件）所在装配体的根零件 id；散件 = 它自己（不是零件时也给原 id）。</summary>
    public static string RootIdOf(Scene scene, string entityId)
    {
        ArgumentNullException.ThrowIfNull(scene);
        if (scene.FindPart(entityId) is not null) return AssemblyResolver.RootOf(scene, entityId);
        var el = scene.FindById(entityId);
        return el?.MountPartId is not null ? AssemblyResolver.RootOf(scene, el.MountPartId) : entityId;
    }

    /// <summary>这个实体所在装配体的同轴组号（没有编组 / 不是装配体成员 → null）。</summary>
    public static string? GroupIdOf(Scene scene, string entityId)
    {
        var root = scene.FindPart(RootIdOf(scene, entityId));
        if (root is null) return null;
        var g = root.GetString(ParamKey);
        return string.IsNullOrWhiteSpace(g) ? null : g;
    }

    /// <summary>同组的所有装配体根零件 id（按组号）。</summary>
    public static IReadOnlyList<string> RootsInGroup(Scene scene, string groupId)
    {
        if (string.IsNullOrWhiteSpace(groupId)) return [];
        var list = new List<string>();
        foreach (var p in scene.Parts)
        {
            if (p.ParentId is not null) continue;   // 只看根零件
            if (string.Equals(p.GetString(ParamKey), groupId, StringComparison.Ordinal)) list.Add(p.Id);
        }
        return list;
    }

    /// <summary>这个实体所在装配体上的「已追迹光学件」id（没有 → null）。</summary>
    public static string? TracedOpticOf(Scene scene, ResolvedScene resolved, string entityId)
    {
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentNullException.ThrowIfNull(resolved);
        if (scene.FindById(entityId) is { } direct)
            return resolved.Optic(direct.Id) is { Traced: true } ? direct.Id : null;
        if (scene.FindPart(entityId) is null) return null;
        var root = AssemblyResolver.RootOf(scene, entityId);
        foreach (var o in resolved.Optics.Values)
        {
            if (!o.Traced || o.MountPartId is null) continue;
            var optRoot = AssemblyResolver.RootOf(scene, o.MountPartId);
            if (string.Equals(optRoot, root, StringComparison.Ordinal)) return o.Id;
        }
        return null;
    }

    /// <summary>
    /// 与它同轴（已追迹光学件同高 ±<see cref="CoaxialAxis.SameHeightTolerance"/> mm）的全部装配体根 id，含自己。
    /// 没有已追迹光学件 / 不在装配体里 → 空。
    /// </summary>
    public static IReadOnlyList<string> CoaxialRoots(Scene scene, ResolvedScene resolved, string entityId)
    {
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentNullException.ThrowIfNull(resolved);
        var me = TracedOpticOf(scene, resolved, entityId);
        if (me is null) return [];
        var own = RootIdOf(scene, entityId);
        if (scene.FindPart(own) is null) return [];

        var roots = new List<string> { own };
        foreach (var peer in CoaxialAxis.Peers(scene, resolved, me))
        {
            var o = resolved.Optic(peer);
            if (o is null) continue;
            var post = CoaxialAxis.PostIdOfOptic(scene, o);
            if (post is null) continue;
            var root = AssemblyResolver.RootOf(scene, post);
            if (!roots.Contains(root, StringComparer.Ordinal)) roots.Add(root);
        }
        return roots;
    }

    /// <summary>
    /// 把与这个实体同轴的全部装配体编成一个同轴组（组号新建；<paramref name="groupId"/> 给了就并入该组）。
    /// 返回编入的装配体根数量；同伴不足（< 2 条）返回 0 且不改场景。
    /// </summary>
    public static int Group(Scene scene, ResolvedScene resolved, string entityId, string? groupId = null)
    {
        var roots = CoaxialRoots(scene, resolved, entityId);
        if (roots.Count < 2) return 0;
        string id = string.IsNullOrWhiteSpace(groupId) ? NewGroupId() : groupId;
        foreach (var rid in roots)
            if (scene.FindPart(rid) is { } root) root.Params.Set(ParamKey, id);
        return roots.Count;
    }

    /// <summary>解散这个实体所在的同轴组（清掉组内所有根零件的组号）。返回被解散的成员数。</summary>
    public static int Ungroup(Scene scene, string entityId)
    {
        var gid = GroupIdOf(scene, entityId);
        if (gid is null) return 0;
        var roots = RootsInGroup(scene, gid);
        foreach (var rid in roots)
            if (scene.FindPart(rid) is { } root)
            {
                root.Params.Remove(ParamKey);
                root.Params.Remove(LinkParam);
            }
        return roots.Count;
    }

    /// <summary>这组当前是否开了「拖动 / 步进时整组联动」（默认关闭：只动拖到的那一条）。</summary>
    public static bool IsLinked(Scene scene, string entityId)
    {
        var gid = GroupIdOf(scene, entityId);
        if (gid is null) return false;
        var roots = RootsInGroup(scene, gid);
        return roots.Count > 0 && scene.FindPart(roots[0]) is { } first && first.GetBool(LinkParam, false);
    }

    /// <summary>开 / 关同轴组的「整组联动」可选开关（写到组内所有根零件）。</summary>
    public static void SetLinked(Scene scene, string entityId, bool on)
    {
        var gid = GroupIdOf(scene, entityId);
        if (gid is null) return;
        foreach (var rid in RootsInGroup(scene, gid))
            if (scene.FindPart(rid) is { } root)
            {
                if (on) root.Params.Set(LinkParam, true);
                else root.Params.Remove(LinkParam);
            }
    }

    /// <summary>
    /// 清掉场景里所有同轴组的「整组联动」开关 —— 打开项目时调用：联动只是本次会话的可选项，
    /// 打开项目一律回到默认「关」（只动当前这一条）。
    /// </summary>
    public static void ClearAllLinks(Scene scene)
    {
        ArgumentNullException.ThrowIfNull(scene);
        foreach (var p in scene.Parts) p.Params.Remove(LinkParam);
    }

    /// <summary>新组号。</summary>
    public static string NewGroupId() => "ag" + Guid.NewGuid().ToString("N")[..8];

    /// <summary>
    /// 这组的「笼杆方向 / 光轴方向」（桌面平面内的单位向量）：取该装配体上已追迹光学件的光轴 W。
    /// 同轴组里的装配体只能沿这个方向滑动（平移约束）。
    /// </summary>
    public static System.Numerics.Vector3 AxisDirection(Scene scene, ResolvedScene resolved, string entityId)
    {
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentNullException.ThrowIfNull(resolved);
        var opticId = TracedOpticOf(scene, resolved, entityId);
        if (opticId is not null && resolved.Optic(opticId) is { } o)
        {
            var w = ElementBasis.Of(o.Pos, o.Yaw, o.Pitch, o.Roll, o.FaceBase).W;
            var flat = new System.Numerics.Vector3(w.X, w.Y, 0f);
            if (flat.LengthSquared() > 1e-6f) return System.Numerics.Vector3.Normalize(flat);
        }
        return new System.Numerics.Vector3(1f, 0f, 0f);
    }

    /// <summary>
    /// 把一次位移 (dx, dy) 投影到组的轴方向（光轴 / 笼杆方向）：编了组的装配体只能沿轴滑动，垂直分量被丢掉。
    /// 不在同轴组里时原样返回。
    /// </summary>
    public static (double Dx, double Dy) AlongAxis(Scene scene, ResolvedScene resolved, string entityId, double dx, double dy)
    {
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentNullException.ThrowIfNull(resolved);
        if (GroupIdOf(scene, entityId) is null) return (dx, dy);
        var a = AxisDirection(scene, resolved, entityId);
        double t = dx * a.X + dy * a.Y;
        return (t * a.X, t * a.Y);
    }

    /// <summary>根零件子树里的第一根接杆（没有则 null）。</summary>
    private static Part? PostUnder(Scene scene, string rootId)
    {
        var stack = new Stack<string>();
        stack.Push(rootId);
        int guard = 0;
        while (stack.Count > 0 && guard++ < 128)
        {
            var id = stack.Pop();
            foreach (var child in scene.ChildrenOf(id))
            {
                if (child.Kind == PartKind.Post) return child;
                stack.Push(child.Id);
            }
        }
        return null;
    }

    /// <summary>组内有没有锁紧的接杆支架（锁紧螺丝拧着 → 整组转不动）。返回那个支架的名字或 null。</summary>
    public static string? LockedHolderName(Scene scene, string groupId)
    {
        foreach (var rid in RootsInGroup(scene, groupId))
        {
            var post = PostUnder(scene, rid);
            if (post is null || !AssemblyResolver.IsPostLocked(scene, post.Id)) continue;
            var holder = post.ParentId is null ? null : scene.FindPart(post.ParentId);
            return holder?.Name ?? post.Name;
        }
        return null;
    }

    /// <summary>这条装配体的接杆支架是否锁着（锁紧螺丝拧着 → 它的接杆转不动，不能当旋转支点）。</summary>
    public static bool IsHolderLocked(Scene scene, string rootId)
    {
        var post = PostUnder(scene, rootId);
        return post is not null && AssemblyResolver.IsPostLocked(scene, post.Id);
    }

    /// <summary>组里有没有松开锁紧螺丝的支架（有它才能当整组旋转的支点）。</summary>
    public static bool AnyUnlockedHolder(Scene scene, string groupId)
    {
        foreach (var rid in RootsInGroup(scene, groupId))
            if (!IsHolderLocked(scene, rid)) return true;
        return false;
    }

    /// <summary>
    /// 整组绕竖直轴旋转 <paramref name="deltaDeg"/> 度（俯视逆时针为正）。
    /// <para>
    /// 物理模型：转轴 = **松开锁紧螺丝的那条支架**的接杆轴线 —— 它的接杆在支架里原地自转、支架/位置不动；
    /// 其它装配体（连同它们的支架）整体绕这条轴线摆过去。优先选中的那条（松开时）；选中的锁着就用组里其它松开的；
    /// 全锁着就没有支点 → 转不动（返回 false + 原因）。
    /// 每条装配体的镜架 / 光学件方位角都加同样的角度（笼杆仍保持对齐）。
    /// </para>
    /// </summary>
    public static bool Rotate(Scene scene, ResolvedScene resolved, string entityId, double deltaDeg, out string? reason)
    {
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentNullException.ThrowIfNull(resolved);
        reason = null;
        var gid = GroupIdOf(scene, entityId);
        if (gid is null) { reason = "还没有编为同轴组"; return false; }
        var roots = RootsInGroup(scene, gid);
        if (roots.Count < 2) { reason = "同轴组里只有一条装配体"; return false; }

        // 支点：松开锁紧螺丝的那条支架（转轴 = 它的接杆轴线）
        string? pivotRoot = null;
        string selfRoot = RootIdOf(scene, entityId);
        if (roots.Contains(selfRoot) && !IsHolderLocked(scene, selfRoot)) pivotRoot = selfRoot;
        if (pivotRoot is null)
            foreach (var rid in roots)
                if (!IsHolderLocked(scene, rid)) { pivotRoot = rid; break; }
        if (pivotRoot is null || scene.FindPart(pivotRoot) is not { } pivot)
        {
            reason = "整组旋转要有支点：先把一条支架的锁紧螺丝松开（松开的那条就是转轴）";
            return false;
        }

        double cx = pivot.Pos.X, cy = pivot.Pos.Y;
        double rad = deltaDeg * Math.PI / 180.0, cs = Math.Cos(rad), sn = Math.Sin(rad);
        foreach (var rid in roots)
        {
            if (scene.FindPart(rid) is not { } root) continue;
            if (rid != pivotRoot)   // 其它装配体绕支点摆过去；支点自己位置不动（转的是它接杆的轴）
            {
                double dx = root.Pos.X - cx, dy = root.Pos.Y - cy;
                root.Pos = new System.Numerics.Vector3(
                    (float)(cx + dx * cs - dy * sn),
                    (float)(cy + dx * sn + dy * cs),
                    0f);
            }
            // 镜架方位角
            foreach (var part in Subtree(scene, root.Id))
                if (part.Kind == PartKind.Mount)
                    part.Params.Set("yaw", part.GetDouble("yaw", 0d) + deltaDeg);
            // 光学件方位角：只在**基准**朝向（el.Yaw）上累加增量，和上面镜架零件那一路口径一致。
            // 不能写成 el.Yaw = o.Yaw + deltaDeg：o 是解析后的朝向，里面已经含了底座旋转台的继承旋转
            // （AssemblyResolver.InheritedYaw）与镜架偏摆螺丝微调（adjYaw）；把解析值写回基准会把它们
            // 固化进基准，下次解析再叠加一次 → 每转一次角度就漂移一次，且不可逆。
            // Pitch / Roll 这里不动：整组绕竖直轴转 δ 时 Rz(δ)·Rz(yaw)·Ry(pitch)·Rx(roll)
            // = Rz(yaw+δ)·Ry(pitch)·Rx(roll)，只有 yaw 变；它们也从未被写回基准，不存在同样的漂移。
            foreach (var el in scene.Elements)
            {
                if (el.MountPartId is null) continue;
                if (!string.Equals(AssemblyResolver.RootOf(scene, el.MountPartId), root.Id, StringComparison.Ordinal)) continue;
                if (resolved.Optic(el.Id) is null) continue;
                el.Yaw += deltaDeg;
            }
        }
        return true;
    }

    /// <summary>根零件子树里的全部零件（含根自己）。</summary>
    private static IEnumerable<Part> Subtree(Scene scene, string rootId)
    {
        var stack = new Stack<string>();
        stack.Push(rootId);
        int guard = 0;
        while (stack.Count > 0 && guard++ < 128)
        {
            var id = stack.Pop();
            if (scene.FindPart(id) is { } p) yield return p;
            foreach (var c in scene.ChildrenOf(id)) stack.Push(c.Id);
        }
    }
}
