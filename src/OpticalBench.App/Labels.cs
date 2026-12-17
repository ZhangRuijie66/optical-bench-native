using OpticalBench.Core.Catalog;
using OpticalBench.Core.Model;

namespace OpticalBench.App;

/// <summary>网站文案与下拉选项的中文映射（逐字取自契约文档 §1.1 / §8.3 / §10）。</summary>
public static class Labels
{
    private static readonly Dictionary<string, string> Map = new(StringComparer.Ordinal)
    {
        ["cross"] = "十字双扇面",
        ["horizontal"] = "水平扇面",
        ["vertical"] = "竖直扇面",
        ["cone"] = "锥束",
        ["unpol"] = "非偏振",
        ["linear"] = "线偏振",
        ["plate"] = "平行平板",
        ["cube"] = "立方分束镜",
        ["nd"] = "ND 中性密度",
        ["lp"] = "长波通",
        ["sp"] = "短波通",
        ["bp"] = "带通",
        ["uniform"] = "均匀",
        ["stripes"] = "条纹",
        ["checker"] = "棋盘",
        ["rings"] = "同心环",
        ["star"] = "西门子星",
        ["dots"] = "点阵",
        ["text"] = "文字",
        ["snowflake"] = "六角枝晶雪花",
        ["snowflakePlate"] = "六角扇形板雪花",
        ["hex"] = "六角晶格",
        ["sm1"] = "SM1 透镜套管",
        ["cage30"] = "30 mm 笼式",
        ["post"] = "接杆夹持",
        ["none"] = "无",
        ["kb1"] = "KB1/KB45 调整架",
        ["housing"] = "自带壳体",
        // stage「xy2」「er1」的新款文案在 ElementSchemas.StageOptionLabels 里，见 Option()。
    };

    /// <summary>
    /// 取某个下拉框选项的中文（<paramref name="specKey"/> 为 schema 字段名）。
    /// 「stage」「holder」的新版型号文案与 Core 的 <see cref="ElementSchemas.StageOptionLabels"/> /
    /// <see cref="ElementSchemas.HolderOptionLabels"/> 同源（「none」在两个字段里含义不同，必须按字段名分流）。
    /// </summary>
    public static string Option(string specKey, string key) => specKey switch
    {
        "stage" => ElementSchemas.StageOptionLabels.TryGetValue(key, out var st) ? st : key,
        "holder" => ElementSchemas.HolderOptionLabels.TryGetValue(key, out var ho) ? ho : key,
        _ => Map.TryGetValue(key, out var s) ? s : key,
    };

    /// <summary>无字段上下文的文案查询（等价于普通参数下拉）。</summary>
    public static string Of(string key) => Map.TryGetValue(key, out var s) ? s : key;

    public static string Tube(string key)
    {
        double len = PartCatalog.Sm1Tubes.TryGetValue(key, out var a)
            ? a
            : PartCatalog.Sm2Tubes.TryGetValue(key, out var b) ? b : 0d;
        bool sm2 = key.StartsWith("SM2", StringComparison.Ordinal);
        return $"{key} ({len:0.##} mm, Ø{(sm2 ? "2" : "1")}\")";
    }

    public static string Post(string key) =>
        PartCatalog.Posts.TryGetValue(key, out var len) ? $"{key} ({len:0} mm)" : key;
}
