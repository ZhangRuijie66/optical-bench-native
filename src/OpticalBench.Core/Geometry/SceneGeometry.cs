using System.Numerics;
using OpticalBench.Core.Assembly;
using OpticalBench.Core.Geometry;
using OpticalBench.Core.Model;
using OpticalBench.Core.Patterns;
using OpticalBench.Core.Render;
using OpticalBench.Core.Theme;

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
    private const float FeatureAngleDeg = 30f;

    public static RenderScene Build(Scene scene, GeometryOptions options)
    {
        ArgumentNullException.ThrowIfNull(scene);
        options ??= new GeometryOptions();

        var resolved = options.Resolved ?? AssemblyResolver.Resolve(scene);

        var result = new RenderScene
        {
            Table = TableSpec.Default,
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

            var meshes = PartMeshes.Build(scene, resolved, part, options.IsDark, back);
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
                bodies = ElementMeshes.Build(posed, options.IsDark, back, texture);
            }
            else
            {
                // 没装上镜架：平放在桌面上（光轴朝上），最低点落在台面。
                var clone = el.Clone();
                clone.Pos = new Vector3(el.Pos.X, el.Pos.Y, 0f);
                clone.Yaw = 0;
                clone.Pitch = -90;
                clone.Roll = 0;
                bodies = PartMeshes.RestOnTable(ElementMeshes.Build(clone, options.IsDark, 1, texture));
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

        if (options.SelectedId is not null && selectedMeshes.Count > 0)
        {
            result.SelectedTag = options.SelectedId;
            result.Outlines.AddRange(ExtractFeatureEdges(selectedMeshes));

            var selectedElement = scene.FindById(options.SelectedId);
            Vector3 center = selectedElement is not null
                ? selectedElement.Pos
                : resolved.Part(options.SelectedId)?.Axis ?? Vector3.Zero;
            result.Rings.Add(BuildGroundRing(center, selectedMeshes, options.IsDark));
        }

        if (options.HighlightId is not null && highlightMeshes.Count > 0)
        {
            result.Outlines.AddRange(ExtractFeatureEdges(highlightMeshes));
            var highlightElement = scene.FindById(options.HighlightId);
            Vector3 highlightCenter = highlightElement is not null
                ? highlightElement.Pos
                : resolved.Part(options.HighlightId)?.Axis ?? Vector3.Zero;
            result.Rings.Add(BuildGroundRing(highlightCenter, highlightMeshes, options.IsDark));
        }

        // 光束体积网格：ShowBeams 为真且拿到光束包络时生成；
        // 按 Beam.IsEmission 过滤（入射光 / 出射光开关与光线共用同一组开关）。
        if (options.ShowBeams && options.Beams is { Count: > 0 })
        {
            var visibleBeams = new List<Beam>(options.Beams.Count);
            foreach (var beam in options.Beams)
            {
                if (beam is null) continue;
                if (beam.IsEmission ? options.ShowEmissionRays : options.ShowIncidentRays)
                    visibleBeams.Add(beam);
            }
            if (visibleBeams.Count > 0)
                result.Meshes.AddRange(BeamMeshes.Build(visibleBeams, options.IsDark));
        }

        return result;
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

    /// <summary>特征边：相邻三角面法线夹角 &gt; 30° 的边。</summary>
    private static List<OutlineSegment> ExtractFeatureEdges(IEnumerable<MeshPart> meshes)
    {
        var faces = new Dictionary<string, (Vector3 A, Vector3 B, Vector3 Normal)>();
        var sharp = new HashSet<string>();
        var threshold = MathF.Cos(FeatureAngleDeg * MathF.PI / 180f);

        foreach (var part in meshes)
        {
            var pos = part.Positions;
            var idx = part.Indices;
            for (int i = 0; i + 2 < idx.Length; i += 3)
            {
                int ia = (int)idx[i], ib = (int)idx[i + 1], ic = (int)idx[i + 2];
                if ((uint)ia >= (uint)pos.Length || (uint)ib >= (uint)pos.Length || (uint)ic >= (uint)pos.Length)
                    continue;
                var a = pos[ia]; var b = pos[ib]; var c = pos[ic];
                var n = Vector3.Cross(b - a, c - a);
                if (n.LengthSquared() < 1e-12f) continue;
                n = Vector3.Normalize(n);

                foreach (var (p, q) in new[] { (a, b), (b, c), (c, a) })
                {
                    var key = EdgeKeyOf(p, q);
                    if (faces.TryGetValue(key, out var other))
                    {
                        if (MathF.Abs(Vector3.Dot(n, other.Normal)) < threshold)
                        {
                            sharp.Add(key);
                            faces.Remove(key);
                        }
                    }
                    else
                    {
                        faces[key] = (p, q, n);
                    }
                }
            }
        }

        var result = new List<OutlineSegment>(sharp.Count);
        foreach (var key in sharp)
        {
            if (faces.TryGetValue(key, out var edge))
                result.Add(new OutlineSegment(edge.A, edge.B));
            // 已被移除的重复边用 key 还原端点（见下方 EdgeKeyOf 的自反性质）
            else result.Add(new OutlineSegment(EdgeStart(key), EdgeEnd(key)));
        }
        return result;
    }

    private static Vector3 Quantize(Vector3 v) => new(
        MathF.Round(v.X, 3), MathF.Round(v.Y, 3), MathF.Round(v.Z, 3));

    private static string Format(Vector3 v) =>
        $"{Quantize(v).X:0.000},{Quantize(v).Y:0.000},{Quantize(v).Z:0.000}";

    private static string EdgeKeyOf(Vector3 p, Vector3 q)
    {
        var a = Format(p); var b = Format(q);
        return string.CompareOrdinal(a, b) <= 0 ? a + "|" + b : b + "|" + a;
    }

    private static Vector3 EdgeStart(string key)
    {
        var s = key.AsSpan(0, key.IndexOf('|'));
        var parts = s.ToString().Split(',');
        return new Vector3(float.Parse(parts[0]), float.Parse(parts[1]), float.Parse(parts[2]));
    }

    private static Vector3 EdgeEnd(string key)
    {
        var s = key.AsSpan(key.IndexOf('|') + 1);
        var parts = s.ToString().Split(',');
        return new Vector3(float.Parse(parts[0]), float.Parse(parts[1]), float.Parse(parts[2]));
    }

    private static GroundRing BuildGroundRing(Vector3 center, IReadOnlyList<MeshPart> parts, bool dark)
    {
        float minX = float.PositiveInfinity, maxX = float.NegativeInfinity;
        float minY = float.PositiveInfinity, maxY = float.NegativeInfinity;
        foreach (var part in parts)
            foreach (var p in part.Positions)
            {
                minX = MathF.Min(minX, p.X); maxX = MathF.Max(maxX, p.X);
                minY = MathF.Min(minY, p.Y); maxY = MathF.Max(maxY, p.Y);
            }
        float radius = float.IsPositiveInfinity(minX)
            ? 12f
            : MathF.Max(maxX - minX, maxY - minY) * 0.5f + 6f;
        return new GroundRing(new Vector3(center.X, center.Y, 0.8f), radius,
            ScenePalette.Get("SelectionOutline", dark));
    }
}
