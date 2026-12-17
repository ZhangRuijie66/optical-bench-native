using OpticalBench.Core.Model;

namespace OpticalBench.Core.Patterns;

/// <summary>
/// 128×128 灰度图案生成，逐条端口自 <c>js/patterns.js</c>（荧光样品）
/// 与 <c>js/app.js:grating</c>/<c>optics.js:gratingT</c>（结构光栅贴图）。
/// 同一份位图同时供渲染贴图与追迹采样使用。
/// </summary>
public static class PatternFactory
{
    public const int Size = 128;

    public const string DefaultText = "PKU";

    /// <summary>生成一种荧光样品图案（黑白 0/255，snowflakePlate 含 0x55 灰阶扇区）。</summary>
    public static PatternBitmap Generate(string? pattern, int patternPeriod = 4,
        double widthMm = 40, string? text = null)
    {
        var data = new byte[Size * Size];
        var p = string.IsNullOrEmpty(pattern) ? "uniform" : pattern;
        double w = widthMm > 0 ? widthMm : 40;
        double per = Math.Max(2, patternPeriod * (Size / w));
        const double cx = Size / 2.0, cy = Size / 2.0;

        switch (p)
        {
            case "stripes":
            {
                int step = Math.Max(1, (int)Math.Round(per));
                for (int x = 0; x < Size; x += step)
                    FillRect(data, x, 0, Math.Max(1, step / 2), Size, 255);
                break;
            }
            case "checker":
            {
                int step = Math.Max(1, (int)Math.Round(per));
                for (int i = 0; i * step < Size; i++)
                    for (int j = 0; j * step < Size; j++)
                        if ((i + j) % 2 == 0) FillRect(data, i * step, j * step, step, step, 255);
                break;
            }
            case "rings":
            {
                for (double r = Size; r > 0; r -= per)
                {
                    FillCircle(data, cx, cy, r, 255);
                    FillCircle(data, cx, cy, Math.Max(0, r - per / 2), 0);
                }
                break;
            }
            case "star":
            {
                int n = Math.Max(4, (int)Math.Round((double)(patternPeriod == 0 ? 12 : patternPeriod)));
                for (int k = 0; k < n; k++)
                {
                    double a0 = 2 * Math.PI * k / n;
                    double a1 = a0 + Math.PI / n;
                    FillPolygon(data,
                    [
                        new Vector2D(cx, cy),
                        new Vector2D(cx + Size * Math.Cos(a0), cy + Size * Math.Sin(a0)),
                        new Vector2D(cx + Size * Math.Cos(a1), cy + Size * Math.Sin(a1)),
                    ], 255);
                }
                break;
            }
            case "dots":
            {
                int step = Math.Max(1, (int)Math.Round(per));
                for (int i = 0; i * step < Size; i++)
                    for (int j = 0; j * step < Size; j++)
                        FillCircle(data, (i + 0.5) * step, (j + 0.5) * step, step * 0.3, 255);
                break;
            }
            case "snowflake":
            {
                double R = Size * 0.46;
                int n = Math.Clamp((int)Math.Round((double)(patternPeriod == 0 ? 4 : patternPeriod)), 1, 8);
                void Seg(double x, double y, double ang, double len, double width)
                    => StrokeLine(data, x, y, x + len * Math.Cos(ang), y + len * Math.Sin(ang), width, 255);

                for (int k = 0; k < 6; k++)
                {
                    double a = k * Math.PI / 3;
                    Seg(cx, cy, a, R, 3.2);
                    for (int i = 1; i <= n; i++)
                    {
                        double rr = R * i / (n + 1);
                        double L = (R - rr) * 0.55;
                        double px = cx + rr * Math.Cos(a), py = cy + rr * Math.Sin(a);
                        foreach (int s in new[] { 1, -1 })
                        {
                            double b = a + s * Math.PI / 3;
                            Seg(px, py, b, L, 2.2);
                            if (L > 10)
                            {
                                double mx = px + L * 0.55 * Math.Cos(b), my = py + L * 0.55 * Math.Sin(b);
                                Seg(mx, my, b + s * Math.PI / 3, L * 0.35, 1.6);
                                Seg(mx, my, b - s * Math.PI / 3, L * 0.35, 1.6);
                            }
                        }
                    }
                }
                break;
            }
            case "snowflakePlate":
            {
                double R = Size * 0.45;
                for (int k = 0; k < 6; k++)
                {
                    double a0 = k * Math.PI / 3 - Math.PI / 6, a1 = a0 + Math.PI / 3;
                    FillPolygon(data,
                    [
                        new Vector2D(cx, cy),
                        new Vector2D(cx + R * Math.Cos(a0), cy + R * Math.Sin(a0)),
                        new Vector2D(cx + R * Math.Cos(a1), cy + R * Math.Sin(a1)),
                    ], k % 2 == 0 ? (byte)255 : (byte)85);
                }
                var hex = new Vector2D[6];
                for (int k = 0; k < 6; k++)
                {
                    double a = k * Math.PI / 3;
                    hex[k] = new Vector2D(cx + R * 0.28 * Math.Cos(a), cy + R * 0.28 * Math.Sin(a));
                }
                FillPolygon(data, hex, 255);
                for (int k = 0; k < 6; k++)
                {
                    double a = k * Math.PI / 3;
                    double x0 = cx + R * Math.Cos(a), y0 = cy + R * Math.Sin(a);
                    foreach (int s in new[] { 1, -1 })
                        StrokeLine(data, x0, y0,
                            x0 + R * 0.2 * Math.Cos(a + s * Math.PI / 3),
                            y0 + R * 0.2 * Math.Sin(a + s * Math.PI / 3), 2.4, 255);
                }
                break;
            }
            case "text":
            {
                var glyphs = string.IsNullOrEmpty(text) ? DefaultText : text;
                DrawText(data, glyphs, (int)cx, (int)cy);
                break;
            }
            default: // uniform
                Array.Fill(data, (byte)255);
                break;
        }

        return new PatternBitmap { Width = Size, Height = Size, Data = data };
    }

