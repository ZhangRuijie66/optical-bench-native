using System.Globalization;
using System.Numerics;
using System.Text;
using OpticalBench.Core.Assembly;
using OpticalBench.Core.Model;
using OpticalBench.Core.Patterns;
using OpticalBench.Core.Render;
using OpticalBench.Core.Theme;
using OpticalBench.Core.Tracing;

namespace OpticalBench.Core.Geometry;

/// <summary>
/// 几何 memo 缓存。渲染层以数组引用识别「同一份几何」(<c>Renderer.MeshKey</c>)，
/// 因此这里按「实体 id + 决定几何的输入签名」保存上一次构建出的 <see cref="MeshPart"/> 列表：
/// 签名不变就复用同一批数组实例，未变实体在渲染层的 GPU 网格缓存自然命中。
/// <para>
/// 缓存只省计算：命中时返回的数组与重新构建逐位相同，不改动任何数值。
/// 不传缓存时 <see cref="SceneGeometry.Build(Scene, GeometryOptions, GeometryCache?)"/> 的行为与改动前完全一致。
/// </para>
/// <para>场景整体替换时调用方应丢弃本对象（或调用 <see cref="Clear"/>）。</para>
/// </summary>
public sealed class GeometryCache
{
    /// <summary>默认条目上限（零件 / 元件 / 光束各占一条）。</summary>
    public const int DefaultMaxEntries = 4096;

    private sealed class Entry
    {
        public required string Signature { get; init; }
        public required IReadOnlyList<MeshPart> Meshes { get; init; }
        public long LastUsed;
    }

    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly int _maxEntries;
    private long _generation;

    public GeometryCache(int maxEntries = DefaultMaxEntries)
    {
        if (maxEntries < 1) throw new ArgumentOutOfRangeException(nameof(maxEntries));
        _maxEntries = maxEntries;
    }

    /// <summary>当前缓存条目数。</summary>
    public int Count => _entries.Count;

    /// <summary>累计命中 / 未命中次数（探针与测试可读）。</summary>
    public long Hits { get; private set; }
    public long Misses { get; private set; }

    /// <summary>丢弃全部条目（场景整体替换 / 需要强制重算时调用）。</summary>
    public void Clear()
    {
        _entries.Clear();
        _generation++;
    }

    internal IReadOnlyList<MeshPart>? Get(string key, string signature)
    {
        if (!_entries.TryGetValue(key, out var entry) ||
            !string.Equals(entry.Signature, signature, StringComparison.Ordinal))
        {
            Misses++;
            return null;
        }
        entry.LastUsed = ++_generation;
        Hits++;
        return entry.Meshes;
    }

    internal void Put(string key, string signature, IReadOnlyList<MeshPart> meshes)
    {
        _entries[key] = new Entry
        {
            Signature = signature,
            Meshes = meshes,
            LastUsed = ++_generation,
        };
        if (_entries.Count > _maxEntries) Trim();
    }

    /// <summary>超过上限时按最近使用时间淘汰到 3/4，避免每次都触发。</summary>
    private void Trim()
    {
        int target = Math.Max(1, _maxEntries * 3 / 4);
        int remove = _entries.Count - target;
        if (remove <= 0) return;
        foreach (var key in _entries.OrderBy(kv => kv.Value.LastUsed).Take(remove).Select(kv => kv.Key).ToArray())
            _entries.Remove(key);
    }
}

