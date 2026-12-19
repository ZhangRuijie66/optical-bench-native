using System.Numerics;
using OpticalBench.Core.Assembly;
using OpticalBench.Core.Catalog;
using OpticalBench.Core.Geometry;
using OpticalBench.Core.Model;
using OpticalBench.Core.Presets;
using OpticalBench.Core.Serialization;

namespace OpticalBench.Core.Tests;

/// <summary>
/// 自由装配层（零件实体 + 装配规则 + 解析器 + 压块/螺丝零件）的单元测试。
/// 重点：旧模型转换前后位姿不变、没装到接杆上的光学件不参与追迹、装配规则与存档往返。
/// </summary>
public class AssemblyPartsTests
{
    private static void AssertClose(double expected, double actual, double tol = 1e-3) =>
        Assert.True(Math.Abs(expected - actual) <= tol,
            $"期望 {expected:R}，实际 {actual:R}，容差 {tol:R}");

    private static void AssertVecClose(Vector3 expected, Vector3 actual, double tol = 1e-3)
    {
        AssertClose(expected.X, actual.X, tol);
        AssertClose(expected.Y, actual.Y, tol);
        AssertClose(expected.Z, actual.Z, tol);
    }

    private static Part AddPart(Scene scene, string modelKey, float x = 0, float y = 0)
    {
        var part = PartLibrary.Create(modelKey, scene);
        part.Pos = new Vector3(x, y, 0);
        scene.AddPart(part);
        return part;
    }

    private static OpticalElement AddOptic(Scene scene, string libraryKey)
    {
        var el = ElementLibrary.Create(libraryKey, scene);
        scene.Add(el);
        return el;
    }

    // ── 旧模型转换 ───────────────────────────────────────────────────────────

    [Fact]
    public void Convert_ThenResolve_KeepsOpticPose_ForEveryPreset()
    {
        foreach (var preset in PresetLibrary.All)
        {
            // 旧路径：直接按元件自带结构件参数对齐共同光轴（网站 loadPreset → alignHeights）
            var legacy = PresetLibrary.Load(preset.Id);
            double requestedZ = legacy.Elements[0].Pos.Z;
            HeightAssembly.AlignAxis(legacy, requestedZ);
            var expected = legacy.Elements.Select(e => e.Pos).ToArray();

            // 新路径：转换成零件装配体后再对齐
            var scene = PresetLibrary.Load(preset.Id);
            Assert.True(LegacyAssembly.Convert(scene));
            AssemblyResolver.AlignAxis(scene, requestedZ);
            var resolved = AssemblyResolver.Resolve(scene);

            // 两次载入的元件 id 不同（按创建时间生成），按顺序逐个比对
            for (int i = 0; i < scene.Elements.Count; i++)
            {
                var el = scene.Elements[i];
                var state = resolved.Optic(el.Id)!;
                Assert.True(state.Mounted, $"{preset.Id}：{el.Name} 应当已经装进镜架");
                Assert.True(state.Traced, $"{preset.Id}：{el.Name} 应当参与追迹");
                AssertVecClose(expected[i], state.Pos);
            }
        }
    }

    [Fact]
    public void Convert_BuildsFullChain_BaseHolderPostMountClampScrew()
    {
        var scene = PresetLibrary.Load("preset-lens");
        LegacyAssembly.Convert(scene);

        var lens = scene.Elements.Single(e => e.Type == ElementType.Lens);
        var mount = scene.FindPart(lens.MountPartId!)!;
        Assert.Equal(PartKind.Mount, mount.Kind);

        var post = scene.FindPart(mount.ParentId!)!;
        Assert.Equal(PartKind.Post, post.Kind);
        var holder = scene.FindPart(post.ParentId!)!;
        Assert.Equal(PartKind.Holder, holder.Kind);
        var root = scene.FindPart(holder.ParentId!)!;
        Assert.Equal(PartKind.Base, root.Kind);

        var clamp = scene.ChildrenOf(root.Id).Single(p => p.Kind == PartKind.Clamp);
        var screw = scene.ChildrenOf(clamp.Id).Single(p => p.Kind == PartKind.Screw);
        Assert.True(screw.GetBool("fixed", false), "旧模型默认螺丝已拧入");
    }

