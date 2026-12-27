import java.io.File;
import java.io.IOException;
import java.nio.file.Files;
import java.nio.file.Path;
import java.nio.file.StandardCopyOption;
import java.text.SimpleDateFormat;
import java.util.ArrayList;
import java.util.Arrays;
import java.util.Collection;
import java.util.Comparator;
import java.util.Date;
import java.util.HashMap;
import java.util.LinkedHashMap;
import java.util.LinkedHashSet;
import java.util.List;
import java.util.Locale;
import java.util.Map;
import java.util.Set;
import java.util.TreeMap;

/**
 * 一个「区域目录 + 存档目录」的区块编辑会话：内存里维护区块摘要、撤销栈、剪贴板，
 * 写盘前必定先把受影响的 .mca 备份到 <存档>/backups/<时间戳>/<相对区域目录>/。
 * 协议是一行一个 JSON 请求、一行一个 JSON 响应，由 QcMca 的 session 模式驱动。
 */
final class ChunkEngine {
    final File regionDir;
    final File worldDir;

    private final Map<Long, RegionFile> regions = new HashMap<Long, RegionFile>();
    private final TreeMap<Long, Map<String, Object>> chunks = new TreeMap<Long, Map<String, Object>>();
    private final List<LinkedHashMap<String, byte[]>> undo = new ArrayList<LinkedHashMap<String, byte[]>>();
    private Clip clipboard;
    private int skipped;

    ChunkEngine(File regionDir, File worldDir) {
        this.regionDir = regionDir;
        this.worldDir = worldDir;
    }

    // ================================================================ 小结构

    static final class Clip {
        int minX, minZ, sizeX, sizeZ, yMin, yMax;
        boolean fullHeight;
        String source = "";
        String created = "";
        TreeMap<Long, byte[]> chunks = new TreeMap<Long, byte[]>();

        boolean ok() { return chunks.size() > 0; }
        int count() { return chunks.size(); }

        Map<String, Object> info() {
            Map<String, Object> m = new LinkedHashMap<String, Object>();
            m.put("count", count());
            m.put("sizeX", sizeX);
            m.put("sizeZ", sizeZ);
            m.put("yMin", yMin);
            m.put("yMax", yMax);
            m.put("fullHeight", fullHeight);
            m.put("source", source);
            m.put("created", created);
            return m;
        }
    }

    private static final class Prep {
        LinkedHashMap<String, byte[]> snapshot;
        String backupDir;
    }

    private static final class Outcome {
        int removed, refreshed, touched;
        String backupDir;
    }

    static long pack(int x, int z) { return (((long) x) << 32) | (z & 0xFFFFFFFFL); }
    static int keyX(long key) { return (int) (key >> 32); }
    static int keyZ(long key) { return (int) key; }
    static long regionKey(int x, int z) { return pack(x >> 5, z >> 5); }
    static int indexOf(int x, int z) { return (x & 31) + ((z & 31) << 5); }
    static int nowSec() { return (int) (System.currentTimeMillis() / 1000L); }

    private static List<Long> parseKeys(Object arr) {
        List<Long> out = new ArrayList<Long>();
        List<Object> l = Json.asArr(arr);
        if (l == null) return out;
        for (Object o : l) {
            List<Object> pair = Json.asArr(o);
            if (pair == null || pair.size() < 2) continue;
            if (!(pair.get(0) instanceof Number) || !(pair.get(1) instanceof Number)) continue;
            int x = ((Number) pair.get(0)).intValue();
            int z = ((Number) pair.get(1)).intValue();
            out.add(Long.valueOf(pack(x, z)));
        }
        return out;
    }

    private List<Long> existing(Collection<Long> keys) {
        LinkedHashSet<Long> uniq = new LinkedHashSet<Long>(keys);
        List<Long> out = new ArrayList<Long>();
        for (Long k : uniq) if (chunks.containsKey(k)) out.add(k);
        return out;
    }

    private static LinkedHashMap<Long, List<Long>> groupByRegion(Collection<Long> targets) {
        LinkedHashMap<Long, List<Long>> by = new LinkedHashMap<Long, List<Long>>();
        for (Long k : targets) {
            long rk = regionKey(keyX(k.longValue()), keyZ(k.longValue()));
            List<Long> list = by.get(rk);
            if (list == null) { list = new ArrayList<Long>(); by.put(rk, list); }
            list.add(k);
        }
        return by;
    }

    // ================================================================ 扫描 / 摘要

