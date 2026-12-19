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
    ElementLibraryEntry? Optic = null,
    string? ShortLabel = null)
{
    /// <summary>界面瓦片上显示的短名（没给短名时退回完整文案）。</summary>
    public string Short => ShortLabel ?? Label;
}

/// <summary>
/// 库目录的一个抽屉节点：可以有直接条目，也可以有子抽屉（子类）。
/// <see cref="Key"/> 稳定，界面用它记住展开 / 收起状态。
/// </summary>
public sealed record LibraryGroup(
    string Key,
    string Title,
    IReadOnlyList<LibraryItem> Items,
    IReadOnlyList<LibraryGroup> Children)
{
    /// <summary>这个抽屉下面一共多少条目（含子抽屉）。</summary>
    public int TotalCount => Items.Count + Children.Sum(c => c.TotalCount);
}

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

    /// <summary>界面用的抽屉树：大类 → 子类 → 条目。</summary>
    public static IReadOnlyList<LibraryGroup> Groups { get; } = BuildGroups();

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

    /// <summary>
    /// 从零件库新建零件，并把随附零件一起放进场景：
    /// 叉式压块 CF125C 出厂自带松不脱螺丝（CF125C-SCREW）——新建时就直接挂在压块下面
    /// （还没拧入：悬浮在槽口上方，点它拧入）。返回主零件；随附零件已加入 <see cref="Scene.Parts"/>，
    /// 调用方只需把主零件加进场景。
    /// </summary>
    public static Part CreateWithAttachments(string key, Scene scene)
    {
        ArgumentNullException.ThrowIfNull(scene);
        var part = Create(key, scene);
        if (part.Kind == PartKind.Clamp)
        {
            var screw = Create("CF125C-SCREW", scene);
            screw.ParentId = part.Id;
            scene.AddPart(screw);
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
            items.Add(new LibraryItem(optic.Key, optic.Label, LibraryCategory.Optic, null, optic, optic.Label));
        foreach (var entry in All)
        {
            var category = entry.Kind switch
            {
                PartKind.Mount => LibraryCategory.Mount,
                PartKind.Base or PartKind.Holder or PartKind.Post => LibraryCategory.Support,
                _ => LibraryCategory.Fastener,
            };
            items.Add(new LibraryItem(entry.Key, entry.Label, category, entry, null, ShortName(entry)));
        }
        return items;
    }

    /// <summary>瓦片上显示的短名：型号 + 一句中文（长说明放在悬停提示里）。</summary>
    public static string ShortName(PartEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        switch (entry.Kind)
        {
            case PartKind.Mount:
                if (MountSpecs.TryGet(entry.Key, out var spec) && spec.Style == "tube")
                    return $"{entry.Key} 套管";
                return entry.Key switch
                {
                    "LMR1" => "LMR1 透镜座 Ø1″",
                    "LMR2" => "LMR2 透镜座 Ø2″",
                    "KM100" => "KM100 运动学镜架",
                    "KM200" => "KM200 运动学镜架",
                    "CP33" => "CP33 笼板",
                    "LCP34" => "LCP34 笼板",
                    "C4W" => "C4W 笼式立方",
                    "KCB1" => "KCB1 直角架",
                    "PLATFORM" => "棱镜平台",
                    "PLATE" => "屏 / 样品夹持座",
                    "HOUSING" => "光源壳体托架",
                    "K5X1" => "K5X1 五轴调整架",
                    "KC5X1" => "KC5X1 五轴调整架",
                    "DFM1T3" => "DFM1T3 滤光片插片",
                    "HCS010" => "HCS010 物镜座",
                    _ => entry.Key,
                };

            case PartKind.Base:
                return entry.Key switch
                {
                    "BE1" => "BE1 底座",
                    "DT12XY" => "DT12XY 位移台",
                    "RP005" => "RP005 旋转台",
                    _ => entry.Key,
                };

            case PartKind.Holder:
                return $"{entry.Key} 套筒";

            case PartKind.Post:
                return $"{entry.Key} 接杆";

            case PartKind.Clamp:
                return "CF125C 压块";

            default:
                return "松不脱螺丝";
        }
    }

    /// <summary>大类 → 子类 的抽屉树（顺序即界面顺序）。</summary>
    private static IReadOnlyList<LibraryGroup> BuildGroups()
    {
        LibraryItem[] In(params string[] keys) =>
            keys.Select(k => Catalog.First(i => string.Equals(i.Key, k, StringComparison.Ordinal))).ToArray();

        var optics = Catalog.Where(i => i.Category == LibraryCategory.Optic).ToArray();
        var tubes = Catalog
            .Where(i => i.Part is { Kind: PartKind.Mount } && MountSpecs.TryGet(i.Key, out var s) && s.Style == "tube")
            .ToArray();
        var bases = Catalog.Where(i => i.Part is { Kind: PartKind.Base }).ToArray();
        var holders = Catalog.Where(i => i.Part is { Kind: PartKind.Holder }).ToArray();
        var posts = Catalog.Where(i => i.Part is { Kind: PartKind.Post }).ToArray();
        var fasteners = Catalog.Where(i => i.Category == LibraryCategory.Fastener).ToArray();

        return
        [
            new LibraryGroup("optic", "光学元件", optics, []),
            new LibraryGroup("mount", "镜架 / 安装座", [], [
                new LibraryGroup("mount.fixed", "透镜座与调整架", In("LMR1", "LMR2", "KM100", "KM200"), []),
                new LibraryGroup("mount.fiveaxis", "五轴调整架", In("K5X1", "KC5X1"), []),
                new LibraryGroup("mount.tube", "透镜套管", tubes, []),
                new LibraryGroup("mount.cage", "笼式", In("CP33", "LCP34", "C4W", "KCB1", "DFM1T3"), []),
                new LibraryGroup("mount.special", "专用夹持", In("PLATFORM", "PLATE", "HOUSING", "HCS010"), []),
            ]),
            new LibraryGroup("support", "支撑结构", [], [
                new LibraryGroup("support.base", "底座 / 位移台", bases, []),
                new LibraryGroup("support.holder", "接杆支架（套筒）", holders, []),
                new LibraryGroup("support.post", "接杆", posts, []),
            ]),
            new LibraryGroup("fastener", "紧固件", fasteners, []),
        ];
    }
}
