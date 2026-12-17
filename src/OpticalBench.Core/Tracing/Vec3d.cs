using System.Numerics;
using System.Runtime.CompilerServices;

namespace OpticalBench.Core.Tracing;

/// <summary>
/// 引擎内部的双精度三维向量。模型层的 <see cref="Vector3"/> 是 float，仅在输入/输出边界转换；
/// 追迹热路径全程用 double，以对齐 optics.js（JS 的 number 即 IEEE-754 double）的数值口径。
/// </summary>
internal readonly struct Vec3d
{
    public readonly double X;
    public readonly double Y;
    public readonly double Z;

    public Vec3d(double x, double y, double z)
    {
        X = x;
        Y = y;
        Z = z;
    }

    public static readonly Vec3d Zero = new(0, 0, 0);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vec3d From(Vector3 v) => new(v.X, v.Y, v.Z);

    /// <summary>输出边界：转回模型/渲染契约使用的 float 向量。</summary>
    public Vector3 ToVector3() => new((float)X, (float)Y, (float)Z);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vec3d operator +(Vec3d a, Vec3d b) => new(a.X + b.X, a.Y + b.Y, a.Z + b.Z);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vec3d operator -(Vec3d a, Vec3d b) => new(a.X - b.X, a.Y - b.Y, a.Z - b.Z);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vec3d operator -(Vec3d a) => new(-a.X, -a.Y, -a.Z);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vec3d operator *(Vec3d a, double s) => new(a.X * s, a.Y * s, a.Z * s);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vec3d operator *(double s, Vec3d a) => new(a.X * s, a.Y * s, a.Z * s);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static double Dot(Vec3d a, Vec3d b) => a.X * b.X + a.Y * b.Y + a.Z * b.Z;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vec3d Cross(Vec3d a, Vec3d b) => new(
        a.Y * b.Z - a.Z * b.Y,
        a.Z * b.X - a.X * b.Z,
        a.X * b.Y - a.Y * b.X);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static double Length(Vec3d a) => Math.Sqrt(a.X * a.X + a.Y * a.Y + a.Z * a.Z);

    /// <summary>对齐 JS 的 V.norm：长度为零时按 1 处理（返回零向量）。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vec3d Normalize(Vec3d a)
    {
        double l = Math.Sqrt(a.X * a.X + a.Y * a.Y + a.Z * a.Z);
        if (l == 0) l = 1;
        return new(a.X / l, a.Y / l, a.Z / l);
    }
}

/// <summary>optics.js 顶部向量运算的逐条移植（V.* / refractDir / reflectDir / rotateAround / indexIOR / transportPol）。</summary>
internal static class VecMath
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static double Rad(double degrees) => degrees * Math.PI / 180.0;

    /// <summary>Rodrigues 旋转：绕 axis（需为单位向量）旋转 angle 弧度，结果归一化。</summary>
    public static Vec3d RotateAround(Vec3d v, Vec3d axis, double angle)
    {
        double c = Math.Cos(angle), s = Math.Sin(angle);
        return Vec3d.Normalize(v * c + Vec3d.Cross(axis, v) * s + axis * (Vec3d.Dot(axis, v) * (1 - c)));
    }

    /// <summary>镜面反射方向：d - 2(d·n)n，归一化。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vec3d ReflectDir(Vec3d d, Vec3d n)
    {
        double c = Vec3d.Dot(d, n);
        return Vec3d.Normalize(d - n * (2 * c));
    }

    /// <summary>
    /// 折射：d 为单位入射方向，n 为界面法向（指向任一侧均可），eta = n1/n2（当前介质/进入介质）。
    /// 全反射（k &lt; 0）返回 false。
    /// </summary>
    public static bool RefractDir(Vec3d d, Vec3d n, double eta, out Vec3d result)
    {
        Vec3d nn = n;
        double c = -Vec3d.Dot(d, nn);
        if (c < 0)
        {
            // 法向翻到迎光侧；折射比 eta 不随法向翻转改变
            nn = n * -1;
            c = -Vec3d.Dot(d, nn);
        }
        double k = 1 - eta * eta * (1 - c * c);
        if (k < 0)
        {
            result = default;
            return false; // 全反射
        }
        result = Vec3d.Normalize(d * eta + nn * (eta * c - Math.Sqrt(k)));
        return true;
    }

    /// <summary>
    /// 偏振态平行输运：把 pol 投影到垂直于 dNew 的平面并归一化。
    /// 退化（长度 &lt; 1e-9）时返回 false，对应 JS 的 pol = null。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool TransportPol(Vec3d pol, Vec3d dNew, out Vec3d result)
    {
        Vec3d p = pol - dNew * Vec3d.Dot(pol, dNew);
        double l = Vec3d.Length(p);
        if (l < 1e-9)
        {
            result = default;
            return false;
        }
        result = p * (1 / l);
        return true;
    }

    /// <summary>Cauchy 近似色散（对 BK7 量级）：B 系数由 dispersion 强度控制。</summary>
    public static double IndexIor(double wl, double nD, double dispersion)
    {
        if (dispersion == 0 || double.IsNaN(dispersion)) return nD;
        return nD + dispersion * (1e6 / (wl * wl) - 1e6 / (589.0 * 589.0));
    }
}
