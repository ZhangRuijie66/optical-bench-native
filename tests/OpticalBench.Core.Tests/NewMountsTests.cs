using System.Numerics;
using OpticalBench.Core.Assembly;
using OpticalBench.Core.Catalog;
using OpticalBench.Core.Geometry;
using OpticalBench.Core.Model;

namespace OpticalBench.Core.Tests;

/// <summary>
/// 新增的 4 个官方模型镜架（K5X1 / KC5X1 / DFM1T3 / HCS010）的接线回归：
/// 规格、接杆孔沿光轴的 LugOffset、最低点 BottomOffset、只画官方模型（无程序化环）。
/// </summary>
public class NewMountsTests
{
    private static Part AddPart(Scene scene, string key, float x = 0, float y = 0)
    {
        var part = PartLibrary.Create(key, scene);
        part.Pos = new Vector3(x, y, 0);
        scene.AddPart(part);
        return part;
    }

    [Fact]
    public void FourNewMounts_AreInLibrary_WithExpectedStylesAndLimits()
    {
        var k5 = MountSpecs.Get("K5X1");
        Assert.Equal("km", k5.Style);
        Assert.Equal("K5X1", k5.ModelKey);
        Assert.Equal(27, k5.MaxOpticDiameter);
        Assert.Same(MountSpecs.Get("KM100").AllowedTypes, k5.AllowedTypes);   // 与既有 km 同一份 Generic

        var kc = MountSpecs.Get("KC5X1");
        Assert.Equal("km", kc.Style);
        Assert.Equal("KC5X1", kc.ModelKey);
        Assert.Equal(27, kc.MaxOpticDiameter);

        var dfm = MountSpecs.Get("DFM1T3");
        Assert.Equal("insert", dfm.Style);
        Assert.Equal("DFM1T3", dfm.ModelKey);
        Assert.Equal(25.4, dfm.MaxOpticDiameter);
        Assert.Equal([ElementType.Filter], dfm.AllowedTypes);

        var hcs = MountSpecs.Get("HCS010");
        Assert.Equal("objective", hcs.Style);
        Assert.Equal("HCS010", hcs.ModelKey);
        Assert.Equal(20, hcs.MaxOpticDiameter);

        foreach (var key in new[] { "K5X1", "KC5X1", "DFM1T3", "HCS010" })
        {
            Assert.True(PartLibrary.TryGet(key, out _), $"{key} 应在零件库里");
            Assert.Contains(PartLibrary.Catalog, i => i.Key == key);
            Assert.False(string.IsNullOrWhiteSpace(PartLibrary.ShortName(PartLibrary.Get(key))));
            Assert.True(OfficialModels.Has(key), $"{key} 的官方模型应在模型包里");
        }
    }

    [Fact]
    public void NewMounts_SitInTheirDrawers()
    {
        static IEnumerable<LibraryGroup> Flat(LibraryGroup g) =>
            new[] { g }.Concat(g.Children.SelectMany(Flat));
        string DrawerOf(string key) =>
            Flat(PartLibrary.Groups.Single(g => g.Key == "mount"))
                .First(g => g.Items.Any(i => i.Key == key)).Key;

        Assert.Equal("mount.fiveaxis", DrawerOf("K5X1"));
        Assert.Equal("mount.fiveaxis", DrawerOf("KC5X1"));
        Assert.Equal("mount.cage", DrawerOf("DFM1T3"));
        Assert.Equal("mount.special", DrawerOf("HCS010"));
    }

    [Fact]
    public void LugOffset_IsKeyedPerModel_AndExistingMountsUnchanged()
    {
        // 新模型：光学中心不在接杆孔正上方
        Assert.Equal(3.398, MountSpecs.LugOffset(MountSpecs.Get("K5X1"), null), 6);
        Assert.Equal(7.62, MountSpecs.LugOffset(MountSpecs.Get("KC5X1"), null), 6);
        // 无接杆孔的插片 / 物镜座：仍 0
        Assert.Equal(0d, MountSpecs.LugOffset(MountSpecs.Get("DFM1T3"), null));
        Assert.Equal(0d, MountSpecs.LugOffset(MountSpecs.Get("HCS010"), null));

        // 现有条目行为不变（原有 style 分派）
        Assert.Equal(0d, MountSpecs.LugOffset(MountSpecs.Get("KM100"), null));
        Assert.Equal(0d, MountSpecs.LugOffset(MountSpecs.Get("LMR1"), null));
        Assert.Equal(2.5d, MountSpecs.LugOffset(MountSpecs.Get("PLATE"), null));
    }

    [Fact]
    public void LugOffset_ShiftsOpticCenterAlongOpticalAxis_ForFiveAxisMounts()
    {
        // K5X1 接杆孔在 −Y 面、沿光轴偏离光学中心 +3.398：光学件中心 = 轴线 − W × LugOffset
        foreach (var (key, lug) in new[] { ("K5X1", 3.398), ("KC5X1", 7.62) })
        {
            var scene = new Scene();
            var holder = AddPart(scene, "PH100");
            var post = AddPart(scene, "TR100");
            var mount = AddPart(scene, key);
            var optic = ElementLibrary.Create("lens", scene);
            scene.Add(optic);
            AssemblyRules.Attach(post, holder);
            AssemblyRules.Attach(mount, post);
            Assert.True(AssemblyRules.CanMountOptic(scene, mount, optic, out var why), why);
            AssemblyRules.MountOptic(optic, mount);

            var resolved = AssemblyResolver.Resolve(scene);
            var st = resolved.Optic(optic.Id)!;
            var axis = resolved.Part(post.Id)!.Axis;
            // 语义：光学件中心 = 轴线 − W × LugOffset（默认 yaw=0 时 W = +X）
            var w = ElementBasis.Of(Vector3.Zero, optic.Yaw, optic.Pitch, optic.Roll, optic.FaceBase).W;
            Assert.Equal(axis.X - w.X * lug, st.Pos.X, 3);
            Assert.Equal(axis.Y - w.Y * lug, st.Pos.Y, 3);
        }
    }

