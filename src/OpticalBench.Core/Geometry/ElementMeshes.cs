using System.Numerics;
using OpticalBench.Core.Catalog;
using OpticalBench.Core.Model;
using OpticalBench.Core.Patterns;
using OpticalBench.Core.Render;
using OpticalBench.Core.Theme;

namespace OpticalBench.Core.Geometry;

/// <summary>材质工厂：颜色一律经 <see cref="ScenePalette"/>（或波长映射）取得，禁止硬编码。</summary>
public static class MeshMaterials
{
    public static SceneColor Color(string token, bool dark) => ScenePalette.Get(token, dark);

    public static MaterialSpec Anodized(bool dark) => MaterialSpec.Anodized(Color("MountAnodized", dark));
    public static MaterialSpec Steel(bool dark) => MaterialSpec.Steel(Color("MountSteel", dark));
    public static MaterialSpec Brass(bool dark) => MaterialSpec.Brass(Color("MountBrass", dark));
    public static MaterialSpec Glass(bool dark, float opacity = 0.35f) =>
        MaterialSpec.Glass(Color("GlassTint", dark), opacity);
    public static MaterialSpec Coating(bool dark, float opacity = 1f) =>
        MaterialSpec.Glass(Color("MirrorCoating", dark), opacity);
    public static MaterialSpec Screen(bool dark) => MaterialSpec.Screen(Color("ScreenWhite", dark));
    public static MaterialSpec MatteDark(bool dark) => MaterialSpec.Matte(Color("MountAnodized", dark));

    /// <summary>官方模型索引里的 material 字段 → 主题材质。</summary>
    public static MaterialSpec Official(string? material, bool dark) => material switch
    {
        "silver" => Steel(dark),
        "optic" => Glass(dark, 0.5f),
        _ => Anodized(dark),
    };
}

