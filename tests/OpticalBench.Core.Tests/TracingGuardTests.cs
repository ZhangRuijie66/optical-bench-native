using System.Numerics;
using OpticalBench.Core.Model;
using OpticalBench.Core.Theme;
using OpticalBench.Core.Tracing;
using Xunit;

namespace OpticalBench.Core.Tests;

/// <summary>
/// P0 修复的守卫回归测试：
///   缺陷一 —— 追迹 4000 条路径硬上限静默丢结果（TraceOptions.MaxPaths / TraceResult.Truncated / DroppedPaths）；
///   缺陷二 —— NaN 一路传到渲染层（二向色 transition=0、光栅 period=0、荧光 QY 越界、成像 s=f 除零）。
/// 原有物理口径的回归测试仍在 OpticsTests.cs，这里只守「极端输入不产生 NaN/Inf、截断可见」。
/// </summary>
public class TracingGuardTests
{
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

    private static bool Finite(double x) => double.IsFinite(x);

    // ================================================================== 缺陷二：二向色 transition = 0

    [Fact]
    public void Dichroic_TransitionZero_AtCutoff_IsFiniteAndOneOfTheTwoReflectances()
    {
        var el = El("d", ElementType.Dichroic, 0, 0, 100, 45, true,
            ("cutoff", 505.0), ("transition", 0.0), ("Rshort", 0.98), ("Rlong", 0.04));

        double r = RayTracer.DichroicR(el, 505.0);
        Assert.True(Finite(r), $"transition=0 且 wl==cutoff 时反射率应为有限值，实际 {r}");
        Assert.True(r == 0.98 || r == 0.04, $"wl==cutoff 的硬边极限应等于 rShort 或 rLong，实际 {r}");
        Assert.Equal(0.04, r); // wl >= cutoff → rLong（tanh 阶跃的极限）
    }

    [Fact]
    public void Dichroic_TransitionZero_HardEdge_Sides()
    {
        var el = El("d", ElementType.Dichroic, 0, 0, 100, 45, true,
            ("cutoff", 505.0), ("transition", 0.0), ("Rshort", 0.98), ("Rlong", 0.04));

        Assert.Equal(0.98, RayTracer.DichroicR(el, 450.0));  // wl < cutoff → rShort
        Assert.Equal(0.04, RayTracer.DichroicR(el, 550.0));  // wl > cutoff → rLong
        Assert.Equal(0.98, RayTracer.DichroicR(el, 504.999));
        Assert.Equal(0.04, RayTracer.DichroicR(el, 505.001));
    }

    [Fact]
    public void Dichroic_TransitionNearZero_TreatedAsHardEdge()
    {
        var el = El("d", ElementType.Dichroic, 0, 0, 100, 45, true,
            ("cutoff", 505.0), ("transition", 1e-13), ("Rshort", 0.98), ("Rlong", 0.04));

        double r = RayTracer.DichroicR(el, 505.0);
        Assert.True(Finite(r));
        Assert.True(r == 0.98 || r == 0.04);
    }

    [Fact]
    public void Dichroic_RShortAboveOne_IsClampedToOne()
    {
        var el = El("d", ElementType.Dichroic, 0, 0, 100, 45, true,
            ("cutoff", 505.0), ("transition", 0.0), ("Rshort", 5.0), ("Rlong", 0.04));

        Assert.Equal(1.0, RayTracer.DichroicR(el, 450.0));
        // transition ≠ 0 时也钳（此前 rShort=5 会让反射率 > 1）
        el.Params.SetValue("transition", 10.0);
        double r = RayTracer.DichroicR(el, 450.0);
        Assert.True(Finite(r) && r <= 1.0 && r >= 0.0, $"rShort=5 应被钳到 [0,1]，实际 {r}");
    }

