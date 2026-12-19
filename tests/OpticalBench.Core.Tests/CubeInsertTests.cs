using System.Numerics;
using OpticalBench.Core.Assembly;
using OpticalBench.Core.Catalog;
using OpticalBench.Core.Model;

namespace OpticalBench.Core.Tests;

/// <summary>
/// 插片装配关系（round2）：DFM1T3 滤光片插片只能插进 C4W 30 mm 笼式立方体里——
/// 不能单独摆在桌面上、不能装到接杆、不能装到其它镜架上；一只立方体最多插一片。
/// 插进立方体后与立方体同轴同中心同朝向，且插片不参与追迹（追迹仍由立方体里的光学件决定）。
/// 现有镜架（mount → post）的装配行为不变。
/// </summary>
public class CubeInsertTests
{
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

    /// <summary>「接杆 → 立方体」的完整装配体：套筒 PH100 → 接杆 TR100 → 立方体 C4W。</summary>
    private static (Part Holder, Part Post, Part Cube) CubeOnPost(Scene scene, float x = 0, float y = 0)
    {
        var holder = AddPart(scene, "PH100", x, y);
        var post = AddPart(scene, "TR100");
        var cube = AddPart(scene, "C4W");
        Assert.True(AssemblyRules.CanAttach(scene, post, holder, out _));
        Assert.True(AssemblyRules.CanAttach(scene, cube, post, out _));
        AssemblyRules.Attach(post, holder);
        AssemblyRules.Attach(cube, post);
        return (holder, post, cube);
    }

    // ── 规则：只能插 C4W ─────────────────────────────────────────────────────

    [Fact]
    public void Insert_CanAttachToCube_AndAttachSetsParent()
    {
        var scene = new Scene();
        var (_, _, cube) = CubeOnPost(scene);
        var insert = AddPart(scene, "DFM1T3", 40, 40);

        Assert.True(AssemblyRules.CanAttach(scene, insert, cube, out var why), why);
        Assert.Null(why);

        AssemblyRules.Attach(insert, cube);
        Assert.Equal(cube.Id, insert.ParentId);
    }

    [Fact]
    public void Insert_CannotAttachToPost_OfTheCubeOrAnyOther()
    {
        var scene = new Scene();
        var (_, post, cube) = CubeOnPost(scene);
        var insert = AddPart(scene, "DFM1T3", 40, 40);

        // 接杆：以前 DFM1T3 被当成普通镜架会走到这里（AllowedParents(Mount) = [Post]），现在必须拒绝
        Assert.False(AssemblyRules.CanAttach(scene, insert, post, out var whyPost));
        Assert.Contains("插片", whyPost);
        Assert.Contains("C4W", whyPost);

        // 套筒、底座也一样不能
        var holder = scene.FindPart(post.ParentId!)!;
        Assert.False(AssemblyRules.CanAttach(scene, insert, holder, out _));
        var basePart = AddPart(scene, "BE1", -100, 0);
        Assert.False(AssemblyRules.CanAttach(scene, insert, basePart, out _));

        // 没被装上去（CanAttach 只是判定，场景不变）
        Assert.Null(insert.ParentId);
        _ = cube;
    }

    [Fact]
    public void Insert_CannotAttachToOtherMounts_OnlyTheCubeHost()
    {
        var scene = new Scene();
        foreach (var other in new[] { "LMR1", "KM100", "CP33", "KCB1", "PLATFORM", "PLATE", "HOUSING", "HCS010", "K5X1" })
        {
            var mount = AddPart(scene, other, 200, 0);
            var insert = AddPart(scene, "DFM1T3", 40, 40);
            Assert.False(AssemblyRules.CanAttach(scene, insert, mount, out var why), $"{other} 不应能接插片");
            Assert.Contains("C4W", why);
            _ = insert;
            _ = mount;
        }

        // 别的镜架也不能装到插片上（插片不是宿主）
        var scene2 = new Scene();
        var cube = AddPart(scene2, "C4W");
        var insert2 = AddPart(scene2, "DFM1T3");
        var lmr = AddPart(scene2, "LMR1");
        Assert.False(AssemblyRules.CanAttach(scene2, lmr, insert2, out _));
        var anotherInsert = AddPart(scene2, "DFM1T3");
        Assert.False(AssemblyRules.CanAttach(scene2, anotherInsert, insert2, out _));
        _ = cube;
    }

