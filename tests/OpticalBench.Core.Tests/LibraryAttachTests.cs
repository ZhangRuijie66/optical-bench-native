using System.Numerics;
using OpticalBench.Core.Assembly;
using OpticalBench.Core.Catalog;
using OpticalBench.Core.Model;

namespace OpticalBench.Core.Tests;

/// <summary>
/// 「从元件库拖出来、还没放进场景的新件」按落点找装配目标：
/// 用探针零件 / 探针光学件走同一套装配规则（接杆→接杆支架、镜架→接杆、光学件→镜架/空接杆……）。
/// </summary>
public class LibraryAttachTests
{
    private static Part AddPart(Scene scene, string key, float x = 0, float y = 0, Part? parent = null)
    {
        var part = PartLibrary.Create(key, scene);
        part.Pos = new Vector3(x, y, 0);
        if (parent is not null) part.ParentId = parent.Id;
        scene.AddPart(part);
        return part;
    }

    [Fact]
    public void DraggedPostProbe_FindsHolderUnderDropPoint()
    {
        var scene = new Scene();
        var holder = AddPart(scene, "PH100", 0, 0);
        var probe = PartLibrary.Create("TR100", new Scene());   // 探针：另一个（空的）场景里造，不进本场景
        var resolved = AssemblyResolver.Resolve(scene);

        Assert.Equal(holder.Id, AssemblyResolver.FindAttachTargetForPart(scene, resolved, probe, new Vector3(10, -8, 0)));
        Assert.Null(AssemblyResolver.FindAttachTargetForPart(scene, resolved, probe, new Vector3(300, 0, 0)));
    }

    [Fact]
    public void DraggedPostProbe_HolderAlreadyHasPost_NoTarget()
    {
        var scene = new Scene();
        var holder = AddPart(scene, "PH100", 0, 0);
        AddPart(scene, "TR100", 0, 0, holder);
        var probe = PartLibrary.Create("TR100", new Scene());
        var resolved = AssemblyResolver.Resolve(scene);

        Assert.Null(AssemblyResolver.FindAttachTargetForPart(scene, resolved, probe, new Vector3(0, 0, 0)));
    }

    [Fact]
    public void DraggedMountProbe_FindsPostCandidate()
    {
        var scene = new Scene();
        var holder = AddPart(scene, "PH100", 0, 0);
        var post = AddPart(scene, "TR100", 0, 0, holder);
        var probe = PartLibrary.Create("LMR1", new Scene());
        var resolved = AssemblyResolver.Resolve(scene);

        Assert.Equal(post.Id, AssemblyResolver.FindAttachTargetForPart(scene, resolved, probe, new Vector3(5, 5, 0)));
    }

    [Fact]
    public void DraggedLensProbe_FindsMountCandidate()
    {
        var scene = new Scene();
        var mount = AddPart(scene, "LMR1", 0, 0);
        var probe = ElementLibrary.Create("lens", new Scene());
        var resolved = AssemblyResolver.Resolve(scene);

        Assert.Equal(mount.Id, AssemblyResolver.FindMountTargetForOptic(scene, resolved, probe, new Vector3(5, 5, 0)));
        Assert.Null(AssemblyResolver.FindMountTargetForOptic(scene, resolved, probe, new Vector3(300, 300, 0)));
    }

    [Fact]
    public void DraggedLensProbe_NearBarePost_ReturnsPostForAutoMount()
    {
        var scene = new Scene();
        var holder = AddPart(scene, "PH100", 100, 0);
        var post = AddPart(scene, "TR100", 100, 0, holder);
        var probe = ElementLibrary.Create("lens", new Scene());
        var resolved = AssemblyResolver.Resolve(scene);

        Assert.Equal(post.Id, AutoMount.FindBarePostTarget(scene, resolved, probe, new Vector3(100, 0, 0)));
        Assert.Null(AutoMount.FindBarePostTarget(scene, resolved, probe, new Vector3(-400, 0, 0)));
    }

    [Fact]
    public void DraggedLaserProbe_FindsHousingMount()
    {
        var scene = new Scene();
        var holder = AddPart(scene, "PH100", 0, 0);
        var post = AddPart(scene, "TR100", 0, 0, holder);
        var housing = AddPart(scene, "HOUSING", 0, 0, post);
        var probe = ElementLibrary.Create("laser", new Scene());
        var resolved = AssemblyResolver.Resolve(scene);

        Assert.Equal(housing.Id, AssemblyResolver.FindMountTargetForOptic(scene, resolved, probe, new Vector3(0, 0, 0)));
    }

    [Fact]
    public void ProbeCreation_DoesNotConsumeSceneNumbering()
    {
        var scene = new Scene();
        _ = PartLibrary.Create("TR100", new Scene());        // 拖库时的探针（空场景里造）
        _ = ElementLibrary.Create("lens", new Scene());

        var part = PartLibrary.Create("TR100", scene);       // 真正放下的第一根接杆
        var el = ElementLibrary.Create("lens", scene);       // 真正放下的第一个薄透镜
        Assert.EndsWith(" 1", part.Name);
        Assert.EndsWith(" 1", el.Name);
    }
}
