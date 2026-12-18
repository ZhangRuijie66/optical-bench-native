using System.Numerics;
using OpticalBench.Core.Assembly;
using OpticalBench.Core.Catalog;
using OpticalBench.Core.Geometry;
using OpticalBench.Core.Model;
using OpticalBench.Core.Render;

namespace OpticalBench.Core.Tests;

/// <summary>
/// 可调螺丝微调（每颗螺丝只管自己的自由度）+ 锁紧语义 + 同轴接杆等高联动的单元测试。
/// 几何位置（旋钮摆在哪）见 PartMeshes 的 MountKnobs / BaseKnobs，数值来自官方模型网格实测。
/// </summary>
public class AdjustmentTests
{
    private static void AssertClose(double expected, double actual, double tol = 1e-3) =>
        Assert.True(Math.Abs(expected - actual) <= tol,
            $"期望 {expected:R}，实际 {actual:R}，容差 {tol:R}");

    private static Part AddPart(Scene scene, string key, float x = 0, float y = 0, Part? parent = null)
    {
        var part = PartLibrary.Create(key, scene);
        part.Pos = new Vector3(x, y, 0);
        if (parent is not null) part.ParentId = parent.Id;
        scene.AddPart(part);
        return part;
    }

    private static OpticalElement AddOptic(Scene scene, string key)
    {
        var el = ElementLibrary.Create(key, scene);
        scene.Add(el);
        return el;
    }

    /// <summary>一条最简装配：底座（可选）→ 套筒 → 接杆 → 镜架 → 光学件。</summary>
    private sealed record Rig(Scene Scene, Part? Base, Part Holder, Part Post, Part Mount, OpticalElement Optic);

    private static Rig BuildRig(string? baseKey = null, string mountKey = "LMR1", string opticKey = "lens",
        float x = 0, float y = 0)
    {
        var scene = new Scene();
        Part? basePart = baseKey is null ? null : AddPart(scene, baseKey, x, y);
        var holder = AddPart(scene, "PH100", x, y, basePart);
        var post = AddPart(scene, "TR100", 0, 0, holder);
        var mount = AddPart(scene, mountKey, 0, 0, post);
        var optic = AddOptic(scene, opticKey);
        AssemblyRules.MountOptic(optic, mount);
        return new Rig(scene, basePart, holder, post, mount, optic);
    }

    // ── 运动学调整架：俯仰螺丝只动 pitch，偏摆螺丝只动 yaw ────────────────────

    [Theory]
    [InlineData("KM100")]
    [InlineData("KM200")]
    [InlineData("KCB1")]
    public void KinematicMount_ScrewsAdjustSeparateDofs(string mountKey)
    {
        // KCB1 是直角调整架，只装反射镜
        var rig = BuildRig(mountKey: mountKey, opticKey: mountKey == "KCB1" ? "mirror" : "lens");
        var scene = rig.Scene;
        var baseline = AssemblyResolver.Resolve(scene).Optic(rig.Optic.Id)!;
        double yaw0 = baseline.Yaw, pitch0 = baseline.Pitch;

        Assert.True(PartAdjustments.TryGet(rig.Mount, "pitch", out var pitchDef));
        Assert.True(PartAdjustments.TryGet(rig.Mount, "yaw", out var yawDef));
        Assert.NotEqual(pitchDef.ParamKey, yawDef.ParamKey);

        // 俯仰螺丝：pitch 变、yaw 不动
        double p = PartAdjustments.Nudge(rig.Mount, pitchDef, 1);
        AssertClose(0.1, p, 1e-9);
        var afterPitch = AssemblyResolver.Resolve(scene).Optic(rig.Optic.Id)!;
        AssertClose(pitch0 + 0.1, afterPitch.Pitch, 1e-6);
        AssertClose(yaw0, afterPitch.Yaw, 1e-6);

        // 偏摆螺丝：yaw 变、pitch 不再动
        double y = PartAdjustments.Nudge(rig.Mount, yawDef, 1);
        AssertClose(0.1, y, 1e-9);
        var afterYaw = AssemblyResolver.Resolve(scene).Optic(rig.Optic.Id)!;
        AssertClose(pitch0 + 0.1, afterYaw.Pitch, 1e-6);
        AssertClose(yaw0 + 0.1, afterYaw.Yaw, 1e-6);

        // 量程 ±4°：拧到底被钳住
        for (int i = 0; i < 100; i++) PartAdjustments.Nudge(rig.Mount, pitchDef, 1);
        AssertClose(PartAdjustments.KinematicRangeDeg, PartAdjustments.Value(rig.Mount, pitchDef), 1e-9);
        for (int i = 0; i < 200; i++) PartAdjustments.Nudge(rig.Mount, yawDef, -1);
        AssertClose(-PartAdjustments.KinematicRangeDeg, PartAdjustments.Value(rig.Mount, yawDef), 1e-9);

        // 归零：两侧都回到 0，朝向回到基线
        PartAdjustments.Reset(rig.Mount, pitchDef);
        PartAdjustments.Reset(rig.Mount, yawDef);
        var reset = AssemblyResolver.Resolve(scene).Optic(rig.Optic.Id)!;
        AssertClose(yaw0, reset.Yaw, 1e-6);
        AssertClose(pitch0, reset.Pitch, 1e-6);
    }

