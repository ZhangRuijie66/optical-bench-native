using System.Text.Json;
using OpticalBench.Core.Catalog;
using OpticalBench.Core.Model;
using OpticalBench.Core.Projects;
using OpticalBench.Core.Render;
using OpticalBench.Core.Serialization;

namespace OpticalBench.Core.Tests;

/// <summary>
/// 项目库（ProjectStore）：列出 / 新建 / 打开 / 保存 / 改名 / 删除 + 与存档格式的互操作。
/// 每个测试用独立的临时目录，不碰用户文档目录。
/// </summary>
public class ProjectStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ob-projects-" + Guid.NewGuid().ToString("N"));
    private readonly ProjectStore _store;

    public ProjectStoreTests()
    {
        _store = new ProjectStore(_dir);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dir)) Directory.Delete(_dir, true); } catch { /* ignore */ }
    }

    [Fact]
    public void List_EmptyWhenDirectoryMissing()
    {
        Assert.Empty(_store.List());
        Assert.False(Directory.Exists(_dir));
    }

    [Fact]
    public void Create_WritesFileAndListsIt()
    {
        var info = _store.Create("我的第一个项目");
        Assert.True(File.Exists(_store.PathFor(info.Id)));

        var one = Assert.Single(_store.List());
        Assert.Equal(info.Id, one.Id);
        Assert.Equal("我的第一个项目", one.Name);
        Assert.Equal(0, one.ElementCount);
        Assert.Equal(0, one.PartCount);
        Assert.Equal(TableSpec.Default.SizeX, one.TableSizeX);
        Assert.Equal(TableSpec.Default.SizeY, one.TableSizeY);
    }

    [Fact]
    public void Create_WithScene_RecordsCountsAndTable()
    {
        var scene = new Scene { Table = TableSpec.Default.WithSize(1500, 1000) };
        scene.Add(ElementLibrary.Create("lens", scene));
        scene.Add(ElementLibrary.Create("mirror", scene));
        var info = _store.Create("带件的项目", scene);
        Assert.Equal(2, info.ElementCount);
        Assert.Equal(1500f, info.TableSizeX);

        var one = Assert.Single(_store.List());
        Assert.Equal(2, one.ElementCount);
        Assert.Equal(1000f, one.TableSizeY);
    }

    [Fact]
    public void Open_RoundTripsSceneContentAndKeepsLooseElementsUnconverted()
    {
        var scene = new Scene { Table = TableSpec.Default.WithSize(1500, 1000) };
        scene.Add(ElementLibrary.Create("lens", scene));   // 只有散件、没有零件的新格式存档
        var created = _store.Create("透镜项目", scene);

        var (meta, back) = _store.Open(created.Id);
        Assert.Equal("透镜项目", meta.Name);
        Assert.Equal(1, meta.ElementCount);
        Assert.Single(back.Elements);
        Assert.Empty(back.Parts);                          // 不能把新格式的散件误当旧档转出整套零件
        Assert.Equal(1500f, back.Table.SizeX);
        Assert.Equal(1000f, back.Table.SizeY);
    }

    [Fact]
    public void Save_UpdatesModifiedAndCounts()
    {
        var info = _store.Create("项目");
        Thread.Sleep(15);
        var scene = new Scene();
        scene.Add(ElementLibrary.Create("lens", scene));
        var saved = _store.Save(info.Id, info.Name, scene);

        Assert.Equal(info.CreatedAt, saved.CreatedAt);
        Assert.True(saved.ModifiedAt > info.ModifiedAt);
        Assert.Equal(1, saved.ElementCount);
        Assert.Equal(1, Assert.Single(_store.List()).ElementCount);
    }

    [Fact]
    public void Rename_ChangesNameButKeepsContentAndTimes()
    {
        var info = _store.Create("旧名字");
        var renamed = _store.Rename(info.Id, "新名字");
        Assert.Equal("新名字", renamed.Name);
        Assert.Equal(info.ModifiedAt, renamed.ModifiedAt);

        var one = Assert.Single(_store.List());
        Assert.Equal("新名字", one.Name);
        var (meta, _) = _store.Open(info.Id);
        Assert.Equal("新名字", meta.Name);
    }

    [Fact]
    public void Delete_RemovesProjectFile()
    {
        var info = _store.Create("要删的");
        _store.Delete(info.Id);
        Assert.Empty(_store.List());
        Assert.False(File.Exists(_store.PathFor(info.Id)));
        _store.Delete(info.Id);   // 不存在也不抛
    }

    [Fact]
    public void List_ListsCorruptFilesAsCorruptEntries_AndOrdersByModifiedDesc()
    {
        var a = _store.Create("早的");
        Thread.Sleep(20);
        var b = _store.Create("晚的");

        File.WriteAllText(Path.Combine(_dir, "broken.json"), "{ not json");
        File.WriteAllText(Path.Combine(_dir, "notobject.json"), "[1,2,3]");

        var list = _store.List();
        Assert.Equal(4, list.Count);                            // 不再静默丢弃：损坏的也列出来
        var aIdx = list.ToList().FindIndex(i => i.Id == a.Id);
        var bIdx = list.ToList().FindIndex(i => i.Id == b.Id);
        Assert.True(bIdx < aIdx);                               // 正常项目仍按修改时间倒序
        var broken = Assert.Single(list, i => i.Id == "broken");
        Assert.True(broken.IsCorrupt);
        Assert.Contains("文件损坏", broken.Name);
        var notobject = Assert.Single(list, i => i.Id == "notobject");
        Assert.True(notobject.IsCorrupt);
    }

    [Fact]
    public void List_AndOpen_RawSceneJsonDroppedInDirectory()
    {
        Directory.CreateDirectory(_dir);
        var scene = new Scene();
        scene.Add(ElementLibrary.Create("lens", scene));
        File.WriteAllText(Path.Combine(_dir, "external.json"), SceneJson.Save(scene));

        var one = Assert.Single(_store.List());
        Assert.Equal("external", one.Id);
        Assert.Equal("external", one.Name);     // 没有 project 块 → 用文件名
        Assert.Equal(1, one.ElementCount);

        var (meta, back) = _store.Open("external");
        Assert.Equal("external", meta.Name);
        Assert.Single(back.Elements);
    }

    [Fact]
    public void PathFor_RejectsUnsafeIds()
    {
        Assert.Throws<ArgumentException>(() => _store.PathFor("../evil"));
        Assert.Throws<ArgumentException>(() => _store.PathFor("a/b"));
        Assert.Throws<ArgumentException>(() => _store.PathFor(""));
    }

    [Fact]
    public void LoadAuto_NewFormatWithTable_IsNotTreatedAsLegacy()
    {
        var scene = new Scene();
        var el = ElementLibrary.Create("lens", scene);
        scene.Add(el);
        string json = SceneJson.Save(scene);
        var back = SceneJson.LoadAuto(json);
        Assert.Single(back.Elements);
        Assert.Empty(back.Parts);
        Assert.Equal(el.Id, back.Elements[0].Id);
    }

    [Fact]
    public void Open_MissingProject_Throws()
    {
        Assert.ThrowsAny<IOException>(() => _store.Open("nope"));
    }

    [Fact]
    public void OpenWithWarnings_ReturnsSceneWarnings()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "warn.json"),
            "{\"elements\":[{\"type\":\"nope\"}],\"project\":{\"id\":\"warn\",\"name\":\"带告警\"}}");

        var (info, scene, warnings) = _store.OpenWithWarnings("warn");
        Assert.Equal("带告警", info.Name);
        Assert.Empty(scene.Elements);
        Assert.Single(warnings);   // 未知 type 被跳过，但告警不再丢失

        var (_, sameScene) = _store.Open("warn");   // 老重载行为不变
        Assert.Empty(sameScene.Elements);
    }

    // ── P0：项目存档会丢 ────────────────────────────────────────────────────

    [Fact]
    public void Save_WritesCompleteFile_AndLeavesNoTmp()
    {
        var info = _store.Create("项目");
        var scene = new Scene();
        scene.Add(ElementLibrary.Create("lens", scene));
        _store.Save(info.Id, info.Name, scene);

        var path = _store.PathFor(info.Id);
        var text = File.ReadAllText(path);
        Assert.Contains("\"project\"", text);
        Assert.Equal(1, JsonDocument.Parse(text).RootElement.GetProperty("elements").GetArrayLength());
        Assert.False(File.Exists(path + ".tmp"));          // 临时文件已改名走掉
        Assert.False(File.Exists(path + ".tmp"));          // 没有残留
    }

    [Fact]
    public void Save_Overwrite_KeepsOldContentAsBak_SingleCopy()
    {
        var info = _store.Create("初版");
        var scene = new Scene();
        scene.Add(ElementLibrary.Create("lens", scene));
        _store.Save(info.Id, info.Name, scene);
        var bak = ProjectStore.BackupPathFor(_store.PathFor(info.Id));
        Assert.True(File.Exists(bak));                      // 覆盖前旧文件被备份成 .bak
        Assert.Contains("初版", File.ReadAllText(bak));       // .bak 是覆盖前的版本

        _store.Save(info.Id, info.Name, new Scene());        // 再覆盖一次——.bak 只保留一份
        Assert.True(File.Exists(bak));
        Assert.Single(Directory.GetFiles(_dir, "*.bak"));
    }

    [Fact]
    public void Save_AfterMainWasCorrupt_DoesNotClobberGoodBak()
    {
        var scene = new Scene();
        scene.Add(ElementLibrary.Create("lens", scene));
        var info = _store.Create("好", scene);
        _store.Save(info.Id, info.Name, scene);               // 产生 .bak（“好”）
        var path = _store.PathFor(info.Id);
        File.WriteAllText(path, "{ 坏了");

        // 从 .bak 恢复后保存：坏主文件不能覆盖掉还好的 .bak
        var (meta, back) = _store.Open(info.Id);
        Assert.Single(back.Elements);
        _store.Save(info.Id, meta.Name, back);

        Assert.Equal(1, JsonDocument.Parse(File.ReadAllText(path)).RootElement.GetProperty("elements").GetArrayLength());
        Assert.True(JsonDocument.Parse(File.ReadAllText(ProjectStore.BackupPathFor(path))).RootElement.GetProperty("elements").GetArrayLength() == 1);
    }

    [Fact]
    public void Save_WhenTargetFailed_OriginalIntactAndTmpRemoved()
    {
        var info = _store.Create("原样");
        var path = _store.PathFor(info.Id);
        var before = File.ReadAllText(path);

        // 把目标文件锁成只读：Move(overwrite) 会失败，WriteAtomic 的 catch 应删 tmp 但不动原文件。
        File.SetAttributes(path, FileAttributes.ReadOnly);
        try
        {
            Assert.ThrowsAny<Exception>(() => _store.Save(info.Id, info.Name, new Scene()));
            Assert.False(File.Exists(path + ".tmp"));       // 失败的 tmp 已清掉
            Assert.Equal(before, File.ReadAllText(path));     // 原文件没被动
        }
        finally
        {
            File.SetAttributes(path, FileAttributes.Normal);
        }
    }

    [Fact]
    public void Open_BrokenMain_FallsBackToBak()
    {
        var scene = new Scene();
        scene.Add(ElementLibrary.Create("lens", scene));
        var info = _store.Create("好项目", scene);

        // 生成 .bak：再存一次（保存前会备份旧文件）。
        _store.Save(info.Id, info.Name, scene);
        var path = _store.PathFor(info.Id);
        Assert.True(File.Exists(ProjectStore.BackupPathFor(path)));

        File.WriteAllText(path, "{ 截断的坏 json");            // 主文件写坏

        var (meta, back) = _store.Open(info.Id);
        Assert.Equal("好项目", meta.Name);
        Assert.Single(back.Elements);                         // 从 .bak 拿到内容
    }

    [Fact]
    public void List_BrokenMain_UsesBakInfo()
    {
        var scene = new Scene();
        scene.Add(ElementLibrary.Create("lens", scene));
        var info = _store.Create("备份可读", scene);
        _store.Save(info.Id, info.Name, scene);               // 产生 .bak

        File.WriteAllText(_store.PathFor(info.Id), "not json at all");

        var one = Assert.Single(_store.List());
        Assert.Equal(info.Id, one.Id);
        Assert.Equal("备份可读", one.Name);
        Assert.False(one.IsCorrupt);
    }

    [Fact]
    public void List_BothMainAndBakBroken_StillListsCorruptEntry()
    {
        var info = _store.Create("要坏的");
        var path = _store.PathFor(info.Id);
        File.WriteAllText(path, "{ 坏掉了");
        File.WriteAllText(ProjectStore.BackupPathFor(path), "{ 也坏了");

        var one = Assert.Single(_store.List());
        Assert.True(one.IsCorrupt);
        Assert.Equal(info.Id, one.Id);
        Assert.Contains("文件损坏", one.Name);
        Assert.Equal(0, one.ElementCount);
    }

    [Fact]
    public void Delete_MovesIntoTrash_NotListed()
    {
        var info = _store.Create("要删的");
        var path = _store.PathFor(info.Id);
        _store.Delete(info.Id);

        Assert.False(File.Exists(path));                      // 项目目录里没有该文件
        Assert.DoesNotContain(Directory.EnumerateFiles(_dir), f => Path.GetFileName(f) == info.Id + ".json");
        Assert.True(Directory.Exists(_store.TrashDirectory));
        Assert.Contains(Directory.GetFiles(_store.TrashDirectory), f => Path.GetFileName(f) == info.Id + ".json");
        Assert.Empty(_store.List());                          // .trash 里的不列出
    }

    [Fact]
    public void Delete_TwiceNameInTrash_GetsTimestampSuffix()
    {
        var info = _store.Create("甲");
        _store.Delete(info.Id);
        // 同名文件再进一次 .trash（用同一文件名模拟撞名）→ 不能覆盖旧的，要加时间戳后缀
        File.Copy(Path.Combine(_store.TrashDirectory, info.Id + ".json"), _store.PathFor(info.Id));
        _store.Delete(info.Id);

        var names = Directory.GetFiles(_store.TrashDirectory).Select(Path.GetFileName).ToArray();
        Assert.Contains(info.Id + ".json", names);
        Assert.Contains(names, n => n is not null && n.StartsWith(info.Id + ".json.", StringComparison.Ordinal));
    }
}
