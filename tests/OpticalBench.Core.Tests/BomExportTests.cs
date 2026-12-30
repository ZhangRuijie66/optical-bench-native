using System.Numerics;
using OpticalBench.Core.Assembly;
using OpticalBench.Core.Catalog;
using OpticalBench.Core.Export;
using OpticalBench.Core.Model;
using OpticalBench.Core.Presets;

namespace OpticalBench.Core.Tests;

public sealed class BomExportTests
{
    private static Part AddPart(Scene scene, string modelKey)
    {
        var part = PartLibrary.Create(modelKey, scene);
        part.Pos = new Vector3(0, 0, 0);
        scene.AddPart(part);
        return part;
    }

    private static OpticalElement AddOptic(Scene scene, string libraryKey)
    {
        var el = ElementLibrary.Create(libraryKey, scene);
        scene.Add(el);
        return el;
    }

    [Fact]
    public void Build_GroupsPartsByModel_AndOpticsByType()
    {
        var scene = new Scene();
        // 底座在种类枚举里排最前、接杆排第三、镜架排第四
        AddPart(scene, "BE1");
        AddPart(scene, "BE1");
        AddPart(scene, "KM100");
        AddPart(scene, "TR100");
        AddPart(scene, "TR100");
        AddOptic(scene, "lens");
        AddOptic(scene, "lens");
        AddOptic(scene, "lens");
        AddOptic(scene, "laser");

        var rows = BomExport.Build(scene);

        // 结构件三行 + 光学件两行
        Assert.Equal(5, rows.Count);
        // 结构件按种类枚举顺序、同种类按型号字典序
        Assert.Equal(new[] { ("BE1", 2), ("TR100", 2), ("KM100", 1) },
            rows.Take(3).Select(r => (r.Model, r.Count)).ToArray());
        Assert.All(rows.Take(3), r => Assert.Equal(BomExport.PartCategory, r.Category));
        // 光学件排在结构件之后，按类型枚举顺序（Laser 在 Lens 之前）
        Assert.Equal(("laser", 1), (rows[3].Model, rows[3].Count));
        Assert.Equal(("lens", 3), (rows[4].Model, rows[4].Count));
        // 光学件行的名称是元件类型中文名
        Assert.Equal("薄透镜", rows[4].Name);
        Assert.Equal(BomExport.OpticCategory, rows[4].Category);
        // 结构件行的名称来自零件库标签
        Assert.Equal(PartLibrary.Get("KM100").Label, rows[2].Name);
    }

    [Fact]
    public void Build_UnknownModelKey_KeepsRow_WithKeyAsName()
    {
        var scene = new Scene();
        var part = AddPart(scene, "KM100");
        part.ModelKey = "NOPE-404";

        var rows = BomExport.Build(scene);

        var row = Assert.Single(rows);
        Assert.Equal("NOPE-404", row.Model);
        Assert.Equal("NOPE-404", row.Name);
        Assert.Equal(1, row.Count);
    }

    [Fact]
    public void Build_EmptyScene_ReturnsNoRows()
    {
        Assert.Empty(BomExport.Build(new Scene()));
    }

    [Fact]
    public void ToCsv_HasHeaderAndCrLf_AndEscapesCommasAndQuotes()
    {
        var rows = new List<BomRow>
        {
            new(BomExport.PartCategory, "KM100", "KM100 运动学镜架", 2),
            new("自定义", "X,\"Y\"", "带,逗号和\"引号\"", 1),
        };

        string csv = BomExport.ToCsv(rows);

        Assert.StartsWith("类别,型号,名称,数量\r\n", csv);
        Assert.Contains("结构件,KM100,KM100 运动学镜架,2\r\n", csv);
        Assert.Contains("自定义,\"X,\"\"Y\"\"\",\"带,逗号和\"\"引号\"\"\",1\r\n", csv);
        Assert.EndsWith("\r\n", csv);
    }

    [Fact]
    public void ToCsv_NoRows_HeaderOnly()
    {
        Assert.Equal("类别,型号,名称,数量\r\n", BomExport.ToCsv([]));
    }

    [Fact]
    public void Build_CountsMatchSceneTotals_OnEveryConvertedPreset()
    {
        foreach (var preset in PresetLibrary.All)
        {
            var scene = PresetLibrary.Load(preset.Id);
            LegacyAssembly.Convert(scene);

            var rows = BomExport.Build(scene);

            int partSum = rows.Where(r => r.Category == BomExport.PartCategory).Sum(r => r.Count);
            int opticSum = rows.Where(r => r.Category == BomExport.OpticCategory).Sum(r => r.Count);
            Assert.Equal(scene.Parts.Count, partSum);
            Assert.Equal(scene.Elements.Count, opticSum);
        }
    }
}
