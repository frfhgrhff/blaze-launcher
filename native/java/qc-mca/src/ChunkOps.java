import java.util.ArrayList;
import java.util.HashMap;
import java.util.HashSet;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Locale;
import java.util.Map;
import java.util.Set;
import java.util.TreeMap;
import java.util.regex.Pattern;

/**
 * 区块 NBT 的纯函数工具箱（不碰文件读写）：扫描摘要、筛选条件、字段修改、
 * Y 段裁剪 / 清空 / 合并、剪贴板旋转镜像。逐条对应 C# 侧 ChunkTools / ChunkNbt 的语义，
 * 便于两套引擎 A/B 对比。
 */
final class ChunkOps {
    private ChunkOps() { }

    static final int WORLD_MIN_Y = -64;
    static final int WORLD_MAX_Y = 319;
    static final long MAX_CLIPBOARD_BYTES = 512L * 1024 * 1024;

    // ================================================================ 基础结构

    static Nbt.CompoundTag body(Nbt.CompoundTag root) {
        Nbt.CompoundTag level = Nbt.compound(root.map.get("Level"));
        return level != null ? level : root;
    }

    static Nbt.ListTag sections(Nbt.CompoundTag root) {
        Nbt.ListTag l = Nbt.list(root.map.get("sections"));
        if (l != null) return l;
        return Nbt.list(body(root).map.get("Sections"));
    }

    static Nbt.ListTag palette(Nbt.CompoundTag section) {
        Nbt.CompoundTag states = Nbt.compound(section.map.get("block_states"));
        if (states != null) {
            Nbt.ListTag p = Nbt.list(states.map.get("palette"));
            if (p != null) return p;
        }
        return Nbt.list(section.map.get("Palette"));
    }

    static Nbt.ListTag biomePalette(Nbt.CompoundTag section) {
        Nbt.CompoundTag biomes = Nbt.compound(section.map.get("biomes"));
        if (biomes != null) {
            Nbt.ListTag p = Nbt.list(biomes.map.get("palette"));
            if (p != null) return p;
        }
        return Nbt.list(section.map.get("Biomes"));
    }

    static String normalizeBlockId(String raw) {
        String s = raw == null ? "" : raw.trim().toLowerCase(Locale.ROOT);
        if (s.length() == 0) return s;
        return s.indexOf(':') >= 0 ? s : "minecraft:" + s;
    }

    static String shortName(String raw) {
        String s = raw == null ? "" : raw.trim().toLowerCase(Locale.ROOT);
        int i = s.indexOf(':');
        return i >= 0 ? s.substring(i + 1) : s;
    }

    static int floorDiv(int value, int unit) {
        if (value >= 0) return value / unit;
        return -((-value + unit - 1) / unit);
    }

    static int[] align(int yMin, int yMax) {
        if (yMin > yMax) { int t = yMin; yMin = yMax; yMax = t; }
        return new int[] { floorDiv(yMin, 16) * 16, floorDiv(yMax, 16) * 16 + 15 };
    }

    static boolean coversFullHeight(int yMin, int yMax) {
        return Math.min(yMin, yMax) <= WORLD_MIN_Y && Math.max(yMin, yMax) >= WORLD_MAX_Y;
    }

    static boolean wildcardMatch(String pattern, String text) {
        String[] parts = pattern.split("\\*", -1);
        StringBuilder rx = new StringBuilder("^");
        for (int i = 0; i < parts.length; i++) {
            if (i > 0) rx.append(".*");
            rx.append(Pattern.quote(parts[i]));
        }
        rx.append("$");
        return Pattern.compile(rx.toString(), Pattern.CASE_INSENSITIVE | Pattern.UNICODE_CASE).matcher(text).matches();
    }

    // ================================================================ 扫描摘要（对应 C# ChunkSnapshot）

    private static final class Section {
        int y;
        String[] palette = new String[0];
        long[] data;
    }

    private static String baseName(String raw) {
        if (raw == null || raw.length() == 0) return "";
        String s = raw;
        int bracket = s.indexOf('[');
        if (bracket > 0) s = s.substring(0, bracket);
        if (s.regionMatches(true, 0, "minecraft:", 0, 10)) s = s.substring(10);
        return s;
    }

    /** 与 C# BlockTextures.FallbackColor 同一套规则，保证两套引擎算出的地图代表色一致。 */
    static int fallbackColor(String block) {
        String name = baseName(block).toLowerCase(Locale.ROOT);
        if (name.contains("grass") || name.contains("leaves") || name.contains("moss")) return 0xFF5F9B3E;
        if (name.contains("water")) return 0xFF3A6BB5;
        if (name.contains("lava")) return 0xFFD85A1E;
        if (name.contains("sand")) return 0xFFDCCB92;
        if (name.contains("dirt") || name.contains("mud")) return 0xFF8B6541;
        if (name.contains("stone") || name.contains("cobble") || name.contains("deepslate")) return 0xFF8A8A8A;
        if (name.contains("wood") || name.contains("planks") || name.contains("log")) return 0xFF9C7A4D;
        if (name.contains("glass") || name.contains("pane")) return 0xFFA8D8E8;
        if (name.contains("brick")) return 0xFF9A5340;
        if (name.contains("copper")) return 0xFFB26A4A;
        if (name.contains("gold")) return 0xFFE8C24A;
        if (name.contains("iron")) return 0xFFC8C8C8;
        if (name.contains("diamond")) return 0xFF4AD8D0;
        if (name.contains("emerald")) return 0xFF3FC463;
        if (name.contains("redstone")) return 0xFFB02020;
        if (name.contains("netherrack")) return 0xFF6E2B2B;
        if (name.contains("quartz")) return 0xFFEDE6DD;
        if (name.contains("wool") || name.contains("concrete")) return 0xFFD8D8D8;
        int hash = 0;
        for (int i = 0; i < name.length(); i++) hash = hash * 31 + name.charAt(i);
        int r = 96 + Math.abs(hash / 7) % 96;
        int g = 96 + Math.abs(hash / 13) % 96;
        int b = 96 + Math.abs(hash / 29) % 96;
        return 0xFF000000 | (r << 16) | (g << 8) | b;
    }

    private static boolean isAir(String block) {
        return "minecraft:air".equals(block) || "minecraft:cave_air".equals(block) || "minecraft:void_air".equals(block)
                || "air".equals(block) || "cave_air".equals(block) || "void_air".equals(block);
    }

    private static Map<Integer, Section> readSections(Nbt.CompoundTag root, Nbt.CompoundTag body) {
        Map<Integer, Section> out = new HashMap<Integer, Section>();
        Nbt.ListTag list = sections(root);
        if (list == null) return out;
        for (Nbt.Tag item : list.items) {
            Nbt.CompoundTag sec = Nbt.compound(item);
            if (sec == null) continue;
            Nbt.Tag yTag = sec.map.get("Y");
            if (!(yTag instanceof Nbt.ByteTag)) continue;
            int y = ((Nbt.ByteTag) yTag).v; // 有符号字节
            Nbt.CompoundTag states = Nbt.compound(sec.map.get("block_states"));
            Nbt.ListTag pl = states != null ? Nbt.list(states.map.get("palette")) : null;
            if (pl == null) pl = Nbt.list(sec.map.get("Palette"));
            if (pl == null || pl.items.isEmpty()) continue;
            Section s = new Section();
            s.y = y;
            s.palette = new String[pl.items.size()];
            for (int i = 0; i < s.palette.length; i++) {
                Nbt.CompoundTag pc = Nbt.compound(pl.items.get(i));
                String name = pc == null ? null : Nbt.str(pc, "Name");
                s.palette[i] = name != null ? name : "minecraft:air";
            }
            Nbt.LongArrayTag data = states != null ? Nbt.longArray(states.map.get("data")) : null;
            if (data == null) data = Nbt.longArray(sec.map.get("BlockStates"));
            s.data = data == null ? null : data.v;
            out.put(Integer.valueOf(y), s);
        }
        return out;
    }

