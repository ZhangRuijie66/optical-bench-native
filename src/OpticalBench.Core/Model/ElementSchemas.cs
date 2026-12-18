namespace OpticalBench.Core.Model;

/// <summary>
/// 全部元件类型 schema 与 16 个库按钮。
/// 默认值逐条对照 js/app.js 的 defaultsFor / SCHEMAS / MO 与 js/catalog.js 的型号库；
/// 网站未显式给出值的字段采用其 ?? 兜底值或合法 select 首项（避免 'cross' 兜底陷阱）。
/// </summary>
public static class ElementSchemas
{
    private static readonly string[] TubeKeys =
    [
        "SM1L03", "SM1L05", "SM1L10", "SM1L15", "SM1L20", "SM1L25", "SM1L30", "SM1L35", "SM1L40",
        "SM2L03", "SM2L05", "SM2L10", "SM2L15", "SM2L20", "SM2L27", "SM2L30",
    ];
    private static readonly string[] PostKeys = ["TR50/M", "TR100/M", "TR150/M", "TR200/M", "TR250/M", "TR300/M"];
    private static readonly string[] StageKeys = ["none", "xy2", "er1"];

    /// <summary>接杆支架下拉选项（app.js:1869）：auto + 六个 PH 型号（PostHolders 字典键，升序）。</summary>
    private static readonly string[] HolderKeys =
    [
        "auto", "PH1/M", "PH1.5/M", "PH50/M", "PH75/M", "PH100/M", "PH150/M",
    ];

