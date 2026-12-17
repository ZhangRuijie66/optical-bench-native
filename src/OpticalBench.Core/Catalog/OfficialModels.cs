using System.Buffers.Binary;
using System.Diagnostics;
using System.Numerics;
using System.Text.Json;

namespace OpticalBench.Core.Catalog;

/// <summary>单个官方 STEP 转换模型的网格与元信息（局部坐标，单位 mm，已居中）。</summary>
public sealed class OfficialModel
{
    public required string Key { get; init; }
    public required string Part { get; init; }
    public required string Material { get; init; }
    public required Vector3[] Positions { get; init; }
    public required Vector3[] Normals { get; init; }
    public required uint[] Indices { get; init; }

    /// <summary>[minX, minY, minZ, maxX, maxY, maxZ]。</summary>
    public required float[] Bbox { get; init; }

    public float Bottom => Bbox[1];
    public float Height => Bbox[5] - Bbox[2];
    public int TriangleCount => Indices.Length / 3;
}

/// <summary>
/// Thorlabs 官方 STEP 模型包加载器。数据来自嵌入资源
/// <c>OpticalBench.Core.Assets.Thorlabs.models.json/.bin</c>，与网站 <c>js/official.js</c> 同源。
/// 加载失败时整个包视为不可用，调用点自动退回程序化几何（与网站一致）。
/// </summary>
public static class OfficialModels
{
    private const string JsonResource = "OpticalBench.Core.Assets.Thorlabs.models.json";
    private const string BinResource = "OpticalBench.Core.Assets.Thorlabs.models.bin";

    private static readonly object Gate = new();
    private static Dictionary<string, OfficialModel> _models = new(StringComparer.Ordinal);
    private static bool _loaded;
    private static bool _unavailableForTesting;
    private static string? _lastError;

    /// <summary>是否成功加载了官方模型包。</summary>
    public static bool Loaded { get { lock (Gate) { EnsureLoaded(); return _loaded; } } }

    /// <summary>已加载模型数量。</summary>
    public static int Count { get { lock (Gate) { EnsureLoaded(); return _models.Count; } } }

    /// <summary>全部模型 key（顺序不保证）。</summary>
    public static IReadOnlyCollection<string> Keys { get { lock (Gate) { EnsureLoaded(); return _models.Keys.ToArray(); } } }

    /// <summary>最近一次加载失败原因（成功时为 null）。</summary>
    public static string? LastError { get { lock (Gate) { EnsureLoaded(); return _lastError; } } }

    public static bool Has(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        lock (Gate) { EnsureLoaded(); return _models.ContainsKey(key); }
    }

    public static OfficialModel? Get(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        lock (Gate)
        {
            EnsureLoaded();
            return _models.TryGetValue(key, out var m) ? m : null;
        }
    }

    /// <summary>
    /// 测试钩子：把模型包临时视为不可用，用于验证「加载失败 → 程序化几何回退」路径。
    /// 传 false 会重新从嵌入资源加载。
    /// </summary>
    public static void SetUnavailableForTesting(bool unavailable)
    {
        lock (Gate)
        {
            _unavailableForTesting = unavailable;
            if (unavailable)
            {
                _models = new Dictionary<string, OfficialModel>(StringComparer.Ordinal);
                _loaded = false;
                _lastError = "测试钩子：强制关闭官方模型包";
            }
            else
            {
                _models = new Dictionary<string, OfficialModel>(StringComparer.Ordinal);
                _loaded = false;
                _lastError = null;
                LoadCore();
            }
        }
    }

    private static void EnsureLoaded()
    {
        if (_loaded || _lastError is not null && !_unavailableForTesting) return;
        if (_unavailableForTesting) return;
        LoadCore();
    }

