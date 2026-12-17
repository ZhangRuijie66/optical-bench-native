using System.Numerics;
using OpticalBench.Core.Catalog;
using OpticalBench.Core.Model;

namespace OpticalBench.Core.Assembly;

/// <summary>
/// 高度装配快照：底座（BE1 / 位移台）→ 接杆支架（PH 支架）→ 接杆（在支架内滑动）→ 头部安装件。
/// 字段与网站 <c>app.js</c> 的 <c>el._stack</c>（app.js:807-810）一一对应。
/// </summary>
/// <param name="PostKey">接杆模型 key（不带 /M，如 <c>TR100</c>）</param>
/// <param name="PostHeight">接杆官方模型总长 L（含顶端螺柱，mm）；E = L − 1 为有效支撑高度</param>
/// <param name="HolderKey">接杆支架字典键（带 /M，如 <c>PH100/M</c>）</param>
/// <param name="HolderHeight">支架高度 H（mm）</param>
/// <param name="ZBase">支架底面高度（台面以上，含 BE1 或位移台，mm）</param>
/// <param name="SlideMin">接杆在支架内的最小插入深度（mm）</param>
/// <param name="SlideMax">接杆在支架内的最大插入深度（mm）</param>
/// <param name="Slide">当前插入深度（mm）</param>
/// <param name="ElementZ">元件光轴高度（= el.Pos.Z，mm）</param>
public sealed record PostStack(
    string PostKey, double PostHeight,
    string HolderKey, double HolderHeight,
    double ZBase,
    double SlideMin, double SlideMax, double Slide,
    double ElementZ);

/// <summary>
/// 物理高度装配（app.js:720-857 的移植）。接杆定长、在 PH 支架内滑动调高度：
/// <c>pos.z</c> = zBase + slide + E − bottom，其中 E = 接杆总长 L − 1、bottom = 头部最低点相对元件中心的偏移（负值）。
/// 状态字段（<c>postSlide</c> 等）存在 <see cref="OpticalElement.Params"/> 里，可存档。
/// </summary>
public static class HeightAssembly
{
    /// <summary>元件头部最低点与支架顶面的最小间隙（mm），app.js:721。</summary>
    public const double HolderTopClear = 2d;

    /// <summary>台面高度钳制范围（mm），app.js:17 的 TABLE.z0 / TABLE.z1。</summary>
    public const double TableZ0 = 0d;
    public const double TableZ1 = 500d;

    /// <summary>
    /// 计算装配堆栈（app.js:799-812 的 computeStack）：按 <c>postSlide</c>（缺省时由当前 pos.z 反推）
    /// 同步元件高度、回写 <c>postSlide</c> 与 <see cref="OpticalElement.Pos"/> 的 Z 分量。
    /// mount == "none" 时返回 null（不装配），不改动元件。
    /// </summary>
    public static PostStack? ComputeStack(OpticalElement el)
    {
        ArgumentNullException.ThrowIfNull(el);
        if (PartCatalog.MountOf(el) == "none") return null;

        var lim = StackLimits(el);
        double slide;
        if (el.Params.Contains("postSlide") && double.IsFinite(el.GetDouble("postSlide")))
            slide = el.GetDouble("postSlide");
        else
            slide = el.Pos.Z + lim.Bottom - lim.ZBase - lim.E;
        slide = Clamp(slide, lim.SlideMin, lim.SlideMax);
        el.Params.Set("postSlide", slide);

        double elementZ = HeightFromSlide(lim, slide);
        el.Pos = new Vector3(el.Pos.X, el.Pos.Y, (float)elementZ);

        return new PostStack(
            lim.PostKey, lim.L, lim.HolderKey, lim.HolderHeight, lim.ZBase,
            lim.SlideMin, lim.SlideMax, slide, elementZ);
    }

    /// <summary>
    /// 指定目标高度（app.js:815-823 的 setElementHeight）：改接杆插入深度实现；超出可调范围时钳制。
    /// 返回实际生效的元件高度（= el.Pos.Z）。
    /// </summary>
    public static double SetElementHeight(OpticalElement el, double targetZ)
    {
        ArgumentNullException.ThrowIfNull(el);
        if (PartCatalog.MountOf(el) == "none")
        {
            el.Pos = new Vector3(el.Pos.X, el.Pos.Y, (float)Clamp(targetZ, TableZ0, TableZ1));
            return el.Pos.Z;
        }

        var lim = StackLimits(el);
        var slide = Clamp(targetZ + lim.Bottom - lim.ZBase - lim.E, lim.SlideMin, lim.SlideMax);
        el.Params.Set("postSlide", slide);
        el.Pos = new Vector3(el.Pos.X, el.Pos.Y, (float)HeightFromSlide(lim, slide));
        ComputeStack(el);
        return el.Pos.Z;
    }

