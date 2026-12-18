using System.Numerics;
using OpticalBench.Core.Patterns;
using OpticalBench.Core.Theme;

namespace OpticalBench.Core.Render;

/// <summary>
/// 材质种类。着色器按种类选择光照模型，颜色一律来自 <see cref="ScenePalette"/>（禁止硬编码）。
/// </summary>
public enum MaterialKind
{
    /// <summary>哑光（台面、塑料件）</summary>
    Matte,
    /// <summary>阳极氧化黑结构件</summary>
    Anodized,
    /// <summary>不锈钢（接杆、笼杆）</summary>
    Steel,
    /// <summary>黄铜（调整螺丝）</summary>
    Brass,
    /// <summary>光学玻璃（透镜、棱镜、分束立方）</summary>
    Glass,
    /// <summary>反射镜镀膜</summary>
    Mirror,
    /// <summary>光屏 / 荧光样品面</summary>
    Screen,
    /// <summary>自发光（激光出光口、指示灯）</summary>
    Emissive,
    /// <summary>
    /// 光束体积（由光线束包络生成的半透明锥台管）。
    /// 着色要求：不透明通道之外单独绘制；不写深度；深色主题加法混合、浅色主题普通混合；
    /// 亮度按「正对视线处更亮、轮廓边缘渐隐」处理，避免看起来像硬塑料管。
    /// </summary>
    Beam,
}

/// <summary>
/// 单个材质描述。颜色为 sRGB 0..1，着色器侧转线性空间。
/// </summary>
/// <param name="Kind">材质种类</param>
/// <param name="BaseColor">基色</param>
/// <param name="Opacity">不透明度 0..1（玻璃/分束镜 &lt; 1）</param>
/// <param name="Roughness">粗糙度 0..1</param>
/// <param name="Metallic">金属度 0..1</param>
/// <param name="Emissive">自发光强度 0..1</param>
public readonly record struct MaterialSpec(
    MaterialKind Kind,
    SceneColor BaseColor,
    float Opacity = 1f,
    float Roughness = 0.6f,
    float Metallic = 0f,
    float Emissive = 0f)
{
    public static MaterialSpec Matte(SceneColor color) => new(MaterialKind.Matte, color, 1f, 0.85f, 0f);
    public static MaterialSpec Anodized(SceneColor color) => new(MaterialKind.Anodized, color, 1f, 0.45f, 0.6f);
    public static MaterialSpec Steel(SceneColor color) => new(MaterialKind.Steel, color, 1f, 0.25f, 0.95f);
    public static MaterialSpec Brass(SceneColor color) => new(MaterialKind.Brass, color, 1f, 0.3f, 0.9f);
    public static MaterialSpec Glass(SceneColor color, float opacity = 0.35f) => new(MaterialKind.Glass, color, opacity, 0.05f, 0f);
    public static MaterialSpec Mirror(SceneColor color) => new(MaterialKind.Mirror, color, 1f, 0.08f, 1f);
    public static MaterialSpec Screen(SceneColor color) => new(MaterialKind.Screen, color, 1f, 0.9f, 0f);
    /// <summary>自发光材质。注意：工厂方法叫 <c>Glow</c> 而不是 <c>Emissive</c>，因为位置参数已有同名的 <c>Emissive</c> 属性。</summary>
    public static MaterialSpec Glow(SceneColor color, float strength = 1f) => new(MaterialKind.Emissive, color, 1f, 0.5f, 0f, strength);
}

/// <summary>
/// 一块网格。顶点已在**世界坐标系**（1 单位 = 1 mm，台面为 XY 平面，Z 朝上），渲染层不再做变换。
/// </summary>
public sealed class MeshPart
{
    /// <summary>所属元件 id（拾取与高亮用）；台面等无所属部件用 <c>"table"</c>。</summary>
    public required string Tag { get; init; }

    /// <summary>顶点位置（世界坐标）。</summary>
    public required Vector3[] Positions { get; init; }

    /// <summary>顶点法线（单位向量）。</summary>
    public required Vector3[] Normals { get; init; }

    /// <summary>三角形索引（顺时针为正面）。</summary>
    public required uint[] Indices { get; init; }

    public required MaterialSpec Material { get; init; }

    /// <summary>可选 UV（每顶点一个），与 <see cref="Texture"/> 配合使用；为空表示无贴图。</summary>
    public Vector2[]? Uvs { get; init; }

    /// <summary>
    /// 可选灰度贴图（荧光样品的空间图案、结构光栅的条纹/六角晶格）。
    /// 渲染层按 UV 采样后与材质基色相乘；为空则只画材质基色。
    /// </summary>
    public PatternBitmap? Texture { get; init; }

    /// <summary>是否为该元件的"主体"（选中时参与线框高亮）。</summary>
    public bool IsBody { get; init; } = true;

    /// <summary>
    /// 是否参与拾取。光束体积等"非实体"部件应设为 <c>false</c>，否则会挡住元件点选。
    /// </summary>
    public bool IsPickable { get; init; } = true;

    /// <summary>半透明部件需在透明通道绘制（玻璃、分束镜）。</summary>
    public bool IsTransparent => Material.Opacity < 0.999f;
}

