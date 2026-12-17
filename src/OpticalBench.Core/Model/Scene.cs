using System.Text;

namespace OpticalBench.Core.Model;

/// <summary>
/// 一个光路场景。Elements 直接对应存档 JSON 的 elements 数组；
/// 序号按网站 state.seq 的规则按“创建时使用的 type/button key”分别自增（不从存档恢复）。
/// </summary>
public sealed class Scene
{
    private const string Base36Digits = "0123456789abcdefghijklmnopqrstuvwxyz";
    private readonly Dictionary<string, int> _seq = new(StringComparer.Ordinal);

    public List<OpticalElement> Elements { get; set; } = [];

    /// <summary>光源（laser/collimated/point/diverging）。</summary>
    public IEnumerable<OpticalElement> Sources => Elements.Where(e => IsSource(e.Type));

    /// <summary>非光源的光学件。</summary>
    public IEnumerable<OpticalElement> Optics => Elements.Where(e => !IsSource(e.Type));

    public OpticalElement? FindById(string id) =>
        Elements.FirstOrDefault(e => string.Equals(e.Id, id, StringComparison.Ordinal));

    public IEnumerable<OpticalElement> OfType(ElementType type) => Elements.Where(e => e.Type == type);

    public void Add(OpticalElement element)
    {
        ArgumentNullException.ThrowIfNull(element);
        Elements.Add(element);
    }

    public bool Remove(string id)
    {
        var el = FindById(id);
        return el is not null && Elements.Remove(el);
    }

    /// <summary>取下一个自增序号（网站 state.seq[key] = (seq[key] ?? 0) + 1）。</summary>
    public int NextSequence(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        _seq[key] = _seq.TryGetValue(key, out var n) ? n + 1 : 1;
        return _seq[key];
    }

    /// <summary>网站 Id 格式：${prefix}-${Date.now().toString(36)}-${n}。</summary>
    public static string NewId(string prefix, int n) =>
        $"{prefix}-{ToBase36(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())}-{n}";

    public static bool IsSource(ElementType type) =>
        type is ElementType.Laser or ElementType.Collimated or ElementType.Point or ElementType.Diverging;

    private static string ToBase36(long value)
    {
        if (value == 0) return "0";
        var sb = new StringBuilder();
        while (value > 0)
        {
            sb.Insert(0, Base36Digits[(int)(value % 36)]);
            value /= 36;
        }
        return sb.ToString();
    }
}
