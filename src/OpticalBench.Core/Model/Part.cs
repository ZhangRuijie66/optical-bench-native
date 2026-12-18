using System.Numerics;

namespace OpticalBench.Core.Model;

/// <summary>
/// 结构件 / 紧固件的种类。装配链的合法父子关系由 <c>AssemblyRules</c> 规定：
/// 底座 → 接杆支架（套筒）→ 接杆 → 镜架 → 光学件；压块挂在套筒或底座上，螺丝挂在压块上。
/// </summary>
public enum PartKind
{
    /// <summary>底座 / 位移台（BE1、DT12XY、RP005），直接放在桌面上。</summary>
    Base,

    /// <summary>接杆支架（PH 系列，俗称套筒），放在桌面上或底座顶面。</summary>
    Holder,

    /// <summary>接杆（TR 系列），插在接杆支架里，可上下滑动调高度。</summary>
    Post,

    /// <summary>镜架 / 安装座（LMR、KM、SM1 套管、笼板、立方体、平台、夹持座、壳体托架），装在接杆顶端。</summary>
    Mount,

    /// <summary>叉式压块（CF125C），卡在套筒或底座上，把装配体压在桌面孔位。</summary>
    Clamp,

    /// <summary>松不脱螺丝（CF125C-SCREW），装在压块的腰形槽里，可拧入 / 拧出。</summary>
    Screw,
}

/// <summary>
/// 一个独立的结构件 / 紧固件。
/// <para>
/// 零件是场景里的一等实体：既可以单独摆在桌面上（<see cref="ParentId"/> 为 null），
/// 也可以挂在另一个零件上（<see cref="ParentId"/> 指向父零件）。世界位姿不由零件自己保存，
/// 而是由 <c>AssemblyResolver</c> 按装配树解析出来——子零件的 XY 跟随父零件，只有根零件的
/// <see cref="Pos"/> 才是有意义的桌面坐标。
/// </para>
/// <para>
/// 状态字段放在 <see cref="Params"/> 里（可存档）：接杆的 <c>slide</c>（插入深度）、
/// 镜架的 <c>yaw</c>（没装光学件时的朝向）、压块的 <c>angle</c>、螺丝的 <c>screwR</c> 与 <c>fixed</c>。
/// </para>
/// </summary>
public sealed class Part
{
    public string Id { get; set; } = string.Empty;
    public PartKind Kind { get; set; }

    /// <summary>型号键：官方模型 key（如 <c>PH100</c>、<c>TR100</c>、<c>KM100</c>、<c>CF125C</c>）或程序化件键。</summary>
    public string ModelKey { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    /// <summary>根零件的桌面位置（mm）；Z 分量不参与计算（竖直方向由装配链决定）。</summary>
    public Vector3 Pos { get; set; }

    /// <summary>挂在哪个零件上；null = 单独摆在桌面上。</summary>
    public string? ParentId { get; set; }

    public bool Visible { get; set; } = true;

    public ParamBag Params { get; set; } = new();

    public double GetDouble(string key, double fallback = 0d) => Params.GetDouble(key, fallback);
    public string GetString(string key, string fallback = "") => Params.GetString(key, fallback);
    public bool GetBool(string key, bool fallback = false) => Params.GetBool(key, fallback);
    public int GetInt(string key, int fallback = 0) => Params.GetInt(key, fallback);

    public Part Clone() => new()
    {
        Id = Id,
        Kind = Kind,
        ModelKey = ModelKey,
        Name = Name,
        Pos = Pos,
        ParentId = ParentId,
        Visible = Visible,
        Params = Params.Clone(),
    };
}

/// <summary>PartKind 与存档字符串的双向映射（大小写敏感）。</summary>
public static class PartKindNames
{
    private static readonly Dictionary<PartKind, string> ByKind = new()
    {
        [PartKind.Base] = "base",
        [PartKind.Holder] = "holder",
        [PartKind.Post] = "post",
        [PartKind.Mount] = "mount",
        [PartKind.Clamp] = "clamp",
        [PartKind.Screw] = "screw",
    };

    private static readonly Dictionary<string, PartKind> ByName =
        ByKind.ToDictionary(kv => kv.Value, kv => kv.Key, StringComparer.Ordinal);

    public static string ToWireName(PartKind kind) =>
        ByKind.TryGetValue(kind, out var s) ? s : throw new ArgumentOutOfRangeException(nameof(kind), kind, null);

    public static bool TryParse(string? wireName, out PartKind kind)
    {
        if (wireName is not null && ByName.TryGetValue(wireName, out kind)) return true;
        kind = default;
        return false;
    }

    public static PartKind Parse(string? wireName) =>
        TryParse(wireName, out var kind)
            ? kind
            : throw new FormatException($"存档格式不正确：无法识别的零件种类“{wireName}”");
}
