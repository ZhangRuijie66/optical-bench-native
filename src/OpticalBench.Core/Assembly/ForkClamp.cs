using System.Numerics;
using System.Runtime.CompilerServices;
using OpticalBench.Core.Model;
using OpticalBench.Core.Render;

namespace OpticalBench.Core.Assembly;

/// <summary>
/// 叉式压块 / 松不脱螺丝的即时状态：<paramref name="AngleDeg"/> 压块转角（度，绕支架轴线）、
/// <paramref name="ScrewR"/> 螺丝轴心到支架轴线的半径（mm，沿压块腰形槽滑动）、
/// <paramref name="Fixed"/> 压块是否已固定（螺丝在孔里）；false 表示螺丝已卸下（压块松开）。
/// </summary>
public sealed record ForkState(double AngleDeg, double ScrewR, bool Fixed);

/// <summary>压块/螺丝动画阶段。</summary>
public enum ForkAnimKind
{
    /// <summary>无动画。</summary>
    None = 0,
    /// <summary>卸下螺丝：旋转上升淡出。</summary>
    Remove = 1,
    /// <summary>固定：压块转到最近孔位角度 + 螺丝沿槽滑到位并拧入。</summary>
    Fix = 2,
}

/// <summary>
/// 压块/螺丝动画的一帧（进程内中间量，不存档）。
/// 字段对应网站 app.js:558-584 的 <c>el._forkAnim.cur*</c>。
/// </summary>
/// <param name="Kind">动画种类</param>
/// <param name="T">已推进的毫秒数</param>
/// <param name="DurationMs">总时长（remove 950，fix 1250）</param>
/// <param name="AngleDeg">压块当前转角（度）</param>
/// <param name="ScrewR">螺丝当前半径（mm）</param>
/// <param name="Lift">螺丝抬升量（mm，0 = 在槽里）</param>
/// <param name="Spin">螺丝自转角（度）</param>
/// <param name="Opacity">螺丝不透明度（0..1，淡出用）</param>
/// <param name="Visible">螺丝是否可见</param>
public readonly record struct ForkAnimState(
    ForkAnimKind Kind, double T, double DurationMs,
    double AngleDeg, double ScrewR, double Lift, double Spin,
    double Opacity, bool Visible);

/// <summary>
/// 叉式压块与松不脱螺丝的真实装配 + 交互动画（app.js:458-644 的移植）。
/// <para>
/// 状态字段（可存档，存在 <see cref="OpticalElement.Params"/> 里）：
/// <c>forkAngle</c>（默认 45）、<c>screwR</c>（默认 41.72）、<c>forkFixed</c>（默认 true）。
/// 螺丝是否已卸下用 <c>forkFixed == false</c> 表示（网站里 screwOut 与 forkFixed 始终互斥成对，见 609/633 行）。
/// 动画中间量存放在进程内字典，不存档。
/// </para>
/// </summary>
public static class ForkClamp
{
    /// <summary>官方模型里螺丝的原始位置（螺丝轴心到支架轴线的半径，mm），app.js:461。</summary>
    public const double ScrewR0 = 41.72;

    /// <summary>压块腰形槽允许的螺丝轴心半径范围（mm），app.js:460。</summary>
    public static (double Min, double Max) SlotRange => (27.6, 57.5);

    /// <summary>
    /// 台面孔阵（mm）。格点与渲染器画孔用的完全是同一套：孔心 = −台面尺寸/2 + 孔距/2 + k·孔距，
    /// 也就是四边各留半个孔距（1200×800 的板子上孔在 ±12.5 + 25n）。
    /// <para>
    /// 旧实现沿用网站的 TABLE_HOLES（−575…575 步长 25，整数倍 25），与渲染器画的孔差半个孔距，
    /// 螺丝会落在两个孔之间——这里改成从 <see cref="TableSpec.Default"/> 推导，保证「拧上」后螺丝正对孔。
    /// </para>
    /// </summary>
    public static double HolePitch => TableSpec.Default.HolePitch;

