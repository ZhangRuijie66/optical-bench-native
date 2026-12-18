using System.Text;
using OpticalBench.Core.Render;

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

    /// <summary>
    /// 结构件 / 紧固件（底座、接杆支架、接杆、镜架、压块、螺丝）。
    /// 零件与元件分开摆放，靠 <see cref="Part.ParentId"/> 与 <see cref="OpticalElement.MountPartId"/> 组装。
    /// </summary>
    public List<Part> Parts { get; set; } = [];

    /// <summary>
    /// 平台底板规格（长、宽、板厚、孔距、孔径）。默认 1200×800 标准面包板；
    /// 可在属性面板里改大小 —— 台面网格、孔阵、光束裁剪盒、拖动边界都跟着它走。
    /// </summary>
    public TableSpec Table { get; set; } = TableSpec.Default;

    /// <summary>光源（laser/collimated/point/diverging）。</summary>
    public IEnumerable<OpticalElement> Sources => Elements.Where(e => IsSource(e.Type));

    /// <summary>非光源的光学件。</summary>
    public IEnumerable<OpticalElement> Optics => Elements.Where(e => !IsSource(e.Type));

    public OpticalElement? FindById(string id) =>
        Elements.FirstOrDefault(e => string.Equals(e.Id, id, StringComparison.Ordinal));

    public Part? FindPart(string id) =>
        Parts.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.Ordinal));

    /// <summary>挂在某个零件上的子零件（不含光学件）。</summary>
    public IEnumerable<Part> ChildrenOf(string id) =>
        Parts.Where(p => string.Equals(p.ParentId, id, StringComparison.Ordinal));

    /// <summary>装在某个镜架上的光学件（一个镜架最多装一件）。</summary>
    public OpticalElement? OpticIn(string mountPartId) =>
        Elements.FirstOrDefault(e => string.Equals(e.MountPartId, mountPartId, StringComparison.Ordinal));

    public IEnumerable<OpticalElement> OfType(ElementType type) => Elements.Where(e => e.Type == type);

    public void Add(OpticalElement element)
    {
        ArgumentNullException.ThrowIfNull(element);
        Elements.Add(element);
    }

    public void AddPart(Part part)
    {
        ArgumentNullException.ThrowIfNull(part);
        Parts.Add(part);
    }

    public bool Remove(string id)
    {
        var el = FindById(id);
        return el is not null && Elements.Remove(el);
    }

    /// <summary>
    /// 删除一个零件，并把挂在它上面的东西脱离：子零件 <see cref="Part.ParentId"/> 置空，
    /// 装在这个镜架上的光学件 <see cref="OpticalElement.MountPartId"/> 置空（子零件 / 光学件都不删除）。
    /// <para>
    /// 裸调用<strong>只置空关系、不回填坐标</strong>：子零件变成根零件后会按自己 <see cref="Part.Pos"/> 里
    /// 那份陈旧的桌面坐标重新解析（面板装上去的常常是 (0,0)，会瞬移），光学件的 <see cref="OpticalElement.Pos"/>
    /// 也会停在旧值。要「留在原地」请用 <c>AssemblyResolver.RemovePart(scene, resolved, id)</c>
    /// （先按解析结果回填坐标再调这里）。本方法留给没有子零件的回滚路径（如 AutoMount 建镜架失败时）。
    /// </para>
    /// </summary>
    public bool RemovePart(string id)
    {
        var part = FindPart(id);
        if (part is null) return false;
        foreach (var child in Parts.Where(p => string.Equals(p.ParentId, id, StringComparison.Ordinal)))
            child.ParentId = null;
        foreach (var el in Elements.Where(e => string.Equals(e.MountPartId, id, StringComparison.Ordinal)))
            el.MountPartId = null;
        return Parts.Remove(part);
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
