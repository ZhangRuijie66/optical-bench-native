using System.Globalization;
using System.Numerics;
using System.Text;
using OpticalBench.Core.Assembly;
using OpticalBench.Core.Catalog;
using OpticalBench.Core.Model;
using OpticalBench.Core.Projects;
using OpticalBench.Core.Render;
using OpticalBench.Core.Serialization;

namespace OpticalBench.Core.Tests;

/// <summary>
/// 撤销 / 重做核心层（<see cref="SceneHistory"/>）的单元测试。
/// <para>
/// 场景全部用真实 API 搭建（PartLibrary / ElementLibrary / AssemblyRules / AssemblyResolver / PartAdjustments /
/// CoaxialGroup / CoaxialAxis / Scene.RemovePart），每种操作做完记一步再撤销，用 <see cref="Describe"/>
/// 生成的完整指纹（所有字段、所有参数带运行时类型、顺序、父子 / 挂载关系）断言与操作前<b>完全一致</b>；
/// 另外核对关键字段，并确认还原后的场景仍能通过 <see cref="AssemblyResolver.Resolve"/>。
/// </para>
/// </summary>
public class SceneHistoryTests
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    // ── 搭场景（真实 API）────────────────────────────────────────────────────

    private static Part AddPart(Scene scene, string key, float x = 0f, float y = 0f, Part? parent = null)
    {
        var part = PartLibrary.Create(key, scene);
        part.Pos = new Vector3(x, y, 0f);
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

    private sealed record Workshop(
        Scene Scene, Part Base, Part Holder, Part Post, Part Mount, OpticalElement Lens, Part Clamp, Part Screw);

    /// <summary>
    /// 一份覆盖多种关系的场景：
    /// 底座 BE1 → 套筒 PH100 → 接杆 TR100 → 镜架 LMR1 → 透镜；
    /// 底座上还装着叉式压块 CF125C → 松不脱螺丝；另有一个散件激光光源。台面改成 1500×1000。
    /// </summary>
    private static Workshop BuildWorkshop()
    {
        var scene = new Scene();
        scene.Table = TableSpec.Default.WithSize(1500, 1000);

        var b = AddPart(scene, "BE1", 110, -45);
        var h = AddPart(scene, "PH100", 110, -45, b);
        var p = AddPart(scene, "TR100", 0, 0, h);
        var m = AddPart(scene, "LMR1", 0, 0, p);
        var lens = AddOptic(scene, "lens");
        AssemblyRules.MountOptic(lens, m);

        // 接杆插入深度取可调范围中点（先解析出范围），避免落在钳制边界上。
        var postState = AssemblyResolver.Resolve(scene).Part(p.Id)!;
        p.Params.Set("slide", Math.Round((postState.SlideMin + postState.SlideMax) / 2d, 3));

        // 压块（出厂自带松不脱螺丝）装到底座上，螺丝挂在压块下面。
        var clamp = PartLibrary.CreateWithAttachments("CF125C", scene);
        clamp.Pos = new Vector3(110, -45, 0);
        clamp.ParentId = b.Id;
        scene.AddPart(clamp);
        var screw = scene.ChildrenOf(clamp.Id).Single();

        // 散件光学件：还没装进镜架，单独躺在桌面上。
        var laser = AddOptic(scene, "laser");
        laser.Pos = new Vector3(-240, 130, 0);
        laser.Yaw = 12.5;

        // 归一化派生量（解析器会回写已装光学件的位置 / 接杆插入深度），让基线是解析后的稳定状态。
        AssemblyResolver.Resolve(scene);
        return new Workshop(scene, b, h, p, m, lens, clamp, screw);
    }

    /// <summary>两条同轴（等高）的装配体：套筒 PH100 → 接杆 TR100 → 镜架 LMR1 → 透镜，沿 X 摆开。</summary>
    private static (Scene Scene, Part[] Roots, Part[] Posts, OpticalElement[] Optics) BuildTwoCoaxialRigs()
    {
        var scene = new Scene();
        var roots = new Part[2];
        var posts = new Part[2];
        var optics = new OpticalElement[2];
        for (int i = 0; i < 2; i++)
        {
            float x = i == 0 ? -120f : 120f;
            var holder = AddPart(scene, "PH100", x);
            var post = AddPart(scene, "TR100", 0, 0, holder);
            var mount = AddPart(scene, "LMR1", 0, 0, post);
            var lens = AddOptic(scene, "lens");
            AssemblyRules.MountOptic(lens, mount);
            roots[i] = holder;
            posts[i] = post;
            optics[i] = lens;
        }
        AssemblyResolver.AlignAxis(scene, 150);
        AssemblyResolver.Resolve(scene);
        return (scene, roots, posts, optics);
    }

    // ── 场景完整指纹 ──────────────────────────────────────────────────────────

    private static string Q(string? value) =>
        value is null ? "<null>" : "\"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

    private static string F(float value) => value.ToString("R", Inv);
    private static string D(double value) => value.ToString("R", Inv);

    private static string DescribeParams(ParamBag bag)
    {
        var sb = new StringBuilder();
        foreach (var kv in bag.ToDictionary().OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            sb.Append(Q(kv.Key)).Append('=');
            switch (kv.Value)
            {
                case double d: sb.Append("double:").Append(D(d)); break;
                case int i: sb.Append("int:").Append(i.ToString(Inv)); break;
                case bool b: sb.Append("bool:").Append(b ? "true" : "false"); break;
                case string s: sb.Append("string:").Append(Q(s)); break;
                default: sb.Append("other:").Append(kv.Value); break;
            }
            sb.Append(';');
        }
        return sb.ToString();
    }

    private static string DescribeTable(TableSpec t) =>
        $"{F(t.SizeX)},{F(t.SizeY)},{F(t.Thickness)},{F(t.HolePitch)},{F(t.HoleDiameter)}";

    /// <summary>
    /// 场景的完整指纹：台面全部字段 + 元件 / 零件的顺序、全部字段、全部参数（键排序、带运行时类型与 "R" 往返格式）、
    /// 父子关系 ParentId、挂载关系 MountPartId。任何一处不一致都会被 AssertSceneEqual 打印出来。
    /// </summary>
    private static string Describe(Scene scene)
    {
        var sb = new StringBuilder();
        sb.Append("table[").Append(DescribeTable(scene.Table)).Append("]\n");

        sb.Append("elements[").Append(scene.Elements.Count).Append("]\n");
        for (int i = 0; i < scene.Elements.Count; i++)
        {
            var e = scene.Elements[i];
            sb.Append("  #").Append(i).Append(' ')
              .Append("id=").Append(Q(e.Id))
              .Append(" type=").Append(e.Type)
              .Append(" name=").Append(Q(e.Name))
              .Append(" pos=").Append(F(e.Pos.X)).Append(',').Append(F(e.Pos.Y)).Append(',').Append(F(e.Pos.Z))
              .Append(" yaw=").Append(D(e.Yaw))
              .Append(" pitch=").Append(D(e.Pitch))
              .Append(" roll=").Append(D(e.Roll))
              .Append(" visible=").Append(e.Visible)
              .Append(" faceBase=").Append(e.FaceBase)
              .Append(" mount=").Append(Q(e.MountPartId))
              .Append(" params{").Append(DescribeParams(e.Params)).Append("}\n");
        }

        sb.Append("parts[").Append(scene.Parts.Count).Append("]\n");
        for (int i = 0; i < scene.Parts.Count; i++)
        {
            var p = scene.Parts[i];
            sb.Append("  #").Append(i).Append(' ')
              .Append("id=").Append(Q(p.Id))
              .Append(" kind=").Append(p.Kind)
              .Append(" model=").Append(Q(p.ModelKey))
              .Append(" name=").Append(Q(p.Name))
              .Append(" pos=").Append(F(p.Pos.X)).Append(',').Append(F(p.Pos.Y)).Append(',').Append(F(p.Pos.Z))
              .Append(" parent=").Append(Q(p.ParentId))
              .Append(" visible=").Append(p.Visible)
              .Append(" params{").Append(DescribeParams(p.Params)).Append("}\n");
        }
        return sb.ToString();
    }

    private static void AssertSceneEqual(string expected, Scene actual, string? context = null)
    {
        string got = Describe(actual);
        Assert.True(string.Equals(expected, got, StringComparison.Ordinal),
            (context is null ? "" : context + "\n") + "场景应与快照完全一致。\n--- 期望 ---\n" + expected +
            "\n--- 实际 ---\n" + got);
    }

    private static void AssertResolves(Scene scene)
    {
        var resolved = AssemblyResolver.Resolve(scene);
        Assert.NotNull(resolved);
        Assert.NotNull(resolved.TraceScene);
    }

    // ── 基本语义 ──────────────────────────────────────────────────────────────

    [Fact]
    public void NewHistory_IsEmpty_DefaultCapacity100_AndUndoRedoAreNoOps()
    {
        var w = BuildWorkshop();
        var scene = w.Scene;
        var before = Describe(scene);
        var history = new SceneHistory();

        Assert.Equal(100, SceneHistory.DefaultCapacity);
        Assert.Equal(100, history.Capacity);
        Assert.Equal(0, history.Count);
        Assert.False(history.CanUndo);
        Assert.False(history.CanRedo);

        // 空历史：Undo / Redo 都返回 false 且不改场景。
        Assert.False(history.Undo(scene));
        Assert.False(history.Redo(scene));
        AssertSceneEqual(before, scene);

        // 容量下限与空参数校验。
        Assert.Throws<ArgumentOutOfRangeException>(() => new SceneHistory(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SceneHistory(-5));
        Assert.Throws<ArgumentNullException>(() => history.Push(null!));
        Assert.Throws<ArgumentNullException>(() => history.Undo(null!));
        Assert.Throws<ArgumentNullException>(() => history.Redo(null!));
    }

    [Fact]
    public void Push_ThenUndo_ThenRedo_RoundTripsExactly_InPlace()
    {
        var w = BuildWorkshop();
        var scene = w.Scene;
        var history = new SceneHistory();

        history.Push(scene);                       // 基线 S0
        var f0 = Describe(scene);
        double fDefault = w.Lens.GetDouble("f");
        Assert.Equal(0, history.Count);
        Assert.False(history.CanUndo);
        Assert.False(history.CanRedo);

        // 一次真实改动：换镜架型号 + 改焦距。
        w.Mount.ModelKey = "LMR2";
        w.Lens.Params.Set("f", 250d);
        var f1 = Describe(scene);
        Assert.NotEqual(f0, f1);

        history.Push(scene);                       // S1
        AssertSceneEqual(f1, scene, "Push 只读：Push 本身不能改动场景");
        Assert.Equal(1, history.Count);
        Assert.True(history.CanUndo);
        Assert.False(history.CanRedo);

        var elementsList = scene.Elements;
        var partsList = scene.Parts;

        // Undo：就地还原进同一个 Scene 实例（两个列表对象本身也保留），内容回到 S0。
        Assert.True(history.Undo(scene));
        Assert.Same(elementsList, scene.Elements);
        Assert.Same(partsList, scene.Parts);
        AssertSceneEqual(f0, scene, "Push S1 后 Undo 应回到 S0");
        Assert.Equal("LMR1", scene.FindPart(w.Mount.Id)!.ModelKey);
        Assert.Equal(fDefault, scene.FindById(w.Lens.Id)!.GetDouble("f"));
        Assert.Equal(0, history.Count);
        Assert.False(history.CanUndo);
        Assert.True(history.CanRedo);

        // 已到最初：再 Undo 返回 false，场景不动。
        Assert.False(history.Undo(scene));
        AssertSceneEqual(f0, scene);
        Assert.Equal(0, history.Count);
        AssertResolves(scene);

        // Redo：回到 S1。
        Assert.True(history.Redo(scene));
        AssertSceneEqual(f1, scene, "Undo 后 Redo 应回到 S1");
        Assert.Equal("LMR2", scene.FindPart(w.Mount.Id)!.ModelKey);
        Assert.Equal(250d, scene.FindById(w.Lens.Id)!.GetDouble("f"));
        Assert.Equal(1, history.Count);
        Assert.True(history.CanUndo);
        Assert.False(history.CanRedo);

        // 已到最后：再 Redo 返回 false，场景不动。
        Assert.False(history.Redo(scene));
        AssertSceneEqual(f1, scene);
        AssertResolves(scene);
    }

    [Fact]
    public void ManyPushes_StepwiseUndoToStart_AndRedoToEnd_VisitsEveryState()
    {
        var w = BuildWorkshop();
        var scene = w.Scene;
        var history = new SceneHistory();
        history.Push(scene);                       // S0
        var states = new List<string> { Describe(scene) };

        void Record(Action change)
        {
            change();
            var next = Describe(scene);
            Assert.NotEqual(states[^1], next);
            states.Add(next);
            history.Push(scene);
            Assert.Equal(states.Count - 1, history.Count);
        }

        Record(() => w.Base.Pos = new Vector3(-300, 210, 0));                // 1 移动底座
        Record(() => w.Mount.ModelKey = "LMR2");                             // 2 换型号
        Record(() => w.Lens.Params.Set("f", 200d));                          // 3 改参数
        Record(() => w.Post.Params.Set("slide", w.Post.GetDouble("slide") - 3d)); // 4 调接杆
        Record(() => w.Holder.Params.Set("locked", true));                   // 5 锁紧支架
        Record(() => w.Clamp.Params.Set("angle", 30d));                      // 6 转压块
        Assert.Equal(6, history.Count);
        Assert.True(history.CanUndo);
        Assert.False(history.CanRedo);

        // 逐步 Undo 到最初：每一步都要精确回到 states[i-1]，且 Count / CanUndo / CanRedo 正确。
        for (int i = states.Count - 1; i >= 1; i--)
        {
            Assert.True(history.Undo(scene));
            AssertSceneEqual(states[i - 1], scene, $"第 {i} 次 Undo 应回到第 {i - 1} 个状态");
            Assert.Equal(i - 1, history.Count);
            Assert.Equal(i > 1, history.CanUndo);
            Assert.True(history.CanRedo);
            // 注意：Resolve 会回写派生量（已装光学件 Pos / 接杆 slide），所以只在下一步会被快照整体覆盖前做解析检查。
            if (i > 1) AssertResolves(scene);
        }
        Assert.False(history.Undo(scene));
        Assert.Equal(0, history.Count);
        Assert.False(history.CanUndo);
        AssertSceneEqual(states[0], scene);
        AssertResolves(scene);

        // 再逐步 Redo 到最后：每一步都要精确回到 states[i]。
        for (int i = 1; i < states.Count; i++)
        {
            Assert.True(history.Redo(scene));
            AssertSceneEqual(states[i], scene, $"第 {i} 次 Redo 应回到第 {i} 个状态");
            Assert.Equal(i, history.Count);
            Assert.True(history.CanUndo);
            Assert.Equal(i < states.Count - 1, history.CanRedo);
            if (i < states.Count - 1) AssertResolves(scene);
        }
        Assert.False(history.Redo(scene));
        Assert.Equal(states.Count - 1, history.Count);
        Assert.False(history.CanRedo);
        AssertSceneEqual(states[^1], scene);
        AssertResolves(scene);
    }

    // ── 各类操作的可逆性 ──────────────────────────────────────────────────────

    [Theory]
    [InlineData("base")]
    [InlineData("holder")]
    [InlineData("post")]
    [InlineData("mount")]
    [InlineData("clamp")]
    [InlineData("screw")]
    public void RemovePart_Undo_RestoresPartAndEveryRelationship(string which)
    {
        var w = BuildWorkshop();
        var scene = w.Scene;
        var target = which switch
        {
            "base" => w.Base,
            "holder" => w.Holder,
            "post" => w.Post,
            "mount" => w.Mount,
            "clamp" => w.Clamp,
            "screw" => w.Screw,
            _ => throw new ArgumentOutOfRangeException(nameof(which)),
        };

        var resolved = AssemblyResolver.Resolve(scene);   // 与真实删除一样：先解析，再 RemovePart
        var history = new SceneHistory();
        history.Push(scene);
        var before = Describe(scene);
        int beforeCount = scene.Parts.Count;
        string? parentBefore = target.ParentId;
        string? lensMountBefore = w.Lens.MountPartId;
        var lensPosBefore = w.Lens.Pos;
        var childrenBefore = scene.Parts
            .Where(p => p.ParentId == target.Id)
            .ToDictionary(p => p.Id, p => p.ParentId!);

        // 真实删除入口：回填坐标 + 脱离 + 删除。
        Assert.True(AssemblyResolver.RemovePart(scene, resolved, target.Id));
        Assert.Null(scene.FindPart(target.Id));
        Assert.Equal(beforeCount - 1, scene.Parts.Count);
        foreach (var childId in childrenBefore.Keys)
            Assert.Null(scene.FindPart(childId)!.ParentId);
        if (which == "mount") Assert.Null(scene.FindById(w.Lens.Id)!.MountPartId);
        var after = Describe(scene);
        Assert.NotEqual(before, after);

        history.Push(scene);
        Assert.Equal(1, history.Count);

        Assert.True(history.Undo(scene));
        AssertSceneEqual(before, scene, $"删除 {which} 后撤销");
        var restored = scene.FindPart(target.Id);
        Assert.NotNull(restored);
        Assert.Equal(parentBefore, restored.ParentId);
        Assert.Equal(beforeCount, scene.Parts.Count);
        foreach (var (childId, parentId) in childrenBefore)
            Assert.Equal(parentId, scene.FindPart(childId)!.ParentId);
        var lensRestored = scene.FindById(w.Lens.Id)!;
        Assert.Equal(lensMountBefore, lensRestored.MountPartId);
        Assert.Equal(lensPosBefore, lensRestored.Pos);
        AssertResolves(scene);

        Assert.True(history.Redo(scene));
        AssertSceneEqual(after, scene, $"重做删除 {which}");
        Assert.Null(scene.FindPart(target.Id));
    }

    [Theory]
    [InlineData("holder")]
    [InlineData("post")]
    [InlineData("mount")]
    [InlineData("clamp")]
    [InlineData("screw")]
    public void DetachPart_Undo_RestoresParentAndPosition(string which)
    {
        var w = BuildWorkshop();
        var scene = w.Scene;
        var target = which switch
        {
            "holder" => w.Holder,
            "post" => w.Post,
            "mount" => w.Mount,
            "clamp" => w.Clamp,
            "screw" => w.Screw,
            _ => throw new ArgumentOutOfRangeException(nameof(which)),
        };

        var resolved = AssemblyResolver.Resolve(scene);
        var history = new SceneHistory();
        history.Push(scene);
        var before = Describe(scene);
        string? parentBefore = target.ParentId;
        Assert.NotNull(parentBefore);

        // 真实拆下入口：脱离父零件，桌面坐标回填为当前解析轴线（留在原地）。
        AssemblyResolver.DetachPart(scene, resolved, target.Id);
        Assert.Null(scene.FindPart(target.Id)!.ParentId);
        var after = Describe(scene);
        Assert.NotEqual(before, after);
        history.Push(scene);

        Assert.True(history.Undo(scene));
        AssertSceneEqual(before, scene, $"拆下 {which} 后撤销");
        Assert.Equal(parentBefore, scene.FindPart(target.Id)!.ParentId);
        AssertResolves(scene);

        Assert.True(history.Redo(scene));
        AssertSceneEqual(after, scene, $"重做拆下 {which}");
    }

    [Fact]
    public void UnmountOptic_Undo_RestoresMountAndPosition()
    {
        var w = BuildWorkshop();
        var scene = w.Scene;
        var lensId = w.Lens.Id;
        var mountId = w.Mount.Id;

        // LMR1 的锁紧环默认拧紧，先松开（真实 API），让「拆下光学件」是一个可逆的真实操作。
        Assert.True(PartAdjustments.TryGet(w.Mount, "ring", out var ring));
        PartAdjustments.Nudge(w.Mount, ring, 1);
        var resolved = AssemblyResolver.Resolve(scene);

        var history = new SceneHistory();
        history.Push(scene);
        var before = Describe(scene);
        var posBefore = w.Lens.Pos;

        Assert.True(AssemblyResolver.UnmountOptic(scene, resolved, lensId));
        Assert.Null(w.Lens.MountPartId);
        var after = Describe(scene);
        Assert.NotEqual(before, after);
        history.Push(scene);

        Assert.True(history.Undo(scene));
        AssertSceneEqual(before, scene, "从镜架拆下光学件后撤销");
        var restored = scene.FindById(lensId)!;
        Assert.Equal(mountId, restored.MountPartId);
        Assert.Equal(posBefore, restored.Pos);
        var restoredMount = scene.FindPart(mountId)!;                  // 松开的锁紧环参数（在镜架零件上）也回到那一刻
        Assert.True(restoredMount.Params.Contains("ringLocked"));
        Assert.False(restoredMount.GetBool("ringLocked", true));
        AssertResolves(scene);

        Assert.True(history.Redo(scene));
        AssertSceneEqual(after, scene, "重做拆下光学件");
        Assert.Null(scene.FindById(lensId)!.MountPartId);
    }

    [Fact]
    public void ClearScene_Undo_RestoresElementsPartsAndTable_Exactly()
    {
        var w = BuildWorkshop();
        var scene = w.Scene;
        var history = new SceneHistory();
        history.Push(scene);
        var before = Describe(scene);
        int elementCount = scene.Elements.Count;
        int partCount = scene.Parts.Count;

        // 清空场景（界面「清空」按钮的 Core 动作就是清空两个列表）。
        scene.Elements.Clear();
        scene.Parts.Clear();
        var emptied = Describe(scene);
        Assert.NotEqual(before, emptied);
        history.Push(scene);
        Assert.Equal(1, history.Count);
        Assert.Empty(scene.Elements);
        Assert.Empty(scene.Parts);

        Assert.True(history.Undo(scene));
        AssertSceneEqual(before, scene, "清空场景后撤销");
        Assert.Equal(elementCount, scene.Elements.Count);
        Assert.Equal(partCount, scene.Parts.Count);
        var resolved = AssemblyResolver.Resolve(scene);
        Assert.True(resolved.Optic(w.Lens.Id)!.Traced);               // 装配链恢复，光学件重新参与追迹
        Assert.Equal(1500f, scene.Table.SizeX);                       // 台面规格也回来

        Assert.True(history.Redo(scene));
        AssertSceneEqual(emptied, scene, "重做清空");
        Assert.Empty(scene.Elements);
        Assert.Empty(scene.Parts);
    }

    [Fact]
    public void ChangeModelKey_Undo_RestoresModelAndResolvedGeometry()
    {
        var w = BuildWorkshop();
        var scene = w.Scene;
        var mountId = w.Mount.Id;
        var lensId = w.Lens.Id;
        var zBefore = AssemblyResolver.Resolve(scene).Optic(lensId)!.Pos.Z;

        var history = new SceneHistory();
        history.Push(scene);
        var before = Describe(scene);

        // 换型号：与界面 TryChangePartModel 一样直接改零件的 ModelKey。
        w.Mount.ModelKey = "KM100";
        Assert.Equal("KM100", scene.FindPart(mountId)!.ModelKey);
        var after = Describe(scene);
        Assert.NotEqual(before, after);
        history.Push(scene);

        Assert.True(history.Undo(scene));
        AssertSceneEqual(before, scene, "换镜架型号后撤销");
        Assert.Equal("LMR1", scene.FindPart(mountId)!.ModelKey);
        var resolved = AssemblyResolver.Resolve(scene);
        Assert.True(resolved.Optic(lensId)!.Traced);
        Assert.Equal(zBefore, resolved.Optic(lensId)!.Pos.Z, 6);

        Assert.True(history.Redo(scene));
        AssertSceneEqual(after, scene, "重做换型号");
        Assert.Equal("KM100", scene.FindPart(mountId)!.ModelKey);
        AssertResolves(scene);
    }

    [Fact]
    public void CoaxialGroup_Ungroup_Undo_RestoresGroupMembershipAndLinkedFlag()
    {
        var (scene, roots, _, optics) = BuildTwoCoaxialRigs();
        var resolved = AssemblyResolver.Resolve(scene);
        Assert.Equal(2, CoaxialGroup.Group(scene, resolved, roots[0].Id));
        CoaxialGroup.SetLinked(scene, roots[0].Id, true);
        var gid = CoaxialGroup.GroupIdOf(scene, roots[0].Id);
        Assert.NotNull(gid);

        var history = new SceneHistory();
        history.Push(scene);
        var before = Describe(scene);

        // 解散同轴组：清掉组内所有根零件的 axisGroup（以及联动开关 axisLinked）。
        int ungrouped = CoaxialGroup.Ungroup(scene, roots[1].Id);
        Assert.Equal(2, ungrouped);
        Assert.Null(CoaxialGroup.GroupIdOf(scene, roots[0].Id));
        Assert.False(CoaxialGroup.IsLinked(scene, roots[0].Id));
        var after = Describe(scene);
        Assert.NotEqual(before, after);
        history.Push(scene);
        Assert.Equal(1, history.Count);

        Assert.True(history.Undo(scene));
        AssertSceneEqual(before, scene, "解散同轴组后撤销");
        Assert.Equal(gid, CoaxialGroup.GroupIdOf(scene, roots[0].Id));
        Assert.Equal(gid, CoaxialGroup.GroupIdOf(scene, roots[1].Id));
        Assert.Equal(gid, CoaxialGroup.GroupIdOf(scene, optics[1].Id));
        Assert.Equal(2, CoaxialGroup.RootsInGroup(scene, gid!).Count);
        Assert.True(CoaxialGroup.IsLinked(scene, roots[1].Id));
        AssertResolves(scene);

        Assert.True(history.Redo(scene));
        AssertSceneEqual(after, scene, "重做解散同轴组");
        Assert.Null(CoaxialGroup.GroupIdOf(scene, roots[0].Id));
    }

    [Fact]
    public void MoveRootPart_Undo_Redo_RestoresExactPosition()
    {
        var w = BuildWorkshop();
        var scene = w.Scene;
        var history = new SceneHistory();
        history.Push(scene);
        var before = Describe(scene);
        var pos0 = w.Base.Pos;

        // 拖动根零件：与界面拖动一样直接改 Pos（桌面上 XY）。
        w.Base.Pos = new Vector3(-320.5f, 210.25f, 0f);
        var after = Describe(scene);
        Assert.NotEqual(before, after);
        history.Push(scene);

        Assert.True(history.Undo(scene));
        AssertSceneEqual(before, scene, "移动底座后撤销");
        Assert.Equal(pos0, scene.FindPart(w.Base.Id)!.Pos);
        AssertResolves(scene);

        Assert.True(history.Redo(scene));
        AssertSceneEqual(after, scene, "重做移动底座");
        Assert.Equal(new Vector3(-320.5f, 210.25f, 0f), scene.FindPart(w.Base.Id)!.Pos);
    }

    [Fact]
    public void CoaxialGroupRotate_Undo_RestoresAllMembersPositionsAndYaws()
    {
        var (scene, roots, _, optics) = BuildTwoCoaxialRigs();
        Assert.Equal(2, CoaxialGroup.Group(scene, AssemblyResolver.Resolve(scene), roots[0].Id));
        var resolved = AssemblyResolver.Resolve(scene);
        var history = new SceneHistory();
        history.Push(scene);
        var before = Describe(scene);
        var rootPosBefore = roots.ToDictionary(r => r.Id, r => r.Pos);
        var opticYawBefore = optics.ToDictionary(o => o.Id, o => o.Yaw);

        // 真实 API：整组绕支点旋转 12.5°（改其它成员根零件 Pos、组内镜架 yaw、光学件 yaw）。
        Assert.True(CoaxialGroup.Rotate(scene, resolved, roots[0].Id, 12.5, out var reason), reason);
        var after = Describe(scene);
        Assert.NotEqual(before, after);
        Assert.NotEqual(opticYawBefore[optics[0].Id], optics[0].Yaw);
        Assert.NotEqual(rootPosBefore[roots[1].Id], roots[1].Pos);
        history.Push(scene);

        Assert.True(history.Undo(scene));
        AssertSceneEqual(before, scene, "同轴组整组旋转后撤销");
        foreach (var r in roots)
            Assert.Equal(rootPosBefore[r.Id], scene.FindPart(r.Id)!.Pos);
        foreach (var o in optics)
            Assert.Equal(opticYawBefore[o.Id], scene.FindById(o.Id)!.Yaw);
        Assert.NotNull(CoaxialGroup.GroupIdOf(scene, roots[0].Id));
        AssertResolves(scene);

        Assert.True(history.Redo(scene));
        AssertSceneEqual(after, scene, "重做同轴组整组旋转");
    }

    [Fact]
    public void ChangeElementAndPartParams_Undo_RestoresEveryFieldAndRedoReapplies()
    {
        var w = BuildWorkshop();
        var scene = w.Scene;
        double f0 = w.Lens.GetDouble("f");
        double diameter0 = w.Lens.GetDouble("diameter");
        string name0 = w.Lens.Name;
        double yaw0 = w.Lens.Yaw;
        double slide0 = w.Post.GetDouble("slide");
        double mountYaw0 = w.Mount.GetDouble("yaw");
        string lensId = w.Lens.Id;
        string postId = w.Post.Id;
        string mountId = w.Mount.Id;
        string holderId = w.Holder.Id;
        string screwId = w.Screw.Id;

        var history = new SceneHistory();
        history.Push(scene);
        var before = Describe(scene);

        // 改参数：元件参数 / 字段、零件参数、锁紧开关、螺丝固定开关。
        w.Lens.Params.Set("f", 275.5);
        w.Lens.Params.Set("diameter", 30.0);
        w.Lens.Name = "成像透镜";
        w.Lens.Yaw = 12.5;
        w.Post.Params.Set("slide", slide0 - 2.5);
        w.Mount.Params.Set("yaw", 7.5);
        w.Holder.Params.Set("locked", true);
        w.Screw.Params.Set("fixed", true);
        var after = Describe(scene);
        Assert.NotEqual(before, after);
        history.Push(scene);

        Assert.True(history.Undo(scene));
        AssertSceneEqual(before, scene, "改参数后撤销");
        var lens = scene.FindById(lensId)!;
        Assert.Equal(f0, lens.GetDouble("f"));
        Assert.Equal(diameter0, lens.GetDouble("diameter"));
        Assert.Equal(name0, lens.Name);
        Assert.Equal(yaw0, lens.Yaw);
        Assert.Equal(slide0, scene.FindPart(postId)!.GetDouble("slide"));
        Assert.Equal(mountYaw0, scene.FindPart(mountId)!.GetDouble("yaw"));
        Assert.False(scene.FindPart(holderId)!.Params.Contains("locked"));   // 回到“没设过”而不是留下默认值
        Assert.False(scene.FindPart(screwId)!.GetBool("fixed", true));
        AssertResolves(scene);

        Assert.True(history.Redo(scene));
        AssertSceneEqual(after, scene, "重做改参数");
        Assert.Equal(275.5, scene.FindById(lensId)!.GetDouble("f"));
        Assert.Equal(30.0, scene.FindById(lensId)!.GetDouble("diameter"));
        Assert.Equal("成像透镜", scene.FindById(lensId)!.Name);
        Assert.True(scene.FindPart(holderId)!.GetBool("locked"));
    }

    [Fact]
    public void ChangeTableSpec_Undo_RestoresAllFiveTableFields()
    {
        var w = BuildWorkshop();
        var scene = w.Scene;
        var history = new SceneHistory();
        history.Push(scene);
        var before = Describe(scene);
        Assert.Equal(1500f, scene.Table.SizeX);
        Assert.Equal(1000f, scene.Table.SizeY);

        scene.Table = new TableSpec(900f, 700f, 20f, 30f, 8.25f);
        var after = Describe(scene);
        Assert.NotEqual(before, after);
        history.Push(scene);

        Assert.True(history.Undo(scene));
        AssertSceneEqual(before, scene, "改台面规格后撤销");
        Assert.Equal(TableSpec.Default.WithSize(1500, 1000), scene.Table);

        Assert.True(history.Redo(scene));
        AssertSceneEqual(after, scene);
        Assert.Equal(new TableSpec(900f, 700f, 20f, 30f, 8.25f), scene.Table);
    }

    // ── 螺丝微调：六个连续参数逐一覆盖 ────────────────────────────────────────

    [Theory]
    [InlineData("adjPitch", "KM100", null, "pitch", 3)]
    [InlineData("adjYaw", "KM100", null, "yaw", -2)]
    [InlineData("adjX", "LMR1", "DT12XY", "x", 4)]
    [InlineData("adjY", "LMR1", "DT12XY", "y", -3)]
    [InlineData("adjX", "K5X1", null, "x", 2)]
    [InlineData("adjY", "K5X1", null, "y", -4)]
    [InlineData("adjAxial", "K5X1", null, "z", 2)]
    [InlineData("adjAxial", "SM1L15", null, "focus", 3)]
    [InlineData("adjRot", "LMR1", "RP005", "rot", 5)]
    public void ScrewAdjustment_Undo_RestoresParam_AndRedoReapplies(
        string paramKey, string mountKey, string? baseKey, string role, int steps)
    {
        var scene = new Scene();
        Part? basePart = baseKey is null ? null : AddPart(scene, baseKey, 40, -20);
        var holder = AddPart(scene, "PH100", 40, -20, basePart);
        var post = AddPart(scene, "TR100", 0, 0, holder);
        var mount = AddPart(scene, mountKey, 0, 0, post);
        var optic = AddOptic(scene, "lens");
        AssemblyRules.MountOptic(optic, mount);

        var postState = AssemblyResolver.Resolve(scene).Part(post.Id)!;
        post.Params.Set("slide", Math.Round((postState.SlideMin + postState.SlideMax) / 2d, 3));
        AssemblyResolver.Resolve(scene);   // 归一化派生位置

        AdjustmentDef def;
        Part target;
        if (basePart is not null && PartAdjustments.TryGet(basePart, role, out var baseDef))
        {
            target = basePart;
            def = baseDef;
        }
        else
        {
            Assert.True(PartAdjustments.TryGet(mount, role, out var mountDef), $"{mountKey} 上应有角色为 {role} 的可调件");
            target = mount;
            def = mountDef;
        }
        Assert.Equal(paramKey, def.ParamKey);
        Assert.False(target.Params.Contains(paramKey), "微调前该调节参数不应已被显式写入");

        var history = new SceneHistory();
        history.Push(scene);
        var before = Describe(scene);
        double v0 = PartAdjustments.Value(target, def);

        // 真实 API：拧动螺丝（步进 + 钳制 + 写参数）。
        double v1 = PartAdjustments.Nudge(target, def, steps);
        Assert.NotEqual(v0, v1);
        Assert.True(target.Params.Contains(paramKey));
        Assert.Equal(v1, target.GetDouble(paramKey));
        var after = Describe(scene);
        Assert.NotEqual(before, after);
        history.Push(scene);
        Assert.Equal(1, history.Count);

        Assert.True(history.Undo(scene));
        AssertSceneEqual(before, scene, $"{paramKey}（{mountKey}/{role}）微调后撤销");
        var restoredTarget = scene.FindPart(target.Id)!;
        Assert.False(restoredTarget.Params.Contains(paramKey), "撤销后该调节参数应回到未设置状态，不能留下默认值");
        Assert.Equal(v0, PartAdjustments.Value(restoredTarget, def), 12);
        AssertResolves(scene);

        Assert.True(history.Redo(scene));
        AssertSceneEqual(after, scene, $"{paramKey}（{mountKey}/{role}）重做");
        var redoneTarget = scene.FindPart(target.Id)!;
        Assert.True(redoneTarget.Params.Contains(paramKey));
        Assert.Equal(v1, redoneTarget.GetDouble(paramKey));
        AssertResolves(scene);
    }

    // ── 容量上限 ──────────────────────────────────────────────────────────────

    [Fact]
    public void Capacity_DropsOldestStates_AndCanUndoStaysCorrect()
    {
        var w = BuildWorkshop();
        var scene = w.Scene;
        var lensId = w.Lens.Id;
        double f0 = w.Lens.GetDouble("f");
        var history = new SceneHistory(capacity: 3);
        Assert.Equal(3, history.Capacity);

        history.Push(scene);                       // S0
        var states = new List<string> { Describe(scene) };
        for (int i = 1; i <= 4; i++)
        {
            w.Lens.Params.Set("f", f0 + 25d * i);
            states.Add(Describe(scene));           // S1..S4
            history.Push(scene);
        }

        // 共推入 5 个状态（S0..S4），容量 3 → 最旧的 S0、S1 被丢弃，只剩 S2,S3,S4，当前位置 S4。
        Assert.Equal(2, history.Count);
        Assert.True(history.CanUndo);
        Assert.False(history.CanRedo);

        Assert.True(history.Undo(scene));
        AssertSceneEqual(states[3], scene, "第一次 Undo 到 S3");
        Assert.Equal(1, history.Count);
        Assert.True(history.CanUndo);
        Assert.True(history.CanRedo);
        Assert.Equal(f0 + 75d, scene.FindById(lensId)!.GetDouble("f"));

        Assert.True(history.Undo(scene));
        AssertSceneEqual(states[2], scene, "第二次 Undo 到 S2（调整后的最旧状态）");
        Assert.Equal(0, history.Count);
        Assert.False(history.CanUndo);              // S0 / S1 已被丢弃，无法再退
        Assert.True(history.CanRedo);
        Assert.Equal(f0 + 50d, scene.FindById(lensId)!.GetDouble("f"));

        Assert.False(history.Undo(scene));
        AssertSceneEqual(states[2], scene);

        Assert.True(history.Redo(scene));
        AssertSceneEqual(states[3], scene);
        Assert.Equal(1, history.Count);
        Assert.True(history.Redo(scene));
        AssertSceneEqual(states[4], scene);
        Assert.Equal(2, history.Count);
        Assert.False(history.CanRedo);
        Assert.False(history.Redo(scene));
        AssertSceneEqual(states[4], scene);
    }

    [Fact]
    public void CapacityOne_KeepsOnlyLatestState_NoUndoOrRedo()
    {
        var w = BuildWorkshop();
        var scene = w.Scene;
        var history = new SceneHistory(1);
        history.Push(scene);
        w.Lens.Params.Set("f", 180d);
        var latest = Describe(scene);
        history.Push(scene);

        Assert.Equal(0, history.Count);
        Assert.False(history.CanUndo);
        Assert.False(history.CanRedo);
        Assert.False(history.Undo(scene));
        Assert.False(history.Redo(scene));
        AssertSceneEqual(latest, scene);
    }

    // ── Clear ─────────────────────────────────────────────────────────────────

    [Fact]
    public void Clear_EmptiesBothStacks_AndHistoryIsReusable()
    {
        var w = BuildWorkshop();
        var scene = w.Scene;
        var lensId = w.Lens.Id;
        double f0 = w.Lens.GetDouble("f");
        var history = new SceneHistory();
        history.Push(scene);                                       // S0
        w.Lens.Params.Set("f", f0 + 30d);
        history.Push(scene);                                       // S1
        w.Lens.Params.Set("f", f0 + 60d);
        history.Push(scene);                                       // S2
        Assert.True(history.Undo(scene));                          // 回到 S1，S2 在 redo 尾巴里
        Assert.Equal(1, history.Count);
        Assert.True(history.CanUndo);
        Assert.True(history.CanRedo);

        history.Clear();
        Assert.Equal(0, history.Count);
        Assert.False(history.CanUndo);
        Assert.False(history.CanRedo);
        var kept = Describe(scene);
        Assert.False(history.Undo(scene));                         // 清空后 Undo / Redo 都无效，且不改场景
        Assert.False(history.Redo(scene));
        AssertSceneEqual(kept, scene, "Clear 不应修改场景，之后的 Undo / Redo 也不应");

        // 清空后历史重新可用：从当前场景重新起栈。
        var live = scene.FindById(lensId)!;
        live.Params.Set("f", 400d);
        var s400 = Describe(scene);
        history.Push(scene);
        Assert.Equal(0, history.Count);
        Assert.False(history.CanUndo);
        Assert.False(history.CanRedo);

        live.Params.Set("f", 450d);
        var s450 = Describe(scene);
        history.Push(scene);
        Assert.Equal(1, history.Count);
        Assert.True(history.CanUndo);
        Assert.True(history.Undo(scene));
        AssertSceneEqual(s400, scene);
        Assert.Equal(0, history.Count);
        Assert.False(history.CanUndo);
        Assert.True(history.CanRedo);
        Assert.True(history.Redo(scene));
        AssertSceneEqual(s450, scene);
    }

    // ── 合并（coalesceKey）────────────────────────────────────────────────────

    [Fact]
    public void Coalesce_SameKeyRepeatedly_CountsAsOneStep_AndKeepsLatestState()
    {
        var w = BuildWorkshop();
        var scene = w.Scene;
        var lensId = w.Lens.Id;
        double f0 = w.Lens.GetDouble("f");
        var history = new SceneHistory();
        history.Push(scene);
        var baseline = Describe(scene);

        // 模拟拖动滑块：连续改 10 次焦距，每次都用同一个 key Push。
        for (int i = 1; i <= 10; i++)
        {
            w.Lens.Params.Set("f", f0 + 5d * i);
            history.Push(scene, "lens.f");
            Assert.Equal(1, history.Count);                        // 始终只占一步
            Assert.True(history.CanUndo);
            Assert.False(history.CanRedo);
        }
        var dragged = Describe(scene);
        Assert.Equal(f0 + 50d, w.Lens.GetDouble("f"));             // 栈顶保存的是最后一次的值
        Assert.Equal(1, history.Count);

        Assert.True(history.Undo(scene));
        AssertSceneEqual(baseline, scene, "连续同 key 的 10 次 Push 只算一步，应一步退回拖动前");
        Assert.Equal(f0, scene.FindById(lensId)!.GetDouble("f"));
        Assert.Equal(0, history.Count);
        Assert.False(history.CanUndo);
        Assert.True(history.CanRedo);

        Assert.True(history.Redo(scene));
        AssertSceneEqual(dragged, scene, "重做应直接回到连续调整的最后状态");
        Assert.Equal(f0 + 50d, scene.FindById(lensId)!.GetDouble("f"));
        Assert.Equal(1, history.Count);
        Assert.False(history.CanRedo);
    }

    [Fact]
    public void Coalesce_DifferentKeys_OrNoKey_EachCountAsTheirOwnStep()
    {
        var w = BuildWorkshop();
        var scene = w.Scene;
        var lensId = w.Lens.Id;
        double f0 = w.Lens.GetDouble("f");
        var history = new SceneHistory();
        history.Push(scene);

        void SetF(double value) => w.Lens.Params.Set("f", value);

        // 连续不带 key：不合并，各算一步。
        SetF(f0 + 1); history.Push(scene); Assert.Equal(1, history.Count);
        SetF(f0 + 2); history.Push(scene); Assert.Equal(2, history.Count);

        // 相同 key 连续：第一次追加，第二次替换栈顶（f0+3 被 f0+4 覆盖），步数不增。
        SetF(f0 + 3); history.Push(scene, "a"); Assert.Equal(3, history.Count);
        SetF(f0 + 4); history.Push(scene, "a"); Assert.Equal(3, history.Count);

        // 换成不同 key：新的一步。
        SetF(f0 + 5); history.Push(scene, "b"); Assert.Equal(4, history.Count);

        // 再换回 "a"：与上一次 key "b" 不同 → 新的一步。
        SetF(f0 + 6); history.Push(scene, "a"); Assert.Equal(5, history.Count);

        // 空串按“没有 key”处理：两次都不合并。
        SetF(f0 + 7); history.Push(scene, ""); Assert.Equal(6, history.Count);
        SetF(f0 + 8); history.Push(scene, ""); Assert.Equal(7, history.Count);

        // 最终栈（最旧 → 当前）：f0, +1, +2, +4（替换了 +3）, +5, +6, +7, +8。
        double[] expected = [f0, f0 + 1, f0 + 2, f0 + 4, f0 + 5, f0 + 6, f0 + 7, f0 + 8];
        Assert.Equal(expected.Length - 1, history.Count);
        for (int i = expected.Length - 1; i >= 1; i--)
        {
            Assert.Equal(i, history.Count);
            Assert.True(history.Undo(scene));
            Assert.Equal(expected[i - 1], scene.FindById(lensId)!.GetDouble("f"), 12);
            Assert.Equal(i - 1, history.Count);
        }
        Assert.False(history.Undo(scene));

        for (int i = 1; i < expected.Length; i++)
        {
            Assert.True(history.Redo(scene));
            Assert.Equal(expected[i], scene.FindById(lensId)!.GetDouble("f"), 12);
            Assert.Equal(i, history.Count);
        }
        Assert.False(history.Redo(scene));
    }

    [Fact]
    public void AfterUndo_SameCoalesceKey_StartsANewState_InsteadOfReplacingBaseline()
    {
        var w = BuildWorkshop();
        var scene = w.Scene;
        var lensId = w.Lens.Id;
        double f0 = w.Lens.GetDouble("f");
        var history = new SceneHistory();
        history.Push(scene);
        var baseline = Describe(scene);

        w.Lens.Params.Set("f", f0 + 20d);
        history.Push(scene, "drag");
        Assert.Equal(1, history.Count);
        var firstDrag = Describe(scene);
        Assert.True(history.Undo(scene));
        AssertSceneEqual(baseline, scene);
        Assert.Equal(0, history.Count);
        Assert.True(history.CanRedo);

        // Undo 之后继续拖动：旧 redo 尾巴被丢弃；同 key 也不能把基线当成“上一个状态”替换掉。
        var live = scene.FindById(lensId)!;
        live.Params.Set("f", f0 + 60d);
        var secondDrag = Describe(scene);
        history.Push(scene, "drag");
        Assert.Equal(1, history.Count);
        Assert.True(history.CanUndo);
        Assert.False(history.CanRedo);
        AssertSceneEqual(secondDrag, scene);

        Assert.True(history.Undo(scene));
        AssertSceneEqual(baseline, scene, "基线必须保留，不能被同 key 的 Push 替换");
        Assert.Equal(0, history.Count);
        Assert.False(history.CanUndo);

        Assert.True(history.Redo(scene));
        AssertSceneEqual(secondDrag, scene, "只能重做到新分支");
        Assert.False(history.CanRedo);
        Assert.NotEqual(firstDrag, Describe(scene));

        // Redo 之后同样重新计步：同 key 的新 Push 追加为新的一步，而不是替换当前状态。
        var liveAgain = scene.FindById(lensId)!;
        liveAgain.Params.Set("f", f0 + 90d);
        history.Push(scene, "drag");
        Assert.Equal(2, history.Count);
        Assert.True(history.Undo(scene));
        AssertSceneEqual(secondDrag, scene, "Redo 后同 key 的新 Push 应新增一步，撤销回到 Redo 出的状态");
        Assert.Equal(1, history.Count);
    }

    // ── 新 Push 丢弃 redo 尾巴 ────────────────────────────────────────────────

    [Fact]
    public void PushAfterUndo_DiscardsRedoTail()
    {
        var w = BuildWorkshop();
        var scene = w.Scene;
        var lensId = w.Lens.Id;
        double f0 = w.Lens.GetDouble("f");
        var history = new SceneHistory();
        history.Push(scene);
        var s0 = Describe(scene);
        w.Lens.Params.Set("f", f0 + 1d);
        history.Push(scene);
        var s1 = Describe(scene);
        w.Lens.Params.Set("f", f0 + 2d);
        history.Push(scene);
        var s2 = Describe(scene);
        Assert.Equal(2, history.Count);

        Assert.True(history.Undo(scene));             // 回到 s1；s2 成为 redo 尾巴
        AssertSceneEqual(s1, scene);
        Assert.True(history.CanRedo);
        Assert.Equal(1, history.Count);

        var live = scene.FindById(lensId)!;
        live.Params.Set("f", f0 + 3d);
        var branch = Describe(scene);
        history.Push(scene);                          // 从 s1 分叉：s2 被丢弃

        Assert.False(history.CanRedo);
        Assert.Equal(2, history.Count);
        Assert.True(history.CanUndo);

        Assert.True(history.Undo(scene));
        AssertSceneEqual(s1, scene);
        Assert.True(history.CanUndo);
        Assert.True(history.Undo(scene));
        AssertSceneEqual(s0, scene);
        Assert.False(history.CanUndo);

        // Redo 只能沿新分支走到 branch，旧的 s2 已不可达。
        Assert.True(history.Redo(scene));
        AssertSceneEqual(s1, scene);
        Assert.True(history.Redo(scene));
        AssertSceneEqual(branch, scene);
        Assert.False(history.CanRedo);
        Assert.False(history.Redo(scene));
        Assert.NotEqual(s2, Describe(scene));
        AssertSceneEqual(branch, scene);
    }

    // ── 无损与隔离 ────────────────────────────────────────────────────────────

    [Fact]
    public void Snapshot_PreservesParamRuntimeTypes_UnderscoreKeys_AndSpecialDoubles()
    {
        var scene = new Scene();
        var lens = ElementLibrary.Create("lens", scene);
        lens.Name = "自定义透镜";
        lens.Visible = false;
        lens.FaceBase = false;
        lens.Pos = new Vector3(12.345f, -67.89f, 101.125f);
        lens.Yaw = -37.125;
        lens.Pitch = 1.5;
        lens.Roll = -2.75;
        lens.Params.Set("intField", 42);                    // int 与 double 必须区分
        lens.Params.Set("doubleField", 1.25d);
        lens.Params.Set("boolField", true);
        lens.Params.Set("stringField", "保留原样 ✓");
        lens.Params.Set("_sessionScratch", 3.5d);          // 下划线开头的参数：SceneJson 会丢弃，快照不能丢
        lens.Params.Set("_flag", false);
        lens.Params.Set("tiny", double.Epsilon);
        lens.Params.Set("huge", double.MaxValue);
        lens.Params.Set("negZero", -0.0d);
        lens.Params.Set("notANumber", double.NaN);
        scene.Add(lens);

        var part = PartLibrary.Create("KM100", scene);
        part.Params.Set("intField", 7);
        part.Params.Set("_internal", "keep-me");
        scene.AddPart(part);

        var history = new SceneHistory();
        history.Push(scene);
        var before = Describe(scene);

        // 把值改乱：换值、删键、改类型、改字段。
        lens.Params.Set("intField", 43);
        lens.Params.Set("doubleField", 2.5d);
        lens.Params.Remove("_sessionScratch");
        lens.Visible = true;
        lens.FaceBase = true;
        lens.Name = "改过了";
        lens.Yaw = 99d;
        scene.FindPart(part.Id)!.Params.Set("_internal", "changed");
        var after = Describe(scene);
        Assert.NotEqual(before, after);
        history.Push(scene);

        Assert.True(history.Undo(scene));
        AssertSceneEqual(before, scene, "参数运行时类型 / 下划线键 / 特殊浮点值必须无损往返");
        var restored = scene.FindById(lens.Id)!;
        Assert.Equal("自定义透镜", restored.Name);
        Assert.False(restored.Visible);
        Assert.False(restored.FaceBase);
        Assert.Equal(new Vector3(12.345f, -67.89f, 101.125f), restored.Pos);
        Assert.Equal(-37.125, restored.Yaw);
        Assert.Equal(1.5, restored.Pitch);
        Assert.Equal(-2.75, restored.Roll);

        Assert.True(restored.Params.TryGetValue("intField", out var intValue));
        Assert.Equal(42, Assert.IsType<int>(intValue));
        Assert.True(restored.Params.TryGetValue("doubleField", out var doubleValue));
        Assert.Equal(1.25d, Assert.IsType<double>(doubleValue));
        Assert.True(restored.Params.TryGetValue("boolField", out var boolValue));
        Assert.True(Assert.IsType<bool>(boolValue));
        Assert.True(restored.Params.TryGetValue("stringField", out var stringValue));
        Assert.Equal("保留原样 ✓", Assert.IsType<string>(stringValue));

        Assert.True(restored.Params.TryGetValue("_sessionScratch", out var scratchValue));
        Assert.Equal(3.5d, Assert.IsType<double>(scratchValue));
        Assert.True(restored.Params.Contains("_flag"));
        Assert.False(restored.GetBool("_flag", true));
        Assert.Equal(double.Epsilon, restored.GetDouble("tiny"));
        Assert.Equal(double.MaxValue, restored.GetDouble("huge"));
        Assert.True(double.IsNegative(restored.GetDouble("negZero", 1d)));
        Assert.True(double.IsNaN(restored.GetDouble("notANumber")));

        var restoredPart = scene.FindPart(part.Id)!;
        Assert.True(restoredPart.Params.TryGetValue("intField", out var partInt));
        Assert.Equal(7, Assert.IsType<int>(partInt));
        Assert.Equal("keep-me", restoredPart.GetString("_internal"));

        Assert.True(history.Redo(scene));
        AssertSceneEqual(after, scene);
        Assert.True(scene.FindById(lens.Id)!.Visible);
        Assert.Equal("改过了", scene.FindById(lens.Id)!.Name);
        Assert.True(scene.FindById(lens.Id)!.Params.TryGetValue("intField", out var changedInt));
        Assert.Equal(43, Assert.IsType<int>(changedInt));
    }

    [Fact]
    public void Push_DoesNotMutateScene_AndStoredSnapshotsAreIsolatedFromLaterEdits()
    {
        var w = BuildWorkshop();
        var scene = w.Scene;
        var lensId = w.Lens.Id;
        var mountId = w.Mount.Id;
        var history = new SceneHistory();

        var original = Describe(scene);
        history.Push(scene);
        // Push 必须只读：不像 SceneJson.Save 会把旧模型结构件参数回写进元件，从而改动活场景。
        AssertSceneEqual(original, scene, "Push 必须只读，不能改动场景的任何字段或参数");
        var s0 = original;

        w.Lens.Params.Set("f", 180d);
        w.Mount.ModelKey = "LMR2";
        var s1 = Describe(scene);
        history.Push(scene);

        // 记下 S1 后继续改场景但不再 Push：已存快照不能被污染。
        w.Base.Pos = new Vector3(500, 500, 0);
        w.Lens.Params.Set("f", 999d);
        w.Mount.ModelKey = "LMR1";

        Assert.True(history.Undo(scene));
        AssertSceneEqual(s0, scene, "Undo 应回到基线，且不受 Push 之后未记录改动影响");
        Assert.True(history.Redo(scene));
        AssertSceneEqual(s1, scene, "Redo 应回到 S1，且不受记录之后未记录改动影响");
        Assert.Equal("LMR2", scene.FindPart(mountId)!.ModelKey);
        Assert.Equal(180d, scene.FindById(lensId)!.GetDouble("f"));

        // 还原出来的是全新的对象：直接改它（不再 Push）也不能改到快照本身。
        var liveLens = scene.FindById(lensId)!;
        liveLens.Params.Set("f", 12345d);
        scene.FindPart(mountId)!.ModelKey = "KM100";
        Assert.True(history.Undo(scene));
        AssertSceneEqual(s0, scene);
        Assert.True(history.Redo(scene));
        AssertSceneEqual(s1, scene, "对还原对象的事后修改不应污染已保存的 S1 快照");
    }

    [Fact]
    public void RestoredScene_ResolvesAndStillRoundTripsThroughSaveFormat()
    {
        var w = BuildWorkshop();
        var scene = w.Scene;
        var history = new SceneHistory();
        history.Push(scene);
        var before = Describe(scene);

        w.Base.Pos = new Vector3(310, -25, 0);
        history.Push(scene);
        Assert.True(history.Undo(scene));
        AssertSceneEqual(before, scene);

        // 还原后的场景仍是正常场景：能解析、参与追迹的元件还在。
        var resolved = AssemblyResolver.Resolve(scene);
        Assert.NotNull(resolved.Optic(w.Lens.Id));
        Assert.True(resolved.Optic(w.Lens.Id)!.Traced);

        // 也能按常规存档格式导出再读回，读回后仍能解析（SceneJson.Save 会回写旧参数，所以放在最后）。
        var (loaded, warnings) = SceneJson.LoadWithWarnings(SceneJson.Save(scene));
        Assert.Empty(warnings);
        Assert.Equal(scene.Elements.Count, loaded.Elements.Count);
        Assert.Equal(scene.Parts.Count, loaded.Parts.Count);
        AssertResolves(loaded);
    }
}
