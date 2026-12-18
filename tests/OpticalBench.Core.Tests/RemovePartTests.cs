using System.Numerics;
using OpticalBench.Core.Assembly;
using OpticalBench.Core.Catalog;
using OpticalBench.Core.Model;

namespace OpticalBench.Core.Tests;

/// <summary>
/// P0 缺陷回归：删除零件必须「留在原地」——先按 <see cref="ResolvedScene"/> 回填坐标，再交给
/// <see cref="Scene.RemovePart(string)"/> 完成脱离。整链 底座 → 接杆支架 → 接杆 → 镜架 → 光学件，
/// 删任意一环，剩下的都不得瞬移，追迹口径也不得悄悄改变。
/// </summary>
public class RemovePartTests
{
    private const double Tol = 1e-3;

    private static void AssertClose(double expected, double actual, double tol = Tol) =>
        Assert.True(Math.Abs(expected - actual) <= tol,
            $"期望 {expected:R}，实际 {actual:R}，容差 {tol:R}");

    private static void AssertVecClose(Vector3 expected, Vector3 actual, double tol = Tol)
    {
        AssertClose(expected.X, actual.X, tol);
        AssertClose(expected.Y, actual.Y, tol);
        AssertClose(expected.Z, actual.Z, tol);
    }

    /// <summary>XY = 轴线（水平）位置：回填的就是它，删完之后必须一点不差。</summary>
    private static void AssertXyClose(Vector3 expected, Vector3 actual, double tol = Tol)
    {
        AssertClose(expected.X, actual.X, tol);
        AssertClose(expected.Y, actual.Y, tol);
    }

    private static Part AddPart(Scene scene, string key, float x = 0, float y = 0)
    {
        var part = PartLibrary.Create(key, scene);
        part.Pos = new Vector3(x, y, 0);
        scene.AddPart(part);
        return part;
    }

    private static OpticalElement AddOptic(Scene scene, string key)
    {
        var el = ElementLibrary.Create(key, scene);
        scene.Add(el);
        return el;
    }

    /// <summary>底座 → 接杆支架 → 接杆 → 镜架 → 光学件 整链，摆在 (110, -45) 这个不在原点的位置。</summary>
    private static (Scene Scene, Part Base, Part Holder, Part Post, Part Mount, OpticalElement Lens) FullChain()
    {
        var scene = new Scene();
        var b = AddPart(scene, "BE1", 110, -45);
        var h = AddPart(scene, "PH100");
        var p = AddPart(scene, "TR100");
        var m = AddPart(scene, "LMR1");
        var lens = AddOptic(scene, "lens");

        AssemblyRules.Attach(h, b);
        AssemblyRules.Attach(p, h);
        AssemblyRules.Attach(m, p);
        AssemblyRules.MountOptic(lens, m);

        // 接杆插入深度取一个中间值：避免恰好落在钳制出来的边界上，让「高度」这条坐标也有可比较的余地。
        var before = AssemblyResolver.Resolve(scene);
        var postState = before.Part(p.Id)!;
        p.Params.Set("slide", (postState.SlideMin + postState.SlideMax) / 2d);

        return (scene, b, h, p, m, lens);
    }

