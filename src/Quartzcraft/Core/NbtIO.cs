using System.Buffers.Binary;
using System.Text;

namespace Quartzcraft.Core;

/// <summary>
/// 一个极简的 NBT 读写实现（Betrock 命名存在争议，这里只实现规范的一部分），
/// 支持 gzip / zlib / 未压缩，用于读写 level.dat、servers.dat 与 .dat 结构。
/// </summary>
public abstract class NbtTag
{
    public string Name { get; set; } = "";
    public abstract NbtType Type { get; }
}

public enum NbtType : byte
{
    End = 0, Byte = 1, Short = 2, Int = 3, Long = 4, Float = 5, Double = 6,
    ByteArray = 7, String = 8, List = 9, Compound = 10, IntArray = 11, LongArray = 12
}

/// <summary>
/// 写入 .dat 时使用的压缩方式。level.dat 是 gzip，少数工具/老存档用 zlib 或未压缩；
/// 写回时必须保持原样，否则游戏可能直接认不出存档。
/// </summary>
public enum NbtCompression
{
    None,
    Gzip,
    Zlib,
}

public sealed class NbtByte : NbtTag { public sbyte Value; public override NbtType Type => NbtType.Byte; }
public sealed class NbtShort : NbtTag { public short Value; public override NbtType Type => NbtType.Short; }
public sealed class NbtInt : NbtTag { public int Value; public override NbtType Type => NbtType.Int; }
public sealed class NbtLong : NbtTag { public long Value; public override NbtType Type => NbtType.Long; }
public sealed class NbtFloat : NbtTag { public float Value; public override NbtType Type => NbtType.Float; }
public sealed class NbtDouble : NbtTag { public double Value; public override NbtType Type => NbtType.Double; }
public sealed class NbtString : NbtTag { public string Value = ""; public override NbtType Type => NbtType.String; }
public sealed class NbtByteArray : NbtTag { public byte[] Value = System.Array.Empty<byte>(); public override NbtType Type => NbtType.ByteArray; }
public sealed class NbtIntArray : NbtTag { public int[] Value = System.Array.Empty<int>(); public override NbtType Type => NbtType.IntArray; }
public sealed class NbtLongArray : NbtTag { public long[] Value = System.Array.Empty<long>(); public override NbtType Type => NbtType.LongArray; }

public sealed class NbtList : NbtTag
{
    public NbtType ItemType = NbtType.End;
    public List<NbtTag> Items { get; } = new();
    public override NbtType Type => NbtType.List;
}

public sealed class NbtCompound : NbtTag
{
    public Dictionary<string, NbtTag> Children { get; } = new(StringComparer.Ordinal);
    public override NbtType Type => NbtType.Compound;

    public NbtTag? this[string key] => Children.TryGetValue(key, out var v) ? v : null;

    public NbtCompound GetCompound(string key) => this[key] as NbtCompound ?? new NbtCompound { Name = key };

    public NbtList EnsureList(string key, NbtType itemType = NbtType.Compound)
    {
        if (this[key] is NbtList l) return l;
        l = new NbtList { Name = key, ItemType = itemType };
        Children[key] = l;
        return l;
    }

    public bool TryGetString(string key, out string value)
    {
        if (this[key] is NbtString s) { value = s.Value; return true; }
        value = "";
        return false;
    }

    public bool TryGetLong(string key, out long value)
    {
        switch (this[key])
        {
            case NbtLong l: value = l.Value; return true;
            case NbtInt i: value = i.Value; return true;
            case NbtShort sh: value = sh.Value; return true;
            case NbtByte b: value = b.Value; return true;
            default: value = 0; return false;
        }
    }

    public bool TryGetInt(string key, out int value)
    {
        if (TryGetLong(key, out var l)) { value = (int)l; return true; }
        value = 0; return false;
    }

    public bool TryGetByte(string key, out byte value)
    {
        if (this[key] is NbtByte b) { value = (byte)b.Value; return true; }
        if (TryGetLong(key, out var l)) { value = (byte)l; return true; }
        value = 0; return false;
    }

    public void SetLong(string key, long value) => Children[key] = new NbtLong { Name = key, Value = value };
    public void SetInt(string key, int value) => Children[key] = new NbtInt { Name = key, Value = value };
    public void SetByte(string key, byte value) => Children[key] = new NbtByte { Name = key, Value = (sbyte)value };
    public void SetString(string key, string value) => Children[key] = new NbtString { Name = key, Value = value };