    [Fact]
    public void Dichroic_NonFiniteInputs_NeverReturnNaN()
    {
        var el0 = El("d", ElementType.Dichroic, 0, 0, 100, 45, true,
            ("cutoff", 505.0), ("transition", 0.0), ("Rshort", 0.98), ("Rlong", 0.04));

        // NaN / Inf 波长、NaN 过渡宽度
        foreach (double wl in new[] { double.NaN, double.PositiveInfinity, double.NegativeInfinity })
            Assert.True(Finite(RayTracer.DichroicR(el0, wl)), $"wl={wl} 应返回有限值");

        el0.Params.SetValue("transition", double.NaN);
        Assert.True(Finite(RayTracer.DichroicR(el0, 505.0)));

        el0.Params.SetValue("transition", double.PositiveInfinity);
        Assert.True(Finite(RayTracer.DichroicR(el0, 505.0)));
    }

    [Fact]
    public void Dichroic_TransitionNonZero_MatchesOriginalFormulaBitForBit()
    {
        // 现有口径：s = 0.5*(1 - tanh((wl - cutoff)/transition))，不能因守卫而改变
        var el = El("d", ElementType.Dichroic, 0, 0, 100, 45, true,
            ("cutoff", 505.0), ("transition", 10.0), ("Rshort", 0.98), ("Rlong", 0.04));
        foreach (double wl in new[] { 450.0, 500.0, 505.0, 510.0, 550.0 })
        {
            double s = 0.5 * (1 - Math.Tanh((wl - 505.0) / 10.0));
            double expected = 0.04 + (0.98 - 0.04) * s;
            Assert.Equal(expected, RayTracer.DichroicR(el, wl));
        }
    }

    [Fact]
    public void Dichroic_TransitionZero_TraceProducesNoNaN()
    {
        var src = El("s", ElementType.Laser, -300, 0, 100, 0, true, ("numRays", 1.0), ("wavelength", 505.0));
        var dic = El("d", ElementType.Dichroic, 0, 0, 100, 45, true,
            ("cutoff", 505.0), ("transition", 0.0), ("Rshort", 0.98), ("Rlong", 0.04), ("diameter", 50.8));
        var res = RayTracer.Trace(S(src, dic));
        Assert.NotEmpty(res.Rays);
        Assert.All(res.RayIntensities, x => Assert.True(Finite(x), $"强度出现非有限值 {x}"));
        Assert.All(res.Rays, r => Assert.All(r.Points, p =>
            Assert.True(Finite(p.X) && Finite(p.Y) && Finite(p.Z), "光路点出现非有限值")));
    }

    // ================================================================== 缺陷二：光栅 period ≤ 0

    [Fact]
    public void Grating_PeriodZero_ReturnsMeanValue_Stripes()
    {
        var g = El("g", ElementType.Grating, 0, 0, 100, 0, true,
            ("period", 0.0), ("depth", 1.0), ("phase", 0.0), ("pattern", "stripes"));

        double t = RayTracer.GratingT(g, 1.0, 0.0);
        Assert.True(Finite(t), $"period=0 强度应为有限值，实际 {t}");
        Assert.Equal(0.5, t, 12); // 1 - m + m*0.5 = 0.5
    }

    [Fact]
    public void Grating_PeriodZero_ReturnsMeanValue_Hex()
    {
        var g = El("g", ElementType.Grating, 0, 0, 100, 0, true,
            ("period", 0.0), ("depth", 0.4), ("phase", 0.0), ("pattern", "hex"));

        double t = RayTracer.GratingT(g, 1.0, 0.0);
        Assert.True(Finite(t));
        Assert.Equal(0.6, t, 12); // 1 - m
    }

    [Fact]
    public void Grating_NegativeOrNanPeriod_IsFiniteMeanValue()
    {
        foreach (double period in new[] { -3.0, double.NaN, double.PositiveInfinity })
        {
            var gs = El("g", ElementType.Grating, 0, 0, 100, 0, true,
                ("period", period), ("depth", 1.0), ("phase", 0.0), ("pattern", "stripes"));
            Assert.Equal(0.5, RayTracer.GratingT(gs, 0.7, 0.2), 12);

            var gh = El("g", ElementType.Grating, 0, 0, 100, 0, true,
                ("period", period), ("depth", 0.6), ("phase", 0.0), ("pattern", "hex"));
            Assert.Equal(0.4, RayTracer.GratingT(gh, 0.7, 0.2), 12);
        }
    }