    /// <summary>第一个孔（最左 / 最下）的中心坐标。</summary>
    public static double HoleOriginX => -TableSpec.Default.SizeX * 0.5 + HolePitch * 0.5;
    public static double HoleOriginY => -TableSpec.Default.SizeY * 0.5 + HolePitch * 0.5;

    /// <summary>两个方向上的孔数（与着色器 floor(尺寸 / 孔距) 一致）。</summary>
    public static int HoleCountX => Math.Max(1, (int)Math.Floor(TableSpec.Default.SizeX / HolePitch + 1e-4));
    public static int HoleCountY => Math.Max(1, (int)Math.Floor(TableSpec.Default.SizeY / HolePitch + 1e-4));

    /// <summary>
    /// 任意一块台面（<see cref="TableSpec"/>）的孔阵：第一个孔心（最左/最下）、两方向孔数、孔距。
    /// 换台面尺寸时可打孔位跟着变 —— 这就是「平台底板大小可变」时对孔的依据。
    /// </summary>
    public static (double OriginX, double OriginY, int CountX, int CountY, double Pitch) HoleLattice(TableSpec table)
    {
        double p = table.HolePitch;
        return (-table.SizeX * 0.5 + p * 0.5,
            -table.SizeY * 0.5 + p * 0.5,
            Math.Max(1, (int)Math.Floor(table.SizeX / p + 1e-4)),
            Math.Max(1, (int)Math.Floor(table.SizeY / p + 1e-4)),
            p);
    }

    /// <summary>卸下动画时长（ms），app.js:559。</summary>
    public const double RemoveDurationMs = 950;
    /// <summary>固定动画时长（ms），app.js:580。</summary>
    public const double FixDurationMs = 1250;

    /// <summary>默认压块转角（度），app.js:467。</summary>
    public const double DefaultForkAngle = 45;
    /// <summary>默认螺丝半径（mm），app.js:468。</summary>
    public const double DefaultScrewR = ScrewR0;

    // ---- 状态读写 ----

    /// <summary>读元件当前压块状态（缺省按 ensureForkState 的默认值，不写回）。</summary>
    public static ForkState ReadState(OpticalElement el)
    {
        ArgumentNullException.ThrowIfNull(el);
        return new ForkState(
            el.GetDouble("forkAngle", DefaultForkAngle),
            el.GetDouble("screwR", DefaultScrewR),
            el.GetBool("forkFixed", true));
    }

    /// <summary>把缺省状态字段补齐到 Params（对应 app.js:464-469 的 ensureForkState）。</summary>
    private static void EnsureForkState(OpticalElement el)
    {
        if (!el.Params.Contains("forkFixed")) el.Params.Set("forkFixed", true);
        if (!el.Params.Contains("forkAngle") || !double.IsFinite(el.GetDouble("forkAngle")))
            el.Params.Set("forkAngle", DefaultForkAngle);
        if (!el.Params.Contains("screwR") || !double.IsFinite(el.GetDouble("screwR")))
            el.Params.Set("screwR", DefaultScrewR);
    }

    /// <summary>螺丝是否已卸下（网站 <c>el.screwOut</c>）：与 forkFixed 互为反面（609/633 行成对赋值）。</summary>
    private static bool IsScrewOut(OpticalElement el) => !el.GetBool("forkFixed", true);

    // ---- 最近孔位搜索 ----

    /// <summary>角度差（度，0..180），app.js:471-473 的 angDiffDeg。</summary>
    private static double AngDiffDeg(double a, double b)
    {
        var d = JsMod(a - b + 540, 360);        // JS %：结果同号于被除数
        return Math.Abs(d - 180);              // ((-180,180)) → 绝对值
    }

    /// <summary>JS 的 %（结果同号于被除数）。</summary>
    private static double JsMod(double v, double m) => v - Math.Truncate(v / m) * m;

    /// <summary>JS Math.round（.5 向 +∞ 舍入；C# Math.Round 默认 banker's rounding，故用 floor(x+0.5)）。</summary>
    private static double JsRound(double v) => Math.Floor(v + 0.5);

