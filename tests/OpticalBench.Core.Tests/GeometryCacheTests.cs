using System.Numerics;
using OpticalBench.Core.Assembly;
using OpticalBench.Core.Geometry;
using OpticalBench.Core.Model;
using OpticalBench.Core.Patterns;
using OpticalBench.Core.Presets;
using OpticalBench.Core.Render;

namespace OpticalBench.Core.Tests;

/// <summary>
/// 几何 memo 缓存：未变实体复用同一批数组实例，变化实体按签名失效。
/// 渲染层以数组引用识别网格，因此这里直接比较引用。
/// </summary>
public class GeometryCacheTests
{
    /// <summary>预设要先做旧装配转换才有零件（与界面 / 性能探针同一口径）。</summary>
    private static Scene Load(string id)
    {
        var scene = PresetLibrary.Load(id);
        LegacyAssembly.Convert(scene);
        double requestedZ = scene.Elements.Count > 0 ? scene.Elements[0].Pos.Z : 100d;
        AssemblyResolver.AlignAxis(scene, requestedZ);
        return scene;
    }

    private static GeometryOptions Options(Scene scene, bool dark = true) => new()
    {
        Resolved = AssemblyResolver.Resolve(scene),
        IsDark = dark,
        ShowIncidentRays = true,
        ShowEmissionRays = true,
        ShowBeams = false,
    };

    private static int Reused(RenderScene a, RenderScene b)
    {
        int n = 0;
        for (int i = 0; i < Math.Min(a.Meshes.Count, b.Meshes.Count); i++)
        {
            var x = a.Meshes[i]; var y = b.Meshes[i];
            if (ReferenceEquals(x.Positions, y.Positions) &&
                ReferenceEquals(x.Normals, y.Normals) &&
                ReferenceEquals(x.Indices, y.Indices) &&
                ReferenceEquals(x.Uvs, y.Uvs) &&
                ReferenceEquals(x.Texture, y.Texture))
                n++;
        }
        return n;
    }

    private static void AssertSameContent(RenderScene a, RenderScene b)
    {
        Assert.Equal(a.Meshes.Count, b.Meshes.Count);
        for (int i = 0; i < a.Meshes.Count; i++)
        {
            var x = a.Meshes[i]; var y = b.Meshes[i];
            Assert.Equal(x.Tag, y.Tag);
            Assert.Equal(x.Material, y.Material);
            Assert.Equal(x.IsBody, y.IsBody);
            Assert.Equal(x.IsPickable, y.IsPickable);
            Assert.Equal(x.Positions, y.Positions);
            Assert.Equal(x.Normals, y.Normals);
            Assert.Equal(x.Indices, y.Indices);
            if (x.Uvs is null) Assert.Null(y.Uvs); else Assert.Equal(x.Uvs, y.Uvs);
            if (x.Texture is null) Assert.Null(y.Texture);
            else
            {
                Assert.NotNull(y.Texture);
                Assert.Equal(x.Texture.Width, y.Texture.Width);
                Assert.Equal(x.Texture.Height, y.Texture.Height);
                Assert.Equal(x.Texture.Data, y.Texture.Data);
            }
        }
    }

    [Fact]
    public void TwoBuilds_SameScene_ReuseEveryMeshArray()
    {
        var scene = Load("preset-scope");
        var cache = new GeometryCache();
        var opt = Options(scene);

        var first = SceneGeometry.Build(scene, opt, cache);
        var second = SceneGeometry.Build(scene, opt, cache);

        Assert.True(first.Meshes.Count > 50);
        Assert.Equal(first.Meshes.Count, second.Meshes.Count);
        Assert.Equal(first.Meshes.Count, Reused(first, second));
        Assert.True(cache.Hits > 0);
    }

