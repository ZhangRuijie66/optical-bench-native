using System.Numerics;
using OpticalBench.Core.Assembly;
using OpticalBench.Core.Catalog;
using OpticalBench.Core.Geometry;
using OpticalBench.Core.Model;
using OpticalBench.Core.Projects;
using OpticalBench.Core.Render;
using OpticalBench.Core.Serialization;

namespace OpticalBench.Core.Tests;

/// <summary>
/// v1.5.0 复审清单修复的 Core 层回归测试：A7（只读序列化）、A10（同键回写不新增步数）、
/// A11（统一保存点 + 撤销不改写压块状态）、B8 / B11（五轴可动座背光翻转与标签角色）、
/// B9（五轴 Y 偏移计入高度口径）、B10（换型号守卫与参数清理）。
/// </summary>
public class ReviewFixesV150Tests
{
    private static (Scene Scene, OpticalElement Lens, Part Mount, Part Post) BuildLegacyDirtyRig()
    {
        var scene = new Scene();
        var holder = PartLibrary.Create("PH100", scene);
        scene.AddPart(holder);
        var post = PartLibrary.Create("TR100", scene);
        post.ParentId = holder.Id;
        scene.AddPart(post);
        var mount = PartLibrary.Create("LMR1", scene);
        mount.ParentId = post.Id;
        scene.AddPart(mount);
        var lens = ElementLibrary.Create("lens", scene);
        lens.Params.Set("mount", "post");          // 故意留旧的派生值：只读 Save 不得回写它
        lens.Params.Set("_runtimeOnly", 123.456);  // 下划线参数不落盘，但不得因判脏被删改
        scene.Add(lens);
        AssemblyRules.MountOptic(lens, mount);
        AssemblyResolver.Resolve(scene);
        return (scene, lens, mount, post);
    }

    private static void AssertSameParamBags(IReadOnlyList<IReadOnlyDictionary<string, object>> before, Scene scene, bool elements)
    {
        if (elements)
        {
            Assert.Equal(before.Count, scene.Elements.Count);
            for (int i = 0; i < before.Count; i++) AssertBag(before[i], scene.Elements[i].Params);
        }
        else
        {
            Assert.Equal(before.Count, scene.Parts.Count);
            for (int i = 0; i < before.Count; i++) AssertBag(before[i], scene.Parts[i].Params);
        }
    }

    private static void AssertBag(IReadOnlyDictionary<string, object> expected, ParamBag actual)
    {
        var got = actual.ToDictionary();
        Assert.Equal(expected.Count, got.Count);
        foreach (var kv in expected)
        {
            Assert.True(got.TryGetValue(kv.Key, out var v), $"参数 {kv.Key} 丢失或被新增改动");
            Assert.Equal(kv.Value.GetType(), v!.GetType());
            Assert.Equal(kv.Value, v);
        }
    }

    // ── A7：SceneJson.Save 只读，连续判脏不改场景 ───────────────────────────

