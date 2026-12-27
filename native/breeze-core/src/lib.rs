//! Breeze Launcher 原生核心（Rust）。
//!
//! 目前提供「Anvil 区域读取 + 真实存档方块级选区分析」：
//!   - 读取 region/*.mca 的位置表与区块数据（gzip / zlib / 未压缩）；
//!   - 解析区块 NBT：按 section 的 block_states 调色板与压缩位数据统计矿石方块；
//!   - 统计容器（箱子 / 桶 / 漏斗 / 熔炉 / 潜影盒 / 试炼刷怪笼 / 宝库…）的坐标、LootTable 与物品；
//!   - 统计实体 / 方块实体数量。
//! 全程只读，不写盘。
//!
//! 另含「投影 / 原理图解析」（projection 模块：Litematica / Sponge v1–v3 / 结构方块 / MCEdit），
//! 输出与 C# ProjectionLoader 同形的 JSON（尺寸、调色板、材料统计、gzip 压缩的方块索引）。
//!
//! C ABI（C# 通过 P/Invoke 调用，见 src/Quartzcraft/WebShell/BreezeCore.cs）：
//!   breeze_area_analyze(region_dir, chunks, count, out_len) -> JSON（调用方用 breeze_free_string 释放）
//!   breeze_projection_load(path) -> JSON（调用方用 breeze_free_string 释放）
//!   breeze_free_string(ptr)
//!   breeze_version() -> 静态字符串

mod args;
pub mod mods;
mod ping;
mod projection;
pub mod world;
pub use args::expand_arguments_json;
pub use mods::scan_mods_json;
pub use ping::ping_address_json;
pub use projection::projection_load_json;
pub use world::{read_servers_json, scan_worlds_json};

use std::collections::HashMap;
use std::ffi::{c_char, CStr, CString};
use std::io::Read;
use std::panic::{catch_unwind, AssertUnwindSafe};
use std::time::Instant;

use serde_json::{json, Value};

const MAX_CHUNKS: usize = 4096;
const MAX_CONTAINERS_OUT: usize = 120;
const MAX_NBT_DEPTH: u32 = 512;

// ---------------------------------------------------------------------------
// NBT
// ---------------------------------------------------------------------------

#[derive(Debug, Clone)]
pub(crate) enum Tag {
    Byte(i8),
    Short(i16),
    Int(i32),
    Long(i64),
    Float(f32),
    Double(f64),
    ByteArray(Vec<i8>),
    Str(String),
    List(Vec<Tag>),
    Compound(Vec<(String, Tag)>),
    IntArray(Vec<i32>),
    LongArray(Vec<i64>),
}

impl Tag {
    pub(crate) fn get(&self, key: &str) -> Option<&Tag> {
        match self {
            Tag::Compound(items) => items.iter().find(|(k, _)| k == key).map(|(_, v)| v),
            _ => None,
        }
    }
    pub(crate) fn as_str(&self) -> Option<&str> {
        match self {
            Tag::Str(s) => Some(s),
            _ => None,
        }
    }
    pub(crate) fn as_i64(&self) -> Option<i64> {
        match self {
            Tag::Byte(v) => Some(*v as i64),
            Tag::Short(v) => Some(*v as i64),
            Tag::Int(v) => Some(*v as i64),
            Tag::Long(v) => Some(*v),
            _ => None,
        }
    }
    pub(crate) fn as_list(&self) -> Option<&Vec<Tag>> {
        match self {
            Tag::List(v) => Some(v),
            _ => None,
        }
    }
    fn as_long_array(&self) -> Option<&Vec<i64>> {
        match self {
            Tag::LongArray(v) => Some(v),
            _ => None,
        }
    }
}

struct Reader<'a> {
    b: &'a [u8],
    p: usize,
}

