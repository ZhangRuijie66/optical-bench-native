using System.Numerics;
using OpticalBench.Core.Assembly;
using OpticalBench.Core.Catalog;
using OpticalBench.Core.Model;
using OpticalBench.Core.Projects;
using OpticalBench.Core.Serialization;

namespace OpticalBench.Core.Tests;

/// <summary>
/// 新版脏判定口径「当前场景状态 ≠ 上次保存时的状态」在 Core 层的依据：存档签名（<see cref="SceneJson.Save"/> 写出的正文）
/// 与 <see cref="SceneHistory"/> 的配合。
/// <para>
/// App 层的 MainPage 不能在本测试工程里运行（测试工程只引用 Core）；这里用同样的 Core 操作复现
/// 「打开 → 改动 → 失焦自动保存（只更新已保存签名、不清历史）→ 再改动 → 撤销 / 重做」的状态机，
/// 断言 <c>SceneJson.Save(scene) == 已保存签名</c>（不脏）与不等（脏）分别出现在哪些位置。
/// 也复现 A11 统一后的语义：显式保存与自动保存一样只标历史保存点、保留历史，撤回保存点不脏、越过保存点变脏。
/// </para>
/// </summary>
public class SaveSignatureDirtyTests
{
    /// <summary>与 MainPage.IsDirty / UpdateDirtyAfterHistory 同一口径：当前场景的存档签名 ≠ 已保存签名即脏。</summary>
    private static bool WouldBeDirty(Scene scene, string savedSignature) =>
        !string.Equals(savedSignature, SceneJson.Save(scene), StringComparison.Ordinal);

    private sealed record Rig(Scene Scene, Part Holder, Part Post, Part Mount, OpticalElement Lens, Part Clamp);

    /// <summary>
    /// 一套带零件装配体的场景（底座套筒 PH100 → 接杆 TR100 → 镜架 LMR1 → 透镜，套筒上另装叉式压块 CF125C）：
    /// 存档时旧模型派生参数（mount / post / postSlide / holder / stage / forkAngle / forkFixed）会被回写进透镜参数，
    /// 自动保存后的「已保存签名」因此包含这些回写值。
    /// </summary>
    private static Rig BuildRig()
    {
        var scene = new Scene();

        var holder = PartLibrary.Create("PH100", scene);
        holder.Pos = new Vector3(110, -45, 0);
        scene.AddPart(holder);

        var post = PartLibrary.Create("TR100", scene);
        post.ParentId = holder.Id;
        scene.AddPart(post);

        var mount = PartLibrary.Create("LMR1", scene);
        mount.ParentId = post.Id;
        scene.AddPart(mount);

        var lens = ElementLibrary.Create("lens", scene);
        scene.Add(lens);
        AssemblyRules.MountOptic(lens, mount);

        // 接杆插入深度取可调范围中点，避免落在钳制边界上。
        var postState = AssemblyResolver.Resolve(scene).Part(post.Id)!;
        post.Params.Set("slide", Math.Round((postState.SlideMin + postState.SlideMax) / 2d, 3));

        var clamp = PartLibrary.CreateWithAttachments("CF125C", scene);
        clamp.Pos = new Vector3(110, -45, 0);
        clamp.ParentId = holder.Id;
        scene.AddPart(clamp);

        // 归一化派生量，让基线是解析后的稳定状态。
        AssemblyResolver.Resolve(scene);
        return new Rig(scene, holder, post, mount, lens, clamp);
    }

