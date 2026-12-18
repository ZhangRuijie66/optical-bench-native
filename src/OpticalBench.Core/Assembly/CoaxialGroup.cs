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
            if (scene.FindPart(rid) is { } root) root.Params.Remove(ParamKey);
        return roots.Count;
    }

    /// <summary>新组号。</summary>
    public static string NewGroupId() => "ag" + Guid.NewGuid().ToString("N")[..8];
}
