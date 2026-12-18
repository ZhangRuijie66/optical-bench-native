using System.Numerics;
using OpticalBench.Core.Catalog;
using OpticalBench.Core.Model;

namespace OpticalBench.Core.Assembly;

/// <summary>
/// 把光学件直接放到一根还没装镜架的接杆上：自动配一个合适的镜架装上，再把光学件装进这个镜架。
/// <para>
/// 拖放时光学件找不到现成镜架可落，就落到空接杆上走这条捷径：
/// 激光 / 其他光源 → 光源壳体托架（HOUSING）、透镜 → SM1/SM2 透镜套管（口径决定）或 LMR 透镜座、
/// 平面镜 / 分束镜 → KM 运动学镜架、棱镜 → 棱镜平台、光屏 / 样品 → 夹持座……
/// 型号映射与旧模型转换同一套（<see cref="LegacyAssembly.MountKeyFor"/>），保证与预设里的装配一致。
/// </para>
/// </summary>
public static class AutoMount
{
    /// <summary>这个光学件的默认镜架型号（装不下时返回 null）。</summary>
    public static string? DefaultMountKeyFor(OpticalElement element)
    {
        ArgumentNullException.ThrowIfNull(element);
        string key = LegacyAssembly.MountKeyFor(element);
        return MountSpecs.TryGet(key, out var spec) && MountSpecs.Accepts(spec, element) ? key : null;
    }

    /// <summary>拖动光学件时，附近有没有「还没装镜架、且能配上默认镜架」的空接杆可落。</summary>
    public static string? FindBarePostTarget(Scene scene, ResolvedScene resolved, string elementId,
        Vector3 dropWorld, double threshold = 45d)
    {
        ArgumentNullException.ThrowIfNull(scene);
        var element = scene.FindById(elementId);
        return element is null ? null : FindBarePostTarget(scene, resolved, element, dropWorld, threshold);
    }

    /// <summary>同上，但直接给光学件对象（从元件库拖出的探针光学件，还没放进场景）。</summary>
    public static string? FindBarePostTarget(Scene scene, ResolvedScene resolved, OpticalElement element,
        Vector3 dropWorld, double threshold = 45d)
    {
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentNullException.ThrowIfNull(resolved);
        ArgumentNullException.ThrowIfNull(element);
        if (element.MountPartId is not null) return null;
        if (DefaultMountKeyFor(element) is null) return null;

        string? best = null;
        double bestDistance = double.PositiveInfinity;
        foreach (var post in scene.Parts)
        {
            if (post.Kind != PartKind.Post || !post.Visible) continue;
            if (scene.ChildrenOf(post.Id).Any(p => p.Kind == PartKind.Mount)) continue;
            var state = resolved.Part(post.Id);
            if (state is null) continue;
            double dx = state.Axis.X - dropWorld.X, dy = state.Axis.Y - dropWorld.Y;
            double distance = Math.Sqrt(dx * dx + dy * dy);
            if (distance > threshold || distance >= bestDistance) continue;
            bestDistance = distance;
            best = post.Id;
        }
        return best;
    }

    /// <summary>
    /// 把光学件装到空接杆上：新建默认镜架 → 镜架装到接杆 → 光学件装进镜架。
    /// 返回新建的镜架（失败返回 null，不改场景）。
    /// </summary>
    public static Part? TryMountOnPost(Scene scene, string elementId, string postId)
    {
        ArgumentNullException.ThrowIfNull(scene);
        var element = scene.FindById(elementId);
        var post = scene.FindPart(postId);
        if (element is null || post is null || element.MountPartId is not null) return null;
        if (post.Kind != PartKind.Post) return null;
        if (scene.ChildrenOf(postId).Any(p => p.Kind == PartKind.Mount)) return null;

        string? key = DefaultMountKeyFor(element);
        if (key is null) return null;

        var mount = PartLibrary.Create(key, scene);
        mount.Pos = new Vector3(post.Pos.X, post.Pos.Y, 0f);
        scene.AddPart(mount);
        if (!AssemblyRules.CanAttach(scene, mount, post, out _))
        {
            scene.RemovePart(mount.Id);
            return null;
        }
        AssemblyRules.Attach(mount, post);
        AssemblyRules.MountOptic(element, mount);
        return mount;
    }
}
