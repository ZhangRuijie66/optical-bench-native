using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using OpticalBench.Core.Sim;
using OpticalBench.Render;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.Storage.Streams;

namespace OpticalBench.App;

/// <summary>
/// SIM 重构演示面板：宽场对照、原始采集帧与重构结果并排显示。
/// 五种模式（线性 2D / 饱和非线性 mMax=2 / 3I 六角 7 帧 / OS-SIM 切片 / 轴向 z 1D）、散粒噪声开关、
/// 照明周期 / 调制深度 / PSF σ 参数可调，可导出对比图 PNG。
/// 数值计算在 <see cref="SimReconstruct"/> / <see cref="SimModes"/> / <see cref="SimDemo"/>，这里只负责显示与导出。
/// </summary>
public sealed partial class MainPage
{
    private sealed class SimPanelResult
    {
        public required double[] Wide { get; init; }
        public required double[] Recon { get; init; }
        public required IReadOnlyList<double[]> Frames { get; init; }
        public required bool Is1D { get; init; }
        public required int N { get; init; }
        public required int Cols { get; init; }
        public required double Min { get; init; }
        public required double Max { get; init; }
        public required double FramesMin { get; init; }
        public required double FramesMax { get; init; }
        public required string Subtitle { get; init; }
        public required string FramesTitle { get; init; }
    }

    private readonly Dictionary<string, SimPanelResult> _simCache = new();
    private int _simBuildVersion;

    /// <summary>三个参数框统一两位小数显示（否则 double 会显示成 0.3600000143 这种长小数）。</summary>
    private void InitSimPanel()
    {
        // 每个框独立一个格式化器；设完格式化器再显式赋初值，刷新显示文本（XAML 里的 Value 被当 float 读成 0.3600000143）
        static Windows.Globalization.NumberFormatting.DecimalFormatter Fmt() => new() { FractionDigits = 2, IsGrouped = false };
        SimPeriodBox.NumberFormatter = Fmt(); SimPeriodBox.Value = SimDemo.Period;
        SimDepthBox.NumberFormatter = Fmt(); SimDepthBox.Value = SimDemo.Depth;
        SimSigmaBox.NumberFormatter = Fmt(); SimSigmaBox.Value = SimDemo.Sigma;
    }

    private void SimOpenButton_Click(object sender, RoutedEventArgs e) => _ = ShowSimPanelAsync();

    private void SimCloseButton_Click(object sender, RoutedEventArgs e) => SimOverlay.Visibility = Visibility.Collapsed;

    private void SimExportButton_Click(object sender, RoutedEventArgs e) => _ = ExportSimAsync();