    /// <summary>删除后从任意零件沿 ParentId 往上走，确认装配树上没有环。</summary>
    private static void AssertNoCycle(Scene scene)
    {
        foreach (var part in scene.Parts)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var cur = part;
            while (cur is not null)
            {
                Assert.True(seen.Add(cur.Id), $"装配树出现环：{part.Id} 往上走又遇到 {cur.Id}");
                cur = cur.ParentId is null ? null : scene.FindPart(cur.ParentId);
            }
        }
    }

    // ── 删底座：支架 / 接杆 / 镜架 / 光学件都留在原轴线 XY 上 ────────────────

    [Fact]
    public void RemovePart_DeleteBase_ChildrenStayOnAxis_AndOpticStillTraced()
    {
        var (scene, b, h, p, m, lens) = FullChain();

        var before = AssemblyResolver.Resolve(scene);
        var lensBefore = before.Optic(lens.Id)!.Pos;
        var postBefore = before.Part(p.Id)!.Axis;
        var holderBefore = before.Part(h.Id)!.Axis;
        var mountBefore = before.Part(m.Id)!.Axis;

        Assert.True(AssemblyResolver.RemovePart(scene, before, b.Id));

        // 底座没了；接杆支架成为新的根零件，但坐标必须还是原来那条轴线
        Assert.Null(scene.FindPart(b.Id));
        Assert.Null(h.ParentId);
        AssertClose(holderBefore.X, h.Pos.X);
        AssertClose(holderBefore.Y, h.Pos.Y);

        var after = AssemblyResolver.Resolve(scene);
        AssertXyClose(holderBefore, after.Part(h.Id)!.Axis);
        AssertXyClose(postBefore, after.Part(p.Id)!.Axis);
        AssertXyClose(mountBefore, after.Part(m.Id)!.Axis);
        AssertXyClose(lensBefore, after.Optic(lens.Id)!.Pos);

        // 竖直方向是由装配链算出来的：底座一没，整摞少了底座那 4.7 mm 的垫高（齐刷刷降一层，不是瞬移）。
        // 这里只钉住「同一层上的人掉下去多少」这个可以推导的事实：底座厚度。
        double drop = lensBefore.Z - after.Optic(lens.Id)!.Pos.Z;
        AssertClose(AssemblyResolver.BaseHeight(b.ModelKey), drop);

        // 接杆仍插在支架里，镜架仍挂在接杆上 → 光学件照常追迹
        Assert.Equal(h.Id, p.ParentId);
        Assert.Equal(p.Id, m.ParentId);
        Assert.True(after.Optic(lens.Id)!.Traced);
        Assert.Equal(lens.Id, Assert.Single(after.TraceScene.Elements).Id);
    }

    // ── 删中间件（接杆支架）：接杆成为根，镜架仍在接杆上，仍追迹 ─────────────

    [Fact]
    public void RemovePart_DeleteHolder_PostBecomesRootOnSameAxis_AndOpticStillTraced()
    {
        var (scene, _, h, p, m, lens) = FullChain();

        var before = AssemblyResolver.Resolve(scene);
        var postAxisBefore = before.Part(p.Id)!.Axis;
        var lensBefore = before.Optic(lens.Id)!.Pos;

        Assert.True(AssemblyResolver.RemovePart(scene, before, h.Id));

        Assert.Null(scene.FindPart(h.Id));
        Assert.Null(p.ParentId);                       // 接杆成为根
        AssertClose(postAxisBefore.X, p.Pos.X);        // 且 XY 不变
        AssertClose(postAxisBefore.Y, p.Pos.Y);

        var after = AssemblyResolver.Resolve(scene);
        AssertXyClose(postAxisBefore, after.Part(p.Id)!.Axis);
        Assert.Equal(p.Id, m.ParentId);                // 镜架仍在接杆上
        AssertXyClose(lensBefore, after.Optic(lens.Id)!.Pos);
        Assert.True(after.Optic(lens.Id)!.Traced);     // 仍参与追迹
        Assert.Equal(lens.Id, Assert.Single(after.TraceScene.Elements).Id);
    }

    // ── 删接杆：镜架成为根（悬空）→ 光学件不再追迹、但留在原位 ─────────────

    [Fact]
    public void RemovePart_DeletePost_MountBecomesRoot_MountStaysButOpticNoLongerTraced()
    {
        var (scene, _, _, p, m, lens) = FullChain();

        var before = AssemblyResolver.Resolve(scene);
        var mountAxisBefore = before.Part(m.Id)!.Axis;
        var lensBefore = before.Optic(lens.Id)!.Pos;

        Assert.True(AssemblyResolver.RemovePart(scene, before, p.Id));

        Assert.Null(scene.FindPart(p.Id));
        Assert.Null(m.ParentId);
        AssertClose(mountAxisBefore.X, m.Pos.X);
        AssertClose(mountAxisBefore.Y, m.Pos.Y);

        var after = AssemblyResolver.Resolve(scene);
        AssertVecClose(mountAxisBefore, after.Part(m.Id)!.Axis);

        // 镜架还在「桌面上」（没装到接杆上）→ 光学件仍装在镜架里（Mounted），但不再追迹
        Assert.True(after.Optic(lens.Id)!.Mounted);
        Assert.False(after.Optic(lens.Id)!.Traced);
        Assert.Empty(after.TraceScene.Elements);
    }

    // ── 删镜架：光学件留在原位、脱离镜架、不再追迹 ──────────────────────────

    [Fact]
    public void RemovePart_DeleteMount_OpticStaysInPlace_Unmounts_AndIsNoLongerTraced()
    {
        var (scene, _, _, _, m, lens) = FullChain();

        var before = AssemblyResolver.Resolve(scene);
        var lensBefore = before.Optic(lens.Id)!.Pos;
        Assert.True(before.Optic(lens.Id)!.Traced);

        Assert.True(AssemblyResolver.RemovePart(scene, before, m.Id));

        Assert.Null(scene.FindPart(m.Id));
        Assert.Null(lens.MountPartId);                 // 从镜架里取出
        AssertVecClose(lensBefore, lens.Pos);          // 留在原位（Pos 已回填）

        var after = AssemblyResolver.Resolve(scene);
        Assert.False(after.Optic(lens.Id)!.Mounted);
        Assert.False(after.Optic(lens.Id)!.Traced);    // 设计如此：不再参与追迹
        Assert.Empty(after.TraceScene.Elements);
        AssertVecClose(lensBefore, after.Optic(lens.Id)!.Pos);
    }

    // ── 不存在的 id：返回 false，场景原样不动 ───────────────────────────────

    [Fact]
    public void RemovePart_UnknownId_ReturnsFalse_AndLeavesSceneUnchanged()
    {
        var (scene, b, h, p, m, lens) = FullChain();
        var resolved = AssemblyResolver.Resolve(scene);

        int partCount = scene.Parts.Count;
        int elemCount = scene.Elements.Count;
        var snapshot = scene.Parts.Select(x => (x.Id, x.ParentId, x.Pos)).ToList();

        Assert.False(AssemblyResolver.RemovePart(scene, resolved, "no-such-part-id"));

        Assert.Equal(partCount, scene.Parts.Count);
        Assert.Equal(elemCount, scene.Elements.Count);
        Assert.Equal(snapshot, scene.Parts.Select(x => (x.Id, x.ParentId, x.Pos)).ToList());

        // 场景仍能正常解析，追迹不丢
        var again = AssemblyResolver.Resolve(scene);
        Assert.True(again.Optic(lens.Id)!.Traced);
        Assert.Equal(b.Id, h.ParentId);
        Assert.Equal(h.Id, p.ParentId);
        Assert.Equal(p.Id, m.ParentId);
    }

    // ── 删除之后解析不抛异常、装配树无环 ───────────────────────────────────

    [Fact]
    public void RemovePart_AfterDelete_ResolveDoesNotThrow_AndTreeHasNoCycle()
    {
        // 删底座（删的是根）与删接杆支架（删的是中间件）两条路径都查一遍
        foreach (var victim in new[] { 0, 1 })
        {
            var (scene, b, h, p, m, lens) = FullChain();
            var resolved = AssemblyResolver.Resolve(scene);
            string id = victim == 0 ? b.Id : h.Id;

            Assert.True(AssemblyResolver.RemovePart(scene, resolved, id));

            var ex = Record.Exception(() => AssemblyResolver.Resolve(scene));
            Assert.Null(ex);
            AssertNoCycle(scene);
            Assert.NotNull(AssemblyResolver.Resolve(scene).Optic(lens.Id));
        }
    }

    // ── 子零件自己的子树仍挂在它身上（跟着它的新位置走） ────────────────────

    [Fact]
    public void RemovePart_ChildSubtreeStaysAttached_ToTheNewRoot()
    {
        var (scene, _, h, p, m, _) = FullChain();
        var resolved = AssemblyResolver.Resolve(scene);

        Assert.True(AssemblyResolver.RemovePart(scene, resolved, h.Id));

        // 支架没了 → 接杆成为根；镜架仍挂在接杆上（子子树没被拆散）
        Assert.Null(p.ParentId);
        Assert.Equal(p.Id, m.ParentId);

        var after = AssemblyResolver.Resolve(scene);
        AssertVecClose(resolved.Part(m.Id)!.Axis, after.Part(m.Id)!.Axis);
    }

    // ── 带凸耳偏移的镜架（光源壳体托架）：光学件中心 ≠ 轴线，回填要回填到世界位置 ──

    [Fact]
    public void RemovePart_DeleteHousingMount_LaserStaysAtEmissionCentre_NotTheAxis()
    {
        var scene = new Scene();
        var holder = AddPart(scene, "PH100", 60, 30);
        var post = AddPart(scene, "TR100");
        var housing = AddPart(scene, "HOUSING");
        var laser = AddOptic(scene, "laser");
        AssemblyRules.Attach(post, holder);
        AssemblyRules.Attach(housing, post);
        AssemblyRules.MountOptic(laser, housing);

        var before = AssemblyResolver.Resolve(scene);
        var laserBefore = before.Optic(laser.Id)!.Pos;
        // 壳体托架的发光中心在轴线前方 40+ mm：这两个坐标本来就不一样
        Assert.True(MathF.Abs(laserBefore.X - before.Part(housing.Id)!.Axis.X) > 40f,
            "光源壳体托架的光学中心应在轴线前方 40+ mm");
        Assert.True(before.Optic(laser.Id)!.Traced);

        Assert.True(AssemblyResolver.RemovePart(scene, before, housing.Id));

        Assert.Null(laser.MountPartId);
        AssertVecClose(laserBefore, laser.Pos);        // 留在原位的「原位」= 发光中心，不是轴线
        var after = AssemblyResolver.Resolve(scene);
        Assert.False(after.Optic(laser.Id)!.Traced);
        AssertVecClose(laserBefore, after.Optic(laser.Id)!.Pos);
    }

    // ── 裸调用 Scene.RemovePart 仍然不回填（保留现有行为，AutoMount 的回滚路径靠它） ──

    [Fact]
    public void SceneRemovePart_RawCall_StillDoesNotBackfill_OnlyNullsParentId()
    {
        var scene = new Scene();
        var holder = AddPart(scene, "PH100", 120, -40);
        var post = AddPart(scene, "TR100");
        AssemblyRules.Attach(post, holder);

        var resolved = AssemblyResolver.Resolve(scene);
        AssertVecClose(resolved.Part(post.Id)!.Axis, new Vector3(120, -40, 0));

        Assert.True(scene.RemovePart(holder.Id));
        Assert.Null(post.ParentId);
        // 裸调用不碰 Pos：接杆的陈旧落点还在 (0,0) → 这就是「瞬移」的来源
        Assert.Equal(Vector3.Zero, post.Pos);
    }
}