    [Fact]
    public void Grating_PeriodZero_TraceProducesNoNaN()
    {
        var src = El("s", ElementType.Laser, -200, 0, 100, 0, true, ("numRays", 1.0), ("wavelength", 650.0));
        var g = El("g", ElementType.Grating, 0, 0, 100, 0, true,
            ("period", 0.0), ("depth", 1.0), ("phase", 0.0), ("width", 40.0), ("height", 40.0));
        var screen = El("sc", ElementType.Screen, 100, 0, 100, 0, true, ("width", 80.0), ("height", 80.0));
        var res = RayTracer.Trace(S(src, g, screen));
        Assert.All(res.RayIntensities, x => Assert.True(Finite(x)));
        Assert.All(res.Rays, r => Assert.All(r.Points, p =>
            Assert.True(Finite(p.X) && Finite(p.Y) && Finite(p.Z))));
        var hits = res.ScreenHits["sc"];
        Assert.All(hits, h => Assert.True(Finite(h.Intensity)));
    }

    // ================================================================== 缺陷二：荧光 QY 钳制

    [Fact]
    public void Fluorophore_QyAboveOne_DoesNotAmplifyEnergy()
    {
        var src = El("s", ElementType.Laser, -200, 0, 100, 0, true, ("numRays", 1.0), ("wavelength", 450.0));
        var fl = El("f", ElementType.Fluorophore, 0, 0, 100, 0, true,
            ("exWL", 450.0), ("exBW", 40.0), ("emWL", 550.0), ("QY", 5.0), ("fan", 10.0), ("numRays", 5.0),
            ("emitMode", "horizontal"));
        var res = RayTracer.Trace(S(src, fl));
        double sumI = 0;
        int emCount = 0;
        for (int i = 0; i < res.Rays.Count; i++)
            if (res.Rays[i].IsEmission) { emCount++; sumI += res.RayIntensities[i]; }

        Assert.True(emCount > 0, "应有荧光发射光线");
        Assert.True(sumI <= 1.0 + 1e-9, $"QY=5 时荧光总强度 {sumI} 不得超过入射强度 1");
        Assert.Equal(1.0, sumI, 9); // 钳到 1 后，总强度 = 1
    }

    [Fact]
    public void Fluorophore_NegativeQy_ClampedToZero_NoEmission()
    {
        var src = El("s", ElementType.Laser, -200, 0, 100, 0, true, ("numRays", 1.0), ("wavelength", 450.0));
        var fl = El("f", ElementType.Fluorophore, 0, 0, 100, 0, true,
            ("exWL", 450.0), ("exBW", 40.0), ("emWL", 550.0), ("QY", -1.0), ("fan", 10.0), ("numRays", 5.0),
            ("emitMode", "horizontal"));
        var res = RayTracer.Trace(S(src, fl));
        Assert.DoesNotContain(res.Rays, r => r.IsEmission);
        // 激发光被吸收，以强度 0 收尾
        Assert.All(res.RayIntensities, x => Assert.True(Finite(x) && x >= 0));
    }

    // ================================================================== 缺陷二：成像 s = f 除零

    [Fact]
    public void Imaging_ObjectAtFocus_NoNaNInf_RealFalse()
    {
        var src = El("s", ElementType.Point, 0, 0, 100, 0, true, ("numRays", 5.0), ("fan", 10.0));
        var lens = El("l", ElementType.Lens, 100, 0, 100, 0, true, ("f", 100.0), ("diameter", 60.0));
        var img = Imaging.ComputeImaging(S(src, lens));

        Assert.Single(img);
        var r = img[0];
        Assert.Equal(100.0, r.S, 9);
        Assert.False(double.IsNaN(r.Sp), "s=f 时 Sp 不得为 NaN");
        Assert.True(double.IsPositiveInfinity(r.Sp), $"s=f 时 Sp 应为 +∞：{r.Sp}");
        Assert.Equal(0.0, r.M);
        Assert.False(r.Real);
        Assert.True(Finite(r.ImagePos.X) && Finite(r.ImagePos.Y) && Finite(r.ImagePos.Z),
            $"ImagePos 应为有限值：{r.ImagePos}");
    }