impl<'a> Reader<'a> {
    fn u8(&mut self) -> Option<u8> {
        let v = *self.b.get(self.p)?;
        self.p += 1;
        Some(v)
    }
    fn take(&mut self, n: usize) -> Option<&'a [u8]> {
        let end = self.p.checked_add(n)?;
        if end > self.b.len() {
            return None;
        }
        let s = &self.b[self.p..end];
        self.p = end;
        Some(s)
    }
    fn i16(&mut self) -> Option<i16> {
        let s = self.take(2)?;
        Some(i16::from_be_bytes([s[0], s[1]]))
    }
    fn i32(&mut self) -> Option<i32> {
        let s = self.take(4)?;
        Some(i32::from_be_bytes([s[0], s[1], s[2], s[3]]))
    }
    fn i64(&mut self) -> Option<i64> {
        let s = self.take(8)?;
        Some(i64::from_be_bytes([s[0], s[1], s[2], s[3], s[4], s[5], s[6], s[7]]))
    }
    fn string(&mut self) -> Option<String> {
        let n = self.i16()? as u16 as usize;
        let s = self.take(n)?;
        Some(String::from_utf8_lossy(s).into_owned())
    }
    fn payload(&mut self, ty: u8, depth: u32) -> Option<Tag> {
        if depth > MAX_NBT_DEPTH {
            return None;
        }
        Some(match ty {
            1 => Tag::Byte(self.u8()? as i8),
            2 => Tag::Short(self.i16()?),
            3 => Tag::Int(self.i32()?),
            4 => Tag::Long(self.i64()?),
            5 => Tag::Float(f32::from_bits(self.i32()? as u32)),
            6 => Tag::Double(f64::from_bits(self.i64()? as u64)),
            7 => {
                let n = self.i32()?;
                if n < 0 {
                    return None;
                }
                let s = self.take(n as usize)?;
                Tag::ByteArray(s.iter().map(|&x| x as i8).collect())
            }
            8 => Tag::Str(self.string()?),
            9 => {
                let et = self.u8()?;
                let n = self.i32()?;
                if n < 0 {
                    return None;
                }
                let mut v = Vec::with_capacity((n as usize).min(4096));
                for _ in 0..n {
                    v.push(self.payload(et, depth + 1)?);
                }
                Tag::List(v)
            }
            10 => {
                let mut v = Vec::new();
                loop {
                    let t = self.u8()?;
                    if t == 0 {
                        break;
                    }
                    let name = self.string()?;
                    v.push((name, self.payload(t, depth + 1)?));
                }
                Tag::Compound(v)
            }
            11 => {
                let n = self.i32()?;
                if n < 0 || n as usize > self.b.len() / 4 {
                    return None;
                }
                let mut v = Vec::with_capacity(n as usize);
                for _ in 0..n {
                    v.push(self.i32()?);
                }
                Tag::IntArray(v)
            }
            12 => {
                let n = self.i32()?;
                if n < 0 || n as usize > self.b.len() / 8 {
                    return None;
                }
                let mut v = Vec::with_capacity(n as usize);
                for _ in 0..n {
                    v.push(self.i64()?);
                }
                Tag::LongArray(v)
            }
            _ => return None,
        })
    }
}

/// 解析一个以 TAG_Compound 开头的 NBT 根（region 区块就是这种）。
pub(crate) fn parse_root(bytes: &[u8]) -> Option<Tag> {
    let mut r = Reader { b: bytes, p: 0 };
    let ty = r.u8()?;
    if ty != 10 {
        return None;
    }
    let _name = r.string()?;
    r.payload(10, 0)
}

// ---------------------------------------------------------------------------
// region 读取
// ---------------------------------------------------------------------------

pub(crate) fn decompress(comp: u8, data: &[u8]) -> Option<Vec<u8>> {
    let mut out = Vec::new();
    match comp {
        1 => {
            flate2::read::GzDecoder::new(data).read_to_end(&mut out).ok()?;
        }
        2 => {
            flate2::read::ZlibDecoder::new(data).read_to_end(&mut out).ok()?;
        }
        3 => return Some(data.to_vec()),
        _ => return None,
    }
    Some(out)
}

type RegionCache = HashMap<(i32, i32), Option<Vec<u8>>>;

