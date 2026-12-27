using System.Numerics;
using OpticalBench.Core.Model;
using OpticalBench.Core.Patterns;
using OpticalBench.Core.Render;
using OpticalBench.Core.Tracing;
using Xunit;

namespace OpticalBench.Core.Tests;

/// <summary>
/// B5 追迹结果缓存（<see cref="TraceCache"/>）的守卫测试。
/// <para>
/// 核心口径：签名必须覆盖 <see cref="RayTracer.Trace"/> 读到的每一项输入——漏一项就会静默返回陈旧结果，
/// 多写一项只是多追迹一次（安全方向）。因此这里逐项钉住「改了就必须未命中」，
/// 并钉住「命中时返回的结果与重新追迹逐项相同」。
/// </para>
/// </summary>
public class TraceCacheTests
{
    // ------------------------------------------------------------------ 工具

    private static OpticalElement El(string id, ElementType type, double x, double y, double z,
        double yaw = 0, bool faceBase = true, params (string Key, object Value)[] ps)
    {
        var el = new OpticalElement
        {
            Id = id,
            Type = type,
            Pos = new Vector3((float)x, (float)y, (float)z),
            Yaw = yaw,
            FaceBase = faceBase,
        };
        foreach (var (key, value) in ps) el.Params.SetValue(key, value);
        return el;
    }

    private static Scene S(params OpticalElement[] elements)
    {
        var scene = new Scene();
        scene.Elements.AddRange(elements);
        return scene;
    }

    /// <summary>点源 → 透镜 → 光屏：既有光线折线，又有屏上命中与元件击中统计。</summary>
    private static Scene Basic() => S(
        El("s", ElementType.Point, -300, 0, 100, 0, true, ("numRays", 9.0), ("fan", 20.0)),
        El("l", ElementType.Lens, 0, 0, 100, 0, true, ("f", 100.0), ("diameter", 80.0)),
        El("sc", ElementType.Screen, 150, 0, 100, 0, true, ("width", 60.0), ("height", 60.0)));

    private static TraceOptions Opt() => new() { MaxSegments = 48 };

    private static void AssertSameResult(TraceResult a, TraceResult b)
    {
        Assert.Equal(a.Truncated, b.Truncated);
        Assert.Equal(a.DroppedPaths, b.DroppedPaths);

        Assert.Equal(a.Rays.Count, b.Rays.Count);
        for (int i = 0; i < a.Rays.Count; i++)
        {
            RayPolyline ra = a.Rays[i], rb = b.Rays[i];
            Assert.Equal(ra.Points.Length, rb.Points.Length);
            for (int k = 0; k < ra.Points.Length; k++) Assert.Equal(ra.Points[k], rb.Points[k]);
            Assert.Equal(ra.Color.R, rb.Color.R);
            Assert.Equal(ra.Color.G, rb.Color.G);
            Assert.Equal(ra.Color.B, rb.Color.B);
            Assert.Equal(ra.Intensity, rb.Intensity);
            Assert.Equal(ra.IsEmission, rb.IsEmission);
        }

        Assert.Equal(a.RayIntensities.Count, b.RayIntensities.Count);
        for (int i = 0; i < a.RayIntensities.Count; i++)
            Assert.Equal(a.RayIntensities[i], b.RayIntensities[i]);

        Assert.Equal(a.ScreenHits.Count, b.ScreenHits.Count);
        foreach (var kv in a.ScreenHits)
        {
            Assert.True(b.ScreenHits.TryGetValue(kv.Key, out var other), $"缺少光屏 {kv.Key}");
            Assert.Equal(kv.Value.Count, other!.Count);
            for (int i = 0; i < kv.Value.Count; i++) Assert.Equal(kv.Value[i], other[i]);
        }

        Assert.Equal(a.Blocked.Count, b.Blocked.Count);
        for (int i = 0; i < a.Blocked.Count; i++) Assert.Equal(a.Blocked[i], b.Blocked[i]);

        Assert.Equal(a.ElemHits.Count, b.ElemHits.Count);
        foreach (var kv in a.ElemHits)
        {
            Assert.True(b.ElemHits.TryGetValue(kv.Key, out var other), $"缺少元件 {kv.Key}");
            Assert.Equal(kv.Value, other);
        }

        Assert.Equal(a.Beams.Count, b.Beams.Count);
        for (int i = 0; i < a.Beams.Count; i++)
        {
            Assert.Equal(a.Beams[i].Key, b.Beams[i].Key);
            Assert.Equal(a.Beams[i].IsEmission, b.Beams[i].IsEmission);
            Assert.Equal(a.Beams[i].Sections.Count, b.Beams[i].Sections.Count);
            for (int k = 0; k < a.Beams[i].Sections.Count; k++)
                Assert.Equal(a.Beams[i].Sections[k], b.Beams[i].Sections[k]);
        }
    }