    [Fact]
    public void Imaging_ObjectAtFocus_FollowingLens_AlsoNoNaN()
    {
        var src = El("s", ElementType.Point, 0, 0, 100, 0, true, ("numRays", 5.0), ("fan", 10.0));
        var l1 = El("l1", ElementType.Lens, 100, 0, 100, 0, true, ("f", 100.0), ("diameter", 60.0));
        var l2 = El("l2", ElementType.Lens, 300, 0, 100, 0, true, ("f", 50.0), ("diameter", 60.0));
        var img = Imaging.ComputeImaging(S(src, l1, l2));

        Assert.Equal(2, img.Count);
        foreach (var r in img)
        {
            Assert.False(double.IsNaN(r.S), $"S 为 NaN：{r.S}");
            Assert.False(double.IsNaN(r.Sp), $"Sp 为 NaN：{r.Sp}");
            Assert.True(Finite(r.M), $"M 非有限：{r.M}");
            Assert.True(Finite(r.ImagePos.X) && Finite(r.ImagePos.Y) && Finite(r.ImagePos.Z));
        }
        // 第一片：s=f → sp=+∞、m=0；下一片透镜物在无穷远：s = +∞、sp = f、m = 0
        Assert.True(double.IsPositiveInfinity(img[0].Sp));
        Assert.Equal(0.0, img[0].M);
        Assert.True(double.IsPositiveInfinity(img[1].S));
        Assert.Equal(50.0, img[1].Sp);
        Assert.Equal(0.0, img[1].M);
    }

    [Fact]
    public void Imaging_ObjectAtFocus_WithOffAxisObj_NoNaN()
    {
        // 非共轴景物（hasObjOff 路径）也不应被 m=0 弄得 NaN
        var src = El("s", ElementType.Point, 0, 5, 100, 0, true, ("numRays", 5.0), ("fan", 10.0));
        var lens = El("l", ElementType.Lens, 100, 0, 100, 0, true, ("f", 100.0), ("diameter", 60.0));
        var img = Imaging.ComputeImaging(S(src, lens));
        Assert.Single(img);
        Assert.True(Finite(img[0].M));
        Assert.True(Finite(img[0].ImagePos.X) && Finite(img[0].ImagePos.Y) && Finite(img[0].ImagePos.Z));
    }

    [Fact]
    public void Imaging_NormalCases_Unchanged()
    {
        var src = El("s", ElementType.Point, 0, 0, 100, 0, true, ("numRays", 5.0), ("fan", 10.0));
        var lens = El("l", ElementType.Lens, 300, 0, 100, 0, true, ("f", 100.0), ("diameter", 80.0));
        var img = Imaging.ComputeImaging(S(src, lens));
        Assert.Single(img);
        Assert.Equal(300.0, img[0].S);
        Assert.Equal(150.0, img[0].Sp, 12);
        Assert.Equal(-0.5, img[0].M, 12);
        Assert.True(img[0].Real);
    }

    [Fact]
    public void Imaging_NonFiniteFocalLength_DoesNotProduceNaN()
    {
        var src = El("s", ElementType.Point, 0, 0, 100, 0, true, ("numRays", 5.0), ("fan", 10.0));
        var lens = El("l", ElementType.Lens, 300, 0, 100, 0, true, ("f", double.NaN), ("diameter", 80.0));
        var img = Imaging.ComputeImaging(S(src, lens));
        Assert.Single(img);
        Assert.True(Finite(img[0].Sp) && Finite(img[0].M));
        Assert.True(Finite(img[0].ImagePos.X) && Finite(img[0].ImagePos.Y) && Finite(img[0].ImagePos.Z));
    }

