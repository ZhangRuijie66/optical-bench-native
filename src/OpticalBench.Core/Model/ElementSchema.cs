using System.Numerics;

namespace OpticalBench.Core.Model;

/// <summary>属性面板控件种类（对应网站 SCHEMAS 第三列的 num/check/select/text/color）。</summary>
public enum ParamKind
{
    Number,
    Checkbox,
    Select,
    Text,
}

/// <summary>
/// 一条参数定义。Key 与网站存档字段逐字一致；Label 为中文界面文案；
/// Min/Max 仅在引擎有钳制时填写（网站 number 输入本身无 min/max）。
/// </summary>
public sealed record ParamSpec(
    string Key,
    string Label,
    ParamKind Kind,
    string Unit = "",
    object? Default = null,
    double? Min = null,
    double? Max = null,
    double? Step = null,
    IReadOnlyList<string>? Options = null,
    string Group = "参数")
{
    public static ParamSpec Number(string key, string label, string unit, double def,
        double? min = null, double? max = null, double? step = 0.01, string group = "参数") =>
        new(key, label, ParamKind.Number, unit, def, min, max, step, null, group);

    public static ParamSpec Select(string key, string label, string def, params string[] options) =>
        new(key, label, ParamKind.Select, string.Empty, def, null, null, null, options, "参数");

    public static ParamSpec Check(string key, string label, bool def) =>
        new(key, label, ParamKind.Checkbox, string.Empty, def, null, null, null, null, "参数");

    public static ParamSpec Text(string key, string label, string def) =>
        new(key, label, ParamKind.Text, string.Empty, def, null, null, null, null, "参数");
}

/// <summary>
/// 单个元件类型的 schema：默认值 + 参数定义 + 新建元件时的位置/姿态规则。
/// 网站没有显式默认值的字段在此给出合法默认值（select 特别避免 'cross' 兜底陷阱）。
/// </summary>
public sealed class ElementSchema
{
    /// <summary>空台（maxX = −350）时的默认位置；非空台时 X 由 PosOffsetFromMaxX 决定。</summary>
    public Vector3 DefaultPos { get; }

    public ElementSchema(
        ElementType type,
        string displayName,
        IReadOnlyList<ParamSpec> @params,
        double posY,
        double posZ,
        double posOffsetFromMaxX,
        double defaultYaw,
        bool faceBase = true,
        string? libraryKey = null,
        bool isSource = false,
        string mount = "post",
        string? tube = null,
        string post = "TR100/M",
        string stage = "none")
    {
        Type = type;
        DisplayName = displayName;
        Params = @params;
        DefaultYaw = defaultYaw;
        FaceBase = faceBase;
        LibraryKey = libraryKey;
        IsSource = isSource;
        PosOffsetFromMaxX = posOffsetFromMaxX;
        Mount = mount;
        Tube = tube;
        Post = post;
        Stage = stage;
        // 网站：光源空台 [-400,0,100]，其余 [maxX+offset, y, z]，maxX 初值 -350
        DefaultPos = new Vector3((float)(isSource ? -400d : -350d + posOffsetFromMaxX), (float)posY, (float)posZ);
    }

    public ElementType Type { get; }
    public string DisplayName { get; }
    public IReadOnlyList<ParamSpec> Params { get; }
    public double DefaultYaw { get; }
    public double DefaultPitch => 0d;
    public double DefaultRoll => 0d;
    public bool FaceBase { get; }
    public string? LibraryKey { get; }
    public bool IsSource { get; }
    public double PosOffsetFromMaxX { get; }
    public string Mount { get; }
    public string? Tube { get; }
    public string Post { get; }
    public string Stage { get; }

    /// <summary>按 schema 默认值 + 可选增量参数创建一个合法元件（含 Id/名称/位置/姿态）。</summary>
    public OpticalElement Create(
        Scene scene,
        string? sequenceKey = null,
        string? namePrefix = null,
        IReadOnlyDictionary<string, object?>? overrides = null)
    {
        ArgumentNullException.ThrowIfNull(scene);
        var key = sequenceKey ?? ElementTypeNames.ToWireName(Type);
        int n = scene.NextSequence(key);

        double maxX = -350d;
        foreach (var existing in scene.Elements) maxX = Math.Max(maxX, existing.Pos.X);
        bool sourceWithScene = IsSource && scene.Elements.Count > 0;
        double x = IsSource ? (sourceWithScene ? maxX + 260d : -400d) : maxX + PosOffsetFromMaxX;

        var bag = new ParamBag();
        foreach (var spec in Params)
            if (spec.Default is not null) bag.SetValue(spec.Key, spec.Default);
        if (overrides is not null)
            foreach (var kv in overrides) bag.SetValue(kv.Key, kv.Value);

        return new OpticalElement
        {
            Id = Scene.NewId(key, n),
            Type = Type,
            Name = $"{namePrefix ?? DisplayName} {n}",
            Pos = new Vector3((float)x, DefaultPos.Y, DefaultPos.Z),
            Yaw = sourceWithScene ? 180d : DefaultYaw,
            Pitch = DefaultPitch,
            Roll = DefaultRoll,
            Visible = true,
            FaceBase = FaceBase,
            Params = bag,
        };
    }
}
