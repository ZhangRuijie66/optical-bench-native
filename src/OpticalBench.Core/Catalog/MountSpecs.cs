using OpticalBench.Core.Model;

namespace OpticalBench.Core.Catalog;

/// <summary>
/// 镜架 / 安装座的装夹规格：能装什么口径的什么元件、几何上怎么和接杆对位。
/// <para>
/// 数值口径与网站 <c>app.js</c> 的 <c>mountBottomOffset</c> / <c>forkBaseCenterXY</c> 一致：
/// <see cref="BottomOffset"/> 是镜架最低点相对光学中心的局部 −Y 偏移（负值），
/// <see cref="LugOffset"/> 是竖直轴线（接杆）相对光学中心沿光轴方向的偏移。
/// 与旧实现不同的是，这两个量在这里<strong>与背光侧无关</strong>——零件模型里接杆位置是已知的，
/// 光学件位置由它反推，若再依赖追迹结果就会循环依赖。
/// </para>
/// </summary>
/// <param name="Key">条目键（= <see cref="Part.ModelKey"/>）</param>
/// <param name="Label">界面文案</param>
/// <param name="Style">几何风格：lmr / km / tube / cage / cube / kcb1 / platform / plate / housing / insert / objective</param>
/// <param name="ModelKey">官方模型 key；程序化件为 null</param>
/// <param name="MaxOpticDiameter">能装下的最大光学件口径（mm）；0 = 不按口径限制</param>
/// <param name="AllowedTypes">允许装的元件类型</param>
/// <param name="RequiresCube">分束镜 / 二向色镜必须选立方形态才能装</param>
/// <param name="LugOffsetMm">
/// 竖直轴线（接杆）相对光学中心沿光轴方向的偏移（mm）；null = 按 <see cref="MountSpecs.LugOffset"/> 的 style 分派。
/// 只给「光学中心不在接杆孔正上方」的官方模型用（如 K5X1 的接杆孔在 −Y 面、偏离光学中心 +3.398 mm）。
/// </param>
/// <param name="CellModelKey">
/// 可动座（cell）的官方模型 key；null = 没有可动座（整个零件就是 <paramref name="ModelKey"/> 那一份网格）。
/// 只有五轴调整架（K5X1 → <c>K5X1-CELL</c>、KC5X1 → <c>KC5X1-CELL</c>）会把 <paramref name="ModelKey"/> 拆成
/// 「固定镜架 frame + 可动座 cell」两份网格：可动座随 X/Y/Z 平移（模型空间平移后烘焙），固定镜架不动。
/// 两份在同一归一化坐标系里（Z = 光轴、Y = 高度、原点 = 光学中心）。
/// </param>
public sealed record MountSpec(
    string Key,
    string Label,
    string Style,
    string? ModelKey,
    double MaxOpticDiameter,
    ElementType[] AllowedTypes,
    bool RequiresCube = false,
    double? LugOffsetMm = null,
    string? CellModelKey = null);

/// <summary>全部镜架规格与装夹判定。</summary>
public static class MountSpecs
{
    private static readonly ElementType[] Generic =
    [
        ElementType.Laser, ElementType.Collimated, ElementType.Point, ElementType.Diverging,
        ElementType.Lens, ElementType.Mirror, ElementType.Aperture, ElementType.Screen,
        ElementType.BeamSplitter, ElementType.Polarizer, ElementType.Filter, ElementType.Dichroic,
        ElementType.Fluorophore, ElementType.Dump, ElementType.Grating,
    ];

    private static readonly ElementType[] Sources =
        [ElementType.Laser, ElementType.Collimated, ElementType.Point, ElementType.Diverging];

    private static readonly ElementType[] PlateLike =
        [ElementType.Screen, ElementType.Fluorophore, ElementType.Dump, ElementType.Grating];

    private static readonly Dictionary<string, MountSpec> Map = BuildMap();

