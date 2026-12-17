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

        var output = new List<LensImaging>(lenses.Count);
        foreach (var (e, z) in lenses)
        {
            double f = e.GetDouble("f", 100);
            double s = double.IsPositiveInfinity(objZ) ? double.PositiveInfinity : z - objZ; // 物距（沿轴）
            double sp, m;
            if (Math.Abs(s) < 1e-9)
            {
                sp = 0;
                m = 1;
            }
            else if (double.IsPositiveInfinity(s))
            {
                sp = f;
                m = 0;
            }
            else
            {
                sp = f * s / (s - f);
                m = -sp / s;
            }
            objZ = z + sp; // 像作为下一片透镜的物
            if (hasObjOff)
            {
                objOffU *= m;
                objOffV *= m;
            }

            Vec3d imagePos = origin + axis * objZ;
            if (hasObjOff) imagePos = imagePos + (b.U * objOffU + b.V * objOffV);
            output.Add(new LensImaging(e.Id, s, sp, m, sp > 0, imagePos.ToVector3()));
        }
        return output;
    }
}