    void scan() {
        regions.clear();
        chunks.clear();
        skipped = 0;
        if (!regionDir.isDirectory()) return;
        File[] files = regionDir.listFiles();
        if (files == null) return;
        List<File> list = new ArrayList<File>();
        for (File f : files) {
            String n = f.getName().toLowerCase(Locale.ROOT);
            if (f.isFile() && n.startsWith("r.") && n.endsWith(".mca")) list.add(f);
        }
        java.util.Collections.sort(list, new Comparator<File>() {
            public int compare(File a, File b) { return a.getName().compareToIgnoreCase(b.getName()); }
        });
        for (File f : list) {
            String base = f.getName();
            if (base.toLowerCase(Locale.ROOT).endsWith(".mca")) base = base.substring(0, base.length() - 4);
            String[] parts = base.split("\\.");
            if (parts.length < 3) continue;
            int rx, rz;
            try { rx = Integer.parseInt(parts[1]); rz = Integer.parseInt(parts[2]); }
            catch (NumberFormatException e) { continue; }
            RegionFile region;
            try { region = RegionFile.open(f, rx, rz); }
            catch (Exception e) { continue; }
            regions.put(Long.valueOf(pack(rx, rz)), region);
            for (Integer idx : region.payloads.keySet()) {
                int cx = (rx << 5) + (idx.intValue() & 31);
                int cz = (rz << 5) + (idx.intValue() >> 5);
                byte[] nbt = region.readNbt(idx.intValue());
                if (nbt == null) { skipped++; continue; }
                try {
                    Nbt.CompoundTag root = Nbt.read(nbt);
                    chunks.put(Long.valueOf(pack(cx, cz)), ChunkOps.snapshotJson(root, cx, cz));
                } catch (Exception e) {
                    skipped++;
                }
            }
        }
    }

    private Map<String, Object> chunksResult() {
        Map<String, Object> m = new LinkedHashMap<String, Object>();
        int minX = 0, maxX = 0, minZ = 0, maxZ = 0;
        if (!chunks.isEmpty()) {
            minX = Integer.MAX_VALUE; minZ = Integer.MAX_VALUE; maxX = Integer.MIN_VALUE; maxZ = Integer.MIN_VALUE;
            for (Long k : chunks.keySet()) {
                int x = keyX(k.longValue()), z = keyZ(k.longValue());
                if (x < minX) minX = x; if (x > maxX) maxX = x;
                if (z < minZ) minZ = z; if (z > maxZ) maxZ = z;
            }
        }
        Map<String, Object> bounds = new LinkedHashMap<String, Object>();
        bounds.put("minX", minX); bounds.put("maxX", maxX); bounds.put("minZ", minZ); bounds.put("maxZ", maxZ);
        m.put("ok", Boolean.TRUE);
        m.put("chunks", new ArrayList<Map<String, Object>>(chunks.values()));
        m.put("bounds", bounds);
        m.put("count", chunks.size());
        m.put("canUndo", Boolean.valueOf(!undo.isEmpty()));
        m.put("undoDepth", undo.size());
        m.put("skipped", skipped);
        m.put("regions", regions.size());
        return m;
    }

    private Map<String, Object> loadResult() {
        Map<String, Object> m = chunksResult();
        m.put("engine", "java");
        return m;
    }

    // ================================================================ 备份 / 快照 / 提交

    private String backup(Collection<Long> regionKeys) throws IOException {
        String stamp = new SimpleDateFormat("yyyyMMdd-HHmmss-SSS").format(new Date());
        String relative;
        try {
            Path w = worldDir.getAbsoluteFile().toPath().normalize();
            Path r = regionDir.getAbsoluteFile().toPath().normalize();
            Path rel = w.relativize(r);
            String s = rel.toString();
            if (s.length() == 0 || s.startsWith("..")) relative = regionDir.getName(); else relative = s;
        } catch (Exception e) {
            relative = regionDir.getName();
        }
        File root = new File(worldDir, "backups" + File.separator + stamp);
        File targetDir = new File(root, relative);
        try {
            if (!targetDir.exists() && !targetDir.mkdirs()) throw new IOException("无法创建备份目录 " + targetDir.getPath());
            for (Long rk : new LinkedHashSet<Long>(regionKeys)) {
                RegionFile region = regions.get(rk);
                if (region == null) continue;
                File src = region.file;
                if (!src.isFile()) continue;
                File dest = new File(targetDir, src.getName());
                Files.copy(src.toPath(), dest.toPath(), StandardCopyOption.REPLACE_EXISTING);
                if (!dest.isFile() || dest.length() != src.length()) throw new IOException("备份 " + src.getName() + " 校验失败");
            }
        } catch (IOException e) {
            throw new IOException("备份失败：" + e.getMessage());
        }
        return root.getPath();
    }

    private static void restore(LinkedHashMap<String, byte[]> snapshot) {
        for (Map.Entry<String, byte[]> e : snapshot.entrySet()) {
            File f = new File(e.getKey());
            try {
                if (e.getValue() == null) { if (f.exists()) f.delete(); }
                else Files.write(f.toPath(), e.getValue());
            } catch (Exception ex) {
                System.err.println("[qc-mca] 回滚 " + f.getName() + " 失败：" + ex.getMessage());
            }
        }
    }

