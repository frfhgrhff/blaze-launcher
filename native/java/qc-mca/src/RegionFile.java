import java.io.ByteArrayOutputStream;
import java.io.File;
import java.io.FileOutputStream;
import java.io.IOException;
import java.io.RandomAccessFile;
import java.nio.file.Files;
import java.nio.file.StandardCopyOption;
import java.util.Map;
import java.util.TreeMap;
import java.util.zip.Deflater;
import java.util.zip.GZIPInputStream;
import java.util.zip.Inflater;
import java.io.ByteArrayInputStream;

/**
 * Anvil 区域文件（r.X.Z.mca）读写，语义与 C# RegionFile 一致：
 *   · 0..4095 位置表（3 字节扇区偏移 + 1 字节扇区数），4096..8191 时间戳；
 *   · 写回时把留存区块按索引紧凑重排，临时文件 + 原子替换，不原地打补丁；
 *   · 含外部 .mcc 区块的区域只读不写（宁可拒绝也不丢数据）。
 */
final class RegionFile {
    static final int SECTOR = 4096;
    static final int HEADER = 8192;
    private static final int SLOTS = 1024;

    final File file;
    final int rx, rz;
    final TreeMap<Integer, byte[]> payloads = new TreeMap<Integer, byte[]>();
    final TreeMap<Integer, Integer> comps = new TreeMap<Integer, Integer>();
    final TreeMap<Integer, Integer> stamps = new TreeMap<Integer, Integer>();
    boolean hasExternal;

    RegionFile(File file, int rx, int rz) {
        this.file = file;
        this.rx = rx;
        this.rz = rz;
    }

    static RegionFile open(File file, int rx, int rz) throws IOException {
        RegionFile r = new RegionFile(file, rx, rz);
        r.load();
        return r;
    }

    private void load() throws IOException {
        byte[] all = Files.readAllBytes(file.toPath());
        if (all.length < HEADER) return;
        for (int i = 0; i < SLOTS; i++) {
            int p = i * 4;
            int offset = ((all[p] & 0xFF) << 16) | ((all[p + 1] & 0xFF) << 8) | (all[p + 2] & 0xFF);
            int sectors = all[p + 3] & 0xFF;
            if (offset == 0 || sectors == 0) continue;
            long byteOffset = (long) offset * SECTOR;
            if (byteOffset + 5 > all.length) continue;
            int q = (int) byteOffset;
            int length = ((all[q] & 0xFF) << 24) | ((all[q + 1] & 0xFF) << 16) | ((all[q + 2] & 0xFF) << 8) | (all[q + 3] & 0xFF);
            if (length <= 1 || byteOffset + 4 + length > all.length) continue;
            int comp = all[q + 4] & 0xFF;
            if ((comp & 0x80) != 0) { hasExternal = true; continue; }
            byte[] payload = new byte[length - 1];
            System.arraycopy(all, q + 5, payload, 0, length - 1);
            payloads.put(i, payload);
            comps.put(i, comp);
            int tp = SECTOR + i * 4;
            int ts = ((all[tp] & 0xFF) << 24) | ((all[tp + 1] & 0xFF) << 16) | ((all[tp + 2] & 0xFF) << 8) | (all[tp + 3] & 0xFF);
            stamps.put(i, ts);
        }
    }

    int chunkCount() { return payloads.size(); }
    boolean has(int index) { return payloads.containsKey(index); }
    int timestampOf(int index) { Integer t = stamps.get(index); return t == null ? 0 : t.intValue(); }

    byte[] readNbt(int index) {
        byte[] payload = payloads.get(index);
        if (payload == null) return null;
        Integer comp = comps.get(index);
        try {
            if (comp == null) return null;
            if (comp == 3) return payload;
            if (comp == 2) return inflate(payload, false);
            if (comp == 1) return inflate(payload, true);
            return null;
        } catch (Exception e) {
            return null;
        }
    }

    private static byte[] inflate(byte[] payload, boolean gzip) throws IOException {
        if (gzip) {
            GZIPInputStream in = new GZIPInputStream(new ByteArrayInputStream(payload));
            try { return readAll(in); } finally { in.close(); }
        }
        Inflater inf = new Inflater();
        try {
            inf.setInput(payload);
            ByteArrayOutputStream out = new ByteArrayOutputStream(Math.max(256, payload.length * 3));
            byte[] buf = new byte[8192];
            while (!inf.finished()) {
                int n = inf.inflate(buf);
                if (n > 0) out.write(buf, 0, n);
                else if (inf.needsInput() || inf.needsDictionary()) break;
            }
            return out.toByteArray();
        } catch (Exception e) {
            throw new IOException("zlib 解压失败：" + e.getMessage());
        } finally {
            inf.end();
        }
    }

