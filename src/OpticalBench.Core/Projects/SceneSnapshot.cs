using System.Numerics;
using System.Text;
using OpticalBench.Core.Model;
using OpticalBench.Core.Render;

namespace OpticalBench.Core.Projects;

/// <summary>解码出来的一份场景快照：只含 <see cref="Scene"/> 里属于场景状态的三项内容。</summary>
internal sealed record SceneSnapshotData(List<OpticalElement> Elements, List<Part> Parts, TableSpec Table);

/// <summary>
/// 撤销历史专用的场景快照编解码器（内部实现，不对外公开）。
/// <para>
/// <b>为什么不用 <see cref="Serialization.SceneJson"/>：</b>存档格式面向「与网站互通」，不是逐位快照——
/// <see cref="Serialization.SceneJson.Save"/> 会先把零件装配体回写成旧模型的元件参数（<b>会改活场景</b>），
/// 并且写出时跳过 <c>_</c> 开头的参数、把 <c>int</c> 参数读回来变成 <c>double</c>；读档还会按 schema 补默认、
/// 跳过未知类型、拆掉一架多件、断开 parent 环。用来做撤销会把用户没做过的改动带进历史。
/// </para>
/// <para>
/// 本编解码器用 <see cref="BinaryWriter"/> 做一次「字段齐全、类型齐全」的二进制序列化，再编码成 Base64 字符串保存：
/// <list type="bullet">
/// <item>元件：Id / Type / Name / Pos / Yaw / Pitch / Roll / Visible / FaceBase / MountPartId / 全部参数（含 <c>_</c> 开头的键）；</item>
/// <item>零件：Id / Kind / ModelKey / Name / Pos / ParentId / Visible / 全部参数（同轴组号 <c>axisGroup</c>、联动开关
/// <c>axisLinked</c>、各类微调螺丝参数都在 <see cref="Part.Params"/> 里，原样往返）；</item>
/// <item>台面：<see cref="TableSpec"/> 的五个字段；</item>
/// <item>参数值保留运行时类型（double / int / bool / string 分别打标记）；double / float 按 IEEE-754 位模式原样写入
/// （含 <c>-0.0</c>、次正规数、NaN / ∞），不是十进制文本解析，读回来逐位一致。</item>
/// </list>
/// 读取时<b>不做</b>任何校验或补全（不补 schema 默认、不修关系），保证「推入时什么样，还原时一模一样」。
/// </para>
/// </summary>
internal static class SceneSnapshot
{
    private static readonly byte[] Magic = "OBSNAP"u8.ToArray();
    private const int FormatVersion = 1;

    // 参数值类型标记：ParamBag 归一化后只可能有 double / int / bool / string 四种。
    private const byte TagDouble = 1;
    private const byte TagInt = 2;
    private const byte TagBool = 3;
    private const byte TagString = 4;

    /// <summary>单份快照里元件 / 零件 / 参数数量的上限（防损坏快照导致超大分配；正常场景远小于此值）。</summary>
    private const int MaxItems = 1_000_000;

    /// <summary>把当前场景序列化为一份不可变快照字符串。只读，不修改 <paramref name="scene"/>。</summary>
    public static string Capture(Scene scene)
    {
        ArgumentNullException.ThrowIfNull(scene);

        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
        {
            writer.Write(Magic);
            writer.Write(FormatVersion);

            var table = scene.Table;
            writer.Write(table.SizeX);
            writer.Write(table.SizeY);
            writer.Write(table.Thickness);
            writer.Write(table.HolePitch);
            writer.Write(table.HoleDiameter);

            writer.Write(scene.Elements.Count);
            foreach (var element in scene.Elements) WriteElement(writer, element);

            writer.Write(scene.Parts.Count);
            foreach (var part in scene.Parts) WritePart(writer, part);
        }
        return Convert.ToBase64String(stream.GetBuffer(), 0, (int)stream.Length);
    }

    /// <summary>
    /// 把快照字符串解码成全新的模型对象（与场景里现有对象不共享任何引用）。
    /// 快照损坏时抛 <see cref="InvalidDataException"/>，调用方应在改动场景之前完成解码。
    /// </summary>
    public static SceneSnapshotData Decode(string snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String(snapshot);
        }
        catch (FormatException ex)
        {
            throw new InvalidDataException("场景快照已损坏：不是有效的 Base64 数据。", ex);
        }