    [Fact]
    public void Convert_IsNoOp_WhenSceneAlreadyHasParts()
    {
        var scene = new Scene();
        AddPart(scene, "PH100");
        Assert.False(LegacyAssembly.Convert(scene));
        Assert.Single(scene.Parts);
    }

    // ── 追迹口径：装到接杆上才追迹 ───────────────────────────────────────────

    [Fact]
    public void LooseOptic_IsNotTraced()
    {
        var scene = new Scene();
        var lens = AddOptic(scene, "lens");

        var resolved = AssemblyResolver.Resolve(scene);
        var state = resolved.Optic(lens.Id)!;

        Assert.False(state.Mounted);
        Assert.False(state.Traced);
        Assert.Empty(resolved.TraceScene.Elements);
    }

    [Fact]
    public void OpticInMountOnTable_IsNotTraced_UntilMountSitsOnPost()
    {
        var scene = new Scene();
        var holder = AddPart(scene, "PH100");
        var post = AddPart(scene, "TR100");
        var mount = AddPart(scene, "LMR1");
        var lens = AddOptic(scene, "lens");
        lens.Pos = new Vector3(0, 0, 0);

        AssemblyRules.MountOptic(lens, mount);

        // 镜架还摆在桌面上：装了光学件，但不追迹
        var onTable = AssemblyResolver.Resolve(scene);
        Assert.True(onTable.Optic(lens.Id)!.Mounted);
        Assert.False(onTable.Optic(lens.Id)!.Traced);
        Assert.Empty(onTable.TraceScene.Elements);

        // 接杆插进套筒、镜架装上接杆之后才追迹
        AssemblyRules.Attach(post, holder);
        AssemblyRules.Attach(mount, post);
        var assembled = AssemblyResolver.Resolve(scene);
        Assert.True(assembled.Optic(lens.Id)!.Traced);
        Assert.Single(assembled.TraceScene.Elements);
        Assert.Equal(lens.Id, assembled.TraceScene.Elements[0].Id);
    }

    [Fact]
    public void ResolvedOpticPosition_FollowsPostAxis_AndMountGeometry()
    {
        var scene = new Scene();
        var holder = AddPart(scene, "PH100", 40, -20);
        var post = AddPart(scene, "TR100");
        var mount = AddPart(scene, "LMR1");
        var lens = AddOptic(scene, "lens");
        AssemblyRules.Attach(post, holder);
        AssemblyRules.Attach(mount, post);
        AssemblyRules.MountOptic(lens, mount);

        var resolved = AssemblyResolver.Resolve(scene);
        var state = resolved.Optic(lens.Id)!;
        var postState = resolved.Part(post.Id)!;

        // LMR1 的凸耳偏移为 0：光学件中心就在轴线正上方
        AssertClose(40, state.Pos.X);
        AssertClose(-20, state.Pos.Y);
        // 光学件中心高度 = 接杆有效支撑高度 − 镜架最低点偏移（负值 → 中心更高）
        double bottom = MountSpecs.BottomOffset(MountSpecs.Get("LMR1"), lens);
        AssertClose(postState.TopZ - bottom, state.Pos.Z);
        Assert.True(state.Pos.Z > postState.TopZ);
    }

    // ── 装配规则 ─────────────────────────────────────────────────────────────