    private static Dictionary<string, MountSpec> BuildMap()
    {
        var map = new Dictionary<string, MountSpec>(StringComparer.Ordinal)
        {
            ["LMR1"] = new("LMR1", "LMR1/M 透镜安装座 (Ø1\"，带卡环)", "lmr", "LMR1", 27, Generic),
            ["LMR2"] = new("LMR2", "LMR2/M 透镜安装座 (Ø2\"，带卡环)", "lmr", "LMR2", 51, Generic),
            ["KM100"] = new("KM100", "KM100 运动学镜架 (Ø1\"，±4° 俯仰/偏摆)", "km", "KM100", 27, Generic),
            ["KM200"] = new("KM200", "KM200 运动学镜架 (Ø2\")", "km", "KM200", 51, Generic),
            ["CP33"] = new("CP33", "CP33 笼板 (30 mm 笼式，含 4 根笼杆)", "cage", "CP33", 27, Generic),
            ["LCP34"] = new("LCP34", "LCP34/M 笼板 (60 mm 笼式，含 4 根笼杆)", "cage", "LCP34", 51, Generic),
            ["C4W"] = new("C4W", "C4W 30 mm 笼式立方体（含 4 根笼杆）", "cube", "C4W", 0,
                [ElementType.BeamSplitter, ElementType.Dichroic, ElementType.Prism], RequiresCube: true),
            ["KCB1"] = new("KCB1", "KCB1/M 30 mm 笼式直角调整架", "kcb1", "KCB1", 27, [ElementType.Mirror]),
            ["PLATFORM"] = new("PLATFORM", "棱镜平台", "platform", null, 0, [ElementType.Prism]),
            ["PLATE"] = new("PLATE", "屏幕 / 样品夹持座", "plate", null, 0, PlateLike),
            ["HOUSING"] = new("HOUSING", "光源壳体托架", "housing", null, 0, Sources),
            // 五轴调整架（Ø1″，俯仰/偏摆/X/Y/Z）：机身朝 +Z；接杆孔在 −Y 面、沿光轴偏离光学中心（LugOffsetMm）。
            // 模型拆成两份网格：ModelKey = 固定镜架（frame），CellModelKey = 可动座（cell，随 X/Y/Z 平移）。
            ["K5X1"] = new("K5X1", "K5X1 五轴调整架 (Ø1″，俯仰/偏摆/X/Y/Z)", "km", "K5X1", 27, Generic,
                LugOffsetMm: 3.398, CellModelKey: "K5X1-CELL"),
            ["KC5X1"] = new("KC5X1", "KC5X1 五轴调整架 (Ø1″，兼容 30 mm 笼式)", "km", "KC5X1", 27, Generic,
                LugOffsetMm: 7.62, CellModelKey: "KC5X1-CELL"),
            // 滤光片立方体插片（Thorlabs DFM1T3：for Ø25 mm Fluorescence Filters）：无接杆孔；只画官方模型。
            // 座孔半径 12.80（Ø25.6），所以默认的 Ø25.4 滤光片装得下。
            // 不列 Dichroic：PartCatalog.OpticDiameter 没有 Dichroic 分支（落到默认 36），列了也永远装不进。
            ["DFM1T3"] = new("DFM1T3", "DFM1T3 滤光片插片 (Ø25 mm，30 mm 笼式立方体)", "insert", "DFM1T3", 25.4,
                [ElementType.Filter]),
            // RMS 螺纹物镜座（RMS 螺纹 Ø20.3）：无接杆孔；只画官方模型。
            ["HCS010"] = new("HCS010", "HCS010 RMS 物镜座 (RMS 螺纹 Ø20.3)", "objective", "HCS010", 20, Generic),
        };

        // 透镜套管：SM1 / SM2 全系列（长度取型号库），口径上限按系列螺纹定。
        foreach (var kv in PartCatalog.Sm1Tubes)
            map[kv.Key] = new MountSpec(kv.Key, $"{kv.Key} 透镜套管 ({kv.Value:0.#} mm, Ø1\")",
                "tube", kv.Key, 27, Generic);
        foreach (var kv in PartCatalog.Sm2Tubes)
            map[kv.Key] = new MountSpec(kv.Key, $"{kv.Key} 透镜套管 ({kv.Value:0.#} mm, Ø2\")",
                "tube", kv.Key, 51, Generic);

        return map;
    }

    /// <summary>全部镜架规格（顺序与 <see cref="PartLibrary"/> 的镜架条目一致）。</summary>
    public static IReadOnlyList<MountSpec> All { get; } = Map.Values.ToArray();

