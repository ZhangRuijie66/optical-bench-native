namespace OpticalBench.Core.Sim;

/// <summary>SIM 的其余重建模式：3I-SIM（六角晶格 7 帧）、OS-SIM（光学切片）、1D 轴向（z）SIM。逐条移植自 js/sim.js。</summary>
public static class SimModes
{
    private readonly record struct C(double Re, double Im);

    /// <summary>3I-SIM 重构：三光束六角晶格，7 个频域分量（0 级 + 三个晶格方向的 ±1 级），沿 x 单向移动 7 步解出。</summary>
    public static SimResult Reconstruct3I(double[] obj, int n, double pixel, double period,
        double depth = 1, double sigma = 0.08, int steps = 7, double noise = 0, double eps = 1e-5)
    {
        ArgumentNullException.ThrowIfNull(obj);
        if (obj.Length != n * n) throw new ArgumentException("物体数组长度必须是 n×n", nameof(obj));
        if (steps != 7) throw new ArgumentException("3I-SIM 固定 7 步（7×7 满秩）", nameof(steps));

        var otfTable = SimReconstruct.BuildOtfTable(n, pixel, sigma);
        var rng = new SimReconstruct.Mulberry32(20261104u);
        var widefield = SimReconstruct.AddShotNoise(SimReconstruct.ImageFormation(obj, null, n, pixel, sigma, otfTable), noise, rng);

        double a0 = 1 - depth / 2, a1 = depth / 3;
        double bins = n * pixel / period;
        int s0 = Math.Max(1, (int)Math.Round(bins));
        var dirs = new (int Sx, int Sy)[3];
        double[] dirDeg = [0, 120, 240];
        for (int d = 0; d < 3; d++)
        {
            double t = dirDeg[d] * Math.PI / 180;
            dirs[d] = ((int)Math.Round(s0 * Math.Cos(t)), (int)Math.Round(s0 * Math.Sin(t)));
        }

        // 分量顺序：0 级, +d0, −d0, +d1, −d1, +d2, −d2
        var compSx = new int[7];
        var compSy = new int[7];
        var compC = new double[7];
        compSx[0] = 0; compSy[0] = 0; compC[0] = a0;
        for (int d = 0; d < 3; d++)
        {
            int plus = 1 + 2 * d, minus = 2 + 2 * d;
            compSx[plus] = dirs[d].Sx; compSy[plus] = dirs[d].Sy; compC[plus] = a1 / 2;
            compSx[minus] = -dirs[d].Sx; compSy[minus] = -dirs[d].Sy; compC[minus] = a1 / 2;
        }

        var images = new List<double[]>(steps);
        var specsRe = new double[steps][];
        var specsIm = new double[steps][];
        double epsEff = noise > 0 ? eps + 1e-4 : eps;
        int[] stepW = [1, 2, 4];
        for (int l = 0; l < steps; l++)
        {
            var phases = new double[3];
            for (int j = 0; j < 3; j++) phases[j] = 2 * Math.PI * l * stepW[j] / steps;
            var ill = SimReconstruct.MakeLatticeBins(n, dirs, a0, a1, phases);
            var img = SimReconstruct.AddShotNoise(
                SimReconstruct.ImageFormation(obj, ill, n, pixel, sigma, otfTable), noise, rng);
            images.Add(img);
            var re = (double[])img.Clone();
            var im = new double[n * n];
            SimReconstruct.Fft2(re, im, n, false);
            specsRe[l] = re;
            specsIm[l] = im;
        }

        // 7×7 复矩阵 M[l][m] = c_m·exp(iψ_m(l))，再求逆
        var M = new C[steps, 7];
        for (int l = 0; l < steps; l++)
        {
            for (int m = 0; m < 7; m++)
            {
                double ph = 0;
                if (m != 0)
                {
                    int j = (m - 1) / 2;
                    int sign = (m % 2 == 1) ? 1 : -1;
                    ph = 2 * Math.PI * l * stepW[j] * sign / steps;
                }
                M[l, m] = new C(compC[m] * Math.Cos(ph), compC[m] * Math.Sin(ph));
            }
        }
        var minv = InvertComplex(M, steps, 7);

        var aRe = new double[7][];
        var aIm = new double[7][];
        for (int m = 0; m < 7; m++) { aRe[m] = new double[n * n]; aIm[m] = new double[n * n]; }
        for (int k = 0; k < n * n; k++)
        {
            for (int m = 0; m < 7; m++)
            {
                double sr = 0, si = 0;
                for (int l = 0; l < steps; l++)
                {
                    var e = minv[m, l];
                    double re = specsRe[l][k], im = specsIm[l][k];
                    sr += e.Re * re - e.Im * im;
                    si += e.Re * im + e.Im * re;
                }
                aRe[m][k] = sr;
                aIm[m][k] = si;
            }
        }

        var numR = new double[n * n];
        var numI = new double[n * n];
        var den = new double[n * n];
        for (int m = 0; m < 7; m++)
        {
            int sx = compSx[m], sy = compSy[m];
            double c2 = compC[m] * compC[m];
            for (int j = 0; j < n; j++)
            {
                for (int i = 0; i < n; i++)
                {
                    int sidx = (((i + sx) % n) + n) % n;
                    int sjdx = (((j + sy) % n) + n) % n;
                    double w = otfTable[sjdx * n + sidx];
                    if (w < 1e-4) continue;
                    int src = sjdx * n + sidx, dst = j * n + i;
                    numR[dst] += aRe[m][src] * w * c2;
                    numI[dst] += aIm[m][src] * w * c2;
                    den[dst] += w * w * c2;
                }
            }
        }
        for (int k = 0; k < n * n; k++)
        {
            double d = den[k] + epsEff;
            numR[k] /= d; numI[k] /= d;
        }
        SimReconstruct.Fft2(numR, numI, n, true);

        var phasesDeg = new double[steps];
        for (int l = 0; l < steps; l++) phasesDeg[l] = 360.0 * l / steps;
        return new SimResult
        {
            Sim = numR,
            Widefield = widefield,
            Images = images,
            N = n,
            OrientationsDeg = [0],
            PhasesDeg = phasesDeg,
        };
    }

