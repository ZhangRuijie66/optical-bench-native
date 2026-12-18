using System.Numerics;
using System.Runtime.CompilerServices;
using OpticalBench.Core.Model;
using OpticalBench.Core.Render;

namespace OpticalBench.Core.Assembly;

/// <summary>
/// 零件层的压块 + 螺丝：状态挂在零件上（压块的 <c>angle</c>、螺丝的 <c>screwR</c> 与 <c>fixed</c>），
/// 动画中间量放在进程内字典里（不存档）。
/// <para>
/// 几何与孔位口径完全复用 <see cref="ForkClamp"/>（网站 app.js:458-644 的移植）：
/// 压块绕装配体轴线旋转、螺丝沿腰形槽滑动、拧入 / 拧出各有一段动画。
/// 与旧实现的区别只是状态容器从「元件参数包」换成「压块零件 + 螺丝零件」。
/// </para>
/// </summary>
public static class ClampRig
{
    /// <summary>
    /// 螺丝拧出后悬浮在压块上方的高度（mm）。拧出的螺丝不会消失，而是悬在槽口正上方，
    /// 再点一次就落回去拧入（松不脱螺丝本来就不会从压块上拿掉）。
    /// </summary>
    public const double HoverLift = 46;

    /// <summary>读压块 / 螺丝当前状态（螺丝未装时 <paramref name="screw"/> 传 null）。</summary>
    public static ForkState ReadState(Part clamp, Part? screw)
    {
        ArgumentNullException.ThrowIfNull(clamp);
        double angle = clamp.GetDouble("angle", ForkClamp.DefaultForkAngle);
        if (!double.IsFinite(angle)) angle = ForkClamp.DefaultForkAngle;
        double screwR = screw?.GetDouble("screwR", ForkClamp.DefaultScrewR) ?? ForkClamp.DefaultScrewR;
        if (!double.IsFinite(screwR)) screwR = ForkClamp.DefaultScrewR;
        bool fixedNow = screw?.GetBool("fixed", false) ?? false;
        return new ForkState(angle, screwR, fixedNow);
    }

    /// <summary>把缺省状态补齐到零件参数里。</summary>
    public static void EnsureState(Part clamp, Part? screw)
    {
        ArgumentNullException.ThrowIfNull(clamp);
        if (!clamp.Params.Contains("angle") || !double.IsFinite(clamp.GetDouble("angle")))
            clamp.Params.Set("angle", ForkClamp.DefaultForkAngle);
        if (screw is null) return;
        if (!screw.Params.Contains("screwR") || !double.IsFinite(screw.GetDouble("screwR")))
            screw.Params.Set("screwR", ForkClamp.DefaultScrewR);
        if (!screw.Params.Contains("fixed")) screw.Params.Set("fixed", false);
    }

    /// <summary>已拧紧时随装配体移动重新对齐最近孔位（网站 syncForkToBase）。</summary>
    public static void Realign(Part clamp, Part? screw, Vector3 axisCenter, TableSpec? table = null)
    {
        ArgumentNullException.ThrowIfNull(clamp);
        EnsureState(clamp, screw);
        if (screw is null) return;
        if (!screw.GetBool("fixed", false)) return;
        if (GetAnim(screw) is not null) return;

        var state = ReadState(clamp, screw);
        var hole = ForkClamp.NearestHoleInSlot(axisCenter, state.AngleDeg, state.ScrewR, table);
        if (hole is null) return;
        var (rMin, rMax) = ForkClamp.SlotRange;
        double r = Math.Max(rMin, Math.Min(rMax, hole.ScrewR));
        if (Math.Abs(AngDiffDeg(hole.AngleDeg, state.AngleDeg)) > 0.02 ||
            Math.Abs(r - state.ScrewR) > 0.02)
        {
            clamp.Params.Set("angle", Mod360(hole.AngleDeg));
            screw.Params.Set("screwR", r);
        }
    }

    /// <summary>点螺丝：旋转上升淡出（拧出）。螺丝本来就没拧进去时不做任何事。</summary>
    public static void BeginUnload(Part clamp, Part screw)
    {
        ArgumentNullException.ThrowIfNull(clamp);
        ArgumentNullException.ThrowIfNull(screw);
        EnsureState(clamp, screw);
        if (GetAnim(screw) is not null) return;
        if (!screw.GetBool("fixed", false)) return;

        var state = ReadState(clamp, screw);
        SetAnim(screw, new Anim
        {
            Kind = ForkAnimKind.Remove,
            T = 0,
            DurationMs = ForkClamp.RemoveDurationMs,
            CurAngle = state.AngleDeg,
            CurR = state.ScrewR,
            CurLift = 0,
            CurSpin = 0,
            CurOpacity = 1,
            CurVisible = true,
        });
    }

