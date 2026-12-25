using System.Numerics;
using OpticalBench.Core.Catalog;
using OpticalBench.Core.Model;

namespace OpticalBench.Core.Assembly;

/// <summary>可调件的螺丝类型：连续量（拧一格变一点）还是开关量（锁紧 / 松开）。</summary>
public enum AdjustmentKind
{
    /// <summary>连续量：每次拧动按 <see cref="AdjustmentDef.Step"/> 变化，钳制在 [Min, Max]。</summary>
    Continuous,

    /// <summary>开关量：0 = 松开，1 = 锁紧（参数里存 bool）。</summary>
    Toggle,
}

/// <summary>
/// 一颗可点的微调螺丝 / 锁紧环 / 滑环。
/// </summary>
/// <param name="Role">角色键：拾取标签后缀（<c>零件id#角色</c>）与参数控制都用它</param>
/// <param name="Label">界面文案</param>
/// <param name="ParamKey">存在 <see cref="Part.Params"/> 里的键</param>
/// <param name="Min">最小值</param>
/// <param name="Max">最大值</param>
/// <param name="Step">点一下的步长（Toggle 忽略）</param>
/// <param name="Unit">单位（Toggle 为空）</param>
/// <param name="Kind">类型</param>
/// <param name="Default">出厂值（连续量 0；锁紧环默认拧紧 = 1，支架锁紧螺丝默认松开 = 0）</param>
public sealed record AdjustmentDef(
    string Role, string Label, string ParamKey,
    double Min, double Max, double Step, string Unit,
    AdjustmentKind Kind = AdjustmentKind.Continuous,
    double Default = 0d);

/// <summary>
/// 「哪些零件有哪些可调螺丝」的单一规格表 + 读写 / 拧动 / 复位。
/// <para>
/// 覆盖四类可调件：运动学调整架（KM100 / KM200 / KCB1 俯仰 + 偏摆）、位移台 / 旋转台
/// （DT12XY 的 X/Y 千分尺、RP005 的旋转微调）、接杆支架的锁紧螺丝（锁住接杆高度）、
/// 透镜座的锁紧环与透镜套管的滑环（轴向调焦）。
/// 数值存在 <see cref="Part.Params"/> 里，随存档走；解析器按它们算位姿，几何层按它们画螺丝状态。
/// </para>
/// </summary>
public static class PartAdjustments
{
    public const double KinematicRangeDeg = 4d;
    public const double KinematicStepDeg = 0.1d;
    public const double StageRangeMm = 3d;
    public const double StageStepMm = 0.05d;
    public const double RotRangeDeg = 15d;
    public const double RotStepDeg = 0.1d;
    public const double FocusRangeMm = 8d;
    public const double FocusStepMm = 0.05d;

    // 五轴调整架（K5X1 / KC5X1）的 X / Y 平移：Thorlabs 规格表 ±1.0 mm、步长 0.1 mm。
    public const double FiveAxisXYRangeMm = 1.0d;
    public const double FiveAxisXYStepMm = 0.1d;

    // 五轴调整架（K5X1 / KC5X1）的 Z 轴向平移：量程按 Thorlabs 规格表，步长取 0.1 mm。
    // KC5X1：Z Adjustment ±3.0 mm (318 µm/rev)；K5X1：Z Travel ±3.2 mm（±0.13"，318 µm/rev）。
    public const double KC5X1ZRangeMm = 3d;
    public const double K5X1ZRangeMm = 3.2d;
    public const double FiveAxisZStepMm = 0.1d;

    // 五轴架 X / Y / Z 三个平移量的参数键（与位移台 DT12XY 的 X/Y 千分尺同名，但只出现在镜架上，不冲突）。
    public const string FiveAxisXParamKey = "adjX";
    public const string FiveAxisYParamKey = "adjY";
    public const string FiveAxisZParamKey = "adjAxial";

    private static readonly AdjustmentDef[] None = [];

    private static readonly AdjustmentDef[] Kinematic =
    [
        new("pitch", "俯仰螺丝", "adjPitch", -KinematicRangeDeg, KinematicRangeDeg, KinematicStepDeg, "°"),
        new("yaw", "偏摆螺丝", "adjYaw", -KinematicRangeDeg, KinematicRangeDeg, KinematicStepDeg, "°"),
    ];

    /// <summary>
    /// 五轴调整架：俯仰 / 偏摆 + X / Y 平移（角色 "x" / "y"，±1.0 mm、0.1 mm 一格）+ Z 轴向平移（角色 "z"）。
    /// X / Y / Z 平移都作用在<strong>可动座（cell）</strong>上：可动座带着光学件走，固定镜架不动。
    /// 三个参数键 <c>adjX</c> / <c>adjY</c> / <c>adjAxial</c> 与 <see cref="FiveAxisOffset"/> 一一对应。
    /// </summary>
    private static AdjustmentDef[] FiveAxis(double zRange) =>
    [
        .. Kinematic,
        new("x", "X 平移", FiveAxisXParamKey, -FiveAxisXYRangeMm, FiveAxisXYRangeMm, FiveAxisXYStepMm, "mm"),
        new("y", "Y 平移", FiveAxisYParamKey, -FiveAxisXYRangeMm, FiveAxisXYRangeMm, FiveAxisXYStepMm, "mm"),
        new("z", "Z 轴向平移", FiveAxisZParamKey, -zRange, zRange, FiveAxisZStepMm, "mm"),
    ];

