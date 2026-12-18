using System.Text.Json;
using OpticalBench.Core.Model;
using OpticalBench.Core.Serialization;

namespace OpticalBench.Core.Tests;

/// <summary>
/// 存档读写测试。重点覆盖「schema 未声明字段必须保留」——
/// 该缺陷由引擎代理在联调中发现：网站存档会写出元件全部自有字段（如激光的 numRays），
/// 若读档丢弃，显微预设往返存档后激光会退回兜底光线数而严重缺光。
/// </summary>
public class SceneJsonTests
{
    private const string LaserWithUndeclaredFields = """
        {
          "app": "optical-bench",
          "version": 1,
          "elements": [
            {
              "id": "laser-abc-1",
              "type": "laser",
              "name": "激光光源 1",
              "visible": true,
              "pos": [-560, 0, 100],
              "yaw": 0, "pitch": 0, "roll": 0,
              "beamDiameter": 2,
              "wavelength": 450,
              "color": "#0046ff",
              "numRays": 441,
              "white": true,
              "fan": 30,
              "mount": "housing",
              "post": "TR100/M",
              "stage": "none"
            }
          ]
        }
        """;

    [Fact]
    public void Load_KeepsUndeclaredScalarFields()
    {
        var scene = SceneJson.Load(LaserWithUndeclaredFields);
        var laser = Assert.Single(scene.Elements);

        Assert.Equal(ElementType.Laser, laser.Type);
        Assert.Equal("laser-abc-1", laser.Id);
        Assert.Equal(-560f, laser.Pos.X, 3);

        // schema 未声明、但网站会写出的字段
        Assert.Equal(441d, laser.GetDouble("numRays", -1));
        Assert.True(laser.GetBool("white", false));
        Assert.Equal(30d, laser.GetDouble("fan", -1));

        // schema 声明的字段照常读取
        Assert.Equal(450d, laser.GetDouble("wavelength", -1));
        Assert.Equal("#0046ff", laser.GetString("color"));
        Assert.Equal("housing", laser.GetString("mount"));
        Assert.Equal("TR100/M", laser.GetString("post"));
    }

    [Fact]
    public void Save_Then_Load_KeepsUndeclaredFields()
    {
        var scene = SceneJson.Load(LaserWithUndeclaredFields);
        var json = SceneJson.Save(scene);

        using var doc = JsonDocument.Parse(json);
        var element = doc.RootElement.GetProperty("elements")[0];
        Assert.True(element.TryGetProperty("numRays", out _), "导出必须写出 numRays");
        Assert.False(element.TryGetProperty("params", out _), "参数必须平铺到顶层，不能嵌套 params");

        var again = SceneJson.Load(json);
        var laser = Assert.Single(again.Elements);
        Assert.Equal(441d, laser.GetDouble("numRays", -1));
        Assert.True(laser.GetBool("white", false));
        Assert.Equal(30d, laser.GetDouble("fan", -1));
    }

    [Fact]
    public void Load_FillsSchemaDefaults_ForMissingFields()
    {
        const string minimal = """
            { "elements": [ { "type": "lens" } ] }
            """;

        var scene = SceneJson.Load(minimal);
        var lens = Assert.Single(scene.Elements);
        Assert.Equal(100d, lens.GetDouble("f", -1));          // schema 默认
        Assert.Equal(25.4d, lens.GetDouble("diameter", -1));
        Assert.Equal("sm1", lens.GetString("mount"));
        Assert.Equal("SM1L15", lens.GetString("tube"));
        Assert.Equal("TR100/M", lens.GetString("post"));
        Assert.Equal("none", lens.GetString("stage"));
        Assert.True(lens.Visible);
        Assert.True(lens.FaceBase);
    }

    [Fact]
    public void Load_IgnoresUndeclaredComplexValues_AndUnderscoreKeys()
    {
        const string json = """
            { "elements": [ { "type": "lens", "weird": { "a": 1 }, "list": [1,2], "_cache": 7, "keep": 3 } ] }
            """;

        var scene = SceneJson.Load(json);
        var lens = Assert.Single(scene.Elements);
        Assert.False(lens.Params.Contains("weird"));
        Assert.False(lens.Params.Contains("list"));
        Assert.False(lens.Params.Contains("_cache"));
        Assert.Equal(3d, lens.GetDouble("keep", -1));
    }

