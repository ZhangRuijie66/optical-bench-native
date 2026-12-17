using System.Numerics;
using OpticalBench.Core.Model;
using OpticalBench.Core.Patterns;
using OpticalBench.Core.Render;
using OpticalBench.Core.Theme;
using OpticalBench.Core.Tracing;
using Xunit;
using Xunit.Abstractions;

namespace OpticalBench.Core.Tests;

/// <summary>
/// 回归测试：把网站 tests/optics.test.mjs 的编号 1–22 用例逐条移植到 C#（物理量、数值期望、容差保持原样）。
/// 每个 [Fact] 名称里的 CaseNN 对应原件里的编号注释；一个编号里原本多次 check() 的，合并为同一用例里的多个断言。
///
/// 未移植（属于 js/sim.js 的 SIM 重构，不在本次几何追迹引擎范围）：
///   23（SIM 突破阿贝极限）、23b（非线性 SIM 谐波）、23b2（饱和强度与谐波/噪声）、23c（3I-SIM 六角晶格 7 帧）、
///   23d（轴向 z 1D SIM）、23e（OS-SIM 光学切片）、23b3（有效谐波阶数）、24（depth=0 退化为宽场）。
///
/// 精度说明：RayPolyline.Intensity 是渲染契约规定的 float；原件里 1e-9 量级的强度断言
/// （15 的 ΣI=QY、21 的光栅调制最大偏差、8 的 ΣI=1 等）改用同序的 TraceResult.RayIntensities（double）校验。
/// </summary>
public class OpticsTests
{
    private readonly ITestOutputHelper _output;

    public OpticsTests(ITestOutputHelper output) => _output = output;

    // ------------------------------------------------------------------ 工具

    private static OpticalElement El(string id, ElementType type, double x, double y, double z,
        double yaw = 0, bool faceBase = true, params (string Key, object Value)[] ps)
    {
        var el = new OpticalElement
        {
            Id = id,
            Type = type,
            Pos = new Vector3((float)x, (float)y, (float)z),
            Yaw = yaw,
            FaceBase = faceBase,
        };
        foreach (var (key, value) in ps) el.Params.SetValue(key, value);
        return el;
    }

    private static Scene S(params OpticalElement[] elements)
    {
        var scene = new Scene();
        scene.Elements.AddRange(elements);
        return scene;
    }

    private static bool Near(double a, double b, double tol) => Math.Abs(a - b) <= tol;

    private static double Hypot(double a, double b) => Math.Sqrt(a * a + b * b);

    private static IReadOnlyList<ScreenHit> Hits(TraceResult result, string id) =>
        result.ScreenHits.TryGetValue(id, out var hits) ? hits : Array.Empty<ScreenHit>();

    private static double Rad(double deg) => deg * Math.PI / 180.0;

    private static double Deg(double rad) => rad * 180.0 / Math.PI;

    // ================================================================== 编号 1–22

    // 1) 平行光沿 +X 过 f=100 凸透镜，应会聚于透镜后 100mm
    [Fact]
    public void Case01_CollimatedLight_FocusesAtFocusPlane()
    {
        var src = El("s", ElementType.Collimated, -300, 0, 100, 0, true, ("numRays", 5.0), ("beamDiameter", 20.0));
        var lens = El("l", ElementType.Lens, 0, 0, 100, 0, true, ("f", 100.0), ("diameter", 60.0));
        var res = RayTracer.Trace(S(src, lens));
        var rays = res.Rays;
        Assert.True(rays.Count >= 4, $"平行光条数 n={rays.Count}");

        // 取一条离轴光线（起点到光轴距离 > 5mm），在出射段上采样找距光轴最近的点
        RayPolyline offRay = default;
        bool found = false;
        foreach (var r in rays)
        {
            Vector3 p = r.Points[0];
            if (Hypot(p.Y, p.Z - 100) > 5) { offRay = r; found = true; break; }
        }
        Assert.True(found, "找不到离轴光线");

        Vector3 p0 = offRay.Points[^2];
        Vector3 p1 = offRay.Points[^1];
        double dx = p1.X - p0.X, dy = p1.Y - p0.Y, dz = p1.Z - p0.Z;
        double len = Math.Sqrt(dx * dx + dy * dy + dz * dz);
        dx /= len; dy /= len; dz /= len;
        double bestDist = double.PositiveInfinity, bestX = 0;
        for (double t = 0; t <= 3000; t += 0.5)
        {
            double py = p0.Y + dy * t;
            double pz = p0.Z + dz * t;
            double dist = Hypot(py, pz - 100);
            if (dist < bestDist) { bestDist = dist; bestX = p0.X + dx * t; }
        }
        Assert.True(bestDist < 0.1 && Near(bestX, 100, 2), $"x={bestX:F2} rmin={bestDist:F3}");
    }

    // 2) 点光源在 2f 外 → 屏上实像应为缩小的点（高斯公式 s=300,f=100 → s'=150）
    [Fact]
    public void Case02_PointSource_RealImage_And_GaussianFormula()
    {
        var src = El("s", ElementType.Point, -300, 0, 100, 0, true, ("numRays", 9.0), ("fan", 20.0));
        var lens = El("l", ElementType.Lens, 0, 0, 100, 0, true, ("f", 100.0), ("diameter", 80.0));
        var screen = El("sc", ElementType.Screen, 150, 0, 100, 0, true, ("width", 60.0), ("height", 60.0));
        var res = RayTracer.Trace(S(src, lens, screen));
        var hits = Hits(res, "sc");
        double spread = 0;
        foreach (var h in hits) spread = Math.Max(spread, Hypot(h.Uv.X, h.Uv.Y));
        Assert.True(hits.Count >= 5 && spread < 4, $"点源成像汇聚 hits={hits.Count} spread={spread:F2}");

        var img = Imaging.ComputeImaging(S(src, lens));
        Assert.True(img.Count == 1, $"成像链应有 1 片透镜，实际 {img.Count}");
        Assert.True(Near(img[0].Sp, 150, 1e-6) && Near(img[0].M, -0.5, 1e-6),
            $"高斯公式 s=300→s'=150：s'={img[0].Sp:R} m={img[0].M:R}");
        Assert.True(img[0].Real);
        Assert.Equal("l", img[0].LensId);
        Assert.True(Near(img[0].S, 300, 1e-9));
        Assert.True(Near(img[0].ImagePos.X, 150, 1e-3));
    }

    // 3) 平面镜 yaw=45°：+X 入射折向 -Y（水平折转90°）
    [Fact]
    public void Case03_FlatMirror_Yaw45_Turns90Degrees()
    {
        var src = El("s", ElementType.Collimated, -200, 0, 100, 0, true, ("numRays", 1.0), ("beamDiameter", 2.0));
        var mirror = El("m", ElementType.Mirror, 0, 0, 100, 45, true, ("width", 60.0), ("height", 60.0));
        var screen = El("sc", ElementType.Screen, 0, -300, 100, 90, true, ("width", 80.0), ("height", 80.0));
        var res = RayTracer.Trace(S(src, mirror, screen));
        var hits = Hits(res, "sc");
        Assert.True(hits.Count == 1 && Near(hits[0].Point.X, 0, 1) && Near(hits[0].Point.Z, 100, 1),
            $"45°面镜水平折转90°：hits={hits.Count} point=({(hits.Count > 0 ? hits[0].Point.X : double.NaN):F4},{(hits.Count > 0 ? hits[0].Point.Y : double.NaN):F4},{(hits.Count > 0 ? hits[0].Point.Z : double.NaN):F4})");
    }

    // 4) 光阑挡光：孔径 4mm，平行光束径 20mm → 只有中心光线到达屏
    [Fact]
    public void Case04_Aperture_BlocksOuterRays_OnlyCenterPasses()
    {
        var src = El("s", ElementType.Collimated, -200, 0, 100, 0, true, ("numRays", 9.0), ("beamDiameter", 20.0));
        var ap = El("a", ElementType.Aperture, 0, 0, 100, 0, true, ("outerDiameter", 40.0), ("apertureDiameter", 4.0));
        var screen = El("sc", ElementType.Screen, 100, 0, 100, 0, true, ("width", 40.0), ("height", 40.0));
        var res = RayTracer.Trace(S(src, ap, screen));
        var hits = Hits(res, "sc");
        double spread = 0;
        foreach (var h in hits) spread = Math.Max(spread, Hypot(h.Uv.X, h.Uv.Y));
        Assert.True(hits.Count >= 1 && spread <= 2, $"光阑挡光 hits={hits.Count} spread={spread:F2}");
        Assert.True(res.Blocked.Count >= 1, "被光阑挡住的光线应记入 Blocked");
        Assert.All(res.Blocked, b => Assert.True(Near(b.Point.X, 0, 1e-3), $"挡光点应在光阑面上：x={b.Point.X}"));
    }

