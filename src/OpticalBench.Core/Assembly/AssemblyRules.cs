using OpticalBench.Core.Catalog;
using OpticalBench.Core.Model;

namespace OpticalBench.Core.Assembly;

/// <summary>
/// 自由装配的规则：谁可以装到谁身上、每个位置只能装一个、怎么装上去 / 拆下来。
/// <para>
/// 装配链：底座 → 接杆支架（套筒）→ 接杆 → 镜架 → 光学件；压块挂在套筒或底座上，螺丝挂在压块上。
/// 装配不要求顺序——先摆什么都可以，拖到兼容的零件上就装上去。
/// </para>
/// <para>
/// 型号层面的例外：<strong>插片</strong>（Style = "insert"，如 DFM1T3 滤光片插片）不按「镜架 → 接杆」走，
/// 而是 mount → mount：只能插进 30 mm 笼式立方体 C4W（<see cref="MountSpecs.InsertHostKey"/>）里，
/// 不能单独摆在桌面上，也不能装到接杆 / 其它镜架上（<see cref="AllowedParentsFor"/>、<see cref="CanAttach"/>）。
/// 一只立方体最多装一片插片（<see cref="SlotFree"/>，与「一个套筒只能插一根接杆」同一条「同类只一个」规则）。
/// </para>
/// </summary>
public static class AssemblyRules
{
    /// <summary>某种零件允许挂在哪些种类的零件上（空 = 只能单独摆在桌面上）。</summary>
    public static IReadOnlyList<PartKind> AllowedParents(PartKind child) => child switch
    {
        PartKind.Holder => [PartKind.Base],
        PartKind.Post => [PartKind.Holder],
        PartKind.Mount => [PartKind.Post],
        PartKind.Clamp => [PartKind.Holder, PartKind.Base],
        PartKind.Screw => [PartKind.Clamp],
        _ => [],
    };

    /// <summary>这个零件是不是「插片」（镜架里 Style = "insert" 的型号，如 DFM1T3）。</summary>
    public static bool IsInsertPart(Part part)
    {
        ArgumentNullException.ThrowIfNull(part);
        return part.Kind == PartKind.Mount && MountSpecs.IsInsertKey(part.ModelKey);
    }

    /// <summary>这个零件是不是插片的宿主（30 mm 笼式立方体 C4W，Style = "cube"）。</summary>
    public static bool IsInsertHost(Part part)
    {
        ArgumentNullException.ThrowIfNull(part);
        return part.Kind == PartKind.Mount &&
               string.Equals(part.ModelKey, MountSpecs.InsertHostKey, StringComparison.Ordinal);
    }

    /// <summary>
    /// 按型号的允许父零件种类（<see cref="AllowedParents"/> 的型号级例外）：
    /// 普通零件照 <see cref="AllowedParents(PartKind)"/> 走；插片除外——它只能挂到「镜架」种类上，
    /// 具体是不是 C4W 立方体还要看 <see cref="CanAttach"/> 的型号判定。
    /// </summary>
    public static IReadOnlyList<PartKind> AllowedParentsFor(Part child)
    {
        ArgumentNullException.ThrowIfNull(child);
        return IsInsertPart(child) ? [PartKind.Mount] : AllowedParents(child.Kind);
    }

    /// <summary>插片不能单独摆在桌面上（它不是普通镜架，离开立方体就无处可插）。</summary>
    public static bool CanStandAlone(Part part)
    {
        ArgumentNullException.ThrowIfNull(part);
        return !IsInsertPart(part);
    }

    /// <summary>插片（只能插 C4W 立方体）被拒时的中文原因。</summary>
    public static string InsertHostReason(Part insert) =>
        $"{insert.ModelKey} 是滤光片插片，需要装到 {MountSpecs.InsertHostKey} 立方体里";

