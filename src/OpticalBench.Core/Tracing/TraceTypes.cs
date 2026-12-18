using System.Numerics;
using System.Runtime.CompilerServices;
using OpticalBench.Core.Model;
using OpticalBench.Core.Patterns;
using OpticalBench.Core.Render;
using OpticalBench.Core.Theme;

namespace OpticalBench.Core.Tracing;

/// <summary>追迹选项。字段名与默认值对应 optics.js traceScene 的 opts（maxSegments ?? 64 等）。</summary>
public sealed class TraceOptions
{
    /// <summary>每条光线的最大段数（对应 opts.maxSegments，网站主界面传 48）。</summary>
    public int MaxSegments = 64;

    /// <summary>每条光线的最大光程（mm，对应 opts.maxLength）。</summary>
    public double MaxLength = 8000;

    /// <summary>最大分束/发射深度（对应 opts.maxSplits）。</summary>
    public int MaxSplits = 3;

    /// <summary>棱镜未显式给出 dispersion 时是否启用默认色散 0.008（对应 opts.dispersion）。</summary>
    public bool Dispersion = false;

    /// <summary>按元件 Id 提供荧光图案位图（对应网站挂在元件上的 el._bitmap）。</summary>
    public IReadOnlyDictionary<string, PatternBitmap>? Patterns;

    /// <summary>是否统计 ElemHits（关闭时 ElemHits 为空字典）。</summary>
    public bool CollectElementHits = true;

    /// <summary>
    /// 主循环最多出队的路径条数（原 PathGuard 常量 4000 的默认值）。
    /// 队列非空而达到该上限时，TraceResult.Truncated = true、DroppedPaths = 队列剩余条数。
    /// </summary>
    public int MaxPaths = 4000;
}

/// <summary>光屏上的一次命中。Intensity / WavelengthNm 为双精度物理量，Uv 为光屏局部坐标（mm）。</summary>
public readonly record struct ScreenHit(Vector2 Uv, Vector3 Point, SceneColor Color, double Intensity, double WavelengthNm, bool IsEmission);

/// <summary>被吸收/挡住的位置。Aperture、Dump 记录到达时的强度；弱光截断（I &lt; 1e-3）记 0。</summary>
public readonly record struct BlockedPoint(Vector3 Point, SceneColor Color, double Intensity);

/// <summary>元件被击中的侧别：Plus = 从 -w 侧入射（d·w ≥ 0），Minus = 从 +w 侧入射。</summary>
public readonly record struct HitSides(int Plus, int Minus);

/// <summary>一次追迹的全部输出。各字典只包含“被击中过”的元件键（与网站一致）。</summary>
public sealed class TraceResult
{
    public required IReadOnlyList<RayPolyline> Rays { get; init; }

    public required IReadOnlyDictionary<string, IReadOnlyList<ScreenHit>> ScreenHits { get; init; }

    public required IReadOnlyList<BlockedPoint> Blocked { get; init; }

    public required IReadOnlyDictionary<string, HitSides> ElemHits { get; init; }

    /// <summary>
    /// 与 <see cref="Rays"/> 同序的双精度末端强度。RayPolyline.Intensity 是契约规定的 float 显示值，
    /// 精度不足以复现网站回归里 1e-9 量级的强度断言（如荧光总强度 = QY、光栅调制）；物理/测试用此通道。
    /// </summary>
    public IReadOnlyList<double> RayIntensities { get; init; } = Array.Empty<double>();

    /// <summary>
    /// 由 <see cref="Rays"/> 同源派生的光束包络（按光源、激发/发射、颜色、发射族、命中序列与分支、点数分组）。
    /// 与 <see cref="Rays"/> 独立：仅用于体积渲染，不改变任何原有输出语义。
    /// </summary>
    public IReadOnlyList<Beam> Beams { get; init; } = Array.Empty<Beam>();