    [Fact]
    public void AutoSaveKeepsHistory_UndoBackToSavedStateIsClean_EarlierAndLaterStatesAreDirty()
    {
        var rig = BuildRig();
        var scene = rig.Scene;

        // 打开项目：MarkClean() 记下存档签名；ResetHistoryBaseline() 把同一状态压成基线（可撤销步数 0）。
        string saved = SceneJson.Save(scene);
        Assert.False(WouldBeDirty(scene, saved));
        var history = new SceneHistory();
        history.Push(scene);

        // 改动 1：改透镜焦距；记一步。
        rig.Lens.Params.Set("f", 250d);
        history.Push(scene);
        Assert.True(WouldBeDirty(scene, saved));
        Assert.Equal(1, history.Count);

        // 失焦自动保存：只更新「已保存签名」（App 端 MarkClean()），不清空历史（不再 ResetHistoryBaseline()）。
        saved = SceneJson.Save(scene);
        Assert.False(WouldBeDirty(scene, saved));   // 已保存 → 不脏
        Assert.True(history.CanUndo);                // 但历史还在：Count > 0 已不能当脏标记用
        Assert.Equal(1, history.Count);

        // 改动 2：再改一次焦距；记一步，重新变脏。
        rig.Lens.Params.Set("f", 300d);
        history.Push(scene);
        Assert.True(WouldBeDirty(scene, saved));
        Assert.Equal(2, history.Count);

        // 撤销 1 步：正好回到自动保存时的状态 → 签名与已保存签名相等 → 不脏；保存前的历史仍可继续撤销。
        Assert.True(history.Undo(scene));
        Assert.False(WouldBeDirty(scene, saved));
        Assert.True(history.CanUndo);
        Assert.Equal(1, history.Count);
        Assert.Equal(250d, scene.FindById(rig.Lens.Id)!.GetDouble("f"));

        // 再撤销 1 步：回到打开时的更早状态 → 与磁盘（自动保存的状态）不同 → 重新变脏；已到最初，不能再撤销。
        Assert.True(history.Undo(scene));
        Assert.True(WouldBeDirty(scene, saved));
        Assert.False(history.CanUndo);
        Assert.Equal(0, history.Count);

        // 重做 1 步：回到自动保存时的状态 → 重新变干净。
        Assert.True(history.Redo(scene));
        Assert.False(WouldBeDirty(scene, saved));

        // 再重做 1 步：越过保存点 → 又脏。
        Assert.True(history.Redo(scene));
        Assert.True(WouldBeDirty(scene, saved));
        Assert.False(history.CanRedo);
        Assert.Equal(300d, scene.FindById(rig.Lens.Id)!.GetDouble("f"));
    }

    [Fact]
    public void ExplicitSave_MarksSavePointLikeAutoSave_KeepsUndoHistory_AndSavePointUndoIsClean()
    {
        var rig = BuildRig();
        var scene = rig.Scene;

        string saved = SceneJson.Save(scene);
        var history = new SceneHistory();
        history.Push(scene);
        history.MarkSavePoint();

        rig.Lens.Params.Set("f", 250d);
        history.Push(scene);
        Assert.True(history.CanUndo);
        Assert.True(WouldBeDirty(scene, saved));

        // 显式保存（A11 与自动保存统一）：更新已保存签名 + MarkSavePoint()，不清历史、仍可撤销回保存前。
        saved = SceneJson.Save(scene);
        history.MarkSavePoint();
        Assert.False(WouldBeDirty(scene, saved));
        Assert.Equal(1, history.Count);
        Assert.True(history.CanUndo);
        Assert.True(history.IsAtSavePoint);

        // 保存后的新改动：记一步 → 脏；撤销回保存点 → 干净且 IsAtSavePoint；再撤销越过保存点 → 又脏。
        rig.Lens.Params.Set("f", 300d);
        history.Push(scene);
        Assert.True(WouldBeDirty(scene, saved));
        Assert.Equal(2, history.Count);
        Assert.False(history.IsAtSavePoint);

        Assert.True(history.Undo(scene));
        Assert.False(WouldBeDirty(scene, saved));
        Assert.True(history.IsAtSavePoint);
        Assert.Equal(250d, scene.FindById(rig.Lens.Id)!.GetDouble("f"));

        Assert.True(history.Undo(scene));
        Assert.True(WouldBeDirty(scene, saved));
        Assert.False(history.IsAtSavePoint);

        // 重做两步：先回保存点（干净），再越过保存点（脏）。
        Assert.True(history.Redo(scene));
        Assert.False(WouldBeDirty(scene, saved));
        Assert.True(history.IsAtSavePoint);
        Assert.True(history.Redo(scene));
        Assert.True(WouldBeDirty(scene, saved));
        Assert.False(history.IsAtSavePoint);
    }

