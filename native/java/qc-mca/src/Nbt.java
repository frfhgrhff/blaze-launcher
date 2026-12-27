import java.io.ByteArrayOutputStream;
import java.util.ArrayList;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Map;

/**
 * 最小完整的 Minecraft NBT 读写（Java 8 兼容，无第三方依赖）。
 * 支持全部 13 种标签类型，根标签固定为 Compound；字符串用 NBT 的 modified UTF-8。
 */
final class Nbt {
    static final int END = 0, BYTE = 1, SHORT = 2, INT = 3, LONG = 4, FLOAT = 5, DOUBLE = 6,
            BYTE_ARRAY = 7, STRING = 8, LIST = 9, COMPOUND = 10, INT_ARRAY = 11, LONG_ARRAY = 12;

    private static final int MAX_DEPTH = 512;

    static abstract class Tag {
        final int type;
        Tag(int type) { this.type = type; }
        abstract Tag copy();
    }

    static final class ByteTag extends Tag { byte v; ByteTag(byte v) { super(BYTE); this.v = v; } Tag copy() { return new ByteTag(v); } }
    static final class ShortTag extends Tag { short v; ShortTag(short v) { super(SHORT); this.v = v; } Tag copy() { return new ShortTag(v); } }
    static final class IntTag extends Tag { int v; IntTag(int v) { super(INT); this.v = v; } Tag copy() { return new IntTag(v); } }
    static final class LongTag extends Tag { long v; LongTag(long v) { super(LONG); this.v = v; } Tag copy() { return new LongTag(v); } }
    static final class FloatTag extends Tag { float v; FloatTag(float v) { super(FLOAT); this.v = v; } Tag copy() { return new FloatTag(v); } }
    static final class DoubleTag extends Tag { double v; DoubleTag(double v) { super(DOUBLE); this.v = v; } Tag copy() { return new DoubleTag(v); } }
    static final class ByteArrayTag extends Tag { byte[] v; ByteArrayTag(byte[] v) { super(BYTE_ARRAY); this.v = v; } Tag copy() { return new ByteArrayTag(v.clone()); } }
    static final class StringTag extends Tag { String v; StringTag(String v) { super(STRING); this.v = v; } Tag copy() { return new StringTag(v); } }
    static final class IntArrayTag extends Tag { int[] v; IntArrayTag(int[] v) { super(INT_ARRAY); this.v = v; } Tag copy() { return new IntArrayTag(v.clone()); } }
    static final class LongArrayTag extends Tag { long[] v; LongArrayTag(long[] v) { super(LONG_ARRAY); this.v = v; } Tag copy() { return new LongArrayTag(v.clone()); } }

    static final class ListTag extends Tag {
        final byte elemType;
        final ArrayList<Tag> items;
        ListTag(int elemType) { super(LIST); this.elemType = (byte) elemType; this.items = new ArrayList<Tag>(); }
        ListTag(int elemType, ArrayList<Tag> items) { super(LIST); this.elemType = (byte) elemType; this.items = items; }
        Tag copy() {
            ArrayList<Tag> out = new ArrayList<Tag>(items.size());
            for (Tag t : items) out.add(t.copy());
            return new ListTag(elemType, out);
        }
    }

    static final class CompoundTag extends Tag {
        final LinkedHashMap<String, Tag> map = new LinkedHashMap<String, Tag>();
        CompoundTag() { super(COMPOUND); }
        Tag copy() {
            CompoundTag out = new CompoundTag();
            for (Map.Entry<String, Tag> e : map.entrySet()) out.map.put(e.getKey(), e.getValue().copy());
            return out;
        }
    }

    // ------------------------------------------------------------ 便捷访问（与 C# ChunkTools 的语义一致）

