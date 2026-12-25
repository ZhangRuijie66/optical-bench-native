using System.Globalization;
using System.Numerics;
using OpticalBench.Core.Model;
using OpticalBench.Core.Serialization;
using OpticalBench.Core.Theme;

namespace OpticalBench.Core.Tests;

public class ModelTests
{
    // 网站原件；若运行环境路径不同则用内联的逐字副本（内容与原件一致）
    private const string SamplePath = @"D:\光学\optical-bench\tests\sample-scene.json";
    private const string SampleJson = """
        {
          "app": "optical-bench",
          "version": 1,
          "elements": [
            { "id": "laser-t1", "type": "laser", "name": "激光 650nm", "visible": true, "pos": [-400, 0, 100], "yaw": 0, "pitch": 0, "roll": 0, "beamDiameter": 2, "color": "#ff3b30", "wavelength": 650 },
            { "id": "lens-t1", "type": "lens", "name": "凸透 f=150", "visible": true, "pos": [0, 0, 100], "yaw": 0, "pitch": 0, "roll": 0, "f": 150, "diameter": 50 },
            { "id": "screen-t1", "type": "screen", "name": "焦面屏", "visible": true, "pos": [150, 0, 100], "yaw": 0, "pitch": 0, "roll": 0, "width": 40, "height": 40 }
          ]
        }
        """;

    private static string ReadSample() => File.Exists(SamplePath) ? File.ReadAllText(SamplePath) : SampleJson;

    [Fact]
    public void Load_SampleScene_PreservesTypePoseAndFillsSchemaDefaults()
    {
        var scene = SceneJson.Load(ReadSample());
        Assert.Equal(3, scene.Elements.Count);

        var laser = scene.Elements[0];
        Assert.Equal("laser-t1", laser.Id);
        Assert.Equal(ElementType.Laser, laser.Type);
        Assert.Equal("激光 650nm", laser.Name);
        Assert.Equal(new Vector3(-400, 0, 100), laser.Pos);
        Assert.Equal(0, laser.Yaw);
        Assert.Equal(0, laser.Pitch);
        Assert.Equal(0, laser.Roll);
        Assert.True(laser.Visible);
        Assert.Equal(2, laser.GetDouble("beamDiameter"));
        Assert.Equal("#ff3b30", laser.GetString("color"));
        Assert.Equal(650, laser.GetDouble("wavelength"));
        // 原文件没有这些字段，必须由 schema 补齐
        Assert.Equal("housing", laser.GetString("mount"));
        Assert.Equal("TR100/M", laser.GetString("post"));
        Assert.Equal("none", laser.GetString("stage"));
        Assert.Equal("unpol", laser.GetString("pol"));

        var lens = scene.Elements[1];
        Assert.Equal("lens-t1", lens.Id);
        Assert.Equal(ElementType.Lens, lens.Type);
        Assert.Equal(new Vector3(0, 0, 100), lens.Pos);
        Assert.Equal(150, lens.GetDouble("f"));
        Assert.Equal(50, lens.GetDouble("diameter"));
        Assert.Equal("sm1", lens.GetString("mount"));
        Assert.Equal("SM1L15", lens.GetString("tube"));

        var screen = scene.Elements[2];
        Assert.Equal("screen-t1", screen.Id);
        Assert.Equal(ElementType.Screen, screen.Type);
        Assert.Equal(new Vector3(150, 0, 100), screen.Pos);
        Assert.Equal(40, screen.GetDouble("width"));
        Assert.Equal(40, screen.GetDouble("height"));
        Assert.Equal("post", screen.GetString("mount"));
    }

    [Fact]
    public void SaveThenLoad_RoundTripsEveryField()
    {
        var first = SceneJson.Load(ReadSample());
        var second = SceneJson.Load(SceneJson.Save(first));

        Assert.Equal(first.Elements.Count, second.Elements.Count);
        for (int i = 0; i < first.Elements.Count; i++)
        {
            var a = first.Elements[i];
            var b = second.Elements[i];
            Assert.Equal(a.Id, b.Id);
            Assert.Equal(a.Type, b.Type);
            Assert.Equal(a.Name, b.Name);
            Assert.Equal(a.Pos, b.Pos);
            Assert.Equal(a.Yaw, b.Yaw);
            Assert.Equal(a.Pitch, b.Pitch);
            Assert.Equal(a.Roll, b.Roll);
            Assert.Equal(a.Visible, b.Visible);
            Assert.Equal(a.FaceBase, b.FaceBase);

            var pa = a.Params.ToDictionary();
            var pb = b.Params.ToDictionary();
            // D9：无零件场景导出时 mount 一律派生为 "none"，读回后与活场景旧默认不同，按新口径比对
            pa["mount"] = "none";
            Assert.Equal(pa.Count, pb.Count);
            foreach (var kv in pa)
            {
                Assert.True(pb.TryGetValue(kv.Key, out var value), $"缺少参数 {kv.Key}");
                Assert.Equal(Normalize(kv.Value), Normalize(value));
            }
        }

        // 结构件必须是顶层字段，不是嵌套 params；D9：无零件场景的 mount 一律显式导出 none
        var saved = SceneJson.Save(first);
        Assert.Contains("\"mount\": \"none\"", saved);
        Assert.Contains("\"post\": \"TR100/M\"", saved);
        Assert.DoesNotContain("\"params\"", saved);
    }

    private static string Normalize(object? value) => value switch
    {
        double d => d.ToString("R", CultureInfo.InvariantCulture),
        int i => i.ToString(CultureInfo.InvariantCulture),
        bool b => b ? "true" : "false",
        string s => s,
        _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty,
    };