/// <summary>
/// 16 种元件的本体网格。严格对照网站 <c>app.js:buildElementMesh</c>：
/// 反射面/屏面在局部 z=0，基板与边框在背光侧（back=+1 表示局部 +Z）。
/// 官方模型（偏振片 LPVISE100-A）存在时优先使用，缺失则回退程序化几何。
/// </summary>
public static class ElementMeshes
{
    /// <summary>生成元件本体网格（已烘焙到世界坐标）。</summary>
    public static IReadOnlyList<MeshPart> Build(OpticalElement element, bool isDark,
        int back = 1, PatternBitmap? texture = null)
    {
        ArgumentNullException.ThrowIfNull(element);
        var basis = ElementBasis.Of(element);
        var parts = new List<MeshPart>();
        void Add(MeshData local, MaterialSpec mat, PatternBitmap? tex = null)
            => parts.Add(Make(element, local.Bake(basis), mat, tex));

        var diameter = element.GetDouble("diameter", element.GetDouble("outerDiameter", 25.4));
        float r = (float)(diameter * 0.5);
        if (r <= 0) r = 12.7f;
        var w = (float)Math.Max(1, element.GetDouble("width", 40));
        var h = (float)Math.Max(1, element.GetDouble("height", 40));

        switch (element.Type)
        {
            case ElementType.Lens:
            {
                var glass = MeshPrimitives.Cylinder(r, (float)Math.Max(1.6, r * 0.12), 56);
                Add(glass, MeshMaterials.Glass(isDark, 0.35f));
                Add(MeshPrimitives.Torus(r, 2.2f, 10, 56), MeshMaterials.Steel(isDark));
                break;
            }

            case ElementType.Mirror:
            {
                bool round = element.Params.Contains("diameter") && element.GetDouble("diameter") > 0;
                var substrate = round
                    ? MeshPrimitives.Cylinder(r, 6, 48).Translate(new Vector3(0, 0, back * 3.5f))
                    : MeshPrimitives.Box(w, h, 6, new Vector3(0, 0, back * 3.5f));
                var coating = round
                    ? MeshPrimitives.Disk(r, 48, doubleSided: true)
                    : MeshPrimitives.Box(w, h, 0.4f);
                Add(substrate, MeshMaterials.Anodized(isDark));
                Add(coating, MaterialSpec.Mirror(MeshMaterials.Color("MirrorCoating", isDark)));
                break;
            }

            case ElementType.Prism:
            {
                var poly = PrismPolygon(element);
                var prism = MeshPrimitives.ExtrudePolygon(poly, (float)Math.Max(1, element.GetDouble("height", 50)));
                Add(prism, MeshMaterials.Glass(isDark, 0.45f));
                break;
            }

            case ElementType.Aperture:
            {
                var outer = Math.Max(0.1f, (float)element.GetDouble("outerDiameter", 25.4) * 0.5f);
                var inner = Math.Min(outer * 0.98f, Math.Max(0f, (float)element.GetDouble("apertureDiameter", 10) * 0.5f));
                Add(MeshPrimitives.Tube(outer, inner, 2, 64), MeshMaterials.MatteDark(isDark));
                break;
            }

            case ElementType.Screen:
            {
                Add(MeshPrimitives.Box(w, h, 0.6f), MeshMaterials.Screen(isDark));
                Add(MeshPrimitives.Box(w + 8, h + 8, 4, new Vector3(0, 0, back * 2.5f)), MeshMaterials.Anodized(isDark));
                break;
            }

            case ElementType.BeamSplitter:
            {
                bool cube = IsCube(element);
                if (cube)
                {
                    var a = (float)Math.Max(1, element.GetDouble("size", 25.4));
                    Add(MeshPrimitives.Box(a, a, a), MeshMaterials.Glass(isDark, 0.3f));
                    var diag = MeshPrimitives.TexturedRect(a * MathF.Sqrt(2f), a).RotateY(45);
                    Add(diag, MeshMaterials.Coating(isDark, 0.55f));
                }
                else
                {
                    var rr = (float)Math.Max(1, element.GetDouble("diameter", 50.8) * 0.5f);
                    Add(MeshPrimitives.Disk(rr, 48, doubleSided: true), MeshMaterials.Glass(isDark, 0.3f));
                    Add(MeshPrimitives.Torus(rr, 2, 10, 48), MeshMaterials.Steel(isDark));
                }
                break;
            }

            case ElementType.Polarizer:
            {
                var rr = (float)Math.Max(1, element.GetDouble("diameter", 25.4) * 0.5f);
                var official = OfficialModels.Get("LPVISE100-A");
                if (official is not null)
                {
                    var k = rr / 12.7f;
                    var model = MeshData.FromArrays(official.Positions, official.Normals, official.Indices)
                        .Scale(k, k, 1f);
                    Add(model, MeshMaterials.Official(official.Material, isDark));
                }
                else
                {
                    Add(MeshPrimitives.Disk(rr, 48, doubleSided: true), MeshMaterials.Glass(isDark, 0.5f));
                }
                Add(MeshPrimitives.Torus(rr, 2, 10, 48), MeshMaterials.Steel(isDark));

                // 透光轴指示条（北大红 = SelectionOutline token）与调节旋钮
                var phi = element.GetDouble("axis", 0);
                var bar = MeshPrimitives.Box(rr * 1.7f, 2.5f, 1, new Vector3(0, 0, 1.5f)).RotateZ(phi);
                Add(bar, MaterialSpec.Matte(MeshMaterials.Color("SelectionOutline", isDark)));
                Add(MeshPrimitives.Cylinder(4, 6, 14).Translate(new Vector3(0, rr + 4, 0)),
                    MeshMaterials.Anodized(isDark));
                break;
            }

            case ElementType.Filter:
            {
                var rr = (float)Math.Max(1, element.GetDouble("diameter", 25.4) * 0.5f);
                var ftype = element.GetString("ftype", "nd");
                var cutoff = element.GetDouble("cutoff", 550);
                MaterialSpec tint;
                if (ftype == "nd")
                {
                    var od = Math.Clamp(element.GetDouble("OD", 1), 0, 3);
                    tint = MaterialSpec.Glass(MeshMaterials.Color("MountAnodized", isDark),
                        0.25f + 0.2f * (float)(od / 3d));
                }
                else
                {
                    // 用波长映射替代硬编码滤色片色值，颜色随物理参数变化
                    var wl = ftype switch
                    {
                        "lp" => cutoff + 100,
                        "sp" => Math.Max(380, cutoff - 100),
                        _ => cutoff,
                    };
                    tint = MaterialSpec.Glass(Model.WavelengthColor.ToSceneColor(wl), 0.45f);
                }
                Add(MeshPrimitives.Disk(rr, 48, doubleSided: true), tint);
                Add(MeshPrimitives.Torus(rr, 2, 10, 48), MeshMaterials.Steel(isDark));
                break;
            }

            case ElementType.Dichroic:
            {
                var tint = MaterialSpec.Glass(Model.WavelengthColor.ToSceneColor(element.GetDouble("cutoff", 505)), 0.36f);
                if (IsCube(element))
                {
                    var a = (float)Math.Max(1, element.GetDouble("size", 25.4));
                    Add(MeshPrimitives.Box(a, a, a), MeshMaterials.Glass(isDark, 0.3f));
                    Add(MeshPrimitives.TexturedRect(a * MathF.Sqrt(2f), a).RotateY(45), tint);
                }
                else
                {
                    var rr = (float)Math.Max(1, element.GetDouble("diameter", 50.8) * 0.5f);
                    Add(MeshPrimitives.Disk(rr, 48, doubleSided: true), tint);
                    Add(MeshPrimitives.Torus(rr, 2, 10, 48), MeshMaterials.Steel(isDark));
                }
                break;
            }

            case ElementType.Fluorophore:
            {
                var color = ElementColor(element, element.GetDouble("emWL", 550));
                Add(MeshPrimitives.Box(w + 26, h + 14, 1.5f, new Vector3(0, 0, back * 1.5f)),
                    MeshMaterials.Glass(isDark, 0.45f));
                Add(MeshPrimitives.TexturedRect(w, h),
                    new MaterialSpec(MaterialKind.Screen, color, 0.85f, 0.9f, 0f), texture);
                Add(MeshPrimitives.Disk(MathF.Min(w, h) * 0.3f, 32, true)
                        .Translate(new Vector3(0, 0, -back * 0.2f)),
                    MaterialSpec.Glow(color, 0.6f));
                break;
            }

            case ElementType.Dump:
            {
                Add(MeshPrimitives.Box(w, h, 8, new Vector3(0, 0, back * 4.5f)), MeshMaterials.Anodized(isDark));
                Add(MeshPrimitives.Box(w, h, 0.4f), MeshMaterials.MatteDark(isDark));
                break;
            }

            case ElementType.Grating:
            {
                Add(MeshPrimitives.TexturedRect(w, h),
                    new MaterialSpec(MaterialKind.Screen, MeshMaterials.Color("ScreenWhite", isDark), 0.85f, 0.9f, 0f), texture);
                Add(MeshPrimitives.Box(w + 8, h + 8, 4, new Vector3(0, 0, back * 2.5f)), MeshMaterials.Anodized(isDark));
                break;
            }

            default: // laser / collimated / point / diverging：壳体沿局部 -Z，出光口在 z=0
            {
                bool point = element.Type == ElementType.Point;
                float bodyR = element.Type == ElementType.Laser ? 12 : 18;
                float bodyLen = point ? 36 : 80;
                var emitR = element.Type == ElementType.Laser ? 3f : bodyR * 0.8f;
                Add(MeshPrimitives.Cylinder(bodyR, bodyLen, 28)
                        .Translate(new Vector3(0, 0, -bodyLen * 0.5f - 4f)),
                    MeshMaterials.Anodized(isDark));
                Add(MeshPrimitives.Disk(emitR, 28, true),
                    MaterialSpec.Glow(ElementColor(element, element.GetDouble("wavelength", 589)), 1f));
                break;
            }
        }
        return parts;
    }