/// <summary>
/// 输入签名。签名必须覆盖构建函数真正读到的全部输入，漏一个就会渲染出脏数据：
/// <para>零件：自身字段 + 全部参数袋 + 解析后的位姿 + isDark + back + 镜架里的光学件 +
/// 压块的子螺丝 / 螺丝的父压块（含动画帧）+ 笼式链上其它笼板（含各自解析位姿）。</para>
/// <para>元件：自身字段 + 全部参数袋 + 解析后的位姿 + isDark + back + 贴图内容。</para>
/// <para>光束：Key + IsEmission + 颜色 + 每条截面的圆心 / 半径 / 强度 + isDark + 台面规格。</para>
/// </summary>
internal static class GeometrySignature
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public static string Part(Scene scene, ResolvedScene resolved, Part part, bool isDark, int back)
    {
        // 与 PartMeshes.Build 同源的缺省补齐：缺省值写回 Params 是构建本身就会发生的副作用，
        // 提前到这里做可保证「首次构建」与「后续构建」的签名一致（否则缺省件会多 miss 一次）。
        if (part.Kind == PartKind.Clamp)
        {
            ClampRig.EnsureState(part, scene.ChildrenOf(part.Id).FirstOrDefault(p => p.Kind == PartKind.Screw));
        }
        else if (part.Kind == PartKind.Screw && part.ParentId is not null)
        {
            var clamp = scene.FindPart(part.ParentId);
            if (clamp is not null) ClampRig.EnsureState(clamp, part);
        }

        var sb = new StringBuilder(512);
        Tag(sb, "P");
        PartCore(sb, part);
        ResolvedPartCore(sb, resolved.Part(part.Id));
        Num(sb, back);
        Bool(sb, isDark);
        Anim(sb, part);

        // 镜架几何取决于装在里面的光学件（直径 / 类型 / 位姿）。
        var optic = scene.OpticIn(part.Id);
        if (optic is null) Tag(sb, "optic:none");
        else
        {
            Tag(sb, "optic");
            ElementCore(sb, optic);
            ResolvedOpticCore(sb, resolved.Optic(optic.Id));
        }

        // 压块读子螺丝的角度 / 半径 / 动画；螺丝读父压块的解析位姿与状态。
        if (part.Kind == PartKind.Clamp)
        {
            foreach (var screw in scene.ChildrenOf(part.Id))
            {
                Tag(sb, "child");
                PartCore(sb, screw);
                ResolvedPartCore(sb, resolved.Part(screw.Id));
                Anim(sb, screw);
            }
            var st = ClampRig.ReadState(part, scene.ChildrenOf(part.Id).FirstOrDefault(p => p.Kind == PartKind.Screw));
            Num(sb, st.AngleDeg); Num(sb, st.ScrewR); Bool(sb, st.Fixed);
        }
        if (part.Kind == PartKind.Screw && part.ParentId is not null)
        {
            var clamp = scene.FindPart(part.ParentId);
            if (clamp is not null)
            {
                Tag(sb, "parent");
                PartCore(sb, clamp);
                ResolvedPartCore(sb, resolved.Part(clamp.Id));
                Anim(sb, clamp);
                var st = ClampRig.ReadState(clamp, part);
                Num(sb, st.AngleDeg); Num(sb, st.ScrewR); Bool(sb, st.Fixed);
            }
        }

        // 同轴笼板的长笼杆由整条链的首尾板决定，链上任一板变化都要重算链首的网格。
        if (part.Kind == PartKind.Mount && CageChain.IsCagePlate(part, out _))
        {
            foreach (var node in CageChain.ChainOf(scene, resolved, part.Id))
            {
                Tag(sb, "cage");
                PartCore(sb, node.Part);
                ResolvedPartCore(sb, node.State);
                Num(sb, node.Along); Num(sb, node.HalfThick);
                Anim(sb, node.Part);
            }
        }

        return sb.ToString();
    }

    public static string Element(OpticalElement element, ResolvedOptic? state, bool isDark, int back,
        PatternBitmap? texture)
    {
        var sb = new StringBuilder(384);
        Tag(sb, "E");
        ElementCore(sb, element);
        ResolvedOpticCore(sb, state);
        Num(sb, back);
        Bool(sb, isDark);
        Texture(sb, texture);
        return sb.ToString();
    }

    public static string Beam(Beam beam, bool isDark, TableSpec table)
    {
        var sb = new StringBuilder(512);
        Tag(sb, "B");
        Str(sb, beam.Key);
        Color(sb, beam.Color);
        Bool(sb, beam.IsEmission);
        if (beam.Sections is not null)
            foreach (var s in beam.Sections)
            {
                Vec(sb, s.Center);
                Num(sb, s.Radius);
                Num(sb, s.Intensity);
            }
        Bool(sb, isDark);
        Table(sb, table);
        return sb.ToString();
    }

    /// <summary>
    /// 追迹输入签名（<see cref="TraceCache"/> 用）。
    /// <para>
    /// <c>RayTracer.Trace</c> 只读 <c>scene.Elements</c>（按顺序：可见光源依次发射，其余元件按顺序作为 optics）
    /// 与 <see cref="TraceOptions"/>（<c>PreparedElement.Prepare</c> 另读 <c>options.Patterns</c>），
    /// 不读零件与台面。因此这里按顺序写出每个元件的全部字段与参数袋，再写出全部选项与贴图内容。
    /// </para>
    /// <para>
    /// 不写零件 / 台面是刻意的：追迹不读它们，写进去只会让底板尺寸变化之类无关改动白白多追迹一次。
    /// 若将来 <c>RayTracer</c> 开始读零件或台面，<b>必须</b>同步在这里补上，否则缓存会静默返回陈旧结果。
    /// </para>
    /// </summary>
    public static string TraceInputs(Scene scene, TraceOptions options)
    {
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentNullException.ThrowIfNull(options);

        var sb = new StringBuilder(1024);
        Tag(sb, "T");
        Num(sb, scene.Elements.Count);
        foreach (var el in scene.Elements) ElementCore(sb, el);

        Tag(sb, "opt");
        Num(sb, options.MaxSegments);
        Num(sb, options.MaxLength);
        Num(sb, options.MaxSplits);
        Bool(sb, options.Dispersion);
        Bool(sb, options.CollectElementHits);
        Num(sb, options.MaxPaths);

        if (options.Patterns is null)
        {
            Tag(sb, "pat:null");
        }
        else
        {
            Tag(sb, "pat");
            foreach (var key in options.Patterns.Keys.OrderBy(k => k, StringComparer.Ordinal))
            {
                Str(sb, key);
                Texture(sb, options.Patterns[key]);
            }
        }
        return sb.ToString();
    }

    private static void PartCore(StringBuilder sb, Part? p)
    {
        if (p is null) { Tag(sb, "part:null"); return; }
        Tag(sb, "part");
        Str(sb, p.Id);
        Num(sb, (int)p.Kind);
        Str(sb, p.ModelKey);
        Str(sb, p.Name);
        Vec(sb, p.Pos);
        Str(sb, p.ParentId);
        Bool(sb, p.Visible);
        Params(sb, p.Params);
    }

    private static void ElementCore(StringBuilder sb, OpticalElement? e)
    {
        if (e is null) { Tag(sb, "el:null"); return; }
        Tag(sb, "el");
        Str(sb, e.Id);
        Num(sb, (int)e.Type);
        Str(sb, e.Name);
        Vec(sb, e.Pos);
        Num(sb, e.Yaw); Num(sb, e.Pitch); Num(sb, e.Roll);
        Bool(sb, e.Visible); Bool(sb, e.FaceBase);
        Str(sb, e.MountPartId);
        Params(sb, e.Params);
    }

    private static void ResolvedPartCore(StringBuilder sb, ResolvedPart? st)
    {
        if (st is null) { Tag(sb, "rp:null"); return; }
        Tag(sb, "rp");
        Str(sb, st.Id);
        Num(sb, (int)st.Kind);
        Str(sb, st.ModelKey);
        Str(sb, st.ParentId);
        Vec(sb, st.Axis);
        Num(sb, st.BottomZ); Num(sb, st.TopZ);
        Vec(sb, st.Center);
        Num(sb, st.Yaw); Num(sb, st.Pitch); Num(sb, st.Roll);
        Bool(sb, st.FaceBase);
        Num(sb, st.Slide); Num(sb, st.SlideMin); Num(sb, st.SlideMax);
        Str(sb, st.OpticId);
        Bool(sb, st.OnPost);
    }

    private static void ResolvedOpticCore(StringBuilder sb, ResolvedOptic? st)
    {
        if (st is null) { Tag(sb, "ro:null"); return; }
        Tag(sb, "ro");
        Str(sb, st.Id);
        Bool(sb, st.Mounted); Bool(sb, st.Traced);
        Vec(sb, st.Pos);
        Num(sb, st.Yaw); Num(sb, st.Pitch); Num(sb, st.Roll);
        Bool(sb, st.FaceBase);
        Str(sb, st.MountPartId);
    }

    /// <summary>压块 / 螺丝的进程内动画帧：每帧变化都会让对应实体重算。</summary>
    private static void Anim(StringBuilder sb, Part part)
    {
        var a = ClampRig.TryGetAnim(part);
        if (a is null) { Tag(sb, "anim:none"); return; }
        Tag(sb, "anim");
        Num(sb, (int)a.Value.Kind);
        Num(sb, a.Value.T); Num(sb, a.Value.DurationMs);
        Num(sb, a.Value.AngleDeg); Num(sb, a.Value.ScrewR);
        Num(sb, a.Value.Lift); Num(sb, a.Value.Spin);
        Num(sb, a.Value.Opacity); Bool(sb, a.Value.Visible);
    }

    /// <summary>参数袋：按 key 排序后带类型逐项写出，避免字典枚举顺序差异。</summary>
    private static void Params(StringBuilder sb, ParamBag? bag)
    {
        if (bag is null) { Tag(sb, "bag:null"); return; }
        foreach (var key in bag.Keys.OrderBy(k => k, StringComparer.Ordinal))
        {
            Str(sb, key);
            if (!bag.TryGetValue(key, out var v)) continue;
            switch (v)
            {
                case double d: sb.Append('d'); Num(sb, d); break;
                case int i: sb.Append('i'); sb.Append(i.ToString(Inv)).Append(';'); break;
                case bool b: sb.Append('b'); Bool(sb, b); break;
                case string s: sb.Append('s'); StrBody(sb, s); break;
                default: sb.Append('o'); StrBody(sb, v?.ToString() ?? string.Empty); break;
            }
        }
    }

    /// <summary>
    /// 贴图按内容而非引用签名：PatternBinder 每次 Build 都生成新的 PatternBitmap 实例，
    /// 引用签名会让所有贴图实体每帧都 miss。内容相同即视为同一输入。
    /// </summary>
    private static void Texture(StringBuilder sb, PatternBitmap? tex)
    {
        if (tex is null) { Tag(sb, "tex:null"); return; }
        ulong h = 14695981039346656037UL; // FNV-1a 64
        var data = tex.Data;
        for (int i = 0; i < data.Length; i++)
        {
            h ^= data[i];
            h *= 1099511628211UL;
        }
        Tag(sb, "tex");
        sb.Append(tex.Width).Append('x').Append(tex.Height).Append(':')
          .Append(h.ToString("X16", Inv)).Append(';');
    }

    private static void Color(StringBuilder sb, SceneColor c)
    {
        Num(sb, c.R); Num(sb, c.G); Num(sb, c.B);
    }

    private static void Table(StringBuilder sb, TableSpec t)
    {
        Tag(sb, "table");
        Num(sb, t.SizeX); Num(sb, t.SizeY); Num(sb, t.Thickness);
        Num(sb, t.HolePitch); Num(sb, t.HoleDiameter);
    }

    private static void Vec(StringBuilder sb, Vector3 v)
    {
        Num(sb, v.X); Num(sb, v.Y); Num(sb, v.Z);
    }

    private static void Num(StringBuilder sb, double v) =>
        sb.Append(v.ToString("R", Inv)).Append(';');

    private static void Bool(StringBuilder sb, bool v) => sb.Append(v ? '1' : '0').Append(';');

    private static void Tag(StringBuilder sb, string tag) =>
        sb.Append('[').Append(tag).Append(']');

    private static void Str(StringBuilder sb, string? v)
    {
        if (v is null) { sb.Append("n;"); return; }
        sb.Append('s');
        StrBody(sb, v);
    }

    private static void StrBody(StringBuilder sb, string v) =>
        sb.Append(v.Length).Append(':').Append(v).Append(';');
}