    /// <summary>父零件的这个位置是否还空着（每种父子关系只允许装一个）。</summary>
    public static bool SlotFree(Scene scene, Part parent, Part child)
    {
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentNullException.ThrowIfNull(parent);
        ArgumentNullException.ThrowIfNull(child);

        // 同类子零件只能有一个（例如一个套筒里只能插一根接杆 / 一只立方体最多插一片插片）。
        foreach (var other in scene.ChildrenOf(parent.Id))
        {
            if (ReferenceEquals(other, child)) continue;
            if (other.Kind == child.Kind) return false;
        }
        // 光学件：一个镜架只能装一件。插片不算光学件（它本身就是一块插在立方体里的镜架），
        // 立方体里已有光学件（立方形态的分束镜 / 二向色镜 / 棱镜）时依然可以再插一片滤光片插片。
        if (child.Kind == PartKind.Mount && !IsInsertPart(child) && scene.OpticIn(parent.Id) is not null)
            return false;
        return true;
    }

    /// <summary>child 是不是 node 的祖先链上的成员（防止把零件挂到自己的子孙上形成环）。</summary>
    public static bool IsAncestor(Scene scene, Part maybeAncestor, Part node)
    {
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentNullException.ThrowIfNull(maybeAncestor);
        ArgumentNullException.ThrowIfNull(node);

        var current = node;
        int guard = 0;
        while (current.ParentId is not null && guard++ < 64)
        {
            if (string.Equals(current.ParentId, maybeAncestor.Id, StringComparison.Ordinal)) return true;
            var parent = scene.FindPart(current.ParentId);
            if (parent is null) return false;
            current = parent;
        }
        return false;
    }

    /// <summary>能不能把 child 装到 parent 上；不能时 <paramref name="reason"/> 给出原因。</summary>
    public static bool CanAttach(Scene scene, Part child, Part parent, out string? reason)
    {
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentNullException.ThrowIfNull(child);
        ArgumentNullException.ThrowIfNull(parent);

        if (string.Equals(child.Id, parent.Id, StringComparison.Ordinal))
        {
            reason = "零件不能装到自己身上";
            return false;
        }
        if (IsInsertPart(child))
        {
            // 插片（DFM1T3）只能插 C4W 立方体：不是立方体（接杆 / 底座 / 其它镜架……）一律拒绝，
            // 也不再走 AllowedParents(Mount) = [Post] 那条「镜架 → 接杆」的老路。
            if (!IsInsertHost(parent))
            {
                reason = InsertHostReason(child);
                return false;
            }
        }
        else if (Array.IndexOf(AllowedParents(child.Kind).ToArray(), parent.Kind) < 0)
        {
            reason = $"{KindLabel(child.Kind)}不能装到{KindLabel(parent.Kind)}上";
            return false;
        }
        if (IsAncestor(scene, child, parent))
        {
            reason = "不能装到自己的下级零件上";
            return false;
        }
        if (!SlotFree(scene, parent, child))
        {
            reason = IsInsertPart(child)
                ? $"{parent.Name} 里已经插了一片滤光片插片"
                : $"{KindLabel(parent.Kind)}上已经装了一个{KindLabel(child.Kind)}";
            return false;
        }
        reason = null;
        return true;
    }

    /// <summary>能不能把这个光学件装进这个镜架；不能时 <paramref name="reason"/> 给出原因。</summary>
    public static bool CanMountOptic(Scene scene, Part mount, OpticalElement element, out string? reason)
    {
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentNullException.ThrowIfNull(mount);
        ArgumentNullException.ThrowIfNull(element);

        if (mount.Kind != PartKind.Mount)
        {
            reason = $"{KindLabel(mount.Kind)}不是镜架，装不了光学件";
            return false;
        }
        if (!MountSpecs.TryGet(mount.ModelKey, out var spec))
        {
            reason = $"未知的镜架型号：{mount.ModelKey}";
            return false;
        }
        var existing = scene.OpticIn(mount.Id);
        if (existing is not null && !ReferenceEquals(existing, element))
        {
            reason = $"{mount.Name} 里已经装了 {existing.Name}";
            return false;
        }
        var reject = MountSpecs.RejectReason(spec, element);
        if (reject is not null)
        {
            reason = reject;
            return false;
        }
        reason = null;
        return true;
    }

