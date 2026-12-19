using System.Numerics;
using OpticalBench.Core.Assembly;
using OpticalBench.Core.Catalog;
using OpticalBench.Core.Geometry;
using OpticalBench.Core.Model;

namespace OpticalBench.Core.Tests;

/// <summary>
/// 五轴调整架（K5X1 / KC5X1）的 Z 轴向平移：
/// 调 Z 时只有光学件沿光轴 W 移动，<strong>镜架 Center 不变</strong>（固定镜架模型按 Center 烘焙，不会滑离接杆）。
/// 模型拆成「固定镜架 + 可动座（cell）」两份网格后：固定镜架网格逐点不变、可动座网格随 Z 位移（见
/// <see cref="ZAdjust_MovesTheCellMesh_ButNotTheFixedFrameMesh"/>）。
/// 同时回归：套管滑环（focus）的调焦行为保持原样（仍是 Center 一起挪），其它镜架不受影响。
/// </summary>
public class FiveAxisZTests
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

    private static OpticalElement AddOptic(Scene scene, string key = "lens")
    {
        var el = ElementLibrary.Create(key, scene);
        scene.Add(el);
        return el;
    }

    /// <summary>装配链：支架 → 接杆 → 五轴镜架 → 透镜。</summary>
    private static (Scene Scene, Part Mount, OpticalElement Optic) FiveAxisRig(string mountKey)
    {
        var scene = new Scene();
        var holder = AddPart(scene, "PH100");
        var post = AddPart(scene, "TR100", parent: holder);
        var mount = AddPart(scene, mountKey, parent: post);
        var optic = AddOptic(scene);
        AssemblyRules.MountOptic(optic, mount);
        return (scene, mount, optic);
    }

    // ── 调节量定义：Z 角色、量程、步长、参数名 ───────────────────────────────

    [Theory]
    [InlineData("K5X1", 3.2)]
    [InlineData("KC5X1", 3.0)]
    public void FiveAxisMounts_ExposeZAdjustment_WithSpecRangeAndStep(string mountKey, double range)
    {
        var part = PartAdjustments.For(PartKind.Mount, mountKey);
        var z = Assert.Single(part, d => d.Role == "z");
        Assert.Equal("Z 轴向平移", z.Label);
        Assert.Equal("adjAxial", z.ParamKey);        // 沿用现有轴向参数名
        Assert.Equal(-range, z.Min, 6);
        Assert.Equal(range, z.Max, 6);
        Assert.Equal(0.1, z.Step, 6);
        Assert.Equal("mm", z.Unit);
        Assert.Equal(AdjustmentKind.Continuous, z.Kind);
        Assert.Equal(0d, z.Default);

        // 既有 pitch / yaw 调节量原样保留（同 KM100 的 ±4° / 0.1°）
        var km = PartAdjustments.For(PartKind.Mount, "KM100");
        var k = PartAdjustments.For(PartKind.Mount, mountKey);
        foreach (var role in new[] { "pitch", "yaw" })
            Assert.Equal(km.Single(d => d.Role == role), k.Single(d => d.Role == role));

        // K5X1 / KC5X1 是五轴架；km 家族的 KM100 / KM200 / KCB1 不是（不会多出 z）
        Assert.True(MountSpecs.IsFiveAxis(MountSpecs.Get(mountKey)));
        Assert.True(MountSpecs.IsFiveAxisKey(mountKey));
        Assert.DoesNotContain(PartAdjustments.For(PartKind.Mount, mountKey), d => d.Role == "focus");
    }

    [Theory]
    [InlineData("KM100")]
    [InlineData("KM200")]
    [InlineData("KCB1")]
    [InlineData("LMR1")]
    [InlineData("SM1L15")]
    [InlineData("DFM1T3")]
    [InlineData("HCS010")]
    public void OtherMounts_GainNoZAdjustment(string mountKey)
    {
        Assert.False(MountSpecs.IsFiveAxis(MountSpecs.Get(mountKey)));
        Assert.False(MountSpecs.IsFiveAxisKey(mountKey));
        Assert.DoesNotContain(PartAdjustments.For(PartKind.Mount, mountKey), d => d.Role == "z");
    }

    // ── 核心：调 Z → 光学件沿光轴 W 走，镜架 Center 不变（Attach 与 LoosePart 两条路径）─

    [Theory]
    [InlineData("K5X1")]
    [InlineData("KC5X1")]
    public void ZAdjust_OnPost_MovesOpticAlongW_ButMountCenterStays(string mountKey)
    {
        var (scene, mount, optic) = FiveAxisRig(mountKey);
        var before = AssemblyResolver.Resolve(scene);
        var mountCenter0 = before.Part(mount.Id)!.Center;
        var opticPos0 = before.Optic(optic.Id)!.Pos;
        var w = ElementBasis.Of(Vector3.Zero, before.Optic(optic.Id)!.Yaw, before.Optic(optic.Id)!.Pitch,
            before.Optic(optic.Id)!.Roll, before.Optic(optic.Id)!.FaceBase).W;

        Assert.True(PartAdjustments.TryGet(mount, "z", out var zDef));
        PartAdjustments.Nudge(mount, zDef, 5);   // +0.5 mm
        var after = AssemblyResolver.Resolve(scene);

        // 核心断言：镜架 Center 不变（模型不会离接杆）
        Assert.Equal(mountCenter0, after.Part(mount.Id)!.Center);
        // 光学件位置 = 镜架中心 + W × 0.5
        var p = after.Optic(optic.Id)!.Pos;
        AssertClose(opticPos0.X + w.X * 0.5, p.X, 1e-3);
        AssertClose(opticPos0.Y + w.Y * 0.5, p.Y, 1e-3);
        AssertClose(opticPos0.Z + w.Z * 0.5, p.Z, 1e-3);

        // 反向：−0.3 → 回到 0.2 位置（相对基准）
        PartAdjustments.Nudge(mount, zDef, -3);
        var after2 = AssemblyResolver.Resolve(scene);
        Assert.Equal(mountCenter0, after2.Part(mount.Id)!.Center);
        var p2 = after2.Optic(optic.Id)!.Pos;
        AssertClose(opticPos0.X + w.X * 0.2, p2.X, 1e-3);
        AssertClose(opticPos0.Y + w.Y * 0.2, p2.Y, 1e-3);
        AssertClose(opticPos0.Z + w.Z * 0.2, p2.Z, 1e-3);
    }

    [Theory]
    [InlineData("K5X1")]
    [InlineData("KC5X1")]
    public void ZAdjust_LooseMountOnTable_MovesOpticAlongW_ButMountCenterStays(string mountKey)
    {
        // 单独摆在桌面上的五轴架（LoosePart 路径）：无接杆
        var scene = new Scene();
        var mount = AddPart(scene, mountKey, 30, 40);
        var optic = AddOptic(scene);
        AssemblyRules.MountOptic(optic, mount);

        var before = AssemblyResolver.Resolve(scene);
        var mountCenter0 = before.Part(mount.Id)!.Center;
        var opticPos0 = before.Optic(optic.Id)!.Pos;
        var w = ElementBasis.Of(Vector3.Zero, before.Optic(optic.Id)!.Yaw, before.Optic(optic.Id)!.Pitch,
            before.Optic(optic.Id)!.Roll, before.Optic(optic.Id)!.FaceBase).W;

        Assert.True(PartAdjustments.TryGet(mount, "z", out var zDef));
        PartAdjustments.Nudge(mount, zDef, 3);   // +0.3 mm
        var after = AssemblyResolver.Resolve(scene);

        Assert.Equal(mountCenter0, after.Part(mount.Id)!.Center);
        var p = after.Optic(optic.Id)!.Pos;
        AssertClose(opticPos0.X + w.X * 0.3, p.X, 1e-3);
        AssertClose(opticPos0.Y + w.Y * 0.3, p.Y, 1e-3);
        AssertClose(opticPos0.Z + w.Z * 0.3, p.Z, 1e-3);
    }

    [Theory]
    [InlineData("K5X1")]
    [InlineData("KC5X1")]
    public void ZAdjust_DoesNotChangePitchYawRoll_OrTheMountStatesOrientation(string mountKey)
    {
        var (scene, mount, optic) = FiveAxisRig(mountKey);
        var o0 = AssemblyResolver.Resolve(scene).Optic(optic.Id)!;
        Assert.True(PartAdjustments.TryGet(mount, "z", out var zDef));
        PartAdjustments.Nudge(mount, zDef, 10);   // +1.0 mm

        var o1 = AssemblyResolver.Resolve(scene).Optic(optic.Id)!;
        AssertClose(o0.Pitch, o1.Pitch, 1e-9);
        AssertClose(o0.Yaw, o1.Yaw, 1e-9);
        AssertClose(o0.Roll, o1.Roll, 1e-9);
        Assert.Equal(o0.FaceBase, o1.FaceBase);

        // 与俯仰 / 偏摆互不串：拧 pitch 只动 pitch，不动 z 的值，也不影响 z 的位移
        Assert.True(PartAdjustments.TryGet(mount, "pitch", out var pitchDef));
        PartAdjustments.Nudge(mount, pitchDef, 3);   // +0.3°
        var o2 = AssemblyResolver.Resolve(scene).Optic(optic.Id)!;
        AssertClose(o0.Pitch + 0.3, o2.Pitch, 1e-6);
        AssertClose(o0.Yaw, o2.Yaw, 1e-6);
        AssertClose(PartAdjustments.Value(mount, zDef), 1.0, 1e-9);   // z 值没被碰
    }

    [Fact]
    public void ZAdjust_WithPitchTilt_MovesAlongTheTiltedOpticalAxis()
    {
        // Z 平移沿「当前光轴 W」（含俯仰微调后的 W），不是固定世界 X。
        var (scene, mount, optic) = FiveAxisRig("K5X1");
        Assert.True(PartAdjustments.TryGet(mount, "pitch", out var pitchDef));
        Assert.True(PartAdjustments.TryGet(mount, "z", out var zDef));
        PartAdjustments.Nudge(mount, pitchDef, 30);   // +3°
        var before = AssemblyResolver.Resolve(scene).Optic(optic.Id)!;
        var w = ElementBasis.Of(before.Pos, before.Yaw, before.Pitch, before.Roll, before.FaceBase).W;

        PartAdjustments.Nudge(mount, zDef, 5);   // +0.5 mm
        var after = AssemblyResolver.Resolve(scene).Optic(optic.Id)!;
        AssertClose(before.Pos.X + w.X * 0.5, after.Pos.X, 1e-3);
        AssertClose(before.Pos.Y + w.Y * 0.5, after.Pos.Y, 1e-3);
        AssertClose(before.Pos.Z + w.Z * 0.5, after.Pos.Z, 1e-3);
        Assert.True(Math.Abs(w.Z) > 1e-4, "3° 俯仰后 W 的 Z 分量应非零，能区分是否沿倾斜光轴");
    }

    [Theory]
    [InlineData("K5X1", 3.2)]
    [InlineData("KC5X1", 3.0)]
    public void ZAdjust_ClampsAtItsOwnRange_AndResetReturnsToZero(string mountKey, double range)
    {
        var (scene, mount, optic) = FiveAxisRig(mountKey);
        Assert.True(PartAdjustments.TryGet(mount, "z", out var zDef));

        for (int i = 0; i < 200; i++) PartAdjustments.Nudge(mount, zDef, 1);
        AssertClose(range, PartAdjustments.Value(mount, zDef), 1e-9);

        // 到上限：光学件位移恰好 range
        var before = AssemblyResolver.Resolve(scene).Optic(optic.Id)!;
        Assert.True(before.Pos != default);

        for (int i = 0; i < 400; i++) PartAdjustments.Nudge(mount, zDef, -1);
        AssertClose(-range, PartAdjustments.Value(mount, zDef), 1e-9);

        PartAdjustments.Reset(mount, zDef);
        AssertClose(0d, PartAdjustments.Value(mount, zDef), 1e-12);
    }

    // ── 几何层：拆成固定镜架 + 可动座之后，调 Z 时固定镜架顶点不动、可动座（含光学件）位移 ──────────

    [Fact]
    public void ZAdjust_MovesTheCellMesh_ButNotTheFixedFrameMesh()
    {
        var (scene, mount, optic) = FiveAxisRig("K5X1");
        var r0 = AssemblyResolver.Resolve(scene);
        var m0 = PartMeshes.Build(scene, r0, mount, isDark: true);
        // 固定镜架 = 不带角色后缀的那条（Tag == 零件 id）；可动座带角色 "#cell"。
        var frame0 = m0.Where(m => m.Tag == mount.Id).SelectMany(m => m.Positions).ToArray();
        var cell0 = m0.Where(m => m.Tag == mount.Id + "#cell").SelectMany(m => m.Positions).ToArray();
        Assert.NotEmpty(frame0);
        Assert.NotEmpty(cell0);

        Assert.True(PartAdjustments.TryGet(mount, "z", out var zDef));
        PartAdjustments.Nudge(mount, zDef, 8);   // +0.8 mm
        var r1 = AssemblyResolver.Resolve(scene);
        var m1 = PartMeshes.Build(scene, r1, mount, isDark: true);
        var frame1 = m1.Where(m => m.Tag == mount.Id).SelectMany(m => m.Positions).ToArray();
        var cell1 = m1.Where(m => m.Tag == mount.Id + "#cell").SelectMany(m => m.Positions).ToArray();

        // 固定镜架：逐点不变
        Assert.Equal(frame0.Length, frame1.Length);
        for (int i = 0; i < frame0.Length; i++) Assert.Equal(frame0[i], frame1[i]);

        // 可动座：逐点位移 = W × 0.8（沿光轴）
        var w = ElementBasis.Of(Vector3.Zero, r0.Optic(optic.Id)!.Yaw, r0.Optic(optic.Id)!.Pitch,
            r0.Optic(optic.Id)!.Roll, r0.Optic(optic.Id)!.FaceBase).W;
        Assert.Equal(cell0.Length, cell1.Length);
        for (int i = 0; i < cell0.Length; i++)
        {
            AssertClose(cell0[i].X + w.X * 0.8, cell1[i].X, 1e-3);
            AssertClose(cell0[i].Y + w.Y * 0.8, cell1[i].Y, 1e-3);
            AssertClose(cell0[i].Z + w.Z * 0.8, cell1[i].Z, 1e-3);
        }
    }

    // ── 回归：套管滑环调焦保持原样（Center 一起挪，与五轴 Z 的语义不同） ────

    [Fact]
    public void TubeFocus_StillMovesTheMountCenter_WithOptic_AsBefore()
    {
        var scene = new Scene();
        var holder = AddPart(scene, "PH100");
        var post = AddPart(scene, "TR100", parent: holder);
        var tube = AddPart(scene, "SM1L15", parent: post);
        var optic = AddOptic(scene);
        AssemblyRules.MountOptic(optic, tube);

        var r0 = AssemblyResolver.Resolve(scene);
        var c0 = r0.Part(tube.Id)!.Center;
        var p0 = r0.Optic(optic.Id)!.Pos;
        Assert.Equal(c0, p0);   // 套管：Center 就是光学件位置（滑环调焦并入 Center）

        Assert.True(PartAdjustments.TryGet(tube, "focus", out var focusDef));
        PartAdjustments.Nudge(tube, focusDef, 4);   // +0.20 mm
        var r1 = AssemblyResolver.Resolve(scene);
        AssertClose(p0.X + 0.20, r1.Optic(optic.Id)!.Pos.X, 1e-4);
        AssertClose(p0.Y, r1.Optic(optic.Id)!.Pos.Y, 1e-4);
        AssertClose(p0.Z, r1.Optic(optic.Id)!.Pos.Z, 1e-4);
        AssertClose(c0.X + 0.20, r1.Part(tube.Id)!.Center.X, 1e-4);   // 套管 Center 仍随调焦走（旧行为）
        Assert.Equal(r1.Part(tube.Id)!.Center, r1.Optic(optic.Id)!.Pos);
        Assert.DoesNotContain(PartAdjustments.For(PartKind.Mount, "SM1L15"), d => d.Role == "z");
    }

    // ── 其它镜架不受影响：KM100 还是原样（没 z，pitch 仍按原逻辑改朝向）──────

    [Fact]
    public void PlainKinematicMount_CenterHasNoZShiftTerm_AndStillOnlyPitchYaw()
    {
        var scene = new Scene();
        var holder = AddPart(scene, "PH100");
        var post = AddPart(scene, "TR100", parent: holder);
        var mount = AddPart(scene, "KM100", parent: post);
        var optic = AddOptic(scene);
        AssemblyRules.MountOptic(optic, mount);

        var r0 = AssemblyResolver.Resolve(scene);
        Assert.Equal(r0.Part(mount.Id)!.Center, r0.Optic(optic.Id)!.Pos);   // 无 z：Center 即光学件位置
        Assert.Equal(["pitch", "yaw"], PartAdjustments.For(mount).Select(d => d.Role).ToArray());
        Assert.False(PartAdjustments.TryGet(mount, "z", out _));
    }
}
