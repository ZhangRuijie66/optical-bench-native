using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json;
using OpticalBench.Core.Model;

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
    };

    /// <summary>按网站 actions.save 的格式导出（带 app/version，2 空格缩进，丢弃 _ 开头键）。</summary>
    public static string Save(Scene scene)
    {
        ArgumentNullException.ThrowIfNull(scene);
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
        {
            writer.WriteStartObject();
            writer.WriteString("app", "optical-bench");
            writer.WriteNumber("version", 1);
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

                // 结构件与参数平铺到顶层，与网站读档兼容
                foreach (var kv in el.Params.ToDictionary())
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
    /// elements 不是数组或 JSON 非法时抛 FormatException（中文消息）。
    /// </summary>
    public static Scene Load(string json)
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
            int index = 0;
            foreach (var item in array.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                    throw new FormatException($"存档格式不正确：elements 第 {index + 1} 项必须是对象");
                scene.Elements.Add(ReadElement(item, index + 1));
                index++;
            }
            return scene;
        }
    }

    private static OpticalElement ReadElement(JsonElement item, int index)
    {
        var type = ElementTypeNames.Parse(StringOrNull(item, "type"));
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