    // 5) 三棱镜折射与色散：60° 顶角 BK7，白光拆成三波长，出射方向明显分开
    [Fact]
    public void Case05_Prism_Refracts_And_DispersesWhiteLight()
    {
        var prism = El("p", ElementType.Prism, 0, 0, 100, 180 + 30, false,
            ("apexAngle", 60.0), ("baseAngle", 60.0), ("side", 60.0), ("height", 40.0), ("n", 1.5168), ("dispersion", 0.008));
        var src = El("s", ElementType.Collimated, -250, 0, 100, 0, true,
            ("numRays", 1.0), ("beamDiameter", 1.0), ("white", true));
        var screen = El("sc", ElementType.Screen, 250, 0, 100, 0, true, ("width", 120.0), ("height", 120.0));
        var res = RayTracer.Trace(S(src, prism, screen));
        var rays = res.Rays;
        Assert.True(rays.Count == 3, $"棱镜折射发生 rays={rays.Count}");

        double[] lastDirs = new double[rays.Count];
        for (int i = 0; i < rays.Count; i++)
        {
            var r = rays[i];
            Vector3 a = r.Points[^2], b = r.Points[^1];
            lastDirs[i] = Deg(Math.Atan2(b.Y - a.Y, b.X - a.X));
        }
        double spreadDeg = lastDirs.Max() - lastDirs.Min();
        int scHits = res.ScreenHits.TryGetValue("sc", out var hs) ? hs.Count : 0;
        Assert.True(spreadDeg > 0.1 || scHits > 0, $"色散分光 angleSpread={spreadDeg:F3}");
        Assert.True(spreadDeg > 0.1, $"三波长出射角差应 > 0.1°：{spreadDeg:F3}°");
        // 白光的三个固定波长与固定色（顺序 450 蓝 / 546 绿 / 656 红）
        Assert.Equal(SceneColor.FromHex("#3b82f6"), rays[0].Color);
        Assert.Equal(SceneColor.FromHex("#22c55e"), rays[1].Color);
        Assert.Equal(SceneColor.FromHex("#ef4444"), rays[2].Color);
    }

    // 6) 凹透镜发散：平行光过 f=-100，反向延长交于前焦
    [Fact]
    public void Case06_ConcaveLens_VirtualFocusAtMinus100()
    {
        var src = El("s", ElementType.Collimated, -300, 0, 100, 0, true, ("numRays", 5.0), ("beamDiameter", 20.0));
        var lens = El("l", ElementType.Lens, 0, 0, 100, 0, true, ("f", -100.0), ("diameter", 60.0));
        var res = RayTracer.Trace(S(src, lens));
        RayPolyline offRay = default;
        bool found = false;
        foreach (var r in res.Rays)
        {
            if (Math.Abs(r.Points[0].Y) > 5) { offRay = r; found = true; break; }
        }
        Assert.True(found);
        Vector3 a = offRay.Points[1], b = offRay.Points[2];
        double t = -a.Y / (b.Y - a.Y);
        double xback = a.X + (b.X - a.X) * t;
        Assert.True(Near(xback, -100, 2), $"凹透镜虚焦在前 -100 x={xback:F2}");
    }

    // 7) 激光默认准直：出射方向横向分量应为 0
    [Fact]
    public void Case07_Laser_DefaultCollimated_ZeroTransverse()
    {
        var src = El("s", ElementType.Laser, -300, 0, 100, 0, true, ("numRays", 9.0), ("beamDiameter", 2.0));
        var emitted = RayTracer.EmitRays(src);
        double maxT = 0;
        foreach (var r in emitted)
        {
            Vector3 a = r.Points[0], b = r.Points[^1];
            Vector3 d = Vector3.Normalize(b - a);
            maxT = Math.Max(maxT, Hypot(d.Y, d.Z));
        }
        Assert.True(emitted.Count >= 4 && maxT < 1e-12, $"激光默认准直 n={emitted.Count} 横向={maxT:E2}");
    }

    // 8) 分束镜（板）：1 条入射 → 透射+反射两条，强度各 0.5，总强度 1
    [Fact]
    public void Case08_PlateBeamSplitter_SplitsIntoTwo_SumIntensityOne()
    {
        var src = El("s", ElementType.Laser, -300, 0, 100, 0, true, ("numRays", 1.0));
        var bs = El("bs", ElementType.BeamSplitter, 0, 0, 100, 45, true, ("shape", "plate"), ("R", 0.5), ("diameter", 50.0));
        var res = RayTracer.Trace(S(src, bs));
        int ends = 0;
        double isum = 0;
        for (int i = 0; i < res.Rays.Count; i++)
        {
            if (res.Rays[i].Points.Length >= 2) { ends++; isum += res.RayIntensities[i]; }
        }
        Assert.True(ends == 2 && Near(isum, 1, 1e-6), $"板分束镜分裂2束 n={ends} ΣI={isum:F6}");
        Assert.True(Near(res.RayIntensities[0], 0.5, 1e-9) && Near(res.RayIntensities[1], 0.5, 1e-9));
    }

    // 9) 立方分束镜：+X 入射（yaw 0）应分成透射束与折转 ~90° 的反射束
    [Fact]
    public void Case09_CubeBeamSplitter_TransmitAnd90DegreeReflect()
    {
        var src = El("s", ElementType.Laser, -300, 0, 100, 0, true, ("numRays", 1.0));
        var bs = El("bsc", ElementType.BeamSplitter, 0, 0, 100, 0, true, ("shape", "cube"), ("R", 0.5), ("size", 25.4));
        var res = RayTracer.Trace(S(src, bs));
        var rays = res.Rays;
        var dirs = new List<Vector3>();
        foreach (var r in rays)
        {
            Vector3 a = r.Points[^2], b = r.Points[^1];
            dirs.Add(Vector3.Normalize(b - a));
        }
        bool hasTrans = dirs.Any(d => d.X > 0.99);
        bool hasRefl = dirs.Any(d => Math.Abs(d.Y) > 0.99);
        Assert.True(rays.Count == 2 && hasTrans && hasRefl,
            $"立方分束镜透射+90°反射 n={rays.Count} dirs=[{string.Join("; ", dirs.Select(d => $"({d.X:F3},{d.Y:F3},{d.Z:F3})"))}]");
    }

    // 10) 偏振片马吕斯定律：线偏振 0° 通过透振轴 60° 偏振片 → I=cos²60°=0.25；自然光 → 0.5
    [Fact]
    public void Case10_Polarizer_MalusLaw_And_UnpolarizedHalf()
    {
        var src = El("s", ElementType.Laser, -300, 0, 100, 0, true,
            ("numRays", 1.0), ("pol", "linear"), ("polAngle", 0.0));
        var pol1 = El("p1", ElementType.Polarizer, 0, 0, 100, 0, true, ("axis", 60.0), ("diameter", 25.4));

        var res = RayTracer.Trace(S(src, pol1));
        Assert.True(res.Rays.Count == 1 && Near(res.RayIntensities[0], 0.25, 1e-6),
            $"马吕斯定律 cos²60°=0.25 I={res.RayIntensities[0]:R}");

        var src2 = El("s2", ElementType.Laser, -300, 0, 100, 0, true, ("numRays", 1.0), ("pol", "unpol"));
        var res2 = RayTracer.Trace(S(src2, pol1));
        Assert.True(Near(res2.RayIntensities[0], 0.5, 1e-6), $"自然光过偏振片 I=0.5 实际={res2.RayIntensities[0]:R}");
    }

