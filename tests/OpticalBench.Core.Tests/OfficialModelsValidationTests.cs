using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using OpticalBench.Core.Catalog;

namespace OpticalBench.Core.Tests;

public sealed class OfficialModelsValidationTests
{
    /// <summary>最小合法包：1 个条目（3 顶点、1 个三角形、uint16 索引），bin = pos(36) + nrm(36) + idx(6)。</summary>
    private static (byte[] Json, byte[] Bin) MinimalPackage(
        bool withHash = false, string? overrideHash = null,
        int verts = 3, int tris = 1, int pos = 0, int nrm = 36, int idx = 72,
        bool idx16 = true, long? totalTris = 1, string bbox = "[0,0,0,1,1,1]")
    {
        var bin = new byte[78];
        float[] p = [1f, 2f, 3f, 4f, 5f, 6f, 7f, 8f, 9f];
        for (int i = 0; i < 9; i++)
            BinaryPrimitives.WriteSingleLittleEndian(bin.AsSpan(i * 4), p[i]);
        // 索引：三角形 (0,1,2)
        if (idx + 6 <= bin.Length)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(bin.AsSpan(idx), 0);
            BinaryPrimitives.WriteUInt16LittleEndian(bin.AsSpan(idx + 2), 1);
            BinaryPrimitives.WriteUInt16LittleEndian(bin.AsSpan(idx + 4), 2);
        }
        string hashProp = withHash || overrideHash is not null
            ? $",\"binSha256\":\"{overrideHash ?? Convert.ToHexString(SHA256.HashData(bin)).ToLowerInvariant()}\""
            : "";
        string json = "{"
            + "\"totalTris\":" + (totalTris?.ToString() ?? "null") + hashProp + ","
            + "\"models\":{\"T\":{"
            + $"\"verts\":{verts},\"tris\":{tris},\"pos\":{pos},\"nrm\":{nrm},\"idx\":{idx},\"idx16\":{idx16.ToString().ToLowerInvariant()},"
            + $"\"bbox\":{bbox}"
            + "}}}";
        return (Encoding.UTF8.GetBytes(json), bin);
    }

    [Fact]
    public void Parse_MinimalPackage_DecodesGeometry()
    {
        var (json, bin) = MinimalPackage();

        var parsed = OfficialModels.ParsePackage(json, bin);

        var m = Assert.Single(parsed).Value;
        Assert.Equal("T", m.Key);
        Assert.Equal(3, m.Positions.Length);
        Assert.Equal(3, m.Normals.Length);
        Assert.Equal(3, m.Indices.Length);
        Assert.Equal(1, m.TriangleCount);
        Assert.Equal(1f, m.Positions[0].X);
        Assert.Equal(9f, m.Positions[2].Z);
        Assert.Equal(new uint[] { 0, 1, 2 }, m.Indices);
        Assert.Equal(new[] { 0f, 0f, 0f, 1f, 1f, 1f }, m.Bbox);
    }

    [Fact]
    public void Parse_BinSha256Matches_Succeeds()
    {
        var (json, bin) = MinimalPackage(withHash: true);
        var parsed = OfficialModels.ParsePackage(json, bin);
        Assert.Single(parsed);
    }

    [Fact]
    public void Parse_BinSha256Mismatch_Throws()
    {
        var (json, bin) = MinimalPackage(overrideHash: new string('0', 64));
        var ex = Assert.Throws<InvalidDataException>(() => OfficialModels.ParsePackage(json, bin));
        Assert.Contains("SHA-256", ex.Message);
    }

    [Fact]
    public void Parse_OffsetOutOfRange_ThrowsWithKey()
    {
        var (json, bin) = MinimalPackage(idx: 9999);
        var ex = Assert.Throws<InvalidDataException>(() => OfficialModels.ParsePackage(json, bin));
        Assert.Contains("T", ex.Message);
        Assert.Contains("超出", ex.Message);
    }

    [Fact]
    public void Parse_Idx16WithTooManyVerts_Throws()
    {
        var (json, bin) = MinimalPackage(verts: 65537, tris: 1, idx: 0, idx16: true);
        var ex = Assert.Throws<InvalidDataException>(() => OfficialModels.ParsePackage(json, bin));
        Assert.Contains("65536", ex.Message);
    }

    [Fact]
    public void Parse_TotalTrisMismatch_Throws()
    {
        var (json, bin) = MinimalPackage(totalTris: 7);
        var ex = Assert.Throws<InvalidDataException>(() => OfficialModels.ParsePackage(json, bin));
        Assert.Contains("totalTris", ex.Message);
    }

    [Fact]
    public void Parse_BboxMinGreaterThanMax_Throws()
    {
        var (json, bin) = MinimalPackage(bbox: "[2,0,0,1,1,1]");
        var ex = Assert.Throws<InvalidDataException>(() => OfficialModels.ParsePackage(json, bin));
        Assert.Contains("bbox", ex.Message);
    }

    [Fact]
    public void ShippedPack_ParsesAndCarriesMatchingBinSha256()
    {
        var asm = typeof(OfficialModels).Assembly;
        using var js = asm.GetManifestResourceStream("OpticalBench.Core.Assets.Thorlabs.models.json")!;
        using var bs = asm.GetManifestResourceStream("OpticalBench.Core.Assets.Thorlabs.models.bin")!;
        using var jms = new MemoryStream(); js.CopyTo(jms);
        using var bms = new MemoryStream(); bs.CopyTo(bms);
        byte[] jsonBytes = jms.ToArray();
        byte[] binBytes = bms.ToArray();

        var parsed = OfficialModels.ParsePackage(jsonBytes, binBytes);

        Assert.Equal(53, parsed.Count);
        Assert.True(parsed.ContainsKey("K5X1-CELL"));
        using var doc = JsonDocument.Parse(jsonBytes);
        Assert.True(doc.RootElement.TryGetProperty("binSha256", out var sha));
        Assert.Equal(Convert.ToHexString(SHA256.HashData(binBytes)).ToLowerInvariant(), sha.GetString());
        Assert.Equal(484769L, doc.RootElement.GetProperty("totalTris").GetInt64());
    }
}
