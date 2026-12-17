using System.Buffers.Binary;
using System.IO.Compression;

namespace OpticalBench.Render;

/// <summary>
/// 一帧离屏渲染结果：BGRA8888、行主序、首行在顶部（与 D3D11 读回一致），<see cref="Stride"/> 为每行字节数。
/// </summary>
public sealed class RenderImage
{
    /// <summary>BGRA 字节（每像素 4 字节：B、G、R、A）。</summary>
    public byte[] Pixels { get; }

    public int Width { get; }
    public int Height { get; }

    /// <summary>每行字节数（≥ Width × 4）。</summary>
    public int Stride { get; }

    /// <summary>像素总数。</summary>
    public int PixelCount => Width * Height;

    public RenderImage(byte[] pixels, int width, int height, int stride)
    {
        ArgumentNullException.ThrowIfNull(pixels);
        if (width <= 0 || height <= 0) throw new ArgumentOutOfRangeException(nameof(width), "图像尺寸必须为正。");
        if (stride < width * 4) throw new ArgumentOutOfRangeException(nameof(stride), "Stride 小于一行像素宽度。");
        if (pixels.Length < (long)stride * height) throw new ArgumentException("像素缓冲区小于 stride × height。", nameof(pixels));
        Pixels = pixels;
        Width = width;
        Height = height;
        Stride = stride;
    }

    /// <summary>解构为 (像素, stride)。</summary>
    public void Deconstruct(out byte[] pixels, out int stride)
    {
        pixels = Pixels;
        stride = Stride;
    }

    /// <summary>取指定像素的 0xAARRGGBB（便于测试断言）。</summary>
    public uint GetArgb(int x, int y)
    {
        if ((uint)x >= (uint)Width) throw new ArgumentOutOfRangeException(nameof(x));
        if ((uint)y >= (uint)Height) throw new ArgumentOutOfRangeException(nameof(y));
        int i = y * Stride + x * 4;
        return ((uint)Pixels[i + 3] << 24) | ((uint)Pixels[i + 2] << 16) | ((uint)Pixels[i + 1] << 8) | Pixels[i];
    }

    /// <summary>把当前帧编码成最小 PNG（8 位 RGBA、无滤波）写入磁盘。</summary>
    public void SavePng(string path) => PngWriter.WriteBgra(path, Pixels, Width, Height, Stride);
}

/// <summary>
/// 不依赖 SkiaSharp / System.Drawing 的最小 PNG 编码器：只用 <see cref="ZLibStream"/> 做 zlib 压缩。
/// 输出为 8 位 RGBA（颜色类型 6），sRGB 样本原样写入。
/// </summary>
public static class PngWriter
{
    private static readonly byte[] Signature = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };

    private static readonly uint[] CrcTable = BuildCrcTable();

    private static uint[] BuildCrcTable()
    {
        var table = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            uint c = n;
            for (int k = 0; k < 8; k++)
                c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            table[n] = c;
        }
        return table;
    }

    private static uint Crc32(ReadOnlySpan<byte> data, uint seed = 0xFFFFFFFFu)
    {
        uint c = seed;
        foreach (byte b in data)
            c = CrcTable[(c ^ b) & 0xFF] ^ (c >> 8);
        return c ^ 0xFFFFFFFFu;
    }

    /// <summary>把 BGRA 像素（首行顶部、每行 <paramref name="stride"/> 字节）编码为 PNG 字节。</summary>
    public static byte[] EncodeBgra(ReadOnlySpan<byte> bgra, int width, int height, int stride)
    {
        if (width <= 0 || height <= 0) throw new ArgumentOutOfRangeException(nameof(width), "图像尺寸必须为正。");
        if (stride < width * 4) throw new ArgumentOutOfRangeException(nameof(stride));
        if (bgra.Length < (long)stride * height) throw new ArgumentException("像素缓冲区小于 stride × height。", nameof(bgra));

        // 1) 原始扫描线：每行 1 字节滤波类型（0 = None）+ RGBA 像素（BGRA → RGBA）
        int rowBytes = width * 4;
        var raw = new byte[(long)(rowBytes + 1) * height <= int.MaxValue ? (rowBytes + 1) * height : throw new ArgumentException("图像过大。")];
        int di = 0;
        for (int y = 0; y < height; y++)
        {
            raw[di++] = 0;
            int si = y * stride;
            for (int x = 0; x < width; x++)
            {
                byte b = bgra[si], g = bgra[si + 1], r = bgra[si + 2], a = bgra[si + 3];
                raw[di++] = r;
                raw[di++] = g;
                raw[di++] = b;
                raw[di++] = a;
                si += 4;
            }
        }

        // 2) zlib 压缩（ZLibStream 自带 RFC 1950 头与 Adler-32 校验）
        byte[] compressed;
        using (var ms = new MemoryStream())
        {
            using (var z = new ZLibStream(ms, CompressionLevel.Optimal, leaveOpen: true))
                z.Write(raw, 0, raw.Length);
            compressed = ms.ToArray();
        }

        // 3) 组装 PNG 块：IHDR / IDAT / IEND
        using var output = new MemoryStream(compressed.Length + 128);
        output.Write(Signature);
        Span<byte> ihdr = stackalloc byte[13];
        BinaryPrimitives.WriteUInt32BigEndian(ihdr[0..4], (uint)width);
        BinaryPrimitives.WriteUInt32BigEndian(ihdr[4..8], (uint)height);
        ihdr[8] = 8;   // 位深
        ihdr[9] = 6;   // 颜色类型：真彩色带 alpha
        ihdr[10] = 0;  // 压缩方法：deflate
        ihdr[11] = 0;  // 滤波方法
        ihdr[12] = 0;  // 非隔行
        WriteChunk(output, "IHDR", ihdr);
        WriteChunk(output, "IDAT", compressed);
        WriteChunk(output, "IEND", ReadOnlySpan<byte>.Empty);
        return output.ToArray();
    }

    /// <summary>把 BGRA 像素编码成 PNG 写入 <paramref name="path"/>。</summary>
    public static void WriteBgra(string path, ReadOnlySpan<byte> bgra, int width, int height, int stride)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var bytes = EncodeBgra(bgra, width, height, stride);
        File.WriteAllBytes(path, bytes);
    }

    private static void WriteChunk(Stream stream, string type, ReadOnlySpan<byte> data)
    {
        Span<byte> len = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(len, (uint)data.Length);
        stream.Write(len);

        Span<byte> typeBytes = stackalloc byte[4];
        for (int i = 0; i < 4; i++) typeBytes[i] = (byte)type[i];
        stream.Write(typeBytes);
        if (!data.IsEmpty) stream.Write(data);

        uint crc = Crc32(typeBytes);
        crc = Crc32(data, crc ^ 0xFFFFFFFFu); // 继续累计：等价于对 type + data 一次求 CRC
        Span<byte> crcBytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(crcBytes, crc);
        stream.Write(crcBytes);
    }
}