    // 11) ND 滤光片：OD=2 → I=0.01
    [Fact]
    public void Case11_NeutralDensityFilter_OD2_GivesPoint01()
    {
        var src = El("s", ElementType.Laser, -300, 0, 100, 0, true, ("numRays", 1.0));
        var nd = El("nd", ElementType.Filter, 0, 0, 100, 0, true, ("ftype", "nd"), ("OD", 2.0), ("diameter", 25.4));
        var res = RayTracer.Trace(S(src, nd));
        // 经渲染契约的 float 强度校验（float(0.01) 与 0.01 相差 2.2e-10 < 1e-9）
        Assert.True(Near(res.Rays[0].Intensity, 0.01, 1e-9), $"ND 滤光片 OD2 → 0.01 I={res.Rays[0].Intensity:R}");
        Assert.True(Near(res.RayIntensities[0], 0.01, 1e-9));
    }

    // 12) 柱面透镜：只在局部 X（水平）方向会聚，竖直方向保持平行 → 焦成一条线
    [Fact]
    public void Case12_CylindricalLens_FocusesOnlyAlongOneAxis()
    {
        var src = El("s", ElementType.Collimated, -300, 0, 100, 0, true, ("numRays", 9.0), ("beamDiameter", 20.0));
        var cyl = El("cy", ElementType.Lens, 0, 0, 100, 0, true,
            ("f", 0.0), ("cyl", 100.0), ("cylAxis", 0.0), ("diameter", 40.0));
        var res = RayTracer.Trace(S(src, cyl));
        double focusX = double.NaN;
        bool first = true;
        bool vUnchanged = true;
        foreach (var r in res.Rays)
        {
            Vector3 p0 = r.Points[1];
            double ddx = r.Points[2].X - p0.X, ddy = r.Points[2].Y - p0.Y, ddz = r.Points[2].Z - p0.Z;
            double u0 = p0.Y; // 局部 X = 世界 Y
            if (Math.Abs(u0) > 3)
            {
                double t = -u0 / ddy;
                double xh = p0.X + ddx * t;
                if (first) { focusX = xh; first = false; }
                else if (Math.Abs(xh - focusX) > 2) focusX = double.NaN;
                if (Math.Abs(ddz) > 1e-6) vUnchanged = false;
            }
        }
        Assert.True(Near(focusX, 100, 2) && vUnchanged, $"柱面透镜单轴会聚成线 x={focusX}");
    }

    // 13) 棱镜最小偏向角回归：等边 n=1.5168 → δmin=38.65°，出射应偏向底边(+Y)
    [Fact]
    public void Case13_Prism_MinimumDeviation_38Point65Degrees()
    {
        var src = El("s", ElementType.Collimated, -250, 0, 100, 0, true, ("numRays", 1.0), ("beamDiameter", 1.0));
        var prism = El("p", ElementType.Prism, 0, 0, 100, -40.5, false,
            ("apexAngle", 60.0), ("baseAngle", 60.0), ("side", 60.0), ("height", 40.0), ("n", 1.5168));
        var res = RayTracer.Trace(S(src, prism));
        var r = res.Rays[0];
        Vector3 a = r.Points[^2], b = r.Points[^1];
        double ang = Deg(Math.Atan2(b.Y - a.Y, b.X - a.X));
        double dmin = Deg(2 * Math.Asin(1.5168 * Math.Sin(Math.PI / 6)) - Math.PI / 3);
        _output.WriteLine($"出射角={ang:F4}° 理论={dmin:F4}°");
        Assert.True(r.Points.Length == 4 && Near(ang, dmin, 0.5) && ang > 0,
            $"棱镜最小偏向角 出射角={ang:F2}° 理论={dmin:F2}° 点数={r.Points.Length}");
    }

    // 14) 二向色镜：450nm 高反、550nm 高透
    [Fact]
    public void Case14_Dichroic_Reflects450_Transmits550()
    {
        var dic = El("d", ElementType.Dichroic, 0, 0, 100, 45, true,
            ("cutoff", 505.0), ("Rshort", 0.98), ("Rlong", 0.04), ("diameter", 50.8));

        double[] Run(double wl)
        {
            var src = El("s", ElementType.Laser, -300, 0, 100, 0, true, ("numRays", 1.0), ("wavelength", wl));
            var res = RayTracer.Trace(S(src, dic));
            var arr = res.RayIntensities.ToArray();
            Array.Sort(arr);
            Array.Reverse(arr);
            return arr;
        }

        var i450 = Run(450);
        var i550 = Run(550);
        Assert.True(i450.Length == 2 && Near(i450[0], 0.98, 0.01) && Near(i450[1], 0.02, 0.01),
            $"二向色镜 450nm 反射≈0.98 I={string.Join(",", i450.Select(x => x.ToString("F3")))}");
        Assert.True(i550.Length == 2 && Near(i550[0], 0.96, 0.01) && Near(i550[1], 0.04, 0.01),
            $"二向色镜 550nm 透射≈0.96 I={string.Join(",", i550.Select(x => x.ToString("F3")))}");
    }

    // 15) 荧光样品：吸收 450nm 激发光，发射 550nm 荧光，总强度 = 量子产率
    [Fact]
    public void Case15_Fluorophore_AbsorbsExcitation_EmitsTotalIntensityQY()
    {
        var src = El("s", ElementType.Laser, -200, 0, 100, 0, true, ("numRays", 1.0), ("wavelength", 450.0));
        var fl = El("f", ElementType.Fluorophore, 0, 0, 100, 0, true,
            ("exWL", 450.0), ("exBW", 40.0), ("emWL", 550.0), ("QY", 0.6), ("fan", 10.0), ("numRays", 5.0), ("emitMode", "horizontal"));
        var res = RayTracer.Trace(S(src, fl));
        var laserColor = SceneColor.FromHex("#ff3b30");
        int emCount = 0, excCount = 0;
        double sumI = 0, excI = double.NaN;
        for (int i = 0; i < res.Rays.Count; i++)
        {
            if (res.Rays[i].Color != laserColor)
            {
                emCount++;
                sumI += res.RayIntensities[i];
                Assert.True(res.Rays[i].IsEmission);
                Assert.Equal(WavelengthColor.ToSceneColor(550), res.Rays[i].Color);
            }
            else
            {
                excCount++;
                excI = res.RayIntensities[i];
                Assert.False(res.Rays[i].IsEmission);
            }
        }
        Assert.True(emCount == 5 && Near(sumI, 0.6, 1e-9) && excCount == 1 && excI == 0,
            $"荧光发射 550nm 且总强度=QY 发射{emCount}条 ΣI={sumI:F6} 激发终止={excI == 0}");
    }

    // 16) 荧光显微镜端到端：屏上只能收到 550nm 荧光，激发光被挡住/吸收
    [Fact]
    public void Case16_FluorescenceMicroscope_CameraSeesOnlyFluorescence()
    {
        var src = El("s", ElementType.Laser, -400, 0, 100, 0, true, ("numRays", 1.0), ("wavelength", 450.0));
        var dic = El("d", ElementType.Dichroic, 0, 0, 100, 45, true,
            ("cutoff", 505.0), ("Rshort", 0.98), ("Rlong", 0.04), ("diameter", 50.8));
        var obj = El("o", ElementType.Lens, 0, -250, 100, -90, true, ("f", 250.0), ("diameter", 50.8));
        var fl = El("f", ElementType.Fluorophore, 0, -500, 100, 90, true,
            ("width", 40.0), ("height", 40.0), ("exWL", 450.0), ("exBW", 40.0), ("emWL", 550.0), ("QY", 0.6),
            ("fan", 10.0), ("numRays", 5.0), ("emitMode", "horizontal"));
        var tube = El("t", ElementType.Lens, 0, 250, 100, 90, true, ("f", 250.0), ("diameter", 50.8));
        var cam = El("c", ElementType.Screen, 0, 500, 100, -90, true, ("width", 60.0), ("height", 60.0));

        var res = RayTracer.Trace(S(src, dic, obj, fl, tube, cam));
        var hits = Hits(res, "c");
        bool allEm = hits.Count > 0 && hits.All(h => h.WavelengthNm == 550);
        double maxI = 0;
        foreach (var h in hits) maxI = Math.Max(maxI, h.Intensity);
        _output.WriteLine($"光斑{hits.Count}个 全部550nm={allEm} 最大强度={maxI:F4}");
        Assert.True(allEm && maxI > 0.01, $"显微镜：相机只收到荧光 光斑{hits.Count}个 全部550nm={allEm} 最大强度={maxI:F3}");
        Assert.Equal(5, hits.Count);
        Assert.All(hits, h => Assert.True(h.IsEmission));
    }

