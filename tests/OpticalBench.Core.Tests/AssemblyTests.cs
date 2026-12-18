using System.Numerics;
using OpticalBench.Core.Assembly;
using OpticalBench.Core.Catalog;
using OpticalBench.Core.Model;

namespace OpticalBench.Core.Tests;

/// <summary>
/// 物理高度装配（HeightAssembly）+ 叉式压块/螺丝状态机（ForkClamp）+ 波长配色（ColorFollow）的单元测试。
/// 期望数值来自网站 js/app.js 原件（app.js:458-644、720-857）的等价演算。
/// </summary>
public class AssemblyTests
{
    // ---- 测试夹具 ----

    /// <summary>按网站 defaultsFor 的口径造一个裸元件（只放必要字段，不经过 schema）。</summary>
    private static OpticalElement El(ElementType type, Vector3? pos = null, params (string Key, object Value)[] ps)
    {
        var el = new OpticalElement
        {
            Id = $"{type}-1",
            Type = type,
            Name = type.ToString(),
            Pos = pos ?? new Vector3(0, 0, 100),
            FaceBase = true,
            Params = new ParamBag(),
        };
        foreach (var (k, v) in ps) el.Params.SetValue(k, v);
        return el;
    }

    private static OpticalElement Lens(params (string Key, object Value)[] ps) =>
        El(ElementType.Lens, ps: [("mount", "sm1"), ("tube", "SM1L15"), ("diameter", 25.4), ("f", 100.0),
            ("post", "TR100/M"), ("stage", "none"), ("holder", "auto"), .. ps]);

    private static void AssertClose(double expected, double actual, double tol = 1e-3) =>
        Assert.True(Math.Abs(expected - actual) <= tol,
            $"期望 {expected:R}，实际 {actual:R}，容差 {tol:R}");

    private static void AssertVecClose(Vector3 expected, Vector3 actual, double tol = 1e-3)
    {
        AssertClose(expected.X, actual.X, tol);
        AssertClose(expected.Y, actual.Y, tol);
        AssertClose(expected.Z, actual.Z, tol);
    }

    /// <summary>
    /// 台面孔阵上的一个孔心。格点与渲染器一致：孔心 = −尺寸/2 + 孔距/2 + k·孔距
    /// （1200×800 的板子上孔在 ±12.5 + 25n，四边各留半个孔距）。
    /// </summary>
    private static readonly Vector3 HoleAxis = new(12.5f, 12.5f, 0f);

    [Fact]
    public void HoleLattice_MatchesTableSpec()
    {
        var table = OpticalBench.Core.Render.TableSpec.Default;
        AssertClose(-table.SizeX * 0.5 + table.HolePitch * 0.5, ForkClamp.HoleOriginX);
        AssertClose(-table.SizeY * 0.5 + table.HolePitch * 0.5, ForkClamp.HoleOriginY);
        Assert.Equal(48, ForkClamp.HoleCountX);
        Assert.Equal(32, ForkClamp.HoleCountY);
    }

    // ---- 支架自动选型 ----

    [Theory]
    [InlineData("TR50/M", "PH50/M")]
    [InlineData("TR100/M", "PH100/M")]
    [InlineData("TR150/M", "PH150/M")]
    [InlineData("TR200/M", "PH150/M")]   // 超出最高档 → 取最高 PH150
    [InlineData("TR300/M", "PH150/M")]
    public void AutoHolderKey_FollowsPostLength(string post, string expected)
    {
        Assert.Equal(expected, PartCatalog.AutoHolderKey(post));
        Assert.Equal(expected, PartCatalog.HolderKeyFor(Lens(("post", post))));
        Assert.Equal(expected, PartCatalog.HolderKeyFor(Lens(("post", post), ("holder", "auto"))));
    }

    [Fact]
    public void HolderKeyFor_ExplicitHolderWins_OverAuto()
    {
        // holder 显式指定优先（即使与接杆长度不匹配）
        Assert.Equal("PH50/M", PartCatalog.HolderKeyFor(Lens(("post", "TR100/M"), ("holder", "PH50/M"))));
        Assert.Equal("PH1/M", PartCatalog.HolderKeyFor(Lens(("post", "TR150/M"), ("holder", "PH1/M"))));
        // 非法 holder 值忽略，回到自动
        Assert.Equal("PH100/M", PartCatalog.HolderKeyFor(Lens(("holder", "PH999/M"))));
    }

