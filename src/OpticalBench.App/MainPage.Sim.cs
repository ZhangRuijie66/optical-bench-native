using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media.Imaging;
using OpticalBench.Core.Sim;
using OpticalBench.Render;
using Windows.Storage.Streams;

namespace OpticalBench.App;

/// <summary>
/// SIM 重构演示面板：把合成分辨率靶的宽场对照、9 帧原始采集与线性 2D-SIM 重构结果并排显示。
/// 数值计算在 <see cref="SimDemo"/> / <see cref="SimReconstruct"/>，这里只负责把结果转成 PNG 并显示。
/// </summary>
public sealed partial class MainPage
{
    private bool _simBuilt;

    private void SimOpenButton_Click(object sender, RoutedEventArgs e) => _ = ShowSimPanelAsync();

    private void SimCloseButton_Click(object sender, RoutedEventArgs e) => SimOverlay.Visibility = Visibility.Collapsed;

    private async Task ShowSimPanelAsync()
    {
        try
        {
            if (!_simBuilt)
            {
                var res = SimDemo.Run();
                var (min, max) = WindowOf(res.Widefield, res.Sim);
                var (fMin, fMax) = WindowOf(res.Images.Select(a => a).ToArray());

                SimWideImage.Source = await ToBitmapAsync(GrayPng(res.Widefield, res.N, 3, min, max));
                SimReconImage.Source = await ToBitmapAsync(GrayPng(res.Sim, res.N, 3, min, max));
                SimFramesImage.Source = await ToBitmapAsync(FramesGridPng(res.Images, res.N, fMin, fMax));

                SimSubtitle.Text =
                    $"合成荧光分辨率靶：视场 {res.N * SimDemo.Pixel:0.0}×{res.N * SimDemo.Pixel:0.0} μm，像素 {SimDemo.Pixel} μm，" +
                    $"PSF 高斯近似 σ={SimDemo.Sigma} μm，照明周期 {SimDemo.Period} μm、调制深度 {SimDemo.Depth}；" +
                    $"靶上细条纹周期 {SimDemo.StripePeriod} μm（超出宽场截止）。宽场与重构用同一灰度窗，可直接对比。";
                _simBuilt = true;
            }
            SimOverlay.Visibility = Visibility.Visible;
        }
        catch (Exception ex)
        {
            _statusExtra = $"SIM 面板打开失败：{ex.Message}";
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

    /// <summary>9 帧原始采集排成 3×3（行 = 方向、列 = 相位），帧间留 4 px 深灰间隔。</summary>
    private static byte[] FramesGridPng(IReadOnlyList<double[]> frames, int n, double min, double max)
    {
        const int gap = 4;
        int outN = n * 3 + gap * 2;
        var px = new byte[outN * outN * 4];
        for (int i = 0; i < px.Length; i += 4) { px[i] = 40; px[i + 1] = 40; px[i + 2] = 40; px[i + 3] = 255; }
        double range = Math.Max(1e-12, max - min);
        for (int f = 0; f < frames.Count && f < 9; f++)
        {
            int r = f / 3, c = f % 3;
            int ox = c * (n + gap), oy = r * (n + gap);
            var img = frames[f];
            for (int y = 0; y < n; y++)
                for (int x = 0; x < n; x++)
                {
                    double v = (img[y * n + x] - min) / range;
                    byte g = (byte)Math.Clamp(Math.Round(v * 255.0), 0, 255);
                    int o = ((oy + y) * outN + (ox + x)) * 4;
                    px[o] = g; px[o + 1] = g; px[o + 2] = g; px[o + 3] = 255;
                }
        }
        return PngWriter.EncodeBgra(px, outN, outN, outN * 4);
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