    private Prep prepareWrite(Collection<Long> regionKeys) throws IOException {
        LinkedHashSet<Long> keys = new LinkedHashSet<Long>(regionKeys);
        for (Long rk : keys) {
            RegionFile region = regions.get(rk);
            if (region == null) throw new IOException("对应区域文件不在内存里，请先刷新");
            if (region.hasExternal) throw new IOException(region.file.getName() + " 含外部 .mcc 区块，为安全起见不写入");
        }
        LinkedHashMap<String, byte[]> snapshot = new LinkedHashMap<String, byte[]>();
        for (Long rk : keys) {
            File path = regions.get(rk).file;
            try { snapshot.put(path.getPath(), path.isFile() ? Files.readAllBytes(path.toPath()) : null); }
            catch (IOException e) { throw new IOException("读取 " + path.getName() + " 失败：" + e.getMessage()); }
        }
        Prep p = new Prep();
        p.snapshot = snapshot;
        p.backupDir = backup(keys);
        return p;
    }

    private int commitEdit(Collection<Long> regionKeys, LinkedHashMap<String, byte[]> snapshot, String backupDir,
                           List<Long> removed, List<Long> refreshed) throws IOException {
        int touched = 0;
        try {
            for (Long rk : new LinkedHashSet<Long>(regionKeys)) {
                RegionFile region = regions.get(rk);
                if (region == null) throw new IOException("对应区域文件不在内存里，请先刷新");
                region.save();
                touched++;
            }
        } catch (Exception e) {
            restore(snapshot);
            scan();
            throw new IOException("写入失败，已回滚：" + e.getMessage());
        }
        undo.add(snapshot);
        for (Long k : removed) chunks.remove(k);
        for (Long k : refreshed) refreshChunk(k);
        return touched;
    }

    private void refreshChunk(long key) {
        int cx = keyX(key), cz = keyZ(key);
        RegionFile region = regions.get(Long.valueOf(regionKey(cx, cz)));
        if (region == null) { chunks.remove(Long.valueOf(key)); return; }
        int index = indexOf(cx, cz);
        if (!region.has(index)) { chunks.remove(Long.valueOf(key)); return; }
        byte[] nbt = region.readNbt(index);
        if (nbt == null) { chunks.remove(Long.valueOf(key)); skipped++; return; }
        try {
            chunks.put(Long.valueOf(key), ChunkOps.snapshotJson(Nbt.read(nbt), cx, cz));
        } catch (Exception e) {
            chunks.remove(Long.valueOf(key));
            skipped++;
        }
    }

    // ================================================================ 复制 / 剪贴板

    private Clip copyChunks(List<Long> keys, int yMin, int yMax, String sourceLabel) throws IOException {
        List<Long> targets = existing(keys);
        if (targets.isEmpty()) throw new IOException("选区里没有已生成的区块");
        int minX = Integer.MAX_VALUE, maxX = Integer.MIN_VALUE, minZ = Integer.MAX_VALUE, maxZ = Integer.MIN_VALUE;
        for (Long k : targets) {
            int x = keyX(k.longValue()), z = keyZ(k.longValue());
            if (x < minX) minX = x; if (x > maxX) maxX = x;
            if (z < minZ) minZ = z; if (z > maxZ) maxZ = z;
        }
        int[] al = ChunkOps.align(yMin, yMax);
        boolean full = ChunkOps.coversFullHeight(yMin, yMax);
        TreeMap<Long, byte[]> result = new TreeMap<Long, byte[]>();
        long bytes = 0;
        int missed = 0;
        for (Long k : targets) {
            int cx = keyX(k.longValue()), cz = keyZ(k.longValue());
            RegionFile region = regions.get(Long.valueOf(regionKey(cx, cz)));
            if (region == null) { missed++; continue; }
            int index = indexOf(cx, cz);
            byte[] nbt = region.readNbt(index);
            if (nbt == null) { missed++; continue; }
            byte[] data = full ? nbt : ChunkOps.slice(nbt, al[0], al[1]);
            bytes += data.length;
            if (bytes > ChunkOps.MAX_CLIPBOARD_BYTES) throw new IOException("选区太大：剪贴板超过 512 MB，请缩小范围");
            result.put(Long.valueOf(pack(cx - minX, cz - minZ)), data);
        }
        if (result.isEmpty()) throw new IOException("选区里的区块都读取失败，没有可复制的内容");
        if (missed > 0) skipped += missed;
        Clip c = new Clip();
        c.minX = minX; c.minZ = minZ; c.sizeX = maxX - minX + 1; c.sizeZ = maxZ - minZ + 1;
        c.yMin = al[0]; c.yMax = al[1]; c.fullHeight = full;
        c.source = sourceLabel == null ? "" : sourceLabel;
        c.created = new SimpleDateFormat("yyyy-MM-dd HH:mm:ss").format(new Date());
        c.chunks = result;
        return c;
    }

    // ================================================================ 删除 / 重新生成 / 粘贴 / 撤销

