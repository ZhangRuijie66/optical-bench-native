namespace OpticalBench.Core.Patterns;

/// <summary>
/// 荧光样品的空间图案位图（灰度，0..255）。与网站 `el._bitmap = {w, h, data}` 一一对应：
/// 界面/几何层生成，引擎追迹时按样品局部坐标采样。
/// </summary>
public sealed class PatternBitmap
{
    public required int Width { get; init; }
    public required int Height { get; init; }

    /// <summary>行优先灰度数据，长度 = Width × Height，取值 0..255。</summary>
    public required byte[] Data { get; init; }

    public static PatternBitmap Create(int width, int height)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        return new PatternBitmap { Width = width, Height = height, Data = new byte[width * height] };
    }
}

/// <summary>
/// 图案采样。严格复刻 `optics.js` 的 <c>patternAt</c>：
/// uniform（或无位图）恒为 1；否则按最近邻取样，v 轴向上（位图第 0 行在样品上沿）。
/// </summary>
public static class PatternSampler
{
    /// <param name="bitmap">位图，可为 null（等价于均匀）</param>
    /// <param name="pattern">图案名；<c>"uniform"</c> 或 null 时恒返回 1</param>
    /// <param name="u">样品局部坐标 u（mm，沿元件局部 X/宽轴）</param>
    /// <param name="v">样品局部坐标 v（mm，沿元件局部 Y/高轴）</param>
    /// <param name="width">样品宽（mm）</param>
    /// <param name="height">样品高（mm）</param>
    /// <returns>相对荧光亮度 0..1</returns>
    public static double Sample(PatternBitmap? bitmap, string? pattern, double u, double v, double width, double height)
    {
        if (string.IsNullOrEmpty(pattern) || pattern == "uniform") return 1.0;
        if (bitmap is null) return 1.0;
        if (width <= 0 || height <= 0) return 1.0;

        // 与 JS 的 Math.round 一致（四舍五入、.5 进位），不用 .NET 默认的 banker's rounding
        var x = (int)Math.Floor((u / width + 0.5) * (bitmap.Width - 1) + 0.5);
        var y = (int)Math.Floor((0.5 - v / height) * (bitmap.Height - 1) + 0.5);
        x = Math.Clamp(x, 0, bitmap.Width - 1);
        y = Math.Clamp(y, 0, bitmap.Height - 1);
        return bitmap.Data[y * bitmap.Width + x] / 255.0;
    }
}
