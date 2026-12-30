using System.Buffers.Binary;
using System.Diagnostics;
using System.Numerics;
using System.Security.Cryptography;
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
            byte[] jsonBytes = ReadResourceBytes(JsonResource);
            byte[] binBytes = ReadResourceBytes(BinResource);
            _models = ParsePackage(jsonBytes, binBytes);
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

    private static byte[] ReadResourceBytes(string name)
    {
        var asm = typeof(OfficialModels).Assembly;
        using var s = asm.GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"缺少嵌入资源 {name}");
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        return ms.ToArray();
    }

    /// <summary>
    /// 解析并校验模型包：先整体校验再解码，任何不自洽都抛 <see cref="InvalidDataException"/>，
    /// 由 <see cref="LoadCore"/> 的 catch 统一记为「整包不可用」，不会读出错误的几何。
    /// 校验项：可选的 binSha256（models.bin 的 SHA-256，不一致即拒绝，防崩溃留下半新半旧的一对文件）、
    /// 每条目的顶点 / 三角形数、uint16 索引与顶点数、三段数据区间都在 bin 内、bbox 有限且 min ≤ max、总分 totalTris。
    /// </summary>
    internal static Dictionary<string, OfficialModel> ParsePackage(byte[] jsonBytes, byte[] binBytes)
    {
        ArgumentNullException.ThrowIfNull(jsonBytes);
        ArgumentNullException.ThrowIfNull(binBytes);

        using var json = JsonDocument.Parse(jsonBytes);
        var root = json.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("models.json 顶层不是对象");

        if (root.TryGetProperty("binSha256", out var shaEl))
        {
            string expect = shaEl.ValueKind == JsonValueKind.String ? (shaEl.GetString() ?? string.Empty).Trim() : string.Empty;
            string actual = Convert.ToHexString(SHA256.HashData(binBytes)).ToLowerInvariant();
            if (expect.Length != 64 || !string.Equals(expect, actual, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException(
                    $"模型包校验失败：models.bin 的 SHA-256（{actual}）与 models.json 的 binSha256（{expect}）不一致");
        }

        if (!root.TryGetProperty("models", out var modelsEl) || modelsEl.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("models.json 缺少 models 对象");

        var parsed = new Dictionary<string, OfficialModel>(StringComparer.Ordinal);
        long sumTris = 0;
        foreach (var entry in modelsEl.EnumerateObject())
        {
            string key = entry.Name;
            var m = entry.Value;
            if (m.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException($"模型条目 {key} 不是对象");

            int verts = m.GetProperty("verts").GetInt32();
            int tris = m.GetProperty("tris").GetInt32();
            int pos = m.GetProperty("pos").GetInt32();
            int nrm = m.GetProperty("nrm").GetInt32();
            int idx = m.GetProperty("idx").GetInt32();
            bool idx16 = m.GetProperty("idx16").GetBoolean();

            if (verts <= 0 || tris <= 0)
                throw new InvalidDataException($"模型条目 {key} 的 verts / tris 必须为正（实际 {verts} / {tris}）");
            if (idx16 && verts > 65536)
                throw new InvalidDataException($"模型条目 {key} 用 uint16 索引但顶点数 {verts} 超过 65536");

            long posEnd = (long)pos + verts * 12L;
            long nrmEnd = (long)nrm + verts * 3L;   // 法向是 int8×3
            long idxEnd = (long)idx + tris * 3L * (idx16 ? 2 : 4);
            if (pos < 0 || nrm < 0 || idx < 0 ||
                posEnd > binBytes.LongLength || nrmEnd > binBytes.LongLength || idxEnd > binBytes.LongLength)
                throw new InvalidDataException(
                    $"模型条目 {key} 的数据区间超出 models.bin（{binBytes.Length} 字节）：pos {pos}..{posEnd}、nrm {nrm}..{nrmEnd}、idx {idx}..{idxEnd}");

            if (!m.TryGetProperty("bbox", out var bboxEl) || bboxEl.ValueKind != JsonValueKind.Array || bboxEl.GetArrayLength() != 6)
                throw new InvalidDataException($"模型条目 {key} 的 bbox 必须是 6 个数");
            var bbox = new float[6];
            for (int i = 0; i < 6; i++)
            {
                double v = bboxEl[i].GetDouble();
                if (!double.IsFinite(v))
                    throw new InvalidDataException($"模型条目 {key} 的 bbox 第 {i} 个数不是有限值");
                bbox[i] = (float)v;
            }
            if (bbox[0] > bbox[3] || bbox[1] > bbox[4] || bbox[2] > bbox[5])
                throw new InvalidDataException($"模型条目 {key} 的 bbox 最小值大于最大值");

            var positions = new Vector3[verts];
            var normals = new Vector3[verts];
            var indices = new uint[tris * 3];
            ReadPositions(binBytes.AsSpan(pos), positions);
            ReadNormals(binBytes.AsSpan(nrm), normals);
            ReadIndices(binBytes.AsSpan(idx), indices, idx16);

            parsed[key] = new OfficialModel
            {
                Key = key,
                Part = m.TryGetProperty("part", out var p) ? p.GetString() ?? key : key,
                Material = m.TryGetProperty("material", out var mat) ? mat.GetString() ?? "black" : "black",
                Positions = positions,
                Normals = normals,
                Indices = indices,
                Bbox = bbox,
            };
            sumTris += tris;
        }

        if (root.TryGetProperty("totalTris", out var ttEl) && ttEl.ValueKind == JsonValueKind.Number &&
            ttEl.TryGetInt64(out long total) && total != sumTris)
            throw new InvalidDataException($"models.json 的 totalTris={total} 与各条目三角形数之和 {sumTris} 不一致");

        return parsed;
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
