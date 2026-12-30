namespace OpticalBench.Core.Sim;

/// <summary>一次 SIM 重构的结果（二维模式按行主序：索引 = j * N + i；1D 轴向模式见 <see cref="SimResult1D"/>）。</summary>
public sealed class SimResult
{
    /// <summary>重构结果。</summary>
    public required double[] Sim { get; init; }

    /// <summary>宽场对照——同一物体不经结构光照明的成像（带 PSF 模糊）。</summary>
    public required double[] Widefield { get; init; }

    /// <summary>原始采集帧（每帧与 <see cref="Widefield"/> 同尺寸）。</summary>
    public required IReadOnlyList<double[]> Images { get; init; }

    public required int N { get; init; }

    /// <summary>各方向角（度）：2D-SIM 为 [0,60,120]，3I / OS 为 [0]。</summary>
    public required double[] OrientationsDeg { get; init; }

    /// <summary>各相位角（度）：2D-SIM 为 360·l/P，OS 为 [0,120,240]。</summary>
    public required double[] PhasesDeg { get; init; }
}

/// <summary>1D 轴向（z）SIM 的结果（长度 N 的一维数组）。</summary>
public sealed class SimResult1D
{
    public required double[] Sim { get; init; }
    public required double[] Widefield { get; init; }
    public required IReadOnlyList<double[]> Images { get; init; }
    public required int N { get; init; }
    public required double[] PhasesDeg { get; init; }
}

/// <summary>
/// SIM 的波动光学图像形成与频域重构，逐条移植自网页版 <c>js/sim.js</c>：
/// 2D-SIM（线性与非线性的 2p / sat / pa 响应、谐波扩展到 mMax）、3I-SIM（六角晶格 7 帧）、
/// 1D 轴向 z-SIM、OS-SIM（光学切片）、光子散粒噪声（泊松，固定种子可复现）。
/// 约定：网格 N×N（N 为 2 的幂）、pixel 为 μm/像素、PSF 用高斯近似 σ = 0.21λ/NA。
/// </summary>
public static class SimReconstruct
{
    /// <summary>荧光响应对照明强度的非线性模型：linear = I；2p = I²；sat = I/(1+I/I_sat)；pa = I²/(1+I/I_sat)。</summary>
    public static double ResponseOf(double v, string model = SimModels.Linear, double isat = 1)
    {
        switch (model)
        {
            case SimModels.TwoPhoton: return v * v;
            case SimModels.Sat: return v / (1 + v / isat);
            case SimModels.PA: return (v / (1 + v / isat)) * v;
            default: return v;
        }
    }

    /// <summary>一维 FFT（原地）；<paramref name="inverse"/> 为真时做逆变换并除以长度。</summary>
    public static void Fft1(double[] re, double[] im, bool inverse = false)
    {
        ArgumentNullException.ThrowIfNull(re);
        ArgumentNullException.ThrowIfNull(im);
        int n = re.Length;
        if (im.Length != n) throw new ArgumentException("re 与 im 长度必须相同", nameof(im));

        for (int i = 1, j = 0; i < n; i++)
        {
            int bit = n >> 1;
            for (; (j & bit) != 0; bit >>= 1) j ^= bit;
            j ^= bit;
            if (i < j)
            {
                (re[i], re[j]) = (re[j], re[i]);
                (im[i], im[j]) = (im[j], im[i]);
            }
        }
        for (int len = 2; len <= n; len <<= 1)
        {
            double ang = (2 * Math.PI / len) * (inverse ? 1 : -1);
            double wr = Math.Cos(ang), wi = Math.Sin(ang);
            int half = len >> 1;
            for (int i = 0; i < n; i += len)
            {
                double cr = 1, ci = 0;
                for (int k = 0; k < half; k++)
                {
                    int a = i + k, b = a + half;
                    double vr = re[b] * cr - im[b] * ci;
                    double vi = re[b] * ci + im[b] * cr;
                    re[b] = re[a] - vr; im[b] = im[a] - vi;
                    re[a] += vr; im[a] += vi;
                    double ncr = cr * wr - ci * wi;
                    ci = cr * wi + ci * wr; cr = ncr;
                }
            }
        }
        if (inverse)
            for (int i = 0; i < n; i++) { re[i] /= n; im[i] /= n; }
    }