    [Fact]
    public void Tracing_UsesAdjustedOrientation()
    {
        // 追踪子场景里的元件朝向必须已经带上螺丝微调，否则光路不会跟着偏。
        var rig = BuildRig(mountKey: "KM100", opticKey: "mirror");
        PartAdjustments.TryGet(rig.Mount, "pitch", out var def);
        PartAdjustments.Nudge(rig.Mount, def, 3);
        var traced = AssemblyResolver.Resolve(rig.Scene).TraceScene.Elements.Single(e => e.Id == rig.Optic.Id);
        AssertClose(rig.Optic.Pitch + 0.3, traced.Pitch, 1e-6);
        Assert.Equal(0d, rig.Optic.Pitch);   // 元件自己存的仍是标称值
    }

    [Fact]
    public void Nudge_ReverseStepsDecrease_AndClampAtBothEnds()
    {
        var rig = BuildRig(mountKey: "KM100", opticKey: "lens");
        var def = PartAdjustments.For(rig.Mount).First(d => d.Role == "pitch");

        // 反向（逆时针）连续 5 格 → −0.5°，角度变负、不会卡在 0
        for (int i = 0; i < 5; i++) PartAdjustments.Nudge(rig.Mount, def, -1);
        AssertClose(-0.5, PartAdjustments.Value(rig.Mount, def), 1e-9);
        AssertClose(-0.5, AssemblyResolver.Resolve(rig.Scene).Optic(rig.Optic.Id)!.Pitch, 1e-6);

        // 再正向一格回来 → −0.4°
        PartAdjustments.Nudge(rig.Mount, def, 1);
        AssertClose(-0.4, PartAdjustments.Value(rig.Mount, def), 1e-9);

        // 两端都钳住：−4° / +4°
        for (int i = 0; i < 100; i++) PartAdjustments.Nudge(rig.Mount, def, -1);
        AssertClose(-PartAdjustments.KinematicRangeDeg, PartAdjustments.Value(rig.Mount, def), 1e-9);
        for (int i = 0; i < 200; i++) PartAdjustments.Nudge(rig.Mount, def, 1);
        AssertClose(PartAdjustments.KinematicRangeDeg, PartAdjustments.Value(rig.Mount, def), 1e-9);
    }

    // ── 位移台 / 旋转台 ──────────────────────────────────────────────────────