    internal static bool IsCube(OpticalElement element) =>
        string.Equals(element.GetString("shape", "plate"), "cube", StringComparison.Ordinal);

    /// <summary>元件显示色：优先取 color 参数，否则按波长/发射波长映射。</summary>
    internal static SceneColor ElementColor(OpticalElement element, double fallbackWavelength)
    {
        var hex = element.GetString("color", string.Empty);
        if (!string.IsNullOrWhiteSpace(hex) && hex.StartsWith('#') && hex.Length >= 7)
            return SceneColor.FromHex(hex);
        return WavelengthColor.ToSceneColor(fallbackWavelength);
    }

    /// <summary>网站 optics.js prismTriangle 的 C# 复刻（局部 XY 截面，形心居中）。</summary>
    internal static List<Vector2> PrismPolygon(OpticalElement element)
    {
        double a = element.GetDouble("apexAngle", 60) * Math.PI / 180d;
        double b = element.GetDouble("baseAngle", 60) * Math.PI / 180d;
        double side = Math.Max(0.1, element.GetDouble("side", 60));
        if (a + b >= Math.PI - 1e-6) { a = b = Math.PI / 3; }
        double x0 = -side * 0.5, x1 = side * 0.5;
        double len = side * Math.Sin(b) / Math.Sin(a + b);
        var pts = new[]
        {
            new Vector2((float)x0, 0f),
            new Vector2((float)x1, 0f),
            new Vector2((float)(x0 + len * Math.Cos(a)), (float)(len * Math.Sin(a))),
        };
        var c = (pts[0] + pts[1] + pts[2]) / 3f;
        return [pts[0] - c, pts[1] - c, pts[2] - c];
    }

    private static MeshPart Make(OpticalElement element, MeshData mesh, MaterialSpec material,
        PatternBitmap? texture = null) => new()
    {
        Tag = element.Id,
        Positions = mesh.Positions,
        Normals = mesh.Normals,
        Indices = mesh.Indices,
        Uvs = mesh.Uvs,
        Texture = texture,
        Material = material,
        IsBody = true,
    };
}