    [Fact]
    public void A7_RepeatedSignatureAndSave_100Times_DoNotMutateAnySceneField()
    {
        var (scene, lens, mount, _) = BuildLegacyDirtyRig();
        mount.ModelKey = "KM100";                  // 对应旧参数 mount="kb1"，而内存故意留 "post"
        lens.Params.Set("customInt", 7);

        var beforeElParams = scene.Elements.Select(e => e.Params.ToDictionary()).ToArray();
        var beforePartParams = scene.Parts.Select(p => p.Params.ToDictionary()).ToArray();
        var beforeElPos = scene.Elements.Select(e => e.Pos).ToArray();
        var beforePartPos = scene.Parts.Select(p => p.Pos).ToArray();
        var beforePartParent = scene.Parts.Select(p => p.ParentId).ToArray();
        double yawExact = lens.Yaw;

        for (int i = 0; i < 100; i++)
        {
            string sig1 = SceneJson.Save(scene);
            Assert.Equal(sig1, SceneJson.Save(scene)); // 幂等且签名与落盘正文同一口径
        }

        Assert.Equal("post", lens.GetString("mount")); // 内存未被回写成 kb1
        Assert.Equal("kb1", SceneJson.Load(SceneJson.Save(scene)).FindById(lens.Id)!.GetString("mount"));
        Assert.True(lens.Params.TryGetValue("customInt", out var intVal) && intVal is int);
        Assert.Equal(yawExact, lens.Yaw);
        AssertSameParamBags(beforeElParams, scene, elements: true);
        AssertSameParamBags(beforePartParams, scene, elements: false);
        for (int i = 0; i < scene.Elements.Count; i++) Assert.Equal(beforeElPos[i], scene.Elements[i].Pos);
        for (int i = 0; i < scene.Parts.Count; i++)
        {
            Assert.Equal(beforePartPos[i], scene.Parts[i].Pos);
            Assert.Equal(beforePartParent[i], scene.Parts[i].ParentId);
        }
    }

    // ── A10：文本撤销回写复用同一 coalesceKey，历史步数不变 ─────────────────

    [Fact]
    public void A10_TextUndoWriteback_WithSameSessionKey_ReplacesTopWithoutAddingSteps()
    {
        var (scene, lens, _, _) = BuildLegacyDirtyRig();
        double f0 = lens.GetDouble("f");
        var history = new SceneHistory();
        history.Push(scene);
        Assert.Equal(0, history.Count);

        string sessionKey = "spec:f:lens1";
        lens.Params.Set("f", 250d);
        history.Push(scene, sessionKey);
        lens.Params.Set("f", 2500d);
        history.Push(scene, sessionKey);
        Assert.Equal(1, history.Count);

        // 文本框内 Ctrl+Z 一次或多次：回写旧文本值并走同一 sessionKey 的 CommitChange → 步数恒为 1。
        lens.Params.Set("f", 250d);
        history.Push(scene, sessionKey);
        Assert.Equal(1, history.Count);
        lens.Params.Set("f", f0);
        history.Push(scene, sessionKey);
        Assert.Equal(1, history.Count);

        // 之后场景撤销一步回到基线：值与最初一致。
        Assert.True(history.Undo(scene));
        Assert.Equal(f0, scene.FindById(lens.Id)!.GetDouble("f"));
        Assert.Equal(0, history.Count);
    }

    // ── A11：保存点与分支 / 容量维护，撤销恢复压块角度不被对孔改写 ──────────