    static CompoundTag compound(Tag t) { return t instanceof CompoundTag ? (CompoundTag) t : null; }
    static ListTag list(Tag t) { return t instanceof ListTag ? (ListTag) t : null; }
    static LongArrayTag longArray(Tag t) { return t instanceof LongArrayTag ? (LongArrayTag) t : null; }
    static String str(CompoundTag c, String key) {
        if (c == null) return null;
        Tag t = c.map.get(key);
        return t instanceof StringTag ? ((StringTag) t).v : null;
    }
    static boolean has(CompoundTag c, String key) { return c != null && c.map.containsKey(key); }

    /** C# ChunkTools.TagInt：Byte/Short/Int/Long 都接受，其它返回 null。 */
    static Integer tagInt(Tag t) {
        if (t instanceof ByteTag) return (int) ((ByteTag) t).v;
        if (t instanceof ShortTag) return (int) ((ShortTag) t).v;
        if (t instanceof IntTag) return ((IntTag) t).v;
        if (t instanceof LongTag) return (int) ((LongTag) t).v;
        return null;
    }
    static Integer tagInt(CompoundTag c, String key) { return c == null ? null : tagInt(c.map.get(key)); }

    /** C# ChunkTools.TagLong：其它类型按 0。 */
    static long tagLong(Tag t) {
        if (t instanceof ByteTag) return ((ByteTag) t).v;
        if (t instanceof ShortTag) return ((ShortTag) t).v;
        if (t instanceof IntTag) return ((IntTag) t).v;
        if (t instanceof LongTag) return ((LongTag) t).v;
        return 0L;
    }
    static Long optLong(CompoundTag c, String key) {
        if (c == null) return null;
        Tag t = c.map.get(key);
        if (t instanceof ByteTag || t instanceof ShortTag || t instanceof IntTag || t instanceof LongTag) return tagLong(t);
        return null;
    }

    /** 严格取 int：只接受 Int 标签（等价 C# TryGetInt）。 */
    static Integer optIntStrict(CompoundTag c, String key) {
        if (c == null) return null;
        Tag t = c.map.get(key);
        return t instanceof IntTag ? ((IntTag) t).v : null;
    }
    static Integer optIntLenient(CompoundTag c, String key) {
        return c == null ? null : tagInt(c.map.get(key));
    }

    static void put(CompoundTag c, String key, Tag t) { c.map.put(key, t); }
    static void putInt(CompoundTag c, String key, int v) { c.map.put(key, new IntTag(v)); }
    static void putLong(CompoundTag c, String key, long v) { c.map.put(key, new LongTag(v)); }
    static void putString(CompoundTag c, String key, String v) { c.map.put(key, new StringTag(v)); }
    static void putDouble(CompoundTag c, String key, double v) { c.map.put(key, new DoubleTag(v)); }
    static void putFloat(CompoundTag c, String key, float v) { c.map.put(key, new FloatTag(v)); }
    static void remove(CompoundTag c, String key) { if (c != null) c.map.remove(key); }

    static int bitsNeeded(int count) {
        int bits = 0;
        while ((1 << bits) < count) bits++;
        return bits;
    }

    // ------------------------------------------------------------ 读取

    static CompoundTag read(byte[] data) {
        Reader r = new Reader(data);
        int type = r.u8();
        if (type != COMPOUND) throw new IllegalArgumentException("NBT 根标签不是 Compound（type=" + type + "）");
        r.str(); // 根名（通常为空）丢弃
        Tag t = r.payload(COMPOUND, 0);
        return (CompoundTag) t;
    }

    private static final class Reader {
        final byte[] b;
        int p;
        Reader(byte[] b) { this.b = b; }