    private static int[] readHeightmap(Nbt.CompoundTag root, Nbt.CompoundTag body) {
        Nbt.CompoundTag maps = Nbt.compound(root.map.get("Heightmaps"));
        if (maps == null) maps = Nbt.compound(body.map.get("Heightmaps"));
        if (maps == null) return null;
        Nbt.LongArrayTag data = Nbt.longArray(maps.map.get("WORLD_SURFACE"));
        if (data == null) data = Nbt.longArray(maps.map.get("MOTION_BLOCKING"));
        if (data == null || data.v.length == 0) return null;
        long[] d = data.v;
        int[] heights = new int[256];
        for (int i = 0; i < 256; i++) {
            int bit = i * 9;
            int startLong = bit >> 6;
            int startOffset = bit & 63;
            if (startLong >= d.length) { heights[i] = 0; continue; }
            long value = d[startLong] >>> startOffset;
            if (startOffset > 55 && startLong + 1 < d.length) value |= d[startLong + 1] << (64 - startOffset);
            heights[i] = (int) (value & 0x1FFL);
        }
        return heights;
    }

    private static String blockAt(Map<Integer, Section> sections, int x, int y, int z) {
        Section s = sections.get(Integer.valueOf(y >> 4));
        if (s == null) return null;
        int index = (y & 15) * 256 + (z & 15) * 16 + (x & 15);
        if (s.data == null || s.palette.length == 1) return s.palette[0];
        int bits = Math.max(4, Nbt.bitsNeeded(s.palette.length));
        int perLong = 64 / bits;
        int longIndex = index / perLong;
        if (longIndex >= s.data.length) return null;
        int offset = (index % perLong) * bits;
        long mask = (1L << bits) - 1L;
        int value = (int) ((s.data[longIndex] >>> offset) & mask);
        return value >= 0 && value < s.palette.length ? s.palette[value] : null;
    }

    private static String resolveSurface(Map<Integer, Section> sections, int[] heights, int x, int z) {
        int hi = z * 16 + x;
        if (heights != null && heights.length > hi) {
            for (int y = heights[hi] - 1; y >= heights[hi] - 4; y--) {
                String b = blockAt(sections, x, y, z);
                if (b == null || isAir(b)) continue;
                return b;
            }
        }
        int top = Integer.MIN_VALUE, bottom = Integer.MAX_VALUE;
        for (Integer key : sections.keySet()) {
            int sy = key.intValue();
            if (sy > top) top = sy;
            if (sy < bottom) bottom = sy;
        }
        if (top == Integer.MIN_VALUE) return null;
        for (int y = (top << 4) + 15; y >= (bottom << 4); y--) {
            String b = blockAt(sections, x, y, z);
            if (b == null || isAir(b)) continue;
            return b;
        }
        return null;
    }

    /** 生成地图快照（chunks 数组里的一项）；color 为有符号 32 位 ARGB。 */
    static Map<String, Object> snapshotJson(Nbt.CompoundTag root, int cx, int cz) {
        Nbt.CompoundTag body = body(root);
        String status = Nbt.str(root, "Status");
        if (status == null) status = Nbt.str(body, "Status");
        if (status == null) status = "";
        Long inhabited = Nbt.optLong(body, "InhabitedTime");
        Long lastUpdate = Nbt.optLong(body, "LastUpdate");
        Integer dataVersion = Nbt.optIntStrict(root, "DataVersion");
        int entityCount = listSize(firstList(root.map.get("entities"), body.map.get("entities"), body.map.get("Entities")));
        int blockEntityCount = listSize(firstList(root.map.get("block_entities"), body.map.get("block_entities"), body.map.get("TileEntities")));

        Map<Integer, Section> secs = readSections(root, body);
        int[] heights = readHeightmap(root, body);
        int[] sx = { 4, 12, 4, 12, 8 };
        int[] sz = { 4, 4, 12, 12, 8 };
        long ar = 0, ag = 0, ab = 0;
        int counted = 0;
        LinkedHashMap<String, Integer> names = new LinkedHashMap<String, Integer>();
        for (int i = 0; i < sx.length; i++) {
            String b = resolveSurface(secs, heights, sx[i], sz[i]);
            if (b == null) continue;
            int argb = fallbackColor(b);
            ar += (argb >> 16) & 0xFF;
            ag += (argb >> 8) & 0xFF;
            ab += argb & 0xFF;
            counted++;
            Integer old = names.get(b);
            names.put(b, old == null ? 1 : old + 1);
        }
        long color = 0xFF606060L;
        if (counted > 0) {
            long r = (ar / counted) & 0xFF, g = (ag / counted) & 0xFF, bl = (ab / counted) & 0xFF;
            color = 0xFF000000L | (r << 16) | (g << 8) | bl;
        }
        String topBlock = "";
        int best = 0;
        for (Map.Entry<String, Integer> e : names.entrySet()) {
            if (e.getValue().intValue() <= best) continue;
            best = e.getValue().intValue();
            topBlock = e.getKey();
        }
        Map<String, Object> m = new LinkedHashMap<String, Object>();
        m.put("x", cx);
        m.put("z", cz);
        m.put("color", (long) (int) color);
        m.put("status", status);
        m.put("inhabited", inhabited == null ? 0L : inhabited.longValue());
        m.put("surface", topBlock);
        m.put("lastUpdate", lastUpdate == null ? 0L : lastUpdate.longValue());
        m.put("dataVersion", dataVersion == null ? 0 : dataVersion.intValue());
        m.put("entities", entityCount);
        m.put("blockEntities", blockEntityCount);
        return m;
    }

    private static Nbt.ListTag firstList(Nbt.Tag a, Nbt.Tag b, Nbt.Tag c) {
        if (a instanceof Nbt.ListTag) return (Nbt.ListTag) a;
        if (b instanceof Nbt.ListTag) return (Nbt.ListTag) b;
        if (c instanceof Nbt.ListTag) return (Nbt.ListTag) c;
        return null;
    }

    private static int listSize(Nbt.ListTag l) { return l == null ? 0 : l.items.size(); }

    // ================================================================ 统计 / 筛选（对应 C# ChunkTools.Facts / Match）

    static final class Facts {
        long inhabitedTime, lastUpdate;
        int dataVersion;
        String status = "";
        int entityCount, blockEntityCount;
        Set<String> blocks = new HashSet<String>();
        Set<String> structures = new HashSet<String>();
        Set<String> biomes = new HashSet<String>();
    }

