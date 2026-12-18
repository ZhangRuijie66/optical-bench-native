using System.Numerics;
using System.Text.Json;
using OpticalBench.Core.Assembly;
using OpticalBench.Core.Model;

namespace OpticalBench.Core.Presets;

/// <summary>预设概要（界面工具栏按钮用）。</summary>
/// <param name="Id">预设 id，与网站 <c>data-act</c> 一致（如 <c>preset-lens</c>）</param>
/// <param name="Label">按钮文案（如「示例·成像」）</param>
/// <param name="Title">悬停提示</param>
/// <param name="ElementCount">元件数</param>
public sealed record PresetInfo(string Id, string Label, string Title, int ElementCount);

/// <summary>
/// 预设库：读取嵌入资源 <c>Presets/presets.json</c>，按网站 <c>loadPreset</c> 的语义
/// （<c>defaultsFor(type)</c> + 增量覆盖）构建场景。
/// </summary>
public static class PresetLibrary
{
    private const string ResourceName = "OpticalBench.Core.Presets.presets.json";

    private static readonly Lazy<PresetStore> Store = new(LoadStore, LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>全部预设（顺序与 JSON 中一致）。</summary>
    public static IReadOnlyList<PresetInfo> All => Store.Value.Infos;

    /// <summary>按 id 查找预设；不存在返回 null。</summary>
    public static PresetInfo? Find(string id) =>
        All.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.Ordinal));

    /// <summary>按 id 载入预设，返回全新场景。</summary>
    /// <exception cref="ArgumentException">未知预设 id</exception>
    /// <exception cref="FormatException">预设数据格式不正确</exception>
    public static Scene Load(string id)
    {
        var doc = Store.Value.Documents.FirstOrDefault(d => string.Equals(d.Id, id, StringComparison.Ordinal))
                  ?? throw new ArgumentException($"未知预设：{id}", nameof(id));

        var scene = new Scene();
        foreach (var def in doc.Elements)
        {
            var wireType = def.TryGetProperty("type", out var typeProp) ? typeProp.GetString() : null;
            if (string.IsNullOrEmpty(wireType))
                throw new FormatException($"预设「{id}」中有元素缺少 type 字段");

            var schema = ElementSchemas.Get(ElementTypeNames.Parse(wireType));

            var overrides = new Dictionary<string, object?>(StringComparer.Ordinal);
            Vector3? pos = null;
            double? yaw = null, pitch = null, roll = null;
            bool? faceBase = null;
            string? name = null;

            foreach (var prop in def.EnumerateObject())
            {
                switch (prop.Name)
                {
                    case "type":
                        break;
                    case "pos":
                        pos = ReadVector3(prop.Value, id);
                        break;
                    case "yaw":
                        yaw = ReadDouble(prop.Value, id, "yaw");
                        break;
                    case "pitch":
                        pitch = ReadDouble(prop.Value, id, "pitch");
                        break;
                    case "roll":
                        roll = ReadDouble(prop.Value, id, "roll");
                        break;
                    case "faceBase":
                        faceBase = prop.Value.ValueKind == JsonValueKind.True;
                        break;
                    case "name":
                        name = prop.Value.GetString();
                        break;
                    default:
                        overrides[prop.Name] = ReadScalar(prop.Value, id, prop.Name);
                        break;
                }
            }

            // 位置/姿态/名称属于元件字段而非参数包，先按 schema 默认创建，再覆盖
            var element = schema.Create(scene, sequenceKey: wireType, overrides: overrides);
            if (pos is { } p) element.Pos = p;
            if (yaw is { } y) element.Yaw = y;
            if (pitch is { } pt) element.Pitch = pt;
            if (roll is { } r) element.Roll = r;
            if (faceBase is { } fb) element.FaceBase = fb;
            if (!string.IsNullOrEmpty(name)) element.Name = name;

            scene.Add(element);
        }

        return scene;
    }

    private sealed record PresetDoc(string Id, string Label, string Title, IReadOnlyList<JsonElement> Elements);

    private sealed record PresetStore(IReadOnlyList<PresetInfo> Infos, IReadOnlyList<PresetDoc> Documents);

    private static PresetStore LoadStore()
    {
        var assembly = typeof(PresetLibrary).Assembly;
        using var stream = assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException(
                $"找不到嵌入资源 {ResourceName}；可用资源：{string.Join(", ", assembly.GetManifestResourceNames())}");

        using var json = JsonDocument.Parse(stream);
        if (!json.RootElement.TryGetProperty("presets", out var presets) ||
            presets.ValueKind != JsonValueKind.Array)
            throw new FormatException("presets.json 缺少 presets 数组");

        var docs = new List<PresetDoc>();
        var infos = new List<PresetInfo>();
        foreach (var preset in presets.EnumerateArray())
        {
            var id = preset.GetProperty("id").GetString() ?? throw new FormatException("预设缺少 id");
            var label = preset.TryGetProperty("label", out var l) ? l.GetString() ?? id : id;
            var title = preset.TryGetProperty("title", out var t) ? t.GetString() ?? label : label;
            if (!preset.TryGetProperty("elements", out var elements) ||
                elements.ValueKind != JsonValueKind.Array)
                throw new FormatException($"预设「{id}」缺少 elements 数组");

            var list = elements.EnumerateArray().Select(e => e.Clone()).ToArray();
            docs.Add(new PresetDoc(id, label, title, list));
            infos.Add(new PresetInfo(id, label, title, list.Length));
        }

        return new PresetStore(infos, docs);
    }

    private static Vector3 ReadVector3(JsonElement value, string presetId)
    {
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() < 3)
            throw new FormatException($"预设「{presetId}」的 pos 必须是三元数组");
        return new Vector3(
            (float)value[0].GetDouble(),
            (float)value[1].GetDouble(),
            (float)value[2].GetDouble());
    }

    private static double ReadDouble(JsonElement value, string presetId, string field) =>
        value.ValueKind == JsonValueKind.Number
            ? value.GetDouble()
            : throw new FormatException($"预设「{presetId}」的 {field} 必须是数字");

    private static object ReadScalar(JsonElement value, string presetId, string field) => value.ValueKind switch
    {
        JsonValueKind.Number => value.GetDouble(),
        JsonValueKind.String => value.GetString() ?? string.Empty,
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        _ => throw new FormatException($"预设「{presetId}」的 {field} 类型不支持（{value.ValueKind}）"),
    };
}