fn read_chunk_nbt(region_dir: &str, cx: i32, cz: i32, cache: &mut RegionCache) -> Option<Vec<u8>> {
    let rx = cx >> 5;
    let rz = cz >> 5;
    let file = cache
        .entry((rx, rz))
        .or_insert_with(|| std::fs::read(format!("{}/r.{}.{}.mca", region_dir.trim_end_matches(['/', '\\']), rx, rz)).ok());
    let data = file.as_ref()?;
    if data.len() < 8192 {
        return None;
    }
    let lx = (cx & 31) as usize;
    let lz = (cz & 31) as usize;
    let idx = (lx + lz * 32) * 4;
    let loc = u32::from_be_bytes([data[idx], data[idx + 1], data[idx + 2], data[idx + 3]]);
    let offset = ((loc >> 8) as usize).checked_mul(4096)?;
    let sectors = (loc & 0xFF) as usize;
    if offset == 0 || sectors == 0 || offset + 5 > data.len() {
        return None;
    }
    let len = u32::from_be_bytes([data[offset], data[offset + 1], data[offset + 2], data[offset + 3]]) as usize;
    let comp = data[offset + 4];
    if len < 1 || offset + 5 + (len - 1) > data.len() {
        return None;
    }
    decompress(comp, &data[offset + 5..offset + 5 + len - 1])
}

// ---------------------------------------------------------------------------
// 分析
// ---------------------------------------------------------------------------

fn short_id(raw: &str) -> &str {
    let s = raw.split('[').next().unwrap_or(raw);
    if s.len() >= 10 && s.as_bytes()[..10].eq_ignore_ascii_case(b"minecraft:") {
        &s[10..]
    } else {
        s
    }
}

fn is_ore_name(id: &str) -> bool {
    id.ends_with("_ore")
        || matches!(
            id,
            "ancient_debris" | "budding_amethyst" | "raw_iron_block" | "raw_gold_block" | "raw_copper_block"
        )
}

fn is_container_name(id: &str) -> bool {
    const NEEDLES: [&str; 16] = [
        "chest",
        "barrel",
        "hopper",
        "dispenser",
        "dropper",
        "furnace",
        "smoker",
        "brewing_stand",
        "shulker_box",
        "vault",
        "trial_spawner",
        "chiseled_bookshelf",
        "decorated_pot",
        "crafter",
        "jug",
        "shelf",
    ];
    NEEDLES.iter().any(|n| id.contains(n))
}

fn bits_for_count(count: usize) -> u32 {
    let mut bits = 0u32;
    while (1usize << bits) < count {
        bits += 1;
    }
    bits
}

struct ContainerOut {
    chunk_x: i32,
    chunk_z: i32,
    x: i32,
    y: i32,
    z: i32,
    id: String,
    loot: String,
    items: Vec<(String, i64)>,
}