    static Facts extract(byte[] rawNbt) {
        Nbt.CompoundTag root = Nbt.read(rawNbt);
        Nbt.CompoundTag body = body(root);
        Facts f = new Facts();
        Long it = Nbt.optLong(body, "InhabitedTime");
        if (it == null) it = Nbt.optLong(root, "InhabitedTime");
        f.inhabitedTime = it == null ? 0L : it.longValue();
        Long lu = Nbt.optLong(body, "LastUpdate");
        if (lu == null) lu = Nbt.optLong(root, "LastUpdate");
        f.lastUpdate = lu == null ? 0L : lu.longValue();
        Integer dv = Nbt.optIntStrict(root, "DataVersion");
        f.dataVersion = dv == null ? 0 : dv.intValue();
        String st = Nbt.str(root, "Status");
        if (st == null) st = Nbt.str(body, "Status");
        f.status = st == null ? "" : st;
        f.entityCount = listSize(firstList(root.map.get("entities"), body.map.get("Entities"), body.map.get("entities")));
        f.blockEntityCount = listSize(firstList(root.map.get("block_entities"), body.map.get("block_entities"), body.map.get("TileEntities")));

        Nbt.ListTag secs = sections(root);
        if (secs != null) {
            for (Nbt.Tag item : secs.items) {
                Nbt.CompoundTag sec = Nbt.compound(item);
                if (sec == null) continue;
                Nbt.ListTag pl = palette(sec);
                if (pl != null) {
                    for (Nbt.Tag p : pl.items) {
                        Nbt.CompoundTag pc = Nbt.compound(p);
                        String name = pc == null ? null : Nbt.str(pc, "Name");
                        if (name != null && name.length() > 0) f.blocks.add(normalizeBlockId(name));
                    }
                }
                Nbt.ListTag bpl = biomePalette(sec);
                if (bpl != null) {
                    for (Nbt.Tag p : bpl.items) {
                        if (p instanceof Nbt.StringTag) {
                            String v = ((Nbt.StringTag) p).v;
                            if (v.length() > 0) f.biomes.add(normalizeBlockId(v));
                        } else if (p instanceof Nbt.CompoundTag) {
                            String bn = Nbt.str((Nbt.CompoundTag) p, "Name");
                            if (bn != null) f.biomes.add(normalizeBlockId(bn));
                        }
                    }
                }
            }
        }
        addStructureKeys(f, root);
        if (body != root) addStructureKeys(f, body);
        return f;
    }

    private static void addStructureKeys(Facts f, Nbt.CompoundTag holder) {
        Nbt.CompoundTag structures = Nbt.compound(holder.map.get("structures"));
        if (structures == null) structures = Nbt.compound(holder.map.get("Structures"));
        if (structures == null) return;
        Nbt.CompoundTag starts = Nbt.compound(structures.map.get("starts"));
        if (starts == null) starts = Nbt.compound(structures.map.get("Starts"));
        if (starts == null) return;
        for (String k : starts.map.keySet()) f.structures.add(k.toLowerCase(Locale.ROOT));
    }

    static boolean compare(double actual, String op, double want) {
        if (">=".equals(op)) return actual >= want;
        if ("<=".equals(op)) return actual <= want;
        if (">".equals(op)) return actual > want;
        if ("<".equals(op)) return actual < want;
        if ("!=".equals(op)) return Math.abs(actual - want) > 1e-9;
        return Math.abs(actual - want) <= 1e-9;
    }

    private static boolean numOp(long actual, String op, String value) {
        try {
            return compare(actual, op, Double.parseDouble(value.trim()));
        } catch (Exception e) {
            return false;
        }
    }

    private static double[] splitNums(String text, int count) {
        String[] parts = text.trim().split("[,，;；\\s]+");
        List<String> nonEmpty = new ArrayList<String>();
        for (String p : parts) if (p.trim().length() > 0) nonEmpty.add(p.trim());
        if (nonEmpty.size() < count) return null;
        double[] out = new double[count];
        try {
            for (int i = 0; i < count; i++) out[i] = Double.parseDouble(nonEmpty.get(i));
        } catch (Exception e) {
            return null;
        }
        return out;
    }

    static boolean match(Facts f, int cx, int cz, String type, String op, String value) {
        op = op == null ? "=" : op.trim();
        value = value == null ? "" : value.trim();
        String t = type == null ? "" : type.toLowerCase(Locale.ROOT);
        boolean neg = "!=".equals(op) || "!contains".equalsIgnoreCase(op) || "notcontains".equalsIgnoreCase(op);
        String opLow = op.toLowerCase(Locale.ROOT);
        if ("coords".equals(t)) {
            double[] p = splitNums(value, 4);
            if (p == null) return false;
            boolean ok = cx >= p[0] && cx <= p[1] && cz >= p[2] && cz <= p[3];
            return neg ? !ok : ok;
        }
        if ("radius".equals(t)) {
            double[] p = splitNums(value, 3);
            if (p == null) return false;
            double dx = cx - p[0], dz = cz - p[1];
            boolean ok = dx * dx + dz * dz <= p[2] * p[2] + 1e-9;
            return neg ? !ok : ok;
        }
        if ("inhabited".equals(t)) return numOp(f.inhabitedTime, op, value);
        if ("lastupdate".equals(t)) return numOp(f.lastUpdate, op, value);
        if ("dataversion".equals(t)) return numOp(f.dataVersion, op, value);
        if ("entities".equals(t)) return numOp(f.entityCount, op, value);
        if ("blockentities".equals(t)) return numOp(f.blockEntityCount, op, value);
        if ("status".equals(t)) {
            String actual = shortName(f.status);
            String want = shortName(value);
            if ("contains".equals(op)) return actual.contains(want);
            if ("!contains".equals(op)) return !actual.contains(want);
            if ("!=".equals(op)) return !actual.equals(want);
            return actual.equals(want);
        }
        if ("block".equals(t) || "structure".equals(t) || "biome".equals(t)) {
            Set<String> set = "block".equals(t) ? f.blocks : ("biome".equals(t) ? f.biomes : f.structures);
            boolean isStructure = "structure".equals(t);
            String want = normalizeBlockId(value);
            boolean has = false;
            boolean wildcard = want.indexOf('*') >= 0;
            for (String id : set) {
                String idLow = id.toLowerCase(Locale.ROOT);
                if (wildcard ? wildcardMatch(want, idLow) : idLow.equals(want)) { has = true; break; }
            }
            if (isStructure && !has && !wildcard) {
                String shortWant = shortName(want);
                for (String id : set) {
                    if (shortName(id).contains(shortWant)) { has = true; break; }
                }
            }
            return neg ? !has : has;
        }
        return false;
    }

    // ================================================================ 字段修改（对应 C# ChunkTools）

    private static final int CHANGED_OR_MISSING = Integer.MIN_VALUE;

    static boolean deleteEntities(Nbt.CompoundTag root) {
        Nbt.CompoundTag body = body(root);
        boolean changed = false;
        Nbt.ListTag l = Nbt.list(root.map.get("entities"));
        if (l != null) { l.items.clear(); changed = true; }
        if (body != root) {
            l = Nbt.list(body.map.get("Entities"));
            if (l != null) { l.items.clear(); changed = true; }
            l = Nbt.list(body.map.get("entities"));
            if (l != null) { l.items.clear(); changed = true; }
        }
        return changed;
    }