    public static MountSpec Get(string key) =>
        Map.TryGetValue(key, out var spec)
            ? spec
            : throw new ArgumentException($"未知的镜架型号：“{key}”", nameof(key));

    public static bool TryGet(string key, out MountSpec spec) => Map.TryGetValue(key, out spec!);

    public static bool IsMountKey(string key) => Map.ContainsKey(key);

    /// <summary>插片（Style = "insert"，如 DFM1T3）只能插进的宿主镜架型号键：30 mm 笼式立方体 C4W。</summary>
    public const string InsertHostKey = "C4W";

    /// <summary>
    /// 这个镜架是不是「插片」（<see cref="MountSpec.Style"/> = "insert"，如 DFM1T3 滤光片插片）。
    /// 插片没有接杆孔：不能单独摆在桌面上、不能装到接杆上，只能插进 <see cref="InsertHostKey"/> 的立方体里。
    /// </summary>
    public static bool IsInsert(MountSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        return spec.Style == "insert";
    }

    /// <summary>这个镜架是不是插片（按型号键；未登记的型号不算）。</summary>
    public static bool IsInsertKey(string? key) =>
        key is not null && Map.TryGetValue(key, out var spec) && IsInsert(spec);

    /// <summary>
    /// 五轴调整架（K5X1 / KC5X1）：除俯仰 / 偏摆外还有 X/Y 平移和 Z 轴向平移。
    /// X/Y/Z 平移是「可动座（cell）带着光学件走、固定镜架不动」——由 <c>PartAdjustments</c> 的角色
    /// <c>"x"</c> / <c>"y"</c> / <c>"z"</c> 驱动（<c>PartAdjustments.FiveAxisOffset</c> 给出模型空间偏移），只有这两个型号有；
    /// 与套管滑环（Style = "tube"）的调焦不是同一个自由度。
    /// </summary>
    public static bool IsFiveAxis(MountSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        return spec.Key is "K5X1" or "KC5X1";
    }

    /// <summary>这个镜架是不是五轴调整架（按型号键；未登记的型号不算）。</summary>
    public static bool IsFiveAxisKey(string? key) =>
        key is not null && Map.TryGetValue(key, out var spec) && IsFiveAxis(spec);

    /// <summary>这个镜架能不能装下这个光学件（类型 + 口径 + 形态）。</summary>
    public static bool Accepts(MountSpec spec, OpticalElement element)
    {
        ArgumentNullException.ThrowIfNull(spec);
        ArgumentNullException.ThrowIfNull(element);
        if (Array.IndexOf(spec.AllowedTypes, element.Type) < 0) return false;
        if (spec.RequiresCube &&
            element.Type is ElementType.BeamSplitter or ElementType.Dichroic &&
            !string.Equals(element.GetString("shape", "plate"), "cube", StringComparison.Ordinal))
            return false;
        if (spec.MaxOpticDiameter > 0 &&
            PartCatalog.OpticDiameter(element) > spec.MaxOpticDiameter + 1e-6)
            return false;
        return true;
    }

    /// <summary>装不上时给用户看的原因（能装时返回 null）。</summary>
    public static string? RejectReason(MountSpec spec, OpticalElement element)
    {
        ArgumentNullException.ThrowIfNull(spec);
        ArgumentNullException.ThrowIfNull(element);
        if (Array.IndexOf(spec.AllowedTypes, element.Type) < 0)
            return $"{spec.Label} 不能装 {element.Name}（类型不匹配）";
        if (spec.RequiresCube &&
            element.Type is ElementType.BeamSplitter or ElementType.Dichroic &&
            !string.Equals(element.GetString("shape", "plate"), "cube", StringComparison.Ordinal))
            return $"{spec.Label} 只能装立方形态的分束镜 / 二向色镜";
        double d = PartCatalog.OpticDiameter(element);
        if (spec.MaxOpticDiameter > 0 && d > spec.MaxOpticDiameter + 1e-6)
            return $"{spec.Label} 最大装 Ø{spec.MaxOpticDiameter:0} mm，{element.Name} 是 Ø{d:0.0} mm";
        return null;
    }