    /// <summary>JS: ((v % 360) + 360) % 360。</summary>
    private static double Mod360(double v) => JsMod(JsMod(v, 360) + 360, 360);

    /// <summary>
    /// 台面 25 mm 孔阵中最近可打孔位（app.js:476-498 的 nearestTableHole）：
    /// 只考虑距支架轴线半径落在槽口可滑范围 [27.6, 57.5] 内的孔；以「角度差最小优先、离当前半径差距次之」打分
    /// （score = dAng×1000 + |r − curR|）。极端边缘没有候选时放宽到 [15, 75]（随后把 r 钳到槽内）。
    /// 返回 <see cref="ForkState"/>（<see cref="ForkState.Fixed"/> = true；角度归一到 [0,360)）；无孔位返回 null。
    /// </summary>
    /// <param name="axisCenter">支架轴线位置（只取 X/Y）</param>
    /// <param name="currentAngleDeg">当前压块转角（度）</param>
    public static ForkState? NearestHole(Vector3 axisCenter, double currentAngleDeg) =>
        NearestHoleCore(axisCenter.X, axisCenter.Y, currentAngleDeg, ScrewR0, strict: false, TableSpec.Default);

    /// <summary>带上当前螺丝半径的最近孔位（半径作为次优排序项）。</summary>
    public static ForkState? NearestHole(Vector3 axisCenter, double currentAngleDeg, double currentScrewR, TableSpec? table = null) =>
        NearestHoleCore(axisCenter.X, axisCenter.Y, currentAngleDeg, currentScrewR, strict: false, table ?? TableSpec.Default);

    /// <summary>
    /// 只在压块槽口可滑范围内找孔，够不到任何孔时返回 null（不做放宽兜底）。
    /// 零件层的「拧上」用它：找不到孔就不拧，避免把螺丝停在两个孔之间；
    /// 返回的半径就是孔到轴线的真实距离，螺丝会正落在孔上。
    /// </summary>
    public static ForkState? NearestHoleInSlot(Vector3 axisCenter, double currentAngleDeg, double currentScrewR, TableSpec? table = null) =>
        NearestHoleCore(axisCenter.X, axisCenter.Y, currentAngleDeg, currentScrewR, strict: true, table ?? TableSpec.Default);

    /// <summary>候选孔位（内部用）。</summary>
    private readonly record struct HoleHit(double X, double Y, double R, double Ang);

    /// <summary>同 <see cref="NearestHole(Vector3, double)"/>，但带上当前螺丝半径做次优排序（网站原签名，4 参）。</summary>
    private static ForkState? NearestHoleCore(double bx, double by, double curAngleDeg, double curR, bool strict, TableSpec table)
    {
        var (rMin, rMax) = SlotRange;
        var (ox, oy, nx, ny, p) = HoleLattice(table);
        double kc = JsRound((bx - ox) / p);
        double mc = JsRound((by - oy) / p);

        HoleHit? Scan(double lo, double hi)
        {
            HoleHit? best = null;
            double bestScore = double.PositiveInfinity;
            for (double k = kc - 3; k <= kc + 3; k++)
            {
                int ki = (int)k;
                if (ki < 0 || ki >= nx) continue;
                double ix = ox + ki * p;
                for (double m = mc - 3; m <= mc + 3; m++)
                {
                    int mi = (int)m;
                    if (mi < 0 || mi >= ny) continue;
                    double iy = oy + mi * p;
                    double dx = ix - bx, dy = iy - by;
                    double r = Math.Sqrt(dx * dx + dy * dy);
                    if (r < lo || r > hi) continue;
                    double ang = Math.Atan2(dy, dx) * 180 / Math.PI;
                    double dAng = AngDiffDeg(ang, curAngleDeg);
                    double score = dAng * 1000 + Math.Abs(r - curR);
                    if (score < bestScore)
                    {
                        bestScore = score;
                        best = new HoleHit(ix, iy, r, ang);
                    }
                }
            }
            return best;
        }

        var hit = strict
            ? Scan(rMin, rMax)                       // 严格：半径不钳制，螺丝正落孔上
            : Scan(rMin - 0.05, rMax + 0.05) ?? Scan(15, 75);
        if (hit is null) return null;
        var h = hit.Value;
        var rClamped = strict ? h.R : Math.Max(rMin, Math.Min(rMax, h.R));
        return new ForkState(Mod360(h.Ang), rClamped, true);
    }