    private static readonly AdjustmentDef[] FiveAxisK5X1 = FiveAxis(K5X1ZRangeMm);
    private static readonly AdjustmentDef[] FiveAxisKC5X1 = FiveAxis(KC5X1ZRangeMm);

    private static readonly AdjustmentDef[] Focus =
    [
        new("focus", "滑环 · 轴向调焦", "adjAxial", -FocusRangeMm, FocusRangeMm, FocusStepMm, "mm"),
    ];

    private static readonly AdjustmentDef[] RingLock =
    [
        new("ring", "锁紧环", "ringLocked", 0, 1, 1, "", AdjustmentKind.Toggle, 1),
    ];

    private static readonly AdjustmentDef[] StageXY =
    [
        new("x", "X 千分尺", "adjX", -StageRangeMm, StageRangeMm, StageStepMm, "mm"),
        new("y", "Y 千分尺", "adjY", -StageRangeMm, StageRangeMm, StageStepMm, "mm"),
    ];

    private static readonly AdjustmentDef[] StageRot =
    [
        new("rot", "旋转微调", "adjRot", -RotRangeDeg, RotRangeDeg, RotStepDeg, "°"),
    ];

    private static readonly AdjustmentDef[] HolderLock =
    [
        new("lock", "锁紧螺丝", "locked", 0, 1, 1, "", AdjustmentKind.Toggle, 0),
    ];

    /// <summary>某型号零件上有哪些可点的螺丝（没有则为空）。</summary>
    public static IReadOnlyList<AdjustmentDef> For(PartKind kind, string modelKey)
    {
        switch (kind)
        {
            case PartKind.Mount:
                if (!MountSpecs.TryGet(modelKey, out var spec)) return None;
                // 五轴调整架（K5X1 / KC5X1）：俯仰 / 偏摆 + X / Y 平移 + Z 轴向平移（Style 仍是 "km"，要在 style 分派之前拦住）。
                if (MountSpecs.IsFiveAxis(spec))
                    return spec.Key == "K5X1" ? FiveAxisK5X1 : FiveAxisKC5X1;
                return spec.Style switch
                {
                    "km" or "kcb1" => Kinematic,
                    "tube" => Focus,
                    "lmr" => RingLock,
                    _ => None,
                };

            case PartKind.Base:
                return modelKey switch
                {
                    "DT12XY" => StageXY,
                    "RP005" => StageRot,
                    _ => None,
                };

            case PartKind.Holder:
                return HolderLock;

            default:
                return None;
        }
    }

    public static IReadOnlyList<AdjustmentDef> For(Part part)
    {
        ArgumentNullException.ThrowIfNull(part);
        return For(part.Kind, part.ModelKey);
    }

    /// <summary>按角色找这个零件上的某颗螺丝。</summary>
    public static bool TryGet(Part part, string role, out AdjustmentDef def)
    {
        ArgumentNullException.ThrowIfNull(part);
        foreach (var d in For(part))
        {
            if (string.Equals(d.Role, role, StringComparison.Ordinal))
            {
                def = d;
                return true;
            }
        }
        def = null!;
        return false;
    }

    /// <summary>当前值（连续量 mm / °；开关量 0 / 1），没设过取默认值。</summary>
    public static double Value(Part part, AdjustmentDef def)
    {
        ArgumentNullException.ThrowIfNull(part);
        ArgumentNullException.ThrowIfNull(def);
        if (def.Kind == AdjustmentKind.Toggle)
            return part.GetBool(def.ParamKey, def.Default > 0.5) ? 1d : 0d;
        double v = part.GetDouble(def.ParamKey, def.Default);
        return double.IsFinite(v) ? Math.Clamp(v, def.Min, def.Max) : def.Default;
    }

    /// <summary>写一个值（钳制到范围），返回实际生效值。</summary>
    public static double Set(Part part, AdjustmentDef def, double value)
    {
        ArgumentNullException.ThrowIfNull(part);
        ArgumentNullException.ThrowIfNull(def);
        if (def.Kind == AdjustmentKind.Toggle)
        {
            bool on = value > 0.5;
            part.Params.Set(def.ParamKey, on);
            return on ? 1d : 0d;
        }
        double v = Math.Clamp(value, def.Min, def.Max);
        part.Params.Set(def.ParamKey, v);
        return v;
    }