    // 17) 透镜逆向穿过回归：光源朝 -X 发光，透镜法向 +X（光沿 -w 穿过），仍应在透镜后 f 处会聚
    [Fact]
    public void Case17_LensTraversedBackwards_StillFocuses()
    {
        var src = El("s", ElementType.Collimated, 300, 0, 100, 180, true, ("numRays", 9.0), ("beamDiameter", 20.0));
        var lens = El("l", ElementType.Lens, 0, 0, 100, 0, true, ("f", 100.0), ("diameter", 60.0));
        var res = RayTracer.Trace(S(src, lens));
        RayPolyline off = default;
        bool found = false;
        foreach (var r in res.Rays)
        {
            Vector3 p = r.Points[0];
            if (Hypot(p.Y, p.Z - 100) > 5) { off = r; found = true; break; }
        }
        Assert.True(found);
        Vector3 p0 = off.Points[1], p2 = off.Points[2];
        double ddx = p2.X - p0.X, ddy = p2.Y - p0.Y;
        double l = Hypot(ddx, ddy);
        ddx /= l; ddy /= l;
        double t = -p0.Y / ddy;
        double xh = p0.X + ddx * t;
        Assert.True(Near(xh, -100, 2), $"透镜逆向穿过仍会聚 会聚点 x={xh:F2}（应≈-100）");
    }

    // 18) 宽场荧光显微镜 + 图案成像：相机上应是铺开的图案（倒像），而非单点
    [Fact]
    public void Case18_WidefieldFluorescenceMicroscope_ImagesPattern()
    {
        // 竖条纹位图：周期 8px（亮暗各 4px）
        const int BW = 64;
        var bmp = PatternBitmap.Create(BW, BW);
        for (int y = 0; y < BW; y++)
            for (int x = 0; x < BW; x++)
                bmp.Data[y * BW + x] = (x / 4) % 2 == 0 ? (byte)255 : (byte)0;

        var src = El("s", ElementType.Laser, -560, 0, 100, 0, true, ("numRays", 441.0), ("wavelength", 450.0));
        var L1 = El("l1", ElementType.Lens, -500, 0, 100, 0, true, ("f", -30.0), ("diameter", 25.4));
        var L2 = El("l2", ElementType.Lens, -230, 0, 100, 0, true, ("f", 300.0), ("diameter", 25.4));
        var Lex = El("lx", ElementType.Lens, 0, 0, 100, 0, true, ("f", 150.0), ("diameter", 25.4));
        var dic = El("d", ElementType.Dichroic, 150, 0, 100, 45, true,
            ("cutoff", 505.0), ("Rshort", 0.98), ("Rlong", 0.04), ("diameter", 50.8));
        var obj = El("o", ElementType.Lens, 150, -150, 100, -90, true, ("f", 150.0), ("diameter", 25.4));
        var fl = El("f", ElementType.Fluorophore, 150, -300, 100, 90, true,
            ("width", 20.0), ("height", 20.0), ("exWL", 450.0), ("exBW", 40.0), ("emWL", 550.0), ("QY", 0.6),
            ("fan", 10.0), ("numRays", 1.0), ("emitMode", "horizontal"),
            ("pattern", "stripes"), ("patternPeriod", 2.5));
        var tube = El("t", ElementType.Lens, 150, 150, 100, 90, true, ("f", 150.0), ("diameter", 25.4));
        var cam = El("c", ElementType.Screen, 150, 300, 100, -90, true, ("width", 60.0), ("height", 60.0));

        var opts = new TraceOptions { Patterns = new Dictionary<string, PatternBitmap> { ["f"] = bmp } };
        var res = RayTracer.Trace(S(src, L1, L2, Lex, dic, obj, fl, tube, cam), opts);
        var hits = Hits(res, "c");
        double[] us = hits.Select(h => (double)h.Uv.X).ToArray();
        double span = us.Length > 0 ? us.Max() - us.Min() : 0;
        var bins = new HashSet<int>(us.Select(u => (int)Math.Floor(u / 1.0 + 0.5))); // JS Math.round(u)
        bool allEm = hits.Count > 0 && hits.All(h => h.WavelengthNm == 550);
        // 条纹图案 → 占据的 1mm 竖条数应明显少于总跨度（说明有明暗结构）
        bool patterned = bins.Count < span * 0.9;
        _output.WriteLine($"光斑{hits.Count}个 跨度{span:F1}mm 占据条带{bins.Count} 全部550nm={allEm}");
        Assert.True(allEm && hits.Count > 50 && span > 8 && patterned,
            $"宽场显微镜成像出图案 光斑{hits.Count}个 跨度{span:F1}mm 占据条带{bins.Count} 全部550nm={allEm}");
    }

    // 19) 挡光板：光线在挡光板处终止，且不产生光屏记录
    [Fact]
    public void Case19_Dump_AbsorbsRay_NoScreenRecord()
    {
        var src = El("s", ElementType.Laser, -200, 0, 100, 0, true, ("numRays", 1.0));
        var dump = El("du", ElementType.Dump, 0, 0, 100, 0, true, ("width", 60.0), ("height", 60.0));
        var res = RayTracer.Trace(S(src, dump));
        Vector3 last = res.Rays[0].Points[^1];
        Assert.True(res.Rays.Count == 1 && Near(last.X, 0, 1e-6) && res.Blocked.Count == 1 && !res.ScreenHits.ContainsKey("du"),
            $"挡光板吸收光线 终点x={last.X:F4} blocked={res.Blocked.Count} rays={res.Rays.Count}");
        Assert.Equal(0f, res.Rays[0].Intensity);
        Assert.True(Near(res.Blocked[0].Intensity, 1, 1e-9));
    }

    // 20) 激光光束截面应为圆形（角点光线压回光束半径内）
    [Fact]
    public void Case20_LaserBeamCrossSection_IsCircular()
    {
        var src = El("s", ElementType.Laser, 0, 0, 100, 0, true, ("numRays", 441.0), ("beamDiameter", 2.0));
        var em = RayTracer.EmitRays(src);
        double maxR = 0;
        foreach (var r in em)
        {
            Vector3 p = r.Points[0];
            maxR = Math.Max(maxR, Hypot(p.Y, p.Z - 100));
        }
        Assert.True(maxR <= 1.0001, $"激光光束圆形截面 最大半径={maxR:F4}mm（应≤1）");
        Assert.Equal(400, em.Count); // 441 钳制到 400；激光网格 20×20
    }

    // 21) 结构光栅：透射强度按 T(u)=½(1+cos(2πu/Λ)) 调制
    [Fact]
    public void Case21_Grating_SinusoidalIntensityModulation()
    {
        var src = El("s", ElementType.Collimated, -200, 0, 100, 0, true, ("numRays", 100.0), ("beamDiameter", 20.0));
        var gr = El("g", ElementType.Grating, 0, 0, 100, 0, true,
            ("period", 4.0), ("depth", 1.0), ("phase", 0.0), ("width", 40.0), ("height", 40.0));
        var res = RayTracer.Trace(S(src, gr));
        Assert.True(res.Rays.Count == 100, $"光栅应命中全部 100 条光线：{res.Rays.Count}");

        // 平行光沿 +X，光栅在 x=0：入射点 y 就是发射点 y。该 y 在引擎内部是双精度值
        // fx*R（网格 10×10，角点压回圆域），用同一公式复现；同时核对输出的 float 起点与之一致。
        const int grid = 10;
        const double R = 10.0;
        double maxErr = 0;
        int k = 0;
        for (int i = 0; i < grid; i++)
        {
            for (int j = 0; j < grid; j++)
            {
                double fx = grid == 1 ? 0 : -1 + (2.0 * i) / (grid - 1);
                double fy = grid == 1 ? 0 : -1 + (2.0 * j) / (grid - 1);
                double m = Math.Sqrt(fx * fx + fy * fy);
                if (m > 1.001) { fx /= m; fy /= m; }
                double y = fx * R;
                Assert.Equal((float)y, res.Rays[k].Points[0].Y); // 起点 y 的 float 输出一致
                double expected = 0.5 * (1 + Math.Cos((2 * Math.PI * y) / 4));
                maxErr = Math.Max(maxErr, Math.Abs(res.RayIntensities[k] - expected));
                k++;
            }
        }
        Assert.True(res.Rays.Count > 10 && maxErr < 1e-9, $"光栅正弦强度调制 n={res.Rays.Count} 最大偏差={maxErr:E2}");
    }