    private Outcome applyDelete(List<Long> keys) throws IOException {
        List<Long> targets = new ArrayList<Long>(new LinkedHashSet<Long>(keys));
        if (targets.isEmpty()) throw new IOException("没有选中任何区块");
        LinkedHashMap<Long, List<Long>> by = groupByRegion(targets);
        for (Long rk : by.keySet()) {
            RegionFile region = regions.get(rk);
            if (region == null) throw new IOException("对应区域文件不在内存里，请先刷新");
            if (region.hasExternal) throw new IOException(region.file.getName() + " 含外部 .mcc 区块，为安全起见不写入");
        }
        LinkedHashMap<String, byte[]> snapshot = new LinkedHashMap<String, byte[]>();
        for (Long rk : by.keySet()) {
            File path = regions.get(rk).file;
            try { snapshot.put(path.getPath(), Files.readAllBytes(path.toPath())); }
            catch (IOException e) { throw new IOException("读取 " + path.getName() + " 失败：" + e.getMessage()); }
        }
        String backupDir = backup(by.keySet());
        int removed = 0, touched = 0;
        try {
            for (Map.Entry<Long, List<Long>> e : by.entrySet()) {
                RegionFile region = regions.get(e.getKey());
                int before = region.chunkCount();
                for (Long k : e.getValue()) region.remove(indexOf(keyX(k.longValue()), keyZ(k.longValue())));
                if (region.chunkCount() == before) continue;
                region.save();
                touched++;
                removed += before - region.chunkCount();
            }
        } catch (Exception e) {
            restore(snapshot);
            throw new IOException("写入失败，已回滚：" + e.getMessage());
        }
        undo.add(snapshot);
        for (Long k : targets) chunks.remove(k);
        Outcome o = new Outcome();
        o.removed = removed; o.touched = touched; o.backupDir = backupDir;
        return o;
    }

    private Outcome regenerate(List<Long> keys, int yMin, int yMax) throws IOException {
        List<Long> targets = existing(keys);
        if (targets.isEmpty()) throw new IOException("选区里没有已生成的区块");
        LinkedHashMap<Long, List<Long>> by = groupByRegion(targets);
        for (Long rk : by.keySet()) {
            if (!regions.containsKey(rk)) throw new IOException("对应区域文件不在内存里，请先刷新");
        }
        Prep prep = prepareWrite(by.keySet());
        boolean full = ChunkOps.coversFullHeight(yMin, yMax);
        List<Long> removed = new ArrayList<Long>();
        List<Long> refreshed = new ArrayList<Long>();
        try {
            for (Map.Entry<Long, List<Long>> e : by.entrySet()) {
                RegionFile region = regions.get(e.getKey());
                for (Long k : e.getValue()) {
                    int cx = keyX(k.longValue()), cz = keyZ(k.longValue());
                    int index = indexOf(cx, cz);
                    if (!region.has(index)) continue;
                    if (full) {
                        if (region.remove(index)) removed.add(k);
                    } else {
                        byte[] nbt = region.readNbt(index);
                        if (nbt == null) { skipped++; continue; }
                        region.putNbt(index, ChunkOps.clearSections(nbt, yMin, yMax), region.timestampOf(index));
                        refreshed.add(k);
                    }
                }
            }
        } catch (Exception e) {
            restore(prep.snapshot);
            scan();
            throw new IOException("重新生成失败，已回滚：" + e.getMessage());
        }
        Outcome o = new Outcome();
        o.removed = removed.size();
        o.refreshed = refreshed.size();
        o.backupDir = prep.backupDir;
        o.touched = commitEdit(by.keySet(), prep.snapshot, prep.backupDir, removed, refreshed);
        return o;
    }

    private void ensureRegion(long rk) throws IOException {
        if (regions.containsKey(Long.valueOf(rk))) return;
        int rx = keyX(rk), rz = keyZ(rk);
        File file = new File(regionDir, "r." + rx + "." + rz + ".mca");
        try {
            if (!regionDir.exists() && !regionDir.mkdirs()) throw new IOException("无法创建 region 目录");
            RegionFile region = file.isFile() ? RegionFile.open(file, rx, rz) : new RegionFile(file, rx, rz);
            regions.put(Long.valueOf(rk), region);
        } catch (IOException e) {
            throw new IOException("创建区域文件 " + file.getName() + " 失败：" + e.getMessage());
        }
    }

