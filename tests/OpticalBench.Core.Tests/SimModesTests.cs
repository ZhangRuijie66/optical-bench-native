using OpticalBench.Core.Sim;

namespace OpticalBench.Core.Tests;

/// <summary>SIM 其余模式（非线性 2D、散粒噪声、3I、OS、1D z）的物理性质与可复现性测试。</summary>
public sealed class SimModesTests
{
    private const int N = 128;
    private const double Pixel = SimDemo.Pixel;
    private const double Sigma = SimDemo.Sigma;
    private const double Period = SimDemo.Period;
    private const double Depth = SimDemo.Depth;

    private static double AmpAtBin(double[] img, int n, int bin)
    {
        double re = 0, im = 0;
        for (int i = 0; i < n; i++)
        {
            double a = 2 * Math.PI * bin * i / n;
            re += img[i] * Math.Cos(a);
            im -= img[i] * Math.Sin(a);
        }
        return 2 * Math.Sqrt(re * re + im * im) / n;
    }

    private static double[] CosObject(int n, int bin, double amp)
    {
        var o = new double[n * n];
        for (int j = 0; j < n; j++)
            for (int i = 0; i < n; i++)
                o[j * n + i] = 1 + amp * Math.Cos(2 * Math.PI * bin * i / n);
        return o;
    }

    [Fact]
    public void HarmonicCoeffs_LinearAndNonlinear()
    {
        const double a0 = 0.55, a1 = 0.45;
        var lin = SimReconstruct.HarmonicCoeffs(a0, a1, 1);
        Assert.Equal(a0, lin[1].Re, 3);
        Assert.Equal(a1 / 2, lin[2].Re, 3);
        Assert.Equal(0.0, lin[2].Im, 6);

        var sat = SimReconstruct.HarmonicCoeffs(a0, a1, 2, SimModels.Sat, 1.0);
        double m2 = Math.Sqrt(sat[4].Re * sat[4].Re + sat[4].Im * sat[4].Im);   // m = +2
        Assert.True(m2 > 1e-3, $"饱和响应应产生 ±2 级谐波，实际 |c2|={m2}");

        var lin2 = SimReconstruct.HarmonicCoeffs(a0, a1, 2, SimModels.Linear);
        double m2lin = Math.Sqrt(lin2[4].Re * lin2[4].Re + lin2[4].Im * lin2[4].Im);
        Assert.True(m2lin < 1e-12, $"线性响应不应有 ±2 级谐波，实际 |c2|={m2lin}");
    }

    [Fact]
    public void NonlinearSat_Mmax2_HasFivePhases_FifteenFrames()
    {
        var obj = CosObject(N, 46, 0.45);
        var r = SimReconstruct.Reconstruct(obj, N, Pixel, Period, Depth, Sigma, model: SimModels.Sat, mMax: 2, isat: 0.8);

        Assert.Equal(15, r.Images.Count);
        Assert.Equal(new double[] { 0, 72, 144, 216, 288 }, r.PhasesDeg);
        Assert.True(AmpAtBin(RowMean(r.Sim, N), N, 46) > 0.2, "非线性 SIM 应还原 bin 46 的条纹");
    }

    [Fact]
    public void ShotNoise_IsDeterministic_AndChangesResult()
    {
        var obj = CosObject(N, 20, 0.4);
        var clean = SimReconstruct.Reconstruct(obj, N, Pixel, Period, Depth, Sigma, noise: 0);
        var a = SimReconstruct.Reconstruct(obj, N, Pixel, Period, Depth, Sigma, noise: 200);
        var b = SimReconstruct.Reconstruct(obj, N, Pixel, Period, Depth, Sigma, noise: 200);

        Assert.Equal(a.Widefield, b.Widefield);
        for (int k = 0; k < a.Sim.Length; k++) Assert.Equal(a.Sim[k], b.Sim[k]);
        Assert.NotEqual(clean.Widefield, a.Widefield);
        Assert.All(a.Sim, v => Assert.True(double.IsFinite(v)));
    }

    [Fact]
    public void Reconstruct3I_SevenFrames_RecoversBeyondCutoff()
    {
        var obj = CosObject(N, 46, 0.45);
        var r = SimModes.Reconstruct3I(obj, N, Pixel, Period, Depth, Sigma);

        Assert.Equal(7, r.Images.Count);
        double wfAmp = AmpAtBin(RowMean(r.Widefield, N), N, 46);
        double simAmp = AmpAtBin(RowMean(r.Sim, N), N, 46);
        Assert.True(wfAmp < 0.01, $"宽场 bin 46 幅度应几乎为零，实际 {wfAmp}");
        Assert.True(simAmp > 0.15, $"3I 应还原 bin 46 的条纹，实际 {simAmp}");
    }

    [Fact]
    public void ReconstructOS_RemovesHaze_ThreeFrames()
    {
        var obj = new double[N * N];
        for (int j = 0; j < N; j++)
            for (int i = 0; i < N; i++)
                obj[j * N + i] = (i >= 32 && i < 96 && j >= 32 && j < 96) ? 0.8 : 0.0;

        var r = SimModes.ReconstructOS(obj, N, Pixel, Period, Depth, Sigma, hazeLevel: 0.6);

        Assert.Equal(3, r.Images.Count);
        // 四角远离物体（焦外背景）：宽场里有雾（≈ hazeLevel × 0），OS 输出应压到接近 0
        double CornerMean(double[] img)
        {
            double s = 0; int c = 0;
            for (int j = 0; j < 8; j++)
                for (int i = 0; i < 8; i++) { s += img[j * N + i]; c++; }
            return s / c;
        }
        Assert.True(CornerMean(r.Sim) < 1e-2, $"OS 输出在远处背景应接近 0，实际 {CornerMean(r.Sim)}");
    }

    [Fact]
    public void Reconstruct1D_RecoversAxialFrequencyBeyondCutoff()
    {
        var obj = new double[N];
        for (int i = 0; i < N; i++) obj[i] = 1 + 0.4 * Math.Cos(2 * Math.PI * 46 * i / N);

        var r = SimModes.Reconstruct1D(obj, N, Pixel, Period, Depth, Sigma);

        Assert.Equal(3, r.Images.Count);
        double wfAmp = AmpAtBin(r.Widefield, N, 46);
        double simAmp = AmpAtBin(r.Sim, N, 46);
        Assert.True(wfAmp < 0.01, $"1D 宽场 bin 46 幅度应几乎为零，实际 {wfAmp}");
        Assert.True(simAmp > 0.2, $"1D z-SIM 应还原 bin 46，实际 {simAmp}");
    }

    private static double[] RowMean(double[] img, int n)
    {
        var row = new double[n];
        for (int i = 0; i < n; i++)
        {
            double s = 0;
            for (int j = 0; j < n; j++) s += img[j * n + i];
            row[i] = s / n;
        }
        return row;
    }
}
