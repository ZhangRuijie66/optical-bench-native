using OpticalBench.Core.Model;

namespace OpticalBench.Core.Assembly;

/// <summary>
/// 波长→颜色跟随（app.js:1717-1721 的 setProp 分支）：
/// 改激光波长（laser/diverging 的 <c>wavelength</c>）或荧光样品发射波长（<c>emWL</c>）后，<c>color</c> 自动跟随。
/// </summary>
public static class ColorFollow
{
    /// <summary>
    /// 按波长重新计算并写入 <c>color</c>：
    /// 荧光样品（fluorophore）读 <c>emWL</c>（默认 550）；带 <c>wavelength</c> 字段的光源（laser 等）读 <c>wavelength</c>。
    /// 其它元件（颜色固定，如 collimated/point 的 <c>#e6a700</c>）不做改动。
    /// </summary>
    public static void Apply(OpticalElement el)
    {
        ArgumentNullException.ThrowIfNull(el);

        if (el.Type == ElementType.Fluorophore)
        {
            var emWl = el.GetDouble("emWL", 550d);
            el.Params.Set("color", WavelengthColor.ToHex(emWl));
            return;
        }

        if (el.Params.Contains("wavelength"))
        {
            var wl = el.GetDouble("wavelength", 650d);
            el.Params.Set("color", WavelengthColor.ToHex(wl));
        }
    }
}