    private Outcome paste(Clip src, int targetX, int targetZ, String transform) throws IOException {
        if (src == null || !src.ok()) throw new IOException("剪贴板是空的，先复制或剪切区块");
        Clip c = src;
        String mode = transform == null ? "none" : transform.trim().toLowerCase(Locale.ROOT);
        if (mode.length() > 0 && !"none".equals(mode)) {
            try {
                int[] newSize = new int[2];
                TreeMap<Long, byte[]> moved = ChunkOps.transformClipboardChunks(c.chunks, mode, c.sizeX, c.sizeZ, newSize);
                Clip nc = new Clip();
                nc.minX = c.minX; nc.minZ = c.minZ; nc.sizeX = newSize[0]; nc.sizeZ = newSize[1];
                nc.yMin = c.yMin; nc.yMax = c.yMax; nc.fullHeight = c.fullHeight;
                nc.source = c.source; nc.created = c.created; nc.chunks = moved;
                c = nc;
            } catch (Exception e) {
                throw new IOException("粘贴变换失败：" + e.getMessage());
            }
        }

        List<long[]> slots = new ArrayList<long[]>(); // [targetKey, relKey]
        LinkedHashSet<Long> regionKeys = new LinkedHashSet<Long>();
        for (Long rel : c.chunks.keySet()) {
            int dx = keyX(rel.longValue()), dz = keyZ(rel.longValue());
            int x = targetX + dx, z = targetZ + dz;
            slots.add(new long[] { pack(x, z), rel.longValue() });
            regionKeys.add(Long.valueOf(regionKey(x, z)));
        }
        for (Long rk : regionKeys) ensureRegion(rk.longValue());

        Prep prep = prepareWrite(regionKeys);
        List<Long> refreshed = new ArrayList<Long>();
        int stamp = nowSec();
        try {
            for (long[] slot : slots) {
                int x = keyX(slot[0]), z = keyZ(slot[0]);
                long rel = slot[1];
                RegionFile region = regions.get(Long.valueOf(regionKey(x, z)));
                int index = indexOf(x, z);
                byte[] source = c.chunks.get(Long.valueOf(rel));
                byte[] merged;
                if (c.fullHeight) {
                    merged = ChunkOps.withPosition(source, x, z);
                } else {
                    byte[] destination = region.has(index) ? region.readNbt(index) : null;
                    merged = ChunkOps.merge(destination, source, c.yMin, c.yMax, x, z);
                }
                region.putNbt(index, merged, stamp);
                refreshed.add(Long.valueOf(pack(x, z)));
            }
        } catch (Exception e) {
            restore(prep.snapshot);
            scan();
            throw new IOException("粘贴失败，已回滚：" + e.getMessage());
        }
        Outcome o = new Outcome();
        o.removed = refreshed.size();
        o.refreshed = refreshed.size();
        o.backupDir = prep.backupDir;
        o.touched = commitEdit(regionKeys, prep.snapshot, prep.backupDir, new ArrayList<Long>(), refreshed);
        return o;
    }

    private Map<String, Object> undoLast() {
        Map<String, Object> resp = new LinkedHashMap<String, Object>();
        if (undo.isEmpty()) {
            resp.put("ok", Boolean.FALSE);
            resp.put("message", "没有可撤销的操作");
            resp.put("chunks", new ArrayList<Map<String, Object>>(chunks.values()));
            resp.put("canUndo", Boolean.FALSE);
            resp.put("undoDepth", 0);
            return resp;
        }
        LinkedHashMap<String, byte[]> snapshot = undo.remove(undo.size() - 1);
        List<String> failed = new ArrayList<String>();
        for (Map.Entry<String, byte[]> e : snapshot.entrySet()) {
            File f = new File(e.getKey());
            try {
                if (e.getValue() == null) Files.deleteIfExists(f.toPath());
                else Files.write(f.toPath(), e.getValue());
            } catch (Exception ex) {
                failed.add(f.getName() + "：" + ex.getMessage());
            }
        }
        scan();
        boolean ok = failed.isEmpty();
        resp.put("ok", Boolean.valueOf(ok));
        if (ok) {
            resp.put("message", "已撤销上一步");
        } else {
            StringBuilder sb = new StringBuilder("部分文件还原失败：");
            for (int i = 0; i < failed.size(); i++) { if (i > 0) sb.append("；"); sb.append(failed.get(i)); }
            resp.put("message", sb.toString());
        }
        resp.put("chunks", new ArrayList<Map<String, Object>>(chunks.values()));
        resp.put("canUndo", Boolean.valueOf(!undo.isEmpty()));
        resp.put("undoDepth", undo.size());
        return resp;
    }

    // ================================================================ 筛选 / 字段修改