    /// <summary>拧一格（<paramref name="steps"/> 可正可负）：返回拧完后的值。</summary>
    public static double Nudge(Part part, AdjustmentDef def, int steps = 1)
    {
        ArgumentNullException.ThrowIfNull(part);
        ArgumentNullException.ThrowIfNull(def);
        if (def.Kind == AdjustmentKind.Toggle)
        {
            bool on = part.GetBool(def.ParamKey, def.Default > 0.5);
            bool flipped = steps % 2 != 0 ? !on : on;
            part.Params.Set(def.ParamKey, flipped);
            return flipped ? 1d : 0d;
        }
        double current = Value(part, def);
        // 步长是十进制小数（0.1 / 0.05），四舍五入到 1e-4 避免 0.1+0.2 这类浮点毛刺。
        double next = Math.Clamp(Math.Round(current + def.Step * steps, 4), def.Min, def.Max);
        part.Params.Set(def.ParamKey, next);
        return next;
    }

    /// <summary>把一颗螺丝复位到出厂值。</summary>
    public static void Reset(Part part, AdjustmentDef def)
    {
        ArgumentNullException.ThrowIfNull(part);
        ArgumentNullException.ThrowIfNull(def);
        Set(part, def, def.Default);
    }

    /// <summary>复位这个零件上的全部螺丝。</summary>
    public static void ResetAll(Part part)
    {
        foreach (var def in For(part)) Set(part, def, def.Default);
    }

    /// <summary>
    /// 换型号时清掉不属于新型号的调节参数（B10 + A14）：只删<strong>差集</strong>，同名同义键保留。
    /// <para>
    /// 「同义」按角色 + 参数键 + 类型 + 单位判定（<see cref="AdjustmentDef.Role"/> 优先），
    /// 俯仰 / 偏摆两组活动镜架螺丝虽在不同型号里角色名可能不同，但语义同义也保留：
    /// KM100→KM200、K5X1→KC5X1、SM1L20→SM1L40 这类同族互换保留已调好的俯仰 / 偏摆 / 平移 / 调焦；
    /// 五轴 X / Y / Z 平移与套管调焦（角色 <c>focus</c>）虽然共用 <c>adjAxial</c> 参数键，
    /// 但角色不同、量程不同，仍按差集清掉，避免五轴换套管残留调焦量（B10）。
    /// 新模型未设置的参数自动回到出厂默认值。返回实际删掉的参数键个数。
    /// </para>
    /// </summary>
    public static int ClearAdjustments(Part part, string oldModelKey)
    {
        ArgumentNullException.ThrowIfNull(part);
        ArgumentNullException.ThrowIfNull(oldModelKey);
        var oldDefs = For(part.Kind, oldModelKey);
        if (oldDefs.Count == 0) return 0;
        var newDefs = For(part);
        int removed = 0;
        foreach (var def in oldDefs)
        {
            bool stillApplicable = string.Equals(def.ParamKey, "adjPitch", StringComparison.Ordinal) ||
                                   string.Equals(def.ParamKey, "adjYaw", StringComparison.Ordinal) ||
                                   newDefs.Any(d =>
                string.Equals(d.Role, def.Role, StringComparison.Ordinal) &&
                string.Equals(d.ParamKey, def.ParamKey, StringComparison.Ordinal) &&
                d.Kind == def.Kind &&
                string.Equals(d.Unit, def.Unit, StringComparison.Ordinal));
            if (!stillApplicable && part.Params.Remove(def.ParamKey)) removed++;
        }
        return removed;
    }

    /// <summary>这个零件上有没有任何螺丝被拧过（非出厂值）。</summary>
    public static bool IsModified(Part part)
    {
        foreach (var def in For(part))
            if (Math.Abs(Value(part, def) - def.Default) > 1e-9) return true;
        return false;
    }

    /// <summary>
    /// 五轴调整架（K5X1 / KC5X1）可动座的<strong>模型空间</strong>偏移（mm）：<c>(x, y, z)</c>，
    /// x 沿模型 X、y 沿模型 Y（都垂直于光轴），z 沿模型 Z（光轴）。
    /// 读三个角色的当前值：<c>"x"</c> / <c>"y"</c> / <c>"z"</c>（参数键 <see cref="FiveAxisXParamKey"/> /
    /// <see cref="FiveAxisYParamKey"/> / <see cref="FiveAxisZParamKey"/>）。
    /// <para>
    /// 这是<strong>唯一</strong>的偏移口径：<see cref="AssemblyResolver"/> 用它算光学件的世界位置
    /// （世界位移 = 该向量用镜架的 <see cref="ElementBasis"/> 变换：<c>U·x + V·y + W·z</c>），
    /// 几何层用它把可动座网格先在模型空间平移再烘焙。不是五轴架（没有 x/y/z 角色）时返回 <see cref="Vector3.Zero"/>。
    /// </para>
    /// </summary>
    public static Vector3 FiveAxisOffset(Part part)
    {
        ArgumentNullException.ThrowIfNull(part);
        double x = TryGet(part, "x", out var dx) ? Value(part, dx) : 0d;
        double y = TryGet(part, "y", out var dy) ? Value(part, dy) : 0d;
        double z = TryGet(part, "z", out var dz) ? Value(part, dz) : 0d;
        return new Vector3((float)x, (float)y, (float)z);
    }
}