    /// <summary>
    /// 主循环是否因达到 <see cref="TraceOptions.MaxPaths"/> 上限而提前退出（队列里还有没追的路径）。
    /// 默认 false 表示队列跑空、正常完成。为 true 时 <see cref="DroppedPaths"/> 给出被丢弃的路径条数，
    /// 界面必须据此提示「结果被截断」，不能静默展示。
    /// </summary>
    public bool Truncated { get; init; }

    /// <summary>因达到上限而留在队列里未追迹的路径条数（正常完成时为 0）。</summary>
    public int DroppedPaths { get; init; }
}

/// <summary>理想高斯成像链里一片透镜的结果。S/Sp 为物距/像距（沿光源光轴），M 为放大率，Sp &gt; 0 为实像。</summary>
public sealed record LensImaging(string LensId, double S, double Sp, double M, bool Real, Vector3 ImagePos);

/// <summary>双精度局部坐标基（由模型层 ElementBasis 的 float 轴直接拓宽而来，不重新计算旋转）。</summary>
internal readonly struct Basis3
{
    public readonly Vec3d Pos;
    public readonly Vec3d U;
    public readonly Vec3d V;
    public readonly Vec3d W;

    public Basis3(Vec3d pos, Vec3d u, Vec3d v, Vec3d w)
    {
        Pos = pos;
        U = u;
        V = v;
        W = w;
    }

    public static Basis3 From(ElementBasis b) =>
        new(Vec3d.From(b.Pos), Vec3d.From(b.U), Vec3d.From(b.V), Vec3d.From(b.W));
}

/// <summary>三棱柱 2D 截面的一个面：内部满足 n·(x,y) ≤ Num（outwardNormal2D 与形心相对）。</summary>
internal readonly struct PrismFace
{
    public readonly double Nx;
    public readonly double Ny;
    public readonly double Num;

    public PrismFace(double nx, double ny, double num)
    {
        Nx = nx;
        Ny = ny;
        Num = num;
    }
}

/// <summary>滤光片类型（optics.js filterT 的 ftype 分支）。</summary>
internal enum FilterKind
{
    None,
    Nd,
    Lp,
    Sp,
    Bp,
}

/// <summary>
/// 纯数值的滤光/二向色/光栅响应函数。公共 API（FilterT / DichroicR / GratingT）与追迹热路径
/// （PreparedElement 预读参数后调用）共用同一份实现，保证两条路径数值逐位一致。
/// </summary>
internal static class OpticalResponse
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static double Filter(FilterKind kind, double od, double cutoff, double bandwidth, double wl)
    {
        switch (kind)
        {
            case FilterKind.Nd: return Math.Pow(10, -od);
            case FilterKind.Lp: return wl >= cutoff ? 0.92 : 0.02;
            case FilterKind.Sp: return wl <= cutoff ? 0.92 : 0.02;
            case FilterKind.Bp: return Math.Abs(wl - cutoff) <= bandwidth / 2 ? 0.9 : 0.02;
            default: return 1;
        }
    }

    /// <summary>
    /// 二向色镜反射率。transition ≠ 0 时与原公式逐位一致（s = ½(1 − tanh((wl − cutoff)/transition))）。
    /// 守卫：transition ≈ 0（|t| &lt; 1e-12）退化为硬边（tanh(±∞) 的极限：wl ≥ cutoff → rLong，否则 rShort）；
    /// rShort/rLong 钳到 [0,1]；任何非有限输入（NaN/Inf）返回有限值，绝不把 NaN 传下去。
    /// </summary>
    public static double Dichroic(double cutoff, double transition, double rShort, double rLong, double wl)
    {
        if (!double.IsFinite(rShort)) rShort = rShort > 0 ? 1.0 : 0.0;
        if (!double.IsFinite(rLong)) rLong = rLong > 0 ? 1.0 : 0.0;
        rShort = Math.Clamp(rShort, 0.0, 1.0);
        rLong = Math.Clamp(rLong, 0.0, 1.0);

        if (!double.IsFinite(cutoff) || !double.IsFinite(wl) || !double.IsFinite(transition))
        {
            // 输入非有限：给一个确定的有限反射率（不产生 NaN，也不让余弦/长波侧的份额散漂）
            return rLong;
        }
        if (Math.Abs(transition) < 1e-12)
        {
            // 硬边：tanh(x/t) 在 t→0+ 的阶跃极限
            return wl >= cutoff ? rLong : rShort;
        }
        double s = 0.5 * (1 - Math.Tanh((wl - cutoff) / transition));
        return Math.Clamp(rLong + (rShort - rLong) * s, 0.0, 1.0);
    }

    /// <summary>
    /// 结构光栅透射率。period ≤ 0 或非有限时退化为平均值（cos 项按 0 计：stripes → 1 − m + m·½，hex → 1 − m）。
    /// 其余情况与原公式逐位一致（hex 结果钳到 [0,1]）。
    /// </summary>
    public static double Grating(double period, double depth, double phi, bool hex, double u, double v)
    {
        double m = Math.Min(1, Math.Max(0, depth));
        if (!double.IsFinite(m)) m = 0;
        if (!double.IsFinite(period) || period <= 0 || !double.IsFinite(phi) || !double.IsFinite(u) || !double.IsFinite(v))
        {
            // 退化：cos 项取平均 0 → stripes 1−m + m·½，hex 1−m
            return hex ? Math.Clamp(1 - m, 0.0, 1.0) : Math.Clamp(1 - m + m * 0.5, 0.0, 1.0);
        }
        if (hex)
        {
            double sum = 0;
            for (int k = 0; k < 3; k++)
            {
                double t = VecMath.Rad(k * 120.0);
                sum += Math.Cos((2 * Math.PI * (u * Math.Cos(t) + v * Math.Sin(t))) / period + phi);
            }
            return Math.Max(0, Math.Min(1, 1 - m + (m / 6) * sum));
        }
        return 1 - m + m * 0.5 * (1 + Math.Cos((2 * Math.PI * u) / period + phi));
    }
}

