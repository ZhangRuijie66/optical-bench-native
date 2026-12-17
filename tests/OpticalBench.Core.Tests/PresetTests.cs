using OpticalBench.Core.Model;
using OpticalBench.Core.Presets;

namespace OpticalBench.Core.Tests;

/// <summary>
/// 预设加载器测试：验证「defaultsFor + 增量覆盖」语义、宽场口径与网站一致性。
/// 数值依据：D:\光学\optical-bench\js\app.js:1721-1815（预设定义）与 docs\网站变更与勘误_20261217.md。
/// </summary>
public class PresetTests
{
    [Fact]
    public void All_HasFivePresets_InWebsiteOrder()
    {
        var all = PresetLibrary.All;
        Assert.Equal(5, all.Count);
        Assert.Equal(
            new[] { "preset-lens", "preset-telescope", "preset-prism", "preset-pol", "preset-scope" },
            all.Select(p => p.Id).ToArray());
        Assert.Equal("示例·成像", all[0].Label);
        Assert.Equal(3, all[0].ElementCount);
        Assert.Equal(12, all[4].ElementCount);
    }

    [Fact]
    public void Load_Imaging_MatchesWebsiteDefs()
    {
        var scene = PresetLibrary.Load("preset-lens");
        Assert.Equal(3, scene.Elements.Count);

        var point = scene.Elements[0];
        Assert.Equal(ElementType.Point, point.Type);
        Assert.Equal("点光源 1", point.Name);
        Assert.Equal(-300f, point.Pos.X, 3);
        Assert.Equal(0f, point.Pos.Y, 3);
        Assert.Equal(100f, point.Pos.Z, 3);
        Assert.Equal(22d, point.GetDouble("fan", -1));
        Assert.Equal(11d, point.GetDouble("numRays", -1));
        Assert.Equal("#e6a700", point.GetString("color"));
        Assert.Equal("cross", point.GetString("fanMode"));          // schema 默认
        Assert.Equal("post", point.GetString("mount"));             // defaultsFor
        Assert.Equal("TR100/M", point.GetString("post"));           // 21:50 提交后的默认值

        var lens = scene.Elements[1];
        Assert.Equal(ElementType.Lens, lens.Type);
        Assert.Equal("薄透镜 1", lens.Name);
        Assert.Equal(100d, lens.GetDouble("f", -1));
        Assert.Equal(50.8d, lens.GetDouble("diameter", -1));
        Assert.Equal("sm1", lens.GetString("mount"));
        Assert.Equal("SM1L15", lens.GetString("tube"));

        var screen = scene.Elements[2];
        Assert.Equal(ElementType.Screen, screen.Type);
        Assert.Equal(150f, screen.Pos.X, 3);
        Assert.Equal(80d, screen.GetDouble("width", -1));
    }

    [Fact]
    public void Load_Prism_KeepsFaceBaseFalseAndYaw()
    {
        var scene = PresetLibrary.Load("preset-prism");
        var prism = scene.Elements.Single(e => e.Type == ElementType.Prism);
        Assert.False(prism.FaceBase);
        Assert.Equal(-40.5d, prism.Yaw, 6);
        Assert.Equal(1.5168d, prism.GetDouble("n", -1), 4);
        Assert.Equal(0.04d, prism.GetDouble("dispersion", -1), 6);

        var screen = scene.Elements.Single(e => e.Type == ElementType.Screen);
        Assert.Equal(284.3f, screen.Pos.X, 3);
        Assert.Equal(247.6f, screen.Pos.Y, 3);
        Assert.Equal(41.16d, screen.Yaw, 6);

        var src = scene.Elements.Single(e => e.Type == ElementType.Collimated);
        Assert.True(src.GetBool("white", false));
        Assert.Equal("#ffffff", src.GetString("color"));
    }

    [Fact]
    public void Load_Polarizer_HasMalusSetup()
    {
        var scene = PresetLibrary.Load("preset-pol");
        var laser = scene.Elements.Single(e => e.Type == ElementType.Laser);
        Assert.Equal("linear", laser.GetString("pol"));
        Assert.Equal(0d, laser.GetDouble("polAngle", -1));
        Assert.Equal(650d, laser.GetDouble("wavelength", -1));

        var polarizers = scene.Elements.Where(e => e.Type == ElementType.Polarizer).ToArray();
        Assert.Equal(2, polarizers.Length);
        Assert.Equal(0d, polarizers[0].GetDouble("axis", -1));
        Assert.Equal(60d, polarizers[1].GetDouble("axis", -1));
        Assert.Equal("偏振片 2", polarizers[1].Name);
    }

    [Fact]
    public void Load_Scope_IsWideField_AndKeepsPattern()
    {
        var scene = PresetLibrary.Load("preset-scope");
        Assert.Equal(12, scene.Elements.Count);

        // 宽场口径：结构光栅保留但调制深度为 0（网站默认 1 = 结构光）
        var grating = scene.Elements.Single(e => e.Type == ElementType.Grating);
        Assert.Equal(0d, grating.GetDouble("depth", -1));
        Assert.Equal(3d, grating.GetDouble("period", -1));

        var laser = scene.Elements.Single(e => e.Type == ElementType.Laser);
        Assert.Equal(450d, laser.GetDouble("wavelength", -1));
        Assert.Equal("#0046ff", laser.GetString("color"));   // wlToColor(450)
        Assert.Equal(441d, laser.GetDouble("numRays", -1));  // 引擎会钳到 400

        var fluor = scene.Elements.Single(e => e.Type == ElementType.Fluorophore);
        Assert.Equal("snowflake", fluor.GetString("pattern"));
        Assert.Equal(4d, fluor.GetDouble("patternPeriod", -1));
        Assert.Equal("horizontal", fluor.GetString("emitMode"));
        Assert.Equal(1d, fluor.GetDouble("numRays", -1));
        Assert.Equal(90d, fluor.Yaw, 6);

        var dichroic = scene.Elements.Single(e => e.Type == ElementType.Dichroic);
        Assert.Equal(45d, dichroic.Yaw, 6);
        Assert.Equal(505d, dichroic.GetDouble("cutoff", -1));

        var dump = scene.Elements.Single(e => e.Type == ElementType.Dump);
        Assert.Equal(180d, dump.Yaw, 6);
    }

    [Fact]
    public void Load_Twice_ReturnsIndependentScenes()
    {
        var a = PresetLibrary.Load("preset-lens");
        var b = PresetLibrary.Load("preset-lens");
        Assert.NotSame(a, b);
        Assert.Equal(a.Elements.Count, b.Elements.Count);

        // Id 由「毫秒时间戳 + 类型内序号」生成，同一毫秒内两次加载可能相同；
        // 真正要保证的是两个场景互不影响，且单个场景内 Id 唯一。
        Assert.Equal(a.Elements.Count, a.Elements.Select(e => e.Id).Distinct().Count());
        var originalX = b.Elements[0].Pos.X;
        a.Elements[0].Pos = new System.Numerics.Vector3(999f, 0f, 100f);
        Assert.Equal(originalX, b.Elements[0].Pos.X);
    }

    [Fact]
    public void Load_UnknownPreset_Throws()
    {
        Assert.Throws<ArgumentException>(() => PresetLibrary.Load("no-such-preset"));
        Assert.Null(PresetLibrary.Find("no-such-preset"));
    }
}
