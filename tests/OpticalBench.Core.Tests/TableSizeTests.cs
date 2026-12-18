using System.Numerics;
using OpticalBench.Core.Assembly;
using OpticalBench.Core.Catalog;
using OpticalBench.Core.Geometry;
using OpticalBench.Core.Model;
using OpticalBench.Core.Render;
using OpticalBench.Core.Serialization;
using OpticalBench.Core.Theme;

namespace OpticalBench.Core.Tests;

/// <summary>
/// 平台底板大小可变 / 可扩展：
/// 规格（TableSpec）存进 Scene 与存档；台面几何、孔阵（对孔格点）、光束裁剪盒、落下位置边界都跟着尺寸走。
/// </summary>
public class TableSizeTests
{
    [Fact]
    public void TableSpec_WithSize_ClampsAndKeepsHoleSpec()
    {
        var t = TableSpec.Default.WithSize(1800, 1200);
        Assert.Equal(1800f, t.SizeX);
        Assert.Equal(1200f, t.SizeY);
        Assert.Equal(TableSpec.Default.HolePitch, t.HolePitch);
        Assert.Equal(TableSpec.Default.HoleDiameter, t.HoleDiameter);
        Assert.Equal(TableSpec.Default.Thickness, t.Thickness);

        Assert.Equal(TableSpec.MinSize, TableSpec.Default.WithSize(10, 10).SizeX);
        Assert.Equal(TableSpec.MaxSize, TableSpec.Default.WithSize(99999, 99999).SizeY);
    }

    [Fact]
    public void SceneJson_RoundTripsCustomTableSize()
    {
        var scene = new Scene { Table = TableSpec.Default.WithSize(1500, 1000) };
        string json = SceneJson.Save(scene);
        Assert.Contains("\"table\"", json);
        var back = SceneJson.Load(json);
        Assert.Equal(1500f, back.Table.SizeX);
        Assert.Equal(1000f, back.Table.SizeY);
    }

    [Fact]
    public void SceneJson_OldSaveWithoutTable_FallsBackToDefault()
    {
        const string json = """{"app":"optical-bench","version":1,"elements":[]}""";
        var scene = SceneJson.Load(json);
        Assert.Equal(TableSpec.Default, scene.Table);
    }

    [Fact]
    public void SceneGeometry_UsesSceneTable()
    {
        var scene = new Scene { Table = TableSpec.Default.WithSize(1800, 1200) };
        var geo = SceneGeometry.Build(scene, new GeometryOptions());
        Assert.Equal(1800f, geo.Table.SizeX);
        Assert.Equal(1200f, geo.Table.SizeY);

        // 默认场景保持 1200×800
        Assert.Equal(TableSpec.Default, SceneGeometry.Build(new Scene(), new GeometryOptions()).Table);
    }

    [Fact]
    public void ForkClamp_HoleLattice_FollowsTableSize()
    {
        var (ox, oy, nx, ny, p) = ForkClamp.HoleLattice(TableSpec.Default.WithSize(1800, 1200));
        Assert.Equal(-887.5, ox, 6);
        Assert.Equal(-587.5, oy, 6);
        Assert.Equal(72, nx);
        Assert.Equal(48, ny);
        Assert.Equal(25, p, 6);
    }

    [Fact]
    public void ForkClamp_NearestHole_RegionOnlyCoveredAfterEnlargingTable()
    {
        var axis = new Vector3(700, 0, 0);   // 默认 1200×800 板外（半宽 600）
        var big = TableSpec.Default.WithSize(1800, 1200);

        Assert.Null(ForkClamp.NearestHoleInSlot(axis, 0, 40));
        var hole = ForkClamp.NearestHoleInSlot(axis, 0, 40, big);
        Assert.NotNull(hole);

        // 返回的孔落在槽口可滑范围里，并且确实是台面孔阵上的格点
        Assert.InRange(hole!.ScrewR, ForkClamp.SlotRange.Min - 0.01, ForkClamp.SlotRange.Max + 0.01);
        var (ox, oy, _, _, p) = ForkClamp.HoleLattice(big);
        double hx = axis.X + hole.ScrewR * Math.Cos(hole.AngleDeg * Math.PI / 180.0);
        double hy = axis.Y + hole.ScrewR * Math.Sin(hole.AngleDeg * Math.PI / 180.0);
        double fx = (hx - ox) / p, fy = (hy - oy) / p;
        Assert.True(Math.Abs(fx - Math.Round(fx)) < 1e-3, $"x={hx} 不在孔阵上");
        Assert.True(Math.Abs(fy - Math.Round(fy)) < 1e-3, $"y={hy} 不在孔阵上");
    }

    [Fact]
    public void ClampRig_BeginFix_UsesTheGivenTable()
    {
        var big = TableSpec.Default.WithSize(1800, 1200);
        var scene = new Scene { Table = big };
        var clamp = PartLibrary.CreateWithAttachments("CF125C", scene);
        clamp.Pos = new Vector3(700, 0, 0);   // 默认板外
        scene.AddPart(clamp);
        var screw = scene.ChildrenOf(clamp.Id).Single();

        // 用默认板找不到孔 → 不拧（不动）
        ClampRig.BeginFix(clamp, screw, clamp.Pos);
        Assert.False(screw.GetBool("fixed", false));
        Assert.False(ClampRig.IsAnimating(screw));

        // 用大底板：找得到孔 → 拧入动画，走完后 fixed = true 且角度 / 半径对齐孔位
        ClampRig.BeginFix(clamp, screw, clamp.Pos, big);
        Assert.True(ClampRig.IsAnimating(screw));
        for (int i = 0; i < 200 && ClampRig.IsAnimating(screw); i++)
            ClampRig.Advance(clamp, screw, 0.02);

        var state = ClampRig.ReadState(clamp, screw);
        Assert.True(state.Fixed, "大底板上应能拧入");

        var (ox, oy, _, _, p) = ForkClamp.HoleLattice(big);
        double r = state.ScrewR;
        double hx = clamp.Pos.X + r * Math.Cos(state.AngleDeg * Math.PI / 180.0);
        double hy = clamp.Pos.Y + r * Math.Sin(state.AngleDeg * Math.PI / 180.0);
        Assert.True(Math.Abs((hx - ox) / p - Math.Round((hx - ox) / p)) < 1e-2, $"x={hx} 不在孔阵上");
        Assert.True(Math.Abs((hy - oy) / p - Math.Round((hy - oy) / p)) < 1e-2, $"y={hy} 不在孔阵上");
    }

    [Fact]
    public void BeamClipBox_GrowsWithTable()
    {
        var beam = new Beam
        {
            Key = "test",
            Color = new SceneColor(1f, 0.2f, 0.2f),
            IsEmission = false,
            Sections = new[]
            {
                new BeamSection(new Vector3(800, 0, 100), 3f, 1f),
                new BeamSection(new Vector3(850, 0, 100), 3f, 1f),
            },
        };

        // 默认板：裁剪盒 X 到 660 → 这段 (800..850) 完全在盒外，被丢掉
        Assert.Empty(BeamMeshes.Build(new[] { beam }, false));

        // 加宽到 1800（半宽 900 + 60 = 960）→ 这段留在盒内，出网格
        Assert.NotEmpty(BeamMeshes.Build(new[] { beam }, false, TableSpec.Default.WithSize(1800, 1200)));
    }
}