    [Fact]
    public void PostHolders_TableMatchesCatalogJs()
    {
        Assert.Equal(6, PartCatalog.PostHolders.Count);
        Assert.Equal(25.4, PartCatalog.PostHolders["PH1/M"].Height);
        Assert.Equal(38.1, PartCatalog.PostHolders["PH1.5/M"].Height);
        Assert.Equal(50, PartCatalog.PostHolders["PH50/M"].Height);
        Assert.Equal(75, PartCatalog.PostHolders["PH75/M"].Height);
        Assert.Equal(100, PartCatalog.PostHolders["PH100/M"].Height);
        Assert.Equal(150, PartCatalog.PostHolders["PH150/M"].Height);
        Assert.Equal("PH100", PartCatalog.PostHolders["PH100/M"].Key);
        Assert.Equal(4.7, PartCatalog.Be1H);
        Assert.Equal(10, PartCatalog.PostMinEngage);
        // BASES 去掉 PB1，改为 BE1 / CF125C / DT12XY / RP005
        Assert.False(PartCatalog.Bases.ContainsKey("PB1"));
        Assert.True(PartCatalog.Bases.ContainsKey("BE1"));
        Assert.True(PartCatalog.Bases.ContainsKey("CF125C"));
        Assert.True(PartCatalog.Bases.ContainsKey("DT12XY"));
        Assert.True(PartCatalog.Bases.ContainsKey("RP005"));
    }

    [Fact]
    public void BomFor_DefaultCombination_IsHolderPlusBe1PlusFork()
    {
        var bom = PartCatalog.BomItems(Lens());
        Assert.Contains("TR100/M", bom);                 // 新版只用档位名，不带「 接杆 Ø12.7」
        Assert.Contains("PH100/M 接杆支架", bom);
        Assert.Contains("BE1/M 底座转接件", bom);
        Assert.Contains("CF125C/M 叉式压块", bom);
        Assert.DoesNotContain("PB1 接杆底座", PartCatalog.BomFor(Lens()));

        var xy = PartCatalog.BomItems(Lens(("stage", "xy2")));
        Assert.Contains("DT12XY/M XY 位移台", xy);
        Assert.Contains("PH100/M 接杆支架", xy);
        Assert.DoesNotContain("BE1/M 底座转接件", xy);
    }

    // ---- 高度装配与 slide 范围 ----

    [Fact]
    public void ComputeStack_Lens_MatchesSiteNumbers()
    {
        var el = Lens();
        var st = HeightAssembly.ComputeStack(el);
        Assert.NotNull(st);
        Assert.Equal("TR100", st!.PostKey);
        AssertClose(104.953, st.PostHeight);              // TR100 官方模型总长 L
        Assert.Equal("PH100/M", st.HolderKey);
        AssertClose(100, st.HolderHeight);
        AssertClose(4.7, st.ZBase);                        // BE1_H
        AssertClose(0, st.SlideMin);
        AssertClose(90, st.SlideMax);                      // H − POST_MIN_ENGAGE = 100 − 10
        AssertClose(0, st.Slide);                          // pos.z=100 反推得到负 slide → 钳到 0
        AssertClose(130.751, st.ElementZ);                 // 4.7 + 0 + 103.953 − (−22.098)
        AssertClose(st.ElementZ, el.Pos.Z);
        AssertClose(0, el.GetDouble("postSlide"));
    }

    [Fact]
    public void ComputeStack_FromPosZ_InfersSlide_WhenPostSlideMissing()
    {
        var el = Lens();
        el.Pos = new Vector3(0, 0, 200);                  // 没有 postSlide → 由 pos.z 反推
        var st = HeightAssembly.ComputeStack(el)!;
        AssertClose(69.249, st.Slide);
        AssertClose(200, st.ElementZ);
        AssertClose(69.249, el.GetDouble("postSlide"));
    }

    [Fact]
    public void ComputeStack_UsesSavedSlide_AndClampsIntoRange()
    {
        var el = Lens(("postSlide", 50.0));
        var st = HeightAssembly.ComputeStack(el)!;
        AssertClose(50, st.Slide);
        AssertClose(180.751, st.ElementZ);

        var over = Lens(("postSlide", 999.0));
        var st2 = HeightAssembly.ComputeStack(over)!;
        AssertClose(90, st2.Slide);
        AssertClose(220.751, st2.ElementZ);
    }

