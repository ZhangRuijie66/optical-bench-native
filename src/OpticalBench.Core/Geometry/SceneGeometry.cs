using System.Numerics;
using OpticalBench.Core.Assembly;
using OpticalBench.Core.Geometry;
using OpticalBench.Core.Model;
using OpticalBench.Core.Patterns;
using OpticalBench.Core.Render;

namespace OpticalBench.Core.Geometry;

/// <summary>每元件被光线击中的 plus/minus 次数，用于背光侧判定。</summary>
public readonly record struct HitSides(int Plus, int Minus);

/// <summary>场景几何构建选项。</summary>
public sealed class GeometryOptions
{
    public string? SelectedId { get; init; }

    /// <summary>额外高亮的实体 id（拖动装配时提示「松手会装到它上面」）。</summary>
    public string? HighlightId { get; init; }

    public bool IsDark { get; init; }
    public bool ShowIncidentRays { get; init; } = true;
    public bool ShowEmissionRays { get; init; } = true;

    /// <summary>是否生成光束体积网格（半透明锥台管）；默认开——「默认用光束而不是光线渲染」。光线仍由 AppendRays 叠加，由界面层决定。</summary>
    public bool ShowBeams { get; init; } = true;

    /// <summary>
    /// 光束包络（来自引擎 <c>TraceResult.Beams</c>）。为空表示没有光束——此时 Build 不生成任何光束网格。
    /// <see cref="ShowBeams"/> 为真时按 <see cref="ShowIncidentRays"/> / <see cref="ShowEmissionRays"/> 过滤后放样。
    /// </summary>
    public IReadOnlyList<Beam>? Beams { get; init; }

    /// <summary>每元件 id → plus/minus 命中计数；为空时按最近光源估计背光侧。</summary>
    public IReadOnlyDictionary<string, HitSides>? HitSides { get; init; }

    /// <summary>装配解析结果；为空时 <see cref="SceneGeometry.Build"/> 自己解析一次。</summary>
    public ResolvedScene? Resolved { get; init; }
}

/// <summary>
/// 把 Model 层场景转成 Render 层可直接绘制的纯 CPU 数据：
/// 元件本体 + 结构件 + 选中线框/台面光环 + 光线显示开关。
/// </summary>
public static class SceneGeometry
{
    private const float RayIntensityCutoff = 1e-3f;

