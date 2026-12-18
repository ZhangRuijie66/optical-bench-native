using OpticalBench.Core.Model;

namespace OpticalBench.Core.Assembly;

/// <summary>
/// 同轴接杆：多条「接杆 → 镜架 → 光学件」装配体共用一条光轴，高度联动。
/// <para>
/// 规则：当前已经同高（±<see cref="SameHeightTolerance"/> mm）的光学件算「同轴同伴」——
/// 调其中任意一条装配体的高度，同组的一起调到同一高度；新装到接杆上的光学件，
/// 自动对齐到其余已追迹光学件的共同光轴高度（众数高度）。
/// 接杆支架的锁紧螺丝拧着时那条装配体锁死，不参与联动。
/// </para>
/// </summary>
public static class CoaxialAxis
{
    /// <summary>多高以内算「同高 / 同轴」（mm）。</summary>
    public const double SameHeightTolerance = 0.05;

    /// <summary>某个已追迹光学件所在装配体的接杆 id；不在接杆上时返回 null。</summary>
    public static string? PostIdOfOptic(Scene scene, ResolvedOptic optic)
    {
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentNullException.ThrowIfNull(optic);
        if (optic.MountPartId is null) return null;
        var mount = scene.FindPart(optic.MountPartId);
        var post = mount?.ParentId is null ? null : scene.FindPart(mount.ParentId);
        return post?.Kind == PartKind.Post ? post.Id : null;
    }

    /// <summary>
    /// 当前「共同光轴高度」：其余已追迹光学件里出现最多的那个高度（按 0.01 mm 取整）；
    /// 一个都没有时返回 null。
    /// </summary>
    public static double? CommonAxisZ(Scene scene, ResolvedScene resolved, string? excludeElementId = null)
    {
        ArgumentNullException.ThrowIfNull(resolved);
        var heights = resolved.Optics.Values
            .Where(o => o.Traced && !string.Equals(o.Id, excludeElementId, StringComparison.Ordinal))
            .Select(o => Math.Round(o.Pos.Z, 2))
            .ToList();
        if (heights.Count == 0) return null;

        // 众数优先；并列时取离中位数更近的那个（都近时取较小的高度）。
        double median = heights.OrderBy(h => h).ElementAt(heights.Count / 2);
        var best = heights.GroupBy(h => h)
            .OrderByDescending(g => g.Count())
            .ThenBy(g => Math.Abs(g.Key - median))
            .ThenBy(g => g.Key)
            .First();
        return best.Key;
    }

    /// <summary>与这个光学件当前同高的其他已追迹光学件（同轴同伴，不含它自己）。</summary>
    public static IReadOnlyList<string> Peers(Scene scene, ResolvedScene resolved, string elementId,
        double tolerance = SameHeightTolerance)
    {
        ArgumentNullException.ThrowIfNull(resolved);
        var me = resolved.Optic(elementId);
        if (me is null || !me.Traced) return [];
        return resolved.Optics.Values
            .Where(o => o.Traced && !string.Equals(o.Id, elementId, StringComparison.Ordinal) &&
                        Math.Abs(o.Pos.Z - me.Pos.Z) <= tolerance)
            .Select(o => o.Id)
            .ToArray();
    }

    /// <summary>
    /// 把某个已装到接杆上的光学件调到 targetZ（实际值受接杆滑动范围钳制）；
    /// 原本与它同轴（同高）的同伴一起调到同一个高度。返回实际生效的高度。
    /// </summary>
    public static double SetHeight(Scene scene, ResolvedScene resolved, string elementId, double targetZ)
    {
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentNullException.ThrowIfNull(resolved);

        var me = resolved.Optic(elementId);
        if (me is null || !me.Traced) return AssemblyResolver.SetOpticHeight(scene, resolved, elementId, targetZ);

        var peers = Peers(scene, resolved, elementId);
        double actual = AssemblyResolver.SetOpticHeight(scene, resolved, elementId, targetZ);
        foreach (var peer in peers) AssemblyResolver.SetOpticHeight(scene, resolved, peer, actual);
        return actual;
    }

    /// <summary>同轴联动的高度步进（PageUp / PageDown、浮动条、键盘）。</summary>
    public static double StepHeight(Scene scene, ResolvedScene resolved, string elementId, double delta)
    {
        ArgumentNullException.ThrowIfNull(resolved);
        var me = resolved.Optic(elementId);
        if (me is null || !me.Traced) return me?.Pos.Z ?? 0d;
        return SetHeight(scene, resolved, elementId, me.Pos.Z + delta);
    }

    /// <summary>
    /// 直接改接杆的插入深度（属性面板选中的是接杆本身）：同样联动同轴同伴。
    /// 返回实际生效的插入深度。
    /// </summary>
    public static double SetPostSlide(Scene scene, ResolvedScene resolved, string postId, double slide)
    {
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentNullException.ThrowIfNull(resolved);

        string? opticId = null;
        foreach (var o in resolved.Optics.Values)
        {
            if (!o.Traced) continue;
            if (string.Equals(PostIdOfOptic(scene, o), postId, StringComparison.Ordinal)) { opticId = o.Id; break; }
        }

        var peers = opticId is null ? [] : Peers(scene, resolved, opticId);
        double actualSlide = AssemblyResolver.SetPostSlide(scene, resolved, postId, slide);
        if (opticId is null || peers.Count == 0) return actualSlide;

        var after = AssemblyResolver.Resolve(scene);
        double newZ = after.Optic(opticId)!.Pos.Z;
        foreach (var peer in peers) AssemblyResolver.SetOpticHeight(scene, after, peer, newZ);
        return actualSlide;
    }

    /// <summary>接杆插入深度步进（同轴联动）。</summary>
    public static double StepPostSlide(Scene scene, ResolvedScene resolved, string postId, double delta)
    {
        ArgumentNullException.ThrowIfNull(resolved);
        var post = scene.FindPart(postId);
        var state = resolved.Part(postId);
        if (post is null || state is null) return 0d;
        double current = post.Params.Contains("slide") ? post.GetDouble("slide") : state.Slide;
        return SetPostSlide(scene, resolved, postId, current + delta);
    }

    /// <summary>
    /// 新装到接杆上的光学件自动对齐到其余元件的共同光轴高度。
    /// 没有其他已追迹光学件时不动，返回 false；对不上（超出滑动范围或被锁住）也返回 false。
    /// </summary>
    public static bool SnapToCommonAxis(Scene scene, ResolvedScene resolved, string elementId)
    {
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentNullException.ThrowIfNull(resolved);

        var me = resolved.Optic(elementId);
        if (me is null || !me.Traced) return false;
        var common = CommonAxisZ(scene, resolved, elementId);
        if (common is null) return false;
        double actual = AssemblyResolver.SetOpticHeight(scene, resolved, elementId, common.Value);
        return Math.Abs(actual - common.Value) <= SameHeightTolerance;
    }
}