        void need(int n) {
            if (n < 0 || p + n > b.length) throw new IllegalArgumentException("NBT 数据在偏移 " + p + " 处截断");
        }
        int u8() { need(1); return b[p++] & 0xFF; }
        int u16() { need(2); int v = ((b[p] & 0xFF) << 8) | (b[p + 1] & 0xFF); p += 2; return v; }
        int i32() { need(4); int v = ((b[p] & 0xFF) << 24) | ((b[p + 1] & 0xFF) << 16) | ((b[p + 2] & 0xFF) << 8) | (b[p + 3] & 0xFF); p += 4; return v; }
        long i64() { long hi = i32() & 0xFFFFFFFFL; long lo = i32() & 0xFFFFFFFFL; return (hi << 32) | lo; }
        String str() {
            int n = u16();
            need(n);
            String s = mutf8(b, p, n);
            p += n;
            return s;
        }
        int count(int scale) {
            int n = i32();
            if (n < 0) throw new IllegalArgumentException("NBT 数组/列表长度为负：" + n);
            if ((long) n * scale > 512L * 1024 * 1024) throw new IllegalArgumentException("NBT 数组/列表过大：" + n);
            return n;
        }
        Tag payload(int type, int depth) {
            if (depth > MAX_DEPTH) throw new IllegalArgumentException("NBT 嵌套过深");
            switch (type) {
                case BYTE: return new ByteTag((byte) u8());
                case SHORT: { need(2); short v = (short) (((b[p] & 0xFF) << 8) | (b[p + 1] & 0xFF)); p += 2; return new ShortTag(v); }
                case INT: return new IntTag(i32());
                case LONG: return new LongTag(i64());
                case FLOAT: return new FloatTag(Float.intBitsToFloat(i32()));
                case DOUBLE: return new DoubleTag(Double.longBitsToDouble(i64()));
                case BYTE_ARRAY: { int n = count(1); need(n); byte[] a = new byte[n]; System.arraycopy(b, p, a, 0, n); p += n; return new ByteArrayTag(a); }
                case STRING: return new StringTag(str());
                case LIST: {
                    int et = u8();
                    int n = count(1);
                    if (et == END && n > 0) throw new IllegalArgumentException("NBT 列表元素类型为 End 但长度非零");
                    if (et < 0 || et > LONG_ARRAY) throw new IllegalArgumentException("未知 NBT 列表元素类型：" + et);
                    ListTag l = new ListTag(et);
                    for (int i = 0; i < n; i++) l.items.add(payload(et, depth + 1));
                    return l;
                }
                case COMPOUND: {
                    CompoundTag c = new CompoundTag();
                    while (true) {
                        int t = u8();
                        if (t == END) break;
                        if (t < 1 || t > LONG_ARRAY) throw new IllegalArgumentException("未知 NBT 标签类型：" + t);
                        String name = str();
                        c.map.put(name, payload(t, depth + 1));
                    }
                    return c;
                }
                case INT_ARRAY: { int n = count(4); need(n * 4); int[] a = new int[n]; for (int i = 0; i < n; i++) a[i] = i32(); return new IntArrayTag(a); }
                case LONG_ARRAY: { int n = count(8); need(n * 8); long[] a = new long[n]; for (int i = 0; i < n; i++) a[i] = i64(); return new LongArrayTag(a); }
                default: throw new IllegalArgumentException("未知 NBT 标签类型：" + type);
            }
        }
    }

    // ------------------------------------------------------------ 写入

    static byte[] write(CompoundTag root) {
        Writer w = new Writer();
        w.u8(COMPOUND);
        w.str("");
        w.payload(root);
        return w.toByteArray();
    }

    private static final class Writer {
        final ByteArrayOutputStream out = new ByteArrayOutputStream(4096);