    [Fact]
    public void BottomOffset_ForNewStyles_UsesOfficialMinY()
    {
        foreach (var key in new[] { "DFM1T3", "HCS010" })
        {
            var spec = MountSpecs.Get(key);
            double expected = OfficialModels.Get(key)!.Bbox[1];
            Assert.Equal(expected, MountSpecs.BottomOffset(spec, null), 3);
        }

        // km 分支早已按 MinY 走：K5X1 / KC5X1 也自动正确
        Assert.Equal(OfficialModels.Get("K5X1")!.Bbox[1], MountSpecs.BottomOffset(MountSpecs.Get("K5X1"), null), 3);
        Assert.Equal(OfficialModels.Get("KC5X1")!.Bbox[1], MountSpecs.BottomOffset(MountSpecs.Get("KC5X1"), null), 3);
    }

    [Fact]
    public void NewStyles_BakeOnlyTheOfficialModel_NoProceduralRing()
    {
        foreach (var key in new[] { "DFM1T3", "HCS010", "K5X1", "KC5X1" })
        {
            var scene = new Scene();
            var mount = AddPart(scene, key);
            var resolved = AssemblyResolver.Resolve(scene);
            var meshes = PartMeshes.Build(scene, resolved, mount, isDark: true);

            var tag = mount.Id;
            Assert.True(meshes.Count >= 1, $"{key} 应至少生成一块网格");
            // insert / objective 只画官方模型：不应有程序化附属角色。
            // K5X1 / KC5X1 本轮有意新增了可点击的俯仰/偏摆旋钮（#pitch / #yaw），不属于这条要防的程序化环。
            // 五轴架拆成两份网格后还有可动座（#cell）——它也是官方模型的一部分（K5X1-CELL / KC5X1-CELL），不是程序化零件。
            var allowedTags = key is "K5X1" or "KC5X1"
                ? new[] { tag, tag + "#cell", tag + "#pitch", tag + "#yaw" }
                : new[] { tag };
            Assert.All(meshes, m => Assert.Contains(m.Tag, allowedTags));
            // 不应出现 LMR 的锁紧环（box 之外的 torus 大环）
            Assert.DoesNotContain(meshes, m => m.Tag.EndsWith("#ring"));
        }
    }

    [Fact]
    public void NewStyles_OnPost_SitFlushOnPostTop()
    {
        foreach (var key in new[] { "DFM1T3", "HCS010", "K5X1", "KC5X1" })
        {
            var scene = new Scene();
            var holder = AddPart(scene, "PH100");
            var post = AddPart(scene, "TR100");
            var mount = AddPart(scene, key);
            AssemblyRules.Attach(post, holder);
            AssemblyRules.Attach(mount, post);

            var resolved = AssemblyResolver.Resolve(scene);
            var st = resolved.Part(mount.Id)!;
            var meshes = PartMeshes.Build(scene, resolved, mount, isDark: true);
            float minZ = meshes.SelectMany(m => m.Positions).Min(p => p.Z);
            double postTop = resolved.Part(post.Id)!.TopZ;
            Assert.True(Math.Abs(minZ - postTop) < 0.05,
                $"{key} 的模型最低点应落在接杆顶端（minZ={minZ:0.000} postTop={postTop:0.000}）");
            // 最低点用的是官方模型的 MinY：center.Z + bottom == postTop（bottom 为负）
            Assert.Equal(postTop, st.Center.Z + MountSpecs.BottomOffset(MountSpecs.Get(key), null), 2);
        }
    }

    [Fact]
    public void FilterInsert_AcceptsFilter_RejectsLensAndDichroic()
    {
        var scene = new Scene();
        var dfm = AddPart(scene, "DFM1T3");
        var lens = ElementLibrary.Create("lens", scene);
        scene.Add(lens);
        var filter = ElementLibrary.Create("filter", scene);
        scene.Add(filter);
        var dichroic = ElementLibrary.Create("dichroic", scene);
        scene.Add(dichroic);

        // 类型不匹配：透镜与二向色镜（DFM1T3 是荧光滤光片插片；OpticDiameter 也没有 Dichroic 分支）
        Assert.False(AssemblyRules.CanMountOptic(scene, dfm, lens, out var why));
        Assert.Contains("类型不匹配", why);
        Assert.False(AssemblyRules.CanMountOptic(scene, dfm, dichroic, out var whyDichroic));
        Assert.Contains("类型不匹配", whyDichroic);

        // 默认滤光片 Ø25.4：座孔 Ø25.6，装得下
        Assert.True(AssemblyRules.CanMountOptic(scene, dfm, filter, out _));

        // 超过座孔口径的滤光片被拒
        filter.Params.Set("diameter", 30d);
        Assert.False(AssemblyRules.CanMountOptic(scene, dfm, filter, out var whyBig));
        Assert.Contains("最大装", whyBig);
    }
}