    // ---- 支架轴线中心 ----

    /// <summary>
    /// 支架轴线（= 压块/螺丝绕其旋转的竖直轴）的 X/Y 中心：网站 forkBaseCenterXY（app.js:500-504）
    /// = el.pos + basis.W × lugZ。lugZ 为凸耳沿局部 Z 的偏移（app.js:958-1157 的 buildMountMesh）：
    /// 大多数安装方式为 0；屏幕类为 back×2.5；光源 addCollar 的 zc（point −22，其余 −44）。
    /// <para>网站里 back 由光线命中统计决定（±1），本方法取默认 back = +1（几何层若知 back 可自行算 axisCenter 调重载）。</para>
    /// </summary>
    public static Vector3 AxisCenter(OpticalElement el) => AxisCenter(el, 1);

    /// <summary>带 back（背光侧符号 ±1）的支架轴线中心。</summary>
    public static Vector3 AxisCenter(OpticalElement el, int back)
    {
        ArgumentNullException.ThrowIfNull(el);
        var w = ElementBasis.Of(el).W;
        double lugZ = 0;
        var mount = Catalog.PartCatalog.MountOf(el);

        if (mount == "kb1")
        {
            // 官方 KM100/KM200 存在时 lugZ = 0（网站 1086 行）；缺模型回退时 back*4
            var key = Catalog.PartCatalog.OpticDiameter(el) > 27 ? "KM200" : "KM100";
            lugZ = Catalog.OfficialModels.Has(key) ? 0 : back * 4;
        }
        else if (mount == "cage30")
        {
            lugZ = 0;
        }
        else if (mount == "sm1")
        {
            lugZ = 0;
        }
        else // post / housing / 未识别
        {
            if (el.Type == ElementType.Prism) lugZ = 0;
            else if (el.Type is ElementType.Screen or ElementType.Fluorophore or ElementType.Dump or ElementType.Grating)
                lugZ = back * 2.5;
            else if (Scene.IsSource(el.Type))
                lugZ = -((el.Type == ElementType.Point ? 36d : 80d) / 2d + 4d);
            else lugZ = 0;   // LMR1/LMR2 官方件 lugZ=0
        }

        return new Vector3(
            el.Pos.X + w.X * (float)lugZ,
            el.Pos.Y + w.Y * (float)lugZ,
            el.Pos.Z);
    }

    // ---- 交互入口 ----

    /// <summary>
    /// 已固定时随 XY 移动重新对齐最近孔位（app.js:533-550 的 syncForkToBase）：
    /// 只有 forkFixed 且螺丝在、无动画时才对齐；角度差 / 半径差 &gt; 0.02 才写回。
    /// </summary>
    public static void Realign(OpticalElement el)
    {
        ArgumentNullException.ThrowIfNull(el);
        EnsureForkState(el);
        if (!el.GetBool("forkFixed", true) || IsScrewOut(el)) return;
        if (GetAnim(el) is not null) return;
        RealignCore(el, AxisCenter(el));
    }

    /// <summary>同 <see cref="Realign(OpticalElement)"/>，用调用方给的支架轴线中心（几何层知道 back 时用）。</summary>
    public static void Realign(OpticalElement el, Vector3 axisCenter)
    {
        ArgumentNullException.ThrowIfNull(el);
        EnsureForkState(el);
        if (!el.GetBool("forkFixed", true) || IsScrewOut(el)) return;
        if (GetAnim(el) is not null) return;
        RealignCore(el, axisCenter);
    }

