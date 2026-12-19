using System.Numerics;
using OpticalBench.Core.Assembly;
using OpticalBench.Core.Catalog;
using OpticalBench.Core.Model;

namespace OpticalBench.Core.Tests;

/// <summary>
/// 插片的删除口径（round2）：插片不能单独存在，所以宿主立方体被删时插片一并删掉；
/// 插片里的滤光片按「删镜架不删光学件」的既有口径留在场景里（已取下、保留世界位置）。
/// </summary>
public class CubeInsertRemovalTests
{
    private static Part AddPart(Scene scene, string key, float x = 0, float y = 0)
    {
        var part = PartLibrary.Create(key, scene);
        part.Pos = new Vector3(x, y, 0);
        scene.AddPart(part);
        return part;
    }

    /// <summary>套筒 PH100 → 接杆 TR100 → 立方体 C4W → 插片 DFM1T3 → 滤光片。</summary>
    private static (Part Cube, Part Insert, OpticalElement Filter) CubeWithInsert(Scene scene)
    {
        var holder = AddPart(scene, "PH100");
        var post = AddPart(scene, "TR100");
        var cube = AddPart(scene, "C4W");
        AssemblyRules.Attach(post, holder);
        AssemblyRules.Attach(cube, post);

        var insert = AddPart(scene, "DFM1T3", 40, 40);
        Assert.True(AssemblyRules.CanAttach(scene, insert, cube, out var why), why);
        AssemblyRules.Attach(insert, cube);

        var filter = ElementLibrary.Create("filter", scene);
        scene.Add(filter);
        Assert.True(AssemblyRules.CanMountOptic(scene, insert, filter, out var whyMount), whyMount);
        AssemblyRules.MountOptic(filter, insert);

        return (cube, insert, filter);
    }

    [Fact]
    public void RemovingCube_AlsoRemovesInsert_AndKeepsFilterInScene()
    {
        var scene = new Scene();
        var (cube, insert, filter) = CubeWithInsert(scene);
        var resolved = AssemblyResolver.Resolve(scene);
        var before = resolved.Optic(filter.Id);
        Assert.NotNull(before);

        Assert.True(AssemblyResolver.RemovePart(scene, resolved, cube.Id));

        // 立方体与插片都没了
        Assert.Null(scene.FindPart(cube.Id));
        Assert.Null(scene.FindPart(insert.Id));

        // 滤光片留在场景里、已从插片取下、世界位置不变
        var kept = scene.FindById(filter.Id);
        Assert.NotNull(kept);
        Assert.Null(kept!.MountPartId);
        Assert.Equal(before!.Pos.X, kept.Pos.X, 3);
        Assert.Equal(before.Pos.Y, kept.Pos.Y, 3);
        Assert.Equal(before.Pos.Z, kept.Pos.Z, 3);

        // 删完之后的场景仍能正常解析：插片没了，滤光片还在但已取下
        var after = AssemblyResolver.Resolve(scene);
        Assert.Null(after.Part(insert.Id));
        var afterOptic = after.Optic(filter.Id);
        Assert.NotNull(afterOptic);
        Assert.False(afterOptic!.Mounted);
    }

    [Fact]
    public void RemovingInsertAlone_KeepsFilterInScene()
    {
        var scene = new Scene();
        var (_, insert, filter) = CubeWithInsert(scene);
        var resolved = AssemblyResolver.Resolve(scene);

        Assert.True(AssemblyResolver.RemovePart(scene, resolved, insert.Id));

        Assert.Null(scene.FindPart(insert.Id));
        var kept = scene.FindById(filter.Id);
        Assert.NotNull(kept);
        Assert.Null(kept!.MountPartId);
    }

    [Fact]
    public void RemovingPost_LeavesCubeAndInsertLooseButValid()
    {
        // 对照：删接杆不会级联删镜架（既有口径：子零件脱离成根零件），立方体与插片仍保持父子关系。
        var scene = new Scene();
        var holder = AddPart(scene, "PH100");
        var post = AddPart(scene, "TR100");
        var cube = AddPart(scene, "C4W");
        AssemblyRules.Attach(post, holder);
        AssemblyRules.Attach(cube, post);
        var insert = AddPart(scene, "DFM1T3", 40, 40);
        AssemblyRules.Attach(insert, cube);
        var resolved = AssemblyResolver.Resolve(scene);

        Assert.True(AssemblyResolver.RemovePart(scene, resolved, post.Id));

        Assert.NotNull(scene.FindPart(cube.Id));
        Assert.NotNull(scene.FindPart(insert.Id));
        Assert.Equal(cube.Id, scene.FindPart(insert.Id)!.ParentId);
    }
}
