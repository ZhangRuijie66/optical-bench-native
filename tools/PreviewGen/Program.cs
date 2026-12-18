using System.Globalization;
using System.Numerics;
using OpticalBench.Core.Catalog;
using OpticalBench.Core.Geometry;
using OpticalBench.Core.Model;
using OpticalBench.Core.Render;
using OpticalBench.Render;

// 元件预览图生成器：对零件库里的每个条目，用真正的 D3D11 渲染器离屏出一张 192×192 的缩略图
// （深色 / 浅色两套，背景色跟随主题调色板）。
//
// 用法（在 optical-bench-native 目录下）：
//   & "$env:USERPROFILE\.dotnet\dotnet.exe" run --project tools\PreviewGen -c Release
//   & "$env:USERPROFILE\.dotnet\dotnet.exe" run --project tools\PreviewGen -c Release -- <输出目录>

const int Size = 192;
const float Dpr = 1.25f;

string outDir = Path.GetFullPath(args.Length > 0
    ? args[0]
    : Path.Combine("src", "OpticalBench.App", "Assets", "previews"));
Directory.CreateDirectory(outDir);

using var renderer = new Renderer();

int count = 0;
var failures = new List<string>();
foreach (var item in PartLibrary.Catalog)
{
    foreach (bool dark in new[] { false, true })
    {
        try
        {
            var scene = BuildPreviewScene(item, dark);
            if (scene.Meshes.Count == 0)
            {
                failures.Add($"{item.Key}: 没有生成任何网格");
                continue;
            }
            var cam = FrameCamera(scene);
            renderer.IsDark = dark;   // 背景色 / 台面色跟着主题走
            var image = renderer.RenderToImage(scene, cam, Size, Size, Dpr);
            string file = Path.Combine(outDir, $"{item.Key}.{(dark ? "dark" : "light")}.png");
            image.SavePng(file);
            count++;
        }
        catch (Exception ex)
        {
            failures.Add($"{item.Key} ({(dark ? "dark" : "light")}): {ex.Message}");
        }
    }
}

Console.WriteLine($"已生成 {count} 张预览图 → {outDir}");
if (failures.Count > 0)
{
    Console.WriteLine($"失败 {failures.Count} 项：");
    foreach (var f in failures) Console.WriteLine("  " + f);
    return 1;
}
return 0;

// ── 单个条目的预览场景 ─────────────────────────────────────────────────────

static RenderScene BuildPreviewScene(LibraryItem item, bool dark)
{
    // 台面缩到几乎看不见：缩略图只要元件自己，不要一大片带孔的面包板当背景。
    var tinyTable = new TableSpec(1f, 1f, 0.05f, 25f, 1f);

    if (item.Optic is not null)
    {
        var scene = new Scene();
        var el = ElementLibrary.Create(item.Optic.Key, scene);
        // 竖直摆正、正对 +X（与装到镜架上的姿态一致），相机从右前上方看。
        el.Pos = Vector3.Zero;
        el.Yaw = 0;
        el.Pitch = 0;
        el.Roll = 0;

        var render = new RenderScene { Table = tinyTable };
        render.Meshes.AddRange(ElementMeshes.Build(el, dark, 1, null));
        return render;
    }

    var s = new Scene();
    var part = PartLibrary.Create(item.Part!.Key, s);
    part.Pos = Vector3.Zero;
    s.AddPart(part);

    if (part.Kind == PartKind.Post)
    {
        // 单独摆的接杆在场景里是平躺的；预览图里让它竖起来（挂到一个不可见的套筒上）。
        var holder = PartLibrary.Create("PH100", s);
        holder.Visible = false;
        s.AddPart(holder);
        part.ParentId = holder.Id;
    }

    var built = SceneGeometry.Build(s, new GeometryOptions
    {
        IsDark = dark,
        ShowBeams = false,
        ShowIncidentRays = false,
        ShowEmissionRays = false,
    });
    built.Table = tinyTable;   // SceneGeometry 默认给的是整张面包板，缩略图里换成几乎看不见的小台面
    return built;
}

// ── 相机取景：包围盒中心 + 包围球半径定距离 ─────────────────────────────────

static CameraState FrameCamera(RenderScene scene)
{
    var min = new Vector3(float.PositiveInfinity);
    var max = new Vector3(float.NegativeInfinity);
    foreach (var mesh in scene.Meshes)
        foreach (var p in mesh.Positions)
        {
            min = Vector3.Min(min, p);
            max = Vector3.Max(max, p);
        }

    var center = (min + max) * 0.5f;
    float radius = 0f;
    foreach (var mesh in scene.Meshes)
        foreach (var p in mesh.Positions)
            radius = MathF.Max(radius, (p - center).Length());

    const float fov = 35f;
    float sinHalf = MathF.Sin(fov * MathF.PI / 360f);
    float distance = MathF.Max(radius, 5f) / MathF.Max(0.05f, sinHalf) * 1.18f;

    return new CameraState
    {
        Target = center,
        Distance = distance,
        YawDeg = -35f,
        PitchDeg = 22f,
        FovDeg = fov,
        Near = 1f,
        Far = 20000f,
    };
}