    /// <summary>二维 FFT（原地，行主序）：先逐行再做列。</summary>
    public static void Fft2(double[] re, double[] im, int n, bool inverse = false)
    {
        ArgumentNullException.ThrowIfNull(re);
        ArgumentNullException.ThrowIfNull(im);
        if (re.Length != n * n || im.Length != n * n) throw new ArgumentException("数组长度必须是 n×n", nameof(re));
        var rowR = new double[n];
        var rowI = new double[n];
        for (int j = 0; j < n; j++)
        {
            Array.Copy(re, j * n, rowR, 0, n);
            Array.Copy(im, j * n, rowI, 0, n);
            Fft1(rowR, rowI, inverse);
            Array.Copy(rowR, 0, re, j * n, n);
            Array.Copy(rowI, 0, im, j * n, n);
        }
        for (int i = 0; i < n; i++)
        {
            for (int j = 0; j < n; j++) { rowR[j] = re[j * n + i]; rowI[j] = im[j * n + i]; }
            Fft1(rowR, rowI, inverse);
            for (int j = 0; j < n; j++) { re[j * n + i] = rowR[j]; im[j * n + i] = rowI[j]; }
        }
    }

    /// <summary>频域坐标（1/μm）。</summary>
    public static double FreqOf(int i, int n, double pixel) =>
        (i <= n / 2 ? i : i - n) / (n * pixel);

    /// <summary>高斯 PSF 的传递函数 OTF（σ 单位 μm）。</summary>
    public static double Otf(int i, int j, int n, double pixel, double sigma)
    {
        double kx = FreqOf(i, n, pixel), ky = FreqOf(j, n, pixel);
        return Math.Exp(-2 * Math.PI * Math.PI * sigma * sigma * (kx * kx + ky * ky));
    }

    public static double[] BuildOtfTable(int n, double pixel, double sigma)
    {
        var t = new double[n * n];
        for (int j = 0; j < n; j++)
            for (int i = 0; i < n; i++) t[j * n + i] = Otf(i, j, n, pixel, sigma);
        return t;
    }

    /// <summary>条纹照明（按 FFT 整数 bin）：Ill = (1−depth) + depth·½(1+cos(2π(sx·i+sy·j)/n + φ))，非线性模型下再经响应。</summary>
    public static double[] MakeIlluminationBins(int n, int sx, int sy, double depth, double phaseDeg,
        string model = SimModels.Linear, double isat = 1)
    {
        var o = new double[n * n];
        double ph = phaseDeg * Math.PI / 180;
        double k = 2 * Math.PI / n;
        for (int j = 0; j < n; j++)
            for (int i = 0; i < n; i++)
            {
                double v = 1 - depth + depth * 0.5 * (1 + Math.Cos(k * (sx * i + sy * j) + ph));
                o[j * n + i] = model == SimModels.Linear ? v : ResponseOf(v, model, isat);
            }
        return o;
    }

    /// <summary>六角晶格照明（三光束 120° 干涉，按整数 bin）：Ill = a0 + a1·Σ_j cos(2π(sx_j·i+sy_j·j)/n + φ_j)。</summary>
    public static double[] MakeLatticeBins(int n, (int Sx, int Sy)[] dirs, double a0, double a1, double[] phases)
    {
        var o = new double[n * n];
        double k = 2 * Math.PI / n;
        for (int j = 0; j < n; j++)
            for (int i = 0; i < n; i++)
            {
                double v = a0;
                for (int d = 0; d < dirs.Length; d++)
                    v += a1 * Math.Cos(k * (dirs[d].Sx * i + dirs[d].Sy * j) + phases[d]);
                o[j * n + i] = v;
            }
        return o;
    }

    /// <summary>图像 = (物体 × 照明) ⊗ PSF（频域乘 OTF）；<paramref name="ill"/> 为 null 时即宽场成像。</summary>
    public static double[] ImageFormation(double[] obj, double[]? ill, int n, double pixel, double sigma, double[]? otfTable = null)
    {
        ArgumentNullException.ThrowIfNull(obj);
        var re = new double[n * n];
        var im = new double[n * n];
        for (int k = 0; k < n * n; k++) re[k] = ill is null ? obj[k] : obj[k] * ill[k];
        Fft2(re, im, n, false);
        var table = otfTable ?? BuildOtfTable(n, pixel, sigma);
        for (int k = 0; k < n * n; k++) { re[k] *= table[k]; im[k] *= table[k]; }
        Fft2(re, im, n, true);
        return re;
    }

