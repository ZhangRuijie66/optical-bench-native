using System.Globalization;
using System.Text.RegularExpressions;
using OpticalBench.Core.Model;

namespace OpticalBench.Core.Catalog;

/// <summary>
/// Thorlabs 风格光机结构件尺寸与型号库。全部数值逐字取自 <c>js/catalog.js</c> 原件
/// （摘要文档里的 AB 系列接杆、标称套管长度、KB1/CF105 等均为旧版，已按原件纠正）。
/// 单位统一为 mm，长度不含特殊说明时均为毫米。
/// </summary>
public static class PartCatalog
{
    /// <summary>螺纹规格。<paramref name="Od"/> 为螺纹外径，<paramref name="BodyOd"/> 为套筒本体外径。</summary>
    public readonly record struct ThreadSpec(string Label, double Od, double BodyOd, double Ca);

    public static readonly IReadOnlyDictionary<string, ThreadSpec> Threads =
        new Dictionary<string, ThreadSpec>(StringComparer.Ordinal)
        {
            ["SM05"] = new("SM05 (0.535\"-40)", 13.6, 15.9, 10.2),
            ["SM1"] = new("SM1 (1.035\"-40)", 26.3, 30.48, 22.9),
            ["SM2"] = new("SM2 (2.035\"-40)", 51.7, 55.88, 48.3),
        };

    /// <summary>套管型号 → STEP 实测总长（含端部卡环），catalog.js:11-19。</summary>
    public static readonly IReadOnlyDictionary<string, double> Sm1Tubes =
        new Dictionary<string, double>(StringComparer.Ordinal)
        {
            ["SM1L03"] = 11.43, ["SM1L05"] = 16.51, ["SM1L10"] = 29.21,
            ["SM1L15"] = 41.91, ["SM1L20"] = 54.61, ["SM1L25"] = 67.31,
            ["SM1L30"] = 80.01, ["SM1L35"] = 92.71, ["SM1L40"] = 105.41,
        };

    public static readonly IReadOnlyDictionary<string, double> Sm2Tubes =
        new Dictionary<string, double>(StringComparer.Ordinal)
        {
            ["SM2L03"] = 11.43, ["SM2L05"] = 16.51, ["SM2L10"] = 29.21,
            ["SM2L15"] = 41.91, ["SM2L20"] = 54.61, ["SM2L27"] = 72.39,
            ["SM2L30"] = 80.01,
        };

    /// <summary>全部合法套管型号（供 UI 下拉使用，顺序与 catalog.js 相同）。</summary>
    public static readonly string[] TubeKeys =
        ["SM1L03", "SM1L05", "SM1L10", "SM1L15", "SM1L20", "SM1L25", "SM1L30", "SM1L35", "SM1L40",
         "SM2L03", "SM2L05", "SM2L10", "SM2L15", "SM2L20", "SM2L27", "SM2L30"];

    /// <summary>Ø12.7 mm 不锈钢接杆（TR 系列，M4 螺柱 / M6 螺纹孔）。</summary>
    public static readonly IReadOnlyDictionary<string, double> Posts =
        new Dictionary<string, double>(StringComparer.Ordinal)
        {
            ["TR50/M"] = 50, ["TR100/M"] = 100, ["TR150/M"] = 150,
            ["TR200/M"] = 200, ["TR250/M"] = 250, ["TR300/M"] = 300,
        };

    public const double PostDiameter = 12.7;
    public const string DefaultPost = "TR100/M";

    /// <summary>Ø12.7 mm 接杆支架（PH 系列，弹簧式六角锁定手拧螺丝）规格。catalog.js:96-103。</summary>
    /// <param name="Key">官方模型 key（不带 /M，如 PH100）</param>
    /// <param name="Height">支架高度 H（mm，与官方模型 bbox 高度一致）</param>
    /// <param name="Label">网站下拉文案（逐字）</param>
    public readonly record struct PostHolderSpec(string Key, double Height, string Label);

