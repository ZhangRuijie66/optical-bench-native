using System.Numerics;
using OpticalBench.Core.Assembly;
using OpticalBench.Core.Catalog;
using OpticalBench.Core.Geometry;
using OpticalBench.Core.Model;
using OpticalBench.Core.Render;
using OpticalBench.Core.Serialization;

namespace OpticalBench.Core.Tests;

/// <summary>
/// 同轴组（CoaxialGroup）：同高的几条装配体编成一组系统（拖动一起平移）。
/// </summary>
public class CoaxialGroupTests
{
    private static Part AddPart(Scene scene, string key, float x, float y = 0, Part? parent = null)
    {
        var part = PartLibrary.Create(key, scene);
        part.Pos = new Vector3(x, y, 0);
        if (parent is not null) part.ParentId = parent.Id;
        scene.AddPart(part);
        return part;
    }

    /// <summary>造 n 条同样高（同轴）的「支架 → 接杆 → 镜架 → 薄透镜」装配体，沿 X 排开。</summary>
    private static (Scene Scene, Part[] Roots, Part[] Posts, OpticalElement[] Optics) BuildCoaxial(int n)
    {
        var scene = new Scene();
        var roots = new Part[n];
        var posts = new Part[n];
        var optics = new OpticalElement[n];
        for (int i = 0; i < n; i++)
        {
            float x = -150 + i * 150;
            var h = AddPart(scene, "PH100", x);
            var p = AddPart(scene, "TR100", x, 0, h);
            var m = AddPart(scene, "LMR1", x, 0, p);
            var lens = ElementLibrary.Create("lens", scene);
            scene.Add(lens);
            AssemblyRules.MountOptic(lens, m);
            roots[i] = h; posts[i] = p; optics[i] = lens;
        }
        return (scene, roots, posts, optics);
    }

    [Fact]
    public void CoaxialRoots_FindsAllSameHeightAssemblies_FromPartOrOptic()
    {
        var (scene, roots, posts, optics) = BuildCoaxial(3);
        var resolved = AssemblyResolver.Resolve(scene);

        var fromRoot = CoaxialGroup.CoaxialRoots(scene, resolved, roots[0].Id);
        Assert.Equal(3, fromRoot.Count);
        Assert.Contains(roots[0].Id, fromRoot);
        Assert.Contains(roots[1].Id, fromRoot);
        Assert.Contains(roots[2].Id, fromRoot);

        var fromPost = CoaxialGroup.CoaxialRoots(scene, resolved, posts[1].Id);
        Assert.Equal(3, fromPost.Count);

        var fromOptic = CoaxialGroup.CoaxialRoots(scene, resolved, optics[2].Id);
        Assert.Equal(3, fromOptic.Count);
    }

    [Fact]
    public void CoaxialRoots_DifferentHeights_AreNotPeers()
    {
        var (scene, roots, posts, rawOptics) = BuildCoaxial(2);
        // 把第二条的接杆插深一点 → 它的光学件变高，就不算同轴了
        posts[1].Params.Set("slide", 40d);
        var resolved = AssemblyResolver.Resolve(scene);
        var a = resolved.Optic(rawOptics[0].Id)!.Pos.Z;
        var b = resolved.Optic(rawOptics[1].Id)!.Pos.Z;
        Assert.True(Math.Abs(a - b) > 1, $"两条应不同高（{a} vs {b}）");

        Assert.Single(CoaxialGroup.CoaxialRoots(scene, resolved, roots[0].Id));
        Assert.Single(CoaxialGroup.CoaxialRoots(scene, resolved, roots[1].Id));
        Assert.Equal(0, CoaxialGroup.Group(scene, resolved, roots[0].Id));   // 没有同伴，编不了组
    }

