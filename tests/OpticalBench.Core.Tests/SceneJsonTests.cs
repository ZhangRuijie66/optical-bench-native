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
        Assert.Throws<FormatException>(() => SceneJson.Load("{\"elements\":[{\"type\":\"nope\"}]}"));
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
}