    // 22) 结构光 + 样品条纹 → 莫尔条纹（周期 = 1/|1/Λ样 − 1/Λ光| = 1/|1/2 − 1/3| = 6 mm）
    [Fact]
    public void Case22_StructuredLight_MoireFringes()
    {
        const int BW = 160;
        var bmp = PatternBitmap.Create(BW, BW);
        for (int y = 0; y < BW; y++)
        {
            for (int x = 0; x < BW; x++)
            {
                double u = ((double)x / (BW - 1) - 0.5) * 20;
                bmp.Data[y * BW + x] = (int)Math.Floor((u + 10) / 2) % 2 == 0 ? (byte)255 : (byte)0;
            }
        }

        var src = El("s", ElementType.Laser, -560, 0, 100, 0, true, ("numRays", 441.0), ("wavelength", 450.0));
        var L1 = El("l1", ElementType.Lens, -500, 0, 100, 0, true, ("f", -30.0), ("diameter", 25.4));
        var L2 = El("l2", ElementType.Lens, -230, 0, 100, 0, true, ("f", 300.0), ("diameter", 25.4));
        var gr = El("g", ElementType.Grating, -150, 0, 100, 0, true,
            ("period", 3.0), ("depth", 1.0), ("phase", 0.0), ("width", 40.0), ("height", 40.0));
        var Lex = El("lx", ElementType.Lens, 0, 0, 100, 0, true, ("f", 150.0), ("diameter", 25.4));
        var dic = El("d", ElementType.Dichroic, 150, 0, 100, 45, true,
            ("cutoff", 505.0), ("Rshort", 0.98), ("Rlong", 0.04), ("diameter", 50.8));
        var obj = El("o", ElementType.Lens, 150, -150, 100, -90, true, ("f", 150.0), ("diameter", 25.4));
        var fl = El("f", ElementType.Fluorophore, 150, -300, 100, 90, true,
            ("width", 20.0), ("height", 20.0), ("exWL", 450.0), ("exBW", 40.0), ("emWL", 550.0), ("QY", 0.6),
            ("fan", 10.0), ("numRays", 1.0), ("emitMode", "horizontal"),
            ("pattern", "stripes"), ("patternPeriod", 2.0));
        var tube = El("t", ElementType.Lens, 150, 150, 100, 90, true, ("f", 150.0), ("diameter", 25.4));
        var cam = El("c", ElementType.Screen, 150, 300, 100, -90, true, ("width", 60.0), ("height", 60.0));

        var opts = new TraceOptions { Patterns = new Dictionary<string, PatternBitmap> { ["f"] = bmp } };
        var res = RayTracer.Trace(S(src, L1, L2, gr, Lex, dic, obj, fl, tube, cam), opts);
        var hits = Hits(res, "c");

        // 按 0.5mm 分箱统计平均强度，数局部极大值个数
        var bins = new Dictionary<int, (double Sum, int N)>();
        foreach (var h in hits)
        {
            int key = (int)Math.Floor((double)h.Uv.X / 0.5 + 0.5); // JS Math.round(h.uv[0]/0.5)
            bins.TryGetValue(key, out var b);
            bins[key] = (b.Sum + h.Intensity, b.N + 1);
        }
        var keys = bins.Keys.OrderBy(k => k).ToArray();
        double[] prof = keys.Select(k => bins[k].Sum / bins[k].N).ToArray();
        int maxima = 0;
        for (int i = 1; i + 1 < prof.Length; i++)
            if (prof[i] > prof[i - 1] && prof[i] >= prof[i + 1] && prof[i] > 0.05) maxima++;
        double mean = prof.Length > 0 ? prof.Average() : 0;
        double cv = prof.Length > 0 && mean != 0
            ? Math.Sqrt(prof.Average(v => (v - mean) * (v - mean))) / mean
            : 0;
        _output.WriteLine($"光斑{hits.Count} 极大值{maxima}个(理论≈3) 强度变异系数={cv:F2}");
        Assert.True(hits.Count > 50 && maxima >= 2 && maxima <= 5 && cv > 0.3,
            $"结构光莫尔条纹 光斑{hits.Count} 极大值{maxima}个(理论≈3) 强度变异系数={cv:F2}");
    }

    // ================================================================== 附加：公共辅助函数与选项

    [Fact]
    public void Extra_FilterT_AllFilterTypes_MatchOpticsJs()
    {
        var nd = El("nd", ElementType.Filter, 0, 0, 100, 0, true, ("ftype", "nd"), ("OD", 2.0));
        Assert.Equal(0.01, RayTracer.FilterT(nd, 550), 12);
        var ndDefault = El("nd0", ElementType.Filter, 0, 0, 100, 0, true, ("ftype", "nd"));
        Assert.Equal(0.1, RayTracer.FilterT(ndDefault, 550), 12); // OD ?? 1

        var lp = El("lp", ElementType.Filter, 0, 0, 100, 0, true, ("ftype", "lp"), ("cutoff", 550.0));
        Assert.Equal(0.02, RayTracer.FilterT(lp, 549.999));
        Assert.Equal(0.92, RayTracer.FilterT(lp, 550.0));
        Assert.Equal(0.92, RayTracer.FilterT(lp, 600.0));

        var sp = El("sp", ElementType.Filter, 0, 0, 100, 0, true, ("ftype", "sp"), ("cutoff", 550.0));
        Assert.Equal(0.92, RayTracer.FilterT(sp, 550.0));
        Assert.Equal(0.02, RayTracer.FilterT(sp, 550.001));

        var bp = El("bp", ElementType.Filter, 0, 0, 100, 0, true, ("ftype", "bp"), ("cutoff", 500.0), ("bandwidth", 20.0));
        Assert.Equal(0.9, RayTracer.FilterT(bp, 490.0));
        Assert.Equal(0.9, RayTracer.FilterT(bp, 510.0));
        Assert.Equal(0.02, RayTracer.FilterT(bp, 510.001));
        Assert.Equal(0.02, RayTracer.FilterT(bp, 489.999));

        var unknown = El("x", ElementType.Filter, 0, 0, 100, 0, true, ("ftype", "mystery"));
        Assert.Equal(1.0, RayTracer.FilterT(unknown, 550));
    }

    [Fact]
    public void Extra_DichroicR_SmoothTanhCutoff()
    {
        var el = El("d", ElementType.Dichroic, 0, 0, 100, 45, true,
            ("cutoff", 505.0), ("transition", 10.0), ("Rshort", 0.98), ("Rlong", 0.04));
        Assert.Equal(0.51, RayTracer.DichroicR(el, 505.0), 12); // 截止点正好是高低反射率的中点
        Assert.True(RayTracer.DichroicR(el, 450) > 0.979, "短波应高反");
        Assert.True(RayTracer.DichroicR(el, 550) < 0.041, "长波应高透");
        // 关于截止点中心对称：R(c-d) + R(c+d) = Rshort + Rlong
        Assert.Equal(1.02, RayTracer.DichroicR(el, 495) + RayTracer.DichroicR(el, 515), 12);
        // 缺省 transition=10 / cutoff=505 / Rshort=0.98 / Rlong=0.04
        var bare = El("d0", ElementType.Dichroic, 0, 0, 100, 45);
        Assert.Equal(RayTracer.DichroicR(el, 480), RayTracer.DichroicR(bare, 480), 12);
    }