    /// <summary>套管系列（SM1 / SM2）与滑环型号；非套管件返回 null。</summary>
    public static (string Series, string RingKey, double BodyOd, double Length)? TubeInfo(MountSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        if (spec.Style != "tube" || spec.ModelKey is null) return null;
        bool sm2 = spec.ModelKey.StartsWith("SM2", StringComparison.Ordinal);
        string series = sm2 ? "SM2" : "SM1";
        double length = (sm2 ? PartCatalog.Sm2Tubes : PartCatalog.Sm1Tubes)
            .TryGetValue(spec.ModelKey, out var v) ? v : 0d;
        return (series, sm2 ? "SM2RC" : "SM1RC", PartCatalog.Threads[series].BodyOd, length);
    }

    /// <summary>
    /// 镜架最低点相对光学中心的局部 −Y 偏移（负值）。没装光学件时按镜架自身口径取默认值。
    /// 数值口径逐条对应网站 <c>mountBottomOffset</c>。
    /// </summary>
    public static double BottomOffset(MountSpec spec, OpticalElement? optic)
    {
        ArgumentNullException.ThrowIfNull(spec);
        double r = optic is null ? DefaultRadius(spec) : PartCatalog.OpticDiameter(optic) * 0.5d;

        double? MinY(string key) => OfficialModels.Has(key) ? OfficialModels.Get(key)!.Bbox[1] : null;

        switch (spec.Style)
        {
            case "lmr":
                return (spec.ModelKey is not null ? MinY(spec.ModelKey) : null) ?? -(r + 14d);

            case "km":
                return (spec.ModelKey is not null ? MinY(spec.ModelKey) : null) ?? -(r + 26d);

            case "insert":
            case "objective":
                return MinY(spec.ModelKey ?? "") ?? -(r + 14d);

            case "tube":
            {
                var tube = TubeInfo(spec);
                if (tube is null) return -(r + 14d);
                var (series, ringKey, bodyOd, _) = tube.Value;
                if (spec.ModelKey is not null && !OfficialModels.Has(spec.ModelKey))
                    return -(bodyOd / 2d + 12d);
                return MinY(ringKey) ?? -(bodyOd / 2d + 10d);
            }

            case "cage":
            {
                var cage = spec.Key == "LCP34" ? PartCatalog.Cage60 : PartCatalog.Cage;
                double lb = OfficialModels.Has(cage.Key) ? MinY(cage.Key)!.Value : -(cage.Size / 2d + 4d);
                return lb - 12d;
            }

            case "cube":
                return (MinY("C4W") ?? -32d) - 12d;

            case "kcb1":
                return MinY("KCB1") ?? -36d;

            case "platform":
            {
                double h = optic is null ? 50d : Math.Max(1d, optic.GetDouble("height", 50d));
                return -(h / 2d + 5d);
            }

            case "plate":
            {
                double h = optic is null ? 80d : Math.Max(1d, optic.GetDouble("height", 80d));
                return -(h / 2d + 8d);
            }

            case "housing":
                return -(r + 14d);

            default:
                return -(r + 14d);
        }
    }

    /// <summary>
    /// 竖直轴线（接杆 / 压块绕其旋转）相对光学中心沿光轴方向的偏移（mm）。
    /// 光学件中心 = 轴线 − W × <see cref="LugOffset"/>。
    /// </summary>
    public static double LugOffset(MountSpec spec, OpticalElement? optic)
    {
        ArgumentNullException.ThrowIfNull(spec);
        // 按型号显式给定的偏移优先（新官方模型：光学中心不在接杆孔正上方，见 spec.LugOffsetMm）。
        if (spec.LugOffsetMm is { } explicitOffset) return explicitOffset;
        switch (spec.Style)
        {
            case "plate":
                return 2.5d;
            case "housing":
            {
                bool point = optic?.Type == ElementType.Point;
                double len = point ? 36d : 80d;
                return -(len / 2d + 4d);
            }
            default:
                return 0d;
        }
    }

    /// <summary>没装光学件时镜架按多大口径画（决定程序化回退几何的半径）。</summary>
    private static double DefaultRadius(MountSpec spec) =>
        spec.Key is "LMR2" or "KM200" or "LCP34" || spec.Key.StartsWith("SM2", StringComparison.Ordinal)
            ? 25.4d
            : 12.7d;
}