    private static void LoadCore()
    {
        try
        {
            var asm = typeof(OfficialModels).Assembly;
            using var jsonStream = asm.GetManifestResourceStream(JsonResource)
                ?? throw new InvalidOperationException($"缺少嵌入资源 {JsonResource}");
            using var binStream = asm.GetManifestResourceStream(BinResource)
                ?? throw new InvalidOperationException($"缺少嵌入资源 {BinResource}");
            using var json = JsonDocument.Parse(jsonStream);
            using var binMs = new MemoryStream();
            binStream.CopyTo(binMs);
            var bytes = binMs.ToArray();

            var parsed = new Dictionary<string, OfficialModel>(StringComparer.Ordinal);
            foreach (var entry in json.RootElement.GetProperty("models").EnumerateObject())
            {
                var m = entry.Value;
                int verts = m.GetProperty("verts").GetInt32();
                int tris = m.GetProperty("tris").GetInt32();
                int pos = m.GetProperty("pos").GetInt32();
                int nrm = m.GetProperty("nrm").GetInt32();
                int idx = m.GetProperty("idx").GetInt32();
                bool idx16 = m.GetProperty("idx16").GetBoolean();

                var positions = new Vector3[verts];
                var normals = new Vector3[verts];
                var indices = new uint[tris * 3];
                ReadPositions(bytes.AsSpan(pos), positions);
                ReadNormals(bytes.AsSpan(nrm), normals);
                ReadIndices(bytes.AsSpan(idx), indices, idx16);

                var bboxJson = m.GetProperty("bbox");
                var bbox = new float[6];
                int bi = 0;
                foreach (var v in bboxJson.EnumerateArray()) bbox[bi++] = v.GetSingle();

                parsed[entry.Name] = new OfficialModel
                {
                    Key = entry.Name,
                    Part = m.TryGetProperty("part", out var p) ? p.GetString() ?? entry.Name : entry.Name,
                    Material = m.TryGetProperty("material", out var mat) ? mat.GetString() ?? "black" : "black",
                    Positions = positions,
                    Normals = normals,
                    Indices = indices,
                    Bbox = bbox,
                };
            }

            _models = parsed;
            _loaded = true;
            _lastError = null;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _models = new Dictionary<string, OfficialModel>(StringComparer.Ordinal);
            _loaded = false;
            _lastError = ex.Message;
            Trace.TraceWarning($"[OpticalBench.Core] 官方模型包加载失败，使用程序化几何：{ex}");
        }
    }

    private static void ReadPositions(ReadOnlySpan<byte> src, Vector3[] dst)
    {
        for (int i = 0; i < dst.Length; i++)
        {
            int o = i * 12;
            dst[i] = new Vector3(
                BinaryPrimitives.ReadSingleLittleEndian(src.Slice(o, 4)),
                BinaryPrimitives.ReadSingleLittleEndian(src.Slice(o + 4, 4)),
                BinaryPrimitives.ReadSingleLittleEndian(src.Slice(o + 8, 4)));
        }
    }

    private static void ReadNormals(ReadOnlySpan<byte> src, Vector3[] dst)
    {
        for (int i = 0; i < dst.Length; i++)
        {
            int o = i * 3;
            var n = new Vector3(
                Math.Max(-1f, src[o] / 127f),
                Math.Max(-1f, src[o + 1] / 127f),
                Math.Max(-1f, src[o + 2] / 127f));
            dst[i] = n.LengthSquared() > 1e-8f ? Vector3.Normalize(n) : Vector3.UnitZ;
        }
    }

    private static void ReadIndices(ReadOnlySpan<byte> src, uint[] dst, bool idx16)
    {
        if (idx16)
        {
            for (int i = 0; i < dst.Length; i++)
                dst[i] = BinaryPrimitives.ReadUInt16LittleEndian(src.Slice(i * 2, 2));
        }
        else
        {
            for (int i = 0; i < dst.Length; i++)
                dst[i] = BinaryPrimitives.ReadUInt32LittleEndian(src.Slice(i * 4, 4));
        }
    }
}
