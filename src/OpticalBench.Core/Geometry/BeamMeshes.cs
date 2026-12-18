using System.Numerics;
using OpticalBench.Core.Render;
using OpticalBench.Core.Theme;

namespace OpticalBench.Core.Geometry;

/// <summary>
/// 光束体积网格：把 <see cref="Beam"/> 的相邻两个 <see cref="BeamSection"/> 放样成
/// 20 边锥台管（<see cref="MaterialKind.Beam"/>，半透明、不受光），并按台面外包盒裁剪。
/// 只生成几何；入射/出射过滤由调用方（<see cref="SceneGeometry.Build"/>）完成。
/// </summary>
public static class BeamMeshes
{
    /// <summary>锥台圆周分段数。</summary>
    private const int Sides = 20;

    /// <summary>半径小于该值的截面视为退化到一点（会聚焦点），该端环收成一个顶点。</summary>
    private const float DegenerateRadius = 1e-3f;

    /// <summary>强度低于该值的截面段直接跳过（两端都低于该值才算）。</summary>
    private const float IntensityCutoff = 1e-3f;

    /// <summary>
    /// 台面包围盒外扩 60 mm 的裁剪盒（随台面尺寸走：默认 1200×800 → X∈[-660,660]、Y∈[-460,460]；
    /// Z∈[-60, 700] 固定）。超出的逃逸段被截断。
    /// </summary>
    private static (Vector3 Min, Vector3 Max) ClipBox(TableSpec table) =>
        (new Vector3(-table.SizeX * 0.5f - 60f, -table.SizeY * 0.5f - 60f, -60f),
         new Vector3(table.SizeX * 0.5f + 60f, table.SizeY * 0.5f + 60f, 700f));
    /// <summary>
    /// 把一帧的所有光束放样为锥台管网格：每条 beam 的每个相邻截面段各出一个
    /// <see cref="MeshPart"/>（按该段平均强度决定不透明度，逐段变暗）。
    /// <paramref name="isDark"/> 深色主题下渲染层用**加法混合**，同样的不透明度会明显更亮
    /// （实测会把透镜、光屏冲白），因此深色主题把不透明度整体乘 0.55；浅色主题是普通混合，保持原值。
    /// </summary>
    public static IReadOnlyList<MeshPart> Build(IReadOnlyList<Beam> beams, bool isDark, TableSpec? table = null)
    {
        ArgumentNullException.ThrowIfNull(beams);
        var result = new List<MeshPart>();
        var (clipMin, clipMax) = ClipBox(table ?? TableSpec.Default);

        foreach (var beam in beams)
        {
            if (beam is null) continue;
            var sections = beam.Sections;
            if (sections is null || sections.Count < 2) continue;

            for (int i = 0; i + 1 < sections.Count; i++)
            {
                var a = sections[i];
                var b = sections[i + 1];

                // 两端强度都 < 1e-3 的段直接跳过。
                if (a.Intensity < IntensityCutoff && b.Intensity < IntensityCutoff) continue;

                // 裁剪到台面外扩盒：完全在盒外则丢弃；跨盒则在出盒处线性插值出新截面。
                if (!ClipSegment(ref a, ref b, clipMin, clipMax)) continue;

                var part = BuildFrustum(a, b, beam.Color, isDark);
                if (part is not null) result.Add(part);
            }
        }
        return result;
    }

    /// <summary>
    /// 不透明度：clamp(0.12 + 0.78 * I^0.6, 0, 1) × 主题系数。I 为截面段的平均强度。
    /// 深色主题（加法混合）系数 0.55，浅色主题（普通混合）系数 1。
    /// </summary>
    private static float Opacity(float intensity, bool isDark)
    {
        float i = Math.Clamp(intensity, 0f, 1f);
        float baseOpacity = 0.12f + 0.78f * MathF.Pow(i, 0.6f);
        return Math.Clamp(baseOpacity * (isDark ? 0.55f : 1f), 0f, 1f);
    }

    // ============================================================================================
    // 裁剪：台面包围盒外扩 60 mm
    // ============================================================================================

    private static bool InBox(Vector3 p, Vector3 lo, Vector3 hi) =>
        p.X >= lo.X && p.X <= hi.X &&
        p.Y >= lo.Y && p.Y <= hi.Y &&
        p.Z >= lo.Z && p.Z <= hi.Z;

