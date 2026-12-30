using OpticalBench.Core.Sim;

namespace OpticalBench.Core.Tests;

public sealed class SimReconstructTests
{
    /// <summary>沿 x 方向单频余弦的幅度（先对各行取平均，再做 1D DFT 取 2|X|/n）。</summary>
    private static double AmplitudeAtBin(double[] img, int n, int bin)
    {
        var row = new double[n];
        for (int i = 0; i < n; i++)
        {
            double s = 0;
            for (int j = 0; j < n; j++) s += img[j * n + i];
            row[i] = s / n;
        }
        double re = 0, im = 0;
        for (int i = 0; i < n; i++)
        {
            double a = 2 * Math.PI * bin * i / n;
            re += row[i] * Math.Cos(a);
            im -= row[i] * Math.Sin(a);
        }
        return 2 * Math.Sqrt(re * re + im * im) / n;
    }

    [Fact]
    public void Fft_RoundTrip_RecoversSignal()
    {
        const int n = 16;
        var re = new double[n * n];
        var im = new double[n * n];
        var copy = new double[n * n];
        var rng = new Random(7);
        for (int k = 0; k < n * n; k++) copy[k] = re[k] = rng.NextDouble() * 2 - 1;

        SimReconstruct.Fft2(re, im, n, false);
        SimReconstruct.Fft2(re, im, n, true);

        for (int k = 0; k < n * n; k++)
            Assert.InRange(Math.Abs(re[k] - copy[k]), 0, 1e-10);
    }

    [Fact]
    public void Otf_PeakAtZero_InRangeAndDecaying()
    {
        const int n = 128;
        const double pixel = 0.05, sigma = 0.08;
        Assert.Equal(1.0, SimReconstruct.Otf(0, 0, n, pixel, sigma), 12);
        double prev = 1.0;
        for (int b = 1; b <= 60; b++)
        {
            double v = SimReconstruct.Otf(b, 0, n, pixel, sigma);
            Assert.InRange(v, 0, 1);
            Assert.True(v <= prev + 1e-15, $"bin {b} 的 OTF 应单调不增");
            prev = v;
        }
        Assert.True(SimReconstruct.Otf(60, 0, n, pixel, sigma) < 1e-4);
    }

    [Fact]
    public void Widefield_PassesLowFrequency_AndNearlyKillsStripeBeyondCutoff()
    {
        const int n = 128, bin = 46;
        double pixel = SimDemo.Pixel, sigma = SimDemo.Sigma;
        var obj = new double[n * n];
        for (int j = 0; j < n; j++)
            for (int i = 0; i < n; i++)
                obj[j * n + i] = 1 + 0.45 * Math.Cos(2 * Math.PI * bin * i / n);

        var wf = SimReconstruct.ImageFormation(obj, null, n, pixel, sigma);
        double amp = AmplitudeAtBin(wf, n, bin);

        // 物体在 bin 46（≈7.2/μm，周期 0.139 μm）：OTF 已压到 1e-3 量级
        Assert.InRange(amp, 0, 0.01);
    }

    [Fact]
    public void Sim_RecoversFrequencyBeyondWidefieldCutoff()
    {
        const int n = 128, bin = 46;
        double pixel = SimDemo.Pixel, sigma = SimDemo.Sigma;
        var obj = new double[n * n];
        for (int j = 0; j < n; j++)
            for (int i = 0; i < n; i++)
                obj[j * n + i] = 1 + 0.45 * Math.Cos(2 * Math.PI * bin * i / n);

        var res = SimReconstruct.Reconstruct(obj, n, pixel, SimDemo.Period, SimDemo.Depth, sigma);
        double wfAmp = AmplitudeAtBin(res.Widefield, n, bin);
        double simAmp = AmplitudeAtBin(res.Sim, n, bin);

        Assert.True(wfAmp < 0.01, $"宽场在 bin {bin} 的幅度应几乎为零，实际 {wfAmp}");
        Assert.True(simAmp > 0.2, $"SIM 应恢复 bin {bin} 的条纹，实际幅度 {simAmp}");
        Assert.True(simAmp > 10 * wfAmp, $"SIM 幅度应远大于宽场：sim={simAmp} wf={wfAmp}");
    }