    /// <summary>
    /// 接杆支架型号库（catalog.js:96-103，按高度升序）。字典键是带 /M 的存档值（el.holder，如 "PH100/M"）。
    /// </summary>
    public static readonly IReadOnlyDictionary<string, PostHolderSpec> PostHolders =
        new Dictionary<string, PostHolderSpec>(StringComparer.Ordinal)
        {
            ["PH1/M"] = new("PH1", 25.4, "PH1/M 接杆支架 (25.4 mm)"),
            ["PH1.5/M"] = new("PH1.5", 38.1, "PH1.5/M 接杆支架 (38.1 mm)"),
            ["PH50/M"] = new("PH50", 50, "PH50/M 接杆支架 (50 mm)"),
            ["PH75/M"] = new("PH75", 75, "PH75/M 接杆支架 (75 mm)"),
            ["PH100/M"] = new("PH100", 100, "PH100/M 接杆支架 (100 mm)"),
            ["PH150/M"] = new("PH150", 150, "PH150/M 接杆支架 (150 mm)"),
        };

    /// <summary>BE1/M 底座转接件圆盘厚度（catalog.js:104；官方模型 bbox[5]=12.32 含螺柱，台面高度取此值）。</summary>
    public const double Be1H = 4.7;

    /// <summary>接杆在支架内的最小插入长度（catalog.js:105）。</summary>
    public const double PostMinEngage = 10;

    /// <summary>
    /// 自动配支架（catalog.js:107-111）：支架长度不超过接杆长度（接杆与支架同规格：50→PH50、100→PH100、150→PH150）。
    /// 没有命中时回退到最矮的 PH1/M。
    /// </summary>
    public static string AutoHolderKey(string postPart)
    {
        var h = Posts.TryGetValue(postPart ?? string.Empty, out var v) ? v : 100d;
        string? pick = null;
        foreach (var kv in PostHolders)          // 字典保持 catalog.js 的升序
            if (kv.Value.Height <= h + 2) pick = kv.Key;
        return pick ?? PostHolders.Keys.First();
    }

    /// <summary>
    /// 接杆支架选型（catalog.js:112-115）：<c>holder</c> 显式指定且为合法 PH 型号时优先，否则按接杆长度自动配。
    /// 返回 <see cref="PostHolders"/> 的字典键（带 /M）。
    /// </summary>
    public static string HolderKeyFor(OpticalElement element)
    {
        ArgumentNullException.ThrowIfNull(element);
        var holder = element.GetString("holder", "auto");
        if (!string.IsNullOrEmpty(holder) && holder != "auto" && PostHolders.ContainsKey(holder)) return holder;
        var post = element.GetString("post", DefaultPost);
        if (string.IsNullOrEmpty(post)) post = DefaultPost;
        return AutoHolderKey(post);
    }

    /// <summary>笼式系统规格。</summary>
    public readonly record struct CageSpec(
        string Model, string Key, double Size, double Thick,
        string RodKey, double RodSpacing, double RodDiameter,
        string CubeModel, double CubeSize);

    /// <summary>30 mm 笼式：CP33 笼板 + ER 系列 Ø6 笼杆，立方 C4W。</summary>
    public static readonly CageSpec Cage = new(
        "CP33", "CP33", 40.64, 8.89, "ER2", 30, 6, "C4W", 50.8);

    /// <summary>60 mm 笼式：LCP34/M 笼板（SM2 螺纹）。</summary>
    public static readonly CageSpec Cage60 = new(
        "LCP34/M", "LCP34", 71.8, 12.7, "ER2", 60, 6, "C4W", 50.8);

    /// <summary>ER 系列笼杆长度，catalog.js:31。</summary>
    public static readonly IReadOnlyDictionary<string, double> CageRods =
        new Dictionary<string, double>(StringComparer.Ordinal)
        {
            ["ER1"] = 25.4, ["ER2"] = 50.8, ["ER3"] = 76.2, ["ER4"] = 101.6,
        };