    private Map<String, Object> filter(Map<String, Object> req) {
        boolean matchAll = !"any".equals(Json.str(req, "match", "all"));
        List<String[]> criteria = new ArrayList<String[]>();
        List<Object> arr = Json.asArr(req.get("criteria"));
        if (arr != null) {
            for (Object o : arr) {
                Map<String, Object> c = Json.asObj(o);
                if (c == null) continue;
                String t = Json.str(c, "type", "");
                if (t.trim().length() == 0) continue;
                criteria.add(new String[] { t, Json.str(c, "op", "="), Json.str(c, "value", "") });
            }
        }
        if (criteria.isEmpty()) throw new IllegalArgumentException("至少添加一条筛选条件");

        List<Long> keys;
        List<Object> scopeArr = Json.asArr(req.get("scope"));
        boolean scoped = scopeArr != null;
        if (scoped) keys = parseKeys(scopeArr); else keys = new ArrayList<Long>(chunks.keySet());

        long t0 = System.nanoTime();
        List<Object> hits = new ArrayList<Object>();
        int scanned = 0, failed = 0;
        for (Long k : keys) {
            int cx = keyX(k.longValue()), cz = keyZ(k.longValue());
            ChunkOps.Facts facts = null;
            if (chunks.containsKey(k)) {
                RegionFile region = regions.get(Long.valueOf(regionKey(cx, cz)));
                if (region != null) {
                    byte[] nbt = region.readNbt(indexOf(cx, cz));
                    if (nbt != null) {
                        try { facts = ChunkOps.extract(nbt); } catch (Exception e) { facts = null; }
                    }
                }
            }
            if (facts == null) { failed++; continue; }
            scanned++;
            boolean all = true, any = false;
            for (String[] c : criteria) {
                boolean hit = ChunkOps.match(facts, cx, cz, c[0], c[1], c[2]);
                if (!hit) all = false; else any = true;
            }
            boolean ok = matchAll ? all : any;
            if (ok) hits.add(Json.arr(cx, cz));
        }
        long elapsed = (System.nanoTime() - t0) / 1000000L;
        Map<String, Object> m = new LinkedHashMap<String, Object>();
        m.put("ok", Boolean.TRUE);
        m.put("chunks", hits);
        m.put("count", hits.size());
        m.put("scanned", scanned);
        m.put("failed", failed);
        m.put("elapsedMs", elapsed);
        m.put("engine", "java");
        return m;
    }

    private static void validateTransform(String field, String value, String from, String to) {
        String f = field == null ? "" : field.trim().toLowerCase(Locale.ROOT);
        if ("deleteentities".equals(f) || "deleteblockentities".equals(f) || "fixstatus".equals(f)
                || "deletesections".equals(f) || "deletestructures".equals(f) || "preventretrogen".equals(f)
                || "forceblend".equals(f) || "fixheightmaps".equals(f)) return;
        if ("replaceblocks".equals(f)) {
            String fr = from == null ? "" : from.trim();
            String tt = to == null ? "" : to.trim();
            if (fr.length() == 0) fr = value == null ? "" : value.trim();
            if (tt.length() == 0) throw new IllegalArgumentException("请填写要替换成的目标方块，例如 minecraft:stone");
            if (fr.length() == 0) throw new IllegalArgumentException("请填写要被替换的方块，例如 minecraft:dirt");
            if (ChunkOps.normalizeBlockId(fr).equals(ChunkOps.normalizeBlockId(tt))) throw new IllegalArgumentException("要替换的方块和目标方块相同");
            return;
        }
        if ("setbiome".equals(f)) {
            if (value == null || value.trim().length() == 0) throw new IllegalArgumentException("请填写群系 id，例如 minecraft:plains");
            return;
        }
        if ("setstatus".equals(f)) {
            if (value == null || value.trim().length() == 0) throw new IllegalArgumentException("请输入状态值，例如 full 或 minecraft:full");
            return;
        }
        if ("inhabitedtime".equals(f) || "lastupdate".equals(f)) { ChunkOps.parseLongValue(value); return; }
        if ("dataversion".equals(f)) { ChunkOps.parseIntValue(value); return; }
        throw new IllegalArgumentException("未知的字段操作：" + field);
    }

    private static final Map<String, String> FIELD_LABELS = new LinkedHashMap<String, String>();
    static {
        FIELD_LABELS.put("deleteEntities", "删除实体");
        FIELD_LABELS.put("deleteBlockEntities", "删除方块实体（箱子/熔炉/告示牌等的数据）");
        FIELD_LABELS.put("replaceBlocks", "替换方块");
        FIELD_LABELS.put("setBiome", "设置群系");
        FIELD_LABELS.put("setStatus", "设置生成状态");
        FIELD_LABELS.put("fixStatus", "修复状态（empty→full）");
        FIELD_LABELS.put("inhabitedTime", "设置栖息时间");
        FIELD_LABELS.put("lastUpdate", "设置最后更新时间");
        FIELD_LABELS.put("dataVersion", "设置数据版本");
        FIELD_LABELS.put("deleteSections", "删除 Y 段 section");
        FIELD_LABELS.put("deleteStructures", "删除结构数据");
        FIELD_LABELS.put("preventRetrogen", "阻止追溯生成");
        FIELD_LABELS.put("forceBlend", "强制混合（blending_data）");
        FIELD_LABELS.put("fixHeightmaps", "清除高度图（由游戏重算）");
    }

    private static String labelOf(String field) {
        for (Map.Entry<String, String> e : FIELD_LABELS.entrySet()) {
            if (e.getKey().equalsIgnoreCase(field == null ? "" : field.trim())) return e.getValue();
        }
        return field;
    }