    [Fact]
    public void Attach_FollowsChainRules_AndSlots()
    {
        var scene = new Scene();
        var basePart = AddPart(scene, "BE1");
        var holder = AddPart(scene, "PH100");
        var post = AddPart(scene, "TR100");
        var secondPost = AddPart(scene, "TR50");
        var mount = AddPart(scene, "LMR1");

        Assert.True(AssemblyRules.CanAttach(scene, holder, basePart, out _));
        Assert.True(AssemblyRules.CanAttach(scene, post, holder, out _));
        Assert.True(AssemblyRules.CanAttach(scene, mount, post, out _));

        // 接杆不能装到底座上；镜架不能装到套筒上
        Assert.False(AssemblyRules.CanAttach(scene, post, basePart, out var whyPostOnBase));
        Assert.Contains("底座", whyPostOnBase);
        Assert.False(AssemblyRules.CanAttach(scene, mount, holder, out _));

        AssemblyRules.Attach(holder, basePart);
        AssemblyRules.Attach(post, holder);

        // 一个套筒只能插一根接杆
        Assert.False(AssemblyRules.CanAttach(scene, secondPost, holder, out var whySecond));
        Assert.Contains("已经装了一个", whySecond);

        // 不能装到自己的下级上（防环）
        Assert.False(AssemblyRules.CanAttach(scene, holder, post, out _));
    }

    [Fact]
    public void MountOptic_ChecksTypeAndDiameter()
    {
        var scene = new Scene();
        var small = AddPart(scene, "LMR1");
        var big = AddPart(scene, "LMR2");
        var cube = AddPart(scene, "C4W");

        var lens = AddOptic(scene, "lens");                       // Ø25.4
        var bigLens = AddOptic(scene, "lens");
        bigLens.Params.Set("diameter", 50.8);
        var prism = AddOptic(scene, "prism");
        var plateBs = AddOptic(scene, "bs");
        var cubeBs = AddOptic(scene, "bscube");

        Assert.True(AssemblyRules.CanMountOptic(scene, small, lens, out _));
        Assert.False(AssemblyRules.CanMountOptic(scene, small, bigLens, out var whyBig));
        Assert.Contains("最大装", whyBig);
        Assert.True(AssemblyRules.CanMountOptic(scene, big, bigLens, out _));

        Assert.False(AssemblyRules.CanMountOptic(scene, small, prism, out var whyPrism));
        Assert.Contains("类型不匹配", whyPrism);

        // 立方体只装立方形态
        Assert.False(AssemblyRules.CanMountOptic(scene, cube, plateBs, out var whyPlate));
        Assert.Contains("立方", whyPlate);
        Assert.True(AssemblyRules.CanMountOptic(scene, cube, cubeBs, out _));

        // 一个镜架只能装一件
        AssemblyRules.MountOptic(lens, small);
        Assert.False(AssemblyRules.CanMountOptic(scene, small, bigLens, out var whyFull));
        Assert.Contains("已经装了", whyFull);
    }

    // ── 高度：接杆在支架里滑动 ───────────────────────────────────────────────

    [Fact]
    public void PostSlide_ClampsIntoHolderRange_AndMovesOptic()
    {
        var scene = new Scene();
        var holder = AddPart(scene, "PH100");
        var post = AddPart(scene, "TR100");
        var mount = AddPart(scene, "LMR1");
        var lens = AddOptic(scene, "lens");
        AssemblyRules.Attach(post, holder);
        AssemblyRules.Attach(mount, post);
        AssemblyRules.MountOptic(lens, mount);

        var resolved = AssemblyResolver.Resolve(scene);
        var postState = resolved.Part(post.Id)!;
        Assert.True(postState.SlideMax > postState.SlideMin);

        // 插入深度最大：接杆底端最高 → 光学件升到最高
        post.Params.Set("slide", 1e6);
        var highest = AssemblyResolver.Resolve(scene);
        AssertClose(postState.SlideMax, highest.Part(post.Id)!.Slide);
        double highZ = highest.Optic(lens.Id)!.Pos.Z;

        // 插入深度最小：接杆坐到套筒底 → 光学件降到最低
        post.Params.Set("slide", -1e6);
        var lowest = AssemblyResolver.Resolve(scene);
        AssertClose(postState.SlideMin, lowest.Part(post.Id)!.Slide);
        double lowZ = lowest.Optic(lens.Id)!.Pos.Z;

        Assert.True(highZ > lowZ);
    }

