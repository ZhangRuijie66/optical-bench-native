using System.Numerics;
using OpticalBench.Core.Assembly;
using OpticalBench.Core.Catalog;
using OpticalBench.Core.Geometry;
using OpticalBench.Core.Model;

namespace OpticalBench.Core.Tests;

/// <summary>
/// 五轴调整架（K5X1 / KC5X1）的 X / Y 平移：模型拆成「固定镜架 + 可动座（cell）」两份网格之后，
/// <strong>可动座随 X / Y / Z 平移</strong>（模型空间偏移 → 用 ElementBasis 变换到世界），光学件跟着可动座走，
/// 固定镜架（镜架 Center）不动。同时回归：量程钳制 ±1.0、X/Y/Z 互不影响、pitch / yaw 不受影响、非五轴镜架不受影响。
/// </summary>
public class FiveAxisXYTests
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

    /// <summary>按 Tag 取网格顶点：固定镜架 = 不带角色后缀的那条；可动座 = "#cell" 那条。</summary>
    private static (Vector3[] Frame, Vector3[] Cell) Split(Scene scene, ResolvedScene resolved, Part mount)
    {
        var meshes = PartMeshes.Build(scene, resolved, mount, isDark: true);
        var frame = meshes.Where(m => m.Tag == mount.Id).SelectMany(m => m.Positions).ToArray();
        var cell = meshes.Where(m => m.Tag == mount.Id + "#cell").SelectMany(m => m.Positions).ToArray();
        return (frame, cell);
    }

    // ── 调节量定义：X / Y 角色、标签、量程 ±1.0、步长 0.1、单位 mm ───────────────

    [Theory]
    [InlineData("K5X1")]
    [InlineData("KC5X1")]
    public void FiveAxisMounts_ExposeXAndYAdjustments_WithRangeAndStep(string mountKey)
    {
        var defs = PartAdjustments.For(PartKind.Mount, mountKey);
        var x = Assert.Single(defs, d => d.Role == "x");
        Assert.Equal("X 平移", x.Label);
        Assert.Equal(-1.0, x.Min, 6);
        Assert.Equal(1.0, x.Max, 6);
        Assert.Equal(0.1, x.Step, 6);
        Assert.Equal("mm", x.Unit);
        Assert.Equal(AdjustmentKind.Continuous, x.Kind);
        Assert.Equal(0d, x.Default);

        var y = Assert.Single(defs, d => d.Role == "y");
        Assert.Equal("Y 平移", y.Label);
        Assert.Equal(-1.0, y.Min, 6);
        Assert.Equal(1.0, y.Max, 6);
        Assert.Equal(0.1, y.Step, 6);
        Assert.Equal("mm", y.Unit);
        Assert.Equal(AdjustmentKind.Continuous, y.Kind);
        Assert.Equal(0d, y.Default);

        // 五个调节量：pitch / yaw / x / y / z
        Assert.Equal(5, defs.Count);
        Assert.Equal(["pitch", "yaw", "x", "y", "z"], defs.Select(d => d.Role).ToArray());

        // 参数键：x / y / z 三个平移量互不相同
        Assert.NotEqual(x.ParamKey, y.ParamKey);
        Assert.NotEqual(x.ParamKey, defs.Single(d => d.Role == "z").ParamKey);
        Assert.NotEqual(y.ParamKey, defs.Single(d => d.Role == "z").ParamKey);
    }

    // ── 核心：X 平移 → 可动座网格位移、固定镜架逐点不变、光学件跟着可动座走 ──────

    [Theory]
    [InlineData("K5X1")]
    [InlineData("KC5X1")]
    public void XAdjust_MovesTheCellMesh_NotTheFrame_AndTheOpticFollows(string mountKey)
    {
        var (scene, mount, optic) = FiveAxisRig(mountKey);
        var r0 = AssemblyResolver.Resolve(scene);
        var (frame0, cell0) = Split(scene, r0, mount);
        var center0 = r0.Part(mount.Id)!.Center;
        var opticPos0 = r0.Optic(optic.Id)!.Pos;

        Assert.True(PartAdjustments.TryGet(mount, "x", out var xDef));
        Assert.Equal(1.0, PartAdjustments.Set(mount, xDef, 1.0), 9);   // X = +1.0 mm
        var r1 = AssemblyResolver.Resolve(scene);
        var (frame1, cell1) = Split(scene, r1, mount);

        // 固定镜架：逐点不变（镜架 Center 也不动）
        Assert.Equal(frame0.Length, frame1.Length);
        for (int i = 0; i < frame0.Length; i++) Assert.Equal(frame0[i], frame1[i]);
        Assert.Equal(center0, r1.Part(mount.Id)!.Center);

        // 可动座：逐点位移 = U × 1.0（模型 X = 元件局部 U 轴）
        var u = ElementBasis.Of(Vector3.Zero, r0.Optic(optic.Id)!.Yaw, r0.Optic(optic.Id)!.Pitch,
            r0.Optic(optic.Id)!.Roll, r0.Optic(optic.Id)!.FaceBase).U;
        Assert.Equal(cell0.Length, cell1.Length);
        for (int i = 0; i < cell0.Length; i++)
        {
            AssertClose(cell0[i].X + u.X * 1.0, cell1[i].X, 1e-3);
            AssertClose(cell0[i].Y + u.Y * 1.0, cell1[i].Y, 1e-3);
            AssertClose(cell0[i].Z + u.Z * 1.0, cell1[i].Z, 1e-3);
        }

        // 光学件跟着可动座走：位移 = U × 1.0
        var opticPos1 = r1.Optic(optic.Id)!.Pos;
        AssertClose(opticPos0.X + u.X * 1.0, opticPos1.X, 1e-3);
        AssertClose(opticPos0.Y + u.Y * 1.0, opticPos1.Y, 1e-3);
        AssertClose(opticPos0.Z + u.Z * 1.0, opticPos1.Z, 1e-3);
    }

    [Theory]
    [InlineData("K5X1")]
    [InlineData("KC5X1")]
    public void YAdjust_MovesTheCellMesh_NotTheFrame_AndTheOpticFollows(string mountKey)
    {
        var (scene, mount, optic) = FiveAxisRig(mountKey);
        var r0 = AssemblyResolver.Resolve(scene);
        var (frame0, cell0) = Split(scene, r0, mount);
        var opticPos0 = r0.Optic(optic.Id)!.Pos;

        Assert.True(PartAdjustments.TryGet(mount, "y", out var yDef));
        Assert.Equal(1.0, PartAdjustments.Set(mount, yDef, 1.0), 9);   // Y = +1.0 mm
        var r1 = AssemblyResolver.Resolve(scene);
        var (frame1, cell1) = Split(scene, r1, mount);

        Assert.Equal(frame0.Length, frame1.Length);
        for (int i = 0; i < frame0.Length; i++) Assert.Equal(frame0[i], frame1[i]);

        var v = ElementBasis.Of(Vector3.Zero, r0.Optic(optic.Id)!.Yaw, r0.Optic(optic.Id)!.Pitch,
            r0.Optic(optic.Id)!.Roll, r0.Optic(optic.Id)!.FaceBase).V;
        Assert.Equal(cell0.Length, cell1.Length);
        for (int i = 0; i < cell0.Length; i++)
        {
            AssertClose(cell0[i].X + v.X * 1.0, cell1[i].X, 1e-3);
            AssertClose(cell0[i].Y + v.Y * 1.0, cell1[i].Y, 1e-3);
            AssertClose(cell0[i].Z + v.Z * 1.0, cell1[i].Z, 1e-3);
        }

        var opticPos1 = r1.Optic(optic.Id)!.Pos;
        AssertClose(opticPos0.X + v.X * 1.0, opticPos1.X, 1e-3);
        AssertClose(opticPos0.Y + v.Y * 1.0, opticPos1.Y, 1e-3);
        AssertClose(opticPos0.Z + v.Z * 1.0, opticPos1.Z, 1e-3);
    }

    // ── 量程钳制 ±1.0 ───────────────────────────────────────────────────────

    [Theory]
    [InlineData("K5X1")]
    [InlineData("KC5X1")]
    public void XAndY_ClampAtPlusMinusOneMillimetre(string mountKey)
    {
        var (scene, mount, _) = FiveAxisRig(mountKey);
        Assert.True(PartAdjustments.TryGet(mount, "x", out var xDef));
        Assert.True(PartAdjustments.TryGet(mount, "y", out var yDef));

        for (int i = 0; i < 200; i++) PartAdjustments.Nudge(mount, xDef, 1);
        AssertClose(1.0, PartAdjustments.Value(mount, xDef), 1e-9);
        for (int i = 0; i < 400; i++) PartAdjustments.Nudge(mount, xDef, -1);
        AssertClose(-1.0, PartAdjustments.Value(mount, xDef), 1e-9);

        for (int i = 0; i < 200; i++) PartAdjustments.Nudge(mount, yDef, 1);
        AssertClose(1.0, PartAdjustments.Value(mount, yDef), 1e-9);
        for (int i = 0; i < 400; i++) PartAdjustments.Nudge(mount, yDef, -1);
        AssertClose(-1.0, PartAdjustments.Value(mount, yDef), 1e-9);

        // 直接 Set 超范围也被钳制
        AssertClose(1.0, PartAdjustments.Set(mount, xDef, 5.0), 1e-9);
        AssertClose(-1.0, PartAdjustments.Set(mount, yDef, -5.0), 1e-9);

        PartAdjustments.Reset(mount, xDef);
        PartAdjustments.Reset(mount, yDef);
        AssertClose(0d, PartAdjustments.Value(mount, xDef), 1e-12);
        AssertClose(0d, PartAdjustments.Value(mount, yDef), 1e-12);
    }

    // ── X / Y / Z 互不影响 ──────────────────────────────────────────────────

    [Theory]
    [InlineData("K5X1")]
    [InlineData("KC5X1")]
    public void X_Y_Z_DoNotInterfereWithEachOther(string mountKey)
    {
        var (scene, mount, optic) = FiveAxisRig(mountKey);
        Assert.True(PartAdjustments.TryGet(mount, "x", out var xDef));
        Assert.True(PartAdjustments.TryGet(mount, "y", out var yDef));
        Assert.True(PartAdjustments.TryGet(mount, "z", out var zDef));
        var r0 = AssemblyResolver.Resolve(scene);
        var p0 = r0.Optic(optic.Id)!.Pos;
        var b0 = ElementBasis.Of(Vector3.Zero, r0.Optic(optic.Id)!.Yaw, r0.Optic(optic.Id)!.Pitch,
            r0.Optic(optic.Id)!.Roll, r0.Optic(optic.Id)!.FaceBase);

        // 只拧 X：y / z 的值不动
        PartAdjustments.Set(mount, xDef, 0.5);
        AssertClose(0.5, PartAdjustments.Value(mount, xDef), 1e-9);
        AssertClose(0d, PartAdjustments.Value(mount, yDef), 1e-12);
        AssertClose(0d, PartAdjustments.Value(mount, zDef), 1e-12);
        var p1 = AssemblyResolver.Resolve(scene).Optic(optic.Id)!.Pos;
        AssertClose(p0.X + b0.U.X * 0.5, p1.X, 1e-3);
        AssertClose(p0.Y + b0.U.Y * 0.5, p1.Y, 1e-3);
        AssertClose(p0.Z + b0.U.Z * 0.5, p1.Z, 1e-3);

        // 只拧 Y（在 X=0.5 基础上）再加 V × 0.4 —— 与 X 分量互不干扰
        PartAdjustments.Set(mount, yDef, 0.4);
        var p2 = AssemblyResolver.Resolve(scene).Optic(optic.Id)!.Pos;
        AssertClose(p0.X + b0.U.X * 0.5 + b0.V.X * 0.4, p2.X, 1e-3);
        AssertClose(p0.Y + b0.U.Y * 0.5 + b0.V.Y * 0.4, p2.Y, 1e-3);
        AssertClose(p0.Z + b0.U.Z * 0.5 + b0.V.Z * 0.4, p2.Z, 1e-3);
        AssertClose(0.5, PartAdjustments.Value(mount, xDef), 1e-9);
        AssertClose(0d, PartAdjustments.Value(mount, zDef), 1e-12);

        // 再拧 Z：只在 W 方向叠加
        PartAdjustments.Set(mount, zDef, 0.2);
        var p3 = AssemblyResolver.Resolve(scene).Optic(optic.Id)!.Pos;
        AssertClose(p0.X + b0.U.X * 0.5 + b0.V.X * 0.4 + b0.W.X * 0.2, p3.X, 1e-3);
        AssertClose(p0.Y + b0.U.Y * 0.5 + b0.V.Y * 0.4 + b0.W.Y * 0.2, p3.Y, 1e-3);
        AssertClose(p0.Z + b0.U.Z * 0.5 + b0.V.Z * 0.4 + b0.W.Z * 0.2, p3.Z, 1e-3);

        // 三者的值各自还在
        AssertClose(0.5, PartAdjustments.Value(mount, xDef), 1e-9);
        AssertClose(0.4, PartAdjustments.Value(mount, yDef), 1e-9);
        AssertClose(0.2, PartAdjustments.Value(mount, zDef), 1e-9);
    }

    // ── pitch / yaw 不受影响：不给姿态加项，X/Y 也不改朝向 ────────────────────

    [Theory]
    [InlineData("K5X1")]
    [InlineData("KC5X1")]
    public void XYAdjust_DoesNotChangePitchYawRoll(string mountKey)
    {
        var (scene, mount, optic) = FiveAxisRig(mountKey);
        var o0 = AssemblyResolver.Resolve(scene).Optic(optic.Id)!;

        Assert.True(PartAdjustments.TryGet(mount, "x", out var xDef));
        Assert.True(PartAdjustments.TryGet(mount, "y", out var yDef));
        PartAdjustments.Set(mount, xDef, 1.0);
        PartAdjustments.Set(mount, yDef, 1.0);

        var o1 = AssemblyResolver.Resolve(scene).Optic(optic.Id)!;
        AssertClose(o0.Yaw, o1.Yaw, 1e-9);
        AssertClose(o0.Pitch, o1.Pitch, 1e-9);
        AssertClose(o0.Roll, o1.Roll, 1e-9);
        Assert.Equal(o0.FaceBase, o1.FaceBase);

        // pitch / yaw 的调节量原样（同 KM100）
        var km = PartAdjustments.For(PartKind.Mount, "KM100");
        var k = PartAdjustments.For(PartKind.Mount, mountKey);
        foreach (var role in new[] { "pitch", "yaw" })
            Assert.Equal(km.Single(d => d.Role == role), k.Single(d => d.Role == role));
    }

    [Fact]
    public void XYAdjust_WithYaw90_MovesAlongTheRotatedModelAxes()
    {
        // 世界位移 = 模型空间偏移用镜架的 ElementBasis 变换——yaw 90° 后模型 X 不再指世界 +X，而是指 U 轴所指的方向。
        var scene = new Scene();
        var holder = AddPart(scene, "PH100");
        var post = AddPart(scene, "TR100", parent: holder);
        var mount = AddPart(scene, "K5X1", parent: post);
        var optic = AddOptic(scene);
        Assert.True(AssemblyRules.CanMountOptic(scene, mount, optic, out _));
        AssemblyRules.MountOptic(optic, mount);
        optic.Yaw = 90;

        var r0 = AssemblyResolver.Resolve(scene);
        var p0 = r0.Optic(optic.Id)!.Pos;
        var b = ElementBasis.Of(Vector3.Zero, r0.Optic(optic.Id)!.Yaw, r0.Optic(optic.Id)!.Pitch,
            r0.Optic(optic.Id)!.Roll, r0.Optic(optic.Id)!.FaceBase);
        Assert.True(PartAdjustments.TryGet(mount, "x", out var xDef));
        PartAdjustments.Set(mount, xDef, 1.0);
        var p1 = AssemblyResolver.Resolve(scene).Optic(optic.Id)!.Pos;

        // 世界位移 = 模型 X（= 镜架的 U 轴）在 yaw=90 下所指的方向（不是名义 +X）。
        AssertClose(p0.X + b.U.X * 1.0, p1.X, 1e-3);
        AssertClose(p0.Y + b.U.Y * 1.0, p1.Y, 1e-3);
        AssertClose(p0.Z + b.U.Z * 1.0, p1.Z, 1e-3);
        Assert.True(Math.Abs(b.U.X - 1.0) > 1e-3, "yaw=90 后 U 不再指世界 +X（能区分是否用 U 变换而不是名义 +X）");
    }

    // ── 非五轴镜架不受影响：没有 x / y 调节量，网格不含 #cell，调不了 ────────────

    [Theory]
    [InlineData("KM100")]
    [InlineData("KM200")]
    [InlineData("KCB1")]
    [InlineData("LMR1")]
    [InlineData("SM1L15")]
    [InlineData("DFM1T3")]
    [InlineData("HCS010")]
    public void OtherMounts_GainNoXOrYAdjustment(string mountKey)
    {
        Assert.False(MountSpecs.IsFiveAxis(MountSpecs.Get(mountKey)));
        var defs = PartAdjustments.For(PartKind.Mount, mountKey);
        Assert.DoesNotContain(defs, d => d.Role == "x");
        Assert.DoesNotContain(defs, d => d.Role == "y");
    }

    [Fact]
    public void NonFiveAxisMount_HasNoCellMesh()
    {
        // 普通 km 镜架（KM100）照旧：一条官方模型本体（无 #cell）。
        var scene = new Scene();
        var mount = AddPart(scene, "KM100");
        var resolved = AssemblyResolver.Resolve(scene);
        var meshes = PartMeshes.Build(scene, resolved, mount, isDark: true);
        Assert.DoesNotContain(meshes, m => m.Tag == mount.Id + "#cell");
        Assert.Single(meshes, m => m.Tag == mount.Id);
        // 没有可动座：FiveAxisOffset 恒为 0
        Assert.Equal(Vector3.Zero, PartAdjustments.FiveAxisOffset(mount));
    }

    [Fact]
    public void FiveAxisOffset_IsSharedModelSpaceValue_ForResolverAndGeometry()
    {
        var (scene, mount, optic) = FiveAxisRig("K5X1");
        var r0 = AssemblyResolver.Resolve(scene);   // 基线：复位为 0 时的位姿
        var (_, cell0) = Split(scene, r0, mount);
        var p0 = r0.Optic(optic.Id)!.Pos;

        Assert.True(PartAdjustments.TryGet(mount, "x", out var xDef));
        Assert.True(PartAdjustments.TryGet(mount, "y", out var yDef));
        Assert.True(PartAdjustments.TryGet(mount, "z", out var zDef));
        PartAdjustments.Set(mount, xDef, 0.3);
        PartAdjustments.Set(mount, yDef, -0.2);
        PartAdjustments.Set(mount, zDef, 0.5);

        var offset = PartAdjustments.FiveAxisOffset(mount);
        AssertClose(0.3, offset.X, 1e-6);
        AssertClose(-0.2, offset.Y, 1e-6);
        AssertClose(0.5, offset.Z, 1e-6);

        // 可动座网格的位移 = 同一个 offset（先模型空间平移再烘焙 → 等价于世界位移 = U·x + V·y + W·z）
        var b = ElementBasis.Of(Vector3.Zero, r0.Optic(optic.Id)!.Yaw, r0.Optic(optic.Id)!.Pitch,
            r0.Optic(optic.Id)!.Roll, r0.Optic(optic.Id)!.FaceBase);
        var expected = b.U * offset.X + b.V * offset.Y + b.W * offset.Z;
        var r1 = AssemblyResolver.Resolve(scene);
        var cell1 = PartMeshes.Build(scene, r1, mount, isDark: true)
            .Where(m => m.Tag == mount.Id + "#cell").SelectMany(m => m.Positions).ToArray();
        Assert.Equal(cell0.Length, cell1.Length);
        for (int i = 0; i < cell0.Length; i++)
        {
            AssertClose(expected.X, cell1[i].X - cell0[i].X, 1e-3);
            AssertClose(expected.Y, cell1[i].Y - cell0[i].Y, 1e-3);
            AssertClose(expected.Z, cell1[i].Z - cell0[i].Z, 1e-3);
        }

        // 光学件位移也等于同一个 expected
        var p1 = r1.Optic(optic.Id)!.Pos;
        AssertClose(expected.X, p1.X - p0.X, 1e-3);
        AssertClose(expected.Y, p1.Y - p0.Y, 1e-3);
        AssertClose(expected.Z, p1.Z - p0.Z, 1e-3);
    }

    [Fact]
    public void XYAdjust_LooseMountOnTable_MovesOpticAndCell_ButNotTheFrame()
    {
        // LoosePart 路径：单独摆在桌面上的五轴架（无接杆）也要覆盖。
        var scene = new Scene();
        var mount = AddPart(scene, "KC5X1", 30, 40);
        var optic = AddOptic(scene);
        AssemblyRules.MountOptic(optic, mount);

        var r0 = AssemblyResolver.Resolve(scene);
        var (frame0, cell0) = Split(scene, r0, mount);
        var pos0 = r0.Optic(optic.Id)!.Pos;
        var center0 = r0.Part(mount.Id)!.Center;
        var b = ElementBasis.Of(Vector3.Zero, r0.Optic(optic.Id)!.Yaw, r0.Optic(optic.Id)!.Pitch,
            r0.Optic(optic.Id)!.Roll, r0.Optic(optic.Id)!.FaceBase);

        Assert.True(PartAdjustments.TryGet(mount, "x", out var xDef));
        Assert.True(PartAdjustments.TryGet(mount, "y", out var yDef));
        PartAdjustments.Set(mount, xDef, 1.0);
        PartAdjustments.Set(mount, yDef, 1.0);
        var r1 = AssemblyResolver.Resolve(scene);
        var (frame1, cell1) = Split(scene, r1, mount);

        Assert.Equal(center0, r1.Part(mount.Id)!.Center);
        for (int i = 0; i < frame0.Length; i++) Assert.Equal(frame0[i], frame1[i]);

        var expected = b.U + b.V;   // (x=1, y=1, z=0) 的世界位移
        for (int i = 0; i < cell0.Length; i++)
        {
            AssertClose(expected.X, cell1[i].X - cell0[i].X, 1e-3);
            AssertClose(expected.Y, cell1[i].Y - cell0[i].Y, 1e-3);
            AssertClose(expected.Z, cell1[i].Z - cell0[i].Z, 1e-3);
        }
        var p1 = r1.Optic(optic.Id)!.Pos;
        AssertClose(expected.X, p1.X - pos0.X, 1e-3);
        AssertClose(expected.Y, p1.Y - pos0.Y, 1e-3);
        AssertClose(expected.Z, p1.Z - pos0.Z, 1e-3);
    }

    [Fact]
    public void FiveAxisMounts_CellModelKey_IsRegisteredOnSpec()
    {
        foreach (var (key, cell) in new[] { ("K5X1", "K5X1-CELL"), ("KC5X1", "KC5X1-CELL") })
        {
            var spec = MountSpecs.Get(key);
            Assert.Equal(cell, spec.CellModelKey);
            Assert.True(OfficialModels.Has(cell), $"{cell} 在模型包里");
            Assert.True(OfficialModels.Has(spec.ModelKey!), $"{key} 固定镜架在模型包里");
        }

        // 其它镜架没有可动座
        foreach (var spec in MountSpecs.All)
            if (!MountSpecs.IsFiveAxis(spec))
                Assert.Null(spec.CellModelKey);
    }
}