    /// <summary>调整架 / 安装件。</summary>
    public readonly record struct HeadSpec(string Label, double Body, double Depth);
    public static readonly IReadOnlyDictionary<string, HeadSpec> Heads =
        new Dictionary<string, HeadSpec>(StringComparer.Ordinal)
        {
            ["KM100"] = new("KM100 运动学镜架（Ø1\"，±4° 俯仰/偏摆）", 52, 39),
            ["KM200"] = new("KM200 运动学镜架（Ø2\"）", 78, 42),
            ["KCB1"] = new("KCB1/M 30 mm 笼式直角调整架", 48.3, 48.3),
            ["LMR1"] = new("LMR1/M 透镜安装座（Ø1\"，带卡环）", 30.5, 10.2),
            ["LMR2"] = new("LMR2/M 透镜安装座（Ø2\"，带卡环）", 55.9, 12.7),
            ["SM1RC"] = new("SM1RC(/M) 透镜套管滑环", 35.6, 0),
            ["SM2RC"] = new("SM2RC(/M) 透镜套管滑环", 63.5, 0),
            ["SM1RR"] = new("SM1RR 卡环（Ø26.3，厚 2.0）", 22.9, 2),
        };

    /// <summary>底座 / 位移台。</summary>
    public readonly record struct BaseSpec(string Label, double Diameter, double Width, double Depth, double Height);

    /// <summary>
    /// 底座 / 位移台型号库（catalog.js:117-123）。旧版 PB1 已移除：
    /// 桌面默认底座改为 BE1/M 底座转接件 + CF125C/M 叉式压块（压块随附松不脱螺丝 CF125C-SCREW）。
    /// CF125C 无圆形/长方形尺寸字段（0 占位）。DT12XY 的 Width/Depth/Height 与官方模型 bbox 一致。
    /// </summary>
    public static readonly IReadOnlyDictionary<string, BaseSpec> Bases =
        new Dictionary<string, BaseSpec>(StringComparer.Ordinal)
        {
            ["BE1"] = new("BE1/M 底座转接件（Ø31.8 mm，带 M6 螺柱）", 31.75, 0, 0, 4.7),
            ["CF125C"] = new("CF125C/M 叉式压块（1.25\" 底座，31.5 mm 沉头槽，M6 松不脱螺丝）", 0, 0, 0, 0),
            ["DT12XY"] = new("DT12XY/M 12.7 mm XY 燕尾式位移台（带底板）", 0, 52.1, 45.8, 35.6),
            ["RP005"] = new("RP005/M Ø1\" 手动旋转位移台", 40.2, 0, 0, 17.3),
        };

    /// <summary>按口径自动选出的套管信息。</summary>
    public readonly record struct TubeSpec(string Series, string Key, double Length, double BodyOd);

    /// <summary>安装方式。缺省值严格复刻 <c>app.js:519</c>。</summary>
    public static string MountOf(OpticalElement element)
    {
        ArgumentNullException.ThrowIfNull(element);
        var fallback = element.Type switch
        {
            ElementType.Mirror => "kb1",
            ElementType.Laser => "housing",
            _ => "post",
        };
        var value = element.GetString("mount", fallback);
        return string.IsNullOrWhiteSpace(value) ? fallback : value;
    }

    /// <summary>光学件包络直径（决定能装进哪套螺纹/笼式），catalog.js:44-56。</summary>
    public static double OpticDiameter(OpticalElement element)
    {
        ArgumentNullException.ThrowIfNull(element);
        return element.Type switch
        {
            ElementType.Lens => element.GetDouble("diameter", 25.4),
            ElementType.Aperture => element.GetDouble("outerDiameter", 25.4),
            ElementType.Polarizer or ElementType.Filter => element.GetDouble("diameter", 25.4),
            ElementType.BeamSplitter => IsCube(element)
                ? element.GetDouble("size", 25.4)
                : element.GetDouble("diameter", 50.8),
            ElementType.Mirror => element.Params.Contains("diameter")
                ? element.GetDouble("diameter")
                : Math.Max(element.GetDouble("width", 25.4), element.GetDouble("height", 25.4)),
            ElementType.Screen => Math.Max(element.GetDouble("width", 80), element.GetDouble("height", 80)),
            ElementType.Prism => Math.Max(element.GetDouble("side", 60), element.GetDouble("height", 50)),
            _ => element.Type == ElementType.Laser ? 24d : 36d,
        };
    }