    /// <summary>
    /// 把截面段 a→b 裁到裁剪盒。返回 false 表示该段没有留在盒内的部分。
    /// 若某端在盒外，就沿 a→b 求出出盒处参数 t，并在线性插值出新的截面（圆心、半径、强度同一 t 插值）后截断。
    /// </summary>
    private static bool ClipSegment(ref BeamSection a, ref BeamSection b, Vector3 lo, Vector3 hi)
    {
        bool aIn = InBox(a.Center, lo, hi), bIn = InBox(b.Center, lo, hi);
        if (aIn && bIn) return true;

        if (aIn && !bIn)
        {
            // a 在内、b 在外：求出盒参数 t，把 b 截到出盒处。
            if (TryRayExit(a.Center, b.Center, out float t, lo, hi))
            {
                b = LerpSection(a, b, t);
                return true;
            }
            return false; // a 恰在边界、立即出盒 → 没有留在盒内的段
        }

        if (!aIn && bIn)
        {
            // a 在外、b 在内：从 b 反向求出盒参数 u（相对 b→a），把 a 截到入盒处。
            if (TryRayExit(b.Center, a.Center, out float u, lo, hi))
            {
                a = LerpSection(b, a, u);
                return true;
            }
            return false;
        }

        // 两端都在盒外：看线段是否穿过盒子，穿过则取区间 [t0, t1] 的插值截面。
        if (TryIntersectBox(a.Center, b.Center, out float t0, out float t1, lo, hi))
        {
            var na = LerpSection(a, b, t0);
            var nb = LerpSection(a, b, t1);
            a = na; b = nb;
            return true;
        }
        return false;
    }

    /// <summary>从盒内点 inside 沿方向 toward 出盒；返回出盒处的参数 t ∈ (0,1]（相对 inside→toward）。</summary>
    private static bool TryRayExit(Vector3 inside, Vector3 toward, out float t, Vector3 lo, Vector3 hi)
    {
        t = 1f;
        var d = toward - inside;
        for (int axis = 0; axis < 3; axis++)
        {
            float o = axis == 0 ? inside.X : axis == 1 ? inside.Y : inside.Z;
            float dd = axis == 0 ? d.X : axis == 1 ? d.Y : d.Z;
            float loA = axis == 0 ? lo.X : axis == 1 ? lo.Y : lo.Z;
            float hiA = axis == 0 ? hi.X : axis == 1 ? hi.Y : hi.Z;
            if (MathF.Abs(dd) < 1e-12f) continue;
            float bound = dd > 0 ? hiA : loA;
            float tt = (bound - o) / dd;
            if (tt < t) t = tt;
        }
        t = Math.Clamp(t, 0f, 1f);
        return t > 1e-6f;
    }

    /// <summary>线段 a→b 与轴对齐盒求交（slab 法），返回参数区间 [t0,t1] ∩ [0,1]；无交返回 false。</summary>
    private static bool TryIntersectBox(Vector3 a, Vector3 b, out float t0, out float t1, Vector3 lo, Vector3 hi)
    {
        t0 = 0f; t1 = 1f;
        var d = b - a;
        for (int axis = 0; axis < 3; axis++)
        {
            float o = axis == 0 ? a.X : axis == 1 ? a.Y : a.Z;
            float dd = axis == 0 ? d.X : axis == 1 ? d.Y : d.Z;
            float loA = axis == 0 ? lo.X : axis == 1 ? lo.Y : lo.Z;
            float hiA = axis == 0 ? hi.X : axis == 1 ? hi.Y : hi.Z;
            if (MathF.Abs(dd) < 1e-12f)
            {
                if (o < loA || o > hiA) return false;
                continue;
            }
            float ta = (loA - o) / dd;
            float tb = (hiA - o) / dd;
            if (ta > tb) (ta, tb) = (tb, ta);
            if (ta > t0) t0 = ta;
            if (tb < t1) t1 = tb;
            if (t0 > t1) return false;
        }
        return t1 >= t0;
    }

    /// <summary>在线段 p→q 上取参数 t 处的插值截面（圆心、半径、强度都线性插值）。</summary>
    private static BeamSection LerpSection(BeamSection p, BeamSection q, float t) =>
        new(Vector3.Lerp(p.Center, q.Center, t),
            p.Radius + (q.Radius - p.Radius) * t,
            p.Intensity + (q.Intensity - p.Intensity) * t);

    // ============================================================================================
    // 放样：20 边锥台管
    // ============================================================================================