    /// <summary>stage 下拉选项文案（app.js:1867 新版）。</summary>
    public static readonly IReadOnlyDictionary<string, string> StageOptionLabels =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["none"] = "接杆支架 + BE1/M + CF125C/M 压块",
            ["xy2"] = "DT12XY/M XY 位移台",
            ["er1"] = "RP005/M 旋转位移台",
        };

    /// <summary>holder 下拉选项文案（app.js:1869）。</summary>
    public static readonly IReadOnlyDictionary<string, string> HolderOptionLabels =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["auto"] = "自动（按接杆长度配）",
            ["PH1/M"] = "PH1/M 接杆支架 (25.4 mm)",
            ["PH1.5/M"] = "PH1.5/M 接杆支架 (38.1 mm)",
            ["PH50/M"] = "PH50/M 接杆支架 (50 mm)",
            ["PH75/M"] = "PH75/M 接杆支架 (75 mm)",
            ["PH100/M"] = "PH100/M 接杆支架 (100 mm)",
            ["PH150/M"] = "PH150/M 接杆支架 (150 mm)",
        };

    private static readonly string[] PolarizationKeys = ["unpol", "linear"];
    private static readonly string[] FanKeys = ["cross", "horizontal", "vertical", "cone"];
    private static readonly string[] ShapeKeys = ["plate", "cube"];

    private static readonly Dictionary<ElementType, ElementSchema> Map = BuildAll()
        .ToDictionary(s => s.Type);

    /// <summary>全部 16 种类型的 schema（键为 ElementType）。</summary>
    public static IReadOnlyDictionary<ElementType, ElementSchema> All => Map;

    public static ElementSchema Get(ElementType type) => Map[type];

    public static bool TryGet(ElementType type, out ElementSchema schema) => Map.TryGetValue(type, out schema!);

    // ---- 构造辅助 ----
    private static ParamSpec N(string key, string label, string unit, double def,
        double? min = null, double? max = null, double? step = 0.01) =>
        ParamSpec.Number(key, label, unit, def, min, max, step);
    private static ParamSpec S(string key, string label, string def, params string[] options) =>
        ParamSpec.Select(key, label, def, options);
    private static ParamSpec C(string key, string label, bool def) => ParamSpec.Check(key, label, def);
    private static ParamSpec T(string key, string label, string def) => ParamSpec.Text(key, label, def);

    private static ParamSpec Structural(string key, string label, string def, string[] options) =>
        new(key, label, ParamKind.Select, string.Empty, def, null, null, null, options, "结构件");

    /// <summary>「引擎」组参数（不出现在属性面板，仅存档/引擎读写）。</summary>
    private static ParamSpec Engine(string key, string label, object def, ParamKind kind) =>
        new(key, label, kind, string.Empty, def, null, null, null, null, "引擎");

    private static IEnumerable<ParamSpec> Structure(string mount, string[] mountOptions, string? tube)
    {
        yield return Structural("mount", "安装方式", mount, mountOptions);
        if (tube is not null) yield return Structural("tube", "套管型号", tube, TubeKeys);
        yield return Structural("post", "接杆", "TR100/M", PostKeys);
        yield return Structural("stage", "底座/位移台", "none", StageKeys);
        yield return Structural("holder", "接杆支架", "auto", HolderKeys);
        // ---- 物理高度装配 / 叉式压块的状态字段（app.js:464-469 / 781-812）----
        // postSlide 无默认值（网站里它由 computeStack 按 pos.z 反推后再写回）；其余默认值同 ensureForkState
        yield return new ParamSpec("postSlide", "接杆插入深度", ParamKind.Number, "mm", null, null, null, null, null, "引擎");
        yield return Engine("forkAngle", "压块角度", 45d, ParamKind.Number);
        yield return Engine("screwR", "螺丝半径", 41.72d, ParamKind.Number);
        yield return Engine("forkFixed", "压块已固定", true, ParamKind.Checkbox);
    }

    private static ElementSchema Make(
        ElementType type, string displayName, ParamSpec[] typeParams,
        double offset, double yaw, string[] mountOptions,
        bool faceBase = true, bool isSource = false,
        string mount = "post", string? tube = null)
    {
        var all = typeParams.Concat(Structure(mount, mountOptions, tube)).ToArray();
        return new ElementSchema(
            type, displayName, all,
            posY: 0, posZ: 100, posOffsetFromMaxX: offset, defaultYaw: yaw,
            faceBase: faceBase, libraryKey: ElementLibrary.KeyOf(type), isSource: isSource,
            mount: mount, tube: tube);
    }

    // 网站 MO 安装方式选项（app.js:1397-1413，原件）
    private static readonly string[] MoLens = ["sm1", "cage30", "post", "none"];
    private static readonly string[] MoMirror = ["kb1", "cage30", "none"];
    private static readonly string[] MoPrism = ["post", "cage30", "none"];
    private static readonly string[] MoAperture = ["sm1", "cage30", "post", "none"];
    private static readonly string[] MoScreen = ["post", "cage30", "none"];
    private static readonly string[] MoLaser = ["housing", "sm1", "post", "none"];
    private static readonly string[] MoPost = ["post", "none"];
    private static readonly string[] MoBs = ["kb1", "cage30", "post", "none"];
    private static readonly string[] MoSm1 = ["sm1", "post", "none"];

    private static IEnumerable<ElementSchema> BuildAll()
    {
        // 光源：网站空台 [-400,0,100] yaw 0；非空台 [maxX+260,0,100] yaw 180
        yield return Make(ElementType.Laser, "激光光源",
        [
            N("beamDiameter", "光束直径", "mm", 2),
            N("divergence", "发散半角", "°", 0),          // defaultsFor 未定义；引擎 ?? 0
            N("wavelength", "波长", "nm", 650),
            T("color", "颜色", "#ff3b30"),
            S("pol", "偏振", "unpol", PolarizationKeys),   // defaultsFor 未定义；合法 select 首项
            N("polAngle", "偏振角", "°", 0),
        ], 260, 0, MoLaser, isSource: true, mount: "housing");

        yield return Make(ElementType.Collimated, "平行光束",
        [
            N("beamDiameter", "光束直径", "mm", 30),
            N("numRays", "光线数", "", 25, 2, 400),
            N("divergence", "微发散半角", "°", 0),
            T("color", "颜色", "#e6a700"),
            C("white", "白光(三色)", false),
            S("pol", "偏振", "unpol", PolarizationKeys),
            N("polAngle", "偏振角", "°", 0),
        ], 260, 0, MoPost, isSource: true);

        yield return Make(ElementType.Point, "点光源",
        [
            N("fan", "张角", "°", 24),
            S("fanMode", "扇面", "cross", FanKeys),
            N("numRays", "每向光线数", "", 13, 2, 400),
            T("color", "颜色", "#e6a700"),
            C("white", "白光(三色)", false),
            S("pol", "偏振", "unpol", PolarizationKeys),
            N("polAngle", "偏振角", "°", 0),
        ], 260, 0, MoPost, isSource: true);

        // diverging：引擎有分支但界面无按钮、无 SCHEMAS；按 optics.js 的 ?? 兜底给默认值
        yield return Make(ElementType.Diverging, "发散光束",
        [
            N("beamDiameter", "光束直径", "mm", 20),
            N("divergence", "发散半角", "°", 5),
            N("numRays", "光线数", "", 25, 2, 400),
            T("color", "颜色", "#ff3b30"),
            N("wavelength", "波长", "nm", 589),
            S("pol", "偏振", "unpol", PolarizationKeys),
            N("polAngle", "偏振角", "°", 0),
        ], 260, 0, MoPost, isSource: true);

        yield return Make(ElementType.Lens, "薄透镜",
        [
            N("f", "焦距 f", "mm", 100),
            N("cyl", "柱面焦距(0=无)", "mm", 0),          // defaultsFor 未定义
            N("cylAxis", "柱面轴", "°", 0),               // defaultsFor 未定义
            N("diameter", "口径", "mm", 25.4),
        ], 120, 0, MoLens, mount: "sm1", tube: "SM1L15");

        yield return Make(ElementType.Mirror, "平面镜",
        [
            N("diameter", "口径", "mm", 25.4),
        ], 120, 45, MoMirror, mount: "kb1");

        yield return Make(ElementType.Prism, "三棱镜",
        [
            N("apexAngle", "左底角", "°", 60),
            N("baseAngle", "右底角", "°", 60),
            N("side", "底边长", "mm", 60),
            N("height", "柱高", "mm", 50),
            N("n", "折射率 n", "", 1.5168, step: 0.0001),
            N("dispersion", "色散系数", "", 0.008, step: 0.001),
        ], 120, 0, MoPrism, faceBase: false);

        yield return Make(ElementType.Aperture, "光阑",
        [
            N("outerDiameter", "板径", "mm", 25.4),
            N("apertureDiameter", "通光孔径", "mm", 10),
        ], 120, 0, MoAperture, mount: "sm1", tube: "SM1L05");

        yield return Make(ElementType.Screen, "光屏",
        [
            N("width", "宽", "mm", 80),
            N("height", "高", "mm", 80),
        ], 250, 0, MoScreen);

        yield return Make(ElementType.Dump, "挡光板",
        [
            N("width", "宽", "mm", 60),
            N("height", "高", "mm", 60),
        ], 200, 0, MoPost);

        yield return Make(ElementType.Grating, "结构光栅",
        [
            N("period", "周期 Λ", "mm", 3, 0.001),        // 必须 > 0（period=0 会让 gratingT 除零 → NaN）
            N("depth", "调制深度", "", 1, 0, 1),          // 引擎钳制 [0,1]
            N("phase", "相位", "°", 0),
            N("width", "宽", "mm", 40),
            N("height", "高", "mm", 40),
            // 网站 pattern 不在 SCHEMAS 但被贴图与引擎读取（app.js:371、optics.js:395）
            S("pattern", "光栅图案", "stripes", "stripes", "hex") with { Group = "引擎" },
        ], 200, 0, MoPost);

        yield return Make(ElementType.BeamSplitter, "分束镜",
        [
            S("shape", "形态", "plate", ShapeKeys),
            N("R", "反射率 R", "", 0.5),
            N("diameter", "板径", "mm", 50.8),
            N("size", "立方边长", "mm", 25.4),            // defaultsFor 未定义；catalog.js:50 用 ??25.4
        ], 120, 45, MoBs, mount: "kb1");

        yield return Make(ElementType.Polarizer, "偏振片",
        [
            N("axis", "透光轴", "°", 0),
            N("diameter", "直径", "mm", 25.4),
        ], 120, 0, MoSm1, mount: "sm1", tube: "SM1L05");

        yield return Make(ElementType.Filter, "滤光片",
        [
            S("ftype", "类型", "nd", "nd", "lp", "sp", "bp"),
            N("OD", "光密度 OD", "", 1),
            N("cutoff", "截止波长", "nm", 550),
            N("bandwidth", "带宽", "nm", 20),
            N("diameter", "直径", "mm", 25.4),
        ], 120, 0, MoSm1, mount: "sm1", tube: "SM1L03");

        yield return Make(ElementType.Dichroic, "二向色镜",
        [
            N("cutoff", "截止波长", "nm", 505),
            N("Rshort", "短波反射率", "", 0.98),
            N("Rlong", "长波反射率", "", 0.04),
            N("transition", "过渡宽度", "nm", 10, 0),     // ≥ 0；0 = 硬边
            S("shape", "形态", "plate", ShapeKeys),
            N("diameter", "板径", "mm", 50.8),
            N("size", "立方边长", "mm", 25.4),            // defaultsFor 未定义
        ], 120, 45, MoBs, mount: "kb1");

        yield return Make(ElementType.Fluorophore, "荧光样品",
        [
            N("exWL", "激发波长", "nm", 450),
            N("exBW", "激发带宽", "nm", 40),
            N("emWL", "发射波长", "nm", 550),
            N("QY", "量子产率", "", 0.6, 0, 1),
            N("fan", "发射张角", "°", 10),
            N("numRays", "每向光线数", "", 5, 2, 400),
            S("emitMode", "发射扇面", "cross", FanKeys),
            S("pattern", "荧光图案", "uniform", "uniform", "stripes", "checker", "rings", "star", "dots", "text", "snowflake", "snowflakePlate"),
            N("patternPeriod", "图案周期/辐条数", "", 4),  // defaultsFor 未定义；patterns.js:11 ??4
            T("patternText", "图案文字", "PKU"),          // defaultsFor 未定义；patterns.js:114 ??'PKU'
            N("width", "宽", "mm", 40),
            N("height", "高", "mm", 40),
            // 网站 color 默认取 wlToColor(emWL)，不在 SCHEMAS 中但存档会写入
            T("color", "薄膜颜色", WavelengthColor.ToHex(550)) with { Group = "引擎" },
        ], 250, 0, MoPost);
    }
}