    [Fact]
    public void MovingPart_RebuildsOnlyThatAssembly()
    {
        var scene = Load("preset-lens");
        var cache = new GeometryCache();
        var first = SceneGeometry.Build(scene, Options(scene), cache);

        var moved = scene.Parts.First(p => p.ParentId is null);
        var affected = new HashSet<string>(StringComparer.Ordinal);
        void Collect(string id)
        {
            affected.Add(id);
            foreach (var child in scene.ChildrenOf(id)) Collect(child.Id);
            var optic = scene.OpticIn(id);
            if (optic is not null) affected.Add(optic.Id);
        }
        Collect(moved.Id);

        moved.Pos = new Vector3(moved.Pos.X + 40f, moved.Pos.Y, moved.Pos.Z);
        var second = SceneGeometry.Build(scene, Options(scene), cache);

        Assert.Equal(first.Meshes.Count, second.Meshes.Count);
        int changed = 0, unchanged = 0;
        for (int i = 0; i < first.Meshes.Count; i++)
        {
            var tagRoot = first.Meshes[i].Tag.Split('#')[0];
            bool same = ReferenceEquals(first.Meshes[i].Positions, second.Meshes[i].Positions);
            if (affected.Contains(tagRoot))
            {
                if (!same) changed++;
            }
            else
            {
                if (same) unchanged++;
                else Assert.Fail($"无关实体 '{tagRoot}' 被误判为变化（第 {i} 块网格）");
            }
        }
        Assert.True(changed > 0, "被拖动的零件必须重建");
        Assert.True(unchanged > 0, "其它实体必须继续复用");
    }

    [Fact]
    public void ChangingPartParam_OnlyThatPartRebuilds()
    {
        var scene = Load("preset-scope");
        var cache = new GeometryCache();
        var first = SceneGeometry.Build(scene, Options(scene), cache);

        var target = scene.Parts.First(p => p.Visible);
        target.Params.Set("__memo_probe__", 1d);
        var second = SceneGeometry.Build(scene, Options(scene), cache);

        int changed = 0, unchanged = 0;
        for (int i = 0; i < first.Meshes.Count; i++)
        {
            var tagRoot = first.Meshes[i].Tag.Split('#')[0];
            bool same = ReferenceEquals(first.Meshes[i].Positions, second.Meshes[i].Positions);
            if (string.Equals(tagRoot, target.Id, StringComparison.Ordinal))
            {
                if (!same) changed++;
            }
            else if (same) unchanged++;
            else Assert.Fail($"参数未变的实体 '{tagRoot}' 被误判为变化");
        }
        Assert.True(changed > 0);
        Assert.True(unchanged > 0);
    }

    [Fact]
    public void SwitchingTheme_RebuildsEveryMesh()
    {
        var scene = Load("preset-scope");
        var cache = new GeometryCache();
        var light = SceneGeometry.Build(scene, Options(scene, dark: false), cache);
        var dark = SceneGeometry.Build(scene, Options(scene, dark: true), cache);

        Assert.Equal(light.Meshes.Count, dark.Meshes.Count);
        Assert.Equal(0, Reused(light, dark));
    }

    [Fact]
    public void DiscardingCache_ProducesIdenticalFreshGeometry()
    {
        var scene = Load("preset-lens");
        var oldCache = new GeometryCache();
        SceneGeometry.Build(scene, Options(scene), oldCache);

        var moved = scene.Parts.First(p => p.ParentId is null);
        moved.Pos = new Vector3(moved.Pos.X + 40f, moved.Pos.Y, moved.Pos.Z);
        var opt = Options(scene);

        var withNewCache = SceneGeometry.Build(scene, opt, new GeometryCache());
        var fresh = SceneGeometry.Build(scene, opt);
        AssertSameContent(withNewCache, fresh);
    }

    [Fact]
    public void WithoutCache_BehaviorMatchesCachedBuild()
    {
        var scene = Load("preset-scope");
        var opt = Options(scene);
        var fresh = SceneGeometry.Build(scene, opt);
        var cached = SceneGeometry.Build(scene, opt, new GeometryCache());
        AssertSameContent(fresh, cached);
    }