    [Fact]
    public void MountBottomOffset_MatchesSiteForCommonMounts()
    {
        // 网站 mountBottomOffset 的参考值（app.js:728-763，官方模型 bbox[1]）
        AssertClose(-22.098, HeightAssembly.MountBottomOffset(Lens()));                 // SM1RC bbox[1]
        AssertClose(-26.415, HeightAssembly.MountBottomOffset(El(ElementType.Mirror,
            ps: [("mount", "kb1"), ("diameter", 25.4)])));                            // KM100 bbox[1]
        AssertClose(-48, HeightAssembly.MountBottomOffset(El(ElementType.Screen,
            ps: [("mount", "post"), ("height", 80.0)])));                            // −(80/2 + 8)
        AssertClose(-26, HeightAssembly.MountBottomOffset(El(ElementType.Laser,
            ps: [("mount", "housing")])));                                            // −(24/2 + 14)
        AssertClose(-30, HeightAssembly.MountBottomOffset(El(ElementType.Prism,
            ps: [("mount", "post"), ("height", 50.0)])));                            // −(50/2 + 5)
        AssertClose(-22.098, HeightAssembly.MountBottomOffset(El(ElementType.Aperture,
            ps: [("mount", "sm1"), ("tube", "SM1L05"), ("outerDiameter", 25.4)])));
    }

    [Fact]
    public void ComputeStack_CommonTypes_ElementZMatchesOracle()
    {
        // 逐一对照 JS oracle（app.js computeStack）的输出
        static double Z(OpticalElement e) => HeightAssembly.ComputeStack(e)!.ElementZ;

        AssertClose(130.751, Z(Lens()));
        AssertClose(135.068, Z(El(ElementType.Mirror, ps: [("mount", "kb1"), ("diameter", 25.4)])));
        AssertClose(156.653, Z(El(ElementType.Screen, ps: [("mount", "post"), ("height", 80.0)])));
        AssertClose(134.653, Z(El(ElementType.Laser, ps: [("mount", "housing")])));
        AssertClose(138.653, Z(El(ElementType.Prism, ps: [("mount", "post"), ("height", 50.0)])));
    }

    [Fact]
    public void ComputeStack_StageXY2AndER1_HigherZBaseRaisesHeight()
    {
        // zBase 35.637（DT12XY）/17.018（RP005）都直接抬高 ElementZ（slide 仍 0）
        AssertClose(130.751 + (35.637 - 4.7), HeightAssembly.ComputeStack(Lens(("stage", "xy2")))!.ElementZ);
        AssertClose(130.751 + (17.018 - 4.7), HeightAssembly.ComputeStack(Lens(("stage", "er1")))!.ElementZ);
    }

    [Fact]
    public void ComputeStack_DifferentBases_ChangeZBase()
    {
        AssertClose(35.637, HeightAssembly.ComputeStack(Lens(("stage", "xy2")))!.ZBase);   // DT12XY bbox[5]
        AssertClose(17.018, HeightAssembly.ComputeStack(Lens(("stage", "er1")))!.ZBase);   // RP005 bbox[5]
        AssertClose(4.7, HeightAssembly.ComputeStack(Lens(("stage", "none")))!.ZBase);
    }

    [Fact]
    public void ComputeStack_MountNone_ReturnsNull_AndLeavesElementAlone()
    {
        var el = Lens(("mount", "none"));
        el.Pos = new Vector3(0, 0, 100);
        Assert.Null(HeightAssembly.ComputeStack(el));
        Assert.Equal(100, el.Pos.Z);
        Assert.False(el.Params.Contains("postSlide"));

        // SetElementHeight 对 mount=none：只把 pos.z 钳到台面范围 [0, 500]
        Assert.Equal(100, HeightAssembly.SetElementHeight(el, 100));
        Assert.Equal(500, HeightAssembly.SetElementHeight(el, 777));
        Assert.Equal(0, HeightAssembly.SetElementHeight(el, -50));
        Assert.Equal(500, HeightAssembly.SetElementHeight(el, 9999));
    }