    public NbtCompound Clone()
    {
        var copy = new NbtCompound { Name = Name };
        foreach (var (k, v) in Children) copy.Children[k] = NbtIO.CloneTag(v);
        return copy;
    }
}

public static class NbtIO
{
    // NBT 全部使用「大端序」，而 .NET 的 BinaryReader/Writer 默认是小端，
    // 直接用会把长度读反 —— 轻微表现是名字乱码，严重表现是一路读到文件尾然后报
    // "Unable to read beyond the end of the stream"。所以这里统一走大端辅助。

    private static short ReadI16(BinaryReader r)
    {
        Span<byte> b = stackalloc byte[2];
        r.BaseStream.ReadExactly(b);
        return BinaryPrimitives.ReadInt16BigEndian(b);
    }

    private static ushort ReadU16(BinaryReader r)
    {
        Span<byte> b = stackalloc byte[2];
        r.BaseStream.ReadExactly(b);
        return BinaryPrimitives.ReadUInt16BigEndian(b);
    }

    private static int ReadI32(BinaryReader r)
    {
        Span<byte> b = stackalloc byte[4];
        r.BaseStream.ReadExactly(b);
        return BinaryPrimitives.ReadInt32BigEndian(b);
    }

    private static long ReadI64(BinaryReader r)
    {
        Span<byte> b = stackalloc byte[8];
        r.BaseStream.ReadExactly(b);
        return BinaryPrimitives.ReadInt64BigEndian(b);
    }

    private static float ReadF32(BinaryReader r) => BitConverter.Int32BitsToSingle(ReadI32(r));
    private static double ReadF64(BinaryReader r) => BitConverter.Int64BitsToDouble(ReadI64(r));

    private static void WriteI16(BinaryWriter w, short v)
    {
        Span<byte> b = stackalloc byte[2];
        BinaryPrimitives.WriteInt16BigEndian(b, v);
        w.Write(b);
    }

    private static void WriteI32(BinaryWriter w, int v)
    {
        Span<byte> b = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(b, v);
        w.Write(b);
    }

    private static void WriteI64(BinaryWriter w, long v)
    {
        Span<byte> b = stackalloc byte[8];
        BinaryPrimitives.WriteInt64BigEndian(b, v);
        w.Write(b);
    }

    private static void WriteF32(BinaryWriter w, float v) => WriteI32(w, BitConverter.SingleToInt32Bits(v));
    private static void WriteF64(BinaryWriter w, double v) => WriteI64(w, BitConverter.DoubleToInt64Bits(v));

    public static NbtTag CloneTag(NbtTag tag)
    {
        return tag switch
        {
            NbtCompound c => c.Clone(),
            NbtList l => CloneList(l),
            NbtByte b => new NbtByte { Name = b.Name, Value = b.Value },
            NbtShort s => new NbtShort { Name = s.Name, Value = s.Value },
            NbtInt i => new NbtInt { Name = i.Name, Value = i.Value },
            NbtLong lg => new NbtLong { Name = lg.Name, Value = lg.Value },
            NbtFloat f => new NbtFloat { Name = f.Name, Value = f.Value },
            NbtDouble d => new NbtDouble { Name = d.Name, Value = d.Value },
            NbtString st => new NbtString { Name = st.Name, Value = st.Value },
            NbtByteArray ba => new NbtByteArray { Name = ba.Name, Value = (byte[])ba.Value.Clone() },
            NbtIntArray ia => new NbtIntArray { Name = ia.Name, Value = (int[])ia.Value.Clone() },
            NbtLongArray la => new NbtLongArray { Name = la.Name, Value = (long[])la.Value.Clone() },
            _ => throw new NotSupportedException()
        };
    }

    private static NbtList CloneList(NbtList l)
    {
        var copy = new NbtList { Name = l.Name, ItemType = l.ItemType };
        foreach (var item in l.Items) copy.Items.Add(CloneTag(item));
        return copy;
    }