    [Fact]
    public void Extra_GratingT_Stripes_Hex_AndClamping()
    {
        var g = El("g", ElementType.Grating, 0, 0, 100, 0, true, ("period", 4.0), ("depth", 1.0), ("phase", 0.0));
        Assert.Equal(1.0, RayTracer.GratingT(g, 0, 0), 12);
        Assert.Equal(0.5, RayTracer.GratingT(g, 1, 0), 12);
        Assert.Equal(0.0, RayTracer.GratingT(g, 2, 0), 12);
        Assert.Equal(0.5, RayTracer.GratingT(g, 3, 0), 12);
        // 条纹只看 u，与 v 无关
        Assert.Equal(RayTracer.GratingT(g, 1.25, 0), RayTracer.GratingT(g, 1.25, 7.5));

        // depth 钳制 [0,1]；depth=0 时恒为 1
        var flat = El("g0", ElementType.Grating, 0, 0, 100, 0, true, ("period", 4.0), ("depth", 0.0));
        Assert.Equal(1.0, RayTracer.GratingT(flat, 2, 0), 12);
        var over = El("g2", ElementType.Grating, 0, 0, 100, 0, true, ("period", 4.0), ("depth", 5.0));
        Assert.Equal(RayTracer.GratingT(g, 1, 0), RayTracer.GratingT(over, 1, 0), 12);

        // hex 六角晶格：T = (1−m) + (m/6)·Σ cos(...)。原点三束同相 → 1−m+m/2 = 0.5；相位 π 时 Σ=−3 → −0.5 被钳制到 0
        var hex = El("gh", ElementType.Grating, 0, 0, 100, 0, true,
            ("period", 3.0), ("depth", 1.0), ("phase", 0.0), ("pattern", "hex"));
        Assert.Equal(0.5, RayTracer.GratingT(hex, 0, 0), 12);
        var hexInv = El("gh2", ElementType.Grating, 0, 0, 100, 0, true,
            ("period", 3.0), ("depth", 1.0), ("phase", 180.0), ("pattern", "hex"));
        Assert.Equal(0.0, RayTracer.GratingT(hexInv, 0, 0), 12);
        // 六重对称：绕原点转 60° 数值不变
        double u0 = 0.7, v0 = 0.4;
        double ur = u0 * Math.Cos(Math.PI / 3) - v0 * Math.Sin(Math.PI / 3);
        double vr = u0 * Math.Sin(Math.PI / 3) + v0 * Math.Cos(Math.PI / 3);
        Assert.Equal(RayTracer.GratingT(hex, u0, v0), RayTracer.GratingT(hex, ur, vr), 12);
        for (double u = -3; u <= 3; u += 0.37)
            Assert.InRange(RayTracer.GratingT(hex, u, 0.3 * u), 0.0, 1.0);
    }

    [Fact]
    public void Extra_WhiteLight_ThreeFixedWavelengthsAndColors()
    {
        var src = El("s", ElementType.Collimated, 0, 0, 100, 0, true, ("numRays", 2.0), ("beamDiameter", 2.0), ("white", true));
        var em = RayTracer.EmitRays(src);
        Assert.Equal(3, em.Count);
        // 固定色：450nm 蓝 #3b82f6 / 546nm 绿 #22c55e / 656nm 红 #ef4444（不是 wlToColor 的计算值）
        Assert.Equal(new[] { "#3b82f6", "#22c55e", "#ef4444" }, em.Select(r => Hex(r.Color)).ToArray());
        // 经一次真实追迹核对三条折线的波长
        var screen = El("sc", ElementType.Screen, 50, 0, 100, 0, true, ("width", 100.0), ("height", 100.0));
        var res = RayTracer.Trace(S(src, screen));
        var hits = Hits(res, "sc");
        Assert.Equal(3, hits.Count);
        Assert.Equal(new[] { 450.0, 546.0, 656.0 }, hits.Select(h => h.WavelengthNm).OrderBy(w => w).ToArray());
        Assert.Equal(new[] { SceneColor.FromHex("#3b82f6"), SceneColor.FromHex("#22c55e"), SceneColor.FromHex("#ef4444") },
            res.Rays.Select(r => r.Color).ToArray());
    }

    [Fact]
    public void Extra_CollectElementHits_And_HitSides()
    {
        // 从 -X 入射（d·w > 0）→ Plus；从 +X 侧朝 -X 入射（d·w < 0）→ Minus
        var srcPlus = El("sp", ElementType.Laser, -300, 0, 100, 0, true, ("numRays", 1.0));
        var srcMinus = El("sm", ElementType.Laser, 300, 0, 100, 180, true, ("numRays", 1.0));
        var mirror = El("m", ElementType.Mirror, 0, 0, 100, 45, true, ("width", 60.0), ("height", 60.0));

        var res = RayTracer.Trace(S(srcPlus, srcMinus, mirror));
        Assert.True(res.ElemHits.ContainsKey("m"));
        Assert.Equal(new HitSides(1, 1), res.ElemHits["m"]);
        Assert.False(res.ElemHits.ContainsKey("sp"));
        Assert.False(res.ElemHits.ContainsKey("sm"));

        var resOff = RayTracer.Trace(S(srcPlus, srcMinus, mirror), new TraceOptions { CollectElementHits = false });
        Assert.Empty(resOff.ElemHits);
        Assert.Equal(2, resOff.Rays.Count);
    }

    [Fact]
    public void Extra_HiddenElements_AreNotTraced()
    {
        var src = El("s", ElementType.Laser, -300, 0, 100, 0, true, ("numRays", 1.0));
        var lens = El("l", ElementType.Lens, 0, 0, 100, 0, true, ("f", 100.0), ("diameter", 50.0));
        lens.Visible = false;
        var screen = El("sc", ElementType.Screen, 50, 0, 100, 0, true, ("width", 100.0), ("height", 100.0));
        var res = RayTracer.Trace(S(src, lens, screen));
        Assert.False(res.ElemHits.ContainsKey("l"));
        Assert.Single(res.ScreenHits["sc"]);
        // 隐藏光源不发射
        src.Visible = false;
        var res2 = RayTracer.Trace(S(src, lens, screen));
        Assert.Empty(res2.Rays);
        Assert.Empty(res2.ScreenHits);
    }

    [Fact]
    public void Extra_PrismDispersionOption_OnlyUsedWhenElementHasNoDispersionParam()
    {
        // 同一个无 dispersion 参数的棱镜：关/开 opts.Dispersion 决定是否按 0.008 做 Cauchy 色散
        var prism = El("p", ElementType.Prism, 0, 0, 100, -40.5, false,
            ("apexAngle", 60.0), ("baseAngle", 60.0), ("side", 60.0), ("height", 40.0), ("n", 1.5168));
        double ExitAngle(double wl, bool dispersion)
        {
            var src = El("s", ElementType.Laser, -250, 0, 100, 0, true, ("numRays", 1.0), ("wavelength", wl));
            var res = RayTracer.Trace(S(src, prism), new TraceOptions { Dispersion = dispersion });
            var r = res.Rays[0];
            Vector3 a = r.Points[^2], b = r.Points[^1];
            return Deg(Math.Atan2(b.Y - a.Y, b.X - a.X));
        }
        double off450 = ExitAngle(450, false), off450On = ExitAngle(450, true);
        double off650Off = ExitAngle(650, false);
        Assert.Equal(off450, off650Off, 9);                // 关：与波长无关
        Assert.True(off450On - off450 > 0.1, $"开：450nm 蓝光折射率更大，应偏得更多（{off450:F3}° → {off450On:F3}°）");

        // 元件自己带 dispersion（含显式 0）时优先用元件参数，不受 opts.Dispersion 影响
        var p0 = El("p0", ElementType.Prism, 0, 0, 100, -40.5, false,
            ("apexAngle", 60.0), ("baseAngle", 60.0), ("side", 60.0), ("height", 40.0), ("n", 1.5168), ("dispersion", 0.0));
        var src450 = El("s", ElementType.Laser, -250, 0, 100, 0, true, ("numRays", 1.0), ("wavelength", 450.0));
        var r0 = RayTracer.Trace(S(src450, p0), new TraceOptions { Dispersion = true }).Rays[0];
        Vector3 a0 = r0.Points[^2], b0 = r0.Points[^1];
        Assert.Equal(ExitAngle(450, false), Deg(Math.Atan2(b0.Y - a0.Y, b0.X - a0.X)), 9);
    }

    // ================================================================== 光束包络（TraceResult.Beams）