    [Fact]
    public void Group_TagsAllCoaxialRoots_ThenUngroupClearsThem()
    {
        var (scene, roots, posts, optics) = BuildCoaxial(3);
        var resolved = AssemblyResolver.Resolve(scene);

        int n = CoaxialGroup.Group(scene, resolved, roots[0].Id);
        Assert.Equal(3, n);

        var gid = CoaxialGroup.GroupIdOf(scene, roots[1].Id);
        Assert.NotNull(gid);
        Assert.Equal(gid, CoaxialGroup.GroupIdOf(scene, roots[0].Id));
        Assert.Equal(gid, CoaxialGroup.GroupIdOf(scene, posts[2].Id));       // 从子零件也能问到组号
        Assert.Equal(gid, CoaxialGroup.GroupIdOf(scene, optics[1].Id));      // 从光学件也能问到组号
        Assert.Equal(3, CoaxialGroup.RootsInGroup(scene, gid!).Count);

        int m = CoaxialGroup.Ungroup(scene, roots[2].Id);
        Assert.Equal(3, m);
        Assert.Null(CoaxialGroup.GroupIdOf(scene, roots[0].Id));
        Assert.Null(CoaxialGroup.GroupIdOf(scene, roots[1].Id));
        Assert.Null(CoaxialGroup.GroupIdOf(scene, roots[2].Id));
    }

    [Fact]
    public void Group_MergesNewCoaxialMemberIntoExistingGroup()
    {
        var (scene, roots, _, _) = BuildCoaxial(2);
        var resolved = AssemblyResolver.Resolve(scene);
        Assert.Equal(2, CoaxialGroup.Group(scene, resolved, roots[0].Id));
        var gid = CoaxialGroup.GroupIdOf(scene, roots[0].Id)!;

        // 再加一条同高的（同样的支架/接杆/镜架装配体）
        var h = AddPart(scene, "PH100", 300);
        var p = AddPart(scene, "TR100", 300, 0, h);
        var m = AddPart(scene, "LMR1", 300, 0, p);
        var lens = ElementLibrary.Create("lens", scene);
        scene.Add(lens);
        AssemblyRules.MountOptic(lens, m);

        resolved = AssemblyResolver.Resolve(scene);
        Assert.Equal(3, CoaxialGroup.CoaxialRoots(scene, resolved, roots[0].Id).Count);

        int n = CoaxialGroup.Group(scene, resolved, roots[0].Id, gid);   // 并入原组
        Assert.Equal(3, n);
        Assert.Equal(gid, CoaxialGroup.GroupIdOf(scene, h.Id));
        Assert.Equal(3, CoaxialGroup.RootsInGroup(scene, gid).Count);
    }

    [Fact]
    public void GroupId_SurvivesSaveAndLoad()
    {
        var (scene, roots, _, _) = BuildCoaxial(2);
        var resolved = AssemblyResolver.Resolve(scene);
        Assert.Equal(2, CoaxialGroup.Group(scene, resolved, roots[0].Id));
        var gid = CoaxialGroup.GroupIdOf(scene, roots[0].Id)!;

        var json = SceneJson.Save(scene);
        var back = SceneJson.Load(json);
        Assert.Equal(gid, CoaxialGroup.GroupIdOf(back, roots[0].Id));
        Assert.Equal(gid, CoaxialGroup.GroupIdOf(back, roots[1].Id));
        Assert.Equal(2, CoaxialGroup.RootsInGroup(back, gid).Count);
    }