    [Fact]
    public void SlideRange_RespectsTopClearanceAndMinEngage()
    {
        var el = Lens();
        var st = HeightAssembly.ComputeStack(el)!;
        var bottom = HeightAssembly.MountBottomOffset(el);   // −22.098 = SM1RC bbox[1]

        // slideMin 保证：头部最低点 ≥ 支架顶面 + 2
        var headBottomAtMin = st.ElementZ + bottom;
        Assert.True(headBottomAtMin >= st.ZBase + st.HolderHeight + 2 - 1e-6);
        // slideMax 保证：接杆至少 10 mm 留在支架内（slideMax = H − 10）
        AssertClose(st.HolderHeight - PartCatalog.PostMinEngage, st.SlideMax);
        // 接杆底端 = zBase + slide ≥ 支架底面（不得低于）
        Assert.True(st.ZBase + st.SlideMin >= st.ZBase - 1e-9);
    }

    [Fact]
    public void SetElementHeight_ChangesSlide_AndClampsToRange()
    {
        var el = Lens();
        AssertClose(150, HeightAssembly.SetElementHeight(el, 150));
        AssertClose(19.249, el.GetDouble("postSlide"));

        AssertClose(220.751, HeightAssembly.SetElementHeight(el, 1000));   // 超上限 → slideMax
        AssertClose(90, el.GetDouble("postSlide"));

        AssertClose(130.751, HeightAssembly.SetElementHeight(el, -100));   // 超下限 → slideMin
        AssertClose(0, el.GetDouble("postSlide"));
    }

    [Fact]
    public void StepHeight_PageUpDown_MovesSlide_AndClamps()
    {
        var el = Lens();
        HeightAssembly.ComputeStack(el);                     // slide 0
        AssertClose(131.751, HeightAssembly.StepHeight(el, 1));
        AssertClose(1, el.GetDouble("postSlide"));
        AssertClose(131.751, el.Pos.Z);

        // 连续按到顶：到 slideMax 即停
        for (int i = 0; i < 200; i++) HeightAssembly.StepHeight(el, 1);
        AssertClose(90, el.GetDouble("postSlide"));
        AssertClose(220.751, el.Pos.Z);

        // 再按 PageDown 回来
        HeightAssembly.StepHeight(el, -1);
        AssertClose(89, el.GetDouble("postSlide"));

        // 细调（Shift）0.1
        HeightAssembly.StepHeight(el, -0.1);
        AssertClose(88.9, el.GetDouble("postSlide"));

        // 一直往下到 0 即停，不再变负
        for (int i = 0; i < 2000; i++) HeightAssembly.StepHeight(el, -1);
        AssertClose(0, el.GetDouble("postSlide"));
        AssertClose(130.751, el.Pos.Z);
    }

    [Fact]
    public void ResyncHeight_KeepsSlide_RecomputesHeight_AfterPostOrHolderChange()
    {
        var el = Lens(("postSlide", 50.0));
        HeightAssembly.ComputeStack(el);
        AssertClose(180.751, el.Pos.Z);

        // 换短接杆 TR100 → TR50：E 变小 → 同 slide 下高度变低；slide 50 超 PH50 的 slideMax 40 → 钳 40
        el.Params.Set("post", "TR50/M");
        HeightAssembly.ResyncHeight(el);
        AssertClose(40, el.GetDouble("postSlide"));
        AssertClose(120.764, el.Pos.Z);                         // 4.7 + 40 + 53.966 + 22.098
        Assert.Equal("PH50/M", PartCatalog.HolderKeyFor(el));

        // 换更矮的支架 PH50 → PH1：H=25.4 → slideMax = 15.4
        el.Params.Set("holder", "PH1/M");
        HeightAssembly.ResyncHeight(el);
        AssertClose(15.4, el.GetDouble("postSlide"));
    }

    [Fact]
    public void HeightRange_MatchesSlideEnds()
    {
        var el = Lens();
        var r = HeightAssembly.HeightRange(el);
        Assert.NotNull(r);
        AssertClose(130.751, r!.Value.Min);
        AssertClose(220.751, r.Value.Max);
        Assert.Null(HeightAssembly.HeightRange(Lens(("mount", "none"))));
    }

    // ---- AlignAxis 共同光轴对齐 ----