    /// <summary>
    /// 结构光栅贴图：stripes = 1−m+m·½(1+cos(2πu/Λ+φ))；
    /// hex = 1−m+(m/6)·Σcos(2π(u·cosθ+v·sinθ)/Λ+φ)，θ∈{0°,120°,240°}。
    /// 像素坐标 u=(x/(S−1)−0.5)·w，v=(0.5−y/(S−1))·h，与 app.js:380-398 一致。
    /// </summary>
    public static PatternBitmap Grating(double period = 3, double depth = 1, double phaseDeg = 0,
        double widthMm = 40, double heightMm = 40, bool hex = false)
    {
        var data = new byte[Size * Size];
        double L = Math.Max(1e-4, period);
        double m = Math.Clamp(depth, 0, 1);
        double phi = phaseDeg * Math.PI / 180;
        double w = widthMm > 0 ? widthMm : 40;
        double h = heightMm > 0 ? heightMm : 40;

        for (int y = 0; y < Size; y++)
            for (int x = 0; x < Size; x++)
            {
                double u = (x / (double)(Size - 1) - 0.5) * w;
                double v = (0.5 - y / (double)(Size - 1)) * h;
                double t;
                if (hex)
                {
                    double sum = 0;
                    foreach (int d in new[] { 0, 120, 240 })
                    {
                        double a = d * Math.PI / 180;
                        sum += Math.Cos(2 * Math.PI * (u * Math.Cos(a) + v * Math.Sin(a)) / L + phi);
                    }
                    t = Math.Clamp(1 - m + m / 6 * sum, 0, 1);
                }
                else
                {
                    t = 1 - m + m * 0.5 * (1 + Math.Cos(2 * Math.PI * u / L + phi));
                }
                data[y * Size + x] = (byte)Math.Clamp((int)Math.Round(255 * t), 0, 255);
            }
        return new PatternBitmap { Width = Size, Height = Size, Data = data };
    }

    private readonly record struct Vector2D(double X, double Y);

    private static void FillRect(byte[] data, int x0, int y0, int w, int h, byte value)
    {
        for (int y = Math.Max(0, y0); y < Math.Min(Size, y0 + h); y++)
            for (int x = Math.Max(0, x0); x < Math.Min(Size, x0 + w); x++)
                data[y * Size + x] = value;
    }