        try
        {
            using var reader = new BinaryReader(new MemoryStream(bytes, writable: false), Encoding.UTF8);

            var magic = reader.ReadBytes(Magic.Length);
            if (magic.Length != Magic.Length || !magic.AsSpan().SequenceEqual(Magic))
                throw new InvalidDataException("场景快照已损坏：文件头不匹配。");
            int version = reader.ReadInt32();
            if (version != FormatVersion)
                throw new InvalidDataException($"场景快照版本不受支持：{version}。");

            var table = new TableSpec(
                reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle(),
                reader.ReadSingle(), reader.ReadSingle());

            int elementCount = ReadCount(reader, "元件");
            var elements = new List<OpticalElement>(elementCount);
            for (int i = 0; i < elementCount; i++) elements.Add(ReadElement(reader));

            int partCount = ReadCount(reader, "零件");
            var parts = new List<Part>(partCount);
            for (int i = 0; i < partCount; i++) parts.Add(ReadPart(reader));

            return new SceneSnapshotData(elements, parts, table);
        }
        catch (EndOfStreamException ex)
        {
            throw new InvalidDataException("场景快照已损坏：数据不完整。", ex);
        }
        catch (FormatException ex)
        {
            throw new InvalidDataException("场景快照已损坏：字符串数据不合法。", ex);
        }
    }

    // ── 写 ──────────────────────────────────────────────────────────────────

    private static void WriteElement(BinaryWriter writer, OpticalElement element)
    {
        writer.Write(element.Id);
        writer.Write((int)element.Type);
        writer.Write(element.Name);
        WriteVector(writer, element.Pos);
        writer.Write(element.Yaw);
        writer.Write(element.Pitch);
        writer.Write(element.Roll);
        writer.Write(element.Visible);
        writer.Write(element.FaceBase);
        WriteNullableString(writer, element.MountPartId);
        WriteParams(writer, element.Params);
    }

    private static void WritePart(BinaryWriter writer, Part part)
    {
        writer.Write(part.Id);
        writer.Write((int)part.Kind);
        writer.Write(part.ModelKey);
        writer.Write(part.Name);
        WriteVector(writer, part.Pos);
        WriteNullableString(writer, part.ParentId);
        writer.Write(part.Visible);
        WriteParams(writer, part.Params);
    }

    private static void WriteVector(BinaryWriter writer, Vector3 value)
    {
        writer.Write(value.X);
        writer.Write(value.Y);
        writer.Write(value.Z);
    }

    private static void WriteNullableString(BinaryWriter writer, string? value)
    {
        writer.Write(value is not null);
        if (value is not null) writer.Write(value);
    }

    private static void WriteParams(BinaryWriter writer, ParamBag bag)
    {
        var values = bag.ToDictionary();
        writer.Write(values.Count);
        foreach (var kv in values)
        {
            writer.Write(kv.Key);
            switch (kv.Value)
            {
                case double d:
                    writer.Write(TagDouble);
                    writer.Write(d);
                    break;
                case int i:
                    writer.Write(TagInt);
                    writer.Write(i);
                    break;
                case bool b:
                    writer.Write(TagBool);
                    writer.Write(b);
                    break;
                case string s:
                    writer.Write(TagString);
                    writer.Write(s);
                    break;
                default:
                    // ParamBag.Normalize 只会产出上面四种值；走到这里说明 ParamBag 的实现变了，不能悄悄降级。
                    throw new InvalidOperationException(
                        $"场景快照不支持参数“{kv.Key}”的值类型 {kv.Value?.GetType().Name ?? "(null)"}。");
            }
        }
    }

    // ── 读 ──────────────────────────────────────────────────────────────────

    private static OpticalElement ReadElement(BinaryReader reader) => new()
    {
        Id = reader.ReadString(),
        Type = (ElementType)reader.ReadInt32(),
        Name = reader.ReadString(),
        Pos = ReadVector(reader),
        Yaw = reader.ReadDouble(),
        Pitch = reader.ReadDouble(),
        Roll = reader.ReadDouble(),
        Visible = reader.ReadBoolean(),
        FaceBase = reader.ReadBoolean(),
        MountPartId = ReadNullableString(reader),
        Params = ReadParams(reader),
    };

    private static Part ReadPart(BinaryReader reader) => new()
    {
        Id = reader.ReadString(),
        Kind = (PartKind)reader.ReadInt32(),
        ModelKey = reader.ReadString(),
        Name = reader.ReadString(),
        Pos = ReadVector(reader),
        ParentId = ReadNullableString(reader),
        Visible = reader.ReadBoolean(),
        Params = ReadParams(reader),
    };

    private static Vector3 ReadVector(BinaryReader reader) =>
        new(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());

    private static string? ReadNullableString(BinaryReader reader) =>
        reader.ReadBoolean() ? reader.ReadString() : null;

    private static ParamBag ReadParams(BinaryReader reader)
    {
        int count = ReadCount(reader, "参数");
        var bag = new ParamBag();
        for (int i = 0; i < count; i++)
        {
            string key = reader.ReadString();
            switch (reader.ReadByte())
            {
                case TagDouble: bag.Set(key, reader.ReadDouble()); break;
                case TagInt: bag.Set(key, reader.ReadInt32()); break;
                case TagBool: bag.Set(key, reader.ReadBoolean()); break;
                case TagString: bag.Set(key, reader.ReadString()); break;
                default: throw new InvalidDataException("场景快照已损坏：未知的参数值类型标记。");
            }
        }
        return bag;
    }

    private static int ReadCount(BinaryReader reader, string what)
    {
        int count = reader.ReadInt32();
        if (count < 0 || count > MaxItems)
            throw new InvalidDataException($"场景快照已损坏：{what}数量不合法（{count}）。");
        return count;
    }
}
