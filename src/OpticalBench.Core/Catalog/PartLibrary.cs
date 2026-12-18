using OpticalBench.Core.Model;

namespace OpticalBench.Core.Catalog;

/// <summary>零件库条目的分类（界面按类别分组摆放）。</summary>
public enum LibraryCategory
{
    /// <summary>光学元件（激光、透镜、反射镜……）：要装进镜架才参与光路。</summary>
    Optic,

    /// <summary>镜架 / 安装座：装在接杆顶端，用来夹持光学件。</summary>
    Mount,

    /// <summary>支撑结构：底座、接杆支架（套筒）、接杆。</summary>
    Support,

    /// <summary>紧固件：叉式压块与松不脱螺丝。</summary>
    Fastener,
}

/// <summary>零件库里的一个型号条目。</summary>
/// <param name="Key">条目键（同时也是 <see cref="Part.ModelKey"/>，存档里写的就是它）</param>
/// <param name="Kind">零件种类</param>
/// <param name="Label">界面文案</param>
public sealed record PartEntry(string Key, PartKind Kind, string Label);

/// <summary>分类后的库条目：光学件走 <see cref="Optic"/>，结构件走 <see cref="Part"/>。</summary>
public sealed record LibraryItem(
    string Key,
    string Label,
    LibraryCategory Category,
    PartEntry? Part = null,
    ElementLibraryEntry? Optic = null);

/// <summary>
/// 零件库：全部可摆放的零件型号 + 分类。
/// 型号与尺寸一律取自 <see cref="PartCatalog"/>（与网站 catalog.js 同源），这里只做「摆什么、属于哪一类」。
/// </summary>
public static class PartLibrary
{
    /// <summary>镜架 / 安装座条目（<see cref="MountSpecs"/> 里有它们的装夹口径与几何口径）。</summary>
    private static readonly string[] MountKeys =
        MountSpecs.All.Select(s => s.Key).ToArray();

    private static readonly Dictionary<string, PartEntry> Map = BuildEntries()
        .ToDictionary(e => e.Key, StringComparer.Ordinal);

    /// <summary>全部零件条目（顺序：镜架 → 支撑 → 紧固件）。</summary>
    public static IReadOnlyList<PartEntry> All { get; } = BuildEntries().ToArray();

    /// <summary>分类后的完整库（光学件 + 零件），界面直接按类别分组渲染。</summary>
    public static IReadOnlyList<LibraryItem> Catalog { get; } = BuildCatalog();

    public static PartEntry Get(string key) =>
        Map.TryGetValue(key, out var entry)
            ? entry
            : throw new ArgumentException($"未知的零件型号：“{key}”", nameof(key));

    public static bool TryGet(string key, out PartEntry entry) => Map.TryGetValue(key, out entry!);

    /// <summary>分类的中文名。</summary>
    public static string CategoryLabel(LibraryCategory category) => category switch
    {
        LibraryCategory.Optic => "光学元件",
        LibraryCategory.Mount => "镜架 / 安装座",
        LibraryCategory.Support => "支撑结构",
        LibraryCategory.Fastener => "紧固件",
        _ => category.ToString(),
    };

    /// <summary>
    /// 按条目键新建一个零件实例（不加入场景）。默认状态：接杆插到可调范围中点、压块 45°、
    /// 螺丝未拧入（放在压块上之后要手动拧）。
    /// </summary>
    public static Part Create(string key, Scene scene)
    {
        ArgumentNullException.ThrowIfNull(scene);
        var entry = Get(key);
        int n = scene.NextSequence("part-" + entry.Key);
        var part = new Part
        {
            Id = Scene.NewId("part-" + entry.Key.ToLowerInvariant(), n),
            Kind = entry.Kind,
            ModelKey = entry.Key,
            Name = $"{entry.Label} {n}",
            Visible = true,
        };

        switch (entry.Kind)
        {
            case PartKind.Post:
                part.Params.Set("slide", 0d);   // 解析器会按支架高度钳制到可调范围
                break;
            case PartKind.Mount:
                part.Params.Set("yaw", 0d);
                break;
            case PartKind.Clamp:
                part.Params.Set("angle", Assembly.ForkClamp.DefaultForkAngle);
                break;
            case PartKind.Screw:
                part.Params.Set("screwR", Assembly.ForkClamp.DefaultScrewR);
                part.Params.Set("fixed", false);   // 放上压块之后要手动拧进去
                break;
        }
        return part;
    }

    private static IEnumerable<PartEntry> BuildEntries()
    {
        foreach (var key in MountKeys)
            yield return new PartEntry(key, PartKind.Mount, MountSpecs.Get(key).Label);

        // 支撑结构：底座 → 接杆支架 → 接杆
        // （PartCatalog.Bases 里还挂着 CF125C 压块的尺寸占位，它属于紧固件，这里跳过）
        foreach (var kv in PartCatalog.Bases)
        {
            if (kv.Key == "CF125C") continue;
            yield return new PartEntry(kv.Key, PartKind.Base, kv.Value.Label);
        }

        foreach (var kv in PartCatalog.PostHolders)
            yield return new PartEntry(kv.Value.Key, PartKind.Holder, kv.Value.Label);

        foreach (var kv in PartCatalog.Posts)
        {
            string modelKey = kv.Key.EndsWith("/M", StringComparison.Ordinal) ? kv.Key[..^2] : kv.Key;
            yield return new PartEntry(modelKey, PartKind.Post, $"{kv.Key} 接杆 ({kv.Value:0} mm)");
        }

        // 紧固件
        yield return new PartEntry("CF125C", PartKind.Clamp, "CF125C/M 叉式压块");
        yield return new PartEntry("CF125C-SCREW", PartKind.Screw, "CF125C-SCREW 松不脱螺丝");
    }

    private static IReadOnlyList<LibraryItem> BuildCatalog()
    {
        var items = new List<LibraryItem>();
        foreach (var optic in ElementLibrary.All)
            items.Add(new LibraryItem(optic.Key, optic.Label, LibraryCategory.Optic, null, optic));
        foreach (var entry in All)
        {
            var category = entry.Kind switch
            {
                PartKind.Mount => LibraryCategory.Mount,
                PartKind.Base or PartKind.Holder or PartKind.Post => LibraryCategory.Support,
                _ => LibraryCategory.Fastener,
            };
            items.Add(new LibraryItem(entry.Key, entry.Label, category, entry));
        }
        return items;
    }
}