/// 对给定区块列表做真实存档方块级分析，返回与 C# 桥接层同形的 JSON 字符串。
pub fn area_analyze_json(region_dir: &str, chunks: &[(i32, i32)]) -> String {
    let started = Instant::now();
    let mut cache: RegionCache = HashMap::new();
    let mut ore_counts: HashMap<String, i64> = HashMap::new();
    let mut containers: Vec<ContainerOut> = Vec::new();
    let mut container_total: usize = 0;
    let mut entity_total: i64 = 0;
    let mut block_entity_total: i64 = 0;
    let mut scanned: usize = 0;
    let mut missing: usize = 0;

    for &(cx, cz) in chunks {
        let raw = match read_chunk_nbt(region_dir, cx, cz, &mut cache) {
            Some(r) if !r.is_empty() => r,
            _ => {
                missing += 1;
                continue;
            }
        };
        let root = match parse_root(&raw) {
            Some(r) => r,
            None => {
                missing += 1;
                continue;
            }
        };
        scanned += 1;

        // Body = root["Level"] ?? root
        let body = root.get("Level").unwrap_or(&root);

        // ----- 方块：按 section 调色板统计矿石数量 -----
        let sections = root.get("sections").and_then(|t| t.as_list()).or_else(|| body.get("Sections").and_then(|t| t.as_list()));
        if let Some(sections) = sections {
            for sec in sections {
                let states = sec.get("block_states");
                let pal_list = states
                    .and_then(|s| s.get("palette"))
                    .and_then(|t| t.as_list())
                    .or_else(|| sec.get("Palette").and_then(|t| t.as_list()));
                let Some(pal_list) = pal_list else { continue };
                if pal_list.is_empty() {
                    continue;
                }
                let names: Vec<&str> = pal_list
                    .iter()
                    .map(|pc| match pc.get("Name").and_then(|t| t.as_str()) {
                        Some(nm) => short_id(nm),
                        None => "air",
                    })
                    .collect();
                let data: Option<&Vec<i64>> = states
                    .and_then(|s| s.get("data"))
                    .and_then(|t| t.as_long_array())
                    .or_else(|| sec.get("BlockStates").and_then(|t| t.as_long_array()));
                let mut counts = vec![0i64; names.len()];
                match data {
                    None => counts[0] = 4096,
                    Some(d) if names.len() == 1 => {
                        let _ = d;
                        counts[0] = 4096;
                    }
                    Some(d) => {
                        let bits = bits_for_count(names.len()).max(4);
                        let per_long = 64 / bits;
                        let mask: u64 = (1u64 << bits) - 1;
                        for idx in 0..4096usize {
                            let li = idx / per_long as usize;
                            if li >= d.len() {
                                break;
                            }
                            let off = (idx % per_long as usize) as u32 * bits;
                            let v = ((d[li] as u64) >> off) & mask;
                            let v = v as usize;
                            if v < counts.len() {
                                counts[v] += 1;
                            }
                        }
                    }
                }
                for (i, name) in names.iter().enumerate() {
                    if counts[i] == 0 || !is_ore_name(name) {
                        continue;
                    }
                    *ore_counts.entry((*name).to_string()).or_insert(0) += counts[i];
                }
            }
        }

        // ----- 实体 / 方块实体 -----
        let entities = root
            .get("entities")
            .and_then(|t| t.as_list())
            .or_else(|| body.get("entities").and_then(|t| t.as_list()))
            .or_else(|| body.get("Entities").and_then(|t| t.as_list()));
        entity_total += entities.map(|l| l.len() as i64).unwrap_or(0);

        let bes = root
            .get("block_entities")
            .and_then(|t| t.as_list())
            .or_else(|| body.get("block_entities").and_then(|t| t.as_list()))
            .or_else(|| body.get("TileEntities").and_then(|t| t.as_list()));
        block_entity_total += bes.map(|l| l.len() as i64).unwrap_or(0);
        if let Some(bes) = bes {
            for be in bes {
                let id = be.get("id").and_then(|t| t.as_str()).map(|s| short_id(s).to_string()).unwrap_or_else(|| "block_entity".to_string());
                let loot = be
                    .get("LootTable")
                    .and_then(|t| t.as_str())
                    .filter(|s| !s.trim().is_empty())
                    .map(|s| short_id(s).to_string());
                let mut items: Vec<(String, i64)> = Vec::new();
                let mut is_container = loot.is_some();
                if let Some(list) = be.get("Items").and_then(|t| t.as_list()) {
                    is_container = true;
                    for it in list {
                        let iid = it
                            .get("id")
                            .and_then(|t| t.as_str())
                            .or_else(|| it.get("Name").and_then(|t| t.as_str()))
                            .map(|s| short_id(s).to_string())
                            .unwrap_or_default();
                        if iid.is_empty() {
                            continue;
                        }
                        let cnt = it
                            .get("count")
                            .and_then(|t| t.as_i64())
                            .or_else(|| it.get("Count").and_then(|t| t.as_i64()))
                            .unwrap_or(1);
                        items.push((iid, cnt));
                    }
                }
                if is_container_name(&id) {
                    is_container = true;
                }
                if !is_container {
                    continue;
                }
                container_total += 1;
                if containers.len() < MAX_CONTAINERS_OUT {
                    let gi = |k: &str| be.get(k).and_then(|t| t.as_i64()).unwrap_or(0) as i32;
                    containers.push(ContainerOut {
                        chunk_x: cx,
                        chunk_z: cz,
                        x: gi("x"),
                        y: gi("y"),
                        z: gi("z"),
                        id,
                        loot: loot.unwrap_or_default(),
                        items,
                    });
                }
            }
        }
    }

    let mut ores_vec: Vec<(String, i64)> = ore_counts.into_iter().collect();
    ores_vec.sort_by(|a, b| b.1.cmp(&a.1).then_with(|| a.0.cmp(&b.0)));
    let ores_total: i64 = ores_vec.iter().map(|(_, c)| *c).sum();
    let ores: Vec<Value> = ores_vec.iter().map(|(id, c)| json!({ "id": id, "count": c })).collect();

    let containers_len = containers.len();
    let containers_json: Vec<Value> = containers
        .into_iter()
        .map(|c| {
            let items: Vec<Value> = c.items.iter().map(|(id, cnt)| json!({ "id": id, "count": cnt })).collect();
            json!({
                "chunkX": c.chunk_x,
                "chunkZ": c.chunk_z,
                "x": c.x,
                "y": c.y,
                "z": c.z,
                "id": c.id,
                "lootTable": c.loot,
                "items": items,
            })
        })
        .collect();

    json!({
        "ok": true,
        "scanned": scanned,
        "missing": missing,
        "chunksRequested": chunks.len(),
        "ores": ores,
        "oresTotal": ores_total,
        "containers": containers_json,
        "containerCount": container_total,
        "containersTruncated": container_total > containers_len,
        "entityCount": entity_total,
        "blockEntityCount": block_entity_total,
        "engine": "rust",
        "elapsedMs": started.elapsed().as_millis() as u64,
    })
    .to_string()
}