    [Fact]
    public void SetOpticHeight_AndRange_AgreeWithResolver()
    {
        var scene = new Scene();
        var holder = AddPart(scene, "PH100");
        var post = AddPart(scene, "TR100");
        var mount = AddPart(scene, "LMR1");
        var lens = AddOptic(scene, "lens");
        AssemblyRules.Attach(post, holder);
        AssemblyRules.Attach(mount, post);
        AssemblyRules.MountOptic(lens, mount);

        var resolved = AssemblyResolver.Resolve(scene);
        var range = AssemblyResolver.OpticHeightRange(scene, resolved, lens.Id);
        Assert.NotNull(range);

        double actual = AssemblyResolver.SetOpticHeight(scene, resolved, lens.Id, range!.Value.Min - 500);
        AssertClose(range.Value.Min, actual, 1e-2);

        double top = AssemblyResolver.SetOpticHeight(scene, resolved, lens.Id, range.Value.Max + 500);
        AssertClose(range.Value.Max, top, 1e-2);
    }

    // ── 压块与螺丝 ───────────────────────────────────────────────────────────

    [Fact]
    public void Screw_StartsLoose_ThenFixAndUnloadFlipState()
    {
        var scene = new Scene();
        var holder = AddPart(scene, "PH100");
        var clamp = AddPart(scene, "CF125C");
        var screw = AddPart(scene, "CF125C-SCREW");
        AssemblyRules.Attach(clamp, holder);
        AssemblyRules.Attach(screw, clamp);

        Assert.False(ClampRig.ReadState(clamp, screw).Fixed, "新放的螺丝还没拧进去");

        var axis = AssemblyResolver.Resolve(scene).Part(holder.Id)!.Axis;
        ClampRig.BeginFix(clamp, screw, axis);
        int guard = 0;
        while (ClampRig.Advance(clamp, screw, 0.05) && guard++ < 200) { }
        Assert.True(ClampRig.ReadState(clamp, screw).Fixed);
        Assert.False(ClampRig.IsAnimating(screw));

        ClampRig.BeginUnload(clamp, screw);
        guard = 0;
        while (ClampRig.Advance(clamp, screw, 0.05) && guard++ < 200) { }
        Assert.False(ClampRig.ReadState(clamp, screw).Fixed);
    }

    [Fact]
    public void Realign_MovesClampToNearestHole_OnlyWhenFixed()
    {
        var scene = new Scene();
        var holder = AddPart(scene, "PH100");
        var clamp = AddPart(scene, "CF125C");
        var screw = AddPart(scene, "CF125C-SCREW");
        AssemblyRules.Attach(clamp, holder);
        AssemblyRules.Attach(screw, clamp);

        var axis = AssemblyResolver.Resolve(scene).Part(holder.Id)!.Axis;
        double before = ClampRig.ReadState(clamp, screw).AngleDeg;
        ClampRig.Realign(clamp, screw, axis);
        Assert.Equal(before, ClampRig.ReadState(clamp, screw).AngleDeg);   // 没拧进去就不动

        screw.Params.Set("fixed", true);
        ClampRig.Realign(clamp, screw, axis);
        var state = ClampRig.ReadState(clamp, screw);
        var hole = ForkClamp.NearestHoleInSlot(axis, state.AngleDeg, state.ScrewR);
        Assert.NotNull(hole);
        AssertClose(hole!.AngleDeg, state.AngleDeg, 0.05);
    }