    [Fact]
    public void Load_InvalidInput_ThrowsFormatExceptionWithChineseMessage()
    {
        var ex = Assert.Throws<FormatException>(() => SceneJson.Load("{\"elements\": 3}"));
        Assert.Contains("elements", ex.Message);

        Assert.Throws<FormatException>(() => SceneJson.Load("not json"));
        // 未知 type 不再让整份存档打不开：跳过该条并记一条中文告警（见 Load_UnknownType_...）。
        var (scene, warnings) = SceneJson.LoadWithWarnings("{\"elements\":[{\"type\":\"nope\"}]}");
        Assert.Empty(scene.Elements);
        Assert.Single(warnings);
    }

    [Fact]
    public void Load_KeepsDeclaredParamsWithNullDefault()
    {
        // postSlide 在 schema 里声明但 Default = null（网站不给默认值），
        // 读档时必须仍然读取，否则新存档会丢接杆插入深度、被误判成旧存档。
        const string json = """
            { "elements": [ { "type": "lens", "pos": [0, 0, 120], "postSlide": 15.999, "holder": "PH50/M" } ] }
            """;

        var scene = SceneJson.Load(json);
        var lens = Assert.Single(scene.Elements);
        Assert.True(lens.Params.Contains("postSlide"));
        Assert.Equal(15.999d, lens.GetDouble("postSlide", -1), 3);
        Assert.Equal("PH50/M", lens.GetString("holder"));

        // 回环后仍保留
        var again = SceneJson.Load(SceneJson.Save(scene));
        Assert.True(again.Elements[0].Params.Contains("postSlide"));
        Assert.Equal(15.999d, again.Elements[0].GetDouble("postSlide", -1), 3);
    }

    [Fact]
    public void Load_LeavesNullDefaultParamsUnset_WhenAbsentFromFile()
    {
        // 旧存档没有 postSlide → 不应凭空补一个值（调用方据此判断"旧存档"并走光轴对齐）
        const string json = """
            { "elements": [ { "type": "lens", "pos": [0, 0, 100] } ] }
            """;

        var lens = Assert.Single(SceneJson.Load(json).Elements);
        Assert.False(lens.Params.Contains("postSlide"));
    }

    // ── 容错读档（P0：一个不认识的类型不能让整份存档打不开）─────────────────

    [Fact]
    public void Load_UnknownType_IsSkippedWithWarning_AndRestSurvives()
    {
        const string json = """
            {
              "app": "optical-bench", "version": 1,
              "elements": [
                { "id": "lens-1", "type": "lens", "pos": [0, 0, 100], "f": 150 },
                { "id": "future-1", "type": "quantum_widget", "pos": [50, 0, 100] },
                { "id": "mirror-1", "type": "mirror", "pos": [100, 0, 100] }
              ]
            }
            """;

        var (scene, warnings) = SceneJson.LoadWithWarnings(json);
        Assert.Equal(2, scene.Elements.Count);
        Assert.Equal("lens-1", scene.Elements[0].Id);
        Assert.Equal("mirror-1", scene.Elements[1].Id);
        Assert.DoesNotContain(scene.Elements, e => e.Id == "future-1");

        var w = Assert.Single(warnings);
        Assert.Contains("无法识别", w);
        Assert.Contains("quantum_widget", w);

        // 旧的无告警 API 行为保持：不抛异常，成功返回剩下的元件。
        Assert.Equal(2, SceneJson.Load(json).Elements.Count);
    }

    [Fact]
    public void Load_UnknownPartKind_IsSkippedWithWarning()
    {
        const string json = """
            {
              "app": "optical-bench", "version": 1, "table": { "sizeX": 1200, "sizeY": 800 },
              "parts": [
                { "id": "p-ok", "kind": "post", "model": "TR100", "pos": [0, 0, 0] },
                { "id": "p-bad", "kind": "wormhole", "model": "TR100" }
              ],
              "elements": []
            }
            """;

        var (scene, warnings) = SceneJson.LoadWithWarnings(json);
        var part = Assert.Single(scene.Parts);
        Assert.Equal("p-ok", part.Id);
        Assert.Contains(warnings, w => w.Contains("无法识别") && w.Contains("wormhole"));
    }