    private static bool IsCube(OpticalElement element) =>
        string.Equals(element.GetString("shape", "plate"), "cube", StringComparison.Ordinal);

    /// <summary>
    /// 按口径选 SM1 / SM2；超过 SM2 返回 null（需改用接杆式 LMR2 透镜座）。
    /// SM2 找不到旧存档的 SM2L25 时按原件特判回退 SM2L27。
    /// </summary>
    public static TubeSpec? TubeFor(OpticalElement element)
    {
        ArgumentNullException.ThrowIfNull(element);
        var d = OpticDiameter(element);
        var series = d <= Threads["SM1"].Od + 0.7 ? "SM1"
            : d <= Threads["SM2"].Od - 0.5 ? "SM2" : null;
        if (series is null) return null;

        var table = series == "SM1" ? Sm1Tubes : Sm2Tubes;
        var want = element.GetString("tube", "SM1L15");
        var nn = ParseTubeSuffix(want).ToString("00", CultureInfo.InvariantCulture);
        if (series == "SM2" && !table.ContainsKey("SM2L" + nn)) nn = "27";
        var key = series + "L" + nn;
        if (!table.ContainsKey(key)) key = series + "L15";
        return new TubeSpec(series, key, table[key], Threads[series].BodyOd);
    }

    private static int ParseTubeSuffix(string want)
    {
        var text = want.Trim();
        if (text.StartsWith("SM1L", StringComparison.Ordinal) || text.StartsWith("SM2L", StringComparison.Ordinal))
            text = text.Substring(4);
        var digits = Regex.Match(text, @"^\d+").Value;
        return int.TryParse(digits, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) && n > 0 ? n : 15;
    }

    /// <summary>按口径选笼式规格：Ø≤27 mm 用 30 mm 笼式，否则 60 mm 笼式。</summary>
    public static CageSpec CageFor(OpticalElement element)
    {
        ArgumentNullException.ThrowIfNull(element);
        return OpticDiameter(element) <= 27 ? Cage : Cage60;
    }

    /// <summary>底座型号键（app.js:767-771 的 stackBaseZ）。默认底座改为 BE1/M（旧 PB1 已无）。</summary>
    public static string StageKeyOf(OpticalElement element)
    {
        ArgumentNullException.ThrowIfNull(element);
        return element.GetString("stage", "none") switch
        {
            "xy2" => "DT12XY",
            "er1" => "RP005",
            _ => "BE1",
        };
    }