    [Fact]
    public void A11_SavePoint_TracksBranchTruncation_AndUndoRedoPosition()
    {
        var (scene, lens, _, _) = BuildLegacyDirtyRig();
        var history = new SceneHistory(capacity: 10);
        history.Push(scene);
        Assert.False(history.IsAtSavePoint);

        // 分支 A：保存点在当前位置之前的分支头上（undo 到保存点后直接 Push 新分支）→ 保存点仍在，且正好停在上面。
        lens.Params.Set("f", 210d);
        history.Push(scene);
        history.MarkSavePoint();
        lens.Params.Set("f", 220d);
        history.Push(scene);
        Assert.False(history.IsAtSavePoint);
        Assert.True(history.Undo(scene));
        Assert.True(history.IsAtSavePoint);

        lens.Params.Set("f", 230d);
        history.Push(scene);
        Assert.False(history.IsAtSavePoint); // 新状态 ≠ 保存点快照，且当前位置已离开保存点
        Assert.True(history.Undo(scene));
        Assert.True(history.IsAtSavePoint);
        Assert.True(history.CanRedo);

        // 分支 B：保存点在 redo 尾巴上，被新分支剪掉 → HasSavePoint 变 false。
        history.Redo(scene); // 到 230 处？当前栈顶是 230；重做不可用则忽略，先挪到别处再标记
        var h2 = new SceneHistory();
        h2.Push(scene);
        lens.Params.Set("f", 240d);
        h2.Push(scene);
        h2.MarkSavePoint(); // 保存点在 index 1
        lens.Params.Set("f", 250d);
        h2.Push(scene);     // index 2
        Assert.True(h2.Undo(scene)); // 回到 index 1（保存点）
        Assert.True(h2.IsAtSavePoint);
        lens.Params.Set("f", 260d);
        h2.Push(scene);     // 新分支 index 2（替换掉原保存点之上没有 redo 尾巴？此时保存点就在当前 index 1）
        Assert.True(h2.Undo(scene)); // 保存点 index 1 未丢
        Assert.True(h2.IsAtSavePoint);

        var h3 = new SceneHistory();
        h3.Push(scene);
        lens.Params.Set("f", 270d);
        h3.Push(scene);     // index 1
        lens.Params.Set("f", 280d);
        h3.Push(scene);     // index 2
        h3.MarkSavePoint(); // 保存点标在 index 2
        Assert.True(h3.Undo(scene)); // 当前 index 1，保存点 index 2 在 redo 尾巴里
        Assert.False(h3.IsAtSavePoint);
        Assert.True(h3.HasSavePoint); // redo 尾巴还在，保存点可达
        lens.Params.Set("f", 290d);
        h3.Push(scene);     // 剪掉 index 2 的 redo 尾巴
        Assert.False(h3.HasSavePoint);
        Assert.False(h3.IsAtSavePoint);

        // 容量淘汰：保存点滑出容量窗口后 HasSavePoint 为 false，下标不残留负数偏移错误。
        var h4 = new SceneHistory(capacity: 3);
        h4.Push(scene);
        h4.MarkSavePoint();
        for (int i = 1; i <= 5; i++)
        {
            lens.Params.Set("f", 200d + i);
            h4.Push(scene);
        }
        Assert.False(h4.HasSavePoint);
        Assert.False(h4.IsAtSavePoint);
    }

    [Fact]
    public void A11_UndoRestoresClampAngleExactly_WhereClampRigRealignWouldHaveOverwrittenIt()
    {
        var scene = new Scene();
        var holder = PartLibrary.Create("PH100", scene);
        scene.AddPart(holder);
        var clamp = PartLibrary.Create("CF125C", scene);
        clamp.ParentId = holder.Id;
        scene.AddPart(clamp);
        var screw = PartLibrary.Create("CF125C-SCREW", scene);
        screw.ParentId = clamp.Id;
        scene.AddPart(screw);

        // 找一个会被 Realign 真正改写的非孔位转角，确保对照非空。
        double offHoleAngle = double.NaN;
        for (double candidate = 10.13; candidate < 80; candidate += 0.37)
        {
            clamp.Params.Set("angle", candidate);
            screw.Params.Set("fixed", true);
            ClampRig.Realign(clamp, screw, new Vector3(0, 0, 0), scene.Table);
            if (Math.Abs(clamp.GetDouble("angle") - candidate) > 0.05)
            {
                offHoleAngle = candidate;
                break;
            }
        }
        Assert.False(double.IsNaN(offHoleAngle), "未找到会被对孔改写的测试角度");

        clamp.Params.Set("angle", offHoleAngle);
        screw.Params.Set("fixed", true);
        screw.Params.Set("screwR", 41.234);
        double screwR0 = screw.GetDouble("screwR");

        var history = new SceneHistory();
        history.Push(scene);
        clamp.Params.Set("angle", 85d);
        history.Push(scene);

        Assert.True(history.Undo(scene));
        var restoredClamp = scene.FindPart(clamp.Id)!; // Undo 整体替换零件实例，须从场景重新取
        var restoredScrew = scene.FindPart(screw.Id)!;
        Assert.Equal(offHoleAngle, restoredClamp.GetDouble("angle"), 9);
        Assert.Equal(screwR0, restoredScrew.GetDouble("screwR"), 9);
        Assert.True(restoredScrew.GetBool("fixed"));

        // 对照：若撤销后像旧 Refresh(true) 那样跑 RealignFixedClamps（内部即 ClampRig.Realign），状态就会被改掉。
        var state = AssemblyResolver.Resolve(scene).Part(restoredClamp.Id)!;
        ClampRig.Realign(restoredClamp, restoredScrew, state.Axis, scene.Table);
        Assert.True(Math.Abs(restoredClamp.GetDouble("angle") - offHoleAngle) > 0.05);
    }