// ---------------------------------------------------------------------------
// C ABI
// ---------------------------------------------------------------------------

/// 对 chunks（i32 对：x0,z0,x1,z1,…，共 count 对）做选区分析，返回 UTF-8 JSON 字符串（需 breeze_free_string 释放）。
/// 失败（空指针 / 非法参数 / 内部 panic）返回 null。
#[no_mangle]
pub extern "C" fn breeze_area_analyze(
    region_dir: *const c_char,
    chunks: *const i32,
    count: usize,
    out_len: *mut usize,
) -> *mut c_char {
    let r = catch_unwind(AssertUnwindSafe(|| -> Option<(*mut c_char, usize)> {
        if region_dir.is_null() || chunks.is_null() || out_len.is_null() || count == 0 || count > MAX_CHUNKS {
            return None;
        }
        let dir = unsafe { CStr::from_ptr(region_dir) }.to_str().ok()?.to_owned();
        let coords = unsafe { std::slice::from_raw_parts(chunks, count * 2) };
        let pairs: Vec<(i32, i32)> = coords.chunks_exact(2).map(|p| (p[0], p[1])).collect();
        let json = area_analyze_json(&dir, &pairs);
        let len = json.len();
        let c = CString::new(json).ok()?;
        Some((c.into_raw(), len))
    }));
    match r {
        Ok(Some((ptr, len))) => {
            unsafe { *out_len = len };
            ptr
        }
        _ => std::ptr::null_mut(),
    }
}

/// 解析一份投影文件（.litematic / .schem / .nbt / .schematic），返回 UTF-8 JSON 字符串（需 breeze_free_string 释放）。
/// 空指针 / 非法 UTF-8 / 内部 panic 返回 null；文件本身的错误以 { ok:false, error } 形式正常返回。
#[no_mangle]
pub extern "C" fn breeze_projection_load(path: *const c_char) -> *mut c_char {
    let r = catch_unwind(AssertUnwindSafe(|| -> Option<*mut c_char> {
        if path.is_null() {
            return None;
        }
        let p = unsafe { CStr::from_ptr(path) }.to_str().ok()?.to_owned();
        let json = projection_load_json(&p);
        CString::new(json).ok().map(|c| c.into_raw())
    }));
    r.ok().flatten().unwrap_or(std::ptr::null_mut())
}

#[no_mangle]
pub extern "C" fn breeze_free_string(p: *mut c_char) {
    if !p.is_null() {
        unsafe {
            drop(CString::from_raw(p));
        }
    }
}

/// 探测 Minecraft 服务器（SRV 查询 + SLP 握手），返回 UTF-8 JSON 字符串（需 breeze_free_string 释放）。
#[no_mangle]
pub extern "C" fn breeze_server_ping(address: *const c_char) -> *mut c_char {
    let r = catch_unwind(AssertUnwindSafe(|| -> Option<*mut c_char> {
        if address.is_null() {
            return None;
        }
        let a = unsafe { CStr::from_ptr(address) }.to_str().ok()?.to_owned();
        CString::new(ping_address_json(&a)).ok().map(|c| c.into_raw())
    }));
    r.ok().flatten().unwrap_or(std::ptr::null_mut())
}