    /// <summary>高斯-约旦法求复矩阵逆（n×n）。</summary>
    private static C[,] InvertComplex(C[,] m, int rows, int cols)
    {
        int n = rows;
        var a = new C[n, 2 * n];
        for (int i = 0; i < n; i++)
        {
            for (int j = 0; j < n; j++) a[i, j] = m[i, j];
            for (int j = 0; j < n; j++) a[i, n + j] = new C(i == j ? 1 : 0, 0);
        }
        for (int col = 0; col < n; col++)
        {
            int piv = col;
            for (int r = col + 1; r < n; r++)
                if (Math.Sqrt(a[r, col].Re * a[r, col].Re + a[r, col].Im * a[r, col].Im) >
                    Math.Sqrt(a[piv, col].Re * a[piv, col].Re + a[piv, col].Im * a[piv, col].Im)) piv = r;
            if (piv != col)
                for (int c = 0; c < 2 * n; c++) (a[col, c], a[piv, c]) = (a[piv, c], a[col, c]);
            var d = a[col, col];
            double dn = d.Re * d.Re + d.Im * d.Im;
            if (dn < 1e-12) dn = 1e-12;
            for (int c = 0; c < 2 * n; c++)
            {
                var e = a[col, c];
                a[col, c] = new C((e.Re * d.Re + e.Im * d.Im) / dn, (e.Im * d.Re - e.Re * d.Im) / dn);
            }
            for (int r = 0; r < n; r++)
            {
                if (r == col) continue;
                var f = a[r, col];
                for (int c = 0; c < 2 * n; c++)
                {
                    var e = a[col, c];
                    a[r, c] = new C(
                        a[r, c].Re - (f.Re * e.Re - f.Im * e.Im),
                        a[r, c].Im - (f.Re * e.Im + f.Im * e.Re));
                }
            }
        }
        var inv = new C[cols, rows];
        for (int i = 0; i < n; i++)
            for (int j = 0; j < n; j++) inv[i, j] = a[i, n + j];
        return inv;
    }