    [Fact]
    public void ReadOnlySave_StaleDerivedParamsInsideUndoSnapshot_StillCompareCleanAtSavedPoint()
    {
        var rig = BuildRig();
        var scene = rig.Scene;

        // 初始场景里透镜内存参数保持初始值（initialMount），只读 Save 不改内存，但导出 JSON 含正确旧参数（"post"）。
        string initialMount = rig.Lens.GetString("mount");
        string opened = SceneJson.Save(scene);
        Assert.Equal(initialMount, rig.Lens.GetString("mount"));
        Assert.Contains("\"mount\": \"post\"", opened);
        var history = new SceneHistory();
        history.Push(scene);

        // 改动 1：换镜架型号 LMR1 → KM100。提交时只 Resolve + Push（不存档）：
        // 活场景里透镜上的旧派生参数仍是旧值（mount = "post"），历史快照原样记下。
        rig.Mount.ModelKey = "KM100";
        AssemblyResolver.Resolve(scene);
        history.Push(scene);
        Assert.Equal(initialMount, rig.Lens.GetString("mount"));

        // 失焦自动保存：SceneJson.Save 输出带 mount = "kb1" 的正文，但不回写活场景内存参数。
        string autoSaved = SceneJson.Save(scene);
        Assert.Equal(initialMount, rig.Lens.GetString("mount"));
        Assert.Contains("\"mount\": \"kb1\"", autoSaved);
        Assert.Equal("kb1", SceneJson.Load(autoSaved).FindById(rig.Lens.Id)!.GetString("mount"));
        Assert.NotEqual(opened, autoSaved);
        Assert.True(history.CanUndo);

        // 改动 2：再挪套筒；记一步，离开保存点 → 脏。
        rig.Holder.Pos = new Vector3(220, -45, 0);
        AssemblyResolver.Resolve(scene);
        history.Push(scene);
        Assert.True(WouldBeDirty(scene, autoSaved));

        // 撤销 1 步：回到自动保存时的状态。还原快照内存里 mount 仍是旧内存值 initialMount，
        // 但只读签名按当前装配实时叠加派生旧参数，导出正文与已保存签名逐字相等 → 不脏。
        Assert.True(history.Undo(scene));
        Assert.Equal(initialMount, scene.FindById(rig.Lens.Id)!.GetString("mount"));
        Assert.Equal(autoSaved, SceneJson.Save(scene));

        // 再撤销 1 步：回到打开时的状态（LMR1）→ 与保存点不同 → 重新变脏。
        Assert.True(history.Undo(scene));
        Assert.True(WouldBeDirty(scene, autoSaved));

        // 重做 1 步：回到保存点 → 干净；再重做越过保存点 → 又脏。
        Assert.True(history.Redo(scene));
        Assert.Equal(autoSaved, SceneJson.Save(scene));
        Assert.True(history.Redo(scene));
        Assert.True(WouldBeDirty(scene, autoSaved));
    }

    [Fact]
    public void SaveSignature_IsIdempotent_AndReactsToAnyPersistedField()
    {
        var rig = BuildRig();
        var scene = rig.Scene;

        // 反复取签名不会因「回写旧模型派生参数」而漂移：IsDirty / 撤销 / 重做每次都现算签名，必须稳定。
        string first = SceneJson.Save(scene);
        Assert.Equal(first, SceneJson.Save(scene));
        AssemblyResolver.Resolve(scene);
        Assert.Equal(first, SceneJson.Save(scene));

        // 改一个元件参数 → 签名变化（脏）；改回原值 → 签名逐字回到原样（不脏）。
        double f0 = rig.Lens.GetDouble("f");
        rig.Lens.Params.Set("f", f0 + 50d);
        Assert.NotEqual(first, SceneJson.Save(scene));
        rig.Lens.Params.Set("f", f0);
        Assert.Equal(first, SceneJson.Save(scene));

        // 改一个零件参数 → 签名变化（零件参数同样参与签名）。
        rig.Mount.Params.Set("customTag", "audit");
        string changedPart = SceneJson.Save(scene);
        Assert.NotEqual(first, changedPart);
        Assert.Equal(changedPart, SceneJson.Save(scene));
    }
}