    [Fact]
    public void Insert_IsNotAllowedToStandAlone_AndAllowedParentsForIsModelSpecific()
    {
        var scene = new Scene();
        var insert = AddPart(scene, "DFM1T3");

        Assert.False(AssemblyRules.CanStandAlone(insert));
        Assert.True(AssemblyRules.IsInsertPart(insert));
        Assert.Equal([PartKind.Mount], AssemblyRules.AllowedParentsFor(insert));
        Assert.Equal([PartKind.Post], AssemblyRules.AllowedParents(PartKind.Mount));   // 种类级规则不动

        var lmr = AddPart(scene, "LMR1");
        Assert.True(AssemblyRules.CanStandAlone(lmr));
        Assert.False(AssemblyRules.IsInsertPart(lmr));
        Assert.Equal([PartKind.Post], AssemblyRules.AllowedParentsFor(lmr));

        var cube = AddPart(scene, "C4W");
        Assert.False(AssemblyRules.IsInsertPart(cube));
        Assert.True(AssemblyRules.IsInsertHost(cube));
        Assert.False(AssemblyRules.IsInsertHost(lmr));
    }

    [Fact]
    public void InsertHostReason_IsChineseAndNamesBothModels()
    {
        var scene = new Scene();
        var insert = AddPart(scene, "DFM1T3");
        string reason = AssemblyRules.InsertHostReason(insert);
        Assert.Contains("DFM1T3", reason);
        Assert.Contains("滤光片插片", reason);
        Assert.Contains("C4W", reason);
        Assert.Contains("立方体", reason);
    }

    [Fact]
    public void Cube_HoldsAtMostOneInsert()
    {
        var scene = new Scene();
        var (_, _, cube) = CubeOnPost(scene);
        var first = AddPart(scene, "DFM1T3", 0, 0);
        var second = AddPart(scene, "DFM1T3", 10, 10);

        Assert.True(AssemblyRules.CanAttach(scene, first, cube, out _));
        AssemblyRules.Attach(first, cube);

        Assert.False(AssemblyRules.CanAttach(scene, second, cube, out var why));
        Assert.Contains("已经插了", why);
        Assert.Contains("插片", why);
    }

    [Fact]
    public void CubeWithItsOwnOptic_CanStillTakeAnInsert()
    {
        // 立方体里的立方形态分束镜（立方体自己的光学件）与滤光片插片是两回事：可以并存。
        var scene = new Scene();
        var (_, _, cube) = CubeOnPost(scene);
        var bsCube = AddOptic(scene, "bscube");
        Assert.True(AssemblyRules.CanMountOptic(scene, cube, bsCube, out var why));
        AssemblyRules.MountOptic(bsCube, cube);

        var insert = AddPart(scene, "DFM1T3");
        Assert.True(AssemblyRules.CanAttach(scene, insert, cube, out var why2), why2);
    }

    [Fact]
    public void InsertInCube_CannotBeDetachedToBecomeLooseOnTheTable()
    {
        var scene = new Scene();
        var (_, _, cube) = CubeOnPost(scene);
        var insert = AddPart(scene, "DFM1T3");
        AssemblyRules.Attach(insert, cube);

        var resolved = AssemblyResolver.Resolve(scene);
        AssemblyResolver.DetachPart(scene, resolved, insert.Id);
        Assert.Equal(cube.Id, insert.ParentId);   // 插片不能单独摆在桌面上：拆不下来
    }

    // ── 位姿：同轴、同中心、同朝向 ───────────────────────────────────────────

    [Fact]
    public void InsertInCube_SharesCubeCenterAxisAndOrientation()
    {
        var scene = new Scene();
        var (_, post, cube) = CubeOnPost(scene, 30, -20);
        var insert = AddPart(scene, "DFM1T3", 999, 999);   // 桌面坐标无关紧要
        AssemblyRules.Attach(insert, cube);

        var resolved = AssemblyResolver.Resolve(scene);
        var cubeState = resolved.Part(cube.Id)!;
        var insertState = resolved.Part(insert.Id)!;

        Assert.Equal(cubeState.Center, insertState.Center);   // 同中心 = 立方体的光学中心
        Assert.Equal(cubeState.Axis, insertState.Axis);       // 同轴
        Assert.Equal(cubeState.Yaw, insertState.Yaw);
        Assert.Equal(cubeState.Pitch, insertState.Pitch);
        Assert.Equal(cubeState.Roll, insertState.Roll);
        Assert.Equal(cubeState.FaceBase, insertState.FaceBase);

        // 插片不在接杆上：不参与追迹判定
        Assert.False(insertState.OnPost);
        Assert.True(cubeState.OnPost);

        // 插片跟随立方体：立方体升高（接杆 slide）后，插片中心也跟着走
        double z0 = insertState.Center.Z;
        post.Params.Set("slide", post.GetDouble("slide") + 5d);
        var moved = AssemblyResolver.Resolve(scene);
        Assert.True(moved.Part(insert.Id)!.Center.Z > z0);
        Assert.Equal(moved.Part(cube.Id)!.Center, moved.Part(insert.Id)!.Center);
    }