    /// <summary>
    /// OS-SIM（光学切片，Neil et al. 1997）：单个空间频率 + 3 个相位；焦外背景不被照明调制，用差分平方和抑制。
    /// I_OS = (√2/3)·√((I₁−I₂)² + (I₂−I₃)² + (I₃−I₁)²)，只做光学切片，不提升横向分辨率。
    /// </summary>
    public static SimResult ReconstructOS(double[] obj, int n, double pixel, double period,
        double depth = 1, double sigma = 0.08, double hazeLevel = 0.6, double? defocusSigma = null,
        double noise = 0, double eps = 1e-9)
    {
        ArgumentNullException.ThrowIfNull(obj);
        if (obj.Length != n * n) throw new ArgumentException("物体数组长度必须是 n×n", nameof(obj));

        var otfTable = SimReconstruct.BuildOtfTable(n, pixel, sigma);
        var rng = new SimReconstruct.Mulberry32(20261104u);
        int s = Math.Max(1, (int)Math.Round(n * pixel / period));
        var haze = SimReconstruct.ImageFormation(obj, null, n, pixel, defocusSigma ?? sigma * 5);
        var inFocus = SimReconstruct.ImageFormation(obj, null, n, pixel, sigma, otfTable);
        var wideClean = new double[n * n];
        for (int k = 0; k < n * n; k++) wideClean[k] = inFocus[k] + hazeLevel * haze[k];
        var widefield = SimReconstruct.AddShotNoise(wideClean, noise, rng);

        var images = new List<double[]>(3);
        double[] phases = [0, 120, 240];
        if (depth < 1e-6)
            return new SimResult
            {
                Sim = (double[])widefield.Clone(),
                Widefield = widefield,
                Images = images,
                N = n,
                OrientationsDeg = [0],
                PhasesDeg = phases,
            };

        foreach (double ph in phases)
        {
            var ill = SimReconstruct.MakeIlluminationBins(n, s, 0, depth, ph);
            var mod = SimReconstruct.ImageFormation(obj, ill, n, pixel, sigma, otfTable);
            var img = new double[n * n];
            for (int k = 0; k < n * n; k++) img[k] = mod[k] + hazeLevel * haze[k];
            images.Add(SimReconstruct.AddShotNoise(img, noise, rng));
        }

        var os = new double[n * n];
        for (int k = 0; k < n * n; k++)
        {
            double a = images[0][k], b = images[1][k], c = images[2][k];
            os[k] = (Math.Sqrt(2) / 3) * Math.Sqrt((a - b) * (a - b) + (b - c) * (b - c) + (c - a) * (c - a)) + eps;
        }
        return new SimResult
        {
            Sim = os,
            Widefield = widefield,
            Images = images,
            N = n,
            OrientationsDeg = [0],
            PhasesDeg = phases,
        };
    }