    private Map<String, Object> transform(Map<String, Object> req) throws IOException {
        long t0 = System.nanoTime();
        String field = Json.str(req, "field", "").trim();
        String value = Json.str(req, "value", "").trim();
        String from = Json.str(req, "from", "").trim();
        String to = Json.str(req, "to", "").trim();
        int rawMin = Json.i(req, "yMin", ChunkOps.WORLD_MIN_Y), rawMax = Json.i(req, "yMax", ChunkOps.WORLD_MAX_Y);
        int yMin = Math.min(rawMin, rawMax), yMax = Math.max(rawMin, rawMax);
        if (!labelOf(field).equals(field) && !FIELD_LABELS.containsKey(field)) {
            // 不区分大小写地找键；找不到就报错
            boolean found = false;
            for (String k : FIELD_LABELS.keySet()) if (k.equalsIgnoreCase(field)) { found = true; break; }
            if (!found) throw new IllegalArgumentException("未知的字段操作：" + field);
        }
        validateTransform(field, value, from, to);
        List<Long> keys = parseKeys(req.get("chunks"));
        if (keys.isEmpty()) throw new IllegalArgumentException("先用左键选中要修改的区块（或先用筛选 / CSV 导入得到选区）");

        List<Long> targets = existing(keys);
        if (targets.isEmpty()) throw new IOException("选区里没有已生成的区块");
        LinkedHashMap<Long, List<Long>> by = groupByRegion(targets);
        for (Long rk : by.keySet()) {
            if (!regions.containsKey(rk)) throw new IOException("对应区域文件不在内存里，请先刷新");
        }
        Prep prep = prepareWrite(by.keySet());
        List<Long> refreshed = new ArrayList<Long>();
        int stamp = nowSec();
        try {
            for (Map.Entry<Long, List<Long>> e : by.entrySet()) {
                RegionFile region = regions.get(e.getKey());
                for (Long k : e.getValue()) {
                    int cx = keyX(k.longValue()), cz = keyZ(k.longValue());
                    int index = indexOf(cx, cz);
                    if (!region.has(index)) continue;
                    byte[] nbt = region.readNbt(index);
                    if (nbt == null) { skipped++; continue; }
                    Nbt.CompoundTag root = Nbt.read(nbt);
                    int changed = ChunkOps.applyTransform(root, field, value, from, to, yMin, yMax);
                    if (changed <= 0) continue;
                    region.putNbt(index, Nbt.write(root), stamp);
                    refreshed.add(k);
                }
            }
        } catch (Exception e) {
            restore(prep.snapshot);
            scan();
            throw new IOException("字段修改失败，已回滚：" + e.getMessage());
        }

        String label = labelOf(field);
        int changedCount = refreshed.size();
        Map<String, Object> m = new LinkedHashMap<String, Object>();
        if (changedCount == 0) {
            String msg = "「" + label + "」没有需要改动的内容（" + keys.size() + " 个选中区块都已是目标状态或为空）";
            m.put("ok", Boolean.FALSE);
            m.put("error", msg);
            m.put("message", msg);
            m.put("changed", 0);
            m.put("chunks", new ArrayList<Map<String, Object>>(chunks.values()));
            m.put("canUndo", Boolean.valueOf(!undo.isEmpty()));
            m.put("undoDepth", undo.size());
            m.put("backup", prep.backupDir);
            m.put("elapsedMs", (System.nanoTime() - t0) / 1000000L);
            return m;
        }
        commitEdit(by.keySet(), prep.snapshot, prep.backupDir, new ArrayList<Long>(), refreshed);
        String msg = "已对 " + changedCount + " 个区块应用「" + label + "」";
        m.put("ok", Boolean.TRUE);
        m.put("error", null);
        m.put("message", msg);
        m.put("changed", changedCount);
        m.put("chunks", new ArrayList<Map<String, Object>>(chunks.values()));
        m.put("canUndo", Boolean.valueOf(!undo.isEmpty()));
        m.put("undoDepth", undo.size());
        m.put("backup", prep.backupDir);
        m.put("elapsedMs", (System.nanoTime() - t0) / 1000000L);
        m.put("engine", "java");
        return m;
    }

    // ================================================================ 会话命令分发

    Map<String, Object> handle(Map<String, Object> req) {
        String cmd = Json.str(req, "cmd", "load");
        try {
            if ("load".equals(cmd)) {
                scan();
                return loadResult();
            }
            if ("op".equals(cmd)) return handleOp(req);
            if ("undo".equals(cmd)) return undoLast();
            if ("filter".equals(cmd)) return filter(req);
            if ("transform".equals(cmd)) return transform(req);
            if ("shutdown".equals(cmd)) return Json.obj("ok", Boolean.TRUE);
            return Json.obj("ok", Boolean.FALSE, "error", "未知命令：" + cmd);
        } catch (IllegalArgumentException e) {
            return Json.obj("ok", Boolean.FALSE, "error", e.getMessage() == null ? "参数不合法" : e.getMessage());
        } catch (Exception e) {
            return Json.obj("ok", Boolean.FALSE, "error", e.getMessage() == null ? e.toString() : e.getMessage());
        }
    }