    [Fact]
    public void BeamSectionsChange_OnlyBeamMeshesRebuild()
    {
        var scene = new Scene();
        var cache = new GeometryCache();
        var beam = new Beam
        {
            Key = "laser>screen",
            Color = new OpticalBench.Core.Theme.SceneColor(1f, 0f, 0f),
            IsEmission = false,
            Sections =
            [
                new BeamSection(new Vector3(-100, 0, 100), 5f, 1f),
                new BeamSection(new Vector3(100, 0, 100), 8f, 1f),
            ],
        };
        GeometryOptions opt(bool dark) => new()
        {
            Resolved = AssemblyResolver.Resolve(scene),
            IsDark = dark,
            ShowBeams = true,
            Beams = [beam],
        };

        Beam WithRadius(float r) => new()
        {
            Key = beam.Key,
            Color = beam.Color,
            IsEmission = beam.IsEmission,
            Sections = [beam.Sections[0], beam.Sections[1] with { Radius = r }],
        };

        var first = SceneGeometry.Build(scene, opt(false), cache);
        var second = SceneGeometry.Build(scene, opt(false), cache);
        Assert.True(first.Meshes.Count > 0);
        Assert.Equal(first.Meshes.Count, Reused(first, second));

        beam = WithRadius(12f);
        var third = SceneGeometry.Build(scene, opt(false), cache);
        Assert.Equal(first.Meshes.Count, third.Meshes.Count);
        Assert.Equal(0, Reused(second, third));
    }

    [Fact]
    public void WithBeams_CachedBuildMatchesNoCacheBuild()
    {
        var scene = Load("preset-scope");
        var resolved = AssemblyResolver.Resolve(scene);
        var traced = resolved.TraceScene;
        var trace = OpticalBench.Core.Tracing.RayTracer.Trace(traced,
            new OpticalBench.Core.Tracing.TraceOptions
            {
                MaxSegments = 48,
                Patterns = PatternBinder.Build(traced),
            });
        GeometryOptions Opt() => new()
        {
            Resolved = resolved,
            IsDark = true,
            ShowBeams = true,
            Beams = trace.Beams,
        };
        var fresh = SceneGeometry.Build(scene, Opt());
        var cached = SceneGeometry.Build(scene, Opt(), new GeometryCache());
        AssertSameContent(fresh, cached);
        Assert.Contains(fresh.Meshes, m => string.Equals(m.Tag, "beam", StringComparison.Ordinal));
    }

    [Fact]
    public void CacheHasUpperBound()
    {
        var scene = Load("preset-scope");
        var cache = new GeometryCache(maxEntries: 4);
        var opt = Options(scene);
        SceneGeometry.Build(scene, opt, cache);
        Assert.True(cache.Count <= 4);
        SceneGeometry.Build(scene, opt, cache);
        Assert.True(cache.Count <= 4);
    }

    [Fact]
    public void TextureParameterChange_RebuildsItsMesh()
    {
        var scene = Load("preset-scope");
        var fluor = scene.Elements.First(e => e.Type == ElementType.Fluorophore);
        var cache = new GeometryCache();
        var first = SceneGeometry.Build(scene, Options(scene), cache);

        fluor.Params.Set("pattern", "horizontal");
        var second = SceneGeometry.Build(scene, Options(scene), cache);

        Assert.Contains(first.Meshes, m => m.Texture is not null);
        // 镜架的网格也取决于装在里面的光学件参数，属于联动失效范围。
        var affected = new HashSet<string>(scene.Parts
            .Where(p => scene.OpticIn(p.Id)?.Id == fluor.Id)
            .Select(p => p.Id), StringComparer.Ordinal) { fluor.Id };
        int changedFluor = 0, unchangedOthers = 0;
        for (int i = 0; i < first.Meshes.Count; i++)
        {
            var tagRoot = first.Meshes[i].Tag.Split('#')[0];
            bool same = ReferenceEquals(first.Meshes[i].Positions, second.Meshes[i].Positions);
            if (affected.Contains(tagRoot))
            {
                if (!same) changedFluor++;
            }
            else if (same) unchangedOthers++;
            else Assert.Fail($"未修改的实体 '{tagRoot}' 被误判为变化");
        }
        Assert.True(changedFluor > 0);
        Assert.True(unchangedOthers > 0);
    }
}