    [Fact]
    public void XYStage_MicrometersShiftWholeAssembly_InTheirOwnAxis()
    {
        var rig = BuildRig(baseKey: "DT12XY", x: 100, y: 50);
        var before = AssemblyResolver.Resolve(rig.Scene).Optic(rig.Optic.Id)!;

        Assert.True(PartAdjustments.TryGet(rig.Base!, "x", out var xDef));
        Assert.True(PartAdjustments.TryGet(rig.Base!, "y", out var yDef));

        PartAdjustments.Nudge(rig.Base!, xDef, 2);   // +0.10 mm
        var afterX = AssemblyResolver.Resolve(rig.Scene).Optic(rig.Optic.Id)!;
        AssertClose(before.Pos.X + 0.10, afterX.Pos.X, 1e-4);
        AssertClose(before.Pos.Y, afterX.Pos.Y, 1e-4);
        AssertClose(before.Pos.Z, afterX.Pos.Z, 1e-4);

        PartAdjustments.Nudge(rig.Base!, yDef, -4);  // −0.20 mm
        var afterY = AssemblyResolver.Resolve(rig.Scene).Optic(rig.Optic.Id)!;
        AssertClose(before.Pos.X + 0.10, afterY.Pos.X, 1e-4);
        AssertClose(before.Pos.Y - 0.20, afterY.Pos.Y, 1e-4);
        AssertClose(before.Pos.Z, afterY.Pos.Z, 1e-4);

        // 量程 ±3 mm
        for (int i = 0; i < 200; i++) PartAdjustments.Nudge(rig.Base!, xDef, 1);
        AssertClose(PartAdjustments.StageRangeMm, PartAdjustments.Value(rig.Base!, xDef), 1e-9);
    }

    [Fact]
    public void RotationStage_RotatesOptic_AboutVerticalAxis()
    {
        var rig = BuildRig(baseKey: "RP005", x: 0, y: 0);
        var before = AssemblyResolver.Resolve(rig.Scene).Optic(rig.Optic.Id)!;

        Assert.True(PartAdjustments.TryGet(rig.Base!, "rot", out var rotDef));
        PartAdjustments.Nudge(rig.Base!, rotDef, 5);   // +0.5°
        var after = AssemblyResolver.Resolve(rig.Scene).Optic(rig.Optic.Id)!;
        AssertClose(before.Yaw + 0.5, after.Yaw, 1e-6);
        AssertClose(before.Pitch, after.Pitch, 1e-6);
        AssertClose(before.Pos.Z, after.Pos.Z, 1e-4);

        for (int i = 0; i < 500; i++) PartAdjustments.Nudge(rig.Base!, rotDef, 1);
        AssertClose(PartAdjustments.RotRangeDeg, PartAdjustments.Value(rig.Base!, rotDef), 1e-9);
    }

    // ── 透镜套管滑环：沿光轴平移（调焦） ─────────────────────────────────────

    [Fact]
    public void TubeSlideRing_MovesOpticAlongOpticalAxisOnly()
    {
        var rig = BuildRig(mountKey: "SM1L15", opticKey: "lens");
        var before = AssemblyResolver.Resolve(rig.Scene).Optic(rig.Optic.Id)!;

        Assert.True(PartAdjustments.TryGet(rig.Mount, "focus", out var def));
        PartAdjustments.Nudge(rig.Mount, def, 4);   // +0.20 mm 沿光轴
        var after = AssemblyResolver.Resolve(rig.Scene).Optic(rig.Optic.Id)!;

        // 光轴沿 +X（yaw 0）：X 变，Y/Z 不变
        AssertClose(before.Pos.X + 0.20, after.Pos.X, 1e-4);
        AssertClose(before.Pos.Y, after.Pos.Y, 1e-4);
        AssertClose(before.Pos.Z, after.Pos.Z, 1e-4);
        AssertClose(before.Yaw, after.Yaw, 1e-9);

        for (int i = 0; i < 400; i++) PartAdjustments.Nudge(rig.Mount, def, 1);
        AssertClose(PartAdjustments.FocusRangeMm, PartAdjustments.Value(rig.Mount, def), 1e-9);
    }

    // ── 锁紧螺丝 / 锁紧环 ────────────────────────────────────────────────────

