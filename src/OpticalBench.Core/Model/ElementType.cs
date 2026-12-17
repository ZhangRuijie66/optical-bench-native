namespace OpticalBench.Core.Model;

/// <summary>
/// 元件类型。与网站存档 JSON 的 <c>type</c> 字符串一一对应。
/// 注意：网站没有独立的 bscube 类型——“分束镜·立方”是 bs + shape=cube + mount=cage30。
/// Diverging 引擎支持但没有库按钮，仍保留。
/// </summary>
public enum ElementType
{
    Laser,
    Collimated,
    Point,
    Diverging,
    Lens,
    Mirror,
    Prism,
    Aperture,
    Screen,
    BeamSplitter,
    Polarizer,
    Filter,
    Dichroic,
    Fluorophore,
    Dump,
    Grating,
}

/// <summary>ElementType 与网站 type 字符串的双向映射（大小写敏感，与存档字段一致）。</summary>
public static class ElementTypeNames
{
    private static readonly Dictionary<ElementType, string> ByType = new()
    {
        [ElementType.Laser] = "laser",
        [ElementType.Collimated] = "collimated",
        [ElementType.Point] = "point",
        [ElementType.Diverging] = "diverging",
        [ElementType.Lens] = "lens",
        [ElementType.Mirror] = "mirror",
        [ElementType.Prism] = "prism",
        [ElementType.Aperture] = "aperture",
        [ElementType.Screen] = "screen",
        [ElementType.BeamSplitter] = "bs",
        [ElementType.Polarizer] = "polarizer",
        [ElementType.Filter] = "filter",
        [ElementType.Dichroic] = "dichroic",
        [ElementType.Fluorophore] = "fluorophore",
        [ElementType.Dump] = "dump",
        [ElementType.Grating] = "grating",
    };

    private static readonly Dictionary<string, ElementType> ByName =
        ByType.ToDictionary(kv => kv.Value, kv => kv.Key, StringComparer.Ordinal);

    /// <summary>转网站 type 字符串。</summary>
    public static string ToWireName(ElementType type) =>
        ByType.TryGetValue(type, out var s) ? s : throw new ArgumentOutOfRangeException(nameof(type), type, null);

    /// <summary>解析网站 type 字符串；未识别时返回 false（不抛异常）。</summary>
    public static bool TryParse(string? wireName, out ElementType type)
    {
        if (wireName is not null && ByName.TryGetValue(wireName, out type)) return true;
        type = default;
        return false;
    }

    /// <summary>解析网站 type 字符串；未识别时抛 FormatException（中文消息）。</summary>
    public static ElementType Parse(string? wireName) =>
        TryParse(wireName, out var type)
            ? type
            : throw new FormatException($"存档格式不正确：无法识别的元件类型“{wireName}”");
}