    [Fact]
    public void AlignAxis_CommonAxis_TakesMaxOfRequestedAndLowerBounds()
    {
        var lens = Lens();
        var lensTr50 = Lens(("post", "TR50/M"));
        var screen = El(ElementType.Screen, new Vector3(0, 0, 100),
            ("mount", "post"), ("post", "TR100/M"), ("stage", "none"), ("holder", "auto"),
            ("width", 80.0), ("height", 80.0), ("weight", 0));
        var scene = new Scene { Elements = [lens, lensTr50, screen] };

        var z = HeightAssembly.AlignAxis(scene, 100);
        // lo = max(100, 130.751, 80.764, 156.653) = 156.653 > hi = 120.764 → target = hi = 120.764
        AssertClose(120.764, z);
        AssertClose(130.751, lens.Pos.Z);         // 自身下限，被钳
        AssertClose(120.764, lensTr50.Pos.Z);     // 正好到位（slide 40）
        AssertClose(156.653, screen.Pos.Z);
        AssertClose(40, lensTr50.GetDouble("postSlide"));   // 120.764 = 4.7 + 40 + 53.966 + 22.098
    }

    [Fact]
    public void AlignAxis_SingleLens_RespectsRequestedAndRange()
    {
        var el = Lens();
        var scene = new Scene { Elements = [el] };
        AssertClose(200, HeightAssembly.AlignAxis(scene, 200));   // 200 在 [130.751, 220.751] 内
        AssertClose(200, el.Pos.Z);
        AssertClose(69.249, el.GetDouble("postSlide"));

        var el2 = Lens();
        var scene2 = new Scene { Elements = [el2] };
        AssertClose(130.751, HeightAssembly.AlignAxis(scene2, 100));  // 低于下限 → 钳到下限
        AssertClose(130.751, el2.Pos.Z);

        var el3 = Lens();
        var scene3 = new Scene { Elements = [el3] };
        AssertClose(220.751, HeightAssembly.AlignAxis(scene3, 999));   // 高于上限 → 钳到上限
    }

    [Fact]
    public void AlignAxis_IgnoresMountNoneElements_ButShiftsThemToTarget()
    {
        var lens = Lens();
        var bare = Lens(("mount", "none"));
        var scene = new Scene { Elements = [lens, bare] };
        var z = HeightAssembly.AlignAxis(scene, 150);
        AssertClose(150, z);
        AssertClose(150, lens.Pos.Z);
        AssertClose(150, bare.Pos.Z);    // mount=none 也被 setElementHeight 挪到目标高度
        Assert.False(bare.Params.Contains("postSlide"));
    }

    // ---- 最近孔位搜索 ----

    [Fact]
    public void SlotRange_And_ScrewR0_MatchSite()
    {
        Assert.Equal(41.72, ForkClamp.ScrewR0);
        Assert.Equal((27.6, 57.5), ForkClamp.SlotRange);
    }

    [Fact]
    public void NearestHole_AtAngle45_FindsDiagonalHole()
    {
        var h = ForkClamp.NearestHole(HoleAxis, 45);
        Assert.NotNull(h);
        AssertClose(45, h!.AngleDeg, 1e-6);
        AssertClose(35.355339059, h.ScrewR, 1e-6);       // 孔 (25, 25) 的半径
        Assert.True(h.Fixed);
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(90.0)]
    [InlineData(180.0)]
    public void NearestHole_AxisAlignedAngles_FindAxisAlignedHole(double ang)
    {
        var h = ForkClamp.NearestHole(HoleAxis, ang)!;
        AssertClose(ang, h.AngleDeg, 1e-6);
        AssertClose(50, h.ScrewR, 1e-6);                  // (±50, 0) / (0, ±50)
    }

    [Fact]
    public void NearestHole_AngleDifferenceWins_OverRadiusDistance()
    {
        // 角度 30°：候选 (50,25)=26.565°（角度差 3.43°） → 比 (50,0)=0°（差 30°）优先
        var h = ForkClamp.NearestHole(HoleAxis, 30)!;
        AssertClose(26.5650511771, h.AngleDeg, 1e-6);
        AssertClose(55.9016994375, h.ScrewR, 1e-6);
    }

    [Fact]
    public void NearestHole_RespectsSlotRange_RadiusAlwaysInsideSlot()
    {
        var rnd = new Random(12345);
        for (int i = 0; i < 200; i++)
        {
            var c = new Vector3(rnd.Next(-500, 500), rnd.Next(-300, 300), 0);
            var ang = rnd.NextDouble() * 360;
            var h = ForkClamp.NearestHole(c, ang);
            if (h is null) continue;
            Assert.InRange(h.ScrewR, 27.6 - 1e-9, 57.5 + 1e-9);
            Assert.InRange(h.AngleDeg, 0, 360);
        }

        // 角度 0 时最近的方向孔是 (50,0)（r=50 在槽内）；(25,0) 的 r=25 在槽口下界之外 → 不会被选中
        var hh = ForkClamp.NearestHole(HoleAxis, 0)!;
        AssertClose(50, hh.ScrewR, 1e-6);
    }