    // ================================================================== 命中

    [Fact]
    public void Hit_WhenNothingChanged_ReturnsSameInstance()
    {
        var cache = new TraceCache();
        var scene = Basic();
        var options = Opt();

        var first = TraceCache.TraceCached(scene, options, cache);
        var second = TraceCache.TraceCached(scene, options, cache);

        Assert.Same(first, second);
        Assert.Equal(1, cache.Hits);
        Assert.Equal(1, cache.Misses);
    }

    [Fact]
    public void Hit_IsContentBased_AcrossSeparatelyBuiltIdenticalScenes()
    {
        // 装配解析每帧都会重建 TraceScene 实例；签名必须按内容而不是按实例，否则永远命中不了。
        var cache = new TraceCache();
        var first = TraceCache.TraceCached(Basic(), Opt(), cache);
        var second = TraceCache.TraceCached(Basic(), Opt(), cache);

        Assert.Same(first, second);
        Assert.Equal(1, cache.Hits);
    }

    [Fact]
    public void CachedResult_EqualsFreshTrace()
    {
        var cache = new TraceCache();
        var scene = Basic();
        var options = Opt();

        var cached = TraceCache.TraceCached(scene, options, cache);
        var again = TraceCache.TraceCached(scene, options, cache);
        var fresh = RayTracer.Trace(Basic(), Opt());

        AssertSameResult(cached, again);
        AssertSameResult(cached, fresh);
    }

    [Fact]
    public void TraceCached_WithoutCache_EqualsDirectTrace()
    {
        var viaHelper = TraceCache.TraceCached(Basic(), Opt(), cache: null);
        var direct = RayTracer.Trace(Basic(), Opt());
        AssertSameResult(viaHelper, direct);
    }

    [Fact]
    public void Clear_ForcesMiss()
    {
        var cache = new TraceCache();
        var scene = Basic();
        var options = Opt();

        TraceCache.TraceCached(scene, options, cache);
        Assert.True(cache.HasEntry);
        cache.Clear();
        Assert.False(cache.HasEntry);

        // 清空后同一输入必须重新追迹（未命中），而不是拿回上一份结果。
        var afterClear = TraceCache.TraceCached(scene, options, cache);
        Assert.Equal(0, cache.Hits);
        Assert.Equal(2, cache.Misses);
        AssertSameResult(afterClear, RayTracer.Trace(scene, options));

        // 再追一次才重新命中。
        TraceCache.TraceCached(scene, options, cache);
        Assert.Equal(1, cache.Hits);
    }

    // ================================================================== 未命中：元件输入

    [Fact]
    public void Miss_WhenElementPoseChanges()
    {
        var cache = new TraceCache();
        var scene = Basic();
        var options = Opt();
        TraceCache.TraceCached(scene, options, cache);

        scene.Elements[1].Pos = new Vector3(0f, 5f, 100f);
        var after = TraceCache.TraceCached(scene, options, cache);

        Assert.Equal(0, cache.Hits);
        Assert.Equal(2, cache.Misses);
        AssertSameResult(after, RayTracer.Trace(scene, options));
    }

