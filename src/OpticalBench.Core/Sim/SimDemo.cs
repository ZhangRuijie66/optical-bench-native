namespace OpticalBench.Core.Sim;

/// <summary>
/// SIM 演示用的合成样品与默认参数：一块分辨率靶（超出宽场截止的细条纹带 + 中央圆点）。
/// 细条纹周期 0.14 μm < 宽场分辨率极限（σ=0.08 μm 时约 0.16 μm），宽场只能看到一条灰带，SIM 应能把条纹分开。
/// </summary>
public static class SimDemo
{
    public const int N = 128;
    public const double Pixel = 0.05;        // μm/px，视场 6.4 μm × 6.4 μm
    public const double Sigma = 0.08;        // μm，高斯 PSF 近似 σ ≈ 0.21λ/NA（λ=532 nm、NA=1.4）
    public const double Period = 0.36;       // μm，结构光照明周期（≈ 2.2× 宽场截止周期）
    public const double Depth = 0.9;         // 照明调制深度
    public const double StripePeriod = 0.14; // μm，靶上细条纹周期

    /// <summary>合成荧光样品（值域 0..1，行主序）：背景 0.10；上下两条细条纹带（周期 0.14 μm）；中央圆点直径 0.8 μm。</summary>
    public static double[] BuildObject(int n = N, double pixel = Pixel)
    {
        var obj = new double[n * n];
        double half = n * pixel / 2;
        double k = 2 * Math.PI / StripePeriod;
        for (int j = 0; j < n; j++)
        {
            for (int i = 0; i < n; i++)
            {
                double x = (i + 0.5) * pixel - half;
                double y = (j + 0.5) * pixel - half;
                double v = 0.10;
                if (Math.Abs(y) <= 1.0 && Math.Abs(x) <= 1.8 && Math.Cos(k * x) > 0)
                    v += 0.80;
                if (x * x + y * y <= 0.16) v = 1.0;
                obj[j * n + i] = v;
            }
        }
        return obj;
    }

    /// <summary>按默认参数跑一次线性 2D-SIM。</summary>
    public static SimResult Run(int n = N, double pixel = Pixel, double period = Period, double depth = Depth, double sigma = Sigma)
        => SimReconstruct.Reconstruct(BuildObject(n, pixel), n, pixel, period, depth, sigma);
}
