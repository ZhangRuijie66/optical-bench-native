using System.Numerics;
using OpticalBench.Core.Assembly;
using OpticalBench.Core.Catalog;
using OpticalBench.Core.Model;

namespace OpticalBench.Core.Tests;

/// <summary>
/// 拖光学件到接杆上的两条路：落到已有镜架上（按轴线距离判定），或落到还没装镜架的空接杆上
/// （自动配默认镜架——激光 → 光源壳体托架——再装上）。
/// </summary>
public class AutoMountTests
{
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

    [Fact]
    public void HousingDropTarget_UsesAxis_NotEmissionCentre()
    {
        var scene = new Scene();
        var holder = AddPart(scene, "PH100");
        var post = AddPart(scene, "TR100", 0, 0, holder);
        var housing = AddPart(scene, "HOUSING", 0, 0, post);
        var laser = AddOptic(scene, "laser");
        var resolved = AssemblyResolver.Resolve(scene);

        var state = resolved.Part(housing.Id)!;
        Assert.True(Math.Abs(state.Center.X - state.Axis.X) > 40,
            $"光源壳体托架的发光中心应在轴线前方 40+ mm（实际 {state.Center.X - state.Axis.X:0.0}）");

        // 拖到接杆 / 壳体所在处（轴线上）→ 找得到
        Assert.Equal(housing.Id,
            AssemblyResolver.FindMountTargetForOptic(scene, resolved, laser.Id, new Vector3(state.Axis.X, state.Axis.Y, 0)));
        // 往 −X 偏 20 mm（离发光中心已 64 mm，超过旧阈值 45）→ 仍然找得到
        Assert.Equal(housing.Id,
            AssemblyResolver.FindMountTargetForOptic(scene, resolved, laser.Id, new Vector3(state.Axis.X - 20, state.Axis.Y, 0)));
        // 离得远（−X 偏 80 mm）→ 够不着
        Assert.Null(AssemblyResolver.FindMountTargetForOptic(scene, resolved, laser.Id,
            new Vector3(state.Axis.X - 80, state.Axis.Y, 0)));
    }

    [Fact]
    public void DropLaserOnBarePost_AutoCreatesHousingAndTraces()
    {
        var scene = new Scene();
        var holder = AddPart(scene, "PH100");
        var post = AddPart(scene, "TR100", 0, 0, holder);
        var laser = AddOptic(scene, "laser");

        var resolved = AssemblyResolver.Resolve(scene);
        var drop = new Vector3(resolved.Part(post.Id)!.Axis.X, resolved.Part(post.Id)!.Axis.Y, 0);
        Assert.Equal(post.Id, AutoMount.FindBarePostTarget(scene, resolved, laser.Id, drop));

        var mount = AutoMount.TryMountOnPost(scene, laser.Id, post.Id);
        Assert.NotNull(mount);
        Assert.Equal("HOUSING", mount!.ModelKey);
        Assert.Equal(post.Id, mount.ParentId);
        Assert.Equal(mount.Id, laser.MountPartId);

        var after = AssemblyResolver.Resolve(scene);
        Assert.True(after.Optic(laser.Id)!.Traced);
        Assert.Equal(laser.Id, Assert.Single(after.TraceScene.Elements).Id);
    }

    [Fact]
    public void DropLaser_WhenMountAlreadyOnPost_TargetsThatMount_NotThePost()
    {
        var scene = new Scene();
        var holder = AddPart(scene, "PH100");
        var post = AddPart(scene, "TR100", 0, 0, holder);
        var housing = AddPart(scene, "HOUSING", 0, 0, post);
        var laser = AddOptic(scene, "laser");

        var resolved = AssemblyResolver.Resolve(scene);
        var state = resolved.Part(housing.Id)!;
        var drop = new Vector3(state.Axis.X, state.Axis.Y, 0);

        Assert.Equal(housing.Id, AssemblyResolver.FindMountTargetForOptic(scene, resolved, laser.Id, drop));
        Assert.Null(AutoMount.FindBarePostTarget(scene, resolved, laser.Id, drop));   // 已有镜架的接杆不是空接杆
    }

    [Fact]
    public void AutoMount_RefusesPostThatAlreadyHasAMount()
    {
        var scene = new Scene();
        var holder = AddPart(scene, "PH100");
        var post = AddPart(scene, "TR100", 0, 0, holder);
        var housing = AddPart(scene, "HOUSING", 0, 0, post);
        var laser = AddOptic(scene, "laser");

        Assert.Null(AutoMount.TryMountOnPost(scene, laser.Id, post.Id));
        Assert.Null(laser.MountPartId);
        Assert.Single(scene.ChildrenOf(post.Id));   // 没有多建一个镜架
    }

    [Fact]
    public void EveryLibraryOptic_HasDefaultMountThatAcceptsIt()
    {
        foreach (var entry in ElementLibrary.All)
        {
            var scene = new Scene();
            var el = ElementLibrary.Create(entry.Key, scene);
            string? key = AutoMount.DefaultMountKeyFor(el);
            Assert.NotNull(key);
            Assert.True(MountSpecs.TryGet(key!, out var spec));
            Assert.True(MountSpecs.Accepts(spec, el), $"{entry.Key} 的默认镜架 {key} 装不下它");
        }
    }

    [Fact]
    public void LaserOnBarePost_IsCoaxialSnapped_WhenOtherOpticExists()
    {
        // 已有一条装好透镜的装配体在共同光轴高度上；激光拖到空接杆上自动配镜架后，要对齐到同一光轴。
        var scene = new Scene();
        var h1 = AddPart(scene, "PH100", -100, 0);
        var p1 = AddPart(scene, "TR100", -100, 0, h1);
        p1.Params.Set("slide", 30d);   // 旧装配调到中间高度，双方都够得到
        var m1 = AddPart(scene, "LMR1", -100, 0, p1);
        var lens = AddOptic(scene, "lens");
        AssemblyRules.MountOptic(lens, m1);

        var h2 = AddPart(scene, "PH100", 100, 0);
        var p2 = AddPart(scene, "TR100", 100, 0, h2);
        var laser = AddOptic(scene, "laser");

        var before = AssemblyResolver.Resolve(scene);
        double axisZ = before.Optic(lens.Id)!.Pos.Z;

        var housing = AutoMount.TryMountOnPost(scene, laser.Id, p2.Id);
        Assert.NotNull(housing);

        var after = AssemblyResolver.Resolve(scene);
        var laserState = after.Optic(laser.Id)!;
        Assert.True(laserState.Traced, $"激光应已追迹；pos={laserState.Pos} lensZ={axisZ}");
        var range = AssemblyResolver.OpticHeightRange(scene, after, laser.Id);
        Assert.True(range is not null, "应有可调高度范围");
        Assert.True(axisZ >= range!.Value.Min - 1e-6 && axisZ <= range.Value.Max + 1e-6,
            $"透镜高度 {axisZ:0.00} 不在激光可调范围 [{range.Value.Min:0.00}, {range.Value.Max:0.00}] 内（激光当前 Z={laserState.Pos.Z:0.00}）");
        Assert.True(CoaxialAxis.SnapToCommonAxis(scene, after, laser.Id));
        var snapped = AssemblyResolver.Resolve(scene);
        Assert.True(Math.Abs(snapped.Optic(laser.Id)!.Pos.Z - axisZ) <= 0.05,
            $"激光高度 {snapped.Optic(laser.Id)!.Pos.Z:0.00} 应贴到共同光轴 {axisZ:0.00}");
    }
}