    private static void RealignCore(OpticalElement el, Vector3 axisCenter)
    {
        var hole = NearestHoleCore(axisCenter.X, axisCenter.Y,
            el.GetDouble("forkAngle", DefaultForkAngle), el.GetDouble("screwR", DefaultScrewR),
            strict: false, TableSpec.Default);
        if (hole is null) return;
        var ang = Mod360(hole.AngleDeg);
        var (rMin, rMax) = SlotRange;
        var r = Math.Max(rMin, Math.Min(rMax, hole.ScrewR));
        if (AngDiffDeg(ang, el.GetDouble("forkAngle", DefaultForkAngle)) > 0.02 ||
            Math.Abs(r - el.GetDouble("screwR", DefaultScrewR)) > 0.02)
        {
            el.Params.Set("forkAngle", ang);
            el.Params.Set("screwR", r);
        }
    }

    /// <summary>
    /// 点击螺丝：旋转上升淡出（卸下），app.js:553-564 的 startRemoveScrew。
    /// 已在动画中或螺丝已卸下时不做任何事。
    /// </summary>
    public static void BeginUnload(OpticalElement el)
    {
        ArgumentNullException.ThrowIfNull(el);
        EnsureForkState(el);
        if (GetAnim(el) is not null || IsScrewOut(el)) return;

        SetAnim(el, new ForkAnim
        {
            Kind = ForkAnimKind.Remove,
            T = 0,
            DurationMs = RemoveDurationMs,
            CurAngle = el.GetDouble("forkAngle", DefaultForkAngle),
            CurR = el.GetDouble("screwR", DefaultScrewR),
            CurLift = 0, CurSpin = 0, CurOpacity = 1, CurVisible = true,
        });
    }

    /// <summary>
    /// 点击「固定」：压块转到最近能打进螺丝的孔位角度（螺丝沿槽滑到孔正上方），随后螺丝旋转下降打进孔里，
    /// app.js:567-587 的 startFixFork。已在动画中时不做任何事。
    /// </summary>
    public static void BeginFix(OpticalElement el) => BeginFix(el, AxisCenter(el));

    /// <summary>带 back 的 BeginFix（轴线中心随 back 变化时用）。</summary>
    public static void BeginFix(OpticalElement el, int back) => BeginFix(el, AxisCenter(el, back));

    /// <summary>带显式支架轴线中心的 BeginFix。</summary>
    public static void BeginFix(OpticalElement el, Vector3 axisCenter)
    {
        ArgumentNullException.ThrowIfNull(el);
        EnsureForkState(el);
        if (GetAnim(el) is not null) return;

        var curAngle = el.GetDouble("forkAngle", DefaultForkAngle);
        var curR = el.GetDouble("screwR", DefaultScrewR);
        var hole = NearestHoleCore(axisCenter.X, axisCenter.Y, curAngle, curR, strict: false, TableSpec.Default);
        if (hole is null) return;

        var (rMin, rMax) = SlotRange;
        var targetAng = hole.AngleDeg;                  // 角度差最小的孔（未归一）
        var targetR = Math.Max(rMin, Math.Min(rMax, hole.ScrewR));
        var delta = JsMod(targetAng - curAngle + 540, 360) - 180;   // 最短旋转

        SetAnim(el, new ForkAnim
        {
            Kind = ForkAnimKind.Fix,
            T = 0,
            DurationMs = FixDurationMs,
            A0 = curAngle,
            A1 = curAngle + delta,
            R0 = curR,
            R1 = targetR,
            ScrewWasThere = !IsScrewOut(el),
            CurAngle = curAngle,
            CurR = curR,
            CurLift = 0, CurSpin = 0, CurOpacity = 1,
            CurVisible = !IsScrewOut(el),
        });
    }