    /// <summary>照明 I(θ) = a0 + a1·cosθ 经（线性 / 非线性）响应后的傅里叶系数 c_m（m = −mMax..mMax，下标 m+mMax）。</summary>
    public static (double Re, double Im)[] HarmonicCoeffs(double a0, double a1, int mMax,
        string model = SimModels.Linear, double isat = 1)
    {
        const int N = 128;
        var c = new (double Re, double Im)[2 * mMax + 1];
        for (int s = 0; s < N; s++)
        {
            double th = 2 * Math.PI * s / N;
            double v = ResponseOf(a0 + a1 * Math.Cos(th), model, isat);
            for (int m = -mMax; m <= mMax; m++)
            {
                c[m + mMax].Re += v * Math.Cos(m * th) / N;
                c[m + mMax].Im -= v * Math.Sin(m * th) / N;
            }
        }
        return c;
    }

    /// <summary>可复现的伪随机数（mulberry32），与网页版逐位一致；用于光子散粒噪声。</summary>
    internal sealed class Mulberry32
    {
        private uint _a;
        public Mulberry32(uint seed) { _a = seed; }

        public double Next()
        {
            unchecked
            {
                _a += 0x6d2b79f5u;
                uint t = _a;
                t = (t ^ (t >> 15)) * (t | 1u);
                t ^= t + (t ^ (t >> 7)) * (t | 61u);
                return ((t ^ (t >> 14)) & 0xffffffffu) / 4294967296.0;
            }
        }
    }

    /// <summary>光子散粒噪声（泊松）：counts 为峰值光子数；counts ≤ 0 表示无噪声并原样返回（不消耗随机数）。</summary>
    internal static double[] AddShotNoise(double[] img, double counts, Mulberry32 rng)
    {
        if (!(counts > 0)) return img;
        var o = new double[img.Length];
        double Gauss()
        {
            double u = 0, v;
            while (u == 0) u = rng.Next();
            v = rng.Next();
            return Math.Sqrt(-2 * Math.Log(u)) * Math.Cos(2 * Math.PI * v);
        }
        for (int k = 0; k < img.Length; k++)
        {
            double lam = Math.Max(0, img[k]) * counts;
            if (lam <= 0) { o[k] = 0; continue; }
            if (lam < 30)
            {
                double L = Math.Exp(-lam);
                double p = 1;
                int n = 0;
                do { n++; p *= rng.Next(); } while (p > L);
                o[k] = (n - 1) / counts;
            }
            else
            {
                o[k] = Math.Max(0, lam + Math.Sqrt(lam) * Gauss()) / counts;
            }
        }
        return o;
    }