    /// <summary>
    /// 相邻截面 a（近端）→ b（远端）放样成一个锥台管；长度≈0 或两端都退化时返回 null。
    /// 圆周顶点数：环在轴上（半径 ≥ 1e-3）时每角一个顶点（20 个）；退化端只放 1 个中心顶点，
    /// 形成锥面扇形，保证"会聚焦点"处收束到一个真正的点而不是一个小圆环。
    /// </summary>
    private static MeshPart? BuildFrustum(BeamSection a, BeamSection b, SceneColor color, bool isDark)
    {
        var dir = b.Center - a.Center;
        float length = dir.Length();
        if (length < 1e-6f) return null;
        var axis = dir / length;

        bool aPoint = a.Radius < DegenerateRadius;
        bool bPoint = b.Radius < DegenerateRadius;
        if (aPoint && bPoint) return null;

        float ra = aPoint ? 0f : a.Radius;
        float rb = bPoint ? 0f : b.Radius;
        float slope = (rb - ra) / length; // dr/dz

        var (u, v) = BuildBasis(axis);

        float intensity = 0.5f * (a.Intensity + b.Intensity);
        var material = new MaterialSpec(MaterialKind.Beam, color, Opacity: Opacity(intensity, isDark));

        var pos = new List<Vector3>(Sides * 2 + 1);
        var nrm = new List<Vector3>(Sides * 2 + 1);
        var idx = new List<uint>(Sides * 6);

        // 非退化端的环形顶点：先 A 环（或 B 环）各 20 个。
        uint aBase = 0, bBase = 0;
        if (!aPoint)
        {
            aBase = (uint)pos.Count;
            for (int i = 0; i < Sides; i++)
            {
                float ang = MathF.Tau * i / Sides;
                var radial = u * MathF.Cos(ang) + v * MathF.Sin(ang);
                pos.Add(a.Center + radial * ra);
                // 侧面法线：径向 + 轴向斜率分量（法线朝外）。
                nrm.Add(Vector3.Normalize(radial - axis * slope));
            }
        }
        if (!bPoint)
        {
            bBase = (uint)pos.Count;
            for (int i = 0; i < Sides; i++)
            {
                float ang = MathF.Tau * i / Sides;
                var radial = u * MathF.Cos(ang) + v * MathF.Sin(ang);
                pos.Add(b.Center + radial * rb);
                nrm.Add(Vector3.Normalize(radial - axis * slope));
            }
        }

        if (!aPoint && !bPoint)
        {
            // 标准锥台：每对相邻角 (i, i+1) 构成一个四边形 → 两个三角。
            // 绕序取「从外侧看逆时针」，渲染层 FrontCounterClockwise=false（顺时针正面）。
            for (int i = 0; i < Sides; i++)
            {
                int j = (i + 1) % Sides;
                uint ai = aBase + (uint)i, aj = aBase + (uint)j;
                uint bi = bBase + (uint)i, bj = bBase + (uint)j;
                AddOutwardTri(idx, pos, nrm, ai, aj, bj);
                AddOutwardTri(idx, pos, nrm, ai, bj, bi);
            }
        }
        else
        {
            // 一端退化为点：中心顶点 + 环 → 扇形锥面（真正的会聚/发散锥）。
            // 尖端顶点没有唯一的径向方向：用「环法线均值」近似（平滑着色时锥面连续）。
            uint tipIndex = (uint)pos.Count;
            Vector3 tipPos = aPoint ? a.Center : b.Center;
            pos.Add(tipPos);
            Vector3 tipNormal = Vector3.Zero;
            for (uint k = 0; k < Sides; k++) tipNormal += nrm[(int)((aPoint ? bBase : aBase) + k)];
            if (tipNormal.LengthSquared() < 1e-12f) tipNormal = axis;
            nrm.Add(Vector3.Normalize(tipNormal));
            uint ringBase = aPoint ? bBase : aBase;
            bool tipAtStart = aPoint;

            for (int i = 0; i < Sides; i++)
            {
                int j = (i + 1) % Sides;
                uint ri = ringBase + (uint)i, rj = ringBase + (uint)j;
                if (tipAtStart)
                {
                    // tip → ring i → ring j ：近端是点，远端是环
                    AddOutwardTri(idx, pos, nrm, tipIndex, ri, rj);
                }
                else
                {
                    AddOutwardTri(idx, pos, nrm, ri, tipIndex, rj);
                }
            }
        }

        return new MeshPart
        {
            Tag = "beam",
            Positions = pos.ToArray(),
            Normals = nrm.ToArray(),
            Indices = idx.ToArray(),
            Material = material,
            IsBody = false,
            IsPickable = false,
        };
    }

    /// <summary>加一个三角形，并保证其绕序使正面朝外（法线与顶点法线方向一致）。</summary>
    private static void AddOutwardTri(List<uint> idx, List<Vector3> pos, List<Vector3> nrm,
        uint a, uint b, uint c)
    {
        var pa = pos[(int)a]; var pb = pos[(int)b]; var pc = pos[(int)c];
        var geometric = Vector3.Cross(pb - pa, pc - pa);
        var reference = nrm[(int)a] + nrm[(int)b] + nrm[(int)c];
        if (reference.LengthSquared() < 1e-12f) reference = geometric;
        bool flip = Vector3.Dot(geometric, reference) > 0f; // 当前绕序给出朝内 → 翻转
        if (flip) (b, c) = (c, b);
        idx.Add(a); idx.Add(b); idx.Add(c);
    }

    /// <summary>给轴方向求一个正交基：不与轴平行的参考向量投影。</summary>
    private static (Vector3 U, Vector3 V) BuildBasis(Vector3 axis)
    {
        var refVec = MathF.Abs(axis.Z) < 0.9f ? Vector3.UnitZ : Vector3.UnitX;
        var u = Vector3.Normalize(Vector3.Cross(axis, refVec));
        var v = Vector3.Cross(axis, u);
        return (u, v);
    }
}