    // ── B8 / B11：可动座背光翻转与角色标签 ──────────────────────────────────

    [Theory]
    [InlineData("K5X1")]
    [InlineData("KC5X1")]
    public void B8_CellFlipsWithFrameAtBackMinusOne_WhileKeepingSameWorldOffsetAsOptic(string mountKey)
    {
        (Vector3 Center, Vector3 Lo, Vector3 Hi) LocalBounds(int back, double ox, double oy, double oz, bool cell)
        {
            var scene = new Scene();
            var mount = PartLibrary.Create(mountKey, scene);
            scene.AddPart(mount);
            mount.Params.Set(PartAdjustments.FiveAxisXParamKey, ox);
            mount.Params.Set(PartAdjustments.FiveAxisYParamKey, oy);
            mount.Params.Set(PartAdjustments.FiveAxisZParamKey, oz);
            var resolved = AssemblyResolver.Resolve(scene);
            var state = resolved.Part(mount.Id)!;
            var basis = ElementBasis.Of(state.Center, state.Yaw, state.Pitch, state.Roll, state.FaceBase);
            var meshes = PartMeshes.Build(scene, resolved, mount, isDark: false, back: back);
            var pts = cell
                ? meshes.Where(m => m.Tag == mount.Id + "#cell").SelectMany(m => m.Positions).ToArray()
                : meshes.Where(m => m.Tag == mount.Id).SelectMany(m => m.Positions).ToArray();
            Assert.NotEmpty(pts);
            var lo = new Vector3(float.PositiveInfinity);
            var hi = new Vector3(float.NegativeInfinity);
            foreach (var w in pts)
            {
                var d = w - basis.Pos;
                var q = new Vector3(Vector3.Dot(d, basis.U), Vector3.Dot(d, basis.V), Vector3.Dot(d, basis.W));
                lo = Vector3.Min(lo, q);
                hi = Vector3.Max(hi, q);
            }
            return ((lo + hi) * 0.5f, lo, hi);
        }

        var cellFront0 = LocalBounds(1, 0, 0, 0, true);
        var cellBack0 = LocalBounds(-1, 0, 0, 0, true);
        Assert.Equal(-cellFront0.Center.X, cellBack0.Center.X, 3);
        Assert.Equal(cellFront0.Center.Y, cellBack0.Center.Y, 3);
        Assert.Equal(-cellFront0.Center.Z, cellBack0.Center.Z, 3);

        var frameFront0 = LocalBounds(1, 0, 0, 0, false);
        var frameBack0 = LocalBounds(-1, 0, 0, 0, false);
        float overlapFront = MathF.Min(cellFront0.Hi.Z, frameFront0.Hi.Z) - MathF.Max(cellFront0.Lo.Z, frameFront0.Lo.Z);
        float overlapBack = MathF.Min(cellBack0.Hi.Z, frameBack0.Hi.Z) - MathF.Max(cellBack0.Lo.Z, frameBack0.Lo.Z);
        Assert.True(overlapFront > 0f);
        Assert.Equal(overlapFront, overlapBack, 3);

        // 非零偏移：可动座中心的位移在 back=+1 与 back=-1 下相同，且与光学件相对 Center 的位移一致（装配不散架）。
        var cellFrontOff = LocalBounds(1, 0.8, -0.7, 2.4, true);
        var cellBackOff = LocalBounds(-1, 0.8, -0.7, 2.4, true);
        var expectedOffset = new Vector3(0.8f, -0.7f, 2.4f);
        Assert.True(Vector3.Distance(cellFrontOff.Center - cellFront0.Center, expectedOffset) < 1e-3);
        Assert.True(Vector3.Distance(cellBackOff.Center - cellBack0.Center, expectedOffset) < 1e-3);
    }