/// <summary>
/// 一次 Trace 内预先算好的元件几何（局部基、口径、棱镜面表）。
/// 网站每次命中都重算 basis()（含三角函数）；这里每帧只算一次，数值定义仍来自 ElementBasis.Of。
/// 命中次数等统计字段归本次 Trace 所有，不写回只读模型。
/// </summary>
internal sealed class PreparedElement
{
    public OpticalElement El = null!;
    public string Id = string.Empty;
    public ElementType Type;
    public Basis3 B;
    public Basis3 Bs;
    public bool IsCube;
    public bool HasDiameter;
    public double Radius;
    public double HalfW;
    public double HalfH;
    public double ApertureRadius;
    public PrismFace[]? Faces;
    public double HalfHeight;

    // —— 热路径反复读取的标量参数（Prepare 时按 optics.js 的 ?? 兜底预读一次，避免每次命中查字典） ——
    public double F, Cyl, CylCos, CylSin;                              // 透镜
    public double Reflectivity;                                        // 分束镜 R（钳制 [0,1]）
    public double DcCutoff, DcTransition, DcRShort, DcRLong;           // 二向色镜
    public Vec3d PolAxis;                                              // 偏振片透振轴（世界坐标，已归一化）
    public FilterKind FilterKind;                                      // 滤光片
    public double FilterOD, FilterCutoff, FilterBandwidth;
    public double GratingL, GratingM, GratingPhi;                      // 光栅
    public bool GratingHex;
    public double PrismN, PrismDispersion;                             // 棱镜
    public double FlExWl, FlExBw, FlEmWl, FlQy, FlFanRad, FlNumRays;   // 荧光样品
    public double FlWidth, FlHeight;
    public string FlEmitMode = "cross";
    public string FlPattern = "uniform";
    public SceneColor FlColor;
    public PatternBitmap? Bitmap;

    // —— 追迹期统计 ——
    public int Plus;
    public int Minus;
    public bool HitRecorded;
    public List<ScreenHit>? ScreenHits;