    /// <summary>
    /// 2D-SIM 重构：3 个方向（0°、60°、120°）× P 个相位（P = 2·mMax+1，线性 mMax=1 时为 3 帧）。
    /// 深度 ≤ 1e-6 时退化为宽场（不做重构）；<paramref name="noise"/> 为峰值光子数，0 = 无噪声。
    /// </summary>
    public static SimResult Reconstruct(double[] obj, int n, double pixel, double period,
        double depth = 1, double sigma = 0.08, double eps = 1e-5,
        string model = SimModels.Linear, int mMax = 1, double isat = 1, double noise = 0)
    {
        ArgumentNullException.ThrowIfNull(obj);
        if (obj.Length != n * n) throw new ArgumentException("物体数组长度必须是 n×n", nameof(obj));
        if (n < 4 || (n & (n - 1)) != 0) throw new ArgumentException("n 必须是 ≥4 的 2 的幂", nameof(n));
        if (period <= 0) throw new ArgumentOutOfRangeException(nameof(period));

        double[] orientations = [0, 60, 120];
        int p = Math.Max(1, mMax);
        int P = 2 * p + 1;
        var phases = new double[P];
        for (int l = 0; l < P; l++) phases[l] = 360.0 * l / P;

        var otfTable = BuildOtfTable(n, pixel, sigma);
        var rng = new Mulberry32(20261104u);
        var widefield = AddShotNoise(ImageFormation(obj, null, n, pixel, sigma, otfTable), noise, rng);
        var images = new List<double[]>(3 * P);

        if (depth < 1e-6)
            return new SimResult
            {
                Sim = (double[])widefield.Clone(),
                Widefield = widefield,
                Images = images,
                N = n,
                OrientationsDeg = orientations,
                PhasesDeg = phases,
            };

        double a0 = 1 - depth / 2, a1 = depth / 2;
        var c = HarmonicCoeffs(a0, a1, p, model, isat);
        double bins = n * pixel / period;
        double epsEff = noise > 0 ? eps + 1e-4 : eps;
        var numR = new double[n * n];
        var numI = new double[n * n];
        var den = new double[n * n];

        foreach (double ang in orientations)
        {
            double th = ang * Math.PI / 180;
            int sx = (int)Math.Round(bins * Math.Cos(th));
            int sy = (int)Math.Round(bins * Math.Sin(th));

            var spec = new (double[] Re, double[] Im)[P];
            for (int l = 0; l < P; l++)
            {
                var ill = MakeIlluminationBins(n, sx, sy, depth, phases[l], model, isat);
                var img = AddShotNoise(ImageFormation(obj, ill, n, pixel, sigma, otfTable), noise, rng);
                images.Add(img);
                var re = (double[])img.Clone();
                var im = new double[n * n];
                Fft2(re, im, n, false);
                spec[l] = (re, im);
            }

            // 分离 m = −p..p 级：A_m(k) = (1/P) Σ_l Ĩ_l(k)·e^{−imφ_l} / c_m
            var compRe = new double[P][];
            var compIm = new double[P][];
            for (int q = 0; q < P; q++) { compRe[q] = new double[n * n]; compIm[q] = new double[n * n]; }
            for (int k = 0; k < n * n; k++)
            {
                for (int m = -p; m <= p; m++)
                {
                    double sr = 0, si = 0;
                    for (int l = 0; l < P; l++)
                    {
                        double ph = phases[l] * Math.PI / 180;
                        double cs = Math.Cos(m * ph), sn = Math.Sin(m * ph);
                        double re = spec[l].Re[k], im = spec[l].Im[k];
                        sr += re * cs + im * sn;
                        si += im * cs - re * sn;
                    }
                    var cm = c[m + p];
                    double cm2 = cm.Re * cm.Re + cm.Im * cm.Im;
                    if (cm2 < 1e-12) cm2 = 1e-12;
                    compRe[m + p][k] = ((sr / P) * cm.Re + (si / P) * cm.Im) / cm2;
                    compIm[m + p][k] = ((si / P) * cm.Re - (sr / P) * cm.Im) / cm2;
                }
            }

            // 移回原位并按 OTF 权重融合（按谐波强度加权）
            for (int m = -p; m <= p; m++)
            {
                var aRe = compRe[m + p];
                var aIm = compIm[m + p];
                var cm = c[m + p];
                double c2 = cm.Re * cm.Re + cm.Im * cm.Im;
                for (int j = 0; j < n; j++)
                {
                    for (int i = 0; i < n; i++)
                    {
                        int sidx = (((i + m * sx) % n) + n) % n;
                        int sjdx = (((j + m * sy) % n) + n) % n;
                        double w = otfTable[sjdx * n + sidx];
                        if (w < 1e-4) continue;
                        int src = sjdx * n + sidx, dst = j * n + i;
                        numR[dst] += aRe[src] * w * c2;
                        numI[dst] += aIm[src] * w * c2;
                        den[dst] += w * w * c2;
                    }
                }
            }
        }

        for (int k = 0; k < n * n; k++)
        {
            double d = den[k] + epsEff;
            numR[k] /= d; numI[k] /= d;
        }
        Fft2(numR, numI, n, true);

        return new SimResult
        {
            Sim = numR,
            Widefield = widefield,
            Images = images,
            N = n,
            OrientationsDeg = orientations,
            PhasesDeg = phases,
        };
    }
}

/// <summary>SIM 非线性响应模型名（与网页版 <c>js/sim.js</c> 的 model 取值一致）。</summary>
public static class SimModels
{
    public const string Linear = "linear";
    public const string TwoPhoton = "2p";
    public const string Sat = "sat";
    public const string PA = "pa";
}