    [Fact]
    public void AllSixteenLibraryButtons_CreateValidElements_AndBscubeIsBeamSplitterCube()
    {
        Assert.Equal(16, ElementLibrary.All.Count);
        Assert.DoesNotContain("Bscube", Enum.GetNames(typeof(ElementType)));

        var scene = new Scene();
        foreach (var entry in ElementLibrary.All)
        {
            var element = ElementLibrary.Create(entry.Key, scene);
            Assert.NotNull(element);
            Assert.False(string.IsNullOrWhiteSpace(element.Id));
            Assert.False(string.IsNullOrWhiteSpace(element.Name));
            Assert.Equal(entry.Type, element.Type);
            Assert.True(Enum.IsDefined(element.Type));
            Assert.True(element.Visible);
            Assert.False(string.IsNullOrWhiteSpace(element.GetString("mount")));
            Assert.Equal("TR100/M", element.GetString("post"));
            Assert.Equal("none", element.GetString("stage"));
            scene.Elements.Add(element);
        }
        Assert.Equal(16, scene.Elements.Count);

        var bscube = scene.FindById(scene.Elements.Single(e => e.Id.StartsWith("bscube-", StringComparison.Ordinal)).Id);
        Assert.NotNull(bscube);
        Assert.Equal(ElementType.BeamSplitter, bscube!.Type);
        Assert.Equal("cube", bscube.GetString("shape"));
        Assert.Equal("cage30", bscube.GetString("mount"));
        Assert.Equal(25.4, bscube.GetDouble("size"));
        Assert.Equal(0.5, bscube.GetDouble("R"));
    }

    [Fact]
    public void ElementBasis_MatchesHandCalculation_ForBothFaceBaseBranches()
    {
        // faceBase = true，零角：局部 X→世界+Y，局部 Y→世界+Z，局部 Z→世界+X
        var flat = new OpticalElement
        {
            Pos = new Vector3(10, 20, 30),
            FaceBase = true,
        };
        var flatBasis = ElementBasis.Of(flat);
        AssertVec(new Vector3(10, 20, 30), flatBasis.Pos);
        AssertVec(new Vector3(0, 1, 0), flatBasis.U);
        AssertVec(new Vector3(0, 0, 1), flatBasis.V);
        AssertVec(new Vector3(1, 0, 0), flatBasis.W);

        // faceBase = false，yaw=90°：Rz(90°) 把局部 X 转到世界 +Y，局部 Y 转到 −X
        var prism = new OpticalElement
        {
            Pos = new Vector3(1, 2, 3),
            FaceBase = false,
            Yaw = 90,
        };
        var prismBasis = ElementBasis.Of(prism);
        AssertVec(new Vector3(1, 2, 3), prismBasis.Pos);
        AssertVec(new Vector3(0, 1, 0), prismBasis.U);
        AssertVec(new Vector3(-1, 0, 0), prismBasis.V);
        AssertVec(new Vector3(0, 0, 1), prismBasis.W);

        // faceBase = false，yaw=90°、pitch=90°：手算 X=(0,0,-1)、Y=(-1,0,0)、Z=(0,1,0)
        var tilted = new OpticalElement { FaceBase = false, Yaw = 90, Pitch = 90 };
        var tiltedBasis = ElementBasis.Of(tilted);
        AssertVec(new Vector3(0, 0, -1), tiltedBasis.U);
        AssertVec(new Vector3(-1, 0, 0), tiltedBasis.V);
        AssertVec(new Vector3(0, 1, 0), tiltedBasis.W);
    }

    private static void AssertVec(Vector3 expected, Vector3 actual)
    {
        AssertClose(expected.X, actual.X, 1e-6);
        AssertClose(expected.Y, actual.Y, 1e-6);
        AssertClose(expected.Z, actual.Z, 1e-6);
    }

    private static void AssertClose(double expected, double actual, double tolerance) =>
        Assert.True(Math.Abs(expected - actual) <= tolerance,
            $"期望 {expected:R}，实际 {actual:R}，容差 {tolerance:R}");

    [Fact]
    public void Load_NonArrayElements_ThrowsFormatExceptionWithChineseMessage()
    {
        var ex = Assert.Throws<FormatException>(() => SceneJson.Load("""{"app":"optical-bench","version":1,"elements":{}}"""));
        Assert.Contains("elements", ex.Message);
        Assert.Contains("数组", ex.Message);
    }

    [Fact]
    public void Schema_CoversAllTypesWithExpectedParamCounts()
    {
        Assert.Equal(16, ElementSchemas.All.Count);
        var allSpecs = ElementSchemas.All.Values.SelectMany(s => s.Params).ToArray();
        Assert.Equal(213, allSpecs.Length);                                   // 全部 ParamSpec
        Assert.Equal(79, allSpecs.Count(p => p.Group == "参数"));             // 含 diverging 的 7 项
        Assert.Equal(68, allSpecs.Count(p => p.Group == "结构件"));           // mount/tube/post/stage/holder
        Assert.Equal(66, allSpecs.Count(p => p.Group == "引擎"));             // grating.pattern / fluorophore.color + 4 个装配状态 ×16
        Assert.False(ElementSchemas.Get(ElementType.Prism).FaceBase);
        Assert.True(ElementSchemas.Get(ElementType.Laser).FaceBase);
    }

    [Fact]
    public void WavelengthColor_MatchesJsWlToColor()
    {
        Assert.Equal("#0046ff", WavelengthColor.ToHex(450));
        Assert.Equal("#888888", WavelengthColor.ToHex(300));
        Assert.Equal("#888888", WavelengthColor.ToHex(760));
        SceneColor color = WavelengthColor.ToSceneColor(450);
        AssertClose(0x00 / 255f, color.R, 1e-6);
        AssertClose(0x46 / 255f, color.G, 1e-6);
        AssertClose(0xff / 255f, color.B, 1e-6);
    }
}