    [Fact]
    public void Linked_IsOptional_DefaultOff_AndPersists()
    {
        var (scene, roots, _, optics) = BuildCoaxial(2);
        var resolved = AssemblyResolver.Resolve(scene);
        Assert.Equal(2, CoaxialGroup.Group(scene, resolved, roots[0].Id));

        // 默认：编了组也不联动（只动拖到的那一条）
        Assert.False(CoaxialGroup.IsLinked(scene, roots[0].Id));
        Assert.False(CoaxialGroup.IsLinked(scene, optics[1].Id));

        CoaxialGroup.SetLinked(scene, roots[0].Id, true);
        Assert.True(CoaxialGroup.IsLinked(scene, roots[0].Id));
        Assert.True(CoaxialGroup.IsLinked(scene, roots[1].Id));

        var back = SceneJson.Load(SceneJson.Save(scene));
        Assert.True(CoaxialGroup.IsLinked(back, roots[1].Id));    // 可选开关随存档保存

        CoaxialGroup.SetLinked(scene, roots[1].Id, false);
        Assert.False(CoaxialGroup.IsLinked(scene, roots[0].Id));

        CoaxialGroup.SetLinked(scene, roots[0].Id, true);
        CoaxialGroup.Ungroup(scene, roots[0].Id);
        Assert.False(CoaxialGroup.IsLinked(scene, roots[0].Id));   // 解散后联动也清掉

        // 没编组：SetLinked 不做事、IsLinked 仍是 false
        var (scene2, roots2, _, _) = BuildCoaxial(2);
        CoaxialGroup.SetLinked(scene2, roots2[0].Id, true);
        Assert.False(CoaxialGroup.IsLinked(scene2, roots2[0].Id));
    }
    [Fact]
    public void AxisDirection_IsTheOpticalAxis_AndAlongAxisProjectsOntoIt()
    {
        var (scene, roots, _, _) = BuildCoaxial(2);
        var resolved = AssemblyResolver.Resolve(scene);

        // 没编组：位移不约束
        var (ux, uy) = CoaxialGroup.AlongAxis(scene, resolved, roots[0].Id, 3, 4);
        Assert.Equal(3, ux, 3);
        Assert.Equal(4, uy, 3);

        Assert.Equal(2, CoaxialGroup.Group(scene, resolved, roots[0].Id));
        var axis = CoaxialGroup.AxisDirection(scene, resolved, roots[0].Id);
        Assert.Equal(1f, axis.X, 3);      // 默认光轴沿 +X
        Assert.Equal(0f, axis.Y, 3);

        // 编组后：位移只保留沿轴分量（3,4 → 3,0）
        var (dx, dy) = CoaxialGroup.AlongAxis(scene, resolved, roots[0].Id, 3, 4);
        Assert.Equal(3, dx, 3);
        Assert.Equal(0, dy, 3);
    }

    [Fact]
    public void Rotate_WholeGroupTurnsAboutVerticalAxis_AndOrientationFollows()
    {
        var (scene, roots, _, optics) = BuildCoaxial(2);
        var resolved = AssemblyResolver.Resolve(scene);
        Assert.Equal(2, CoaxialGroup.Group(scene, resolved, roots[0].Id));

        double x0 = roots[0].Pos.X, x1 = roots[1].Pos.X, y0 = roots[0].Pos.Y;   // BuildCoaxial 两条都在 y=0
        double cx = (x0 + x1) / 2;
        Assert.True(CoaxialGroup.Rotate(scene, resolved, roots[0].Id, 90, out var reason), reason);

        // 两条绕组中心（cx, 0）转 90°：(x0,0) → (cx, x0−cx)；(x1,0) → (cx, x1−cx)
        Assert.Equal(cx, roots[0].Pos.X, 1);
        Assert.Equal(x0 - cx, roots[0].Pos.Y, 1);
        Assert.Equal(cx, roots[1].Pos.X, 1);
        Assert.Equal(x1 - cx, roots[1].Pos.Y, 1);

        // 朝向跟着转：光学件方位角 +90°、镜架 yaw 参数 +90°
        Assert.Equal(90, optics[0].Yaw, 3);
        Assert.Equal(90, optics[1].Yaw, 3);
        Assert.All(scene.Parts.Where(p => p.Kind == PartKind.Mount), m => Assert.Equal(90, m.GetDouble("yaw"), 3));

        // 光轴方向也转了 90° → 沿 +Y
        var after = AssemblyResolver.Resolve(scene);
        var axis = CoaxialGroup.AxisDirection(scene, after, roots[0].Id);
        Assert.Equal(0f, axis.X, 3);
        Assert.Equal(1f, axis.Y, 3);
    }