    [Fact]
    public void FixedScrew_LandsExactlyOnATableHole()
    {
        var rnd = new Random(20261218);
        int checkedCount = 0;
        for (int i = 0; i < 400; i++)
        {
            var axis = new Vector3(rnd.Next(-500, 500), rnd.Next(-300, 300), 0);
            var h = ForkClamp.NearestHoleInSlot(axis, rnd.NextDouble() * 360, ForkClamp.DefaultScrewR);
            if (h is null) continue;
            checkedCount++;

            double x = axis.X + h.ScrewR * Math.Cos(h.AngleDeg * Math.PI / 180);
            double y = axis.Y + h.ScrewR * Math.Sin(h.AngleDeg * Math.PI / 180);
            double gx = ForkClamp.HoleOriginX
                        + Math.Round((x - ForkClamp.HoleOriginX) / ForkClamp.HolePitch) * ForkClamp.HolePitch;
            double gy = ForkClamp.HoleOriginY
                        + Math.Round((y - ForkClamp.HoleOriginY) / ForkClamp.HolePitch) * ForkClamp.HolePitch;

            Assert.True(Math.Abs(x - gx) < 0.02 && Math.Abs(y - gy) < 0.02,
                $"轴线 ({axis.X},{axis.Y}) 的螺丝落在 ({x:0.###},{y:0.###})，不在孔阵上（最近孔心 {gx},{gy}）");
        }
        Assert.True(checkedCount > 350, $"400 个位置里只有 {checkedCount} 个找到了孔");
    }

    [Fact]
    public void UnloadedScrew_HoversAboveClamp_AndStaysVisible()
    {
        var scene = new Scene();
        var holder = AddPart(scene, "PH100");
        var clamp = AddPart(scene, "CF125C");
        var screw = AddPart(scene, "CF125C-SCREW");
        AssemblyRules.Attach(clamp, holder);
        AssemblyRules.Attach(screw, clamp);

        var axis = AssemblyResolver.Resolve(scene).Part(holder.Id)!.Axis;

        // 拧上：螺丝落在槽里
        ClampRig.BeginFix(clamp, screw, axis);
        int guard = 0;
        while (ClampRig.Advance(clamp, screw, 0.05) && guard++ < 200) { }
        Assert.True(ClampRig.ReadState(clamp, screw).Fixed);

        var fixedMeshes = PartMeshes.Build(scene, AssemblyResolver.Resolve(scene), screw, isDark: false);
        Assert.NotEmpty(fixedMeshes);
        float fixedMinZ = fixedMeshes.Min(m => m.Positions.Min(p => p.Z));

        // 拧出：螺丝不消失，悬在压块上方
        ClampRig.BeginUnload(clamp, screw);
        guard = 0;
        while (ClampRig.Advance(clamp, screw, 0.05) && guard++ < 200) { }
        Assert.False(ClampRig.ReadState(clamp, screw).Fixed);

        var hoverMeshes = PartMeshes.Build(scene, AssemblyResolver.Resolve(scene), screw, isDark: false);
        Assert.NotEmpty(hoverMeshes);
        float hoverMinZ = hoverMeshes.Min(m => m.Positions.Min(p => p.Z));
        AssertClose(fixedMinZ + ClampRig.HoverLift, hoverMinZ, 0.05);
    }

    // ── 拖放装配 ─────────────────────────────────────────────────────────────

    [Fact]
    public void FindAttachTarget_PicksNearestCompatiblePart()
    {
        var scene = new Scene();
        var near = AddPart(scene, "PH100", 0, 0);
        var far = AddPart(scene, "PH100", 200, 0);
        var post = AddPart(scene, "TR100", 30, 10);

        var resolved = AssemblyResolver.Resolve(scene);
        var target = AssemblyResolver.FindAttachTargetForPart(scene, resolved, post.Id, new Vector3(10, 5, 0));
        Assert.Equal(near.Id, target);

        // 离得远就够不着
        Assert.Null(AssemblyResolver.FindAttachTargetForPart(scene, resolved, post.Id, new Vector3(-300, 0, 0)));

        // 已经装满的套筒不是目标
        var other = AddPart(scene, "TR100", 5, 0);
        AssemblyRules.Attach(other, near);
        var resolved2 = AssemblyResolver.Resolve(scene);
        Assert.Null(AssemblyResolver.FindAttachTargetForPart(scene, resolved2, post.Id, new Vector3(0, 0, 0)));
        Assert.NotNull(far);
    }