    [Fact]
    public void HolderLockScrew_BlocksHeightChange_UntilLoosened()
    {
        var rig = BuildRig();
        var resolved = AssemblyResolver.Resolve(rig.Scene);
        double slider0 = rig.Post.GetDouble("slide");

        Assert.False(PartAdjustments.Value(rig.Holder, PartAdjustments.For(rig.Holder).Single()) > 0.5,
            "新放的套筒锁紧螺丝默认松开");

        // 松开状态：高度可调
        double moved = AssemblyResolver.StepPostSlide(rig.Scene, resolved, rig.Post.Id, 5);
        Assert.NotEqual(slider0, moved);

        // 拧紧：高度锁死
        var lockDef = PartAdjustments.For(rig.Holder).Single();
        double locked = PartAdjustments.Nudge(rig.Holder, lockDef, 1);
        AssertClose(1, locked, 1e-9);
        Assert.True(AssemblyResolver.IsPostLocked(rig.Scene, rig.Post.Id));

        var r2 = AssemblyResolver.Resolve(rig.Scene);
        double slideBefore = rig.Post.GetDouble("slide");
        AssertClose(slideBefore, AssemblyResolver.StepPostSlide(rig.Scene, r2, rig.Post.Id, 5), 1e-9);
        AssertClose(slideBefore, AssemblyResolver.SetPostSlide(rig.Scene, r2, rig.Post.Id, 10), 1e-9);
        double opticZ = r2.Optic(rig.Optic.Id)!.Pos.Z;
        AssertClose(opticZ, AssemblyResolver.SetOpticHeight(rig.Scene, r2, rig.Optic.Id, opticZ + 20), 1e-6);

        // 松开：又能调
        PartAdjustments.Nudge(rig.Holder, lockDef, 1);
        Assert.False(AssemblyResolver.IsPostLocked(rig.Scene, rig.Post.Id));
        Assert.NotEqual(slideBefore, AssemblyResolver.StepPostSlide(rig.Scene, AssemblyResolver.Resolve(rig.Scene), rig.Post.Id, 5));
    }

    [Fact]
    public void RetainingRing_LockedByDefault_BlocksUnmount_UntilLoosened()
    {
        var rig = BuildRig(mountKey: "LMR1", opticKey: "lens");
        var resolved = AssemblyResolver.Resolve(rig.Scene);

        Assert.True(AssemblyResolver.IsOpticLocked(rig.Scene, rig.Optic.Id), "LMR 锁紧环默认拧紧");
        Assert.False(AssemblyResolver.UnmountOptic(rig.Scene, resolved, rig.Optic.Id));
        Assert.Equal(rig.Mount.Id, rig.Optic.MountPartId);

        Assert.True(PartAdjustments.TryGet(rig.Mount, "ring", out var ringDef));
        PartAdjustments.Nudge(rig.Mount, ringDef, 1);   // 松开
        Assert.False(AssemblyResolver.IsOpticLocked(rig.Scene, rig.Optic.Id));
        Assert.True(AssemblyResolver.UnmountOptic(rig.Scene, AssemblyResolver.Resolve(rig.Scene), rig.Optic.Id));
        Assert.Null(rig.Optic.MountPartId);
    }

    // ── 同轴接杆：共光轴等高联动 ────────────────────────────────────────────

    private static (Scene Scene, Part PostA, OpticalElement OpticA, Part PostB, OpticalElement OpticB) TwoAlignedRigs()
    {
        var scene = new Scene();
        foreach (double x in new[] { -100.0, 100.0 })
        {
            var holder = AddPart(scene, "PH100", (float)x, 0);
            var post = AddPart(scene, "TR100", 0, 0, holder);
            var mount = AddPart(scene, "LMR1", 0, 0, post);
            var optic = AddOptic(scene, "lens");
            AssemblyRules.MountOptic(optic, mount);
        }
        AssemblyResolver.AlignAxis(scene, 150);
        var posts = scene.Parts.Where(p => p.Kind == PartKind.Post).ToArray();
        var a = scene.Elements[0];
        var b = scene.Elements[1];
        return (scene, posts[0], a, posts[1], b);
    }