    private static void FillCircle(byte[] data, double cx, double cy, double radius, byte value)
    {
        if (radius <= 0) return;
        int x0 = Math.Max(0, (int)Math.Floor(cx - radius)), x1 = Math.Min(Size - 1, (int)Math.Ceiling(cx + radius));
        int y0 = Math.Max(0, (int)Math.Floor(cy - radius)), y1 = Math.Min(Size - 1, (int)Math.Ceiling(cy + radius));
        double r2 = radius * radius;
        for (int y = y0; y <= y1; y++)
            for (int x = x0; x <= x1; x++)
            {
                double dx = x - cx, dy = y - cy;
                if (dx * dx + dy * dy <= r2) data[y * Size + x] = value;
            }
    }

    private static void StrokeLine(byte[] data, double x0, double y0, double x1, double y1, double width, byte value)
    {
        double dx = x1 - x0, dy = y1 - y0;
        double len2 = dx * dx + dy * dy;
        int ix0 = Math.Max(0, (int)Math.Floor(Math.Min(x0, x1) - width));
        int ix1 = Math.Min(Size - 1, (int)Math.Ceiling(Math.Max(x0, x1) + width));
        int iy0 = Math.Max(0, (int)Math.Floor(Math.Min(y0, y1) - width));
        int iy1 = Math.Min(Size - 1, (int)Math.Ceiling(Math.Max(y0, y1) + width));
        double half = width * 0.5, half2 = half * half;
        for (int y = iy0; y <= iy1; y++)
            for (int x = ix0; x <= ix1; x++)
            {
                double t = len2 < 1e-9 ? 0 : Math.Clamp(((x - x0) * dx + (y - y0) * dy) / len2, 0, 1);
                double px = x0 + t * dx, py = y0 + t * dy;
                double ex = x - px, ey = y - py;
                if (ex * ex + ey * ey <= half2) data[y * Size + x] = value;
            }
    }

    private static void FillPolygon(byte[] data, IReadOnlyList<Vector2D> pts, byte value)
    {
        if (pts.Count < 3) return;
        double minY = pts.Min(p => p.Y), maxY = pts.Max(p => p.Y);
        int yStart = Math.Max(0, (int)Math.Floor(minY)), yEnd = Math.Min(Size - 1, (int)Math.Ceiling(maxY));
        for (int y = yStart; y <= yEnd; y++)
        {
            var xs = new List<double>();
            for (int i = 0; i < pts.Count; i++)
            {
                var a = pts[i]; var b = pts[(i + 1) % pts.Count];
                if ((a.Y <= y && b.Y > y) || (b.Y <= y && a.Y > y))
                    xs.Add(a.X + (y - a.Y) * (b.X - a.X) / (b.Y - a.Y));
            }
            xs.Sort();
            for (int i = 0; i + 1 < xs.Count; i += 2)
            {
                int x0 = Math.Max(0, (int)Math.Ceiling(xs[i]));
                int x1 = Math.Min(Size - 1, (int)Math.Floor(xs[i + 1]));
                for (int x = x0; x <= x1; x++) data[y * Size + x] = value;
            }
        }
    }