    [Fact]
    public void NearestHole_IsTranslationInvariant_OnTheHoleLattice()
    {
        var a = ForkClamp.NearestHole(HoleAxis, 45)!;
        var b = ForkClamp.NearestHole(HoleAxis + new Vector3(25, 0, 0), 45)!;   // 平移一个孔距 → 结果平移
        AssertClose(a.AngleDeg, b.AngleDeg, 1e-6);
        AssertClose(a.ScrewR, b.ScrewR, 1e-6);
    }

    // ---- 叉式压块状态机 ----

    [Fact]
    public void ForkState_Defaults_MatchEnsureForkState()
    {
        var el = Lens();
        var st = ForkClamp.ReadState(el);
        Assert.Equal(45, st.AngleDeg);
        Assert.Equal(41.72, st.ScrewR);
        Assert.True(st.Fixed);
        Assert.False(ForkClamp.IsAnimating(el));
        Assert.Null(ForkClamp.TryGetAnim(el));
    }

    [Fact]
    public void BeginUnload_ThenAdvance_RemovesScrew()
    {
        var el = Lens();
        ForkClamp.BeginUnload(el);
        Assert.True(ForkClamp.IsAnimating(el));
        Assert.Equal(ForkAnimKind.Remove, ForkClamp.TryGetAnim(el)!.Value.Kind);

        // 500 ms：lift = 46·ease(500/950) = 25.357..., spin = −1440·e = −793.795...
        Assert.True(ForkClamp.Advance(el, 0.5));
        var a = ForkClamp.TryGetAnim(el)!.Value;
        AssertClose(25.3573407202, a.Lift, 1e-6);
        AssertClose(-793.7950138504, a.Spin, 1e-6);
        AssertClose(1, a.Opacity);
        Assert.True(a.Visible);

        // 700 ms（再 0.2 s）：opacity 开始淡出
        Assert.True(ForkClamp.Advance(el, 0.2));
        var b = ForkClamp.TryGetAnim(el)!.Value;
        AssertClose(39.6288088643, b.Lift, 1e-6);
        AssertClose(0.822368421, b.Opacity, 1e-6);

        // 到 950 ms → 完成：screwOut（forkFixed=false），动画结束
        Assert.False(ForkClamp.Advance(el, 0.25));
        Assert.False(ForkClamp.IsAnimating(el));
        Assert.False(el.GetBool("forkFixed", true));
        Assert.False(ForkClamp.ReadState(el).Fixed);
    }

    [Fact]
    public void BeginFix_AfterUnload_TurnsToNearestHole_ThenScrewDrivesIn()
    {
        var el = Lens();
        el.Pos = HoleAxis + new Vector3(0, 0, 100);   // 轴线落在孔阵的一个孔心上
        el.Params.Set("forkAngle", 30.0);     // 当前转角 30°，最近孔在该角度附近
        el.Params.Set("forkFixed", false);     // 螺丝已卸下

        ForkClamp.BeginFix(el);
        Assert.True(ForkClamp.IsAnimating(el));
        Assert.Equal(ForkAnimKind.Fix, ForkClamp.TryGetAnim(el)!.Value.Kind);

        // 30° 的最近孔是 (50,25)：ang=26.565°、r=55.9017 → 目标角度差 delta = −3.435°
        ForkClamp.Advance(el, 0.3);            // p=0.24 → pA=0.5217
        var a = ForkClamp.TryGetAnim(el)!.Value;
        AssertClose(28.1364266310, a.AngleDeg, 1e-6);
        AssertClose(49.4140410937, a.ScrewR, 1e-6);
        AssertClose(46, a.Lift, 1e-6);       // 螺丝还悬在上方 46 mm

        // 600 ms：角度和半径已到位，螺丝开始下降
        ForkClamp.Advance(el, 0.3);
        var b = ForkClamp.TryGetAnim(el)!.Value;
        AssertClose(26.5650511771, b.AngleDeg, 1e-6);
        AssertClose(55.9016994375, b.ScrewR, 1e-6);
        AssertClose(45.0154577883, b.Lift, 1e-6);
        AssertClose(23.1153388823, b.Spin, 1e-6);

        // 完成（总 1250 ms）
        Assert.False(ForkClamp.Advance(el, 0.65));
        Assert.False(ForkClamp.IsAnimating(el));
        Assert.True(el.GetBool("forkFixed", true));
        AssertClose(26.5650511771, el.GetDouble("forkAngle"), 1e-6);
        AssertClose(55.9016994375, el.GetDouble("screwR"), 1e-6);
    }