    [Fact]
    public void CoaxialPeers_MoveTogether_WhenOnePostHeightChanges()
    {
        var (scene, postA, opticA, postB, opticB) = TwoAlignedRigs();
        var resolved = AssemblyResolver.Resolve(scene);
        AssertClose(resolved.Optic(opticA.Id)!.Pos.Z, resolved.Optic(opticB.Id)!.Pos.Z, 1e-6);

        var peers = CoaxialAxis.Peers(scene, resolved, opticA.Id);
        Assert.Equal([opticB.Id], peers);

        double target = resolved.Optic(opticA.Id)!.Pos.Z + 3;
        double actual = CoaxialAxis.SetHeight(scene, resolved, opticA.Id, target);
        AssertClose(target, actual, 1e-6);

        var after = AssemblyResolver.Resolve(scene);
        AssertClose(actual, after.Optic(opticA.Id)!.Pos.Z, 1e-6);
        AssertClose(actual, after.Optic(opticB.Id)!.Pos.Z, 1e-6);   // 同伴跟着等高
    }

    [Fact]
    public void CoaxialPeers_DoNotDragNonAlignedAssemblies()
    {
        var (scene, postA, opticA, postB, opticB) = TwoAlignedRigs();
        // 把 B 单独调低 → 不同轴了
        var r = AssemblyResolver.Resolve(scene);
        double zb = r.Optic(opticB.Id)!.Pos.Z;
        var postBState = r.Part(postB.Id)!;
        AssemblyResolver.SetPostSlide(scene, r, postB.Id, postBState.Slide - 10);

        var r2 = AssemblyResolver.Resolve(scene);
        Assert.Empty(CoaxialAxis.Peers(scene, r2, opticA.Id));
        double za = r2.Optic(opticA.Id)!.Pos.Z;
        CoaxialAxis.SetHeight(scene, r2, opticA.Id, za + 2);
        var r3 = AssemblyResolver.Resolve(scene);
        AssertClose(zb - 10, r3.Optic(opticB.Id)!.Pos.Z, 1e-6);      // B 没被拖着走
        AssertClose(za + 2, r3.Optic(opticA.Id)!.Pos.Z, 1e-6);
    }

    [Fact]
    public void StepPostSlide_KeepsCoaxialGroupTogether()
    {
        var (scene, postA, opticA, postB, opticB) = TwoAlignedRigs();
        var resolved = AssemblyResolver.Resolve(scene);
        double z0 = resolved.Optic(opticA.Id)!.Pos.Z;

        CoaxialAxis.StepPostSlide(scene, resolved, postA.Id, 2);
        var after = AssemblyResolver.Resolve(scene);
        AssertClose(z0 + 2, after.Optic(opticA.Id)!.Pos.Z, 1e-6);
        AssertClose(z0 + 2, after.Optic(opticB.Id)!.Pos.Z, 1e-6);
    }

    [Fact]
    public void SnapToCommonAxis_BringsNewOpticToSharedHeight()
    {
        var (scene, postA, opticA, postB, opticB) = TwoAlignedRigs();
        double axisZ = AssemblyResolver.Resolve(scene).Optic(opticA.Id)!.Pos.Z;

        // 第三条装配，高度随便错开
        var holder = AddPart(scene, "PH100", 0, 150);
        var post = AddPart(scene, "TR100", 0, 0, holder);
        var mount = AddPart(scene, "LMR1", 0, 0, post);
        var optic = AddOptic(scene, "lens");
        AssemblyRules.MountOptic(optic, mount);
        var r = AssemblyResolver.Resolve(scene);
        double offZ = r.Optic(optic.Id)!.Pos.Z;
        Assert.True(Math.Abs(offZ - axisZ) > 0.5, $"第三条应当不在共同光轴上（{offZ} vs {axisZ}）");

        Assert.True(CoaxialAxis.SnapToCommonAxis(scene, r, optic.Id));
        var after = AssemblyResolver.Resolve(scene);
        AssertClose(axisZ, after.Optic(optic.Id)!.Pos.Z, 0.01);
        AssertClose(axisZ, after.Optic(opticA.Id)!.Pos.Z, 1e-6);   // 原来的没被带跑
    }