    // 平行光 + f=100 凸透镜（200mm 处放光屏截住再发散回来的光束）：
    // 光源面/透镜面半径 = 光束半径 10mm；焦点（x=100）处半径≈0；焦点后重新张开到 10mm。
    [Fact]
    public void Beams_CollimatedLens_FocusPinchesThenReopens()
    {
        var src = El("s", ElementType.Collimated, -300, 0, 100, 0, true, ("numRays", 25.0), ("beamDiameter", 20.0));
        var lens = El("l", ElementType.Lens, 0, 0, 100, 0, true, ("f", 100.0), ("diameter", 60.0));
        var screen = El("sc", ElementType.Screen, 200, 0, 100, 0, true, ("width", 100.0), ("height", 100.0));
        var res = RayTracer.Trace(S(src, lens, screen));
        Assert.Equal(25, res.Rays.Count);
        var beam = Assert.Single(res.Beams);
        var secs = beam.Sections;
        foreach (var s in secs)
            _output.WriteLine($"section C=({s.Center.X:F3},{s.Center.Y:F3},{s.Center.Z:F3}) R={s.Radius:F5} I={s.Intensity:F4}");

        Assert.True(secs.Count >= 4, $"应含 光源面/透镜面/焦点/光屏 至少 4 个截面，实际 {secs.Count}");
        // 光源面（x=-300）与透镜面（x=0）：半径 = 光束直径 20mm 的一半。
        Assert.True(Near(secs[0].Center.X, -300, 1e-2) && Near(secs[0].Radius, 10, 0.05),
            $"首截面（光源面）应 R≈10mm：x={secs[0].Center.X:F3} R={secs[0].Radius:F4}");
        Assert.True(Near(secs[1].Center.X, 0, 1e-2) && Near(secs[1].Radius, 10, 0.05),
            $"透镜面应 R≈10mm：x={secs[1].Center.X:F3} R={secs[1].Radius:F4}");

        // 找到最细的截面：应位于焦点 x≈100，半径趋近 0。
        int minIdx = 0;
        for (int i = 1; i < secs.Count; i++)
            if (secs[i].Radius < secs[minIdx].Radius) minIdx = i;
        Assert.True(minIdx > 1 && minIdx < secs.Count - 1, $"焦点截面应在中间，实际下标 {minIdx}");
        Assert.True(secs[minIdx].Radius < 0.05f, $"焦点处半径应≈0，实际 {secs[minIdx].Radius:F5}mm");
        Assert.True(Near(secs[minIdx].Center.X, 100, 1.0) && Near(secs[minIdx].Center.Y, 0, 0.1) && Near(secs[minIdx].Center.Z, 100, 0.1),
            $"焦点应在 (100,0,100)：实际 ({secs[minIdx].Center.X:F3},{secs[minIdx].Center.Y:F3},{secs[minIdx].Center.Z:F3})");

        // 焦点之后重新张开：末截面（光屏 x=200）半径回到 ≈10mm，且远大于焦点半径。
        var last = secs[^1];
        Assert.True(Near(last.Center.X, 200, 1e-2) && Near(last.Radius, 10, 0.1),
            $"焦点后末截面应重新张开到 R≈10mm：x={last.Center.X:F3} R={last.Radius:F4}");
        Assert.True(last.Radius > secs[minIdx].Radius * 100, "焦点后束宽应显著大于焦点处");
        Assert.All(secs, s => Assert.True(Near(s.Intensity, 1, 1e-6), $"无损耗透镜/光屏各截面强度应为 1：{s.Intensity}"));
    }

    // 平板分束镜 R=0.5：透射与反射各自成一条光束，最终截面强度各 0.5；
    // 透射束第一段（分束前）强度仍为 1，证明截面强度是「进入该段时」的强度。
    [Fact]
    public void Beams_PlateBeamSplitter_TwoBeamsEachHalfIntensity()
    {
        var src = El("s", ElementType.Laser, -300, 0, 100, 0, true, ("numRays", 1.0));
        var bs = El("bs", ElementType.BeamSplitter, 0, 0, 100, 45, true, ("shape", "plate"), ("R", 0.5), ("diameter", 50.0));
        var res = RayTracer.Trace(S(src, bs));
        Assert.Equal(2, res.Beams.Count);
        Assert.Contains(res.Beams, b => b.Key.Contains(">bs!T", StringComparison.Ordinal));
        Assert.Contains(res.Beams, b => b.Key.Contains(">bs!R", StringComparison.Ordinal));
        foreach (var beam in res.Beams)
        {
            Assert.False(beam.IsEmission);
            var secs = beam.Sections;
            Assert.True(Near(secs[^1].Intensity, 0.5, 1e-6),
                $"分束后光束最终强度应为 0.5：key={beam.Key} 实际 {secs[^1].Intensity:R}");
        }
        var trans = res.Beams.Single(b => b.Key.Contains(">bs!T", StringComparison.Ordinal));
        Assert.True(Near(trans.Sections[0].Intensity, 1, 1e-6), $"透射束分束前强度应为 1：实际 {trans.Sections[0].Intensity:R}");
        Assert.True(Near(trans.Sections[^1].Intensity, 0.5, 1e-6));
    }

    // ND 滤光片 OD=2：滤光片之前强度 1，滤光片之后所有截面（含最终截面）平均强度≈0.01。
    [Fact]
    public void Beams_NeutralDensityFilter_AfterSectionsIntensityPoint01()
    {
        var src = El("s", ElementType.Laser, -300, 0, 100, 0, true, ("numRays", 9.0));
        var nd = El("nd", ElementType.Filter, 0, 0, 100, 0, true, ("ftype", "nd"), ("OD", 2.0), ("diameter", 25.4));
        var res = RayTracer.Trace(S(src, nd));
        var beam = Assert.Single(res.Beams);
        var secs = beam.Sections;
        Assert.True(secs.Count == 3, $"平行光过薄滤光片应为 3 个边界截面（光源面/滤光片面/延长线终点），实际 {secs.Count}");
        Assert.True(Near(secs[0].Center.X, -300, 1e-2) && Near(secs[0].Intensity, 1, 1e-6),
            $"滤光片前强度应为 1：x={secs[0].Center.X:F3} I={secs[0].Intensity:R}");
        Assert.True(Near(secs[1].Center.X, 0, 1e-2), $"第二截面应在滤光片面 x≈0：{secs[1].Center.X:F3}");
        Assert.True(Near(secs[1].Intensity, 0.01, 1e-6), $"滤光片之后截面强度应≈0.01：实际 {secs[1].Intensity:R}");
        Assert.True(Near(secs[^1].Intensity, 0.01, 1e-6), $"末截面（最终强度）应≈0.01：实际 {secs[^1].Intensity:R}");
    }

    // 白光棱镜：按颜色分成三条光束，颜色互不相同且为固定的蓝/绿/红；单光线组半径固定 0.6mm。
    [Fact]
    public void Beams_WhiteLightPrism_ThreeDistinctColorBeams()
    {
        var prism = El("p", ElementType.Prism, 0, 0, 100, 180 + 30, false,
            ("apexAngle", 60.0), ("baseAngle", 60.0), ("side", 60.0), ("height", 40.0), ("n", 1.5168), ("dispersion", 0.008));
        var src = El("s", ElementType.Collimated, -250, 0, 100, 0, true,
            ("numRays", 1.0), ("beamDiameter", 1.0), ("white", true));
        var screen = El("sc", ElementType.Screen, 250, 0, 100, 0, true, ("width", 120.0), ("height", 120.0));
        var res = RayTracer.Trace(S(src, prism, screen));
        Assert.Equal(3, res.Beams.Count);
        Assert.Equal(3, res.Beams.Select(b => b.Color).Distinct().Count());
        var expected = new[] { SceneColor.FromHex("#3b82f6"), SceneColor.FromHex("#22c55e"), SceneColor.FromHex("#ef4444") };
        foreach (var color in expected)
        {
            var beam = Assert.Single(res.Beams, b => b.Color == color);
            Assert.False(beam.IsEmission);
            Assert.All(beam.Sections, s => Assert.Equal(0.6f, s.Radius));
        }
        Assert.All(res.Beams, b => Assert.StartsWith("s>p", b.Key));
    }

