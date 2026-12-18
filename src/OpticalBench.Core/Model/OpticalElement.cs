using System.Numerics;

namespace OpticalBench.Core.Model;

/// <summary>
/// 一个光路元件。Pos 单位为 mm（世界坐标，台面为 XY 平面、Z 朝上）；
/// Yaw / Pitch / Roll 单位为度，旋转次序 R = Rz(yaw)·Ry(pitch)·Rx(roll)。
/// </summary>
public sealed class OpticalElement
{
    public string Id { get; set; } = string.Empty;
    public ElementType Type { get; set; }
    public string Name { get; set; } = string.Empty;
    public Vector3 Pos { get; set; }
    public double Yaw { get; set; }
    public double Pitch { get; set; }
    public double Roll { get; set; }
    public bool Visible { get; set; } = true;

    /// <summary>
    /// 是否“面朝基准”姿态。网站 <c>faceBase !== false</c> 时局部 X→世界+Y、局部 Y→世界+Z、
    /// 局部 Z→世界+X；棱镜为 false（identity 时局部 Z 是拉伸轴）。默认 true。
    /// </summary>
    public bool FaceBase { get; set; } = true;

    /// <summary>参数集合（含 mount / post / stage / tube 等结构件字段）。</summary>
    public ParamBag Params { get; set; } = new();

    /// <summary>
    /// 装在哪个镜架零件上（<see cref="PartKind.Mount"/>）；null = 还没装上镜架，单独摆在桌面上。
    /// 只有装进镜架、且镜架装在接杆上之后，这个光学件才参与光路追迹。
    /// </summary>
    public string? MountPartId { get; set; }

    // 便捷转发，避免调用方每次都写 .Params
    public double GetDouble(string key, double fallback = 0d) => Params.GetDouble(key, fallback);
    public string GetString(string key, string fallback = "") => Params.GetString(key, fallback);
    public bool GetBool(string key, bool fallback = false) => Params.GetBool(key, fallback);
    public int GetInt(string key, int fallback = 0) => Params.GetInt(key, fallback);

    public OpticalElement Clone() => new()
    {
        Id = Id,
        Type = Type,
        Name = Name,
        Pos = Pos,
        Yaw = Yaw,
        Pitch = Pitch,
        Roll = Roll,
        Visible = Visible,
        FaceBase = FaceBase,
        MountPartId = MountPartId,
        Params = Params.Clone(),
    };
}