    [Fact]
    public void Miss_WhenElementAngleChanges()
    {
        var cache = new TraceCache();
        var scene = Basic();
        var options = Opt();
        TraceCache.TraceCached(scene, options, cache);

        scene.Elements[1].Yaw = 3.0;
        TraceCache.TraceCached(scene, options, cache);

        Assert.Equal(0, cache.Hits);
    }

    [Fact]
    public void Miss_WhenElementParamChanges()
    {
        var cache = new TraceCache();
        var scene = Basic();
        var options = Opt();
        TraceCache.TraceCached(scene, options, cache);

        scene.Elements[1].Params.SetValue("f", 120.0);
        TraceCache.TraceCached(scene, options, cache);

        Assert.Equal(0, cache.Hits);
    }

    [Fact]
    public void Miss_WhenParamTypeChangesWithSameText()
    {
        // 参数袋按类型签名：int 100 与 double 100 必须视为不同输入（追迹读的是 GetDouble 的兜底路径，
        // 但类型变化可能改变别的读取路径，保守起见必须未命中）。
        var cache = new TraceCache();
        var scene = Basic();
        var options = Opt();
        TraceCache.TraceCached(scene, options, cache);

        scene.Elements[1].Params.SetValue("f", 100);
        TraceCache.TraceCached(scene, options, cache);

        Assert.Equal(0, cache.Hits);
    }

    [Fact]
    public void Miss_WhenElementOrderChanges()
    {
        // 追迹按元素顺序发射光源、构建 optics 数组；顺序变化可能改变并列命中的取舍，必须未命中。
        var cache = new TraceCache();
        var scene = Basic();
        var options = Opt();
        TraceCache.TraceCached(scene, options, cache);

        (scene.Elements[1], scene.Elements[2]) = (scene.Elements[2], scene.Elements[1]);
        TraceCache.TraceCached(scene, options, cache);

        Assert.Equal(0, cache.Hits);
    }

    [Fact]
    public void Miss_WhenElementVisibilityChanges()
    {
        var cache = new TraceCache();
        var scene = Basic();
        var options = Opt();
        TraceCache.TraceCached(scene, options, cache);

        scene.Elements[2].Visible = false;
        TraceCache.TraceCached(scene, options, cache);

        Assert.Equal(0, cache.Hits);
    }

    [Fact]
    public void Miss_WhenInvisibleElementParamChanges()
    {
        // 不可见元件当前不参与追迹，但签名仍覆盖它：多算一次是安全方向，漏算会静默出错。
        var cache = new TraceCache();
        var scene = Basic();
        var options = Opt();
        scene.Elements[2].Visible = false;
        TraceCache.TraceCached(scene, options, cache);

        scene.Elements[2].Params.SetValue("width", 80.0);
        TraceCache.TraceCached(scene, options, cache);

        Assert.Equal(0, cache.Hits);
    }

    [Fact]
    public void Miss_WhenElementCountChanges()
    {
        var cache = new TraceCache();
        var scene = Basic();
        var options = Opt();
        TraceCache.TraceCached(scene, options, cache);

        scene.Elements.Add(El("m", ElementType.Mirror, 80, 0, 100, 45));
        TraceCache.TraceCached(scene, options, cache);

        Assert.Equal(0, cache.Hits);
    }

    [Fact]
    public void Miss_WhenElementRenamed()
    {
        // Name 不参与追迹，但签名刻意覆盖全部字段：改名多追迹一次属于安全方向。
        var cache = new TraceCache();
        var scene = Basic();
        var options = Opt();
        TraceCache.TraceCached(scene, options, cache);

        scene.Elements[1].Name = "改名后的透镜";
        TraceCache.TraceCached(scene, options, cache);

        Assert.Equal(0, cache.Hits);
    }

    // ================================================================== 未命中：选项与贴图