        void u8(int v) { out.write(v & 0xFF); }
        void u16(int v) { u8(v >> 8); u8(v); }
        void i32(int v) { u8(v >> 24); u8(v >> 16); u8(v >> 8); u8(v); }
        void i64(long v) { i32((int) (v >>> 32)); i32((int) v); }
        void str(String s) {
            byte[] bytes = mutf8Encode(s);
            if (bytes.length > 65535) throw new IllegalArgumentException("NBT 字符串超过 65535 字节");
            u16(bytes.length);
            out.write(bytes, 0, bytes.length);
        }
        void payload(Tag t) {
            switch (t.type) {
                case BYTE: u8(((ByteTag) t).v); break;
                case SHORT: u16(((ShortTag) t).v); break;
                case INT: i32(((IntTag) t).v); break;
                case LONG: i64(((LongTag) t).v); break;
                case FLOAT: i32(Float.floatToRawIntBits(((FloatTag) t).v)); break;
                case DOUBLE: i64(Double.doubleToRawLongBits(((DoubleTag) t).v)); break;
                case BYTE_ARRAY: { byte[] a = ((ByteArrayTag) t).v; i32(a.length); out.write(a, 0, a.length); break; }
                case STRING: str(((StringTag) t).v); break;
                case LIST: {
                    ListTag l = (ListTag) t;
                    u8(l.items.isEmpty() ? END : l.elemType);
                    i32(l.items.size());
                    for (Tag it : l.items) payload(it);
                    break;
                }
                case COMPOUND: {
                    CompoundTag c = (CompoundTag) t;
                    for (Map.Entry<String, Tag> e : c.map.entrySet()) {
                        u8(e.getValue().type);
                        str(e.getKey());
                        payload(e.getValue());
                    }
                    u8(END);
                    break;
                }
                case INT_ARRAY: { int[] a = ((IntArrayTag) t).v; i32(a.length); for (int v : a) i32(v); break; }
                case LONG_ARRAY: { long[] a = ((LongArrayTag) t).v; i32(a.length); for (long v : a) i64(v); break; }
                default: throw new IllegalArgumentException("无法写入未知 NBT 标签：" + t.type);
            }
        }
        byte[] toByteArray() { return out.toByteArray(); }
    }

    // ------------------------------------------------------------ modified UTF-8

    private static String mutf8(byte[] b, int off, int len) {
        char[] out = new char[len];
        int n = 0, i = off, end = off + len;
        while (i < end) {
            int a = b[i] & 0xFF;
            if (a < 0x80) { out[n++] = (char) a; i++; }
            else if ((a & 0xE0) == 0xC0) {
                if (i + 1 >= end) throw new IllegalArgumentException("NBT 字符串 UTF-8 不完整");
                out[n++] = (char) (((a & 0x1F) << 6) | (b[i + 1] & 0x3F));
                i += 2;
            } else if ((a & 0xF0) == 0xE0) {
                if (i + 2 >= end) throw new IllegalArgumentException("NBT 字符串 UTF-8 不完整");
                out[n++] = (char) (((a & 0x0F) << 12) | ((b[i + 1] & 0x3F) << 6) | (b[i + 2] & 0x3F));
                i += 3;
            } else {
                throw new IllegalArgumentException("NBT 字符串含非法 UTF-8 字节");
            }
        }
        return new String(out, 0, n);
    }

    private static byte[] mutf8Encode(String s) {
        int n = s.length();
        int size = 0;
        for (int i = 0; i < n; i++) {
            char c = s.charAt(i);
            size += c >= 0x0001 && c <= 0x007F ? 1 : (c <= 0x07FF ? 2 : 3);
        }
        byte[] out = new byte[size];
        int p = 0;
        for (int i = 0; i < n; i++) {
            char c = s.charAt(i);
            if (c >= 0x0001 && c <= 0x007F) out[p++] = (byte) c;
            else if (c <= 0x07FF) {
                out[p++] = (byte) (0xC0 | ((c >> 6) & 0x1F));
                out[p++] = (byte) (0x80 | (c & 0x3F));
            } else {
                out[p++] = (byte) (0xE0 | ((c >> 12) & 0x0F));
                out[p++] = (byte) (0x80 | ((c >> 6) & 0x3F));
                out[p++] = (byte) (0x80 | (c & 0x3F));
            }
        }
        return out;
    }
}