    private static byte[] readAll(java.io.InputStream in) throws IOException {
        ByteArrayOutputStream out = new ByteArrayOutputStream(4096);
        byte[] buf = new byte[8192];
        int n;
        while ((n = in.read(buf)) > 0) out.write(buf, 0, n);
        return out.toByteArray();
    }

    boolean remove(int index) {
        stamps.remove(index);
        comps.remove(index);
        return payloads.remove(index) != null;
    }

    void putNbt(int index, byte[] nbt, int timestamp) {
        Deflater def = new Deflater();
        try {
            def.setInput(nbt);
            def.finish();
            ByteArrayOutputStream out = new ByteArrayOutputStream(Math.max(256, nbt.length / 2));
            byte[] buf = new byte[8192];
            while (!def.finished()) {
                int n = def.deflate(buf);
                if (n > 0) out.write(buf, 0, n);
            }
            payloads.put(index, out.toByteArray());
            comps.put(index, 2);
            stamps.put(index, timestamp);
        } finally {
            def.end();
        }
    }

    void save() throws IOException {
        if (hasExternal) throw new IOException("该区域含外部 .mcc 区块，为安全起见不支持写回。");
        byte[] header = new byte[HEADER];
        int cursor = HEADER / SECTOR;
        ByteArrayOutputStream data = new ByteArrayOutputStream(65536);
        byte[] zeros = new byte[512];
        for (Map.Entry<Integer, byte[]> e : payloads.entrySet()) {
            int index = e.getKey().intValue();
            byte[] payload = e.getValue();
            int length = payload.length + 1;
            int sectors = (length + 4 + SECTOR - 1) / SECTOR;
            if (sectors > 255) continue; // 单区块压缩后仍超 255 扇区：跳过（与 C# 一致）
            int p = index * 4;
            header[p] = (byte) (cursor >> 16);
            header[p + 1] = (byte) (cursor >> 8);
            header[p + 2] = (byte) cursor;
            header[p + 3] = (byte) sectors;
            int tp = SECTOR + index * 4;
            Integer st = stamps.get(index);
            int ts = st == null ? 0 : st.intValue();
            if (ts == 0) ts = (int) (System.currentTimeMillis() / 1000L);
            header[tp] = (byte) (ts >> 24);
            header[tp + 1] = (byte) (ts >> 16);
            header[tp + 2] = (byte) (ts >> 8);
            header[tp + 3] = (byte) ts;
            data.write((length >> 24) & 0xFF);
            data.write((length >> 16) & 0xFF);
            data.write((length >> 8) & 0xFF);
            data.write(length & 0xFF);
            Integer comp = comps.get(index);
            data.write(comp == null ? 2 : comp.intValue());
            data.write(payload, 0, payload.length);
            int padding = sectors * SECTOR - (length + 4);
            int left = padding;
            while (left > 0) { int n = Math.min(left, zeros.length); data.write(zeros, 0, n); left -= n; }
            cursor += sectors;
        }
        File tmp = new File(file.getPath() + ".qctmp");
        File dir = file.getAbsoluteFile().getParentFile();
        if (dir != null) dir.mkdirs();
        FileOutputStream fos = new FileOutputStream(tmp);
        try {
            fos.write(header);
            data.writeTo(fos);
            fos.flush();
            fos.getFD().sync();
        } finally {
            fos.close();
        }
        try {
            Files.move(tmp.toPath(), file.toPath(), StandardCopyOption.REPLACE_EXISTING, StandardCopyOption.ATOMIC_MOVE);
        } catch (Exception atomicFailed) {
            Files.move(tmp.toPath(), file.toPath(), StandardCopyOption.REPLACE_EXISTING);
        }
    }

    @SuppressWarnings("unused")
    private static byte[] readWithRandomAccess(File file) throws IOException {
        // 仅作为兜底备份的存在：正常路径直接 Files.readAllBytes。
        RandomAccessFile raf = new RandomAccessFile(file, "r");
        try {
            byte[] b = new byte[(int) raf.length()];
            raf.readFully(b);
            return b;
        } finally { raf.close(); }
    }
}