    [Theory]
    [InlineData("K5X1")]
    [InlineData("KC5X1")]
    public void B11_CellTagRole_IsNotAnAdjustmentRole_WhileScrewRolesAre(string modelKey)
    {
        var scene = new Scene();
        var mount = PartLibrary.Create(modelKey, scene);
        scene.AddPart(mount);
        var meshes = PartMeshes.Build(scene, AssemblyResolver.Resolve(scene), mount, isDark: false);
        Assert.Contains(meshes, m => m.Tag == mount.Id + "#cell");

        Assert.False(PartAdjustments.TryGet(mount, "cell", out _));
        Assert.True(PartAdjustments.TryGet(mount, "pitch", out _));
        Assert.True(PartAdjustments.TryGet(mount, "x", out _));
    }

    // ── B9：五轴 Y 偏移计入高度口径 ─────────────────────────────────────────

    private static (Scene Scene, Part Post, Part Mount, OpticalElement Lens) BuildFiveAxisRig(string modelKey, float x = 0f)
    {
        var scene = new Scene();
        var holder = PartLibrary.Create("PH100", scene);
        holder.Pos = new Vector3(x, 0, 0);
        scene.AddPart(holder);
        var post = PartLibrary.Create("TR100", scene);
        post.ParentId = holder.Id;
        scene.AddPart(post);
        var mount = PartLibrary.Create(modelKey, scene);
        mount.ParentId = post.Id;
        scene.AddPart(mount);
        var lens = ElementLibrary.Create("lens", scene);
        scene.Add(lens);
        AssemblyRules.MountOptic(lens, mount);
        AssemblyResolver.Resolve(scene);
        return (scene, post, mount, lens);
    }

    [Fact]
    public void B9_OpticHeightRange_MatchesActualResolvedWorldZ_AtBothSlideEndpoints_WithFiveAxisY()
    {
        var (scene, post, mount, lens) = BuildFiveAxisRig("K5X1");
        mount.Params.Set(PartAdjustments.FiveAxisYParamKey, 1.0);
        var resolved = AssemblyResolver.Resolve(scene);
        var range = AssemblyResolver.OpticHeightRange(scene, resolved, lens.Id)!.Value;
        double slide0 = post.GetDouble("slide");

        AssemblyResolver.SetPostSlide(scene, resolved, post.Id, postStateSlideMin(resolved, post.Id));
        resolved = AssemblyResolver.Resolve(scene);
        Assert.Equal(range.Min, resolved.Optic(lens.Id)!.Pos.Z, 4);

        AssemblyResolver.SetPostSlide(scene, resolved, post.Id, postStateSlideMax(resolved, post.Id));
        resolved = AssemblyResolver.Resolve(scene);
        Assert.Equal(range.Max, resolved.Optic(lens.Id)!.Pos.Z, 4);

        // 区间内任取目标高度：SetOpticHeight 返回值与解析后真实世界 Z 相等（而不是相差 Y 偏移 1 mm 的标称值）。
        double targetZ = (range.Min + range.Max) * 0.5;
        double returned = AssemblyResolver.SetOpticHeight(scene, resolved, lens.Id, targetZ);
        resolved = AssemblyResolver.Resolve(scene);
        Assert.Equal(targetZ, returned, 6);
        Assert.Equal(targetZ, resolved.Optic(lens.Id)!.Pos.Z, 4);

        // 五轴 Y = 0 与 Y = +1.0 时高度范围整体平移约 1.0 mm（不再与标称公式重合）。
        mount.Params.Set(PartAdjustments.FiveAxisYParamKey, 0d);
        resolved = AssemblyResolver.Resolve(scene);
        var rangeZero = AssemblyResolver.OpticHeightRange(scene, resolved, lens.Id)!.Value;
        Assert.Equal(1.0, range.Min - rangeZero.Min, 3);
        Assert.Equal(1.0, range.Max - rangeZero.Max, 3);

        AssemblyResolver.SetPostSlide(scene, resolved, post.Id, slide0);
        static double postStateSlideMin(ResolvedScene r, string id) => r.Part(id)!.SlideMin;
        static double postStateSlideMax(ResolvedScene r, string id) => r.Part(id)!.SlideMax;
    }