    public static NbtCompound ReadFile(string path)
    {
        var bytes = File.ReadAllBytes(path);
        using var raw = new MemoryStream(bytes);
        using var ms = new MemoryStream();
        if (bytes.Length >= 2 && bytes[0] == 0x1F && bytes[1] == 0x8B)
        {
            // 解压流必须 using：之前只是赋给一个 Stream 变量，GZipStream 永远不会释放
            using var gz = new System.IO.Compression.GZipStream(raw, System.IO.Compression.CompressionMode.Decompress);
            gz.CopyTo(ms);
        }
        else if (bytes.Length >= 2 && (bytes[0] & 0x0F) == 0x08 && (bytes[0] >> 4) is 0x07 or 0x01 or 0x58 or 0x68 or 0x78 or 0x6F or 0x1F)
        {
            try
            {
                using var z = new System.IO.Compression.ZLibStream(raw, System.IO.Compression.CompressionMode.Decompress);
                z.CopyTo(ms);
            }
            catch
            {
                // 头部像 zlib 但其实是未压缩的 .dat：清掉半成品，按原始字节重来
                ms.SetLength(0);
                raw.Position = 0;
                raw.CopyTo(ms);
            }
        }
        else
        {
            raw.CopyTo(ms);
        }

        using var stream = new MemoryStream(ms.ToArray());
        using var reader = new BinaryReader(stream);
        var tag = ReadTag(reader, readName: true, depth: 0);
        return tag as NbtCompound ?? new NbtCompound();
    }

    public static byte[] Serialize(NbtCompound root, bool gzip = true)
        => Serialize(root, gzip ? NbtCompression.Gzip : NbtCompression.None);

    /// <summary>
    /// 按指定压缩方式序列化。zlib 只在个别工具写出的 .dat 里出现，
    /// 但既然读取端已经识别，写入端也要能原样写回去。
    /// </summary>
    public static byte[] Serialize(NbtCompound root, NbtCompression compression)
    {
        using var ms = new MemoryStream();
        using (var writer = new BinaryWriter(ms, Encoding.UTF8, true))
        {
            WriteTag(writer, root, writeName: true);
        }
        var payload = ms.ToArray();
        if (compression == NbtCompression.None) return payload;

        using var outMs = new MemoryStream();
        if (compression == NbtCompression.Gzip)
        {
            using var gz = new System.IO.Compression.GZipStream(outMs, System.IO.Compression.CompressionLevel.Optimal, true);
            gz.Write(payload, 0, payload.Length);
        }
        else
        {
            using var z = new System.IO.Compression.ZLibStream(outMs, System.IO.Compression.CompressionLevel.Optimal, true);
            z.Write(payload, 0, payload.Length);
        }
        return outMs.ToArray();
    }

    public static void WriteFile(string path, NbtCompound root, bool gzip = true)
        => WriteFile(path, root, gzip ? NbtCompression.Gzip : NbtCompression.None);

    public static void WriteFile(string path, NbtCompound root, NbtCompression compression)
    {
        var bytes = Serialize(root, compression);
        File.WriteAllBytes(path, bytes);
    }

    public static NbtCompound ReadBytes(byte[] data)
    {
        using var stream = new MemoryStream(data);
        using var reader = new BinaryReader(stream, Encoding.UTF8, true);
        return ReadTag(reader, true, 0) as NbtCompound ?? new NbtCompound();
    }

    /// <summary>嵌套上限。超过就判定为损坏/恶意文件：递归爆栈是 StackOverflowException，catch 不住，进程直接死。</summary>
    private const int MaxDepth = 512;

    /// <summary>内部哨兵：表示读到 TAG_End。</summary>
    private sealed class NbtEndTag : NbtTag { public override NbtType Type => NbtType.End; }

    private static NbtTag ReadTag(BinaryReader reader, bool readName, int depth)
    {
        var raw = reader.ReadByte();
        if (raw == 0) return new NbtEndTag();
        var type = (NbtType)raw;
        var name = readName ? ReadString(reader) : "";
        return ReadPayload(reader, type, name, depth);
    }

    private static string ReadString(BinaryReader reader)
    {
        var len = ReadU16(reader);
        var bytes = EnsureCapacity(reader, len, 1);
        reader.BaseStream.ReadExactly(bytes);
        return Encoding.UTF8.GetString(bytes);
    }

    /// <summary>
    /// 按剩余字节数校验数组长度再分配。
    /// 以前直接 new byte[n]，n 来自文件内容，一个损坏的 .dat 写着 0x7FFFFFFF 就能把内存吃光。
    /// </summary>
    private static int EnsureCount(BinaryReader reader, int count, int elementSize)
    {
        if (count <= 0) return 0;
        var remaining = reader.BaseStream.Length - reader.BaseStream.Position;
        if ((long)count * elementSize > remaining)
            throw new InvalidDataException($"NBT 数据长度异常：声明 {count} 个元素，但只剩 {remaining} 字节");
        return count;
    }

    private static byte[] EnsureCapacity(BinaryReader reader, int length, int elementSize)
    {
        var count = EnsureCount(reader, length, elementSize);
        return new byte[(long)count * elementSize];
    }