    [Fact]
    public void InsertInCube_BottomTopSpanTheInsertModel_NotBelowTheCubeCenter()
    {
        var scene = new Scene();
        var (_, _, cube) = CubeOnPost(scene);
        var insert = AddPart(scene, "DFM1T3");
        AssemblyRules.Attach(insert, cube);

        var resolved = AssemblyResolver.Resolve(scene);
        var st = resolved.Part(insert.Id)!;
        var spec = MountSpecs.Get("DFM1T3");
        double minY = MountSpecs.BottomOffset(spec, null);            // 官方模型 MinY
        double maxY = OfficialModels.Get("DFM1T3")!.Bbox[4];           // 官方模型 MaxY

        Assert.Equal(st.Center.Z + minY, st.BottomZ, 4);
        Assert.Equal(st.Center.Z + maxY, st.TopZ, 4);
        Assert.True(st.BottomZ < st.Center.Z);
        Assert.True(st.TopZ > st.Center.Z);
        Assert.Equal(0d, st.Slide);
        Assert.Equal(0d, st.SlideMax);
    }

    [Fact]
    public void InsertInCube_TakesItsOrientationFromTheCube_EvenWhenCubeIsRotated()
    {
        var scene = new Scene();
        var (_, _, cube) = CubeOnPost(scene);
        cube.Params.Set("yaw", 25d);          // 没装光学件时立方体用零件自己的 yaw
        var insert = AddPart(scene, "DFM1T3");
        AssemblyRules.Attach(insert, cube);

        var resolved = AssemblyResolver.Resolve(scene);
        Assert.Equal(25d, resolved.Part(cube.Id)!.Yaw, 6);
        Assert.Equal(resolved.Part(cube.Id)!.Yaw, resolved.Part(insert.Id)!.Yaw, 6);
    }

    [Fact]
    public void InsertInCube_DoesNotEnterTraceScene_CubeOpticStillTraced()
    {
        var scene = new Scene();
        var (_, _, cube) = CubeOnPost(scene);

        var bsCube = AddOptic(scene, "bscube");
        Assert.True(AssemblyRules.CanMountOptic(scene, cube, bsCube, out var whyBs));
        AssemblyRules.MountOptic(bsCube, cube);

        var insert = AddPart(scene, "DFM1T3");
        var filter = AddOptic(scene, "filter");
        Assert.True(AssemblyRules.CanAttach(scene, insert, cube, out _));
        AssemblyRules.Attach(insert, cube);
        Assert.True(AssemblyRules.CanMountOptic(scene, insert, filter, out var whyFilter), whyFilter);
        AssemblyRules.MountOptic(filter, insert);

        var resolved = AssemblyResolver.Resolve(scene);

        // 立方体自己的光学件：照常 mounted + traced
        var bsState = resolved.Optic(bsCube.Id)!;
        Assert.True(bsState.Mounted);
        Assert.True(bsState.Traced);
        Assert.Contains(resolved.TraceScene.Elements, e => e.Id == bsCube.Id);

        // 插片里的滤光片：mounted 但不算追迹（插片 OnPost = false）——追迹仍只由立方体的光学件决定
        var filterState = resolved.Optic(filter.Id)!;
        Assert.True(filterState.Mounted);
        Assert.False(filterState.Traced);
        Assert.DoesNotContain(resolved.TraceScene.Elements, e => e.Id == filter.Id);

        // 滤光片的位姿 = 插片中心 = 立方体中心
        Assert.Equal(resolved.Part(cube.Id)!.Center, filterState.Pos);
    }

    // ── 从元件库拖出来 → 找装配目标 ─────────────────────────────────────────

