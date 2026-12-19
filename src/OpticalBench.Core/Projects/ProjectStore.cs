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
    /// <summary>
    /// 主文件和 .bak 都读不出来、只在门户里占位显示的「损坏」条目。
    /// 可选 init 属性，向后兼容：老构造保持不变。
    /// </summary>
    public bool IsCorrupt { get; init; }

    /// <summary>本地时间的「yyyy-MM-dd HH:mm」。</summary>
    public string ModifiedText => ModifiedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
}

/// <summary>
/// 项目库：一个项目 = 一个 JSON 文件（<c>&lt;id&gt;.json</c>）。
/// 文件内容与原来的存档完全兼容（app / version / table / parts / elements），
/// 只是多了一个 <c>project</c> 元信息块（id / name / createdAt / modifiedAt / 计数）。
/// <para>项目 id 一律以文件名为准（<c>Path.GetFileNameWithoutExtension</c>），内容里的
/// <c>project.id</c> 只作历史遗留、不参与寻址——用户在资源管理器里改了文件名，项目照样能打开 / 改名 / 删除。</para>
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

    /// <summary>项目文件的备份路径：<c>&lt;id&gt;.json.bak</c>（只保留一份，永远是上一次成功的存档）。</summary>
    public static string BackupPathFor(string path) => path + ".bak";

    /// <summary>回收站目录：<c>&lt;RootDirectory&gt;\.trash</c>。删除 = 移进这里，不物理删除。</summary>
    public string TrashDirectory => Path.Combine(RootDirectory, ".trash");

    /// <summary>
    /// 列出全部项目（按最后修改时间倒序）。
    /// <para>主文件读得了就用主文件；主文件坏了就用 .bak；两个都读不出来时仍列出一条
    /// <see cref="ProjectInfo.IsCorrupt"/> 的占位条目（Name 形如「xxx（文件损坏）」），不再静默消失。</para>
    /// <para>.trash 目录里的东西不会当作项目列出。</para>
    /// </summary>
    public IReadOnlyList<ProjectInfo> List()
    {
        var result = new List<ProjectInfo>();
        if (!Directory.Exists(RootDirectory)) return result;
        foreach (var path in Directory.EnumerateFiles(RootDirectory, "*.json", SearchOption.TopDirectoryOnly))
        {
            var info = ReadInfoWithFallback(path, out bool corrupt);
            if (corrupt)
            {
                var id = Path.GetFileNameWithoutExtension(path);
                result.Add(new ProjectInfo(
                    id, $"{id}（文件损坏）",
                    FileTimeOf(path, isCreated: true), FileTimeOf(path, isCreated: false),
                    0, 0, TableSpec.Default.SizeX, TableSpec.Default.SizeY)
                { IsCorrupt = true });
                continue;
            }
            if (info is not null) result.Add(info);
        }
        result.Sort((a, b) => b.ModifiedAt.CompareTo(a.ModifiedAt));
        return result;
    }
    /// <summary>读文件的创建时间（退化到修改时间）；用于损坏占位条目的时间显示。</summary>
    private static DateTimeOffset FileTimeOf(string path, bool isCreated)
    {
        try
        {
            var t = isCreated ? File.GetCreationTimeUtc(path) : File.GetLastWriteTimeUtc(path);
            return new DateTimeOffset(t, TimeSpan.Zero);
        }
        catch
        {
            return DateTimeOffset.UtcNow;
        }
    }

    /// <summary>
    /// 读元信息：先试主文件，失败回退 .bak。返回 null 且 corrupt=true 表示两个都读不出来。
    /// <para>id 一律取主文件名（<c>Path.GetFileNameWithoutExtension(path)</c>），
    /// 回退读 <c>&lt;id&gt;.json.bak</c> 时也传同一个 id（不能拿 .bak 文件名去推，否则会多出 ".json"）。</para>
    /// </summary>
    private static ProjectInfo? ReadInfoWithFallback(string path, out bool corrupt)
    {
        corrupt = false;
        var id = Path.GetFileNameWithoutExtension(path);
        if (TryReadInfo(path, id, out var info)) return info;
        var bak = BackupPathFor(path);
        if (File.Exists(bak) && TryReadInfo(bak, id, out var bakInfo)) return bakInfo;
        corrupt = true;
        return null;
    }

    /// <summary>新建项目（空场景，或给定初始场景），写入项目文件并返回元信息。</summary>
    public ProjectInfo Create(string name, Scene? scene = null)
    {
        Directory.CreateDirectory(RootDirectory);
        var sc = scene ?? new Scene();
        string id = NewId();
        var now = DateTimeOffset.UtcNow;
        WriteAtomic(PathFor(id), Compose(id, name, now, now, sc));
        return new ProjectInfo(id, name, now, now, sc.Elements.Count, sc.Parts.Count, sc.Table.SizeX, sc.Table.SizeY);
    }

    /// <summary>打开项目：读场景（含旧模型兼容）并返回元信息。主文件损坏时回退读 .bak。</summary>
    public (ProjectInfo Info, Scene Scene) Open(string id)
    {
        var (info, scene, _) = OpenWithWarnings(id);
        return (info, scene);
    }

    /// <summary>
    /// 打开项目并带回读档告警（跳过未知元件 / 重复 id / 一架多件等，供界面提示）。
    /// 行为与 <see cref="Open(string)"/> 完全一致，只是不丢弃 <see cref="SceneJson.LoadAutoWithWarnings"/> 的告警。
    /// </summary>
    public (ProjectInfo Info, Scene Scene, IReadOnlyList<string> Warnings) OpenWithWarnings(string id)
    {
        string path = PathFor(id);
        string json = ReadJsonWithFallback(path);
        var (scene, warnings) = SceneJson.LoadAutoWithWarnings(json);
        var info = ReadInfoWithFallback(path, out _);
        if (info is null)
            info = new ProjectInfo(id, id, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow,
                scene.Elements.Count, scene.Parts.Count, scene.Table.SizeX, scene.Table.SizeY);
        return (info, scene, warnings);
    }

    /// <summary>把场景存回项目（保留原创建时间，刷新修改时间与计数）。</summary>
    public ProjectInfo Save(string id, string name, Scene scene)
    {
        Directory.CreateDirectory(RootDirectory);
        var now = DateTimeOffset.UtcNow;
        var created = now;
        var path = PathFor(id);
        if (File.Exists(path) && TryReadInfo(path, id, out var old)) created = old.CreatedAt;
        WriteAtomic(path, Compose(id, name, created, now, scene));
        return new ProjectInfo(id, name, created, now, scene.Elements.Count, scene.Parts.Count, scene.Table.SizeX, scene.Table.SizeY);
    }

    /// <summary>
    /// 给项目改名（不动场景内容和修改时间）。主文件坏了时用 .bak 的内容改名。
    /// 写回时把内容里的 <c>project.id</c> 归一为当前传入的 <paramref name="id"/>（文件名 id），
    /// 让历史遗留的坏文件在改名后内容与文件名重新一致。
    /// </summary>
    public ProjectInfo Rename(string id, string name)
    {
        string path = PathFor(id);
        string json = ReadJsonWithFallback(path);
        var info = ReadInfoWithFallback(path, out bool corrupt);
        if (corrupt || info is null)
            throw new InvalidOperationException("项目文件已损坏，无法改名");
        var node = JsonNode.Parse(json)?.AsObject()
                   ?? throw new InvalidOperationException("项目文件已损坏，无法改名");
        if (node["project"] is JsonObject pj)
        {
            pj["name"] = name;
            pj["id"] = id;   // 归一：内容 id 以文件名为准，修复历史上被写乱的 project.id
        }
        else
            node["project"] = new JsonObject
            {
                ["id"] = id,
                ["name"] = name,
                ["createdAt"] = info.CreatedAt.ToString("o"),
                ["modifiedAt"] = info.ModifiedAt.ToString("o"),
            };
        WriteAtomic(path, node.ToJsonString(WriteOptions));
        return info with { Name = name };
    }

    /// <summary>
    /// 删除项目：移到 <c>&lt;RootDirectory&gt;\.trash\</c>（重名时加时间戳后缀），不物理删除；
    /// .bak 也一并移走。项目不存在时什么也不做。.trash 里的文件不会在 <see cref="List"/> 里列出。
    /// </summary>
    public void Delete(string id)
    {
        var path = PathFor(id);
        var bak = BackupPathFor(path);
        if (!File.Exists(path) && !File.Exists(bak)) return;
        Directory.CreateDirectory(TrashDirectory);
        if (File.Exists(path)) MoveToTrash(path);
        if (File.Exists(bak)) MoveToTrash(bak);
    }

    /// <summary>把一个文件移进 .trash，重名时加时间戳后缀。</summary>
    private void MoveToTrash(string path)
    {
        var name = Path.GetFileName(path);
        var dest = Path.Combine(TrashDirectory, name);
        if (File.Exists(dest))
        {
            var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss-fff");
            dest = Path.Combine(TrashDirectory, $"{name}.{stamp}");
            int n = 1;
            while (File.Exists(dest))
                dest = Path.Combine(TrashDirectory, $"{name}.{stamp}-{n++}");
        }
        File.Move(path, dest);
    }

    // ── 原子写 / 备份 ─────────────────────────────────────────────────────────

    /// <summary>
    /// 原子写：写同目录 <c>&lt;path&gt;.tmp</c> → 落盘 → <c>File.Move(tmp, path, overwrite: true)</c>。
    /// 覆盖已有文件前，先把旧文件复制成 <c>&lt;path&gt;.bak</c>（只保留一份）。
    /// 写 tmp 失败时删除 tmp 且不动原文件。
    /// </summary>
    private static void WriteAtomic(string path, string content)
    {
        var tmp = path + ".tmp";
        try
        {
            var bytes = new UTF8Encoding(false).GetBytes(content);
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                fs.Write(bytes, 0, bytes.Length);
                fs.Flush(flushToDisk: true);
            }

            // 备份旧文件（只保留一份 .bak）。旧文件不存在则无需备份。
            // 若主文件已经是坏的（例如刚从 .bak 恢复过），不能拿它覆盖掉还好的 .bak。
            if (File.Exists(path) && IsValidSceneJson(TryReadAllText(path)))
                File.Copy(path, BackupPathFor(path), overwrite: true);

            File.Move(tmp, path, overwrite: true);
        }
        catch
        {
            TryDelete(tmp);
            throw;
        }
    }

    private static string TryReadAllText(string path)
    {
        try { return File.ReadAllText(path); }
        catch { return string.Empty; }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { /* best effort */ }
    }

    /// <summary>读项目 JSON：主文件读得出来就用主文件；主文件读不出来（或不是合法存档）时回退 .bak。</summary>
    private static string ReadJsonWithFallback(string path)
    {
        IOException? primaryError = null;
        if (File.Exists(path))
        {
            try
            {
                var text = File.ReadAllText(path);
                if (IsValidSceneJson(text)) return text;
            }
            catch (IOException ex) { primaryError = ex; }
            catch (UnauthorizedAccessException ex) { primaryError = new IOException(ex.Message, ex); }
        }

        var bak = BackupPathFor(path);
        if (File.Exists(bak))
        {
            try
            {
                var text = File.ReadAllText(bak);
                if (IsValidSceneJson(text)) return text;
            }
            catch (IOException) { /* fall through */ }
            catch (UnauthorizedAccessException) { /* fall through */ }
        }

        if (!File.Exists(path) && primaryError is null) throw new FileNotFoundException("找不到项目文件", path);
        if (primaryError is not null) throw primaryError;
        return File.ReadAllText(path);   // 让调用方拿到原始异常/文本（主文件在但读得出、只是坏）
    }

    /// <summary>是不是一份「读得出来」的项目 JSON（至少是 JSON 对象、elements 是数组）。</summary>
    private static bool IsValidSceneJson(string text)
    {
        try
        {
            using var doc = JsonDocument.Parse(text);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return false;
            return doc.RootElement.TryGetProperty("elements", out var el) && el.ValueKind == JsonValueKind.Array;
        }
        catch
        {
            return false;
        }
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

    /// <summary>
    /// 从项目文件里读出元信息；不是合法 JSON 对象时返回 false。
    /// <para><c>Id</c> 一律以文件名为准，由调用方用 <c>Path.GetFileNameWithoutExtension(主文件路径)</c> 传入
    /// （<paramref name="path"/> 可能是 .bak 回退文件，<paramref name="id"/> 仍是主文件名），
    /// 内容里的 <c>project.id</c> 只作历史遗留、不参与寻址（不再覆盖文件名推出的 id）。
    /// 其余显示信息（name / createdAt / modifiedAt / 计数 / 桌面尺寸）仍照旧从 <c>project</c> 块读取。
    /// .bak 回退走同一函数，回退时 id 仍取主文件名（不会变成「xxx.json」）。</para>
    /// </summary>
    private static bool TryReadInfo(string path, string id, out ProjectInfo info)
    {
        info = default!;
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
                // 注意：不读 project.id——id 以文件名为准，内容里的 project.id 只作历史遗留、不参与寻址。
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
