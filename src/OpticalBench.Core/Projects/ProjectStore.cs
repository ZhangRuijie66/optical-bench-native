using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using OpticalBench.Core.Model;
using OpticalBench.Core.Render;
using OpticalBench.Core.Serialization;

namespace OpticalBench.Core.Projects;

/// <summary>项目元信息（门户列表用）。</summary>
public sealed record ProjectInfo(
    string Id,
    string Name,
    DateTimeOffset CreatedAt,
    DateTimeOffset ModifiedAt,
    int ElementCount,
    int PartCount,
    float TableSizeX,
    float TableSizeY)
{
    /// <summary>本地时间的「yyyy-MM-dd HH:mm」。</summary>
    public string ModifiedText => ModifiedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
}

/// <summary>
/// 项目库：一个项目 = 一个 JSON 文件（<c>&lt;id&gt;.json</c>）。
/// 文件内容与原来的存档完全兼容（app / version / table / parts / elements），
/// 只是多了一个 <c>project</c> 元信息块（id / name / createdAt / modifiedAt / 计数）。
/// 负责：列出 / 新建 / 打开 / 保存 / 改名 / 删除。
/// </summary>
public sealed class ProjectStore
{
    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>项目文件所在目录。</summary>
    public string RootDirectory { get; }

    public ProjectStore(string? rootDirectory = null) =>
        RootDirectory = string.IsNullOrWhiteSpace(rootDirectory) ? DefaultRootDirectory : rootDirectory;