    // 5×7 点阵字模（大写字母 + 数字），用于无字体依赖的 text 图案。
    private static readonly Dictionary<char, string[]> Font = new()
    {
        ['A'] = ["01110", "10001", "10001", "11111", "10001", "10001", "10001"],
        ['B'] = ["11110", "10001", "10001", "11110", "10001", "10001", "11110"],
        ['C'] = ["01111", "10000", "10000", "10000", "10000", "10000", "01111"],
        ['D'] = ["11110", "10001", "10001", "10001", "10001", "10001", "11110"],
        ['E'] = ["11111", "10000", "10000", "11110", "10000", "10000", "11111"],
        ['F'] = ["11111", "10000", "10000", "11110", "10000", "10000", "10000"],
        ['G'] = ["01111", "10000", "10000", "10111", "10001", "10001", "01111"],
        ['H'] = ["10001", "10001", "10001", "11111", "10001", "10001", "10001"],
        ['I'] = ["11111", "00100", "00100", "00100", "00100", "00100", "11111"],
        ['J'] = ["00111", "00010", "00010", "00010", "10010", "10010", "01100"],
        ['K'] = ["10001", "10010", "10100", "11000", "10100", "10010", "10001"],
        ['L'] = ["10000", "10000", "10000", "10000", "10000", "10000", "11111"],
        ['M'] = ["10001", "11011", "10101", "10101", "10001", "10001", "10001"],
        ['N'] = ["10001", "11001", "10101", "10011", "10001", "10001", "10001"],
        ['O'] = ["01110", "10001", "10001", "10001", "10001", "10001", "01110"],
        ['P'] = ["11110", "10001", "10001", "11110", "10000", "10000", "10000"],
        ['Q'] = ["01110", "10001", "10001", "10001", "10101", "10010", "01101"],
        ['R'] = ["11110", "10001", "10001", "11110", "10100", "10010", "10001"],
        ['S'] = ["01111", "10000", "10000", "01110", "00001", "00001", "11110"],
        ['T'] = ["11111", "00100", "00100", "00100", "00100", "00100", "00100"],
        ['U'] = ["10001", "10001", "10001", "10001", "10001", "10001", "01110"],
        ['V'] = ["10001", "10001", "10001", "10001", "10001", "01010", "00100"],
        ['W'] = ["10001", "10001", "10001", "10101", "10101", "11011", "10001"],
        ['X'] = ["10001", "10001", "01010", "00100", "01010", "10001", "10001"],
        ['Y'] = ["10001", "10001", "01010", "00100", "00100", "00100", "00100"],
        ['Z'] = ["11111", "00001", "00010", "00100", "01000", "10000", "11111"],
        ['0'] = ["01110", "10001", "10011", "10101", "11001", "10001", "01110"],
        ['1'] = ["00100", "01100", "00100", "00100", "00100", "00100", "01110"],
        ['2'] = ["01110", "10001", "00001", "00010", "00100", "01000", "11111"],
        ['3'] = ["11110", "00001", "00001", "01110", "00001", "00001", "11110"],
        ['4'] = ["00010", "00110", "01010", "10010", "11111", "00010", "00010"],
        ['5'] = ["11111", "10000", "10000", "11110", "00001", "00001", "11110"],
        ['6'] = ["01110", "10000", "10000", "11110", "10001", "10001", "01110"],
        ['7'] = ["11111", "00001", "00010", "00100", "01000", "01000", "01000"],
        ['8'] = ["01110", "10001", "10001", "01110", "10001", "10001", "01110"],
        ['9'] = ["01110", "10001", "10001", "01111", "00001", "00001", "01110"],
    };

    private static void DrawText(byte[] data, string text, int cx, int cy)
    {
        const int scale = 7; // 7 行 × 7 px ≈ bold 54px 的视觉高度
        int advance = 6 * scale;
        int total = text.Length * advance - scale;
        int startX = cx - total / 2, startY = cy - (7 * scale) / 2;
        foreach (char raw in text)
        {
            var ch = char.ToUpperInvariant(raw);
            if (Font.TryGetValue(ch, out var rows))
                for (int row = 0; row < rows.Length; row++)
                    for (int col = 0; col < rows[row].Length; col++)
                        if (rows[row][col] == '1')
                            FillRect(data, startX + col * scale, startY + row * scale, scale, scale, 255);
            startX += advance;
        }
    }
}

/// <summary>按元件 id 绑定贴图：荧光样品用图案位图，结构光栅用条纹/六角贴图。</summary>
public static class PatternBinder
{
    public static Dictionary<string, PatternBitmap> Build(Scene scene)
    {
        ArgumentNullException.ThrowIfNull(scene);
        var result = new Dictionary<string, PatternBitmap>(StringComparer.Ordinal);
        foreach (var el in scene.Elements)
        {
            if (!el.Visible) continue;
            switch (el.Type)
            {
                case ElementType.Fluorophore:
                    result[el.Id] = PatternFactory.Generate(
                        el.GetString("pattern", "uniform"),
                        el.GetInt("patternPeriod", 4),
                        el.GetDouble("width", 40),
                        el.GetString("patternText", PatternFactory.DefaultText));
                    break;
                case ElementType.Grating:
                    result[el.Id] = PatternFactory.Grating(
                        el.GetDouble("period", 3),
                        el.GetDouble("depth", 1),
                        el.GetDouble("phase", 0),
                        el.GetDouble("width", 40),
                        el.GetDouble("height", 40),
                        string.Equals(el.GetString("pattern", "stripes"), "hex", StringComparison.Ordinal));
                    break;
            }
        }
        return result;
    }
}
