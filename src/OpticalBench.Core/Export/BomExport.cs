using OpticalBench.Core.Catalog;
using OpticalBench.Core.Model;

namespace OpticalBench.Core.Export;

/// <summary>BOM 的一行：结构件按型号归并、光学件按类型归并。</summary>
public sealed record BomRow(string Category, string Model, string Name, int Count);

/// <summary>
/// 场景的型号清单（BOM）：把场景里的零件按型号归并计数、光学件按类型归并计数，输出 CSV 文本。
/// 纯 CPU、不依赖界面；结构件行给出可采购的型号（如 KM100），光学件行给出类型（如薄透镜）。
/// </summary>
public static class BomExport
{
    /// <summary>结构件行的类别列。</summary>
    public const string PartCategory = "结构件";

    /// <summary>光学件行的类别列。</summary>
    public const string OpticCategory = "光学件";

    /// <summary>
    /// 归并出清单行：结构件在前（按零件种类枚举顺序，同种类内按型号字典序），光学件在后（按类型枚举顺序）。
    /// 型号不在零件库里的仍按原型号列出，名称列回退为型号本身，不丢条目。
    /// </summary>
    public static IReadOnlyList<BomRow> Build(Scene scene)
    {
        ArgumentNullException.ThrowIfNull(scene);

        var rows = new List<BomRow>();

        var partGroups = scene.Parts
            .GroupBy(p => p.ModelKey, StringComparer.Ordinal)
            .Select(g => (Model: g.Key, Kind: g.First().Kind, Count: g.Count()))
            .OrderBy(t => (int)t.Kind)
            .ThenBy(t => t.Model, StringComparer.Ordinal);
        foreach (var (model, _, count) in partGroups)
        {
            string name = PartLibrary.TryGet(model, out var entry) ? entry.Label : model;
            rows.Add(new BomRow(PartCategory, model, name, count));
        }

        var opticGroups = scene.Elements
            .GroupBy(e => e.Type)
            .OrderBy(g => (int)g.Key);
        foreach (var g in opticGroups)
        {
            string model = ElementTypeNames.ToWireName(g.Key);
            string name = ElementSchemas.Get(g.Key).DisplayName;
            rows.Add(new BomRow(OpticCategory, model, name, g.Count()));
        }

        return rows;
    }

    /// <summary>把清单行写成 CSV：首行表头，CRLF 行尾；字段含逗号、引号或换行时按 RFC 4180 加引号。</summary>
    public static string ToCsv(IReadOnlyList<BomRow> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);

        var sb = new System.Text.StringBuilder();
        sb.Append("类别,型号,名称,数量").Append("\r\n");
        foreach (var row in rows)
        {
            sb.Append(Escape(row.Category)).Append(',')
              .Append(Escape(row.Model)).Append(',')
              .Append(Escape(row.Name)).Append(',')
              .Append(row.Count.ToString(System.Globalization.CultureInfo.InvariantCulture))
              .Append("\r\n");
        }
        return sb.ToString();
    }

    private static string Escape(string field)
    {
        if (field.IndexOfAny([',', '"', '\n', '\r']) < 0) return field;
        return "\"" + field.Replace("\"", "\"\"") + "\"";
    }
}