    private Map<String, Object> handleOp(Map<String, Object> req) throws IOException {
        String op = Json.str(req, "op", "").toLowerCase(Locale.ROOT);
        int yMin = Json.i(req, "yMin", ChunkOps.WORLD_MIN_Y), yMax = Json.i(req, "yMax", ChunkOps.WORLD_MAX_Y);
        if (yMin > yMax) { int t = yMin; yMin = yMax; yMax = t; }
        yMin = Math.max(ChunkOps.WORLD_MIN_Y, Math.min(ChunkOps.WORLD_MAX_Y, yMin));
        yMax = Math.max(ChunkOps.WORLD_MIN_Y, Math.min(ChunkOps.WORLD_MAX_Y, yMax));
        List<Long> keys = parseKeys(req.get("chunks"));
        String label = Json.str(req, "source", "");

        if ("copy".equals(op)) {
            if (keys.isEmpty()) throw new IOException("先左键选中要复制的区块");
            Clip clip = copyChunks(keys, yMin, yMax, label);
            clipboard = clip;
            Map<String, Object> m = new LinkedHashMap<String, Object>();
            m.put("ok", Boolean.TRUE);
            m.put("kind", "copy");
            m.put("clipboard", clip.info());
            m.put("copied", clip.count());
            m.put("engine", "java");
            return m;
        }
        if ("cut".equals(op)) {
            if (keys.isEmpty()) throw new IOException("先左键选中要剪切的区块");
            Clip clip = copyChunks(keys, yMin, yMax, label);
            Outcome o = applyDelete(keys);
            clipboard = clip;   // 删除成功后才替换剪贴板：删除失败（回滚）时旧剪贴板保持不变
            Map<String, Object> m = new LinkedHashMap<String, Object>();
            m.put("ok", Boolean.TRUE);
            m.put("kind", "cut");
            m.put("clipboard", clip.info());
            m.put("copied", clip.count());
            m.put("removed", o.removed);
            m.put("chunks", new ArrayList<Map<String, Object>>(chunks.values()));
            m.put("canUndo", Boolean.valueOf(!undo.isEmpty()));
            m.put("undoDepth", undo.size());
            m.put("backup", o.backupDir);
            m.put("engine", "java");
            return m;
        }
        if ("paste".equals(op)) {
            int tx = Json.i(req, "targetX", Integer.MIN_VALUE), tz = Json.i(req, "targetZ", Integer.MIN_VALUE);
            if (tx == Integer.MIN_VALUE || tz == Integer.MIN_VALUE) throw new IOException("缺少粘贴目标坐标");
            String transform = Json.str(req, "transform", "none");
            int countBefore = clipboard == null ? 0 : clipboard.count();
            Outcome o = paste(clipboard, tx, tz, transform);
            Map<String, Object> m = new LinkedHashMap<String, Object>();
            m.put("ok", Boolean.TRUE);
            m.put("kind", "paste");
            m.put("pasted", countBefore);
            m.put("targetX", tx);
            m.put("targetZ", tz);
            m.put("transform", transform);
            m.put("refreshed", o.refreshed);
            m.put("chunks", new ArrayList<Map<String, Object>>(chunks.values()));
            m.put("canUndo", Boolean.valueOf(!undo.isEmpty()));
            m.put("undoDepth", undo.size());
            m.put("backup", o.backupDir);
            m.put("engine", "java");
            return m;
        }
        if ("regen".equals(op)) {
            if (keys.isEmpty()) throw new IOException("先左键选中要重新生成的区块");
            boolean full = ChunkOps.coversFullHeight(yMin, yMax);
            Outcome o = regenerate(keys, yMin, yMax);
            Map<String, Object> m = new LinkedHashMap<String, Object>();
            m.put("ok", Boolean.TRUE);
            m.put("kind", "regen");
            m.put("full", Boolean.valueOf(full));
            m.put("removed", o.removed);
            m.put("refreshed", o.refreshed);
            m.put("yMin", yMin);
            m.put("yMax", yMax);
            m.put("chunks", new ArrayList<Map<String, Object>>(chunks.values()));
            m.put("canUndo", Boolean.valueOf(!undo.isEmpty()));
            m.put("undoDepth", undo.size());
            m.put("backup", o.backupDir);
            m.put("engine", "java");
            return m;
        }
        if ("air".equals(op)) {
            if (keys.isEmpty()) throw new IOException("先左键选中要替换的区块");
            int airMin = yMin, airMax = yMax;
            if (ChunkOps.coversFullHeight(airMin, airMax)) airMax = ChunkOps.WORLD_MAX_Y - 1;
            Outcome o = regenerate(keys, airMin, airMax);
            Map<String, Object> m = new LinkedHashMap<String, Object>();
            m.put("ok", Boolean.TRUE);
            m.put("kind", "air");
            m.put("yMin", airMin);
            m.put("yMax", airMax);
            m.put("removed", o.removed);
            m.put("refreshed", o.refreshed);
            m.put("chunks", new ArrayList<Map<String, Object>>(chunks.values()));
            m.put("canUndo", Boolean.valueOf(!undo.isEmpty()));
            m.put("undoDepth", undo.size());
            m.put("backup", o.backupDir);
            m.put("engine", "java");
            return m;
        }
        throw new IOException("未知的区块操作：" + op);
    }
}