    /// <summary>
    /// PageUp/PageDown 步进（app.js:1414-1427）：改接杆插入深度 slide，钳制在 [slideMin, slideMax]。
    /// <paramref name="delta"/> 为步进量（mm，细调传 0.1）。返回新的元件高度（= el.Pos.Z）。
    /// mount == "none"（无堆栈）时退化为直接改 pos.z 并钳制到台面范围。
    /// </summary>
    public static double StepHeight(OpticalElement el, double delta)
    {
        ArgumentNullException.ThrowIfNull(el);
        if (PartCatalog.MountOf(el) == "none")
        {
            el.Pos = new Vector3(el.Pos.X, el.Pos.Y,
                (float)Clamp(Round2(el.Pos.Z + delta), TableZ0, TableZ1));
            return el.Pos.Z;
        }

        var lim = StackLimits(el);
        var cur = el.Params.Contains("postSlide")
            ? el.GetDouble("postSlide")
            : el.Pos.Z + lim.Bottom - lim.ZBase - lim.E;
        if (!double.IsFinite(cur)) cur = lim.SlideMin;
        var ns = Clamp(Round2(cur + delta), lim.SlideMin, lim.SlideMax);
        el.Params.Set("postSlide", ns);
        el.Pos = new Vector3(el.Pos.X, el.Pos.Y, (float)(lim.ZBase + ns + lim.E - lim.Bottom));
        return el.Pos.Z;
    }

    /// <summary>
    /// 换接杆 / 换支架 / 换底座 / 改元件尺寸后重算（app.js:826-834 的 resyncHeight）：
    /// 保持插入深度 postSlide 不变，按新几何重算元件高度并钳制。
    /// </summary>
    public static void ResyncHeight(OpticalElement el)
    {
        ArgumentNullException.ThrowIfNull(el);
        if (PartCatalog.MountOf(el) == "none") return;
        if (!el.Params.Contains("postSlide"))
        {
            ComputeStack(el);
            return;
        }

        var lim = StackLimits(el);
        var slide = Clamp(el.GetDouble("postSlide"), lim.SlideMin, lim.SlideMax);
        el.Params.Set("postSlide", slide);
        el.Pos = new Vector3(el.Pos.X, el.Pos.Y, (float)HeightFromSlide(lim, slide));
        ComputeStack(el);
    }

    /// <summary>
    /// 元件物理可调高度范围（mm，app.js:837-841 的 elementHeightRange）；mount == "none" 返回 null。
    /// </summary>
    public static (double Min, double Max)? HeightRange(OpticalElement el)
    {
        ArgumentNullException.ThrowIfNull(el);
        if (PartCatalog.MountOf(el) == "none") return null;
        var lim = StackLimits(el);
        return (HeightFromSlide(lim, lim.SlideMin), HeightFromSlide(lim, lim.SlideMax));
    }

    /// <summary>
    /// 预设 / 旧存档：所有元件对齐共同光轴（app.js:844-857 的 alignHeights，resetSlides = true）。
    /// 取 requestedZ 与所有元件可调范围下界的最大者；若超出某元件范围则退到范围上界。
    /// 逐个调用 <see cref="SetElementHeight"/> 使共同光轴高度到位。返回最终光轴高度。
    /// </summary>
    public static double AlignAxis(Scene scene, double requestedZ)
    {
        ArgumentNullException.ThrowIfNull(scene);

        double lo = requestedZ, hi = double.PositiveInfinity;
        foreach (var el in scene.Elements)
        {
            var r = HeightRange(el);
            if (r is null) continue;
            lo = Math.Max(lo, r.Value.Min);
            hi = Math.Min(hi, r.Value.Max);
        }

        var target = lo <= hi ? lo : (double.IsFinite(hi) ? hi : requestedZ);
        foreach (var el in scene.Elements) SetElementHeight(el, target);
        return target;
    }

    // ---- 内部：stackLimits 的各个分量 ----

    /// <summary>stackLimits 的中间结果（app.js:782-791）。</summary>
    private readonly record struct Limits(
        double ZBase, string HolderKey, double HolderHeight, string PostKey, double L, double E,
        double Bottom, double SlideMin, double SlideMax);

    private static Limits StackLimits(OpticalElement el)
    {
        var zBase = StackBaseZ(el);
        var holderKey = PartCatalog.HolderKeyFor(el);
        var H = PartCatalog.PostHolders[holderKey].Height;
        var (postKey, L, E) = PostModelInfo(el);
        var bottom = MountBottomOffset(el);
        var slideMin = Math.Max(0d, H + HolderTopClear - E);
        var slideMax = Math.Max(slideMin, H - PartCatalog.PostMinEngage);
        return new Limits(zBase, holderKey, H, postKey, L, E, bottom, slideMin, slideMax);
    }