    public static PreparedElement Prepare(OpticalElement el, TraceOptions? options = null)
    {
        var p = new PreparedElement { El = el, Id = el.Id, Type = el.Type };
        Basis3 b = Basis3.From(ElementBasis.Of(el));
        p.B = b;
        p.Bs = b;
        switch (el.Type)
        {
            case ElementType.Lens:
                p.Radius = el.GetDouble("diameter", 50) / 2;
                p.F = el.GetDouble("f", 100);
                p.Cyl = el.GetDouble("cyl", 0);
                double cylAxis = VecMath.Rad(el.GetDouble("cylAxis", 0));
                p.CylCos = Math.Cos(cylAxis);
                p.CylSin = Math.Sin(cylAxis);
                break;

            case ElementType.Mirror:
                // JS 的 if (el.diameter)：缺省或 0 时走矩形口径，给出直径时走圆盘
                double dia = el.GetDouble("diameter", 0);
                p.HasDiameter = dia != 0 && !double.IsNaN(dia);
                p.Radius = dia / 2;
                p.HalfW = el.GetDouble("width", 50) / 2;
                p.HalfH = el.GetDouble("height", 50) / 2;
                break;

            case ElementType.BeamSplitter:
            case ElementType.Dichroic:
                p.IsCube = string.Equals(el.GetString("shape", string.Empty), "cube", StringComparison.Ordinal);
                if (p.IsCube)
                {
                    // 立方体：45° 对角面，法向 norm(w+u)，面内轴 au = norm(w-u)
                    double size = el.GetDouble("size", 25.4);
                    p.HalfW = size * 0.7072;
                    p.HalfH = size / 2;
                    Vec3d n = Vec3d.Normalize(b.W + b.U);
                    Vec3d au = Vec3d.Normalize(b.W - b.U);
                    p.Bs = new Basis3(b.Pos, au, b.V, n);
                }
                else
                {
                    p.Radius = el.GetDouble("diameter", 50.8) / 2;
                }
                if (el.Type == ElementType.Dichroic)
                {
                    p.DcCutoff = el.GetDouble("cutoff", 505);
                    double rawTransition = el.GetDouble("transition", 10);
                    // 非有限（NaN/Inf）回退 schema 默认 10 nm；负的过渡宽度按硬边处理（见 OpticalResponse.Dichroic）
                    p.DcTransition = double.IsFinite(rawTransition) ? rawTransition : 10;
                    p.DcRShort = el.GetDouble("Rshort", 0.98);
                    p.DcRLong = el.GetDouble("Rlong", 0.04);
                }
                else
                {
                    p.Reflectivity = Math.Min(1, Math.Max(0, el.GetDouble("R", 0.5)));
                }
                break;

            case ElementType.Fluorophore:
                p.FlWidth = el.GetDouble("width", 40);
                p.FlHeight = el.GetDouble("height", 40);
                p.HalfW = p.FlWidth / 2;
                p.HalfH = p.FlHeight / 2;
                p.FlExWl = el.GetDouble("exWL", 450);
                p.FlExBw = el.GetDouble("exBW", 40);
                p.FlEmWl = el.GetDouble("emWL", 550);
                p.FlQy = Math.Clamp(el.GetDouble("QY", 0.6), 0.0, 1.0); // 量子产率钳 [0,1]：QY=5 不得放大能量
                p.FlFanRad = VecMath.Rad(el.GetDouble("fan", 10));
                p.FlNumRays = el.GetDouble("numRays", 5);
                p.FlEmitMode = el.GetString("emitMode", "cross");
                string colorStr = el.GetString("color", string.Empty);
                p.FlColor = colorStr.Length == 0
                    ? WavelengthColor.ToSceneColor(p.FlEmWl)
                    : SceneColor.FromHex(colorStr);
                p.FlPattern = el.GetString("pattern", "uniform");
                if (options?.Patterns is { } patterns) patterns.TryGetValue(el.Id, out p.Bitmap);
                break;

            case ElementType.Polarizer:
                p.Radius = el.GetDouble("diameter", 25.4) / 2;
                double alpha = VecMath.Rad(el.GetDouble("axis", 0));
                p.PolAxis = Vec3d.Normalize(b.U * Math.Cos(alpha) + b.V * Math.Sin(alpha));
                break;

            case ElementType.Filter:
                p.Radius = el.GetDouble("diameter", 25.4) / 2;
                p.FilterKind = el.GetString("ftype", string.Empty) switch
                {
                    "nd" => FilterKind.Nd,
                    "lp" => FilterKind.Lp,
                    "sp" => FilterKind.Sp,
                    "bp" => FilterKind.Bp,
                    _ => FilterKind.None,
                };
                p.FilterOD = el.GetDouble("OD", 1);
                p.FilterCutoff = el.GetDouble("cutoff", 550);
                p.FilterBandwidth = el.GetDouble("bandwidth", 20);
                break;

            case ElementType.Aperture:
                p.Radius = el.GetDouble("outerDiameter", 50) / 2;
                p.ApertureRadius = el.GetDouble("apertureDiameter", 10) / 2;
                break;

            case ElementType.Screen:
            case ElementType.Dump:
            case ElementType.Grating:
                p.HalfW = el.GetDouble("width", 80) / 2;
                p.HalfH = el.GetDouble("height", 80) / 2;
                if (el.Type == ElementType.Grating)
                {
                    double rawPeriod = el.GetDouble("period", 3);
                    // 非有限（NaN/Inf）回退 schema 默认 3 mm；≤0 的周期在 OpticalResponse.Grating 里退化为平均值
                    p.GratingL = double.IsFinite(rawPeriod) ? rawPeriod : 3;
                    p.GratingM = Math.Min(1, Math.Max(0, el.GetDouble("depth", 1)));
                    p.GratingPhi = VecMath.Rad(el.GetDouble("phase", 0));
                    p.GratingHex = el.GetString("pattern", string.Empty) == "hex";
                }
                break;

            case ElementType.Prism:
                p.Faces = BuildPrismFaces(
                    el.GetDouble("apexAngle", 60),
                    el.GetDouble("baseAngle", 60),
                    el.GetDouble("side", 60));
                p.HalfHeight = el.GetDouble("height", 50) / 2;
                p.PrismN = el.GetDouble("n", 1.5168);
                double dispRaw = el.GetDouble("dispersion", double.NaN);
                // JS: el.dispersion ?? (opts.dispersion ? 0.008 : 0)
                p.PrismDispersion = double.IsNaN(dispRaw) ? ((options?.Dispersion ?? false) ? 0.008 : 0) : dispRaw;
                break;
        }
        return p;
    }

