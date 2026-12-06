using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Quartzcraft.Core;

namespace Quartzcraft.Services;

/// <summary>
/// 基岩版 NBT 编解码（little-endian、无根节点名）。
///
/// 项目里的 <see cref="NbtIO"/> 固定按 big-endian 读写 —— 那是对的，
/// 因为 Java 版存档、区块、level.dat 全是 big-endian。
/// 但基岩版的 level.dat 是 **little-endian**，而且根节点没有名字，
/// 用 NbtIO 直接读会解析出乱码、写出来的基岩也打不开。
///
/// 所以这里单独实现一份 little-endian 版本，只在存档互转时使用：
///   · 标签类型字节与 Java 版一致（1..12）；
///   · 所有多字节整数按小端写；
///   · 根节点只写 type + payload，不写名字（基岩规范）。
/// </summary>
internal static class BedrockNbt
{
    // ---------------------------------------------------------------- 写

    public static byte[] Write(NbtCompound root)
    {
        using var ms = new MemoryStream();
        using (var w = new BinaryWriter(ms, Encoding.UTF8, true))
        {
            // 基岩根节点：类型 + 无名字的名字长度（0）+ payload
            w.Write((byte)NbtType.Compound);
            WriteUtf(w, "");          // 空名字
            WritePayload(w, root);
        }
        return ms.ToArray();
    }

    private static void WritePayload(BinaryWriter w, NbtCompound c)
    {
        foreach (var (name, tag) in c.Children)
        {
            if (tag is null) continue;
            w.Write((byte)tag.Type);
            WriteUtf(w, name);
            WriteValue(w, tag);
        }
        w.Write((byte)0);         // TAG_End
    }

    private static void WriteValue(BinaryWriter w, NbtTag tag)
    {
        switch (tag)
        {
            case NbtByte b: w.Write(b.Value); break;
            case NbtShort s: w.Write(s.Value); break;
            case NbtInt i: w.Write(i.Value); break;
            case NbtLong l: w.Write(l.Value); break;
            case NbtFloat f: w.Write(f.Value); break;
            case NbtDouble d: w.Write(d.Value); break;
            case NbtString str: WriteUtf(w, str.Value); break;

            case NbtByteArray ba:
                w.Write(ba.Value.Length);
                w.Write(ba.Value);
                break;

            case NbtIntArray ia:
                w.Write(ia.Value.Length);
                foreach (var v in ia.Value) w.Write(v);
                break;

            case NbtLongArray la:
                w.Write(la.Value.Length);
                foreach (var v in la.Value) w.Write(v);
                break;

            case NbtList list:
                w.Write((byte)list.ItemType);
                w.Write(list.Items.Count);
                foreach (var item in list.Items)
                    if (item is not null) WriteValue(w, item);
                break;

            case NbtCompound comp:
                WritePayload(w, comp);
                break;
        }
    }

    private static void WriteUtf(BinaryWriter w, string s)
    {
        var bytes = Encoding.UTF8.GetBytes(s ?? "");
        w.Write((ushort)bytes.Length);     // 基岩用无符号 short 长度
        w.Write(bytes);
    }

    // ---------------------------------------------------------------- 读

    public static NbtCompound Read(byte[] raw)
    {
        using var ms = new MemoryStream(raw);
        using var r = new BinaryReader(ms, Encoding.UTF8, true);

        var type = (NbtType)r.ReadByte();
        if (type != NbtType.Compound)
        {
            // 有些工具会写带名字的根节点，宽容处理
            ms.Position = 0;
            return new NbtCompound();
        }
        _ = ReadUtf(r);                    // 根名字（通常为空）
        return ReadPayload(r);
    }

    private static NbtCompound ReadPayload(BinaryReader r)
    {
        var c = new NbtCompound();
        while (true)
        {
            var t = (NbtType)r.ReadByte();
            if (t == 0) break;
            var name = ReadUtf(r);
            c.Children[name] = ReadValue(r, t);
        }
        return c;
    }

    private static NbtTag ReadValue(BinaryReader r, NbtType t) => t switch
    {
        NbtType.Byte => new NbtByte { Value = r.ReadSByte() },
        NbtType.Short => new NbtShort { Value = r.ReadInt16() },
        NbtType.Int => new NbtInt { Value = r.ReadInt32() },
        NbtType.Long => new NbtLong { Value = r.ReadInt64() },
        NbtType.Float => new NbtFloat { Value = r.ReadSingle() },
        NbtType.Double => new NbtDouble { Value = r.ReadDouble() },
        NbtType.String => new NbtString { Value = ReadUtf(r) },
        NbtType.ByteArray => ReadByteArray(r),
        NbtType.List => ReadList(r),
        NbtType.Compound => ReadPayload(r),
        NbtType.IntArray => ReadIntArray(r),
        NbtType.LongArray => ReadLongArray(r),
        _ => new NbtByte(),
    };

    private static NbtByteArray ReadByteArray(BinaryReader r)
    {
        var n = r.ReadInt32();
        if (n < 0 || n > 64 * 1024 * 1024) return new NbtByteArray();
        return new NbtByteArray { Value = r.ReadBytes(n) };
    }

    private static NbtIntArray ReadIntArray(BinaryReader r)
    {
        var n = r.ReadInt32();
        if (n < 0 || n > 16 * 1024 * 1024) return new NbtIntArray();
        var arr = new int[n];
        for (var i = 0; i < n; i++) arr[i] = r.ReadInt32();
        return new NbtIntArray { Value = arr };
    }

    private static NbtLongArray ReadLongArray(BinaryReader r)
    {
        var n = r.ReadInt32();
        if (n < 0 || n > 8 * 1024 * 1024) return new NbtLongArray();
        var arr = new long[n];
        for (var i = 0; i < n; i++) arr[i] = r.ReadInt64();
        return new NbtLongArray { Value = arr };
    }

    private static NbtList ReadList(BinaryReader r)
    {
        var itemType = (NbtType)r.ReadByte();
        var n = r.ReadInt32();
        if (n < 0 || n > 4 * 1024 * 1024) n = 0;
        var list = new NbtList { ItemType = itemType };
        for (var i = 0; i < n; i++)
            list.Items.Add(ReadValue(r, itemType));
        return list;
    }

    private static string ReadUtf(BinaryReader r)
    {
        var len = r.ReadUInt16();
        if (len == 0) return "";
        var bytes = r.ReadBytes(len);
        return Encoding.UTF8.GetString(bytes);
    }
}