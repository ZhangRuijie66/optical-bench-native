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
    public void List_SkipsBrokenFilesAndOrdersByModifiedDesc()
    {
        var a = _store.Create("早的");
        Thread.Sleep(20);
        var b = _store.Create("晚的");

        File.WriteAllText(Path.Combine(_dir, "broken.json"), "{ not json");
        File.WriteAllText(Path.Combine(_dir, "notobject.json"), "[1,2,3]");

        var list = _store.List();
        Assert.Equal(2, list.Count);
        Assert.Equal(b.Id, list[0].Id);
        Assert.Equal(a.Id, list[1].Id);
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
}