    static boolean deleteBlockEntities(Nbt.CompoundTag root) {
        Nbt.CompoundTag body = body(root);
        boolean changed = false;
        Nbt.CompoundTag[] holders = body == root ? new Nbt.CompoundTag[] { root } : new Nbt.CompoundTag[] { root, body };
        String[] keys = { "block_entities", "TileEntities" };
        for (Nbt.CompoundTag c : holders) {
            for (String key : keys) {
                Nbt.ListTag l = Nbt.list(c.map.get(key));
                if (l != null) { l.items.clear(); changed = true; }
            }
        }
        return changed;
    }

    static int replaceBlocks(Nbt.CompoundTag root, String fromId, String toId) {
        String from = normalizeBlockId(fromId), to = normalizeBlockId(toId);
        if (from.length() == 0 || to.length() == 0 || from.equals(to)) return 0;
        int changed = 0;
        Nbt.ListTag secs = sections(root);
        if (secs == null) return 0;
        for (Nbt.Tag item : secs.items) {
            Nbt.CompoundTag sec = Nbt.compound(item);
            if (sec == null) continue;
            Nbt.ListTag pl = palette(sec);
            if (pl == null) continue;
            for (Nbt.Tag p : pl.items) {
                Nbt.CompoundTag entry = Nbt.compound(p);
                String name = entry == null ? null : Nbt.str(entry, "Name");
                if (name == null || !normalizeBlockId(name).equals(from)) continue;
                Nbt.putString(entry, "Name", to);
                entry.map.remove("Properties");
                changed++;
            }
        }
        if (changed > 0) clearHeightmaps(root);
        return changed;
    }

    static int setBiome(Nbt.CompoundTag root, String biomeId) {
        String target = normalizeBlockId(biomeId);
        int changed = 0;
        Nbt.ListTag secs = sections(root);
        if (secs == null) return 0;
        for (Nbt.Tag item : secs.items) {
            Nbt.CompoundTag sec = Nbt.compound(item);
            if (sec == null) continue;
            Nbt.ListTag pl = biomePalette(sec);
            if (pl == null) continue;
            // C# 用 for 循环遍历正在修改的列表；这里用索引，行为一致
            for (int i = 0; i < pl.items.size(); i++) {
                Nbt.Tag p = pl.items.get(i);
                if (p instanceof Nbt.StringTag) {
                    Nbt.StringTag s = (Nbt.StringTag) p;
                    if (!normalizeBlockId(s.v).equals(target)) { s.v = target; changed++; }
                } else if (p instanceof Nbt.CompoundTag) {
                    Nbt.putString((Nbt.CompoundTag) p, "Name", target);
                    changed++;
                }
            }
        }
        return changed;
    }

    static boolean setStatus(Nbt.CompoundTag root, String status) {
        Nbt.CompoundTag body = body(root);
        boolean changed = false;
        String a = Nbt.str(root, "Status");
        if (a != null && !a.equals(status)) { Nbt.putString(root, "Status", status); changed = true; }
        if (body != root) {
            String b = Nbt.str(body, "Status");
            if (b != null && !b.equals(status)) { Nbt.putString(body, "Status", status); changed = true; }
        }
        return changed;
    }

    static boolean fixStatus(Nbt.CompoundTag root) {
        String status = Nbt.str(root, "Status");
        if (status == null) status = Nbt.str(body(root), "Status");
        if (status == null) status = "";
        if (!"empty".equals(shortName(status))) return false;
        Nbt.ListTag secs = sections(root);
        if (secs == null || secs.items.isEmpty()) return false;
        String target = status.regionMatches(true, 0, "minecraft:", 0, 10) ? "minecraft:full" : "full";
        return setStatus(root, target);
    }

    private static boolean setLongIn(Nbt.CompoundTag c, String key, long value) {
        Nbt.Tag old = c.map.get(key);
        if (old instanceof Nbt.LongTag) {
            Nbt.LongTag l = (Nbt.LongTag) old;
            if (l.v == value) return false;
            l.v = value;
            return true;
        }
        if (old instanceof Nbt.IntTag && ((Nbt.IntTag) old).v == value) {
            // 与 C# 原实现保持一致：原值是相等的 Int 时仍会改写成 Long 并报告已改动
        }
        Nbt.putLong(c, key, value);
        return true;
    }

    static boolean setLongField(Nbt.CompoundTag root, String key, long value) {
        Nbt.CompoundTag body = body(root);
        boolean changed = setLongIn(root, key, value);
        if (body != root) changed |= setLongIn(body, key, value);
        return changed;
    }

    static boolean setDataVersion(Nbt.CompoundTag root, int version) {
        Nbt.Tag old = root.map.get("DataVersion");
        if (old instanceof Nbt.IntTag && ((Nbt.IntTag) old).v == version) return false;
        Nbt.putInt(root, "DataVersion", version);
        return true;
    }

    static boolean clearHeightmaps(Nbt.CompoundTag root) {
        Nbt.CompoundTag body = body(root);
        boolean had = root.map.remove("Heightmaps") != null;
        if (body != root) had |= body.map.remove("Heightmaps") != null;
        return had;
    }

    private static void removeYInRange(Nbt.CompoundTag c, String key, int min, int max) {
        Nbt.ListTag list = Nbt.list(c.map.get(key));
        if (list == null) return;
        for (int i = list.items.size() - 1; i >= 0; i--) {
            Nbt.CompoundTag item = Nbt.compound(list.items.get(i));
            Integer y = item == null ? null : Nbt.tagInt(item.map.get("y"));
            if (y != null && (y.intValue() < min || y.intValue() > max)) list.items.remove(i);
        }
    }

    private static Integer posY(Nbt.CompoundTag c) {
        if (c == null) return null;
        Nbt.ListTag pos = Nbt.list(c.map.get("Pos"));
        if (pos == null || pos.items.size() < 2) return null;
        Nbt.Tag t = pos.items.get(1);
        if (t instanceof Nbt.DoubleTag) return (int) Math.floor(((Nbt.DoubleTag) t).v);
        if (t instanceof Nbt.FloatTag) return (int) Math.floor(((Nbt.FloatTag) t).v);
        return null;
    }

    private static void removePosYInRange(Nbt.CompoundTag c, String key, int min, int max) {
        Nbt.ListTag list = Nbt.list(c.map.get(key));
        if (list == null) return;
        for (int i = list.items.size() - 1; i >= 0; i--) {
            Integer y = posY(Nbt.compound(list.items.get(i)));
            if (y != null && (y.intValue() < min || y.intValue() > max)) list.items.remove(i);
        }
    }