    /// <summary>
    /// optics.js prismTriangle + prismFaces：底边 sideC 在局部 X 上，左底角 apexAngle、右底角 baseAngle（度）。
    /// 顶点表取形心居中后，三条边输出为 { outwardNormal2D 归一化法向, Num = p·n }。
    /// </summary>
    internal static PrismFace[] BuildPrismFaces(double apexAngleDeg, double baseAngleDeg, double sideC)
    {
        double A = VecMath.Rad(apexAngleDeg), B = VecMath.Rad(baseAngleDeg);
        if (A + B >= Math.PI) throw new ArgumentException("三角形内角和需小于180°");
        double x0 = -sideC / 2, x1 = sideC / 2;
        double L = sideC * Math.Sin(B) / Math.Sin(A + B); // 左腰长
        double vx0 = x0, vy0 = 0;
        double vx1 = x1, vy1 = 0;
        double vx2 = x0 + L * Math.Cos(A), vy2 = L * Math.Sin(A);
        double cx = (vx0 + vx1 + vx2) / 3;
        double cy = (vy0 + vy1 + vy2) / 3;
        double[] px = { vx0 - cx, vx1 - cx, vx2 - cx };
        double[] py = { vy0 - cy, vy1 - cy, vy2 - cy };
        var faces = new PrismFace[3];
        for (int i = 0; i < 3; i++)
        {
            int j = (i + 1) % 3;
            double p0x = px[i], p0y = py[i];
            double ex = px[j] - p0x, ey = py[j] - p0y;
            double nx = ey, ny = -ex;
            double midx = (p0x + px[j]) / 2, midy = (p0y + py[j]) / 2;
            if (nx * midx + ny * midy < 0)
            {
                nx = -nx;
                ny = -ny;
            }
            double nl = Math.Sqrt(nx * nx + ny * ny);
            if (nl == 0) nl = 1;
            nx /= nl;
            ny /= nl;
            faces[i] = new PrismFace(nx, ny, p0x * nx + p0y * ny);
        }
        return faces;
    }
}