    [Fact]
    public void B9_AlignAxis_AndCoaxialSetHeight_WithFiveAxisYOffset_ProduceEqualActualOpticWorldHeights()
    {
        var (scene, _, mount1, lens1) = BuildFiveAxisRig("K5X1", x: -75f);
        mount1.Params.Set(PartAdjustments.FiveAxisYParamKey, 1.0);

        var holder2 = PartLibrary.Create("PH100", scene);
        holder2.Pos = new Vector3(75f, 0, 0);
        scene.AddPart(holder2);
        var post2 = PartLibrary.Create("TR100", scene);
        post2.ParentId = holder2.Id;
        scene.AddPart(post2);
        var mount2 = PartLibrary.Create("LMR1", scene);
        mount2.ParentId = post2.Id;
        scene.AddPart(mount2);
        var lens2 = ElementLibrary.Create("lens", scene);
        scene.Add(lens2);
        AssemblyRules.MountOptic(lens2, mount2);

        var resolved = AssemblyResolver.Resolve(scene);
        double targetZ = resolved.Optic(lens2.Id)!.Pos.Z;
        AssemblyResolver.AlignAxis(scene, targetZ);
        resolved = AssemblyResolver.Resolve(scene);
        Assert.Equal(resolved.Optic(lens2.Id)!.Pos.Z, resolved.Optic(lens1.Id)!.Pos.Z, 4);

        // 再把第二条也换成五轴架并设不同的 Y 偏移，互相调到共同目标高度后实际光轴高度差为 0。
        mount1.Params.Set(PartAdjustments.FiveAxisYParamKey, -0.8);
        mount2.ModelKey = "KC5X1";
        mount2.Params.Set(PartAdjustments.FiveAxisYParamKey, 0.6);
        resolved = AssemblyResolver.Resolve(scene);
        double commonTarget = (resolved.Optic(lens1.Id)!.Pos.Z + resolved.Optic(lens2.Id)!.Pos.Z) * 0.5;
        AssemblyResolver.SetOpticHeight(scene, resolved, lens1.Id, commonTarget);
        AssemblyResolver.SetOpticHeight(scene, resolved, lens2.Id, commonTarget);
        resolved = AssemblyResolver.Resolve(scene);
        Assert.Equal(resolved.Optic(lens2.Id)!.Pos.Z, resolved.Optic(lens1.Id)!.Pos.Z, 4);

        // 此时两者已同高，是同轴同伴：CoaxialAxis.SetHeight 与 SnapToCommonAxis 都在真实高度口径上联动一致。
        double linkedTarget = commonTarget + 2.0;
        CoaxialAxis.SetHeight(scene, resolved, lens1.Id, linkedTarget);
        resolved = AssemblyResolver.Resolve(scene);
        Assert.Equal(resolved.Optic(lens2.Id)!.Pos.Z, resolved.Optic(lens1.Id)!.Pos.Z, 4);

        Assert.True(CoaxialAxis.SnapToCommonAxis(scene, resolved, lens2.Id));
        resolved = AssemblyResolver.Resolve(scene);
        Assert.True(Math.Abs(resolved.Optic(lens1.Id)!.Pos.Z - resolved.Optic(lens2.Id)!.Pos.Z) < CoaxialAxis.SameHeightTolerance);
    }