    static int deleteSections(Nbt.CompoundTag root, int yMin, int yMax) {
        Nbt.ListTag secs = sections(root);
        if (secs == null) return 0;
        int[] al = align(yMin, yMax);
        int first = al[0] / 16, last = al[1] / 16;
        int removed = 0;
        for (int i = secs.items.size() - 1; i >= 0; i--) {
            Nbt.CompoundTag sec = Nbt.compound(secs.items.get(i));
            if (sec == null) continue;
            Integer sy = Nbt.tagInt(sec.map.get("Y"));
            if (sy != null && sy.intValue() >= first && sy.intValue() <= last) { secs.items.remove(i); removed++; }
        }
        Nbt.CompoundTag body = body(root);
        int min = al[0], max = al[1];
        removeYInRange(root, "block_entities", min, max);
        if (body != root) removeYInRange(body, "block_entities", min, max);
        removeYInRange(root, "TileEntities", min, max);
        if (body != root) removeYInRange(body, "TileEntities", min, max);
        removePosYInRange(root, "entities", min, max);
        if (body != root) {
            removePosYInRange(body, "entities", min, max);
            removePosYInRange(body, "Entities", min, max);
        }
        clearHeightmaps(root);
        return removed;
    }

    private static boolean structureMatches(String id, String pattern) {
        String p = pattern == null ? "" : pattern.trim().toLowerCase(Locale.ROOT);
        if (p.length() == 0) return false;
        String idLow = id.toLowerCase(Locale.ROOT);
        if ("*".equals(p) || "all".equals(p)) return true;
        if (p.indexOf(':') < 0) p = "minecraft:" + p;
        if (p.indexOf('*') >= 0) return wildcardMatch(p, idLow);
        return idLow.equals(p) || idLow.startsWith(p + "_");
    }

    private static int removeStructuresFrom(Nbt.CompoundTag holder, List<String> ids) {
        int removed = 0;
        Nbt.CompoundTag structures = Nbt.compound(holder.map.get("structures"));
        if (structures == null) structures = Nbt.compound(holder.map.get("Structures"));
        if (structures == null) return 0;
        String[] parts = { "starts", "References", "Starts", "references" };
        for (String part : parts) {
            Nbt.CompoundTag map = Nbt.compound(structures.map.get(part));
            if (map == null) continue;
            if (ids.isEmpty()) { removed += map.map.size(); map.map.clear(); continue; }
            List<String> keys = new ArrayList<String>(map.map.keySet());
            for (String key : keys) {
                boolean hit = false;
                for (String pattern : ids) if (structureMatches(key, pattern)) { hit = true; break; }
                if (hit) { map.map.remove(key); removed++; }
            }
        }
        if (structures.map.isEmpty()) {
            if (Nbt.compound(holder.map.get("Structures")) == structures) holder.map.remove("Structures");
            if (Nbt.compound(holder.map.get("structures")) == structures) holder.map.remove("structures");
        }
        return removed;
    }

    static int deleteStructures(Nbt.CompoundTag root, List<String> ids) {
        Nbt.CompoundTag body = body(root);
        int removed = removeStructuresFrom(root, ids);
        if (body != root) removed += removeStructuresFrom(body, ids);
        return removed;
    }

    static boolean preventRetrogen(Nbt.CompoundTag root) {
        Nbt.CompoundTag body = body(root);
        boolean changed = false;
        if (body.map.remove("below_zero_retrogen") != null) changed = true;
        if (root.map.remove("below_zero_retrogen") != null) changed = true;
        String status = Nbt.str(root, "Status");
        if (status == null) status = "";
        String full = status.regionMatches(true, 0, "minecraft:", 0, 10) ? "minecraft:full" : "full";
        if (!status.equals(full)) { setStatus(root, full); changed = true; }
        return changed;
    }

    static boolean forceBlend(Nbt.CompoundTag root) {
        Nbt.ListTag secs = sections(root);
        if (secs == null || secs.items.isEmpty()) return false;
        int min = Integer.MAX_VALUE, max = Integer.MIN_VALUE;
        for (Nbt.Tag item : secs.items) {
            Nbt.CompoundTag sec = Nbt.compound(item);
            Integer y = sec == null ? null : Nbt.tagInt(sec.map.get("Y"));
            if (y == null) continue;
            if (y.intValue() < min) min = y.intValue();
            if (y.intValue() > max) max = y.intValue();
        }
        if (min == Integer.MAX_VALUE) return false;
        Nbt.CompoundTag bd = new Nbt.CompoundTag();
        Nbt.putInt(bd, "min_section", min);
        Nbt.putInt(bd, "max_section", max);
        root.map.put("blending_data", bd);
        clearHeightmaps(root);
        root.map.remove("isLightOn");
        return true;
    }

    /**
     * 在已解析的区块上应用一个字段操作（field 与 C# ChunkTransformAsync 的 14 种完全同名）。
     * 返回变化量：布尔类操作为 1/0；replaceBlocks 为调色板条数；deleteSections 为删掉的 section 数；
     * deleteStructures 为删掉的键数；setBiome 为改动的群系条目数。参数不合法时抛 IllegalArgumentException。
     */
    static int applyTransform(Nbt.CompoundTag root, String field, String value, String fromId, String toId, int yMin, int yMax) {
        String f = field == null ? "" : field.trim().toLowerCase(Locale.ROOT);
        if ("deleteentities".equals(f)) return deleteEntities(root) ? 1 : 0;
        if ("deleteblockentities".equals(f)) return deleteBlockEntities(root) ? 1 : 0;
        if ("replaceblocks".equals(f)) {
            String from = fromId == null ? "" : fromId.trim();
            String to = toId == null ? "" : toId.trim();
            if (from.length() == 0) from = value == null ? "" : value.trim();
            if (to.length() == 0) throw new IllegalArgumentException("请填写要替换成的目标方块，例如 minecraft:stone");
            if (from.length() == 0) throw new IllegalArgumentException("请填写要被替换的方块，例如 minecraft:dirt");
            if (normalizeBlockId(from).equals(normalizeBlockId(to))) throw new IllegalArgumentException("要替换的方块和目标方块相同");
            return replaceBlocks(root, from, to);
        }
        if ("setbiome".equals(f)) {
            String v = value == null ? "" : value.trim();
            if (v.length() == 0) throw new IllegalArgumentException("请填写群系 id，例如 minecraft:plains");
            return setBiome(root, normalizeBlockId(v));
        }
        if ("setstatus".equals(f)) {
            String v = value == null ? "" : value.trim();
            if (v.length() == 0) throw new IllegalArgumentException("请输入状态值，例如 full 或 minecraft:full");
            return setStatus(root, v) ? 1 : 0;
        }
        if ("fixstatus".equals(f)) return fixStatus(root) ? 1 : 0;
        if ("inhabitedtime".equals(f)) return setLongField(root, "InhabitedTime", parseLongValue(value)) ? 1 : 0;
        if ("lastupdate".equals(f)) return setLongField(root, "LastUpdate", parseLongValue(value)) ? 1 : 0;
        if ("dataversion".equals(f)) return setDataVersion(root, parseIntValue(value)) ? 1 : 0;
        if ("deletesections".equals(f)) return deleteSections(root, yMin, yMax);
        if ("deletestructures".equals(f)) {
            List<String> ids = new ArrayList<String>();
            String v = value == null ? "" : value.trim();
            if (v.length() > 0) {
                for (String s : v.split("[,，;；\\s]+")) if (s.trim().length() > 0) ids.add(s.trim());
            }
            return deleteStructures(root, ids);
        }
        if ("preventretrogen".equals(f)) return preventRetrogen(root) ? 1 : 0;
        if ("forceblend".equals(f)) return forceBlend(root) ? 1 : 0;
        if ("fixheightmaps".equals(f)) return clearHeightmaps(root) ? 1 : 0;
        throw new IllegalArgumentException("未知的字段操作：" + field);
    }