    [Fact]
    public void Realign_FixedElement_SnapsToNearestHole_OnlyWhenFixed()
    {
        var el = Lens();                             // 默认 forkAngle=45, screwR=41.72, forkFixed=true
        el.Pos = HoleAxis + new Vector3(0, 0, 100);  // 轴线落在孔阵的一个孔心上
        ForkClamp.Realign(el);
        AssertClose(45, el.GetDouble("forkAngle"), 1e-6);
        AssertClose(35.355339059, el.GetDouble("screwR"), 1e-6);

        // 未固定（螺丝卸下）→ Realign 不动
        var el2 = Lens(("forkFixed", false), ("forkAngle", 45.0), ("screwR", 41.72));
        ForkClamp.Realign(el2);
        AssertClose(45, el2.GetDouble("forkAngle"), 1e-6);
        AssertClose(41.72, el2.GetDouble("screwR"), 1e-6);

        // 平移元件后，已固定→ 重新对齐到新位置的孔
        el.Pos = HoleAxis + new Vector3(25, 0, 100);  // 平移一个孔距
        ForkClamp.Realign(el);
        AssertClose(45, el.GetDouble("forkAngle"), 1e-6);
        AssertClose(35.355339059, el.GetDouble("screwR"), 1e-6);   // 同角度同半径（孔平移一格）
    }

    // ---- 相邻零件不重叠 ----

    [Fact]
    public void Stack_NoInterpenetration_BetweenHolderPostAndHead()
    {
        foreach (var post in new[] { "TR100/M", "TR150/M", "TR50/M" })
        {
            var el = Lens(("post", post));
            var st = HeightAssembly.ComputeStack(el)!;
            var bottom = HeightAssembly.MountBottomOffset(el);
            var headBottom = st.ElementZ + bottom;

            // 支架底面坐在 BE1 圆盘顶面（BE1_H=4.7）上；不再额外抬升
            AssertClose(PartCatalog.Be1H, st.ZBase);

            // 支架顶面 ≤ 头部最低点（至少留 2 mm 间隙，app.js:721 HOLDER_TOP_CLEAR）
            Assert.True(headBottom >= st.ZBase + st.HolderHeight + 2 - 1e-6,
                $"{post}: 头部最低点 {headBottom} 不得低于支架顶面 + 2 {st.ZBase + st.HolderHeight + 2}");

            // 接杆底端 = zBase + slide ≥ 支架底面（不穿出台面/支架底）
            Assert.True(st.Slide >= 0);
            Assert.True(st.ZBase + st.Slide >= st.ZBase - 1e-9);

            // 接杆在支架内的插入长度在 [POST_MIN_ENGAGE, H]
            var engage = st.HolderHeight - st.Slide;
            Assert.True(engage >= PartCatalog.PostMinEngage - 1e-9);
            Assert.True(engage <= st.HolderHeight + 1e-9);

            // 接杆顶端 = zBase + slide + L；头部最低点比它低 1 mm（E = L − 1）
            AssertClose(st.ZBase + st.Slide + st.PostHeight - 1, headBottom, 1e-3);
        }
    }

    [Fact]
    public void Stack_ModelBboxNumbers_AreSelfConsistent_WithOfficialModels()
    {
        var be1 = OfficialModels.Get("BE1")!;
        var ph = OfficialModels.Get("PH100")!;
        var post = OfficialModels.Get("TR100")!;

        // 官方模型包实测（Core/Assets/Thorlabs/models.json）：BE1 底面 0.001、圆盘顶 BE1_H=4.7（螺柱到 12.32）；
        // PH100 bbox z 0.005→100.005（H=100）；TR100 bbox z 0→104.953（L）。
        AssertClose(4.7, PartCatalog.Be1H);
        AssertClose(100, ph.Bbox[5], 0.01);
        AssertClose(104.953, post.Bbox[5] - post.Bbox[2], 0.01);

        var el = Lens();
        var st = HeightAssembly.ComputeStack(el)!;
        var headBottom = st.ElementZ + HeightAssembly.MountBottomOffset(el);

        Assert.True(st.ZBase >= be1.Bbox[2]);                                       // 支架坐在 BE1 圆盘顶面之上
        Assert.True(st.ZBase + st.HolderHeight <= headBottom + 1e-6);               // 支架顶不高于头部最低点
        Assert.True(st.ZBase + st.Slide >= st.ZBase);                               // 接杆底端不穿出支架底面
        AssertClose(st.ZBase + st.Slide + post.Bbox[5], headBottom + 1, 0.01);      // 接杆顶 = 头部最低点 + 1
    }