    [Fact]
    public void Rotate_BlockedWhenAHolderIsLocked()
    {
        var (scene, roots, _, _) = BuildCoaxial(2);
        var resolved = AssemblyResolver.Resolve(scene);
        Assert.Equal(2, CoaxialGroup.Group(scene, resolved, roots[0].Id));

        // 锁紧第一个接杆支架的锁紧螺丝
        var lockDef = PartAdjustments.For(roots[0]).Single();
        PartAdjustments.Nudge(roots[0], lockDef, 1);

        double x0 = roots[0].Pos.X, y0 = roots[0].Pos.Y;
        Assert.False(CoaxialGroup.Rotate(scene, resolved, roots[1].Id, 90, out var reason));
        Assert.NotNull(reason);
        Assert.Equal(x0, roots[0].Pos.X, 3);   // 转不动 → 原地
        Assert.Equal(y0, roots[0].Pos.Y, 3);
        Assert.Equal(0, scene.Parts.First(p => p.Kind == PartKind.Mount).GetDouble("yaw"), 3);
    }
    [Fact]
    public void ClearAllLinks_ResetsLinkageToDefaultOff_ButKeepsGroup()
    {
        var (scene, roots, _, _) = BuildCoaxial(2);
        var resolved = AssemblyResolver.Resolve(scene);
        CoaxialGroup.Group(scene, resolved, roots[0].Id);
        CoaxialGroup.SetLinked(scene, roots[0].Id, true);
        Assert.True(CoaxialGroup.IsLinked(scene, roots[0].Id));

        CoaxialGroup.ClearAllLinks(scene);
        Assert.False(CoaxialGroup.IsLinked(scene, roots[0].Id));         // 打开项目 → 联动回默认关
        Assert.NotNull(CoaxialGroup.GroupIdOf(scene, roots[0].Id));      // 组还在，只是不再自动跟随
    }
}

/// <summary>
/// 笼式链（CageChain）：同轴的笼板共用 4 根笼杆（穿过全部笼板），伸出量 rodExt 可调。
/// </summary>
public class CageChainTests
{
    private static Part AddPart(Scene scene, string key, float x, float y = 0, Part? parent = null)
    {
        var part = PartLibrary.Create(key, scene);
        part.Pos = new Vector3(x, y, 0);
        if (parent is not null) part.ParentId = parent.Id;
        scene.AddPart(part);
        return part;
    }

    /// <summary>在 x 处竖一条「支架→接杆→笼板」。</summary>
    private static Part AddCageOnPost(Scene scene, float x, float y = 0, string mountKey = "CP33")
    {
        var h = AddPart(scene, "PH100", x, y);
        var p = AddPart(scene, "TR100", x, y, h);
        return AddPart(scene, mountKey, x, y, p);
    }

    private static (float MinX, float MaxX) BoundsX(IReadOnlyList<MeshPart> meshes)
    {
        float lo = float.PositiveInfinity, hi = float.NegativeInfinity;
        foreach (var m in meshes)
            foreach (var p in m.Positions)
            {
                lo = Math.Min(lo, p.X);
                hi = Math.Max(hi, p.X);
            }
        return (lo, hi);
    }

    [Fact]
    public void TwoCoaxialCagePlates_FormOneChain()
    {
        var scene = new Scene();
        var a = AddCageOnPost(scene, -100);
        var b = AddCageOnPost(scene, 100);
        var resolved = AssemblyResolver.Resolve(scene);

        var chainA = CageChain.ChainOf(scene, resolved, a.Id);
        Assert.Equal(2, chainA.Count);
        Assert.Equal(a.Id, chainA[0].Part.Id);      // 沿轴从小到大
        Assert.Equal(b.Id, chainA[1].Part.Id);
        Assert.Equal(0, chainA[0].Along, 3);
        Assert.Equal(200, chainA[1].Along, 1);

        Assert.Equal(2, CageChain.ChainOf(scene, resolved, b.Id).Count);
    }