    static long parseLongValue(String value) {
        try { return Long.parseLong(value == null ? "" : value.trim()); }
        catch (Exception e) { throw new IllegalArgumentException("请输入整数值（例如 0 或 72000）"); }
    }

    static int parseIntValue(String value) {
        try { return Integer.parseInt(value == null ? "" : value.trim()); }
        catch (Exception e) { throw new IllegalArgumentException("请输入整数数据版本号（例如 3955）"); }
    }

    // ================================================================ Y 段裁剪 / 清空 / 合并（对应 C# ChunkNbt）

    private static void removeYList(Nbt.CompoundTag c, String key, int min, int max) {
        Nbt.ListTag list = Nbt.list(c.map.get(key));
        if (list == null) return;
        for (int i = list.items.size() - 1; i >= 0; i--) {
            Nbt.CompoundTag item = Nbt.compound(list.items.get(i));
            Integer y = item == null ? null : Nbt.tagInt(item.map.get("y"));
            if (y != null && (y.intValue() < min || y.intValue() > max)) list.items.remove(i);
        }
    }

    private static void filterPosList(Nbt.ListTag list, int min, int max) {
        if (list == null) return;
        for (int i = list.items.size() - 1; i >= 0; i--) {
            Integer y = posY(Nbt.compound(list.items.get(i)));
            if (y != null && (y.intValue() < min || y.intValue() > max)) list.items.remove(i);
        }
    }

    private static void removeEntitiesInRange(Nbt.CompoundTag root, Nbt.CompoundTag body, int min, int max) {
        removeYList(root, "block_entities", min, max);
        if (body != root) removeYList(body, "block_entities", min, max);
        filterPosList(Nbt.list(root.map.get("entities")), min, max);
        if (body != root) filterPosList(Nbt.list(body.map.get("entities")), min, max);
    }

    static byte[] slice(byte[] nbt, int yMin, int yMax) {
        Nbt.CompoundTag root = Nbt.read(nbt);
        Nbt.CompoundTag body = body(root);
        int[] al = align(yMin, yMax);
        int first = al[0] / 16, last = al[1] / 16;
        Nbt.ListTag secs = sections(root);
        if (secs != null) {
            for (int i = secs.items.size() - 1; i >= 0; i--) {
                Nbt.CompoundTag sec = Nbt.compound(secs.items.get(i));
                Integer sy = sec == null ? null : Nbt.tagInt(sec.map.get("Y"));
                if (sy != null && sy.intValue() >= first && sy.intValue() <= last) continue;
                secs.items.remove(i);
            }
        }
        removeEntitiesInRange(root, body, al[0], al[1]);
        return Nbt.write(root);
    }

    static byte[] clearSections(byte[] nbt, int yMin, int yMax) {
        Nbt.CompoundTag root = Nbt.read(nbt);
        Nbt.CompoundTag body = body(root);
        int[] al = align(yMin, yMax);
        int first = al[0] / 16, last = al[1] / 16;
        Nbt.ListTag secs = sections(root);
        if (secs != null) {
            for (Nbt.Tag item : secs.items) {
                Nbt.CompoundTag sec = Nbt.compound(item);
                if (sec == null) continue;
                Integer sy = Nbt.tagInt(sec.map.get("Y"));
                if (sy == null || sy.intValue() < first || sy.intValue() > last) continue;
                Nbt.CompoundTag air = new Nbt.CompoundTag();
                Nbt.putString(air, "Name", "minecraft:air");
                Nbt.ListTag palette = new Nbt.ListTag(Nbt.COMPOUND);
                palette.items.add(air);
                Nbt.CompoundTag states = new Nbt.CompoundTag();
                states.map.put("palette", palette);
                sec.map.put("block_states", states);
                sec.map.remove("BlockStates");
                sec.map.remove("Palette");
            }
        }
        removeEntitiesInRange(root, body, al[0], al[1]);
        root.map.remove("Heightmaps");
        body.map.remove("Heightmaps");
        return Nbt.write(root);
    }

    private static void setPosition(Nbt.CompoundTag root, Nbt.CompoundTag body, int chunkX, int chunkZ) {
        Nbt.putInt(root, "xPos", chunkX);
        Nbt.putInt(root, "zPos", chunkZ);
        if (body != root) { Nbt.putInt(body, "xPos", chunkX); Nbt.putInt(body, "zPos", chunkZ); }
    }

    private static int[] chunkPosOf(Nbt.CompoundTag root, Nbt.CompoundTag body) {
        Integer x = Nbt.optIntStrict(root, "xPos"), z = Nbt.optIntStrict(root, "zPos");
        if (x != null && z != null) return new int[] { x.intValue(), z.intValue() };
        x = Nbt.optIntStrict(body, "xPos"); z = Nbt.optIntStrict(body, "zPos");
        if (x != null && z != null) return new int[] { x.intValue(), z.intValue() };
        return new int[] { 0, 0 };
    }

    private static void shiftAbsolute(Nbt.CompoundTag root, Nbt.CompoundTag body, double dx, double dz) {
        if (dx == 0 && dz == 0) return;
        Nbt.CompoundTag[] holders = body == root ? new Nbt.CompoundTag[] { root } : new Nbt.CompoundTag[] { root, body };
        for (Nbt.CompoundTag holder : holders) {
            Nbt.ListTag ents = Nbt.list(holder.map.get("entities"));
            if (ents != null) {
                for (Nbt.Tag item : ents.items) {
                    Nbt.CompoundTag e = Nbt.compound(item);
                    if (e == null) continue;
                    Nbt.ListTag pos = Nbt.list(e.map.get("Pos"));
                    if (pos == null || pos.items.size() < 3) continue;
                    Nbt.Tag px = pos.items.get(0), pz = pos.items.get(2);
                    if (px instanceof Nbt.DoubleTag) ((Nbt.DoubleTag) px).v += dx; else if (px instanceof Nbt.FloatTag) ((Nbt.FloatTag) px).v += (float) dx;
                    if (pz instanceof Nbt.DoubleTag) ((Nbt.DoubleTag) pz).v += dz; else if (pz instanceof Nbt.FloatTag) ((Nbt.FloatTag) pz).v += (float) dz;
                }
            }
            Nbt.ListTag bes = Nbt.list(holder.map.get("block_entities"));
            if (bes != null) {
                for (Nbt.Tag item : bes.items) {
                    Nbt.CompoundTag be = Nbt.compound(item);
                    if (be == null) continue;
                    Integer bx = Nbt.optIntStrict(be, "x"), bz = Nbt.optIntStrict(be, "z");
                    if (bx != null) Nbt.putInt(be, "x", bx.intValue() + (int) Math.round(dx));
                    if (bz != null) Nbt.putInt(be, "z", bz.intValue() + (int) Math.round(dz));
                }
            }
        }
    }

