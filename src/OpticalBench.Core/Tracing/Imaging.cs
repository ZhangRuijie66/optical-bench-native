using System.Numerics;
using OpticalBench.Core.Model;

namespace OpticalBench.Core.Tracing;

/// <summary>
/// 理想（高斯）成像链计算，逐条移植自 optics.js computeImaging：
/// 只用第一个可见光源；只统计位于光源光轴 25 mm 内的可见透镜，按沿轴顺序串成高斯链。
/// </summary>
public static class Imaging
{
    public static IReadOnlyList<LensImaging> ComputeImaging(Scene scene)
    {
        ArgumentNullException.ThrowIfNull(scene);

        // 只取第一个可见光源（网站 computeTrace 只把 visible 的 source 传进 computeImaging）
        OpticalElement? src = null;
        for (int i = 0; i < scene.Elements.Count; i++)
        {
            OpticalElement e = scene.Elements[i];
            if (e.Visible && Scene.IsSource(e.Type))
            {
                src = e;
                break;
            }
        }
        if (src is null) return Array.Empty<LensImaging>();

        Basis3 b = Basis3.From(ElementBasis.Of(src));
        Vec3d axis = Vec3d.Normalize(b.W);
        Vec3d origin = b.Pos;

        // 只统计位于光源光轴附近的透镜（折叠光路中偏离光轴的透镜不参与高斯链计算）
        var lenses = new List<(OpticalElement E, double Z)>();
        for (int i = 0; i < scene.Elements.Count; i++)
        {
            OpticalElement e = scene.Elements[i];
            if (!e.Visible || e.Type != ElementType.Lens) continue;
            Vec3d d = Vec3d.From(e.Pos) - origin;
            double a = Vec3d.Dot(d, axis);
            Vec3d r = d - axis * a;
            double off0 = Vec3d.Dot(r, b.U);
            double off1 = Vec3d.Dot(r, b.V);
            if (Math.Sqrt(off0 * off0 + off1 * off1) <= 25) lenses.Add((e, a));
        }
        // 稳定排序：z 相同时保持 optics 原顺序（与 JS Array.sort 的稳定性一致）
        lenses = lenses.OrderBy(x => x.Z).ToList();

        bool collimated = src.Type == ElementType.Collimated || src.Type == ElementType.Laser;
        // 点光源/发散光束：物就是光源自身（objZ = 0）；平行光/激光：物在无穷远
        double objZ = collimated ? double.PositiveInfinity : 0.0;
        bool hasObjOff = !collimated; // 非平行光时物点在轴上，objOff = [0, 0]（JS 中数组恒为 truthy）
        double objOffU = 0, objOffV = 0;
        // 让「物在无穷远 / 上一片给的像在无穷远」时，下一片透镜走同一分支（s = +∞ → sp = f, m = 0）。
        bool objAtInfinity = collimated;

        var output = new List<LensImaging>(lenses.Count);
        foreach (var (e, z) in lenses)
        {
            double f = e.GetDouble("f", 100);
            if (!double.IsFinite(f)) f = 100; // 非有限焦距回退默认 100 mm
            double s = objAtInfinity ? double.PositiveInfinity : z - objZ; // 物距（沿轴）
            double sp, m, imageZ;
            bool real;
            if (double.IsNaN(s))
            {
                // s 非有限（NaN）：已有分支都不认 → 按「无像」处理，不给后续透镜留 NaN
                sp = double.PositiveInfinity;
                m = 0;
                imageZ = z;
                real = false;
            }
            else if (Math.Abs(s) < 1e-9)
            {
                sp = 0;
                m = 1;
                imageZ = z + sp;
                real = sp > 0;
            }
            else if (double.IsPositiveInfinity(s))
            {
                sp = f;
                m = 0;
                imageZ = z + sp;
                real = sp > 0;
            }
            else if (Math.Abs(s - f) < 1e-9)
            {
                // 物距恰等于焦距：s − f = 0 会除零 → 平行出射，像在无穷远。不除零：sp = +∞、m = 0。
                // ImagePos 取有限值（透镜自身位置）、Real = false；下一片透镜按物在无穷远（s = +∞，sp = f、m = 0）接续。
                sp = double.PositiveInfinity;
                m = 0;
                imageZ = z; // 有限占位，等价于 ImagePos = 透镜自身位置
                real = false;
            }
            else
            {
                sp = f * s / (s - f);
                m = -sp / s;
                imageZ = z + sp;
                real = sp > 0;
            }

            if (hasObjOff)
            {
                objOffU *= m;
                objOffV *= m;
            }

            Vec3d imagePos = origin + axis * imageZ;
            if (hasObjOff) imagePos = imagePos + (b.U * objOffU + b.V * objOffV);
            output.Add(new LensImaging(e.Id, s, sp, m, real, imagePos.ToVector3()));

            // 像作为下一片透镜的物：无穷远像（sp = +∞）用标志传给下一轮，而不是拿 +∞ 做 z − objZ 的减法
            objAtInfinity = double.IsPositiveInfinity(sp);
            objZ = imageZ;
        }
        return output;
    }
}