    /// <summary>
    /// 默认项目目录：<c>我的文档\OpticalBench\Projects</c>。
    /// 环境变量 <c>OPTICALBENCH_PROJECTS</c> 可覆盖（测试 / 便携使用）。
    /// </summary>
    public static string DefaultRootDirectory
    {
        get
        {
            var env = Environment.GetEnvironmentVariable("OPTICALBENCH_PROJECTS");
            if (!string.IsNullOrWhiteSpace(env)) return env;
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "OpticalBench", "Projects");
        }
    }

    /// <summary>某个项目的文件路径（id 含路径分隔符等非法字符时抛 ArgumentException）。</summary>
    public string PathFor(string id)
    {
        if (string.IsNullOrWhiteSpace(id) || id.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new ArgumentException("项目 id 不合法", nameof(id));
        return Path.Combine(RootDirectory, id + ".json");
    }

    /// <summary>列出全部项目（按最后修改时间倒序）。读不了的损坏文件直接跳过，不影响其它项目。</summary>
    public IReadOnlyList<ProjectInfo> List()
    {
        var result = new List<ProjectInfo>();
        if (!Directory.Exists(RootDirectory)) return result;
        foreach (var path in Directory.EnumerateFiles(RootDirectory, "*.json"))
        {
            try
            {
                if (TryReadInfo(path, out var info)) result.Add(info);
            }
            catch
            {
                // 损坏的 / 不是项目的 json：跳过
            }
        }
        result.Sort((a, b) => b.ModifiedAt.CompareTo(a.ModifiedAt));
        return result;
    }

    /// <summary>新建项目（空场景，或给定初始场景），写入项目文件并返回元信息。</summary>
    public ProjectInfo Create(string name, Scene? scene = null)
    {
        Directory.CreateDirectory(RootDirectory);
        var sc = scene ?? new Scene();
        string id = NewId();
        var now = DateTimeOffset.UtcNow;
        File.WriteAllText(PathFor(id), Compose(id, name, now, now, sc), new UTF8Encoding(false));
        return new ProjectInfo(id, name, now, now, sc.Elements.Count, sc.Parts.Count, sc.Table.SizeX, sc.Table.SizeY);
    }

    /// <summary>打开项目：读场景（含旧模型兼容）并返回元信息。</summary>
    public (ProjectInfo Info, Scene Scene) Open(string id)
    {
        string path = PathFor(id);
        string json = File.ReadAllText(path);
        var scene = SceneJson.LoadAuto(json);
        if (!TryReadInfo(path, out var info))
            info = new ProjectInfo(id, id, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow,
                scene.Elements.Count, scene.Parts.Count, scene.Table.SizeX, scene.Table.SizeY);
        return (info, scene);
    }

    /// <summary>把场景存回项目（保留原创建时间，刷新修改时间与计数）。</summary>
    public ProjectInfo Save(string id, string name, Scene scene)
    {
        Directory.CreateDirectory(RootDirectory);
        var now = DateTimeOffset.UtcNow;
        var created = now;
        var path = PathFor(id);
        if (File.Exists(path) && TryReadInfo(path, out var old)) created = old.CreatedAt;
        File.WriteAllText(path, Compose(id, name, created, now, scene), new UTF8Encoding(false));
        return new ProjectInfo(id, name, created, now, scene.Elements.Count, scene.Parts.Count, scene.Table.SizeX, scene.Table.SizeY);
    }

    /// <summary>给项目改名（不动场景内容和修改时间）。</summary>
    public ProjectInfo Rename(string id, string name)
    {
        string path = PathFor(id);
        string json = File.ReadAllText(path);
        if (!TryReadInfo(path, out var info))
            throw new InvalidOperationException("项目文件已损坏，无法改名");
        var node = JsonNode.Parse(json)?.AsObject()
                   ?? throw new InvalidOperationException("项目文件已损坏，无法改名");
        if (node["project"] is JsonObject pj) pj["name"] = name;
        else
            node["project"] = new JsonObject
            {
                ["id"] = id,
                ["name"] = name,
                ["createdAt"] = info.CreatedAt.ToString("o"),
                ["modifiedAt"] = info.ModifiedAt.ToString("o"),
            };
        File.WriteAllText(path, node.ToJsonString(WriteOptions), new UTF8Encoding(false));
        return info with { Name = name };
    }

    /// <summary>删除项目文件（不存在时什么也不做）。</summary>
    public void Delete(string id)
    {
        var path = PathFor(id);
        if (File.Exists(path)) File.Delete(path);
    }

    /// <summary>生成一个新的项目 id（时间前缀便于肉眼辨认 + 4 位随机防撞）。</summary>
    public static string NewId() =>
        $"p{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..4]}";

    // ── 序列化 / 解析 ────────────────────────────────────────────────────────

    private static string Compose(string id, string name, DateTimeOffset createdAt, DateTimeOffset modifiedAt, Scene scene)
    {
        var node = JsonNode.Parse(SceneJson.Save(scene))!.AsObject();
        node["project"] = new JsonObject
        {
            ["id"] = id,
            ["name"] = name,
            ["createdAt"] = createdAt.ToString("o"),
            ["modifiedAt"] = modifiedAt.ToString("o"),
            ["elements"] = scene.Elements.Count,
            ["parts"] = scene.Parts.Count,
            ["tableX"] = scene.Table.SizeX,
            ["tableY"] = scene.Table.SizeY,
        };
        return node.ToJsonString(WriteOptions);
    }

    /// <summary>从项目文件里读出元信息；不是合法 JSON 对象时返回 false。</summary>
    private static bool TryReadInfo(string path, out ProjectInfo info)
    {
        info = default!;
        string id = Path.GetFileNameWithoutExtension(path);
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;

            string name = id;
            var created = new DateTimeOffset(File.GetCreationTimeUtc(path), TimeSpan.Zero);
            var modified = new DateTimeOffset(File.GetLastWriteTimeUtc(path), TimeSpan.Zero);
            int elements = -1, parts = -1;
            float sx = TableSpec.Default.SizeX, sy = TableSpec.Default.SizeY;

            if (root.TryGetProperty("project", out var p) && p.ValueKind == JsonValueKind.Object)
            {
                if (p.TryGetProperty("id", out var v) && v.ValueKind == JsonValueKind.String &&
                    !string.IsNullOrWhiteSpace(v.GetString())) id = v.GetString()!;
                if (p.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String &&
                    !string.IsNullOrWhiteSpace(n.GetString())) name = n.GetString()!;
                if (p.TryGetProperty("createdAt", out var c) && c.ValueKind == JsonValueKind.String &&
                    DateTimeOffset.TryParse(c.GetString(), out var cd)) created = cd;
                if (p.TryGetProperty("modifiedAt", out var m) && m.ValueKind == JsonValueKind.String &&
                    DateTimeOffset.TryParse(m.GetString(), out var md)) modified = md;
                if (p.TryGetProperty("elements", out var e) && e.ValueKind == JsonValueKind.Number &&
                    e.TryGetInt32(out var ei)) elements = ei;
                if (p.TryGetProperty("parts", out var pa) && pa.ValueKind == JsonValueKind.Number &&
                    pa.TryGetInt32(out var pi)) parts = pi;
                if (p.TryGetProperty("tableX", out var tx) && tx.ValueKind == JsonValueKind.Number &&
                    tx.TryGetSingle(out var txf) && txf > 0) sx = txf;
                if (p.TryGetProperty("tableY", out var ty) && ty.ValueKind == JsonValueKind.Number &&
                    ty.TryGetSingle(out var tyf) && tyf > 0) sy = tyf;
            }

            // 没有 project 块（或块里没写计数）：直接数 scene 的数组
            if (elements < 0 && root.TryGetProperty("elements", out var ea) && ea.ValueKind == JsonValueKind.Array)
                elements = ea.GetArrayLength();
            if (parts < 0 && root.TryGetProperty("parts", out var pa2) && pa2.ValueKind == JsonValueKind.Array)
                parts = pa2.GetArrayLength();

            info = new ProjectInfo(id, name, created, modified, Math.Max(0, elements), Math.Max(0, parts), sx, sy);
            return true;
        }
        catch
        {
            return false;
        }
    }
}