    /// <summary>把 child 装到 parent 上（调用前请先过 <see cref="CanAttach"/>）。</summary>
    public static void Attach(Part child, Part parent)
    {
        ArgumentNullException.ThrowIfNull(child);
        ArgumentNullException.ThrowIfNull(parent);
        child.ParentId = parent.Id;
    }

    /// <summary>把零件从装配体上拆下来，留在它当前所在的位置（XY 需由调用方按解析结果回填）。</summary>
    public static void Detach(Part child)
    {
        ArgumentNullException.ThrowIfNull(child);
        child.ParentId = null;
    }

    /// <summary>把光学件装进镜架（调用前请先过 <see cref="CanMountOptic"/>）。</summary>
    public static void MountOptic(OpticalElement element, Part mount)
    {
        ArgumentNullException.ThrowIfNull(element);
        ArgumentNullException.ThrowIfNull(mount);
        element.MountPartId = mount.Id;
    }

    /// <summary>把光学件从镜架里取出来（位置由调用方按解析结果回填）。</summary>
    public static void UnmountOptic(OpticalElement element)
    {
        ArgumentNullException.ThrowIfNull(element);
        element.MountPartId = null;
    }

    /// <summary>
    /// 换型号守卫（B10）：模拟 <paramref name="part"/> 换成 <paramref name="nextModelKey"/> 后，
    /// 当前光学件、父零件（含能否独立摆放）、全部子零件的关系是否仍合法。只读，不改 <paramref name="part"/>。
    /// </summary>
    public static bool ValidateModelChange(Scene scene, Part part, string nextModelKey, out string? reason)
    {
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentNullException.ThrowIfNull(part);
        ArgumentNullException.ThrowIfNull(nextModelKey);

        if (string.Equals(part.ModelKey, nextModelKey, StringComparison.Ordinal))
        {
            reason = null;
            return true;
        }
        if (!PartLibrary.TryGet(nextModelKey, out var nextEntry))
        {
            reason = $"未知的零件型号：{nextModelKey}";
            return false;
        }
        // A13：Core 层一律拒绝跨种类换型号，不依赖界面下拉按种类过滤。
        if (part.Kind != nextEntry.Kind)
        {
            reason = $"型号“{nextModelKey}”属于{nextEntry.Kind}，不能替换当前{part.Kind}种类的零件";
            return false;
        }

        // 用临时型号做判定（CanAttach / IsInsertPart 读 part.ModelKey），finally 里原样还原，不泄漏改动。
        string oldKey = part.ModelKey;
        part.ModelKey = nextModelKey;
        try
        {
            if (part.Kind == PartKind.Mount && scene.OpticIn(part.Id) is { } optic &&
                MountSpecs.TryGet(nextModelKey, out var spec) && !MountSpecs.Accepts(spec, optic))
            {
                reason = MountSpecs.RejectReason(spec, optic) ?? "这个镜架装不下当前光学件";
                return false;
            }

            if (part.ParentId is not null)
            {
                var parent = scene.FindPart(part.ParentId);
                if (parent is null)
                {
                    reason = "当前的父零件不存在，不能换型号";
                    return false;
                }
                if (!CanAttach(scene, part, parent, out reason)) return false;
            }
            else if (!CanStandAlone(part))
            {
                reason = IsInsertPart(part)
                    ? InsertHostReason(part) + "（不能单独摆在桌面）"
                    : "这个型号不能单独摆在桌面";
                return false;
            }

            foreach (var child in scene.ChildrenOf(part.Id))
            {
                if (!CanAttach(scene, child, part, out reason)) return false;
            }

            reason = null;
            return true;
        }
        finally
        {
            part.ModelKey = oldKey;
        }
    }

    /// <summary>零件种类的中文名（提示语用）。</summary>
    public static string KindLabel(PartKind kind) => kind switch
    {
        PartKind.Base => "底座",
        PartKind.Holder => "接杆支架",
        PartKind.Post => "接杆",
        PartKind.Mount => "镜架",
        PartKind.Clamp => "压块",
        PartKind.Screw => "螺丝",
        _ => kind.ToString(),
    };
}