    private static void appendYList(Nbt.CompoundTag root, Nbt.CompoundTag body, Nbt.CompoundTag source, Nbt.CompoundTag sourceBody, String key, int min, int max) {
        Nbt.ListTag sourceList = Nbt.list(source.map.get(key));
        if (sourceList == null && source != sourceBody) sourceList = Nbt.list(sourceBody.map.get(key));
        if (sourceList == null) return;
        Nbt.ListTag target = Nbt.list(root.map.get(key));
        if (target == null) target = Nbt.list(body.map.get(key));
        if (target == null) {
            target = new Nbt.ListTag(Nbt.COMPOUND);
            body.map.put(key, target);
        }
        for (Nbt.Tag item : sourceList.items) {
            Nbt.CompoundTag c = Nbt.compound(item);
            if (c == null) continue;
            Integer y = Nbt.tagInt(c.map.get("y"));
            if (y != null && (y.intValue() < min || y.intValue() > max)) continue;
            target.items.add(c.copy());
        }
    }

    private static void appendPosList(Nbt.CompoundTag root, Nbt.CompoundTag body, Nbt.CompoundTag source, Nbt.CompoundTag sourceBody, int min, int max) {
        String key = "entities";
        Nbt.ListTag sourceList = Nbt.list(source.map.get(key));
        if (sourceList == null && source != sourceBody) sourceList = Nbt.list(sourceBody.map.get(key));
        if (sourceList == null) return;
        Nbt.ListTag target = Nbt.list(root.map.get(key));
        if (target == null) target = Nbt.list(body.map.get(key));
        if (target == null) {
            target = new Nbt.ListTag(Nbt.COMPOUND);
            body.map.put(key, target);
        }
        for (Nbt.Tag item : sourceList.items) {
            Nbt.CompoundTag c = Nbt.compound(item);
            if (c == null) continue;
            Integer y = posY(c);
            if (y != null && (y.intValue() < min || y.intValue() > max)) continue;
            target.items.add(c.copy());
        }
    }

    /** 局部粘贴：把源区块 Y 段内的 section / 实体合并进目标区块，并把坐标平移到目标位置。 */
    static byte[] merge(byte[] destinationNbt, byte[] sourceNbt, int yMin, int yMax, int chunkX, int chunkZ) {
        int[] al = align(yMin, yMax);
        int min = al[0], max = al[1];
        int first = min / 16, last = max / 16;
        Nbt.CompoundTag source = Nbt.read(sourceNbt);
        Nbt.CompoundTag sourceBody = body(source);
        int[] srcPos = chunkPosOf(source, sourceBody);
        double dx = (chunkX - srcPos[0]) * 16.0, dz = (chunkZ - srcPos[1]) * 16.0;
        if (dx != 0 || dz != 0) shiftAbsolute(source, sourceBody, dx, dz);

        Nbt.CompoundTag root;
        if (destinationNbt == null) root = (Nbt.CompoundTag) source.copy();
        else root = Nbt.read(destinationNbt);
        Nbt.CompoundTag body = body(root);

        if (destinationNbt != null) {
            Nbt.ListTag destSections = sections(root);
            if (destSections == null) {
                destSections = new Nbt.ListTag(Nbt.COMPOUND);
                Nbt.CompoundTag lvl = Nbt.compound(root.map.get("Level"));
                body.map.put(lvl != null ? "Sections" : "sections", destSections);
            }
            for (int i = destSections.items.size() - 1; i >= 0; i--) {
                Nbt.CompoundTag sec = Nbt.compound(destSections.items.get(i));
                Integer sy = sec == null ? null : Nbt.tagInt(sec.map.get("Y"));
                if (sy != null && sy.intValue() >= first && sy.intValue() <= last) destSections.items.remove(i);
            }
            Nbt.ListTag sourceSections = sections(source);
            if (sourceSections != null) {
                for (Nbt.Tag item : sourceSections.items) {
                    Nbt.CompoundTag sec = Nbt.compound(item);
                    if (sec == null) continue;
                    Integer sy = Nbt.tagInt(sec.map.get("Y"));
                    if (sy == null || sy.intValue() < first || sy.intValue() > last) continue;
                    destSections.items.add(sec.copy());
                }
            }
            removeEntitiesInRange(root, body, min, max);
            appendYList(root, body, source, sourceBody, "block_entities", min, max);
            appendPosList(root, body, source, sourceBody, min, max);
        }
        if (!coversFullHeight(min, max)) {
            root.map.remove("Heightmaps");
            body.map.remove("Heightmaps");
        }
        setPosition(root, body, chunkX, chunkZ);
        return Nbt.write(root);
    }

    /** 整列粘贴：直接以源区块为骨架，只平移实体坐标并改写区块位置。 */
    static byte[] withPosition(byte[] nbt, int chunkX, int chunkZ) {
        Nbt.CompoundTag root = Nbt.read(nbt);
        Nbt.CompoundTag body = body(root);
        int[] old = chunkPosOf(root, body);
        shiftAbsolute(root, body, (chunkX - old[0]) * 16.0, (chunkZ - old[1]) * 16.0);
        setPosition(root, body, chunkX, chunkZ);
        return Nbt.write(root);
    }

    // ================================================================ 剪贴板旋转 / 镜像（对应 C# ChunkNbt.Transform.cs）

    static String transformLabel(String mode) {
        String m = mode == null ? "" : mode.trim().toLowerCase(Locale.ROOT);
        if ("rot90".equals(m)) return "顺时针旋转 90°";
        if ("rot180".equals(m)) return "旋转 180°";
        if ("rot270".equals(m)) return "顺时针旋转 270°";
        if ("mirrorx".equals(m)) return "水平镜像（左右翻转）";
        if ("mirrorz".equals(m)) return "垂直镜像（上下翻转）";
        return "原样";
    }

    private static int modeId(String mode) {
        String m = mode == null ? "" : mode.trim().toLowerCase(Locale.ROOT);
        if ("rot90".equals(m)) return 1;
        if ("rot180".equals(m)) return 2;
        if ("rot270".equals(m)) return 3;
        if ("mirrorx".equals(m)) return 4;
        if ("mirrorz".equals(m)) return 5;
        return 0;
    }

    private static int[] mapCell(int mode, int x, int z) {
        switch (mode) {
            case 1: return new int[] { 15 - z, x };
            case 2: return new int[] { 15 - x, 15 - z };
            case 3: return new int[] { z, 15 - x };
            case 4: return new int[] { 15 - x, z };
            case 5: return new int[] { x, 15 - z };
            default: return new int[] { x, z };
        }
    }

    private static double[] mapPoint(int mode, double x, double z) {
        switch (mode) {
            case 1: return new double[] { 16 - z, x };
            case 2: return new double[] { 16 - x, 16 - z };
            case 3: return new double[] { z, 16 - x };
            case 4: return new double[] { 16 - x, z };
            case 5: return new double[] { x, 16 - z };
            default: return new double[] { x, z };
        }
    }

    private static int readPacked(long[] data, int bits, int index) {
        int perLong = 64 / bits;
        int longIndex = index / perLong;
        if (longIndex < 0 || longIndex >= data.length) return 0;
        int offset = (index % perLong) * bits;
        long mask = (1L << bits) - 1L;
        return (int) ((data[longIndex] >>> offset) & mask);
    }

    private static void writePacked(long[] data, int bits, int index, int value) {
        int perLong = 64 / bits;
        int longIndex = index / perLong;
        if (longIndex < 0 || longIndex >= data.length) return;
        int offset = (index % perLong) * bits;
        long mask = (1L << bits) - 1L;
        long cur = data[longIndex];
        cur = (cur & ~(mask << offset)) | ((((long) value) & mask) << offset);
        data[longIndex] = cur;
    }

