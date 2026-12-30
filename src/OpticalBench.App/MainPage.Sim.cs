using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using OpticalBench.Core.Sim;
using OpticalBench.Render;
using Windows.Storage.Streams;

namespace OpticalBench.App;

/// <summary>
/// SIM 重构演示面板：把合成分辨率靶的宽场对照、原始采集帧与 SIM 重构结果并排显示。
/// 支持四种模式（线性 2D-SIM / 饱和非线性 mMax=2 / 3I 六角 7 帧 / OS-SIM 切片）与散粒噪声开关；
/// 数值计算在 <see cref="SimReconstruct"/> / <see cref="SimModes"/> / <see cref="SimDemo"/>，这里只负责转 PNG 并显示。
/// </summary>
public sealed partial class MainPage
{
    private readonly Dictionary<string, (byte[] Wide, byte[] Recon, byte[] Frames, string Subtitle, string FramesTitle)> _simCache = new();
    private int _simBuildVersion;

    private void SimOpenButton_Click(object sender, RoutedEventArgs e) => _ = ShowSimPanelAsync();

    private void SimCloseButton_Click(object sender, RoutedEventArgs e) => SimOverlay.Visibility = Visibility.Collapsed;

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

    private async Task BuildSimAsync()
    {
        try
        {
            int modeIdx = Math.Max(0, SimModeCombo.SelectedIndex);
            bool noiseOn = SimNoiseCheck.IsChecked == true;
            string key = $"{modeIdx}|{noiseOn}";
            if (!_simCache.TryGetValue(key, out var entry))
            {
                double noise = noiseOn ? 1000 : 0;
                double[] obj = SimDemo.BuildObject();
                int n = SimDemo.N;
                double px = SimDemo.Pixel, period = SimDemo.Period, depth = SimDemo.Depth, sigma = SimDemo.Sigma;

                SimResult res;
                int cols;
                string framesTitle;
                string modeText;
                switch (modeIdx)
                {
                    case 1:
                        res = SimReconstruct.Reconstruct(obj, n, px, period, depth, sigma,
                            model: SimModels.Sat, mMax: 2, isat: 0.8, noise: noise);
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

                var (min, max) = WindowOf(res.Widefield, res.Sim);
                var (fMin, fMax) = WindowOf(res.Images.ToArray());
                byte[] wide = GrayPng(res.Widefield, n, 3, min, max);
                byte[] recon = GrayPng(res.Sim, n, 3, min, max);
                byte[] frames = FramesGridPng(res.Images, n, cols, fMin, fMax);
                string subtitle =
                    $"{modeText}。合成荧光分辨率靶：视场 {n * px:0.0}×{n * px:0.0} μm，像素 {px} μm，PSF 高斯近似 σ={sigma} μm，" +
                    $"照明周期 {period} μm、调制深度 {depth}，靶上细条纹周期 {SimDemo.StripePeriod} μm（超出宽场截止）" +
                    (noiseOn ? "；光子散粒噪声 1000 光子，固定种子可复现。" : "。") +
                    "宽场与重构用同一灰度窗。";
                entry = (wide, recon, frames, subtitle, framesTitle);
                _simCache[key] = entry;
            }

            int ver = ++_simBuildVersion;
            var wideBmp = await ToBitmapAsync(entry.Wide);
            var reconBmp = await ToBitmapAsync(entry.Recon);
            var framesBmp = await ToBitmapAsync(entry.Frames);
            if (ver != _simBuildVersion) return;   // 连点切换时只显示最后一次
            SimWideImage.Source = wideBmp;
            SimReconImage.Source = reconBmp;
            SimFramesImage.Source = framesBmp;
            SimSubtitle.Text = entry.Subtitle;
            SimFramesTitle.Text = entry.FramesTitle;
        }
        catch (Exception ex)
        {
            _statusExtra = $"SIM 面板刷新失败：{ex.Message}";
            UpdateStatus();
        }
    }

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

    /// <summary>把 N×N 的模拟量画成灰度 BGRA，按 upscale 倍最近邻放大后编码为 PNG。</summary>
    private static byte[] GrayPng(double[] data, int n, int upscale, double min, double max)
    {
        int outN = n * upscale;
        var px = new byte[outN * outN * 4];
        double range = Math.Max(1e-12, max - min);
        for (int y = 0; y < outN; y++)
        {
            int sy = y / upscale;
            for (int x = 0; x < outN; x++)
            {
                int sx = x / upscale;
                double v = (data[sy * n + sx] - min) / range;
                byte g = (byte)Math.Clamp(Math.Round(v * 255.0), 0, 255);
                int o = (y * outN + x) * 4;
                px[o] = g; px[o + 1] = g; px[o + 2] = g; px[o + 3] = 255;
            }
        }
        return PngWriter.EncodeBgra(px, outN, outN, outN * 4);
    }

    /// <summary>把原始采集帧排成每行 cols 帧的网格，帧间留 4 px 深灰间隔。</summary>
    private static byte[] FramesGridPng(IReadOnlyList<double[]> frames, int n, int cols, double min, double max)
    {
        const int gap = 4;
        int count = frames.Count;
        int rows = Math.Max(1, (count + cols - 1) / cols);
        int outW = cols * n + (cols - 1) * gap;
        int outH = rows * n + (rows - 1) * gap;
        var px = new byte[outW * outH * 4];
        for (int i = 0; i < px.Length; i += 4) { px[i] = 40; px[i + 1] = 40; px[i + 2] = 40; px[i + 3] = 255; }
        double range = Math.Max(1e-12, max - min);
        for (int f = 0; f < count; f++)
        {
            int r = f / cols, c = f % cols;
            int ox = c * (n + gap), oy = r * (n + gap);
            var img = frames[f];
            for (int y = 0; y < n; y++)
                for (int x = 0; x < n; x++)
                {
                    double v = (img[y * n + x] - min) / range;
                    byte g = (byte)Math.Clamp(Math.Round(v * 255.0), 0, 255);
                    int o = ((oy + y) * outW + (ox + x)) * 4;
                    px[o] = g; px[o + 1] = g; px[o + 2] = g; px[o + 3] = 255;
                }
        }
        return PngWriter.EncodeBgra(px, outW, outH, outW * 4);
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
