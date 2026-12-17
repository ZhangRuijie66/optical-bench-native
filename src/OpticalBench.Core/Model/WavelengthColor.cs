using OpticalBench.Core.Theme;

namespace OpticalBench.Core.Model;

/// <summary>optics.js 的 wlToColor 移植：可见光波长（nm）→ 近似显示颜色。</summary>
public static class WavelengthColor
{
    /// <summary>返回 #RRGGBB 字符串；越界（&lt;380 或 &gt;750 nm）返回 #888888。</summary>
    public static string ToHex(double wlNm)
    {
        if (wlNm < 380 || wlNm > 750) return "#888888";

        double r = 0, g = 0, b = 0;
        if (wlNm < 440) { r = -(wlNm - 440) / 60; b = 1; }
        else if (wlNm < 490) { g = (wlNm - 440) / 50; b = 1; }
        else if (wlNm < 510) { g = 1; b = -(wlNm - 510) / 20; }
        else if (wlNm < 580) { r = (wlNm - 510) / 70; g = 1; }
        else if (wlNm < 645) { r = 1; g = -(wlNm - 645) / 65; }
        else { r = 1; }

        // JS Math.round(v) 对正数等价于 floor(v + 0.5)；C# Math.Round 默认 banker's，故显式 floor
        string ToByte(double v) =>
            ((int)Math.Floor(255d * Math.Pow(Math.Clamp(v, 0d, 1d), 0.8) + 0.5d))
            .ToString("x2");
        return $"#{ToByte(r)}{ToByte(g)}{ToByte(b)}";
    }

    /// <summary>把波长映射为场景色（sRGB 0..1，与 Theme.SceneColor.FromHex 一致）。</summary>
    public static SceneColor ToSceneColor(double wlNm) => SceneColor.FromHex(ToHex(wlNm));
}