    private void SimPanelControl_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready || SimOverlay.Visibility != Visibility.Visible) return;
        _ = BuildSimAsync();
    }

    private void SimPanelControl_Click(object sender, RoutedEventArgs e)
    {
        if (!_ready || SimOverlay.Visibility != Visibility.Visible) return;
        _ = BuildSimAsync();
    }

    private void SimParamBox_Changed(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (!_ready || SimOverlay.Visibility != Visibility.Visible) return;
        if (!double.IsFinite(args.NewValue)) return;
        _ = BuildSimAsync();
    }

    private static double SimParam(NumberBox box, double fallback, double min, double max)
    {
        double v = box.Value;
        if (!double.IsFinite(v)) return fallback;
        return Math.Clamp(v, min, max);
    }

    private async Task ShowSimPanelAsync()
    {
        try
        {
            if (_simCache.Count == 0)
                await BuildSimAsync();
            SimOverlay.Visibility = Visibility.Visible;
        }
        catch (Exception ex)
        {
            _statusExtra = $"SIM 面板打开失败：{ex.Message}";
            UpdateStatus();
        }
    }

    private SimPanelResult GetOrBuildSim()
    {
        int modeIdx = Math.Max(0, SimModeCombo.SelectedIndex);
        bool noiseOn = SimNoiseCheck.IsChecked == true;
        double period = SimParam(SimPeriodBox, SimDemo.Period, 0.20, 0.60);
        double depth = SimParam(SimDepthBox, SimDemo.Depth, 0.10, 1.00);
        double sigma = SimParam(SimSigmaBox, SimDemo.Sigma, 0.04, 0.16);
        string key = $"{modeIdx}|{noiseOn}|{period:0.000}|{depth:0.000}|{sigma:0.000}";
        if (_simCache.TryGetValue(key, out var cached)) return cached;

        double noise = noiseOn ? 1000 : 0;
        int n = SimDemo.N;
        double px = SimDemo.Pixel;
        string noiseText = noiseOn ? "；光子散粒噪声 1000 光子，固定种子可复现。" : "。";
        string head = $"合成荧光分辨率靶：视场 {n * px:0.0}×{n * px:0.0} μm，像素 {px} μm，PSF 高斯近似 σ={sigma:0.00} μm，" +
                      $"照明周期 {period:0.00} μm、调制深度 {depth:0.00}，靶上细条纹周期 {SimDemo.StripePeriod} μm（超出宽场截止）";

        SimPanelResult r;
        if (modeIdx == 4)
        {
            var obj1d = new double[n];
            for (int i = 0; i < n; i++) obj1d[i] = 1 + 0.4 * Math.Cos(2 * Math.PI * 46 * i / n);
            var res1 = SimModes.Reconstruct1D(obj1d, n, px, period, depth, sigma, noise: noise);
            var (wMin, wMax) = WindowOf(res1.Widefield, res1.Sim);
            var (fMin1, fMax1) = WindowOf(res1.Images.ToArray());
            r = new SimPanelResult
            {
                Wide = res1.Widefield, Recon = res1.Sim, Frames = res1.Images, Is1D = true, N = n, Cols = 1,
                Min = wMin, Max = wMax, FramesMin = fMin1, FramesMax = fMax1,
                FramesTitle = $"原始采集（单方向 × 3 相位 = {res1.Images.Count} 帧，沿 z 的 1D 条带）",
                Subtitle = $"轴向 z（1D z-SIM，3 帧相移；沿 z 是周期 0.14 μm 的余弦）。{head}{noiseText}宽场与重构用同一灰度窗。",
            };
        }
        else
        {
            double[] obj = SimDemo.BuildObject();
            SimResult res;
            int cols;
            string framesTitle;
            string modeText;
            switch (modeIdx)
            {
                case 1:
                    res = SimReconstruct.Reconstruct(obj, n, px, period, depth, sigma, model: SimModels.Sat, mMax: 2, isat: 0.8, noise: noise);
                    cols = 5;
                    framesTitle = "原始采集（3 方向 × 5 相位 = 15 帧）";
                    modeText = "饱和非线性响应（isat=0.8，取 ±2 级谐波，mMax=2）";
                    break;
                case 2:
                    res = SimModes.Reconstruct3I(obj, n, px, period, depth, sigma, noise: noise);
                    cols = 4;
                    framesTitle = "原始采集（三光束六角晶格 7 帧相移）";
                    modeText = "3I-SIM（三光束六角晶格，沿 x 单向 7 步相移）";
                    break;
                case 3:
                    res = SimModes.ReconstructOS(obj, n, px, period, depth, sigma, noise: noise);
                    cols = 3;
                    framesTitle = "原始采集（单方向 × 3 相位 = 3 帧）";
                    modeText = "OS-SIM 光学切片（单频 3 相位差分，焦外雾 hazeLevel=0.6；不提升横向分辨率）";
                    break;
                default:
                    res = SimReconstruct.Reconstruct(obj, n, px, period, depth, sigma, noise: noise);
                    cols = 3;
                    framesTitle = "原始采集（3 方向 × 3 相位 = 9 帧）";
                    modeText = "线性 2D-SIM（3 方向 × 3 相位）";
                    break;
            }
            var (wMin, wMax) = WindowOf(res.Widefield, res.Sim);
            var (fMin, fMax) = WindowOf(res.Images.ToArray());
            r = new SimPanelResult
            {
                Wide = res.Widefield, Recon = res.Sim, Frames = res.Images, Is1D = false, N = n, Cols = cols,
                Min = wMin, Max = wMax, FramesMin = fMin, FramesMax = fMax,
                FramesTitle = framesTitle,
                Subtitle = $"{modeText}。{head}{noiseText}宽场与重构用同一灰度窗。",
            };
        }
        _simCache[key] = r;
        return r;
    }

    private async Task BuildSimAsync()
    {
        try
        {
            var r = GetOrBuildSim();
            int ver = ++_simBuildVersion;
            var wideBmp = await ToBitmapAsync(RenderWidePng(r));
            var reconBmp = await ToBitmapAsync(RenderReconPng(r));
            var framesBmp = await ToBitmapAsync(RenderFramesPng(r));
            if (ver != _simBuildVersion) return;   // 连点切换时只显示最后一次
            SimWideImage.Source = wideBmp;
            SimReconImage.Source = reconBmp;
            SimFramesImage.Source = framesBmp;
            SimSubtitle.Text = r.Subtitle;
            SimFramesTitle.Text = r.FramesTitle;
        }
        catch (Exception ex)
        {
            _statusExtra = $"SIM 面板刷新失败：{ex.Message}";
            UpdateStatus();
        }
    }

    /// <summary>把宽场 / 重构 / 原始采集三块并排拼成一张图并保存为 PNG。</summary>
    private async Task ExportSimAsync()
    {
        try
        {
            var picker = new FileSavePicker
            {
                SuggestedStartLocation = PickerLocationId.PicturesLibrary,
                SuggestedFileName = $"{SuggestExportBaseName()}-SIM对比",
            };
            InitPicker(picker);
            picker.FileTypeChoices.Add("PNG 图片", new List<string> { ".png" });
            var file = await picker.PickSaveFileAsync();
            if (file is null) return;

            var r = GetOrBuildSim();
            var (wPx, wW, wH) = RenderWide(r);
            var (rPx, rW, rH) = RenderRecon(r);
            var (fPx, fW, fH) = RenderFrames(r);
            const int gap = 12;
            int outW = wW + gap + rW + gap + fW;
            int outH = Math.Max(wH, Math.Max(rH, fH));
            var canvas = new byte[outW * outH * 4];
            for (int i = 0; i < canvas.Length; i += 4) { canvas[i] = 40; canvas[i + 1] = 40; canvas[i + 2] = 40; canvas[i + 3] = 255; }
            Blit(canvas, outW, wPx, wW, wH, 0, 0);
            Blit(canvas, outW, rPx, rW, rH, wW + gap, 0);
            Blit(canvas, outW, fPx, fW, fH, wW + gap + rW + gap, 0);

            byte[] png = PngWriter.EncodeBgra(canvas, outW, outH, outW * 4);
            await FileIO.WriteBytesAsync(file, png);
            _statusExtra = $"已导出 SIM 对比图：{file.Name}（{outW}×{outH}）";
            UpdateStatus();
        }
        catch (Exception ex)
        {
            _statusExtra = $"导出 SIM 对比图失败：{ex.Message}";
            UpdateStatus();
        }
    }

    private static void Blit(byte[] canvas, int canvasW, byte[] src, int srcW, int srcH, int ox, int oy)
    {
        for (int y = 0; y < srcH; y++)
            System.Buffer.BlockCopy(src, y * srcW * 4, canvas, ((oy + y) * canvasW + ox) * 4, srcW * 4);
    }

    // ── 渲染（返回 BGRA 像素 + 尺寸；PNG 编码在外面做，导出时直接复用像素） ──────────

    private static byte[] RenderWidePng(SimPanelResult r) => Encode(RenderWide(r));
    private static byte[] RenderReconPng(SimPanelResult r) => Encode(RenderRecon(r));
    private static byte[] RenderFramesPng(SimPanelResult r) => Encode(RenderFrames(r));

    private static byte[] Encode((byte[] Px, int W, int H) img) => PngWriter.EncodeBgra(img.Px, img.W, img.H, img.W * 4);

    private static (byte[] Px, int W, int H) RenderWide(SimPanelResult r) =>
        r.Is1D ? StripPng(r.Wide, r.N, 3, 72, r.Min, r.Max) : GrayPng(r.Wide, r.N, 3, r.Min, r.Max);

    private static (byte[] Px, int W, int H) RenderRecon(SimPanelResult r) =>
        r.Is1D ? StripPng(r.Recon, r.N, 3, 72, r.Min, r.Max) : GrayPng(r.Recon, r.N, 3, r.Min, r.Max);

    private static (byte[] Px, int W, int H) RenderFrames(SimPanelResult r) =>
        r.Is1D ? StripsStackPng(r.Frames, r.N, 3, 48, 8, r.FramesMin, r.FramesMax)
               : FramesGridPng(r.Frames, r.N, r.Cols, r.FramesMin, r.FramesMax);

    private static (double Min, double Max) WindowOf(params double[][] arrays)
    {
        double min = double.PositiveInfinity, max = double.NegativeInfinity;
        foreach (var a in arrays)
            foreach (double v in a)
            {
                if (!double.IsFinite(v)) continue;
                if (v < min) min = v;
                if (v > max) max = v;
            }
        if (!double.IsFinite(min) || !double.IsFinite(max)) return (0, 1);
        if (max - min < 1e-12) max = min + 1;
        return (min, max);
    }

    private static byte Gray(double v, double min, double max)
    {
        double t = (v - min) / Math.Max(1e-12, max - min);
        return (byte)Math.Clamp(Math.Round(t * 255.0), 0, 255);
    }

    /// <summary>把 N×N 的模拟量画成灰度 BGRA，按 upscale 倍最近邻放大后编码为 PNG。</summary>
    private static (byte[] Px, int W, int H) GrayPng(double[] data, int n, int upscale, double min, double max)
    {
        int outN = n * upscale;
        var px = new byte[outN * outN * 4];
        for (int y = 0; y < outN; y++)
        {
            int sy = y / upscale;
            for (int x = 0; x < outN; x++)
            {
                int sx = x / upscale;
                byte g = Gray(data[sy * n + sx], min, max);
                int o = (y * outN + x) * 4;
                px[o] = g; px[o + 1] = g; px[o + 2] = g; px[o + 3] = 255;
            }
        }
        return (px, outN, outN);
    }

    /// <summary>把长度 N 的一维数组画成一条等高的横向条带（高度 heightPx）。</summary>
    private static (byte[] Px, int W, int H) StripPng(double[] data, int n, int upscaleW, int heightPx, double min, double max)
    {
        int outW = n * upscaleW;
        var px = new byte[outW * heightPx * 4];
        for (int y = 0; y < heightPx; y++)
            for (int x = 0; x < outW; x++)
            {
                byte g = Gray(data[x / upscaleW], min, max);
                int o = (y * outW + x) * 4;
                px[o] = g; px[o + 1] = g; px[o + 2] = g; px[o + 3] = 255;
            }
        return (px, outW, heightPx);
    }

    /// <summary>把多条一维条带竖直叠起来，条带间留 gap 像素深灰间隔。</summary>
    private static (byte[] Px, int W, int H) StripsStackPng(IReadOnlyList<double[]> strips, int n, int upscaleW, int heightPx, int gap, double min, double max)
    {
        int outW = n * upscaleW;
        int count = Math.Max(1, strips.Count);
        int outH = count * heightPx + (count - 1) * gap;
        var px = new byte[outW * outH * 4];
        for (int i = 0; i < px.Length; i += 4) { px[i] = 40; px[i + 1] = 40; px[i + 2] = 40; px[i + 3] = 255; }
        for (int s = 0; s < strips.Count; s++)
        {
            var d = strips[s];
            int oy = s * (heightPx + gap);
            for (int y = 0; y < heightPx; y++)
                for (int x = 0; x < outW; x++)
                {
                    byte g = Gray(d[x / upscaleW], min, max);
                    int o = ((oy + y) * outW + x) * 4;
                    px[o] = g; px[o + 1] = g; px[o + 2] = g; px[o + 3] = 255;
                }
        }
        return (px, outW, outH);
    }

    /// <summary>把原始采集帧排成每行 cols 帧的网格，帧间留 4 px 深灰间隔。</summary>
    private static (byte[] Px, int W, int H) FramesGridPng(IReadOnlyList<double[]> frames, int n, int cols, double min, double max)
    {
        const int gap = 4;
        int count = frames.Count;
        int rows = Math.Max(1, (count + cols - 1) / cols);
        int outW = cols * n + (cols - 1) * gap;
        int outH = rows * n + (rows - 1) * gap;
        var px = new byte[outW * outH * 4];
        for (int i = 0; i < px.Length; i += 4) { px[i] = 40; px[i + 1] = 40; px[i + 2] = 40; px[i + 3] = 255; }
        for (int f = 0; f < count; f++)
        {
            int r = f / cols, c = f % cols;
            int ox = c * (n + gap), oy = r * (n + gap);
            var img = frames[f];
            for (int y = 0; y < n; y++)
                for (int x = 0; x < n; x++)
                {
                    byte g = Gray(img[y * n + x], min, max);
                    int o = ((oy + y) * outW + (ox + x)) * 4;
                    px[o] = g; px[o + 1] = g; px[o + 2] = g; px[o + 3] = 255;
                }
        }
        return (px, outW, outH);
    }

    private static async Task<BitmapImage> ToBitmapAsync(byte[] png)
    {
        var ras = new InMemoryRandomAccessStream();
        using (var dw = new DataWriter(ras))
        {
            dw.WriteBytes(png);
            await dw.StoreAsync();
            await dw.FlushAsync();
            dw.DetachStream();
        }
        ras.Seek(0);
        var bmp = new BitmapImage();
        await bmp.SetSourceAsync(ras);
        return bmp;
    }
}