    /// <summary>点「拧上」：压块转到最近孔位，螺丝沿槽滑到位后旋转拧入。</summary>
    public static void BeginFix(Part clamp, Part screw, Vector3 axisCenter, TableSpec? table = null)
    {
        ArgumentNullException.ThrowIfNull(clamp);
        ArgumentNullException.ThrowIfNull(screw);
        EnsureState(clamp, screw);
        if (GetAnim(screw) is not null) return;

        var state = ReadState(clamp, screw);
        var hole = ForkClamp.NearestHoleInSlot(axisCenter, state.AngleDeg, state.ScrewR, table);
        if (hole is null) return;

        var (rMin, rMax) = ForkClamp.SlotRange;
        double targetAngle = hole.AngleDeg;
        double targetR = Math.Max(rMin, Math.Min(rMax, hole.ScrewR));
        double delta = JsMod(targetAngle - state.AngleDeg + 540, 360) - 180;

        SetAnim(screw, new Anim
        {
            Kind = ForkAnimKind.Fix,
            T = 0,
            DurationMs = ForkClamp.FixDurationMs,
            A0 = state.AngleDeg,
            A1 = state.AngleDeg + delta,
            R0 = state.ScrewR,
            R1 = targetR,
            ScrewWasThere = state.Fixed,
            CurAngle = state.AngleDeg,
            CurR = state.ScrewR,
            CurLift = state.Fixed ? 0 : HoverLift,
            CurSpin = 0,
            CurOpacity = 1,
            CurVisible = true,
        });
    }

    /// <summary>每帧推进动画（dt 秒）；返回是否仍在动画中。</summary>
    public static bool Advance(Part clamp, Part screw, double dtSeconds)
    {
        ArgumentNullException.ThrowIfNull(clamp);
        ArgumentNullException.ThrowIfNull(screw);
        var a = GetAnim(screw);
        if (a is null) return false;

        double ease(double x) => x < 0.5 ? 2 * x * x : 1 - Math.Pow(-2 * x + 2, 2) / 2;

        a.T += dtSeconds * 1000;
        double p = Math.Min(1, a.T / a.DurationMs);

        if (a.Kind == ForkAnimKind.Remove)
        {
            var e = ease(p);
            var state = ReadState(clamp, screw);
            a.CurAngle = state.AngleDeg;
            a.CurR = state.ScrewR;
            a.CurLift = HoverLift * e;      // 边转边升到悬浮高度
            a.CurSpin = -4 * 360 * e;        // 反转 4 圈拧出
            a.CurOpacity = 1;                // 不淡出：螺丝留在压块上方
            a.CurVisible = true;
            if (p >= 1)
            {
                screw.Params.Set("fixed", false);
                RemoveAnim(screw);
                return false;
            }
        }
        else if (a.Kind == ForkAnimKind.Fix)
        {
            var pA = Math.Max(0, Math.Min(1, p / 0.46));
            var pB = Math.Max(0, Math.Min(1, (p - 0.42) / 0.58));
            var eA = ease(pA);
            var eB = ease(pB);
            a.CurAngle = a.A0 + (a.A1 - a.A0) * eA;
            a.CurR = a.R0 + (a.R1 - a.R0) * eA;
            if (a.ScrewWasThere)
            {
                a.CurVisible = true;
                a.CurLift = 0;
                a.CurOpacity = 1;
                a.CurSpin = 720 * eB;
            }
            else
            {
                a.CurVisible = true;
                a.CurOpacity = 1;
                a.CurLift = HoverLift * (1 - eB);   // 从悬浮高度旋转下降
                a.CurSpin = 1080 * eB;
            }
            if (p >= 1)
            {
                clamp.Params.Set("angle", Mod360(a.A1));
                screw.Params.Set("screwR", a.R1);
                screw.Params.Set("fixed", true);
                RemoveAnim(screw);
                return false;
            }
        }

        return true;
    }

    /// <summary>当前是否有动画在进行。</summary>
    public static bool IsAnimating(Part screw)
    {
        ArgumentNullException.ThrowIfNull(screw);
        return GetAnim(screw) is not null;
    }

    /// <summary>读当前动画帧（无动画时 null），几何层用它取角度 / 半径 / 抬升 / 自转 / 不透明度 / 是否可见。</summary>
    public static ForkAnimState? TryGetAnim(Part screw)
    {
        ArgumentNullException.ThrowIfNull(screw);
        var a = GetAnim(screw);
        return a is null
            ? null
            : new ForkAnimState(a.Kind, a.T, a.DurationMs, a.CurAngle, a.CurR, a.CurLift, a.CurSpin, a.CurOpacity, a.CurVisible);
    }

    // ── 数值辅助（与 ForkClamp 同口径） ──────────────────────────────────────

    private static double JsMod(double v, double m) => v - Math.Truncate(v / m) * m;

    private static double Mod360(double v) => JsMod(JsMod(v, 360) + 360, 360);

    private static double AngDiffDeg(double a, double b)
    {
        var d = JsMod(a - b + 540, 360);
        return Math.Abs(d - 180);
    }

    // ── 动画字典（进程内，不存档） ───────────────────────────────────────────

    private sealed class Anim
    {
        public ForkAnimKind Kind;
        public double T;
        public double DurationMs;
        public double A0, A1, R0, R1;
        public bool ScrewWasThere;
        public double CurAngle, CurR, CurLift, CurSpin, CurOpacity = 1;
        public bool CurVisible = true;
    }

    private static readonly ConditionalWeakTable<Part, Anim> Anims = new();
    private static readonly object Gate = new();

    private static Anim? GetAnim(Part screw)
    {
        lock (Gate) return Anims.TryGetValue(screw, out var a) ? a : null;
    }

    private static void SetAnim(Part screw, Anim a)
    {
        lock (Gate)
        {
            Anims.Remove(screw);
            Anims.Add(screw, a);
        }
    }

    private static void RemoveAnim(Part screw)
    {
        lock (Gate) Anims.Remove(screw);
    }
}