    // ================================================================== 缺陷一：截断标志

    /// <summary>一个会强烈分束的场景：平行光 400 条 + 二向色镜（分束）+ 荧光（cross 发射）。</summary>
    private static Scene BranchingScene() => S(
        El("src", ElementType.Collimated, -300, 0, 100, 0, true, ("numRays", 400.0), ("beamDiameter", 20.0)),
        El("d", ElementType.Dichroic, 0, 0, 100, 45, true,
            ("cutoff", 505.0), ("Rshort", 0.98), ("Rlong", 0.04), ("diameter", 50.8)),
        El("f", ElementType.Fluorophore, 150, 0, 100, 0, true,
            ("exWL", 450.0), ("exBW", 40.0), ("emWL", 550.0), ("QY", 0.6), ("fan", 10.0), ("numRays", 5.0),
            ("emitMode", "cross"), ("width", 40.0), ("height", 40.0)));

    [Fact]
    public void Truncation_SmallMaxPaths_SetsTruncatedAndDroppedPaths()
    {
        var res = RayTracer.Trace(BranchingScene(), new TraceOptions { MaxSegments = 48, MaxPaths = 5 });
        Assert.True(res.Truncated, "MaxPaths=5 跑会分束的场景，队列未完 → Truncated=true");
        Assert.True(res.DroppedPaths > 0, $"DroppedPaths 应 > 0，实际 {res.DroppedPaths}");
    }

    [Fact]
    public void Truncation_DefaultOptions_NotTruncated()
    {
        var res = RayTracer.Trace(BranchingScene(), new TraceOptions { MaxSegments = 48 });
        Assert.False(res.Truncated, "默认 MaxPaths=4000，队列跑空 → Truncated=false");
        Assert.Equal(0, res.DroppedPaths);
    }

    [Fact]
    public void Truncation_DefaultMaxPathsIs4000()
    {
        var opt = new TraceOptions();
        Assert.Equal(4000, opt.MaxPaths);
    }

    [Fact]
    public void Truncation_DroppedPathsEqualsRemainingQueue_AndRaysMatchLimit()
    {
        // 单光源 400 条平行光，无光学件 → 队列只有 400 条。MaxPaths=100 时应截断，丢 300 条。
        var scene = S(El("src", ElementType.Collimated, -300, 0, 100, 0, true, ("numRays", 400.0), ("beamDiameter", 20.0)));
        var res = RayTracer.Trace(scene, new TraceOptions { MaxSegments = 48, MaxPaths = 100 });
        Assert.True(res.Truncated);
        Assert.True(res.DroppedPaths > 0);
        Assert.Equal(400 - 100, res.DroppedPaths);
    }

    [Fact]
    public void Truncation_ZeroMaxPaths_DropsEverything()
    {
        var scene = S(El("src", ElementType.Collimated, -300, 0, 100, 0, true, ("numRays", 4.0), ("beamDiameter", 20.0)));
        var res = RayTracer.Trace(scene, new TraceOptions { MaxPaths = 0 });
        Assert.True(res.Truncated);
        Assert.True(res.DroppedPaths > 0);
        Assert.Empty(res.Rays);
    }

    [Fact]
    public void Truncation_UnTruncatedDefault_BackwardCompatibleDefaults()
    {
        var res = RayTracer.Trace(S(El("s", ElementType.Laser, -200, 0, 100, 0, true, ("numRays", 1.0))));
        Assert.False(res.Truncated);
        Assert.Equal(0, res.DroppedPaths);
    }

    // ================================================================== Schema 约束（不取回默认值）

    private static ParamSpec Spec(ElementType t, string key) =>
        ElementSchemas.Get(t).Params.Single(p => p.Key == key);

    [Fact]
    public void Schema_GratingPeriod_HasPositiveMin_DefaultUnchanged()
    {
        var p = Spec(ElementType.Grating, "period");
        Assert.NotNull(p.Min);
        Assert.True(p.Min > 0 && p.Min <= 0.001 + 1e-12, $"光栅 period min 应 > 0（建议 0.001），实际 {p.Min}");
        Assert.Equal(3d, p.Default);
    }