    [Fact]
    public void CommonAxisZ_IsModeOfTracedHeights()
    {
        var (scene, postA, opticA, postB, opticB) = TwoAlignedRigs();
        var r = AssemblyResolver.Resolve(scene);
        double axisZ = r.Optic(opticA.Id)!.Pos.Z;
        AssertClose(axisZ, CoaxialAxis.CommonAxisZ(scene, r)!.Value, 1e-6);
        var remaining = CoaxialAxis.CommonAxisZ(scene, r, opticA.Id);
        Assert.NotNull(remaining);
        AssertClose(axisZ, remaining!.Value, 1e-6);
    }

    // ── 拾取角色（螺丝网格） ─────────────────────────────────────────────────

    [Fact]
    public void AdjustableParts_ExposePickableScrewMeshes_WithDistinctRoleTags()
    {
        foreach (var (key, expected) in new[]
                 {
                     ("KM100", new[] { "#pitch", "#yaw" }),
                     ("KM200", new[] { "#pitch", "#yaw" }),
                     ("KCB1", new[] { "#pitch", "#yaw" }),
                     ("DT12XY", new[] { "#x", "#y" }),
                     ("RP005", new[] { "#rot" }),
                 })
        {
            var scene = new Scene();
            var part = AddPart(scene, key);
            var resolved = AssemblyResolver.Resolve(scene);
            var tags = PartMeshes.Build(scene, resolved, part, isDark: true).Select(m => m.Tag).ToHashSet();
            foreach (var suffix in expected)
                Assert.Contains(part.Id + suffix, tags);
        }
    }

    [Fact]
    public void HolderLock_LmrRing_TubeSlide_AreSeparatePickableRoles()
    {
        // 套筒：锁紧螺丝 #lock
        var s1 = new Scene();
        var holder = AddPart(s1, "PH100");
        var tags1 = PartMeshes.Build(s1, AssemblyResolver.Resolve(s1), holder, true).Select(m => m.Tag).ToHashSet();
        Assert.Contains(holder.Id + "#lock", tags1);

        // LMR 镜架：锁紧环 #ring
        var s2 = new Scene();
        var lmr = AddPart(s2, "LMR1");
        var tags2 = PartMeshes.Build(s2, AssemblyResolver.Resolve(s2), lmr, true).Select(m => m.Tag).ToHashSet();
        Assert.Contains(lmr.Id + "#ring", tags2);

        // 透镜套管：滑环 #slide；管体本身仍是零件 id（点管体 = 选中零件）
        var s3 = new Scene();
        var tube = AddPart(s3, "SM1L15");
        var tags3 = PartMeshes.Build(s3, AssemblyResolver.Resolve(s3), tube, true).Select(m => m.Tag).ToHashSet();
        Assert.Contains(tube.Id + "#slide", tags3);
        Assert.Contains(tube.Id, tags3);
    }

    [Fact]
    public void ForkClamp_ComesWithCaptiveScrewAlreadyAttached()
    {
        var scene = new Scene();
        var clamp = PartLibrary.CreateWithAttachments("CF125C", scene);
        scene.AddPart(clamp);

        var screw = Assert.Single(scene.ChildrenOf(clamp.Id));
        Assert.Equal(PartKind.Screw, screw.Kind);
        Assert.Equal("CF125C-SCREW", screw.ModelKey);
        Assert.False(screw.GetBool("fixed", true), "随压块带来的螺丝还没拧入（悬浮在槽口上方）");
        Assert.Equal(ForkClamp.DefaultScrewR, screw.GetDouble("screwR", -1), 6);

        var resolved = AssemblyResolver.Resolve(scene);
        Assert.NotNull(resolved.Part(screw.Id));
        Assert.Equal(clamp.Id, resolved.Part(screw.Id)!.ParentId);

        // 其它零件不带随附件
        var other = new Scene();
        var holder = PartLibrary.CreateWithAttachments("PH100", other);
        other.AddPart(holder);
        Assert.Empty(other.ChildrenOf(holder.Id));
    }
}