    [Fact]
    public void Stack_NoInterpenetration_AtSlideUpperBound()
    {
        var el = Lens();
        HeightAssembly.SetElementHeight(el, 9999);      // → slideMax
        var st = HeightAssembly.ComputeStack(el)!;
        var bottom = HeightAssembly.MountBottomOffset(el);
        AssertClose(220.751, st.ElementZ);
        AssertClose(st.ZBase + st.SlideMax, st.ZBase + st.Slide);
        Assert.True(st.ElementZ + bottom >= st.ZBase + st.HolderHeight + 2 - 1e-6);
    }

    // ---- ColorFollow ----

    [Fact]
    public void ColorFollow_LaserWavelength_SetsColor()
    {
        var laser = El(ElementType.Laser, ps: [("wavelength", 450.0), ("color", "#ff3b30")]);
        ColorFollow.Apply(laser);
        Assert.Equal("#0046ff", laser.GetString("color"));

        laser.Params.Set("wavelength", 550.0);
        ColorFollow.Apply(laser);
        Assert.Equal("#a3ff00", laser.GetString("color"));
    }

    [Fact]
    public void ColorFollow_FluorophoreEmWl_SetsColor()
    {
        var f = El(ElementType.Fluorophore, ps: [("exWL", 450.0), ("emWL", 550.0), ("color", "#000000")]);
        ColorFollow.Apply(f);
        Assert.Equal("#a3ff00", f.GetString("color"));

        f.Params.Set("emWL", 450.0);
        ColorFollow.Apply(f);
        Assert.Equal("#0046ff", f.GetString("color"));
    }

    [Fact]
    public void ColorFollow_LeavesUnrelatedElementsUntouched()
    {
        var coll = El(ElementType.Collimated, ps: [("color", "#e6a700")]);
        ColorFollow.Apply(coll);
        Assert.Equal("#e6a700", coll.GetString("color"));   // collimated 没有 wavelength 字段

        var point = El(ElementType.Point, ps: [("color", "#e6a700")]);
        ColorFollow.Apply(point);
        Assert.Equal("#e6a700", point.GetString("color"));
    }

    // ---- schema 新增字段 ----

    [Fact]
    public void Schema_HasHolderAndEngineStateFields()
    {
        var all = ElementSchemas.All.Values.SelectMany(s => s.Params).ToArray();

        Assert.All(ElementSchemas.All.Values, s =>
        {
            var holder = s.Params.Single(p => p.Key == "holder");
            Assert.Equal("结构件", holder.Group);
            Assert.Equal(ParamKind.Select, holder.Kind);
            Assert.Equal("auto", holder.Default);
            Assert.Equal(["auto", "PH1/M", "PH1.5/M", "PH50/M", "PH75/M", "PH100/M", "PH150/M"], holder.Options!);
        });

        foreach (var key in new[] { "postSlide", "forkAngle", "screwR", "forkFixed" })
        {
            Assert.Equal(16, all.Count(p => p.Key == key));
            Assert.All(all.Where(p => p.Key == key), p => Assert.Equal("引擎", p.Group));
        }

        var forkFixed = ElementSchemas.Get(ElementType.Lens).Params.Single(p => p.Key == "forkFixed");
        Assert.Equal(ParamKind.Checkbox, forkFixed.Kind);
        Assert.Equal(true, forkFixed.Default);
        Assert.Equal(45d, ElementSchemas.Get(ElementType.Lens).Params.Single(p => p.Key == "forkAngle").Default);
        Assert.Equal(41.72, ElementSchemas.Get(ElementType.Lens).Params.Single(p => p.Key == "screwR").Default);
        Assert.Null(ElementSchemas.Get(ElementType.Lens).Params.Single(p => p.Key == "postSlide").Default);

        Assert.Equal("接杆支架 + BE1/M + CF125C/M 压块", ElementSchemas.StageOptionLabels["none"]);
    }
}