    [Fact]
    public void Schema_DichroicTransition_HasMinZero_DefaultUnchanged()
    {
        var p = Spec(ElementType.Dichroic, "transition");
        Assert.NotNull(p.Min);
        Assert.Equal(0d, p.Min!.Value);
        Assert.Equal(10d, p.Default);
    }

    [Fact]
    public void Schema_FluorophoreQy_HasMin0Max1_DefaultUnchanged()
    {
        var p = Spec(ElementType.Fluorophore, "QY");
        Assert.NotNull(p.Min);
        Assert.NotNull(p.Max);
        Assert.Equal(0d, p.Min!.Value);
        Assert.Equal(1d, p.Max!.Value);
        Assert.Equal(0.6, p.Default);
    }

    [Fact]
    public void Schema_DefaultsStillMatchFormerValues()
    {
        Assert.Equal(3d, Spec(ElementType.Grating, "period").Default);
        Assert.Equal(10d, Spec(ElementType.Dichroic, "transition").Default);
        Assert.Equal(0.6, Spec(ElementType.Fluorophore, "QY").Default);
    }

    // ================================================================== 非有限读入回退 schema 默认值

    [Fact]
    public void Prepare_GratingPeriodNaN_FallsBackToSchemaDefault3()
    {
        var src = El("s", ElementType.Laser, -200, 0, 100, 0, true, ("numRays", 1.0), ("wavelength", 650.0));
        var g = El("g", ElementType.Grating, 0, 0, 100, 0, true,
            ("period", double.NaN), ("depth", 1.0), ("phase", 0.0), ("width", 40.0), ("height", 40.0));
        var screen = El("sc", ElementType.Screen, 100, 0, 100, 0, true, ("width", 80.0), ("height", 80.0));
        var res = RayTracer.Trace(S(src, g, screen));
        Assert.All(res.RayIntensities, x => Assert.True(Finite(x)));
        // 回退 3 后与显式 period=3 的追迹一致
        var gOk = El("g", ElementType.Grating, 0, 0, 100, 0, true,
            ("period", 3.0), ("depth", 1.0), ("phase", 0.0), ("width", 40.0), ("height", 40.0));
        var resOk = RayTracer.Trace(S(src, gOk, screen));
        Assert.Equal(resOk.RayIntensities.ToArray().Length, res.RayIntensities.ToArray().Length);
        for (int i = 0; i < res.RayIntensities.Count; i++)
            Assert.Equal(resOk.RayIntensities[i], res.RayIntensities[i]);
    }

    [Fact]
    public void Prepare_DichroicTransitionNaN_FallsBackToSchemaDefault10()
    {
        // 走 Trace（内部 PreparedElement.Prepare）验证：NaN 的 transition 回退 schema 默认 10 nm，
        // 与显式 transition=10 的追迹逐位一致（而不是拿 NaN 传播下去）。
        var src = El("s", ElementType.Laser, -300, 0, 100, 0, true, ("numRays", 1.0), ("wavelength", 505.0));
        var dNaN = El("d", ElementType.Dichroic, 0, 0, 100, 45, true,
            ("cutoff", 505.0), ("transition", double.NaN), ("Rshort", 0.98), ("Rlong", 0.04), ("diameter", 50.8));
        var d10 = El("d", ElementType.Dichroic, 0, 0, 100, 45, true,
            ("cutoff", 505.0), ("transition", 10.0), ("Rshort", 0.98), ("Rlong", 0.04), ("diameter", 50.8));
        var resNaN = RayTracer.Trace(S(src, dNaN));
        var res10 = RayTracer.Trace(S(src, d10));
        Assert.NotEmpty(resNaN.RayIntensities);
        Assert.All(resNaN.RayIntensities, x => Assert.True(Finite(x)));
        Assert.Equal(res10.RayIntensities.ToArray(), resNaN.RayIntensities.ToArray());
    }
}