    // 荧光样品：激发光线最终强度为 0 被过滤；存在 IsEmission=true 的荧光光束（sourceId=fluorophore，颜色 550nm）。
    [Fact]
    public void Beams_Fluorophore_EmissionBeamExists()
    {
        var src = El("s", ElementType.Laser, -200, 0, 100, 0, true, ("numRays", 1.0), ("wavelength", 450.0));
        var fl = El("f", ElementType.Fluorophore, 0, 0, 100, 0, true,
            ("exWL", 450.0), ("exBW", 40.0), ("emWL", 550.0), ("QY", 0.6), ("fan", 10.0), ("numRays", 5.0), ("emitMode", "horizontal"));
        var res = RayTracer.Trace(S(src, fl));
        Assert.NotEmpty(res.Beams);
        Assert.All(res.Beams, b => Assert.True(b.IsEmission, $"激发光被吸收（最终强度 0）不应输出光束：{b.Key}"));
        var em = Assert.Single(res.Beams, b => b.IsEmission);
        Assert.Equal(WavelengthColor.ToSceneColor(550), em.Color);
        Assert.StartsWith("f|em|f1|", em.Key); // 发射元件 id=f、发射光、水平扇面族 1
        Assert.True(em.Sections.Count >= 2);
        // 5 条发射光线总强度 = QY = 0.6 → 每条 0.12；进入首段与最终截面平均强度均为 0.12。
        Assert.True(Near(em.Sections[0].Intensity, 0.12, 1e-6), $"发射首段平均强度应 0.12：{em.Sections[0].Intensity:R}");
        Assert.True(Near(em.Sections[^1].Intensity, 0.12, 1e-6), $"发射末截面平均强度应 0.12：{em.Sections[^1].Intensity:R}");
    }

    // 点光源 fanMode=cross：水平/竖直两族命中序列完全相同，但必须分成两条光束（不能合成实心锥）。
    [Fact]
    public void Beams_PointSource_CrossFan_SplitsIntoTwoFamilyBeams()
    {
        var src = El("s", ElementType.Point, -200, 0, 100, 0, true, ("numRays", 3.0), ("fan", 30.0), ("fanMode", "cross"));
        var res = RayTracer.Trace(S(src));
        Assert.Equal(6, res.Rays.Count);
        Assert.Equal(2, res.Beams.Count);
        Assert.Contains(res.Beams, b => b.Key.Contains("|f1|", StringComparison.Ordinal));
        Assert.Contains(res.Beams, b => b.Key.Contains("|f2|", StringComparison.Ordinal));
        // 同一族 3 条光线同源出发：首截面（点光源处）半径退化为 0，末截面（2000mm 延长线）张开；
        // 两族各自成束，目标时会把每族 3 条折线的扇形并成一个实心锥。
        Assert.All(res.Beams, b => Assert.Equal(2, b.Sections.Count));
        Assert.All(res.Beams, b => Assert.True(b.Sections[0].Radius < 1e-4f));
        Assert.All(res.Beams, b => Assert.True(b.Sections[^1].Radius > 100f));
    }

    // 单条（极少）光线：整组用固定细光束半径 0.6mm，不因仅一条光线而退化为 0。
    [Fact]
    public void Beams_SingleRayLaser_ThinBeamRadiusPoint6mm()
    {
        var src = El("s", ElementType.Laser, -300, 0, 100, 0, true, ("numRays", 1.0));
        var res = RayTracer.Trace(S(src));
        Assert.Single(res.Rays);
        var beam = Assert.Single(res.Beams);
        Assert.Equal(2, beam.Sections.Count);
        Assert.All(beam.Sections, s => Assert.Equal(0.6f, s.Radius));
        Assert.True(Near(beam.Sections[0].Center.X, -300, 1e-2));
        Assert.True(Near(beam.Sections[^1].Center.X, 1700, 1e-2)); // -300 + 2000mm 延长线
        Assert.True(Near(beam.Sections[0].Intensity, 1, 1e-6) && Near(beam.Sections[^1].Intensity, 1, 1e-6));
    }

    // ================================================================== 性能（非严格门槛；实测值见测试输出）

    /// <summary>
    /// 显微预设（12 元件；激光 numRays=441 被钳制为 400）单次 Trace 的耗时实测。
    /// 仅做宽松的上限保护以避免机器繁忙时误报；目标 &lt; 10 ms 以 Release 实测为准。
    /// </summary>
    [Fact]
    public void Perf_MicroscopePreset_SingleTrace()
    {
        var scene = BuildMicroscopePreset();
        var opts = new TraceOptions { MaxSegments = 64 };
        // 预热（JIT + 静态初始化）
        TraceResult res = RayTracer.Trace(scene, opts);
        for (int i = 0; i < 5; i++) RayTracer.Trace(scene, opts);

        const int runs = 40;
        double[] times = new double[runs];
        var sw = new System.Diagnostics.Stopwatch();
        for (int i = 0; i < runs; i++)
        {
            sw.Restart();
            RayTracer.Trace(scene, opts);
            sw.Stop();
            times[i] = sw.Elapsed.TotalMilliseconds;
        }
        Array.Sort(times);
        double median = times[runs / 2];
        double min = times[0];
        _output.WriteLine($"显微预设：{res.Rays.Count} 条光线，{res.Beams.Count} 条光束，{scene.Elements.Count} 个元件；单次 Trace（含光束分组）中位数 {median:F3} ms，最快 {min:F3} ms，最慢 {times[runs - 1]:F3} ms");
        Assert.True(res.Rays.Count > 100, $"显微预设应产生大量光线：{res.Rays.Count}");
        Assert.NotEmpty(res.Beams);
        Assert.True(median < 50, $"单次 Trace 中位数 {median:F2} ms 超出宽松保护线 50 ms");
    }

    /// <summary>presets.json 的 preset-scope（宽场荧光显微镜，12 元件）。</summary>
    private static Scene BuildMicroscopePreset()
    {
        var scene = S(
            El("laser-1", ElementType.Laser, -560, 0, 100, 0, true, ("numRays", 441.0), ("wavelength", 450.0), ("color", "#0046ff")),
            El("lens-1", ElementType.Lens, -500, 0, 100, 0, true, ("f", -30.0), ("diameter", 25.4)),
            El("lens-2", ElementType.Lens, -230, 0, 100, 0, true, ("f", 300.0), ("diameter", 25.4)),
            El("grating-1", ElementType.Grating, -150, 0, 100, 0, true, ("period", 3.0), ("depth", 0.0), ("phase", 0.0), ("width", 40.0), ("height", 40.0)),
            El("filter-1", ElementType.Filter, -80, 0, 100, 0, true, ("ftype", "bp"), ("cutoff", 450.0), ("bandwidth", 40.0), ("diameter", 25.4)),
            El("lens-3", ElementType.Lens, 0, 0, 100, 0, true, ("f", 150.0), ("diameter", 25.4)),
            El("dichroic-1", ElementType.Dichroic, 150, 0, 100, 45, true, ("cutoff", 505.0), ("Rshort", 0.98), ("Rlong", 0.04), ("diameter", 50.8)),
            El("dump-1", ElementType.Dump, 330, 0, 100, 180, true, ("width", 60.0), ("height", 60.0)),
            El("lens-4", ElementType.Lens, 150, -150, 100, -90, true, ("f", 150.0), ("diameter", 25.4)),
            El("fluorophore-1", ElementType.Fluorophore, 150, -300, 100, 90, true, ("width", 20.0), ("height", 20.0), ("exWL", 450.0), ("exBW", 40.0), ("emWL", 550.0), ("QY", 0.6), ("fan", 10.0), ("numRays", 1.0), ("emitMode", "horizontal"), ("pattern", "uniform"), ("patternPeriod", 4.0)),
            El("lens-5", ElementType.Lens, 150, 150, 100, 90, true, ("f", 150.0), ("diameter", 25.4)),
            El("screen-1", ElementType.Screen, 150, 300, 100, -90, true, ("width", 60.0), ("height", 60.0)));
        return scene;
    }

    private static string Hex(SceneColor color) =>
        $"#{((int)Math.Round(color.R * 255f)):x2}{((int)Math.Round(color.G * 255f)):x2}{((int)Math.Round(color.B * 255f)):x2}";
}
