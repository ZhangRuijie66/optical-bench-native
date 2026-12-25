using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json;
using OpticalBench.Core.Assembly;
using OpticalBench.Core.Catalog;
using OpticalBench.Core.Model;
using OpticalBench.Core.Render;

namespace OpticalBench.Core.Serialization;

/// <summary>
/// 存档 JSON 读写。字段名与网站完全一致：
/// 顶层 app/version/elements；元件的 id/type/name/visible/pos/yaw/pitch/roll/faceBase，
/// 以及 mount/tube/post/stage 等参数一律**平铺为顶层字段**（不是嵌套 params 对象）。
/// </summary>
public static class SceneJson
{
    private static readonly HashSet<string> CoreKeys = new(StringComparer.Ordinal)
    {
        "id", "type", "name", "visible", "pos", "yaw", "pitch", "roll", "faceBase",
        "mountId",
    };

    /// <summary>
    /// 导出存档。格式与网站兼容：顶层 app/version/elements，元件参数平铺；
    /// 新模型额外写出 <c>parts</c> 数组（零件）与元件的 <c>mountId</c>（装在哪个镜架上）。
    /// <para>
    /// 场景里有零件时，写出 JSON 中附上旧的元件结构件字段（mount / post / holder / stage /
    /// postSlide / 压块三件套），这样网站版读同一份存档仍然能画出整套结构件。
    /// 本方法只读、不改活场景：派生的旧字段只叠加在导出副本上（A7），因此也可直接用作脏判定签名。
    /// </para>
    /// </summary>
    public static string Save(Scene scene)
    {
        ArgumentNullException.ThrowIfNull(scene);

        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
        {
            writer.WriteStartObject();
            writer.WriteString("app", "optical-bench");
            writer.WriteNumber("version", 1);

            // 平台底板规格（可选，旧档没有 → 用默认 1200×800）
            writer.WriteStartObject("table");
            writer.WriteNumber("sizeX", scene.Table.SizeX);
            writer.WriteNumber("sizeY", scene.Table.SizeY);
            writer.WriteNumber("thickness", scene.Table.Thickness);
            writer.WriteNumber("holePitch", scene.Table.HolePitch);
            writer.WriteNumber("holeDiameter", scene.Table.HoleDiameter);
            writer.WriteEndObject();

            if (scene.Parts.Count > 0)
            {
                writer.WriteStartArray("parts");
                foreach (var part in scene.Parts)
                {
                    writer.WriteStartObject();
                    writer.WriteString("id", part.Id);
                    writer.WriteString("kind", PartKindNames.ToWireName(part.Kind));
                    writer.WriteString("model", part.ModelKey);
                    writer.WriteString("name", part.Name);
                    writer.WriteBoolean("visible", part.Visible);
                    writer.WriteStartArray("pos");
                    writer.WriteNumberValue(part.Pos.X);
                    writer.WriteNumberValue(part.Pos.Y);
                    writer.WriteNumberValue(part.Pos.Z);
                    writer.WriteEndArray();
                    if (part.ParentId is not null) writer.WriteString("parent", part.ParentId);
                    foreach (var kv in part.Params.ToDictionary())
                    {
                        if (kv.Key.StartsWith("_", StringComparison.Ordinal)) continue;
                        switch (kv.Value)
                        {
                            case double d: writer.WriteNumber(kv.Key, d); break;
                            case int i: writer.WriteNumber(kv.Key, i); break;
                            case bool b: writer.WriteBoolean(kv.Key, b); break;
                            case string s: writer.WriteString(kv.Key, s); break;
                            default: writer.WriteString(kv.Key, Convert.ToString(kv.Value, CultureInfo.InvariantCulture) ?? string.Empty); break;
                        }
                    }
                    writer.WriteEndObject();
                }
                writer.WriteEndArray();
            }

            writer.WriteStartArray("elements");

            foreach (var el in scene.Elements)
            {
                writer.WriteStartObject();
                writer.WriteString("id", el.Id);
                writer.WriteString("type", ElementTypeNames.ToWireName(el.Type));
                writer.WriteString("name", el.Name);
                writer.WriteBoolean("visible", el.Visible);
                writer.WriteStartArray("pos");
                writer.WriteNumberValue(el.Pos.X);
                writer.WriteNumberValue(el.Pos.Y);
                writer.WriteNumberValue(el.Pos.Z);
                writer.WriteEndArray();
                writer.WriteNumber("yaw", el.Yaw);
                writer.WriteNumber("pitch", el.Pitch);
                writer.WriteNumber("roll", el.Roll);
                writer.WriteBoolean("faceBase", el.FaceBase);
                if (el.MountPartId is not null) writer.WriteString("mountId", el.MountPartId);

                // 结构件与参数平铺到顶层，与网站读档兼容；派生旧参数叠加在副本上，不改 el.Params
                var values = el.Params.ToDictionary();
                values.Remove("mount");   // 一律以派生结果为准（含 D9 的 mount=none），不留陈旧值
                foreach (var kv in LegacyAssembly.LegacyParamsFor(scene, el))
                    values[kv.Key] = kv.Value;
                foreach (var kv in values)
                {
                    if (CoreKeys.Contains(kv.Key) || kv.Key.StartsWith("_", StringComparison.Ordinal)) continue;
                    switch (kv.Value)
                    {
                        case double d: writer.WriteNumber(kv.Key, d); break;
                        case int i: writer.WriteNumber(kv.Key, i); break;
                        case bool b: writer.WriteBoolean(kv.Key, b); break;
                        case string s: writer.WriteString(kv.Key, s); break;
                        default: writer.WriteString(kv.Key, Convert.ToString(kv.Value, CultureInfo.InvariantCulture) ?? string.Empty); break;
                    }
                }
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    /// <summary>
    /// 宽松读档：缺字段按 schema 补默认；pos 支持三元数组或 x/y/z 对象。
    /// <para>
    /// <b>schema 未声明的字段按标量原样保留</b>（number/string/bool），与网站一致——
    /// 网站存档会写出元件的全部自有字段（典型如激光的 <c>numRays</c>、<c>white</c>、光源的 <c>fan</c>），
    /// 若读档时丢弃，显微预设往返存档后激光会退回兜底光线数而严重缺光。
    /// 数组/对象类型的未声明字段无法放进 <see cref="ParamBag"/>（仅标量），会被忽略。
    /// </para>
    /// <para>
    /// 容错：不认识的元件 <c>type</c> / 零件 <c>kind</c> 会被跳过（不再让整份存档打不开），
    /// 相关的告警由 <see cref="LoadWithWarnings"/> 返回；本重载丢弃告警，行为与旧版一致。
    /// </para>
    /// elements 不是数组或 JSON 非法时抛 FormatException（中文消息）。
    /// </summary>
    public static Scene Load(string json) => LoadWithWarnings(json).Scene;

    /// <summary>
    /// 容错读档 + 中文告警：除了 <see cref="Load(string)"/> 的行为外，还把读档时发现的问题
    /// （不认识的元件类型 / 零件种类被跳过、未知零件型号、重复 id、一架多件、parent 成环……）
    /// 以文本形式返回，供界面提示用户。结构非法（JSON 坏掉、elements 不是数组）仍抛 FormatException。
    /// </summary>
    public static (Scene Scene, IReadOnlyList<string> Warnings) LoadWithWarnings(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json);
        }
        catch (JsonException ex)
        {
            throw new FormatException("存档格式不正确：JSON 解析失败", ex);
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new FormatException("存档格式不正确：根节点必须是对象");
            if (!root.TryGetProperty("elements", out var array) || array.ValueKind != JsonValueKind.Array)
                throw new FormatException("存档格式不正确：elements 必须是数组");

            var scene = new Scene();
            var warnings = new List<string>();

            // 平台底板规格（可选）：没写就保持默认 1200×800。
            if (root.TryGetProperty("table", out var tableEl) && tableEl.ValueKind == JsonValueKind.Object)
            {
                var d = TableSpec.Default;
                scene.Table = d.WithSize(
                        DoubleOrNull(tableEl, "sizeX") ?? d.SizeX,
                        DoubleOrNull(tableEl, "sizeY") ?? d.SizeY)
                    with
                    {
                        Thickness = (float)(DoubleOrNull(tableEl, "thickness") ?? d.Thickness),
                        HolePitch = (float)(DoubleOrNull(tableEl, "holePitch") ?? d.HolePitch),
                        HoleDiameter = (float)(DoubleOrNull(tableEl, "holeDiameter") ?? d.HoleDiameter),
                    };
            }

            // 零件（可选）：新模型才有；旧存档没有这个数组，保持旧模型原样，由调用方决定是否转换。
            if (root.TryGetProperty("parts", out var partsArray) &&
                partsArray.ValueKind == JsonValueKind.Array)
            {
                int partIndex = 0;
                foreach (var item in partsArray.EnumerateArray())
                {
                    partIndex++;
                    if (item.ValueKind != JsonValueKind.Object)
                        throw new FormatException($"存档格式不正确：parts 第 {partIndex} 项必须是对象");
                    var part = ReadPart(item, partIndex, warnings, out bool skip);
                    if (skip || part is null) continue;
                    if (IsDuplicatePartId(scene, part.Id))
                    {
                        warnings.Add($"跳过 1 个重复 id 的零件（id={part.Id}）");
                        continue;
                    }
                    if (!PartLibrary.TryGet(part.ModelKey, out _))
                        warnings.Add($"未知的零件型号：{part.ModelKey}（第 {partIndex} 个零件，已保留）");
                    scene.Parts.Add(part);
                }
            }

            int index = 0;
            foreach (var item in array.EnumerateArray())
            {
                index++;
                if (item.ValueKind != JsonValueKind.Object)
                    throw new FormatException($"存档格式不正确：elements 第 {index} 项必须是对象");
                var typeText = StringOrNull(item, "type");
                var element = ReadElement(item, index, typeText, warnings);
                if (element is null) continue;
                if (IsDuplicateElementId(scene, element.Id))
                {
                    warnings.Add($"跳过 1 个重复 id 的元件（id={element.Id}）");
                    continue;
                }
                scene.Elements.Add(element);
            }

            ValidateMountConflicts(scene, warnings);
            BreakParentCycles(scene, warnings);
            return (scene, warnings);
        }
    }

    /// <summary>
    /// 读档并兼容旧模型：只有 elements、没有 parts 数组的旧存档（网站存档）按元件自带的结构件参数
    /// 生成整套零件，并对齐到同一光轴高度（每项都带数值型 postSlide 的新存档不对齐——沿用网站口径）。
    /// 打开项目 / 导入存档都走这里。
    /// </summary>
    public static Scene LoadAuto(string json) => LoadAutoWithWarnings(json).Scene;

    /// <summary>带告警的 <see cref="LoadAuto(string)"/>：读档容错 + 旧模型兼容，告警同 <see cref="LoadWithWarnings"/>。</summary>
    public static (Scene Scene, IReadOnlyList<string> Warnings) LoadAutoWithWarnings(string json)
    {
        var (scene, warnings) = LoadWithWarnings(json);
        // 新格式的存档一定带 table 块；没有 parts 又没有 table 的才是网站旧存档。
        // （新存档里可以只有「还没装到镜架的散件光学件」而没有零件，不能把它误当旧档转换。）
        if (scene.Parts.Count == 0 && scene.Elements.Count > 0 && !HasTableBlock(json))
        {
            double requestedZ = scene.Elements[0].Pos.Z;
            bool everyHasSlide = EveryElementHasPostSlide(json);
            LegacyAssembly.Convert(scene);
            if (!everyHasSlide) AssemblyResolver.AlignAxis(scene, requestedZ);
        }
        return (scene, warnings);
    }

    private static bool HasTableBlock(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("table", out _);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>原始存档 JSON 的 elements 是否每一项都带数值型 postSlide（网站「新存档」判据）。</summary>
    private static bool EveryElementHasPostSlide(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("elements", out var arr) ||
                arr.ValueKind != JsonValueKind.Array) return false;
            int n = 0;
            foreach (var item in arr.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) return false;
                if (!item.TryGetProperty("postSlide", out var v) ||
                    v.ValueKind != JsonValueKind.Number) return false;
                n++;
            }
            return n > 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>读一个元件；type 认不出来时返回 null（调用方已记告警），不再抛异常。</summary>
    private static OpticalElement? ReadElement(JsonElement item, int index, string? typeText, List<string> warnings)
    {
        if (!ElementTypeNames.TryParse(typeText, out var type))
        {
            warnings.Add($"跳过 1 个无法识别的元件（type={typeText ?? "(缺少 type)"}）");
            return null;
        }
        var schema = ElementSchemas.Get(type);
        var element = new OpticalElement
        {
            Id = StringOrNull(item, "id") ?? Scene.NewId(ElementTypeNames.ToWireName(type), index),
            Type = type,
            Name = StringOrNull(item, "name") ?? $"{schema.DisplayName} {index}",
            Visible = BoolOrNull(item, "visible") ?? true,
            FaceBase = BoolOrNull(item, "faceBase") ?? schema.FaceBase,
            Pos = ReadPos(item, schema.DefaultPos),
            Yaw = DoubleOrNull(item, "yaw") ?? schema.DefaultYaw,
            Pitch = DoubleOrNull(item, "pitch") ?? schema.DefaultPitch,
            Roll = DoubleOrNull(item, "roll") ?? schema.DefaultRoll,
            MountPartId = StringOrNull(item, "mountId"),
            Params = new ParamBag(),
        };

        // 先用 schema 默认值补齐（含 mount/tube/post/stage），再用存档中显式写入的值覆盖。
        var declared = new HashSet<string>(StringComparer.Ordinal);
        foreach (var spec in schema.Params)
        {
            declared.Add(spec.Key);
            // 注意：Default 为 null 的声明参数（如 postSlide）也要读存档里的值——
            // 它们只是"网站不给默认值"，不是"不读"。跳过读取会让新存档丢插入深度。
            if (spec.Default is not null) element.Params.SetValue(spec.Key, spec.Default);
            if (!item.TryGetProperty(spec.Key, out var value)) continue;
            switch (spec.Kind)
            {
                case ParamKind.Number:
                    if (value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number))
                        element.Params.Set(spec.Key, number);
                    break;
                case ParamKind.Checkbox:
                    if (value.ValueKind is JsonValueKind.True or JsonValueKind.False)
                        element.Params.Set(spec.Key, value.GetBoolean());
                    break;
                case ParamKind.Select:
                case ParamKind.Text:
                    if (value.ValueKind == JsonValueKind.String)
                        element.Params.Set(spec.Key, value.GetString() ?? string.Empty);
                    break;
            }
        }

        // schema 未声明的字段：按标量原样保留，保证与网站存档往返一致（见方法注释）
        foreach (var prop in item.EnumerateObject())
        {
            if (CoreKeys.Contains(prop.Name) || declared.Contains(prop.Name)) continue;
            if (prop.Name.StartsWith("_", StringComparison.Ordinal)) continue;   // 网站导出时本就丢弃
            switch (prop.Value.ValueKind)
            {
                case JsonValueKind.Number when prop.Value.TryGetDouble(out var number):
                    element.Params.Set(prop.Name, number);
                    break;
                case JsonValueKind.True:
                    element.Params.Set(prop.Name, true);
                    break;
                case JsonValueKind.False:
                    element.Params.Set(prop.Name, false);
                    break;
                case JsonValueKind.String:
                    element.Params.Set(prop.Name, prop.Value.GetString() ?? string.Empty);
                    break;
                // 数组/对象：ParamBag 只存标量，忽略
            }
        }
            return element;
        }