    [Fact]
    public void Miss_WhenAnyTraceOptionChanges()
    {
        var mutations = new (string Name, Action<TraceOptions> Mutate)[]
        {
            ("MaxSegments", o => o.MaxSegments = 24),
            ("MaxLength", o => o.MaxLength = 4000),
            ("MaxSplits", o => o.MaxSplits = 1),
            ("MaxPaths", o => o.MaxPaths = 10),
            ("Dispersion", o => o.Dispersion = true),
            ("CollectElementHits", o => o.CollectElementHits = false),
        };

        foreach (var (name, mutate) in mutations)
        {
            var cache = new TraceCache();
            var scene = Basic();
            var options = Opt();
            TraceCache.TraceCached(scene, options, cache);

            mutate(options);
            TraceCache.TraceCached(scene, options, cache);

            Assert.True(cache.Hits == 0, $"改了 {name} 之后必须未命中，实际命中 {cache.Hits} 次");
        }
    }

    [Fact]
    public void Miss_WhenPatternsGoFromNullToPresent()
    {
        var cache = new TraceCache();
        var scene = Basic();
        var options = Opt();
        TraceCache.TraceCached(scene, options, cache);

        options.Patterns = new Dictionary<string, PatternBitmap>(StringComparer.Ordinal)
        {
            ["sc"] = PatternBitmap.Create(4, 4),
        };
        TraceCache.TraceCached(scene, options, cache);

        Assert.Equal(0, cache.Hits);
    }

    [Fact]
    public void Miss_WhenPatternContentChangesInPlace()
    {
        // 贴图按内容签名：PatternBinder 每帧都生成新实例，按引用签名会永远未命中；
        // 反过来，内容被原地改写时必须未命中，否则会拿到陈旧图案的追迹结果。
        var cache = new TraceCache();
        var scene = Basic();
        var bitmap = PatternBitmap.Create(4, 4);
        var options = Opt();
        options.Patterns = new Dictionary<string, PatternBitmap>(StringComparer.Ordinal) { ["sc"] = bitmap };
        TraceCache.TraceCached(scene, options, cache);

        bitmap.Data[0] = 200;
        TraceCache.TraceCached(scene, options, cache);

        Assert.Equal(0, cache.Hits);
    }

    [Fact]
    public void Hit_WhenPatternInstanceChangesButContentIsEqual()
    {
        var cache = new TraceCache();
        var scene = Basic();
        var options = Opt();
        var first = PatternBitmap.Create(4, 4);
        first.Data[0] = 200;
        options.Patterns = new Dictionary<string, PatternBitmap>(StringComparer.Ordinal) { ["sc"] = first };
        TraceCache.TraceCached(scene, options, cache);

        var second = PatternBitmap.Create(4, 4);
        second.Data[0] = 200;
        options.Patterns = new Dictionary<string, PatternBitmap>(StringComparer.Ordinal) { ["sc"] = second };
        TraceCache.TraceCached(scene, options, cache);

        Assert.Equal(1, cache.Hits);
    }

    // ================================================================== 口径：与追迹无关的输入

    [Fact]
    public void Hit_WhenTableSizeOrPartsChange()
    {
        // 追迹不读台面与零件：底板尺寸变化、增删零件不应让缓存失效（否则改底板会白白重追迹）。
        var cache = new TraceCache();
        var scene = Basic();
        var options = Opt();
        TraceCache.TraceCached(scene, options, cache);

        scene.Table = scene.Table with { SizeX = 2000f };
        TraceCache.TraceCached(scene, options, cache);
        Assert.Equal(1, cache.Hits);

        var before = TraceCache.SignatureOf(scene, options);
        scene.Parts.Add(new Part { Id = "p1", ModelKey = "TR2" });
        Assert.Equal(before, TraceCache.SignatureOf(scene, options));
    }

    [Fact]
    public void Store_ThenMutateScene_DoesNotReturnStaleResult()
    {
        var cache = new TraceCache();
        var scene = Basic();
        var options = Opt();
        var stored = TraceCache.TraceCached(scene, options, cache);

        // 写入缓存之后再改场景：签名必须随之变化，绝不能把旧结果当成新输入的结果返回。
        scene.Elements[0].Params.SetValue("numRays", 3.0);
        var after = TraceCache.TraceCached(scene, options, cache);

        Assert.NotSame(stored, after);
        AssertSameResult(after, RayTracer.Trace(scene, options));
    }
}