    // ── B10：换型号守卫与参数清理 ───────────────────────────────────────────

    [Fact]
    public void B10_LoosePart_CannotBeSwappedToStandaloneInsert_AndModelUnchanged()
    {
        var scene = new Scene();
        var lmr = PartLibrary.Create("LMR1", scene);
        scene.AddPart(lmr);
        lmr.Params.Set(PartAdjustments.FiveAxisYParamKey, 0.5);

        Assert.False(AssemblyRules.ValidateModelChange(scene, lmr, "DFM1T3", out var reason));
        Assert.False(string.IsNullOrWhiteSpace(reason));
        Assert.Equal("LMR1", lmr.ModelKey);
        Assert.True(lmr.Params.Contains(PartAdjustments.FiveAxisYParamKey));

        var cube = PartLibrary.Create("C4W", scene);
        scene.AddPart(cube);
        var insert = PartLibrary.Create("DFM1T3", scene);
        insert.ParentId = cube.Id;
        scene.AddPart(insert);
        Assert.False(AssemblyRules.ValidateModelChange(scene, insert, "LMR1", out _));
        Assert.False(AssemblyRules.ValidateModelChange(scene, insert, "KM100", out _));

        Assert.False(AssemblyRules.ValidateModelChange(scene, cube, "LMR1", out _));
        Assert.False(AssemblyRules.ValidateModelChange(scene, cube, "KC5X1", out _));
    }

    [Fact]
    public void B10_FiveAxisSwapToTube_ClearsAdjAxialAndXyzSoTubeDoesNotInheritFocus_AndBack()
    {
        var (scene, _, mount, _) = BuildFiveAxisRig("K5X1");
        mount.Params.Set("adjPitch", 1.2);
        mount.Params.Set("adjYaw", -0.5);
        mount.Params.Set("adjX", 0.4);
        mount.Params.Set("adjY", -0.6);
        mount.Params.Set("adjAxial", 3.2); // 五轴 Z 调到 3.2 mm

        Assert.True(AssemblyRules.ValidateModelChange(scene, mount, "SM1L40", out var why), why);

        string before = mount.ModelKey;
        mount.ModelKey = "SM1L40";
        int removed = PartAdjustments.ClearAdjustments(mount, before);
        Assert.Equal(3, removed);   // A14：俯仰 / 偏摆同义保留，五轴 X / Y / Z 不属于套管，清掉

        Assert.False(mount.Params.Contains("adjAxial"));
        Assert.False(mount.Params.Contains("adjX"));
        Assert.False(mount.Params.Contains("adjY"));
        Assert.Equal(1.2, mount.GetDouble("adjPitch"), 6);
        Assert.Equal(-0.5, mount.GetDouble("adjYaw"), 6);
        Assert.True(PartAdjustments.TryGet(mount, "focus", out var focusDef));
        Assert.Equal(0d, PartAdjustments.Value(mount, focusDef));

        mount.ModelKey = "SM1L20";
        PartAdjustments.Set(mount, focusDef, 3d);
        Assert.Equal(3d, mount.GetDouble("adjAxial"), 6);
        Assert.True(AssemblyRules.ValidateModelChange(scene, mount, "K5X1", out _));
        // A14：focus 与五轴 z 角色不同，换回五轴时仍清掉套管调焦量，避免残留 3 mm Z 偏移。
        // 此处模拟界面换型号流程：先换型号、再清旧型号调节量（ClearAdjustments 读当前 part.ModelKey）。
        mount.ModelKey = "K5X1";
        PartAdjustments.ClearAdjustments(mount, "SM1L20");
        Assert.Equal(Vector3.Zero, PartAdjustments.FiveAxisOffset(mount));
    }
}
