using System.Numerics;

namespace OpticalBench.Core.Model;

/// <summary>
/// 元件局部坐标系（世界坐标）。U = 局部 X（宽），V = 局部 Y（高），W = 局部 Z（法向/光轴）。
/// </summary>
public readonly record struct ElementBasis(Vector3 Pos, Vector3 U, Vector3 V, Vector3 W)
{
    /// <summary>
    /// 严格复刻 optics.js 的 eulerAxes + basis。
    /// R = Rz(yaw)·Ry(pitch)·Rx(roll)；faceBase !== false 时
    /// U=axes[1]（局部X→世界+Y）、V=axes[2]（局部Y→世界+Z）、W=axes[0]（局部Z→世界+X）；
    /// faceBase === false 时 U=axes[0]、V=axes[1]、W=axes[2]（棱镜，局部 Z 为拉伸轴）。
    /// </summary>
    public static ElementBasis Of(OpticalElement element)
    {
        ArgumentNullException.ThrowIfNull(element);
        return Of(element.Pos, element.Yaw, element.Pitch, element.Roll, element.FaceBase);
    }

    /// <summary>
    /// 由显式位姿构造局部坐标系（零件层用：镜架 / 光学件的中心与朝向可能来自装配解析而不是元件自身）。
    /// </summary>
    public static ElementBasis Of(Vector3 pos, double yaw, double pitch, double roll, bool faceBase)
    {
        var (x, y, z) = EulerAxes(yaw, pitch, roll);
        return faceBase ? new ElementBasis(pos, y, z, x) : new ElementBasis(pos, x, y, z);
    }

    /// <summary>
    /// optics.js eulerAxes 的列向量：X=(cy·cp, sy·cp, −sp)，
    /// Y=(cy·sp·sr−sy·cr, sy·sp·sr+cy·cr, cp·sr)，
    /// Z=(cy·sp·cr+sy·sr, sy·sp·cr−cy·sr, cp·cr)。角度单位为度。
    /// </summary>
    public static (Vector3 X, Vector3 Y, Vector3 Z) EulerAxes(double yaw, double pitch, double roll)
    {
        double cy = Math.Cos(Rad(yaw)), sy = Math.Sin(Rad(yaw));
        double cp = Math.Cos(Rad(pitch)), sp = Math.Sin(Rad(pitch));
        double cr = Math.Cos(Rad(roll)), sr = Math.Sin(Rad(roll));

        var x = new Vector3(
            (float)(cy * cp),
            (float)(sy * cp),
            (float)(-sp));
        var y = new Vector3(
            (float)(cy * sp * sr - sy * cr),
            (float)(sy * sp * sr + cy * cr),
            (float)(cp * sr));
        var z = new Vector3(
            (float)(cy * sp * cr + sy * sr),
            (float)(sy * sp * cr - cy * sr),
            (float)(cp * cr));
        return (x, y, z);
    }

    private static double Rad(double degrees) => degrees * Math.PI / 180d;
}