    private static NbtTag ReadPayload(BinaryReader reader, NbtType type, string name, int depth)
    {
        if (depth > MaxDepth)
            throw new InvalidDataException("NBT 嵌套层数超限，判定为损坏文件");
        switch (type)
        {
            case NbtType.Byte: return new NbtByte { Name = name, Value = reader.ReadSByte() };
            case NbtType.Short: return new NbtShort { Name = name, Value = ReadI16(reader) };
            case NbtType.Int: return new NbtInt { Name = name, Value = ReadI32(reader) };
            case NbtType.Long: return new NbtLong { Name = name, Value = ReadI64(reader) };
            case NbtType.Float: return new NbtFloat { Name = name, Value = ReadF32(reader) };
            case NbtType.Double: return new NbtDouble { Name = name, Value = ReadF64(reader) };
            case NbtType.String: return new NbtString { Name = name, Value = ReadString(reader) };
            case NbtType.ByteArray:
            {
                var n = ReadI32(reader);
                var bytes = EnsureCapacity(reader, n, 1);
                // 分配完必须真的读出来：漏掉这一步流位置就不动了，
                // 后面所有标签都会从方块数据中间开始解析（整个投影解析成空）。
                reader.BaseStream.ReadExactly(bytes);
                return new NbtByteArray { Name = name, Value = bytes };
            }
            case NbtType.IntArray:
            {
                var n = EnsureCount(reader, ReadI32(reader), 4);
                var arr = new int[n];
                for (var i = 0; i < n; i++) arr[i] = ReadI32(reader);
                return new NbtIntArray { Name = name, Value = arr };
            }
            case NbtType.LongArray:
            {
                var n = EnsureCount(reader, ReadI32(reader), 8);
                var arr = new long[n];
                for (var i = 0; i < n; i++) arr[i] = ReadI64(reader);
                return new NbtLongArray { Name = name, Value = arr };
            }
            case NbtType.List:
            {
                var itemType = (NbtType)reader.ReadByte();
                // 列表元素最小 1 字节（Compound 则至少 1 字节的 TAG_End），用 1 做下界即可拦住明显越界。
                var n = EnsureCount(reader, ReadI32(reader), 1);
                var list = new NbtList { Name = name, ItemType = itemType };
                for (var i = 0; i < n; i++)
                {
                    var item = ReadPayload(reader, itemType, "", depth + 1);
                    item.Name = "";
                    list.Items.Add(item);
                }
                return list;
            }
            case NbtType.Compound:
            {
                var compound = new NbtCompound { Name = name };
                while (true)
                {
                    var tag = ReadTag(reader, true, depth + 1);
                    if (tag is NbtEndTag) break;
                    compound.Children[tag.Name] = tag;
                }
                return compound;
            }
            default:
                return new NbtCompound { Name = name };
        }
    }

    private static void WriteTag(BinaryWriter writer, NbtTag tag, bool writeName)
    {
        writer.Write((byte)tag.Type);
        if (writeName) WriteString(writer, tag.Name);
        WritePayload(writer, tag);
    }

    private static void WriteString(BinaryWriter writer, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value ?? "");
        WriteI16(writer, (short)bytes.Length);
        writer.Write(bytes);
    }

    private static void WritePayload(BinaryWriter writer, NbtTag tag)
    {
        switch (tag)
        {
            case NbtByte b: writer.Write(b.Value); break;
            case NbtShort s: WriteI16(writer, s.Value); break;
            case NbtInt i: WriteI32(writer, i.Value); break;
            case NbtLong l: WriteI64(writer, l.Value); break;
            case NbtFloat f: WriteF32(writer, f.Value); break;
            case NbtDouble d: WriteF64(writer, d.Value); break;
            case NbtString st: WriteString(writer, st.Value); break;
            case NbtByteArray ba:
                WriteI32(writer, ba.Value.Length);
                writer.Write(ba.Value);
                break;
            case NbtIntArray ia:
                WriteI32(writer, ia.Value.Length);
                foreach (var v in ia.Value) WriteI32(writer, v);
                break;
            case NbtLongArray la:
                WriteI32(writer, la.Value.Length);
                foreach (var v in la.Value) WriteI64(writer, v);
                break;
            case NbtList list:
                writer.Write((byte)list.ItemType);
                WriteI32(writer, list.Items.Count);
                foreach (var item in list.Items) WritePayload(writer, item);
                break;
            case NbtCompound c:
                foreach (var child in c.Children.Values) WriteTag(writer, child, true);
                writer.Write((byte)NbtType.End);
                break;
        }
    }
}