    /// <summary>1D 轴向（z）SIM：沿 z 的一维物体，P 个相位（P = 2·mMax+1）。</summary>
    public static SimResult1D Reconstruct1D(double[] obj, int n, double pixel, double period,
        double depth = 1, double sigma = 0.08, string model = SimModels.Linear, int mMax = 1,
        double isat = 1, double noise = 0, double eps = 1e-5)
    {
        ArgumentNullException.ThrowIfNull(obj);
        if (obj.Length != n) throw new ArgumentException("1D 物体数组长度必须是 n", nameof(obj));
        if (period <= 0) throw new ArgumentOutOfRangeException(nameof(period));

        var otf1 = new double[n];
        for (int i = 0; i < n; i++)
        {
            double k = SimReconstruct.FreqOf(i, n, pixel);
            otf1[i] = Math.Exp(-2 * Math.PI * Math.PI * sigma * sigma * k * k);
        }

        double[] Form(double[]? ill)
        {
            var re = new double[n];
            var im = new double[n];
            for (int i = 0; i < n; i++) re[i] = ill is null ? obj[i] : obj[i] * ill[i];
            SimReconstruct.Fft1(re, im, false);
            for (int i = 0; i < n; i++) { re[i] *= otf1[i]; im[i] *= otf1[i]; }
            SimReconstruct.Fft1(re, im, true);
            return re;
        }

        var rng = new SimReconstruct.Mulberry32(20261104u);
        var widefield = SimReconstruct.AddShotNoise(Form(null), noise, rng);
        int p = Math.Max(1, mMax);
        int P = 2 * p + 1;
        var phasesDeg = new double[P];
        for (int l = 0; l < P; l++) phasesDeg[l] = 360.0 * l / P;
        var images = new List<double[]>(P);

        if (depth < 1e-6)
            return new SimResult1D
            {
                Sim = (double[])widefield.Clone(),
                Widefield = widefield,
                Images = images,
                N = n,
                PhasesDeg = phasesDeg,
            };

        double a0 = 1 - depth / 2, a1 = depth / 2;
        var c = SimReconstruct.HarmonicCoeffs(a0, a1, p, model, isat);
        int s = Math.Max(1, (int)Math.Round(n * pixel / period));
        double epsEff = noise > 0 ? eps + 1e-4 : eps;
        var specsRe = new double[P][];
        var specsIm = new double[P][];
        for (int l = 0; l < P; l++)
        {
            double ph = 2 * Math.PI * l / P;
            var ill = new double[n];
            for (int i = 0; i < n; i++)
            {
                double v = a0 + a1 * Math.Cos((2 * Math.PI / n) * s * i + ph);
                ill[i] = model == SimModels.Linear ? v : SimReconstruct.ResponseOf(v, model, isat);
            }
            var img = SimReconstruct.AddShotNoise(Form(ill), noise, rng);
            images.Add(img);
            var re = (double[])img.Clone();
            var im = new double[n];
            SimReconstruct.Fft1(re, im, false);
            specsRe[l] = re;
            specsIm[l] = im;
        }

        var compRe = new double[P][];
        var compIm = new double[P][];
        for (int q = 0; q < P; q++) { compRe[q] = new double[n]; compIm[q] = new double[n]; }
        for (int i = 0; i < n; i++)
        {
            for (int m = -p; m <= p; m++)
            {
                double sr = 0, si = 0;
                for (int l = 0; l < P; l++)
                {
                    double ph = 2 * Math.PI * l * m / P;
                    double cs = Math.Cos(ph), sn = Math.Sin(ph);
                    sr += specsRe[l][i] * cs + specsIm[l][i] * sn;
                    si += specsIm[l][i] * cs - specsRe[l][i] * sn;
                }
                var cm = c[m + p];
                double cm2 = cm.Re * cm.Re + cm.Im * cm.Im;
                if (cm2 < 1e-12) cm2 = 1e-12;
                compRe[m + p][i] = ((sr / P) * cm.Re + (si / P) * cm.Im) / cm2;
                compIm[m + p][i] = ((si / P) * cm.Re - (sr / P) * cm.Im) / cm2;
            }
        }

        var numR = new double[n];
        var numI = new double[n];
        var den = new double[n];
        for (int m = -p; m <= p; m++)
        {
            var aRe = compRe[m + p];
            var aIm = compIm[m + p];
            var cm = c[m + p];
            double c2 = cm.Re * cm.Re + cm.Im * cm.Im;
            for (int dst = 0; dst < n; dst++)
            {
                int src = (((dst + m * s) % n) + n) % n;
                double w = otf1[src];
                if (w < 1e-4) continue;
                numR[dst] += aRe[src] * w * c2;
                numI[dst] += aIm[src] * w * c2;
                den[dst] += w * w * c2;
            }
        }
        for (int i = 0; i < n; i++)
        {
            double d = den[i] + epsEff;
            numR[i] /= d; numI[i] /= d;
        }
        SimReconstruct.Fft1(numR, numI, true);

        return new SimResult1D
        {
            Sim = numR,
            Widefield = widefield,
            Images = images,
            N = n,
            PhasesDeg = phasesDeg,
        };
    }
}