/// 展开启动参数（规则求值 + 占位符替换）：args_json / tokens_json 为 JSON 字符串，platform / arch 为平台名与架构。
/// 返回 UTF-8 JSON 字符串数组（需用 breeze_free_string 释放）；参数非法 / 内部 panic 返回 null。
#[no_mangle]
pub extern "C" fn breeze_expand_arguments(
    args_json: *const c_char,
    tokens_json: *const c_char,
    platform: *const c_char,
    arch: *const c_char,
) -> *mut c_char {
    let r = catch_unwind(AssertUnwindSafe(|| -> Option<*mut c_char> {
        if args_json.is_null() || tokens_json.is_null() || platform.is_null() || arch.is_null() {
            return None;
        }
        let a = unsafe { CStr::from_ptr(args_json) }.to_str().ok()?;
        let t = unsafe { CStr::from_ptr(tokens_json) }.to_str().ok()?;
        let p = unsafe { CStr::from_ptr(platform) }.to_str().ok()?;
        let ar = unsafe { CStr::from_ptr(arch) }.to_str().ok()?;
        CString::new(expand_arguments_json(a, t, p, ar)?).ok().map(|c| c.into_raw())
    }));
    r.ok().flatten().unwrap_or(std::ptr::null_mut())
}

/// 扫描一个 saves 目录下的全部存档（读 level.dat NBT）：返回 {"ok":true,"worlds":[…]} JSON（需 breeze_free_string 释放）。
#[no_mangle]
pub extern "C" fn breeze_scan_worlds(saves_dir: *const c_char) -> *mut c_char {
    let r = catch_unwind(AssertUnwindSafe(|| -> Option<*mut c_char> {
        if saves_dir.is_null() {
            return None;
        }
        let dir = unsafe { CStr::from_ptr(saves_dir) }.to_str().ok()?.to_owned();
        CString::new(scan_worlds_json(&dir)).ok().map(|c| c.into_raw())
    }));
    r.ok().flatten().unwrap_or(std::ptr::null_mut())
}

/// 读取 servers.dat（NBT）：返回 {"ok":true,"servers":[…]}，需 breeze_free_string 释放。
#[no_mangle]
pub extern "C" fn breeze_read_servers(path: *const c_char) -> *mut c_char {
    let r = catch_unwind(AssertUnwindSafe(|| -> Option<*mut c_char> {
        if path.is_null() {
            return None;
        }
        let p = unsafe { CStr::from_ptr(path) }.to_str().ok()?.to_owned();
        CString::new(read_servers_json(&p)).ok().map(|c| c.into_raw())
    }));
    r.ok().flatten().unwrap_or(std::ptr::null_mut())
}

/// 扫描 mods 目录下所有 .jar / .jar.disabled 的元数据（Fabric / Quilt / Forge / NeoForge / mcmod.info）。
#[no_mangle]
pub extern "C" fn breeze_scan_mods(mods_dir: *const c_char) -> *mut c_char {
    let r = catch_unwind(AssertUnwindSafe(|| -> Option<*mut c_char> {
        if mods_dir.is_null() {
            return None;
        }
        let dir = unsafe { CStr::from_ptr(mods_dir) }.to_str().ok()?.to_owned();
        CString::new(scan_mods_json(&dir)).ok().map(|c| c.into_raw())
    }));
    r.ok().flatten().unwrap_or(std::ptr::null_mut())
}

static VERSION_C: &[u8] = b"breeze-core 0.4.0 (rust)\0";

#[no_mangle]
pub extern "C" fn breeze_version() -> *const c_char {
    VERSION_C.as_ptr() as *const c_char
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn short_ids() {
        assert_eq!(short_id("minecraft:coal_ore"), "coal_ore");
        assert_eq!(short_id("minecraft:chest[facing=north]"), "chest");
        assert_eq!(short_id("air"), "air");
        assert!(is_ore_name("deepslate_diamond_ore"));
        assert!(is_ore_name("ancient_debris"));
        assert!(!is_ore_name("stone"));
        assert!(is_container_name("chest"));
        assert!(is_container_name("trapped_chest"));
        assert!(!is_container_name("stone"));
    }

    #[test]
    fn empty_region_no_panic() {
        let j = area_analyze_json("Z:/definitely/not/here", &[(0, 0), (1, 1)]);
        let v: Value = serde_json::from_str(&j).unwrap();
        assert_eq!(v["ok"], true);
        assert_eq!(v["scanned"], 0);
        assert_eq!(v["missing"], 2);
    }
}