    [Fact]
    public void Load_UnknownModel_IsKeptWithWarning()
    {
        const string json = """
            {
              "app": "optical-bench", "version": 1, "table": { "sizeX": 1200, "sizeY": 800 },
              "parts": [
                { "id": "p-ok", "kind": "holder", "model": "PH100", "pos": [0, 0, 0] },
                { "id": "p-unknown", "kind": "mount", "model": "XYZ999" }
              ],
              "elements": []
            }
            """;

        var (scene, warnings) = SceneJson.LoadWithWarnings(json);
        Assert.Equal(2, scene.Parts.Count);                      // 未知型号的零件仍然保留
        Assert.Contains(scene.Parts, p => p.Id == "p-unknown" && p.ModelKey == "XYZ999");
        var w = Assert.Single(warnings);
        Assert.Contains("未知的零件型号", w);
        Assert.Contains("XYZ999", w);
    }

    [Fact]
    public void Load_DuplicateId_KeepsFirst_LaterSkippedWithWarning()
    {
        const string json = """
            {
              "elements": [
                { "id": "lens-dup", "type": "lens", "name": "first", "pos": [0, 0, 100] },
                { "id": "lens-dup", "type": "mirror", "name": "second", "pos": [100, 0, 100] }
              ]
            }
            """;

        var (scene, warnings) = SceneJson.LoadWithWarnings(json);
        var only = Assert.Single(scene.Elements);
        Assert.Equal("lens-dup", only.Id);
        Assert.Equal(ElementType.Lens, only.Type);               // 保留先到的
        Assert.Equal("first", only.Name);
        Assert.Contains(warnings, w => w.Contains("重复 id") && w.Contains("lens-dup"));
    }

    [Fact]
    public void Load_MultipleOpticsOnOneMount_WarnsAndDetachesExtra()
    {
        const string json = """
            {
              "app": "optical-bench", "version": 1, "table": { "sizeX": 1200, "sizeY": 800 },
              "parts": [
                { "id": "m1", "kind": "mount", "model": "KM100", "pos": [0, 0, 0] }
              ],
              "elements": [
                { "id": "e1", "type": "lens", "mountId": "m1", "pos": [0, 0, 100] },
                { "id": "e2", "type": "mirror", "mountId": "m1", "pos": [0, 0, 100] }
              ]
            }
            """;

        var (scene, warnings) = SceneJson.LoadWithWarnings(json);
        Assert.Equal(2, scene.Elements.Count);
        Assert.Equal("m1", scene.Elements[0].MountPartId);        // 第一件仍装着
        Assert.Null(scene.Elements[1].MountPartId);               // 第二件已拆下
        Assert.Contains(warnings, w => w.Contains("一架多件") && w.Contains("m1"));
    }

    [Fact]
    public void Load_ParentCycle_BreaksTheEdge_AndWarns_NoInfiniteLoop()
    {
        const string json = """
            {
              "app": "optical-bench", "version": 1, "table": { "sizeX": 1200, "sizeY": 800 },
              "parts": [
                { "id": "a", "kind": "holder", "model": "PH100", "parent": "b", "pos": [0, 0, 0] },
                { "id": "b", "kind": "post", "model": "TR100", "parent": "a" }
              ],
              "elements": []
            }
            """;

        var (scene, warnings) = SceneJson.LoadWithWarnings(json);
        Assert.Equal(2, scene.Parts.Count);
        Assert.Contains(warnings, w => w.Contains("成环"));
        // 成环的那条 ParentId 被置空，父链不再是死循环
        Assert.True(scene.Parts[0].ParentId is null || scene.Parts[1].ParentId is null);

        // 解析绝不死循环（能返回）
        var resolved = OpticalBench.Core.Assembly.AssemblyResolver.Resolve(scene);
        Assert.NotNull(resolved);
    }

    [Fact]
    public void ToRoundTrip_NormalScene_NoWarnings()
    {
        const string json = """
            {
              "app": "optical-bench", "version": 1,
              "elements": [
                { "id": "lens-1", "type": "lens", "pos": [0, 0, 100], "f": 150 },
                { "id": "mirror-1", "type": "mirror", "pos": [100, 0, 100] }
              ]
            }
            """;

        var (scene, warnings) = SceneJson.LoadWithWarnings(json);
        Assert.Equal(2, scene.Elements.Count);
        Assert.Empty(warnings);

        var (again, warnings2) = SceneJson.LoadWithWarnings(SceneJson.Save(scene));
        Assert.Empty(warnings2);
        Assert.Equal(scene.Elements.Count, again.Elements.Count);
        for (int i = 0; i < scene.Elements.Count; i++)
        {
            Assert.Equal(scene.Elements[i].Id, again.Elements[i].Id);
            Assert.Equal(scene.Elements[i].Type, again.Elements[i].Type);
            Assert.Equal(scene.Elements[i].Pos, again.Elements[i].Pos);
        }
    }
}