    /// <summary>读一个零件；kind 认不出来时记告警并返回 null（跳过该条），不再抛异常。</summary>
    private static Part? ReadPart(JsonElement item, int index, List<string> warnings, out bool skip)
    {
        skip = false;
        var kindText = StringOrNull(item, "kind");
        if (!PartKindNames.TryParse(kindText, out var kind))
        {
            warnings.Add($"跳过 1 个无法识别的零件（kind={kindText ?? "(缺少 kind)"}）");
            skip = true;
            return null;
        }
        var model = StringOrNull(item, "model");
        if (model is null)
        {
            warnings.Add($"跳过 1 个缺少 model 的零件（kind={kindText}）");
            skip = true;
            return null;
        }
        var part = new Part
        {
            Id = StringOrNull(item, "id") ?? Scene.NewId("part-" + model.ToLowerInvariant(), index),
            Kind = kind,
            ModelKey = model,
            Name = StringOrNull(item, "name") ?? model,
            Visible = BoolOrNull(item, "visible") ?? true,
            ParentId = StringOrNull(item, "parent"),
            Pos = ReadPos(item, Vector3.Zero),
            Params = new ParamBag(),
        };

        foreach (var prop in item.EnumerateObject())
        {
            if (prop.Name is "id" or "kind" or "model" or "name" or "visible" or "pos" or "parent") continue;
            if (prop.Name.StartsWith("_", StringComparison.Ordinal)) continue;
            switch (prop.Value.ValueKind)
            {
                case JsonValueKind.Number when prop.Value.TryGetDouble(out var number):
                    part.Params.Set(prop.Name, number);
                    break;
                case JsonValueKind.True:
                    part.Params.Set(prop.Name, true);
                    break;
                case JsonValueKind.False:
                    part.Params.Set(prop.Name, false);
                    break;
                case JsonValueKind.String:
                    part.Params.Set(prop.Name, prop.Value.GetString() ?? string.Empty);
                    break;
            }
        }
        return part;
    }