    [Fact]
    public void FindMountTarget_OnlyAcceptsCompatibleMounts()
    {
        var scene = new Scene();
        var small = AddPart(scene, "LMR1", 0, 0);
        var lens = AddOptic(scene, "lens");
        lens.Params.Set("diameter", 50.8);

        var resolved = AssemblyResolver.Resolve(scene);
        Assert.Null(AssemblyResolver.FindMountTargetForOptic(scene, resolved, lens.Id, new Vector3(0, 0, 0)));

        AddPart(scene, "LMR2", 60, 0);
        var resolved2 = AssemblyResolver.Resolve(scene);
        var target = AssemblyResolver.FindMountTargetForOptic(scene, resolved2, lens.Id, new Vector3(55, 0, 0));
        Assert.NotNull(target);
        Assert.NotEqual(small.Id, target);
    }

    [Fact]
    public void Detach_KeepsPartWhereItWas()
    {
        var scene = new Scene();
        var holder = AddPart(scene, "PH100", 120, -40);
        var post = AddPart(scene, "TR100");
        AssemblyRules.Attach(post, holder);

        var resolved = AssemblyResolver.Resolve(scene);
        AssemblyResolver.DetachPart(scene, resolved, post.Id);

        Assert.Null(post.ParentId);
        AssertClose(120, post.Pos.X);
        AssertClose(-40, post.Pos.Y);
    }

    [Fact]
    public void RemovePart_DetachesChildrenInsteadOfDeletingThem()
    {
        var scene = new Scene();
        var holder = AddPart(scene, "PH100");
        var post = AddPart(scene, "TR100");
        var mount = AddPart(scene, "LMR1");
        var lens = AddOptic(scene, "lens");
        AssemblyRules.Attach(post, holder);
        AssemblyRules.Attach(mount, post);
        AssemblyRules.MountOptic(lens, mount);

        Assert.True(scene.RemovePart(holder.Id));
        Assert.Null(post.ParentId);
        Assert.Equal(2, scene.Parts.Count);   // 只少了套筒，接杆与镜架留在原地

        Assert.True(scene.RemovePart(mount.Id));
        Assert.Null(lens.MountPartId);
        Assert.Single(scene.Parts);
    }

    // ── 存档 ─────────────────────────────────────────────────────────────────

    [Fact]
    public void Save_Then_Load_RoundTripsPartsAndMountLinks()
    {
        var scene = new Scene();
        var holder = AddPart(scene, "PH100", 25, -50);
        var post = AddPart(scene, "TR100");
        var mount = AddPart(scene, "LMR1");
        var lens = AddOptic(scene, "lens");
        AssemblyRules.Attach(post, holder);
        AssemblyRules.Attach(mount, post);
        AssemblyRules.MountOptic(lens, mount);
        post.Params.Set("slide", 42.5);

        var json = SceneJson.Save(scene);
        Assert.Contains("\"parts\"", json);
        Assert.Contains("\"mountId\"", json);

        var again = SceneJson.Load(json);
        Assert.Equal(3, again.Parts.Count);
        Assert.Single(again.Elements);

        var reloadedMount = again.FindPart(again.Elements[0].MountPartId!)!;
        Assert.Equal("LMR1", reloadedMount.ModelKey);
        var reloadedPost = again.FindPart(reloadedMount.ParentId!)!;
        Assert.Equal("TR100", reloadedPost.ModelKey);
        AssertClose(42.5, reloadedPost.GetDouble("slide", -1));
        var reloadedHolder = again.FindPart(reloadedPost.ParentId!)!;
        Assert.Equal("PH100", reloadedHolder.ModelKey);
        AssertClose(25, reloadedHolder.Pos.X);
        AssertClose(-50, reloadedHolder.Pos.Y);
    }