/// <summary>库按钮条目：key 与网站 data-add 一致；Overrides 是 defaultsFor 写入的增量参数。</summary>
public sealed record ElementLibraryEntry(
    string Key,
    string Label,
    ElementType Type,
    string? NamePrefix = null,
    IReadOnlyDictionary<string, object?>? Overrides = null);

/// <summary>16 个库按钮（index.html:42-57，顺序一致）。</summary>
public static class ElementLibrary
{
    private static readonly Dictionary<string, object?> BsCubeOverrides = new(StringComparer.Ordinal)
    {
        ["shape"] = "cube",
        ["mount"] = "cage30",
        ["size"] = 25.4,
    };

    public static IReadOnlyList<ElementLibraryEntry> All { get; } =
    [
        new("laser", "激光光源", ElementType.Laser),
        new("collimated", "平行光束", ElementType.Collimated),
        new("point", "点光源", ElementType.Point),
        new("lens", "薄透镜", ElementType.Lens),
        new("mirror", "平面镜", ElementType.Mirror),
        new("prism", "三棱镜", ElementType.Prism),
        new("aperture", "光阑", ElementType.Aperture),
        new("screen", "光屏", ElementType.Screen),
        new("bs", "分束镜·板", ElementType.BeamSplitter),
        // 网站 bscube 只是 UI 别名：type='bs' + shape='cube' + mount='cage30'
        new("bscube", "分束镜·立方", ElementType.BeamSplitter, "分束镜·立方", BsCubeOverrides),
        new("polarizer", "偏振片", ElementType.Polarizer),
        new("filter", "滤光片", ElementType.Filter),
        new("dichroic", "二向色镜", ElementType.Dichroic),
        new("fluorophore", "荧光样品", ElementType.Fluorophore),
        new("dump", "挡光板", ElementType.Dump),
        new("grating", "结构光栅", ElementType.Grating),
    ];

    public static ElementLibraryEntry Get(string key) =>
        All.FirstOrDefault(e => string.Equals(e.Key, key, StringComparison.Ordinal))
        ?? throw new ArgumentException($"未知的库按钮 key：“{key}”", nameof(key));

    public static string? KeyOf(ElementType type) =>
        All.FirstOrDefault(e => e.Type == type)?.Key;

    /// <summary>按库按钮创建一个合法元件（默认值 + 增量覆盖），不自动加入 Scene。</summary>
    public static OpticalElement Create(string key, Scene scene)
    {
        ArgumentNullException.ThrowIfNull(scene);
        var entry = Get(key);
        return ElementSchemas.Get(entry.Type).Create(
            scene,
            sequenceKey: entry.Key,
            namePrefix: entry.NamePrefix,
            overrides: entry.Overrides);
    }
}