/// <summary>一次命中的中间结果（对应 optics.js hitElement 返回对象里 tracer 实际用到的字段）。</summary>
internal struct Hit
{
    public double T;
    public Vec3d Point;
    public Vec3d Normal;
    public double U;
    public double V;
    public int ElementIndex;
}

/// <summary>各色元件与光线的求交（optics.js intersectPlaneDisk / intersectPlaneRect / intersectPrism / intersectPrismExit / hitElement）。</summary>
internal static class ElementIntersections
{
    public static bool HitElement(PreparedElement el, int index, Vec3d o, Vec3d d, int insideIndex, out Hit hit)
    {
        hit = default;
        double t;
        Vec3d p;
        double u, v; // 命中点局部坐标（仅矩形口径写入 Hit.U/V）
        switch (el.Type)
        {
            case ElementType.Lens:
                if (!IntersectPlaneDisk(el.B, o, d, el.Radius, out t, out p, out _, out _)) return false;
                hit = new Hit { T = t, Point = p, ElementIndex = index };
                return true;

            case ElementType.Mirror:
                // 掠入射（|d·w| ≤ 1e-9）不与镜面作用
                if (!(Math.Abs(Vec3d.Dot(d, el.B.W)) > 1e-9)) return false;
                if (el.HasDiameter)
                {
                    if (!IntersectPlaneDisk(el.B, o, d, el.Radius, out t, out p, out _, out _)) return false;
                }
                else
                {
                    if (!IntersectPlaneRect(el.B, o, d, el.HalfW, el.HalfH, out t, out p, out u, out v)) return false;
                }
                hit = new Hit { T = t, Point = p, ElementIndex = index };
                return true;

            case ElementType.BeamSplitter:
            case ElementType.Dichroic:
                if (el.IsCube)
                {
                    if (!IntersectPlaneRect(el.Bs, o, d, el.HalfW, el.HalfH, out t, out p, out u, out v)) return false;
                    hit = new Hit { T = t, Point = p, U = u, V = v, ElementIndex = index };
                    return true;
                }
                if (!IntersectPlaneDisk(el.Bs, o, d, el.Radius, out t, out p, out _, out _)) return false;
                hit = new Hit { T = t, Point = p, ElementIndex = index };
                return true;

            case ElementType.Fluorophore:
                if (!IntersectPlaneRect(el.B, o, d, el.HalfW, el.HalfH, out t, out p, out u, out v)) return false;
                hit = new Hit { T = t, Point = p, U = u, V = v, ElementIndex = index };
                return true;

            case ElementType.Polarizer:
            case ElementType.Filter:
                if (!IntersectPlaneDisk(el.B, o, d, el.Radius, out t, out p, out _, out _)) return false;
                hit = new Hit { T = t, Point = p, ElementIndex = index };
                return true;

            case ElementType.Aperture:
            {
                if (!IntersectPlaneDisk(el.B, o, d, el.Radius, out t, out p, out double q0, out double q1)) return false;
                double rad0 = Math.Sqrt(q0 * q0 + q1 * q1);
                if (rad0 <= el.ApertureRadius) return false; // 通光孔内：不命中
                hit = new Hit { T = t, Point = p, ElementIndex = index };
                return true;
            }

            case ElementType.Screen:
            case ElementType.Dump:
            case ElementType.Grating:
                if (!IntersectPlaneRect(el.B, o, d, el.HalfW, el.HalfH, out t, out p, out u, out v)) return false;
                hit = new Hit { T = t, Point = p, U = u, V = v, ElementIndex = index };
                return true;

            case ElementType.Prism:
                if (insideIndex == index) return IntersectPrismExit(el, o, d, index, out hit);
                return IntersectPrism(el, o, d, index, out hit);

            default:
                return false;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IntersectPlaneDisk(in Basis3 b, Vec3d o, Vec3d d, double radius,
        out double t, out Vec3d point, out double q0, out double q1)
    {
        t = 0;
        point = default;
        q0 = 0;
        q1 = 0;
        double denom = Vec3d.Dot(d, b.W);
        if (Math.Abs(denom) < 1e-12) return false;
        double tt = Vec3d.Dot(b.Pos - o, b.W) / denom;
        if (tt <= 1e-6) return false;
        Vec3d p = o + d * tt;
        Vec3d rel = p - b.Pos;
        double x = Vec3d.Dot(rel, b.U);
        double y = Vec3d.Dot(rel, b.V);
        if (Math.Sqrt(x * x + y * y) > radius) return false;
        t = tt;
        point = p;
        q0 = x;
        q1 = y;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IntersectPlaneRect(in Basis3 b, Vec3d o, Vec3d d, double hw, double hh,
        out double t, out Vec3d point, out double u, out double v)
    {
        t = 0;
        point = default;
        u = 0;
        v = 0;
        double denom = Vec3d.Dot(d, b.W);
        if (Math.Abs(denom) < 1e-12) return false;
        double tt = Vec3d.Dot(b.Pos - o, b.W) / denom;
        if (tt <= 1e-6) return false;
        Vec3d p = o + d * tt;
        Vec3d rel = p - b.Pos;
        double x = Vec3d.Dot(rel, b.U);
        double y = Vec3d.Dot(rel, b.V);
        if (Math.Abs(x) > hw || Math.Abs(y) > hh) return false;
        t = tt;
        point = p;
        u = x;
        v = y;
        return true;
    }

    /// <summary>
    /// 三棱柱入射求交：局部 XY 截面三角形 × 局部 Z 拉伸 [-h/2, h/2]。
    /// 2D 半平面逐一裁剪得 [tmin, tmax]，同时记下进入面（用于出射法向）。
    /// </summary>
    private static bool IntersectPrism(PreparedElement el, Vec3d o, Vec3d d, int index, out Hit hit)
    {
        hit = default;
        Basis3 b = el.B;
        Vec3d rel = o - b.Pos;
        double q0 = Vec3d.Dot(rel, b.U), q1 = Vec3d.Dot(rel, b.V), q2 = Vec3d.Dot(rel, b.W);
        double d0 = Vec3d.Dot(d, b.U), d1 = Vec3d.Dot(d, b.V), d2 = Vec3d.Dot(d, b.W);
        PrismFace[] faces = el.Faces!;
        double h = el.HalfHeight;
        double tmin = double.NegativeInfinity, tmax = double.PositiveInfinity;
        int entry = int.MinValue; // >=0: 侧面序号；-2: 底面(z=-h)；-3: 顶面(z=+h)

        for (int i = 0; i < faces.Length; i++)
        {
            ref readonly PrismFace f = ref faces[i];
            double den = q0 * f.Nx + q1 * f.Ny;
            double dd = d0 * f.Nx + d1 * f.Ny;
            if (Math.Abs(dd) < 1e-12)
            {
                if (den > f.Num + 1e-9) return false;
                continue;
            }
            double t = (f.Num - den) / dd;
            if (dd < 0)
            {
                // 穿入方向：t 之后进入内侧
                if (t > tmax) return false;
                if (t > tmin)
                {
                    tmin = t;
                    entry = i;
                }
            }
            else
            {
                // 穿出方向：t 之后离开
                if (t < tmax) tmax = t;
                if (tmin > tmax) return false;
            }
        }

        // 顶/底面 z ∈ [-h, h]
        if (Math.Abs(d2) > 1e-12)
        {
            for (int k = 0; k < 2; k++)
            {
                double lim = k == 0 ? -h : h;
                double t = (lim - q2) / d2;
                bool inward = (lim < 0 && d2 > 0) || (lim > 0 && d2 < 0);
                if (inward)
                {
                    if (t > tmax) return false;
                    if (t > tmin)
                    {
                        tmin = t;
                        entry = lim < 0 ? -2 : -3;
                    }
                }
                else
                {
                    if (t < tmax) tmax = t;
                    if (tmin > tmax) return false;
                }
            }
        }
        else if (Math.Abs(q2) > h)
        {
            return false;
        }

        if (tmax <= 1e-6 || tmin <= 1e-6 || tmin >= tmax) return false;

        Vec3d pw = b.Pos + b.U * (q0 + d0 * tmin) + b.V * (q1 + d1 * tmin) + b.W * (q2 + d2 * tmin);
        Vec3d nw;
        if (entry == -2 || entry == -3)
        {
            int zFace = entry == -2 ? -1 : 1;
            nw = b.W * (-zFace);
        }
        else
        {
            ref readonly PrismFace f = ref faces[entry];
            nw = Vec3d.Normalize(b.U * f.Nx + b.V * f.Ny);
        }
        hit = new Hit { T = tmin, Point = pw, Normal = nw, ElementIndex = index };
        return true;
    }

    /// <summary>
    /// 已在该棱镜内部时找穿出面：只取 dd &gt; 1e-12 的正向穿出交点（含顶/底面，法向朝外）。
    /// </summary>
    private static bool IntersectPrismExit(PreparedElement el, Vec3d o, Vec3d d, int index, out Hit hit)
    {
        hit = default;
        Basis3 b = el.B;
        Vec3d rel = o - b.Pos;
        double q0 = Vec3d.Dot(rel, b.U), q1 = Vec3d.Dot(rel, b.V), q2 = Vec3d.Dot(rel, b.W);
        double d0 = Vec3d.Dot(d, b.U), d1 = Vec3d.Dot(d, b.V), d2 = Vec3d.Dot(d, b.W);
        PrismFace[] faces = el.Faces!;
        double h = el.HalfHeight;
        double tmin = double.PositiveInfinity;
        int hitFace = int.MinValue;

        for (int i = 0; i < faces.Length; i++)
        {
            ref readonly PrismFace f = ref faces[i];
            double dd = d0 * f.Nx + d1 * f.Ny;
            if (dd <= 1e-12) continue;
            double den = q0 * f.Nx + q1 * f.Ny;
            double t = (f.Num - den) / dd;
            if (t > 1e-6 && t < tmin)
            {
                tmin = t;
                hitFace = i;
            }
        }
        for (int k = 0; k < 2; k++)
        {
            double lim = k == 0 ? -h : h;
            if (Math.Abs(d2) < 1e-12) continue;
            double t = (lim - q2) / d2;
            // Math.sign(qd[2]) === Math.sign(lim)
            if (Math.Sign(d2) == Math.Sign(lim) && t > 1e-6 && t < tmin)
            {
                tmin = t;
                hitFace = lim < 0 ? -2 : -3;
            }
        }
        if (hitFace == int.MinValue || double.IsPositiveInfinity(tmin)) return false;

        Vec3d pw = b.Pos + b.U * (q0 + d0 * tmin) + b.V * (q1 + d1 * tmin) + b.W * (q2 + d2 * tmin);
        Vec3d nw;
        if (hitFace == -2 || hitFace == -3)
        {
            int zFace = hitFace == -2 ? -1 : 1;
            nw = b.W * zFace;
        }
        else
        {
            ref readonly PrismFace f = ref faces[hitFace];
            nw = Vec3d.Normalize(b.U * f.Nx + b.V * f.Ny);
        }
        hit = new Hit { T = tmin, Point = pw, Normal = nw, ElementIndex = index };
        return true;
    }
}