    private static double HeightFromSlide(Limits lim, double slide) =>
        lim.ZBase + slide + lim.E - lim.Bottom;

    /// <summary>底座顶面（接杆支架的放置面）高度，app.js:766-771。</summary>
    internal static double StackBaseZ(OpticalElement el)
    {
        var st = el.GetString("stage", "none");
        if (st == "xy2") return OfficialModels.Has("DT12XY") ? OfficialModels.Get("DT12XY")!.Bbox[5] : 16d;
        if (st == "er1") return OfficialModels.Has("RP005") ? OfficialModels.Get("RP005")!.Bbox[5] : 24d;
        return OfficialModels.Has("BE1") ? PartCatalog.Be1H : 8d;
    }

    /// <summary>
    /// 接杆官方模型：总长 L（含顶端螺柱），E = L − 1（接杆底端 → 头部最低点的有效支撑高度），app.js:774-779。
    /// </summary>
    private static (string Key, double L, double E) PostModelInfo(OpticalElement el)
    {
        var wire = el.GetString("post", PartCatalog.DefaultPost);
        if (string.IsNullOrEmpty(wire)) wire = PartCatalog.DefaultPost;
        var key = wire.EndsWith("/M", StringComparison.Ordinal) ? wire[..^2] : wire;
        var info = OfficialModels.Get(key);
        var L = info is not null
            ? info.Bbox[5] - info.Bbox[2]
            : (PartCatalog.Posts.TryGetValue(wire, out var h) ? h : 100d) + 4.95;
        return (key, L, L - 1d);
    }

    /// <summary>
    /// 头部最低点相对元件中心的局部 −Y 偏移（负值），app.js:728-763 的 mountBottomOffset。
    /// 与 buildMountMesh 各分支的 bottom 口径一致。（公开给几何层复用：头部最低点 = ElementZ + MountBottomOffset。）
    /// </summary>
    public static double MountBottomOffset(OpticalElement el)
    {
        var mount = PartCatalog.MountOf(el);
        if (mount == "none") return 0d;

        var dOpt = PartCatalog.OpticDiameter(el);
        var r = dOpt / 2d;
        double? MinY(string key) => OfficialModels.Has(key) ? OfficialModels.Get(key)!.Bbox[1] : null;

        switch (mount)
        {
            case "sm1":
            {
                var t = PartCatalog.TubeFor(el);
                if (t is null) return -(r + 14d);
                if (!OfficialModels.Has(t.Value.Key)) return -(t.Value.BodyOd / 2d + 12d);
                var ringKey = t.Value.Series == "SM2" ? "SM2RC" : "SM1RC";
                var rb = MinY(ringKey);
                return rb ?? -(t.Value.BodyOd / 2d + 10d);
            }
            case "cage30":
            {
                var isCube = (el.Type == ElementType.BeamSplitter || el.Type == ElementType.Dichroic)
                             && string.Equals(el.GetString("shape", "plate"), "cube", StringComparison.Ordinal);
                if (el.Type == ElementType.Prism || isCube)
                    return (OfficialModels.Has("C4W") ? MinY("C4W")!.Value : -32d) - 12d;
                if (el.Type == ElementType.Mirror && OfficialModels.Has("KCB1")) return MinY("KCB1")!.Value;
                var c = PartCatalog.CageFor(el);
                var lb = OfficialModels.Has(c.Key) ? MinY(c.Key)!.Value : -(c.Size / 2d + 4d);
                return lb - 12d;
            }
            case "kb1":
            {
                var key = dOpt > 27 ? "KM200" : "KM100";
                return OfficialModels.Has(key) ? MinY(key)!.Value : -(r + 26d);
            }
            default:
            {
                if (el.Type == ElementType.Prism) return -((el.GetDouble("height", 50d) / 2d) + 5d);
                if (el.Type is ElementType.Screen or ElementType.Fluorophore or ElementType.Dump or ElementType.Grating)
                    return -((el.GetDouble("height", 80d) / 2d) + 8d);
                if (Scene.IsSource(el.Type)) return -(r + 14d);
                var key = dOpt > 27 ? "LMR2" : "LMR1";
                return OfficialModels.Has(key) ? MinY(key)!.Value : -(r + 14d);
            }
        }
    }

    // ---- 数值辅助 ----
    private static double Clamp(double v, double lo, double hi) => Math.Max(lo, Math.Min(hi, v));

    /// <summary>JS Math.round(v*100)/100（正数向 +∞ 舍入，非 banker's rounding）。</summary>
    private static double Round2(double v) => Math.Floor(v * 100d + 0.5d) / 100d;
}