    /// <summary>
    /// 每帧推进压块 / 螺丝动画（dt 秒），app.js:590-644 的 stepForkAnims 的单元件版。
    /// 返回是否仍在动画中（本帧完成后 anim 结束则返回 false）。
    /// </summary>
    public static bool Advance(OpticalElement el, double dtSeconds)
    {
        ArgumentNullException.ThrowIfNull(el);
        var a = GetAnim(el);
        if (a is null) return false;

        double ease(double x) => x < 0.5 ? 2 * x * x : 1 - Math.Pow(-2 * x + 2, 2) / 2;

        a.T += dtSeconds * 1000;
        double p = Math.Min(1, a.T / a.DurationMs);

        if (a.Kind == ForkAnimKind.Remove)
        {
            var e = ease(p);
            a.CurAngle = el.GetDouble("forkAngle", DefaultForkAngle);
            a.CurR = el.GetDouble("screwR", DefaultScrewR);
            a.CurLift = 46 * e;                 // 边转边上升
            a.CurSpin = -4 * 360 * e;           // 反转 4 圈拧出
            a.CurOpacity = p < 0.68 ? 1 : Math.Max(0, 1 - (p - 0.68) / 0.32);
            a.CurVisible = true;
            if (p >= 1)
            {
                el.Params.Set("forkFixed", false);   // == screwOut = true
                RemoveAnim(el);
                return false;
            }
        }
        else if (a.Kind == ForkAnimKind.Fix)
        {
            var pA = Math.Max(0, Math.Min(1, p / 0.46));
            var pB = Math.Max(0, Math.Min(1, (p - 0.42) / 0.58));
            var eA = ease(pA);
            var eB = ease(pB);
            a.CurAngle = a.A0 + (a.A1 - a.A0) * eA;   // 压块绕支架轴线转到最近孔位角度
            a.CurR = a.R0 + (a.R1 - a.R0) * eA;       // 螺丝沿槽滑到孔正上方
            if (a.ScrewWasThere)
            {
                a.CurVisible = true; a.CurLift = 0; a.CurOpacity = 1;
                a.CurSpin = 720 * eB;                  // 最后旋转拧紧
            }
            else
            {
                a.CurVisible = p >= 0.42;
                a.CurOpacity = 1;
                a.CurLift = 46 * (1 - eB);             // 从上方 46 mm 旋转下降
                a.CurSpin = 1080 * eB;                 // 拧入 3 圈
            }
            if (p >= 1)
            {
                el.Params.Set("forkAngle", Mod360(a.A1));
                el.Params.Set("screwR", a.R1);
                el.Params.Set("forkFixed", true);
                RemoveAnim(el);
                return false;
            }
        }

        return true;
    }

    // ---- 动画字典（进程内，不存档） ----

    /// <summary>单元素动画中间量（可变小对象，保存在进程内字典）。</summary>
    private sealed class ForkAnim
    {
        public ForkAnimKind Kind;
        public double T;
        public double DurationMs;
        public double A0, A1, R0, R1;
        public bool ScrewWasThere;
        public double CurAngle, CurR, CurLift, CurSpin, CurOpacity = 1;
        public bool CurVisible = true;
    }

    private static readonly ConditionalWeakTable<OpticalElement, ForkAnim> Anims = new();
    private static readonly object AnimGate = new();

    private static ForkAnim? GetAnim(OpticalElement el)
    {
        lock (AnimGate) return Anims.TryGetValue(el, out var a) ? a : null;
    }

    private static void SetAnim(OpticalElement el, ForkAnim a)
    {
        lock (AnimGate)
        {
            Anims.Remove(el);
            Anims.Add(el, a);
        }
    }

    private static void RemoveAnim(OpticalElement el)
    {
        lock (AnimGate) Anims.Remove(el);
    }

    /// <summary>当前是否有动画在进行中。</summary>
    public static bool IsAnimating(OpticalElement el) => GetAnim(el) is not null;

    /// <summary>读当前动画帧（无动画时 null）。几何 / 渲染层用它取 curAngle / curR / curLift / curSpin / curOpacity / curVisible。</summary>
    public static ForkAnimState? TryGetAnim(OpticalElement el)
    {
        ArgumentNullException.ThrowIfNull(el);
        var a = GetAnim(el);
        if (a is null) return null;
        return new ForkAnimState(a.Kind, a.T, a.DurationMs, a.CurAngle, a.CurR, a.CurLift, a.CurSpin, a.CurOpacity, a.CurVisible);
    }
}