    [Fact]
    public void DraggedInsertProbe_FindsTheCube_NotThePost()
    {
        var scene = new Scene();
        var (_, post, cube) = CubeOnPost(scene);
        var probe = PartLibrary.Create("DFM1T3", new Scene());   // 库里的探针：另一个空场景
        var resolved = AssemblyResolver.Resolve(scene);

        // 落到立方体上：找到 C4W
        Assert.Equal(cube.Id, AssemblyResolver.FindAttachTargetForPart(scene, resolved, probe, new Vector3(0, 0, 0)));

        // 只有接杆（没有立方体）的地方：找不到目标（不能装到接杆上）
        var scene2 = new Scene();
        var holder2 = AddPart(scene2, "PH100");
        var post2 = AddPart(scene2, "TR100");
        AssemblyRules.Attach(post2, holder2);
        var resolved2 = AssemblyResolver.Resolve(scene2);
        Assert.Null(AssemblyResolver.FindAttachTargetForPart(scene2, resolved2, probe, new Vector3(0, 0, 0)));
    }

    // ── 不回归：普通镜架照旧 mount → post ───────────────────────────────────

    [Fact]
    public void OrdinaryMounts_StillOnlyAttachToPosts_AndAllowedParentsUntouched()
    {
        var scene = new Scene();
        var (_, post, cube) = CubeOnPost(scene);

        Assert.Equal([PartKind.Base], AssemblyRules.AllowedParents(PartKind.Holder));
        Assert.Equal([PartKind.Holder], AssemblyRules.AllowedParents(PartKind.Post));
        Assert.Equal([PartKind.Post], AssemblyRules.AllowedParents(PartKind.Mount));
        Assert.Equal([PartKind.Holder, PartKind.Base], AssemblyRules.AllowedParents(PartKind.Clamp));
        Assert.Equal([PartKind.Clamp], AssemblyRules.AllowedParents(PartKind.Screw));
        Assert.Empty(AssemblyRules.AllowedParents(PartKind.Base));

        // 普通镜架：照旧可以装到接杆上（另一套空接杆）
        var sceneB = new Scene();
        var holderB = AddPart(sceneB, "PH100");
        var postB = AddPart(sceneB, "TR100");
        AssemblyRules.Attach(postB, holderB);
        var lmr = AddPart(scene, "LMR1");
        Assert.True(AssemblyRules.CanAttach(sceneB, lmr, postB, out _));
        // 但不能装到立方体上（镜架 → 镜架 只对插片开）
        Assert.False(AssemblyRules.CanAttach(scene, lmr, cube, out var whyLmr));
        Assert.Contains("不能装到", whyLmr);
        // 也不能装到另一个普通镜架上
        var km = AddPart(scene, "KM100");
        Assert.False(AssemblyRules.CanAttach(scene, lmr, km, out _));
        _ = post;
    }

    [Fact]
    public void AllNonInsertModels_KeepTheKindBasedAllowedParents()
    {
        // 除 DFM1T3 外，PartLibrary 里所有镜架：AllowedParentsFor 仍等于 AllowedParents(Mount) = [Post]。
        foreach (var entry in PartLibrary.All.Where(e => e.Kind == PartKind.Mount))
        {
            var probe = PartLibrary.Create(entry.Key, new Scene());
            if (entry.Key == "DFM1T3")
            {
                Assert.True(AssemblyRules.IsInsertPart(probe));
                Assert.Equal([PartKind.Mount], AssemblyRules.AllowedParentsFor(probe));
                continue;
            }
            Assert.False(AssemblyRules.IsInsertPart(probe), entry.Key);
            Assert.Equal([PartKind.Post], AssemblyRules.AllowedParentsFor(probe));
        }
    }

    [Fact]
    public void InsertInCube_PartListRoundTrip_StillResolvesAfterJsonSaveLoad()
    {
        var scene = new Scene();
        var (_, _, cube) = CubeOnPost(scene);
        var insert = AddPart(scene, "DFM1T3");
        AssemblyRules.Attach(insert, cube);

        string json = OpticalBench.Core.Serialization.SceneJson.Save(scene);
        var again = OpticalBench.Core.Serialization.SceneJson.Load(json);
        var reloadedInsert = again.FindPart(insert.Id)!;
        Assert.Equal(cube.Id, reloadedInsert.ParentId);

        var resolved = AssemblyResolver.Resolve(again);
        Assert.Equal(resolved.Part(cube.Id)!.Center, resolved.Part(insert.Id)!.Center);
    }
}
