using System.Numerics;
using OpticalBench.Core.Catalog;
using OpticalBench.Core.Model;

namespace OpticalBench.Core.Assembly;

/// <summary>
/// 笼式链：沿同一条光轴串起来的笼板（CP33 / LCP34 ——「含 4 根笼杆」的笼板）共用一套 4 根笼杆：
/// 笼杆从第一块板**穿进去**、再**穿出**最后一块板，两端伸出的长度由 <c>rodExt</c> 参数调（能穿进去穿出来）。
/// <para>
/// 判据：同规格笼（杆距相同，30 mm 与 60 mm 不混）、光轴共线（两板 W 平行且中心横向偏移 ≈ 0）、
/// 绕轴朝向一致（U 同向或反向 —— 方形杆位对称）。
/// </para>
/// </summary>
public static class CageChain
{
    /// <summary>笼杆伸出链条两端板面的长度（mm）的参数名（存在链上笼板的 Params 里）。</summary>
    public const string RodExtParam = "rodExt";
    /// <summary>默认伸出长度（mm）。</summary>
    public const double DefaultRodExt = 12.7;
    /// <summary>横向对轴容差（mm）。</summary>
    public const double LateralTolerance = 0.6;
    private const float AlignDot = 0.9995f;

    /// <summary>笼链里的一块笼板（Along = 沿光轴的坐标，相对查询的那块板）。</summary>
    public sealed record Node(Part Part, ResolvedPart State, double Along, double HalfThick, ElementBasis Basis);

    /// <summary>这块零件是不是笼板（CP33 / LCP34）。</summary>
    public static bool IsCagePlate(Part part, out PartCatalog.CageSpec cage)
    {
        cage = default;
        if (part.Kind != PartKind.Mount) return false;
        if (!MountSpecs.TryGet(part.ModelKey, out var spec) || spec.Style != "cage") return false;
        cage = spec.Key == "LCP34" ? PartCatalog.Cage60 : PartCatalog.Cage;
        return true;
    }

    /// <summary>同一条笼式链上的全部笼板（含自己），沿光轴从小到大排好；不是笼板 → 空。</summary>
    public static IReadOnlyList<Node> ChainOf(Scene scene, ResolvedScene resolved, string partId)
    {
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentNullException.ThrowIfNull(resolved);
        var self = scene.FindPart(partId);
        var selfState = self is null ? null : resolved.Part(partId);
        if (self is null || selfState is null || !self.Visible || !IsCagePlate(self, out var cage)) return [];

        var basis = ElementBasis.Of(selfState.Center, selfState.Yaw, selfState.Pitch, selfState.Roll, selfState.FaceBase);
        var w = Vector3.Normalize(basis.W);
        var u = Vector3.Normalize(basis.U);
        var nodes = new List<Node>();
        foreach (var other in scene.Parts)
        {
            if (!other.Visible || !IsCagePlate(other, out var otherCage)) continue;
            if (Math.Abs(otherCage.RodSpacing - cage.RodSpacing) > 0.01) continue;     // 30 / 60 mm 笼不混
            var st = resolved.Part(other.Id);
            if (st is null) continue;
            var b = ElementBasis.Of(st.Center, st.Yaw, st.Pitch, st.Roll, st.FaceBase);
            if (Math.Abs(Vector3.Dot(Vector3.Normalize(b.W), w)) < AlignDot) continue;   // 光轴不平行
            if (Math.Abs(Vector3.Dot(Vector3.Normalize(b.U), u)) < AlignDot) continue;   // 绕轴朝向不一致
            var delta = st.Center - selfState.Center;
            double along = Vector3.Dot(delta, w);
            var lateral = delta - (float)along * w;
            if (lateral.Length() > LateralTolerance) continue;                            // 不在同一条轴上
            nodes.Add(new Node(other, st, along, otherCage.Thick * 0.5, b));
        }
        nodes.Sort((a, b2) => a.Along.CompareTo(b2.Along));
        return nodes;
    }

    /// <summary>链杆两端伸出量（mm）：读链上笼板的 rodExt 参数，没有就用默认 12.7。</summary>
    public static double RodExtension(Scene scene, IReadOnlyList<Node> chain)
    {
        foreach (var n in chain)
            if (n.Part.Params.Contains(RodExtParam) && double.IsFinite(n.Part.GetDouble(RodExtParam, DefaultRodExt)))
                return Math.Clamp(n.Part.GetDouble(RodExtParam, DefaultRodExt), 0d, 500d);
        return DefaultRodExt;
    }

    /// <summary>给整条笼式链的笼板写同一个伸出量（mm）。</summary>
    public static void SetRodExtension(Scene scene, ResolvedScene resolved, string partId, double extension)
    {
        foreach (var n in ChainOf(scene, resolved, partId))
            n.Part.Params.Set(RodExtParam, Math.Clamp(extension, 0d, 500d));
    }
}