    [Fact]
    public void Save_WritesLegacyStructuralFields_ForWebsiteCompatibility()
    {
        var scene = PresetLibrary.Load("preset-lens");
        LegacyAssembly.Convert(scene);
        var json = SceneJson.Save(scene);

        Assert.Contains("\"mount\"", json);
        Assert.Contains("\"post\"", json);
        Assert.Contains("\"holder\"", json);
        Assert.Contains("\"postSlide\"", json);

        // 旧字段回写后，读回来的旧模型仍然能画出整套结构件
        var legacy = SceneJson.Load(json);
        legacy.Parts.Clear();
        foreach (var el in legacy.Elements) el.MountPartId = null;
        Assert.True(LegacyAssembly.Convert(legacy));
        var resolved = AssemblyResolver.Resolve(legacy);
        foreach (var el in legacy.Elements)
            Assert.True(resolved.Optic(el.Id)!.Traced);
    }

    [Fact]
    public void Load_LegacyArchive_WithoutParts_StaysLegacy()
    {
        const string json = """
            { "elements": [ { "type": "lens", "pos": [0, 0, 120], "postSlide": 15.999, "holder": "PH50/M" } ] }
            """;

        var scene = SceneJson.Load(json);
        Assert.Empty(scene.Parts);
        Assert.Null(scene.Elements[0].MountPartId);
        Assert.Equal(15.999d, scene.Elements[0].GetDouble("postSlide", -1), 3);
    }

    // ── 库目录（抽屉树 + 预览图） ────────────────────────────────────────────

    private static IEnumerable<LibraryItem> Flatten(LibraryGroup group) =>
        group.Items.Concat(group.Children.SelectMany(Flatten));

    [Fact]
    public void Groups_CoverCatalogExactlyOnce_AndCountsAddUp()
    {
        Assert.Equal(4, PartLibrary.Groups.Count);
        var listed = PartLibrary.Groups.SelectMany(Flatten).Select(i => i.Key).ToArray();
        Assert.Equal(PartLibrary.Catalog.Count, listed.Length);
        Assert.Equal(PartLibrary.Catalog.Count, listed.Distinct().Count());
        Assert.Equal(
            PartLibrary.Catalog.Select(i => i.Key).OrderBy(k => k, StringComparer.Ordinal),
            listed.OrderBy(k => k, StringComparer.Ordinal));
        Assert.Equal(PartLibrary.Catalog.Count, PartLibrary.Groups.Sum(g => g.TotalCount));

        // 每个条目都要有非空短名（瓦片上显示的就是它）
        Assert.All(PartLibrary.Catalog, i => Assert.False(string.IsNullOrWhiteSpace(i.Short)));
        // 每个大类下面至少有内容（直接条目或子抽屉）
        Assert.All(PartLibrary.Groups, g => Assert.True(g.TotalCount > 0));
    }

    [Fact]
    public void PreviewFiles_ExistForEveryLibraryItem_BothThemes()
    {
        // 预览图跟着本仓库的 App 资源走：从测试程序集（…/tests/OpticalBench.Core.Tests/bin/<cfg>/<tfm>）往上找到
        // 含 OpticalBench.slnx 的仓库根，不进主仓库 / 别的 worktree。找不到就跳过（仓库外的机器上）。
        string? previewDir = null;
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (!File.Exists(Path.Combine(dir.FullName, "OpticalBench.slnx"))) continue;
            previewDir = Path.Combine(dir.FullName, "src", "OpticalBench.App", "Assets", "previews");
            break;
        }
        if (previewDir is null || !Directory.Exists(previewDir)) return;   // 仓库外的机器上跳过

        foreach (var item in PartLibrary.Catalog)
        {
            Assert.True(File.Exists(Path.Combine(previewDir, $"{item.Key}.dark.png")), $"缺少深色预览：{item.Key}");
            Assert.True(File.Exists(Path.Combine(previewDir, $"{item.Key}.light.png")), $"缺少浅色预览：{item.Key}");
        }
    }
}