    [Fact]
    public void Sim_ReproducesLowFrequencyObject()
    {
        const int n = 128, bin = 8;
        double pixel = SimDemo.Pixel, sigma = SimDemo.Sigma;
        var obj = new double[n * n];
        for (int j = 0; j < n; j++)
            for (int i = 0; i < n; i++)
                obj[j * n + i] = 1 + 0.4 * Math.Cos(2 * Math.PI * bin * i / n);

        var res = SimReconstruct.Reconstruct(obj, n, pixel, SimDemo.Period, SimDemo.Depth, sigma);
        double amp = AmplitudeAtBin(res.Sim, n, bin);

        // 低频物体在宽场内，SIM 应基本无损还原（原幅度 0.4）
        Assert.InRange(amp, 0.35, 0.45);
    }

    [Fact]
    public void Reconstruct_DepthZero_FallsBackToWidefield()
    {
        var obj = SimDemo.BuildObject();
        var res = SimReconstruct.Reconstruct(obj, SimDemo.N, SimDemo.Pixel, SimDemo.Period, depth: 0, SimDemo.Sigma);

        Assert.Empty(res.Images);
        Assert.Equal(res.Widefield, res.Sim);
    }

    [Fact]
    public void Reconstruct_ReturnsNineFrames_ThreeByThree()
    {
        var res = SimDemo.Run();

        Assert.Equal(9, res.Images.Count);
        Assert.All(res.Images, img => Assert.Equal(res.N * res.N, img.Length));
        Assert.Equal(new double[] { 0, 60, 120 }, res.OrientationsDeg);
        Assert.Equal(new double[] { 0, 120, 240 }, res.PhasesDeg);
    }

    [Fact]
    public void Reconstruct_IsDeterministic()
    {
        var a = SimDemo.Run();
        var b = SimDemo.Run();

        for (int k = 0; k < a.Sim.Length; k++) Assert.Equal(a.Sim[k], b.Sim[k]);
        Assert.Equal(a.Widefield, b.Widefield);
    }

    [Fact]
    public void DemoObject_WidefieldBlursStripes_SimSeparatesThem()
    {
        var res = SimDemo.Run();

        // 细条纹带内的一行（y ≈ +0.5 μm，避开中央圆点）：看条纹频率附近（第 43–50 个频域 bin）的最大幅度。
        // 宽场对 0.14 μm 的条纹已几乎无响应（只看到一条灰带），SIM 应把条纹频率还原出来。
        int row = res.N / 2 + 10;
        static double MaxAmplitudeOnRow(double[] img, int n, int row, int binLo, int binHi)
        {
            double best = 0;
            for (int bin = binLo; bin <= binHi; bin++)
            {
                double re = 0, im = 0;
                for (int i = 0; i < n; i++)
                {
                    double v = img[row * n + i];
                    double a = 2 * Math.PI * bin * i / n;
                    re += v * Math.Cos(a);
                    im -= v * Math.Sin(a);
                }
                best = Math.Max(best, 2 * Math.Sqrt(re * re + im * im) / n);
            }
            return best;
        }
        double wfAmp = MaxAmplitudeOnRow(res.Widefield, res.N, row, 43, 50);
        double simAmp = MaxAmplitudeOnRow(res.Sim, res.N, row, 43, 50);

        Assert.True(wfAmp < 0.02, $"宽场在条纹频率附近应几乎无响应，实际 {wfAmp:0.000}");
        Assert.True(simAmp > 0.15, $"SIM 应还原条纹频率，实际 {simAmp:0.000}");
        Assert.True(simAmp > 10 * wfAmp, $"SIM 幅度应远大于宽场：sim={simAmp:0.000} wf={wfAmp:0.000}");
    }
}
