using OpticalBench.Core.Catalog;
using OpticalBench.Core.Model;

namespace OpticalBench.Core.Assembly;

/// <summary>
/// 自由装配的规则：谁可以装到谁身上、每个位置只能装一个、怎么装上去 / 拆下来。
/// <para>
/// 装配链：底座 → 接杆支架（套筒）→ 接杆 → 镜架 → 光学件；压块挂在套筒或底座上，螺丝挂在压块上。
/// 装配不要求顺序——先摆什么都可以，拖到兼容的零件上就装上去。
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

    /// <summary>父零件的这个位置是否还空着（每种父子关系只允许装一个）。</summary>
    public static bool SlotFree(Scene scene, Part parent, Part child)
    {
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentNullException.ThrowIfNull(parent);
        ArgumentNullException.ThrowIfNull(child);

        // 同类子零件只能有一个（例如一个套筒里只能插一根接杆）。
        foreach (var other in scene.ChildrenOf(parent.Id))
        {
            if (ReferenceEquals(other, child)) continue;
            if (other.Kind == child.Kind) return false;
        }
        // 光学件：一个镜架只能装一件。
        if (child.Kind == PartKind.Mount && scene.OpticIn(parent.Id) is not null) return false;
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
        if (Array.IndexOf(AllowedParents(child.Kind).ToArray(), parent.Kind) < 0)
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
            reason = $"{KindLabel(parent.Kind)}上已经装了一个{KindLabel(child.Kind)}";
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