    // ── 结构校验（只记告警 + 安全处理，不抛异常）───────────────────────────

    private static bool IsDuplicateElementId(Scene scene, string id) =>
        scene.Elements.Any(e => string.Equals(e.Id, id, StringComparison.Ordinal));

    private static bool IsDuplicatePartId(Scene scene, string id) =>
        scene.Parts.Any(p => string.Equals(p.Id, id, StringComparison.Ordinal));

    /// <summary>一架多件：同一个镜架 id 被多个光学件挂上。保留第一件，其余脱挂并告警。</summary>
    private static void ValidateMountConflicts(Scene scene, List<string> warnings)
    {
        var seen = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var el in scene.Elements)
        {
            if (el.MountPartId is null) continue;
            if (seen.TryGetValue(el.MountPartId, out var first))
            {
                warnings.Add($"一架多件：镜架 {el.MountPartId} 上装了多个光学件（{first}、{el.Id}）：已保留 {first}，{el.Id} 已拆下");
                el.MountPartId = null;
                continue;
            }
            seen[el.MountPartId] = el.Id;
        }
    }

    /// <summary>
    /// parent 成环：沿 ParentId 追父链，追到自己则把成环那条的 ParentId 置空（避免解析死循环）并告警。
    /// </summary>
    private static void BreakParentCycles(Scene scene, List<string> warnings)
    {
        var byId = new Dictionary<string, Part>(StringComparer.Ordinal);
        foreach (var p in scene.Parts)
            if (!byId.ContainsKey(p.Id)) byId[p.Id] = p;

        foreach (var part in scene.Parts)
        {
            // 只从「还留着 ParentId 的」零件出发找环（已经断开的点自然不再成环）。
            if (part.ParentId is null) continue;
            var visited = new HashSet<string>(StringComparer.Ordinal) { part.Id };
            var cur = part;
            while (cur.ParentId is not null && byId.TryGetValue(cur.ParentId, out var parent))
            {
                if (!visited.Add(parent.Id))
                {
                    // 回到已访问的零件 → 有环。断开当前这条边（cur → parent）。
                    warnings.Add($"零件 parent 成环（{part.Id} → {cur.ParentId}）：已断开 {cur.Id} 的 parent");
                    cur.ParentId = null;
                    break;
                }
                cur = parent;
            }
        }
    }

    private static Vector3 ReadPos(JsonElement item, Vector3 fallback)
    {
        if (!item.TryGetProperty("pos", out var pos)) return fallback;
        if (pos.ValueKind == JsonValueKind.Array)
        {
            float x = fallback.X, y = fallback.Y, z = fallback.Z;
            int i = 0;
            foreach (var component in pos.EnumerateArray())
            {
                if (component.ValueKind == JsonValueKind.Number && component.TryGetDouble(out var d))
                {
                    if (i == 0) x = (float)d;
                    else if (i == 1) y = (float)d;
                    else if (i == 2) z = (float)d;
                }
                i++;
                if (i >= 3) break;
            }
            return new Vector3(x, y, z);
        }
        if (pos.ValueKind == JsonValueKind.Object)
        {
            return new Vector3(
                (float)(DoubleOrNull(pos, "x") ?? fallback.X),
                (float)(DoubleOrNull(pos, "y") ?? fallback.Y),
                (float)(DoubleOrNull(pos, "z") ?? fallback.Z));
        }
        return fallback;
    }

    private static string? StringOrNull(JsonElement obj, string key) =>
        obj.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static bool? BoolOrNull(JsonElement obj, string key) =>
        obj.TryGetProperty(key, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? v.GetBoolean()
            : null;

    private static double? DoubleOrNull(JsonElement obj, string key) =>
        obj.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d)
            ? d
            : null;
}