    /// <summary>
    /// BOM 条目清单，逐条对应 <c>catalog.js:103-155</c> 的 push 顺序，末尾按首次出现去重。
    /// </summary>
    public static IReadOnlyList<string> BomItems(OpticalElement element)
    {
        ArgumentNullException.ThrowIfNull(element);
        var bom = new List<string>();
        var m = MountOf(element);
        var d = OpticDiameter(element);

        if (m == "sm1")
        {
            var t = TubeFor(element);
            if (t is not null)
            {
                bom.Add($"{t.Value.Key} {t.Value.Series} 透镜套管");
                bom.Add(t.Value.Series == "SM2" ? "SM2RR 卡环（随套管附带）" : "SM1RR 卡环（随套管附带）");
                bom.Add(t.Value.Series == "SM2" ? "SM2RC(/M) 滑环" : "SM1RC(/M) 滑环");
            }
            else
            {
                bom.Add($"LMR2 透镜座(Ø{d:0} mm)");
            }
        }
        else if (m == "cage30")
        {
            if ((element.Type == ElementType.BeamSplitter || element.Type == ElementType.Dichroic) && IsCube(element))
            {
                bom.Add("C4W 30 mm 笼式立方体");
                bom.Add("ER2 笼杆 ×4");
            }
            else if (element.Type == ElementType.Prism)
            {
                bom.Add("C4W 30 mm 笼式立方体");
                bom.Add("ER2 笼杆 ×4");
            }
            else if (element.Type == ElementType.Mirror)
            {
                bom.Add("KCB1/M 笼式直角调整架");
                bom.Add("ER2 笼杆 ×8");
            }
            else
            {
                var c = CageFor(element);
                bom.Add($"{c.Model} 笼板({c.RodSpacing:0} mm 笼式)");
                bom.Add($"{c.RodKey} 笼杆 ×4");
            }
        }
        else if (m == "post" && element.Type is ElementType.Lens or ElementType.Aperture
                 or ElementType.Polarizer or ElementType.Filter)
        {
            bom.Add(d <= 27 ? "LMR1/M 透镜安装座" : "LMR2/M 透镜安装座");
        }

        if (element.Type == ElementType.Mirror && m == "kb1")
            bom.Add(d <= 27 ? "KM100 运动学镜架" : "KM200 运动学镜架");

        if (element.Type == ElementType.BeamSplitter)
            bom.Add(IsCube(element)
                ? "BS013 50:50 非偏振分束立方(25.4 mm)"
                : $"板式分束镜(Ø{element.GetDouble("diameter", 50.8):0.0} mm, 50:50)");

        if (element.Type == ElementType.Polarizer)
        {
            bom.Add("LPVISE100-A 线偏振片");
            bom.Add("SM1 偏振片安装座");
        }

        if (element.Type == ElementType.Filter)
        {
            var f = element.GetString("ftype", "nd") switch
            {
                "nd" => "中性密度滤光片（ND）",
                "lp" => "长波通滤光片",
                "sp" => "短波通滤光片",
                "bp" => "带通滤光片",
                _ => "滤光片",
            };
            bom.Add(f);
            bom.Add("SM1 滤光片固定环");
        }

        if (element.Type == ElementType.Dichroic)
        {
            var cutoff = element.GetDouble("cutoff", 505);
            var model = cutoff > 495 && cutoff < 515 ? "DMLP505R" : "DMLP 系列长通二向色镜";
            bom.Add(IsCube(element)
                ? $"{model}(立方)"
                : $"{model} 长通二向色镜(短波反射/长波透射)");
            if (IsCube(element)) bom.Add("C4W 30 mm 笼式立方体");
        }

        if (element.Type == ElementType.Fluorophore) bom.Add("荧光样品载玻片 + 盖玻片");
        if (element.Type == ElementType.Dump) bom.Add("光束陷阱 / 挡光板（黑化铝板）");
        if (element.Type == ElementType.Grating)
            bom.Add($"Ronchi 振幅光栅 / DMD 结构光调制器 (Λ={element.GetDouble("period", 3):0} mm)");

        if (element.Type == ElementType.Prism && m == "post") bom.Add("棱镜平台 + 接杆");

        if (element.Type == ElementType.Screen)
        {
            bom.Add(m == "cage30" ? "ER2 笼杆 ×4" : "屏幕夹持座");
            bom.Add("光束观察卡");
        }

        if (m != "none")
        {
            var post = element.GetString("post", DefaultPost);
            // catalog.js:174：有 post 就直接用其档位名，缺省才落 'TR100/M 接杆 Ø12.7'（JS 的 || 语义）
            if (string.IsNullOrEmpty(post)) post = "TR100/M 接杆 Ø12.7";
            bom.Add(post);
        }
        if (m != "none")
        {
            // catalog.js:175-179：默认组合改为「接杆支架 + BE1/M 底座转接件 + CF125C/M 叉式压块」
            var st = element.GetString("stage", "none");
            var hk = HolderKeyFor(element);
            if (st == "xy2")
            {
                bom.Add("DT12XY/M XY 位移台");
                bom.Add($"{hk} 接杆支架");
            }
            else if (st == "er1")
            {
                bom.Add("RP005/M 旋转位移台");
                bom.Add($"{hk} 接杆支架");
            }
            else
            {
                bom.Add($"{hk} 接杆支架");
                bom.Add("BE1/M 底座转接件");
                bom.Add("CF125C/M 叉式压块");
            }
        }

        // 去重但保持首次出现顺序（catalog.js:154）
        return bom.Where((x, i) => bom.IndexOf(x) == i).ToArray();
    }

    /// <summary>属性面板底部显示的 BOM 型号串（条目以 " · " 分隔）。</summary>
    public static string BomFor(OpticalElement element) => string.Join(" · ", BomItems(element));
}