    [Fact]
    public void Chains_NeedSameAxis_NotJustSameHeight()
    {
        var scene = new Scene();
        var a = AddCageOnPost(scene, -100, 0);
        var b = AddCageOnPost(scene, 100, 60);     // 横向偏 60 mm：同高但不是同一条轴
        var resolved = AssemblyResolver.Resolve(scene);
        Assert.Single(CageChain.ChainOf(scene, resolved, a.Id));
        Assert.Single(CageChain.ChainOf(scene, resolved, b.Id));
    }

    [Fact]
    public void Chains_NeedSameCageSize_30And60DoNotMix()
    {
        var scene = new Scene();
        var a = AddCageOnPost(scene, -100);
        var b = AddCageOnPost(scene, 100, mountKey: "LCP34");   // 60 mm 笼
        var resolved = AssemblyResolver.Resolve(scene);
        Assert.Single(CageChain.ChainOf(scene, resolved, a.Id));
        Assert.Single(CageChain.ChainOf(scene, resolved, b.Id));
    }

    [Fact]
    public void SharedRodsSpanBothPlates_OnlyDrawnFromTheFirstPlate()
    {
        var scene = new Scene();
        var a = AddCageOnPost(scene, -100);
        var b = AddCageOnPost(scene, 100);
        var resolved = AssemblyResolver.Resolve(scene);

        var meshA = PartMeshes.Build(scene, resolved, a, false);
        var meshB = PartMeshes.Build(scene, resolved, b, false);
        var (aMin, aMax) = BoundsX(meshA);
        var (bMin, bMax) = BoundsX(meshB);

        // 第一块板：4 根长杆贯穿两块板 → X 范围远超单块板（跨到 +100 之后还伸出 rodExt）
        Assert.True(aMax > 110, $"锚点笼杆应穿到第二块板之后（aMax={aMax:0.0}）");
        Assert.True(aMin < -110, $"锚点笼杆应伸到第一块板之前（aMin={aMin:0.0}）");
        // 第二块板自己不画笼杆：只剩板体（不再有 50.8 的短杆伸出 ±25）
        Assert.True(bMax - bMin < 60, $"非锚点笼板不该再画自己的杆（宽度 {bMax - bMin:0.0}）");
    }

    [Fact]
    public void RodExtension_ControlsHowFarRodsStickOut()
    {
        var scene = new Scene();
        var a = AddCageOnPost(scene, -100);
        _ = AddCageOnPost(scene, 100);
        var resolved = AssemblyResolver.Resolve(scene);

        double ext0 = CageChain.RodExtension(scene, CageChain.ChainOf(scene, resolved, a.Id));
        Assert.Equal(CageChain.DefaultRodExt, ext0, 3);
        var (minDefault, maxDefault) = BoundsX(PartMeshes.Build(scene, resolved, a, false));

        CageChain.SetRodExtension(scene, resolved, a.Id, 60);
        Assert.Equal(60, CageChain.RodExtension(scene, CageChain.ChainOf(scene, resolved, a.Id)), 3);
        Assert.Equal(60, bExt(scene, a), 3);   // 整条链的参数一起改（从任一成员都读得到）

        var (minLong, maxLong) = BoundsX(PartMeshes.Build(scene, resolved, a, false));
        Assert.Equal(60 - ext0, maxLong - maxDefault, 1);         // +X 端多伸出 60−12.7
        Assert.Equal(60 - ext0, minDefault - minLong, 1);         // −X 端也多伸出同样多

        // 缩回去：0 表示平齐
        CageChain.SetRodExtension(scene, resolved, a.Id, 0);
        var (_, maxZero) = BoundsX(PartMeshes.Build(scene, resolved, a, false));
        Assert.True(maxZero < maxDefault);
    }

    private static double bExt(Scene scene, Part anyMember)
    {
        var r = AssemblyResolver.Resolve(scene);
        return CageChain.RodExtension(scene, CageChain.ChainOf(scene, r, anyMember.Id));
    }
}