/// <summary>一条光线段（世界坐标）。</summary>
/// <param name="A">起点</param>
/// <param name="B">终点</param>
/// <param name="Color">波长对应的显示色</param>
/// <param name="Intensity">强度 0..1（决定不透明度与线宽）</param>
/// <param name="IsEmission">是否为荧光（出射光），用于"入射光/出射光"显示开关</param>
public readonly record struct RaySegment(Vector3 A, Vector3 B, SceneColor Color, float Intensity, bool IsEmission);

/// <summary>
/// 一条完整光线的折线（引擎追迹的原始输出，几何层再拆成 <see cref="RaySegment"/>）。
/// </summary>
/// <param name="Points">折线顶点（世界坐标，≥2 个）</param>
/// <param name="Color">波长对应的显示色</param>
/// <param name="Intensity">末端强度 0..1</param>
/// <param name="IsEmission">是否为荧光（出射光）</param>
public readonly record struct RayPolyline(Vector3[] Points, SceneColor Color, float Intensity, bool IsEmission);

/// <summary>
/// 光束的一个截面（由同一组光线在该边界的落点包络得到）。
/// </summary>
/// <param name="Center">截面圆心（世界坐标）</param>
/// <param name="Radius">截面半径（mm）；会聚到焦点时趋近 0</param>
/// <param name="Intensity">该截面处的平均强度 0..1（分束/滤光后逐段变暗）</param>
public readonly record struct BeamSection(Vector3 Center, float Radius, float Intensity);

/// <summary>
/// 一条光束：同一光源、同一命中序列的一组光线的体积包络。
/// 相邻两个截面之间由几何层放样成半透明锥台管（<see cref="MaterialKind.Beam"/>）。
/// </summary>
public sealed class Beam
{
    /// <summary>调试/去重用键，例如 <c>laser-1&gt;lens-2&gt;grating-3</c>（含颜色与段数）。</summary>
    public required string Key { get; init; }

    public required SceneColor Color { get; init; }

    /// <summary>是否为荧光（出射光）。</summary>
    public required bool IsEmission { get; init; }

    /// <summary>沿传播方向的截面序列，至少 2 个。</summary>
    public required IReadOnlyList<BeamSection> Sections { get; init; }
}

/// <summary>选中高亮线框的一段（世界坐标）。</summary>
public readonly record struct OutlineSegment(Vector3 A, Vector3 B);

/// <summary>台面光环（选中元件落在台面上的定位环）。</summary>
public readonly record struct GroundRing(Vector3 Center, float Radius, SceneColor Color);

/// <summary>光学台面规格（mm）。</summary>
public sealed record TableSpec(float SizeX, float SizeY, float Thickness, float HolePitch, float HoleDiameter)
{
    /// <summary>1200×800 mm 面包板，25 mm 孔距，M6 孔。</summary>
    public static TableSpec Default { get; } = new(1200f, 800f, 12.7f, 25f, 6.5f);

    /// <summary>底板尺寸下限 / 上限（mm）。</summary>
    public const float MinSize = 300f;
    public const float MaxSize = 6000f;

    /// <summary>
    /// 只改底板的长宽（板厚 / 孔距 / 孔径不变），尺寸钳在 [<see cref="MinSize"/>, <see cref="MaxSize"/>] mm。
    /// 孔阵（25 mm 孔距、四边各留半个孔距）随尺寸自动居中铺满。
    /// </summary>
    public TableSpec WithSize(double sizeX, double sizeY) => this with
    {
        SizeX = (float)Math.Clamp(sizeX, MinSize, MaxSize),
        SizeY = (float)Math.Clamp(sizeY, MinSize, MaxSize),
    };

    public double HalfWidth => SizeX * 0.5d;
    public double HalfDepth => SizeY * 0.5d;
}

/// <summary>轨道相机状态（角度单位：度）。</summary>
public sealed class CameraState
{
    public Vector3 Target { get; set; } = Vector3.Zero;
    public float Distance { get; set; } = 1600f;
    public float YawDeg { get; set; } = -35f;
    public float PitchDeg { get; set; } = 28f;
    public float FovDeg { get; set; } = 35f;
    public float Near { get; set; } = 1f;
    public float Far { get; set; } = 20000f;
}

/// <summary>
/// 一次渲染所需的全部数据（纯 CPU 数据，不含任何 GPU 对象）。
/// 由几何层填充，渲染层只负责画。
/// </summary>
public sealed class RenderScene
{
    public List<MeshPart> Meshes { get; } = new();

    /// <summary>光线段。强度 &lt; 1e-3 的段不应加入。</summary>
    public List<RaySegment> Rays { get; } = new();

    /// <summary>选中元件的线框（为空表示无选中）。</summary>
    public List<OutlineSegment> Outlines { get; } = new();

    /// <summary>选中元件的台面光环。</summary>
    public List<GroundRing> Rings { get; } = new();

    /// <summary>当前选中元件的 Tag（用于拾取高亮与状态显示）。</summary>
    public string? SelectedTag { get; set; }

    /// <summary>拖动装配时的目标高亮 Tag（与选中同样以辉光显示）。</summary>
    public string? HighlightTag { get; set; }

    public TableSpec Table { get; set; } = TableSpec.Default;

    /// <summary>是否显示入射光（激发）。</summary>
    public bool ShowIncidentRays { get; set; } = true;

    /// <summary>是否显示出射光（荧光）。</summary>
    public bool ShowEmissionRays { get; set; } = true;
}