    /// <summary>
    /// 构建渲染数据。<paramref name="cache"/> 为可选的几何 memo 缓存：传入后未变实体复用同一批
    /// 网格数组实例，渲染层按引用命中的 GPU 网格缓存不会被全量失效；不传时行为与旧版完全一致。
    /// 场景整体替换时应丢弃该缓存对象（或调用 <see cref="GeometryCache.Clear"/>）。
    /// </summary>
    public static RenderScene Build(Scene scene, GeometryOptions options, GeometryCache? cache = null)
    {
        ArgumentNullException.ThrowIfNull(scene);
        options ??= new GeometryOptions();

        var resolved = options.Resolved ?? AssemblyResolver.Resolve(scene);

        var result = new RenderScene
        {
            Table = scene.Table,
            SelectedTag = null,
            ShowIncidentRays = options.ShowIncidentRays,
            ShowEmissionRays = options.ShowEmissionRays,
        };

        var textures = PatternBinder.Build(scene);
        var selectedMeshes = new List<MeshPart>();
        var highlightMeshes = new List<MeshPart>();

        // ---- 零件（结构件 / 紧固件）----
        foreach (var part in scene.Parts)
        {
            if (!part.Visible) continue;
            var state = resolved.Part(part.Id);
            if (state is null) continue;

            // 镜架朝向跟随装在里面的光学件的背光侧；其余零件不受影响。
            int back = 1;
            if (state.OpticId is not null && options.HitSides is not null &&
                options.HitSides.TryGetValue(state.OpticId, out var partHits) &&
                partHits.Plus + partHits.Minus > 0)
                back = partHits.Plus >= partHits.Minus ? 1 : -1;

            var meshes = Cached(cache, "P|" + part.Id,
                () => GeometrySignature.Part(scene, resolved, part, options.IsDark, back),
                () => PartMeshes.Build(scene, resolved, part, options.IsDark, back));
            result.Meshes.AddRange(meshes);
            if (options.SelectedId is not null &&
                string.Equals(part.Id, options.SelectedId, StringComparison.Ordinal))
                selectedMeshes.AddRange(meshes);
            if (options.HighlightId is not null &&
                string.Equals(part.Id, options.HighlightId, StringComparison.Ordinal))
                highlightMeshes.AddRange(meshes);
        }

        // ---- 光学件：装进镜架的按解析位姿画；还没装的平躺在桌面上 ----
        foreach (var el in scene.Elements)
        {
            if (!el.Visible) continue;
            var state = resolved.Optic(el.Id);
            var texture = textures.TryGetValue(el.Id, out var tex) ? tex : null;

            IReadOnlyList<MeshPart> bodies;
            if (state?.Mounted == true)
            {
                // 装进镜架的元件按解析出的位姿画：镜架微调螺丝（俯仰 / 偏摆）、旋转台、滑环调焦都体现在这里面，
                // 而 el 自己存的仍是标称位姿（用户设的 + 螺丝增量）。
                var posed = el.Clone();
                posed.Pos = state.Pos;
                posed.Yaw = state.Yaw;
                posed.Pitch = state.Pitch;
                posed.Roll = state.Roll;
                posed.FaceBase = state.FaceBase;
                int back = ResolveBackSide(posed, options, resolved.TraceScene);
                bodies = Cached(cache, "E|" + el.Id,
                    () => GeometrySignature.Element(posed, state, options.IsDark, back, texture),
                    () => ElementMeshes.Build(posed, options.IsDark, back, texture));
            }
            else
            {
                // 没装上镜架：平放在桌面上（光轴朝上），最低点落在台面。
                var clone = el.Clone();
                clone.Pos = new Vector3(el.Pos.X, el.Pos.Y, 0f);
                clone.Yaw = 0;
                clone.Pitch = -90;
                clone.Roll = 0;
                bodies = Cached(cache, "E|" + el.Id,
                    () => GeometrySignature.Element(clone, state, options.IsDark, 1, texture),
                    () => PartMeshes.RestOnTable(ElementMeshes.Build(clone, options.IsDark, 1, texture)));
            }

            result.Meshes.AddRange(bodies);

            if (options.SelectedId is not null &&
                string.Equals(el.Id, options.SelectedId, StringComparison.Ordinal))
            {
                result.SelectedTag = el.Id;
                selectedMeshes.AddRange(bodies);
            }
            if (options.HighlightId is not null &&
                string.Equals(el.Id, options.HighlightId, StringComparison.Ordinal))
                highlightMeshes.AddRange(bodies);
        }

        // 选中 / 拖动目标高亮：只把 Tag 交给渲染层，由它做「物体自身发光 + 外圈柔光」的辉光（bloom）；
        // 不再生成特征边线框（Outlines）与台面红圈（Rings）——那两种叠层又乱又挡住零件本体。
        if (options.SelectedId is not null && selectedMeshes.Count > 0)
            result.SelectedTag = options.SelectedId;
        if (options.HighlightId is not null && highlightMeshes.Count > 0)
            result.HighlightTag = options.HighlightId;

        // 光束体积网格：ShowBeams 为真且拿到光束包络时生成；
        // 按 Beam.IsEmission 过滤（入射光 / 出射光开关与光线共用同一组开关）。
        if (options.ShowBeams && options.Beams is { Count: > 0 })
        {
            // 逐条光束缓存：Key + 截面序列 + 主题 + 台面规格不变就复用同一批数组。
            // 按 BeamMeshes.Build 的原口径逐条调用，输出顺序与一次性构建完全相同。
            for (int i = 0; i < options.Beams.Count; i++)
            {
                var beam = options.Beams[i];
                if (beam is null) continue;
                if (beam.IsEmission ? options.ShowEmissionRays : options.ShowIncidentRays)
                {
                    var meshes = Cached(cache, "B|" + beam.Key + "|" + i,
                        () => GeometrySignature.Beam(beam, options.IsDark, scene.Table),
                        () => BeamMeshes.Build([beam], options.IsDark, scene.Table));
                    result.Meshes.AddRange(meshes);
                }
            }
        }

        return result;
    }

    /// <summary>不传缓存时直接构建；传缓存时签名命中则复用上一次的数组实例。</summary>
    private static IReadOnlyList<MeshPart> Cached(GeometryCache? cache, string key, Func<string> signature,
        Func<IReadOnlyList<MeshPart>> build)
    {
        if (cache is null) return build();
        var sig = signature();
        var hit = cache.Get(key, sig);
        if (hit is not null) return hit;
        var meshes = build();
        cache.Put(key, sig, meshes);
        return meshes;
    }

    /// <summary>把追迹折线拆成线段；强度 &lt; 1e-3 的段丢弃。</summary>
    public static void AppendRays(RenderScene target, IEnumerable<RayPolyline> rays)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(rays);
        foreach (var polyline in rays)
        {
            var points = polyline.Points;
            if (points is null || points.Length < 2) continue;
            if (!(polyline.Intensity >= RayIntensityCutoff)) continue;
            for (int i = 0; i + 1 < points.Length; i++)
                target.Rays.Add(new RaySegment(points[i], points[i + 1],
                    polyline.Color, polyline.Intensity, polyline.IsEmission));
        }
    }

    /// <summary>website backSide：命中统计优先，否则按最近光源与元件法向估计。</summary>
    private static int ResolveBackSide(OpticalElement el, GeometryOptions options, Scene traced)
    {
        if (options.HitSides is not null && options.HitSides.TryGetValue(el.Id, out var hits)
            && hits.Plus + hits.Minus > 0)
            return hits.Plus >= hits.Minus ? 1 : -1;

        OpticalElement? nearest = null;
        double best = double.PositiveInfinity;
        foreach (var src in traced.Sources)
        {
            if (!src.Visible) continue;
            var dd = (el.Pos - src.Pos).LengthSquared();
            if (dd < best) { best = dd; nearest = src; }
        }
        if (nearest is null) return 1;
        var w = ElementBasis.Of(el).W;
        return Vector3.Dot(el.Pos - nearest.Pos, w) >= 0 ? 1 : -1;
    }

}