    private static double tagD(Nbt.Tag t) {
        if (t instanceof Nbt.DoubleTag) return ((Nbt.DoubleTag) t).v;
        if (t instanceof Nbt.FloatTag) return ((Nbt.FloatTag) t).v;
        if (t instanceof Nbt.IntTag) return ((Nbt.IntTag) t).v;
        if (t instanceof Nbt.LongTag) return ((Nbt.LongTag) t).v;
        return 0;
    }

    private static void setD(Nbt.Tag t, double v) {
        if (t instanceof Nbt.DoubleTag) ((Nbt.DoubleTag) t).v = v;
        else if (t instanceof Nbt.FloatTag) ((Nbt.FloatTag) t).v = (float) v;
    }

    /** 把一个区块 NBT 旋转 / 镜像，并把区块坐标归到 (newChunkX,newChunkZ)（剪贴板相对坐标）。 */
    static byte[] applyClipboardTransform(byte[] nbt, String mode, int newChunkX, int newChunkZ) {
        int m = modeId(mode);
        Nbt.CompoundTag root = Nbt.read(nbt);
        Nbt.CompoundTag body = body(root);
        if (m == 0) {
            setPosition(root, body, newChunkX, newChunkZ);
            return Nbt.write(root);
        }
        int[] oldPos = chunkPosOf(root, body);
        int oldX = oldPos[0], oldZ = oldPos[1];
        Nbt.ListTag secs = sections(root);
        if (secs != null) {
            for (Nbt.Tag item : secs.items) {
                Nbt.CompoundTag sec = Nbt.compound(item);
                if (sec == null) continue;
                Nbt.CompoundTag states = Nbt.compound(sec.map.get("block_states"));
                Nbt.ListTag pl = states != null ? Nbt.list(states.map.get("palette")) : null;
                if (pl == null) pl = Nbt.list(sec.map.get("Palette"));
                if (pl == null || pl.items.isEmpty()) continue;
                if (states == null) throw new IllegalArgumentException("旧版区块格式（1.16 以前，Palette/BlockStates）不支持旋转 / 镜像，请改回原样粘贴");
                Nbt.LongArrayTag dataTag = Nbt.longArray(states.map.get("data"));
                if (dataTag != null && pl.items.size() > 1) {
                    int bits = Math.max(4, Nbt.bitsNeeded(pl.items.size()));
                    long[] arr = dataTag.v;
                    int[] oldVals = new int[4096];
                    for (int i = 0; i < 4096; i++) oldVals[i] = readPacked(arr, bits, i);
                    long[] newArr = new long[arr.length];
                    for (int y = 0; y < 16; y++) {
                        for (int z = 0; z < 16; z++) {
                            for (int x = 0; x < 16; x++) {
                                int[] nc = mapCell(m, x, z);
                                int oldIdx = y * 256 + z * 16 + x;
                                int newIdx = y * 256 + nc[1] * 16 + nc[0];
                                writePacked(newArr, bits, newIdx, oldVals[oldIdx]);
                            }
                        }
                    }
                    states.map.put("data", new Nbt.LongArrayTag(newArr));
                }
                sec.map.remove("BlockLight");
                sec.map.remove("SkyLight");
            }
        }
        if (body != root) body.map.remove("Heightmaps");
        root.map.remove("Heightmaps");
        root.map.remove("isLightOn");

        Nbt.CompoundTag[] holders = body == root ? new Nbt.CompoundTag[] { root } : new Nbt.CompoundTag[] { root, body };
        for (Nbt.CompoundTag holder : holders) {
            Nbt.ListTag ents = Nbt.list(holder.map.get("entities"));
            if (ents != null) {
                for (Nbt.Tag item : ents.items) {
                    Nbt.CompoundTag e = Nbt.compound(item);
                    if (e == null) continue;
                    Nbt.ListTag pos = Nbt.list(e.map.get("Pos"));
                    if (pos == null || pos.items.size() < 3) continue;
                    double lx = tagD(pos.items.get(0)) - oldX * 16.0;
                    double lz = tagD(pos.items.get(2)) - oldZ * 16.0;
                    double[] np = mapPoint(m, lx, lz);
                    setD(pos.items.get(0), newChunkX * 16.0 + np[0]);
                    setD(pos.items.get(2), newChunkZ * 16.0 + np[1]);
                }
            }
            Nbt.ListTag bes = Nbt.list(holder.map.get("block_entities"));
            if (bes != null) {
                for (Nbt.Tag item : bes.items) {
                    Nbt.CompoundTag be = Nbt.compound(item);
                    if (be == null) continue;
                    Integer bx = Nbt.optIntStrict(be, "x"), bz = Nbt.optIntStrict(be, "z");
                    int lx = bx != null ? bx.intValue() - oldX * 16 : 0;
                    int lz = bz != null ? bz.intValue() - oldZ * 16 : 0;
                    int[] np = mapCell(m, lx, lz);
                    Nbt.Tag tx = be.map.get("x"), tz = be.map.get("z");
                    if (tx instanceof Nbt.IntTag || tx instanceof Nbt.LongTag || tx instanceof Nbt.ShortTag) Nbt.putInt(be, "x", newChunkX * 16 + np[0]);
                    if (tz instanceof Nbt.IntTag || tz instanceof Nbt.LongTag || tz instanceof Nbt.ShortTag) Nbt.putInt(be, "z", newChunkZ * 16 + np[1]);
                }
            }
        }
        setPosition(root, body, newChunkX, newChunkZ);
        return Nbt.write(root);
    }

    /** 变换整个剪贴板的区块载荷与相对坐标（模式 none 时原样返回）。 */
    static TreeMap<Long, byte[]> transformClipboardChunks(TreeMap<Long, byte[]> chunks, String mode, int W, int H, int[] outSize) {
        int m = modeId(mode);
        TreeMap<Long, byte[]> map = new TreeMap<Long, byte[]>();
        if (m == 0) { outSize[0] = W; outSize[1] = H; map.putAll(chunks); return map; }
        int nw = (m == 1 || m == 3) ? H : W;
        int nh = (m == 1 || m == 3) ? W : H;
        for (Map.Entry<Long, byte[]> e : chunks.entrySet()) {
            long key = e.getKey().longValue();
            int dx = (int) (key >> 32), dz = (int) key;
            int ndx, ndz;
            switch (m) {
                case 1: ndx = H - 1 - dz; ndz = dx; break;
                case 2: ndx = W - 1 - dx; ndz = H - 1 - dz; break;
                case 3: ndx = dz; ndz = W - 1 - dx; break;
                case 4: ndx = W - 1 - dx; ndz = dz; break;
                case 5: ndx = dx; ndz = H - 1 - dz; break;
                default: ndx = dx; ndz = dz; break;
            }
            map.put(pack(ndx, ndz), applyClipboardTransform(e.getValue(), mode, ndx, ndz));
        }
        outSize[0] = nw;
        outSize[1] = nh;
        return map;
    }

    static long pack(int x, int z) {
        return (((long) x) << 32) | (z & 0xFFFFFFFFL);
    }
}
