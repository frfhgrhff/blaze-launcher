//! 投影 / 原理图解析（Litematica、Sponge v1–v3、结构方块、MCEdit）。
//!
//! 输入一个文件路径，输出 JSON：
//!   { ok, name, author, format, formatVersion, dataVersion, sizeX, sizeY, sizeZ,
//!     nonAir, totalBlocks, palette: [..], counts: [{name,count}..], unsupported: [..],
//!     blocksGz: gzip(u16 小端调色板索引，0=空气) 的 base64, engine:"rust", elapsedMs }
//! 解析失败时 { ok:false, error, engine:"rust", elapsedMs }。
//!
//! 与 C# 版 ProjectionLoader（Services/Projection/Projection.cs）逐条对齐：
//! 同一份文件两边读出来的尺寸、调色板、方块数组与材料统计完全一致，便于 A/B 对比。

use std::collections::HashMap;
use std::io::{Read, Write};
use std::path::Path;
use std::time::Instant;

use base64::Engine as _;
use flate2::write::GzEncoder;
use flate2::Compression;
use serde_json::{json, Value};

use crate::{parse_root, Tag};

const MAX_VOLUME: i64 = 48 * 1024 * 1024;

#[derive(Clone, Copy, PartialEq, Eq, Debug)]
enum Format {
    Litematica,
    Sponge,
    Structure,
    Mcedit,
    Unknown,
}

impl Format {
    fn name(self) -> &'static str {
        match self {
            Format::Litematica => "Litematica",
            Format::Sponge => "Sponge",
            Format::Structure => "Structure",
            Format::Mcedit => "Mcedit",
            Format::Unknown => "Unknown",
        }
    }
}

struct Projection {
    name: String,
    author: String,
    format: Format,
    format_version: i32,
    data_version: i32,
    size_x: i32,
    size_y: i32,
    size_z: i32,
    /// 0 = 空气，其余为 palette 下标 + 1
    blocks: Vec<u16>,
    palette: Vec<String>,
    counts: Vec<(String, i32)>,
    unsupported: Vec<(String, i32)>,
    non_air: i64,
    entities: Vec<EntityInfo>,
}

/// 投影里的实体（只保留 id 与相对方块坐标；模型由前端用标记盒绘制）。
#[derive(Debug, Clone)]
struct EntityInfo {
    id: String,
    x: f64,
    y: f64,
    z: f64,
}

// ---------------------------------------------------------------------------
// 小工具
// ---------------------------------------------------------------------------

fn is_air(name: &str) -> bool {
    matches!(name, "minecraft:air" | "minecraft:cave_air" | "minecraft:void_air")
}

/// 去掉 [state] 并去掉 minecraft: 前缀（与 BlockShape.BaseName 一致）：材料列表按方块种类合并。
fn base_name(raw: &str) -> String {
    let mut s = raw;
    if let Some(pos) = s.find('[') {
        if pos > 0 {
            s = &s[..pos];
        }
    }
    if s.len() >= 10 && s.as_bytes()[..10].eq_ignore_ascii_case(b"minecraft:") {
        s[10..].to_string()
    } else {
        s.to_string()
    }
}

fn int_of(parent: Option<&Tag>, key: &str) -> Option<i32> {
    parent.and_then(|p| p.get(key)).and_then(|v| v.as_i64()).map(|x| x as i32)
}

/// 把调色板里的 {Name, Properties} 还原成 "minecraft:oak_stairs[facing=east,half=bottom]"。
fn state_name(entry: Option<&Tag>) -> String {
    let Some(entry) = entry else {
        return "minecraft:air".to_string();
    };
    let name = match entry.get("Name").and_then(|t| t.as_str()) {
        Some(n) if !n.trim().is_empty() => n,
        _ => return "minecraft:air".to_string(),
    };
    let items = match entry.get("Properties") {
        Some(Tag::Compound(items)) if !items.is_empty() => items,
        _ => return name.to_string(),
    };
    let mut s = String::from(name);
    s.push('[');
    let mut first = true;
    for (key, tag) in items {
        if let Tag::Str(val) = tag {
            if !first {
                s.push(',');
            }
            s.push_str(key);
            s.push('=');
            s.push_str(val);
            first = false;
        }
    }
    s.push(']');
    s
}

fn compound_items(t: &Tag) -> &[(String, Tag)] {
    match t {
        Tag::Compound(v) => v,
        _ => &[],
    }
}

fn is_compound(t: Option<&Tag>) -> bool {
    matches!(t, Some(Tag::Compound(_)))
}

fn byte_array<'a>(t: Option<&'a Tag>) -> Option<&'a [i8]> {
    match t {
        Some(Tag::ByteArray(v)) => Some(v.as_slice()),
        _ => None,
    }
}

fn long_array(t: Option<&Tag>) -> Option<&[i64]> {
    match t {
        Some(Tag::LongArray(v)) => Some(v.as_slice()),
        _ => None,
    }
}

fn list_items(t: Option<&Tag>) -> &[Tag] {
    match t {
        Some(Tag::List(v)) => v.as_slice(),
        _ => &[],
    }
}

// ---------------------------------------------------------------------------
// 文件读取 / 格式识别
// ---------------------------------------------------------------------------

fn decode_file(path: &str) -> Result<Vec<u8>, String> {
    let raw = std::fs::read(path).map_err(|_| "找不到投影文件".to_string())?;
    if raw.is_empty() {
        return Err("这个文件是空的".to_string());
    }
    let a = raw[0];
    let b = raw.get(1).copied().unwrap_or(0);
    // gzip
    if a == 0x1F && b == 0x8B {
        let mut out = Vec::new();
        flate2::read::GzDecoder::new(&raw[..])
            .read_to_end(&mut out)
            .map_err(|e| format!("gzip 解压失败：{e}"))?;
        return Ok(out);
    }
    // zlib
    if a == 0x78 {
        let mut out = Vec::new();
        flate2::read::ZlibDecoder::new(&raw[..])
            .read_to_end(&mut out)
            .map_err(|e| format!("zlib 解压失败：{e}"))?;
        return Ok(out);
    }
    // 未压缩 NBT：第一个字节是 TAG_Compound(10)
    if a == 0x0A {
        return Ok(raw);
    }
    Err("这个文件不是 NBT 格式（可能不是投影，或者是压缩过的压缩包）".to_string())
}

fn detect(root: &Tag, path: &str) -> Format {
    if is_compound(root.get("Regions")) {
        return Format::Litematica;
    }
    // Sponge v3：方块数据挪进了 Blocks 复合标签（Palette + Data）
    if is_compound(root.get("Blocks")) {
        return Format::Sponge;
    }
    let block_data_bytes = matches!(root.get("BlockData"), Some(Tag::ByteArray(_)));
    let blocks_bytes = matches!(root.get("Blocks"), Some(Tag::ByteArray(_)));
    if block_data_bytes || (blocks_bytes && is_compound(root.get("Palette"))) {
        return Format::Sponge;
    }
    if matches!(root.get("palette"), Some(Tag::List(_))) && matches!(root.get("blocks"), Some(Tag::List(_))) {
        return Format::Structure;
    }
    if blocks_bytes {
        return Format::Mcedit;
    }
    if let Some(inner) = root.get("Schematic") {
        if matches!(inner, Tag::Compound(_)) {
            return detect(inner, path);
        }
    }
    match Path::new(path).extension().and_then(|e| e.to_str()).map(|e| e.to_ascii_lowercase()).as_deref() {
        Some("litematic") => Format::Litematica,
        Some("schem") => Format::Sponge,
        Some("schematic") => Format::Mcedit,
        _ => Format::Unknown,
    }
}

// ---------------------------------------------------------------------------
// Litematica
// ---------------------------------------------------------------------------

struct Region {
    x: i32,
    y: i32,
    z: i32,
    sx: i32,
    sy: i32,
    sz: i32,
    palette: Vec<String>,
    states: Vec<i64>,
    bits: u32,
}

fn read_litematica(root: &Tag) -> Result<Projection, String> {
    let regions_root = root.get("Regions").ok_or_else(|| "这个投影里没有任何区域，可能是空文件".to_string())?;
    let mut parsed: Vec<Region> = Vec::new();

    for (_, region) in compound_items(regions_root) {
        if !matches!(region, Tag::Compound(_)) {
            continue;
        }
        let pos = region.get("Position");
        let size = region.get("Size");
        let px = int_of(pos, "x").unwrap_or(0);
        let py = int_of(pos, "y").unwrap_or(0);
        let pz = int_of(pos, "z").unwrap_or(0);
        let sx = int_of(size, "x").unwrap_or(0);
        let sy = int_of(size, "y").unwrap_or(0);
        let sz = int_of(size, "z").unwrap_or(0);

        let ax = sx.saturating_abs();
        let ay = sy.saturating_abs();
        let az = sz.saturating_abs();
        if ax == 0 || ay == 0 || az == 0 {
            continue;
        }
        // 负尺寸表示方向反了，起点要跟着挪
        let x0 = if sx >= 0 { px } else { px + sx + 1 };
        let y0 = if sy >= 0 { py } else { py + sy + 1 };
        let z0 = if sz >= 0 { pz } else { pz + sz + 1 };

        let palette_list = match region.get("BlockStatePalette") {
            Some(Tag::List(items)) if !items.is_empty() => items.as_slice(),
            _ => &[],
        };
        let palette: Vec<String> = if palette_list.is_empty() {
            vec!["minecraft:air".to_string()]
        } else {
            palette_list.iter().map(|it| state_name(Some(it))).collect()
        };
        let states: Vec<i64> = long_array(region.get("BlockStates")).map(|s| s.to_vec()).unwrap_or_default();
        // bits = max(2, ceil(log2(max(2, palette.len()))))
        let mut bits = 2u32;
        while (1usize << bits) < palette.len().max(2) {
            bits += 1;
        }
        if bits >= 64 {
            return Err("调色板过大，无法解码".to_string());
        }

        parsed.push(Region { x: x0, y: y0, z: z0, sx: ax, sy: ay, sz: az, palette, states, bits });
    }

    if parsed.is_empty() {
        return Err("这个投影里没有任何区域，可能是空文件".to_string());
    }

    let min_x = parsed.iter().map(|r| r.x).min().unwrap_or(0);
    let min_y = parsed.iter().map(|r| r.y).min().unwrap_or(0);
    let min_z = parsed.iter().map(|r| r.z).min().unwrap_or(0);
    let max_x = parsed.iter().map(|r| r.x as i64 + r.sx as i64).max().unwrap_or(0);
    let max_y = parsed.iter().map(|r| r.y as i64 + r.sy as i64).max().unwrap_or(0);
    let max_z = parsed.iter().map(|r| r.z as i64 + r.sz as i64).max().unwrap_or(0);

    let size_x = max_x - min_x as i64;
    let size_y = max_y - min_y as i64;
    let size_z = max_z - min_z as i64;
    if size_x <= 0 || size_y <= 0 || size_z <= 0 {
        return Err("这个投影里没有任何区域，可能是空文件".to_string());
    }
    if size_x * size_y * size_z > MAX_VOLUME {
        return Err(format!("投影太大（{size_x}×{size_y}×{size_z}），软件渲染撑不住"));
    }

    let (sx, sy, sz) = (size_x as i32, size_y as i32, size_z as i32);
    let mut blocks = vec![0u16; (size_x * size_y * size_z) as usize];
    let mut names: Vec<String> = Vec::new();
    let mut index: HashMap<String, u16> = HashMap::new();
    index.insert("minecraft:air".to_string(), 0);

    for r in &parsed {
        let total = r.sx as i64 * r.sy as i64 * r.sz as i64;
        let mask: u64 = (1u64 << r.bits) - 1;
        let ox = r.x - min_x;
        let oy = r.y - min_y;
        let oz = r.z - min_z;
        let bits = r.bits as i64;
        let states = &r.states;
        if states.is_empty() {
            continue;
        }

        for i in 0..total {
            let bit = i * bits;
            let idx = (bit >> 6) as usize;
            let off = (bit & 63) as u32;
            if idx >= states.len() {
                break;
            }
            let mut value = (states[idx] as u64) >> off;
            if off + r.bits > 64 && idx + 1 < states.len() {
                value |= (states[idx + 1] as u64) << (64 - off);
            }
            let state_id = (value & mask) as usize;
            if state_id == 0 || state_id >= r.palette.len() {
                continue;
            }
            let name = &r.palette[state_id];
            if is_air(name) {
                continue;
            }
            let id = match index.get(name) {
                Some(id) => *id,
                None => {
                    names.push(name.clone());
                    let id = names.len() as u16;
                    index.insert(name.clone(), id);
                    id
                }
            };
            let lx = (i % r.sx as i64) as i32;
            let rest = i / r.sx as i64;
            let lz = (rest % r.sz as i64) as i32;
            let ly = (rest / r.sz as i64) as i32;
            let gx = ox + lx;
            let gy = oy + ly;
            let gz = oz + lz;
            if gx < 0 || gy < 0 || gz < 0 || gx >= sx || gy >= sy || gz >= sz {
                continue;
            }
            blocks[((gy as i64 * sz as i64 + gz as i64) * sx as i64 + gx as i64) as usize] = id;
        }
    }

    let mut proj = Projection {
        name: "未命名投影".to_string(),
        author: String::new(),
        format: Format::Litematica,
        format_version: int_of(Some(root), "Version").unwrap_or(0),
        data_version: 3955,
        size_x: sx,
        size_y: sy,
        size_z: sz,
        blocks,
        palette: names,
        counts: Vec::new(),
        unsupported: Vec::new(),
        non_air: 0,
        entities: Vec::new(),
    };

    let meta = root.get("Metadata");
    if let Some(n) = meta.and_then(|m| m.get("Name")).and_then(|t| t.as_str()) {
        if !n.trim().is_empty() {
            proj.name = n.to_string();
        }
    }
    if let Some(a) = meta.and_then(|m| m.get("Author")).and_then(|t| t.as_str()) {
        proj.author = a.to_string();
    }
    if let Some(dv) = int_of(Some(root), "MinecraftDataVersion") {
        if dv > 0 {
            proj.data_version = dv;
        }
    }
    // 实体：根级 Entities 列表（pos 是相对投影原点的世界坐标，减去最小角换算成投影内坐标）
    let mut ents = Vec::new();
    push_entities(&mut ents, list_items(root.get("Entities")), min_x as f64, min_y as f64, min_z as f64, "pos", "blockPos");
    // 也有工具把 Entities 放在各个 Region 里（pos 相对该区域最小角）：先加回区域原点，再减去投影最小角
    for (_, region) in compound_items(regions_root) {
        if !matches!(region, Tag::Compound(_)) {
            continue;
        }
        let pos = region.get("Position");
        let size = region.get("Size");
        let px = int_of(pos, "x").unwrap_or(0);
        let py = int_of(pos, "y").unwrap_or(0);
        let pz = int_of(pos, "z").unwrap_or(0);
        let rsx = int_of(size, "x").unwrap_or(0);
        let rsy = int_of(size, "y").unwrap_or(0);
        let rsz = int_of(size, "z").unwrap_or(0);
        if rsx == 0 || rsy == 0 || rsz == 0 {
            continue;
        }
        let rx0 = if rsx >= 0 { px } else { px + rsx + 1 };
        let ry0 = if rsy >= 0 { py } else { py + rsy + 1 };
        let rz0 = if rsz >= 0 { pz } else { pz + rsz + 1 };
        push_entities(
            &mut ents,
            list_items(region.get("Entities")),
            (min_x - rx0) as f64,
            (min_y - ry0) as f64,
            (min_z - rz0) as f64,
            "pos",
            "blockPos",
        );
    }
    proj.entities = ents;
    Ok(proj)
}

// ---------------------------------------------------------------------------
// Sponge .schem（v1 / v2 / v3）
// ---------------------------------------------------------------------------

fn read_sponge(root: &Tag) -> Result<Projection, String> {
    let w = int_of(Some(root), "Width").unwrap_or(0);
    let h = int_of(Some(root), "Height").unwrap_or(0);
    let l = int_of(Some(root), "Length").unwrap_or(0);
    if w <= 0 || h <= 0 || l <= 0 {
        return Err("投影尺寸不合法".to_string());
    }

    // v3 把方块数据放进了 Blocks 复合标签；v1 没有 Version 字段
    let blocks_tag = match root.get("Blocks") {
        Some(t @ Tag::Compound(_)) => Some(t),
        _ => None,
    };
    let palette_compound = match blocks_tag.and_then(|b| b.get("Palette")) {
        Some(t @ Tag::Compound(_)) => t,
        _ => root.get("Palette").filter(|t| matches!(t, Tag::Compound(_))).unwrap_or(&EMPTY),
    };

    let mut by_id: HashMap<i32, String> = HashMap::new();
    let mut names: Vec<String> = Vec::new();
    let mut ids: HashMap<String, u16> = HashMap::new();
    for (name, tag) in compound_items(palette_compound) {
        let Tag::Int(num) = tag else { continue };
        by_id.insert(*num, name.clone());
        if is_air(name) || ids.contains_key(name) {
            continue;
        }
        names.push(name.clone());
        ids.insert(name.clone(), names.len() as u16);
    }

    let data = byte_array(blocks_tag.and_then(|b| b.get("Data")))
        .or_else(|| byte_array(root.get("BlockData")))
        .or_else(|| byte_array(root.get("Blocks")))
        .ok_or_else(|| "投影里没有方块数据".to_string())?;

    if w as i64 * h as i64 * l as i64 > MAX_VOLUME {
        return Err(format!("投影太大（{w}×{h}×{l}）"));
    }

    let format_version = if blocks_tag.is_some() {
        3
    } else {
        int_of(Some(root), "Version").unwrap_or(1)
    };
    let mut proj = Projection {
        name: "未命名投影".to_string(),
        author: String::new(),
        format: Format::Sponge,
        format_version,
        data_version: 3955,
        size_x: w,
        size_y: h,
        size_z: l,
        blocks: vec![0u16; w as usize * h as usize * l as usize],
        palette: names,
        counts: Vec::new(),
        unsupported: Vec::new(),
        non_air: 0,
        entities: Vec::new(),
    };
    if let Some(dv) = int_of(Some(root), "DataVersion") {
        if dv > 0 {
            proj.data_version = dv;
        }
    }

    let mut pos: usize = 0;
    let total = w as i64 * h as i64 * l as i64;
    for i in 0..total {
        if pos >= data.len() {
            break;
        }
        let mut value: i32 = 0;
        let mut shift: u32 = 0;
        while pos < data.len() {
            let b = data[pos] as u8;
            pos += 1;
            value |= ((b & 0x7F) as i32) << shift;
            if (b & 0x80) == 0 {
                break;
            }
            shift += 7;
            if shift > 35 {
                break;
            }
        }
        let Some(block_name) = by_id.get(&value) else { continue };
        let Some(id) = ids.get(block_name).copied() else { continue };
        if id == 0 {
            continue;
        }
        let x = (i % w as i64) as usize;
        let rest = i / w as i64;
        let z = (rest % l as i64) as usize;
        let y = (rest / l as i64) as usize;
        proj.blocks[(y * l as usize + z) * w as usize + x] = id;
    }
    // 实体：Sponge 的 Entities 列表（Id + Pos，已是相对最小角的坐标）
    let mut ents = Vec::new();
    push_entities(&mut ents, list_items(root.get("Entities")), 0.0, 0.0, 0.0, "Pos", "pos");
    proj.entities = ents;
    Ok(proj)
}

// ---------------------------------------------------------------------------
// 结构方块 .nbt
// ---------------------------------------------------------------------------

fn read_structure(root: &Tag) -> Result<Projection, String> {
    let size = list_items(root.get("size"));
    if size.len() < 3 {
        return Err("结构文件缺少尺寸信息".to_string());
    }
    let val = |i: usize| size[i].as_i64().unwrap_or(0) as i32;
    let (w, h, l) = (val(0), val(1), val(2));
    if w <= 0 || h <= 0 || l <= 0 {
        return Err("结构尺寸不合法".to_string());
    }

    let palette_list = list_items(root.get("palette"));
    let palette: Vec<String> = palette_list.iter().map(|it| state_name(Some(it))).collect();
    let mut names: Vec<String> = Vec::new();
    let mut ids: HashMap<String, u16> = HashMap::new();
    for name in &palette {
        if is_air(name) || ids.contains_key(name) {
            continue;
        }
        names.push(name.clone());
        ids.insert(name.clone(), names.len() as u16);
    }

    if w as i64 * h as i64 * l as i64 > MAX_VOLUME {
        return Err(format!("结构太大（{w}×{h}×{l}）"));
    }
    let mut proj = Projection {
        name: "未命名投影".to_string(),
        author: String::new(),
        format: Format::Structure,
        format_version: 1,
        data_version: 3955,
        size_x: w,
        size_y: h,
        size_z: l,
        blocks: vec![0u16; w as usize * h as usize * l as usize],
        palette: names,
        counts: Vec::new(),
        unsupported: Vec::new(),
        non_air: 0,
        entities: Vec::new(),
    };
    if let Some(dv) = int_of(Some(root), "DataVersion") {
        if dv > 0 {
            proj.data_version = dv;
        }
    }

    for item in list_items(root.get("blocks")) {
        if !matches!(item, Tag::Compound(_)) {
            continue;
        }
        let p = list_items(item.get("pos"));
        if p.len() < 3 {
            continue;
        }
        let x = p[0].as_i64().unwrap_or(0) as i32;
        let y = p[1].as_i64().unwrap_or(0) as i32;
        let z = p[2].as_i64().unwrap_or(0) as i32;
        let state = item.get("state").and_then(|t| t.as_i64()).unwrap_or(-1);
        if state < 0 || state as usize >= palette.len() {
            continue;
        }
        let Some(id) = ids.get(&palette[state as usize]).copied() else { continue };
        if id == 0 {
            continue;
        }
        if x < 0 || y < 0 || z < 0 || x >= w || y >= h || z >= l {
            continue;
        }
        proj.blocks[((y as i64 * l as i64 + z as i64) * w as i64 + x as i64) as usize] = id;
    }
    // 实体：结构方块 NBT 的 entities 列表（pos 相对结构原点，id 在 nbt.id 里）
    let mut ents = Vec::new();
    push_entities(&mut ents, list_items(root.get("entities")), 0.0, 0.0, 0.0, "pos", "blockPos");
    proj.entities = ents;
    Ok(proj)
}

// ---------------------------------------------------------------------------
// MCEdit .schematic（旧版数字 ID）
// ---------------------------------------------------------------------------

fn legacy_named(id: i32) -> Option<&'static str> {
    Some(match id {
        1 => "minecraft:stone",
        2 => "minecraft:grass_block",
        3 => "minecraft:dirt",
        4 => "minecraft:cobblestone",
        5 => "minecraft:oak_planks",
        7 => "minecraft:bedrock",
        8 => "minecraft:water",
        9 => "minecraft:water",
        12 => "minecraft:sand",
        13 => "minecraft:gravel",
        14 => "minecraft:gold_ore",
        15 => "minecraft:iron_ore",
        16 => "minecraft:coal_ore",
        17 => "minecraft:oak_log",
        18 => "minecraft:oak_leaves",
        20 => "minecraft:glass",
        24 => "minecraft:sandstone",
        35 => "minecraft:white_wool",
        41 => "minecraft:gold_block",
        42 => "minecraft:iron_block",
        43 => "minecraft:smooth_stone",
        45 => "minecraft:bricks",
        49 => "minecraft:obsidian",
        53 => "minecraft:oak_stairs",
        54 => "minecraft:chest",
        57 => "minecraft:diamond_block",
        58 => "minecraft:crafting_table",
        61 => "minecraft:furnace",
        67 => "minecraft:cobblestone_stairs",
        73 => "minecraft:redstone_ore",
        79 => "minecraft:ice",
        80 => "minecraft:snow_block",
        82 => "minecraft:clay",
        87 => "minecraft:netherrack",
        89 => "minecraft:glowstone",
        98 => "minecraft:stone_bricks",
        121 => "minecraft:end_stone",
        133 => "minecraft:emerald_block",
        155 => "minecraft:quartz_block",
        159 => "minecraft:white_terracotta",
        162 => "minecraft:oak_log",
        172 => "minecraft:terracotta",
        179 => "minecraft:red_sandstone",
        251 => "minecraft:white_concrete",
        252 => "minecraft:white_concrete_powder",
        _ => return None,
    })
}

/// 旧版（1.12 及以前）数字 ID + 元数据 → 现代方块状态。认不出来返回 None。
fn legacy_state(id: i32, data: i32) -> Option<String> {
    let stairs = match id {
        53 => "minecraft:oak_stairs",
        67 => "minecraft:cobblestone_stairs",
        108 => "minecraft:brick_stairs",
        109 => "minecraft:stone_brick_stairs",
        114 => "minecraft:nether_brick_stairs",
        128 => "minecraft:sandstone_stairs",
        134 => "minecraft:spruce_stairs",
        135 => "minecraft:birch_stairs",
        136 => "minecraft:jungle_stairs",
        156 => "minecraft:quartz_stairs",
        163 => "minecraft:acacia_stairs",
        164 => "minecraft:dark_oak_stairs",
        180 => "minecraft:red_sandstone_stairs",
        203 => "minecraft:purpur_stairs",
        _ => "",
    };
    if !stairs.is_empty() {
        let facing = match data & 3 {
            0 => "east",
            1 => "west",
            2 => "south",
            _ => "north",
        };
        let half = if data & 4 != 0 { "top" } else { "bottom" };
        return Some(format!("{stairs}[facing={facing},half={half},shape=straight,waterlogged=false]"));
    }
    let slab = match id {
        44 => "minecraft:stone_slab",
        126 => "minecraft:oak_slab",
        182 => "minecraft:red_sandstone_slab",
        205 => "minecraft:purpur_slab",
        _ => "",
    };
    if !slab.is_empty() {
        let ty = if data == 8 || data == 9 { "top" } else if data == 0 { "bottom" } else { "double" };
        return Some(format!("{slab}[type={ty},waterlogged=false]"));
    }
    let door = match id {
        64 => "minecraft:oak_door",
        71 => "minecraft:iron_door",
        193 => "minecraft:spruce_door",
        194 => "minecraft:birch_door",
        195 => "minecraft:jungle_door",
        196 => "minecraft:acacia_door",
        197 => "minecraft:dark_oak_door",
        _ => "",
    };
    if !door.is_empty() {
        let facing = match data & 3 {
            0 => "east",
            1 => "south",
            2 => "west",
            _ => "north",
        };
        let half = if data & 8 != 0 { "upper" } else { "lower" };
        let open = if data & 4 != 0 { "true" } else { "false" };
        return Some(format!("{door}[facing={facing},half={half},hinge=left,open={open},powered=false]"));
    }
    match id {
        96 => {
            let facing = match data & 3 {
                0 => "north",
                1 => "south",
                2 => "west",
                _ => "east",
            };
            let half = if data & 8 != 0 { "top" } else { "bottom" };
            let open = if data & 4 != 0 { "true" } else { "false" };
            Some(format!("minecraft:oak_trapdoor[facing={facing},half={half},open={open},powered=false,waterlogged=false]"))
        }
        85 => Some("minecraft:oak_fence[east=false,north=false,south=false,west=false,waterlogged=false]".to_string()),
        188 => Some("minecraft:spruce_fence[east=false,north=false,south=false,west=false,waterlogged=false]".to_string()),
        189 => Some("minecraft:birch_fence[east=false,north=false,south=false,west=false,waterlogged=false]".to_string()),
        190 => Some("minecraft:jungle_fence[east=false,north=false,south=false,west=false,waterlogged=false]".to_string()),
        191 => Some("minecraft:dark_oak_fence[east=false,north=false,south=false,west=false,waterlogged=false]".to_string()),
        192 => Some("minecraft:acacia_fence[east=false,north=false,south=false,west=false,waterlogged=false]".to_string()),
        113 => Some("minecraft:nether_brick_fence[east=false,north=false,south=false,west=false,waterlogged=false]".to_string()),
        139 => Some("minecraft:cobblestone_wall[east=false,north=false,south=false,up=true,west=false,waterlogged=false]".to_string()),
        102 => Some("minecraft:glass_pane[east=false,north=false,south=false,west=false,waterlogged=false]".to_string()),
        101 => Some("minecraft:iron_bars[east=false,north=false,south=false,west=false,waterlogged=false]".to_string()),
        160 => Some("minecraft:white_stained_glass_pane[east=false,north=false,south=false,west=false,waterlogged=false]".to_string()),
        17 => {
            let axis = if data == 4 { "x" } else if data == 8 { "z" } else { "y" };
            Some(format!("minecraft:oak_log[axis={axis}]"))
        }
        35 => {
            const COLORS: [&str; 16] = [
                "white", "orange", "magenta", "light_blue", "yellow", "lime", "pink", "gray", "light_gray", "cyan", "purple", "blue", "brown", "green", "red", "black",
            ];
            Some(format!("minecraft:{}_wool", COLORS[data.clamp(0, 15) as usize]))
        }
        18 => {
            const KINDS: [&str; 4] = ["oak", "spruce", "birch", "jungle"];
            Some(format!("minecraft:{}_leaves[distance=7,persistent=true,waterlogged=false]", KINDS[(data & 3).clamp(0, 3) as usize]))
        }
        _ => legacy_named(id).map(|s| s.to_string()),
    }
}

fn read_mcedit(root: &Tag) -> Result<Projection, String> {
    let w = int_of(Some(root), "Width").unwrap_or(0);
    let h = int_of(Some(root), "Height").unwrap_or(0);
    let l = int_of(Some(root), "Length").unwrap_or(0);
    if w <= 0 || h <= 0 || l <= 0 {
        return Err("投影尺寸不合法".to_string());
    }
    let blocks = byte_array(root.get("Blocks")).ok_or_else(|| "投影里没有方块数据".to_string())?;
    let add = byte_array(root.get("AddBlocks"));
    let meta = byte_array(root.get("Data"));

    if w as i64 * h as i64 * l as i64 > MAX_VOLUME {
        return Err(format!("投影太大（{w}×{h}×{l}）"));
    }
    let mut proj = Projection {
        name: "未命名投影".to_string(),
        author: String::new(),
        format: Format::Mcedit,
        format_version: 0,
        data_version: 3955,
        size_x: w,
        size_y: h,
        size_z: l,
        blocks: vec![0u16; w as usize * h as usize * l as usize],
        palette: Vec::new(),
        counts: Vec::new(),
        unsupported: Vec::new(),
        non_air: 0,
        entities: Vec::new(),
    };

    let mut names: Vec<String> = Vec::new();
    let mut ids: HashMap<String, u16> = HashMap::new();
    let mut unknown: Vec<(i32, i32)> = Vec::new();

    for i in 0..blocks.len().min(proj.blocks.len()) {
        let mut block_id = (blocks[i] as u8) as i32;
        if let Some(add) = add {
            if i / 2 < add.len() {
                let extra = add[i / 2] as u8;
                let hi = if i % 2 == 0 { extra & 0x0F } else { (extra >> 4) & 0x0F };
                block_id |= (hi as i32) << 8;
            }
        }
        if block_id == 0 {
            continue;
        }
        let data = meta.filter(|m| i < m.len()).map(|m| (m[i] & 0x0F) as i32).unwrap_or(0);
        let name = match legacy_state(block_id, data) {
            Some(n) => n,
            None => {
                // 不认识的数字 ID：留成可辨认的名字并记进报告，绝不悄悄当成石头
                let n = match unknown.iter_mut().find(|(id, _)| *id == block_id) {
                    Some((_, c)) => {
                        *c += 1;
                        *c
                    }
                    None => {
                        unknown.push((block_id, 1));
                        1
                    }
                };
                let _ = n;
                format!("minecraft:unknown_legacy_{block_id}")
            }
        };
        let id = match ids.get(&name) {
            Some(id) => *id,
            None => {
                names.push(name.clone());
                let id = names.len() as u16;
                ids.insert(name, id);
                id
            }
        };
        proj.blocks[i] = id;
    }

    proj.palette = names;
    proj.unsupported = unknown
        .into_iter()
        .map(|(id, count)| (format!("minecraft:unknown_legacy_{id}（旧版数字 ID {id}，元数据 0）"), count))
        .collect();
    Ok(proj)
}

const MAX_ENTITIES: usize = 4000;

fn tag_f64(t: &Tag) -> Option<f64> {
    match t {
        Tag::Double(v) => Some(*v),
        Tag::Float(v) => Some(*v as f64),
        Tag::Int(v) => Some(*v as f64),
        Tag::Long(v) => Some(*v as f64),
        Tag::Short(v) => Some(*v as f64),
        _ => None,
    }
}

/// 读 3 个数字：List<Double/Int…> 或 IntArray。
fn vec3_of(t: Option<&Tag>) -> Option<(f64, f64, f64)> {
    match t? {
        Tag::List(items) if items.len() >= 3 => Some((tag_f64(&items[0])?, tag_f64(&items[1])?, tag_f64(&items[2])?)),
        Tag::IntArray(v) if v.len() >= 3 => Some((v[0] as f64, v[1] as f64, v[2] as f64)),
        _ => None,
    }
}

fn entity_id_of(entry: &Tag) -> String {
    let pick = |k: &str| entry.get(k).and_then(|v| v.as_str()).map(|s| s.to_string());
    pick("Id")
        .or_else(|| pick("id"))
        .or_else(|| entry.get("nbt").and_then(|n| n.get("id")).and_then(|v| v.as_str()).map(|s| s.to_string()))
        .unwrap_or_else(|| "minecraft:unknown".to_string())
}

/// 从实体列表提取 (id, x, y, z)，坐标减去投影最小角（min_x / min_y / min_z）。
fn push_entities(out: &mut Vec<EntityInfo>, list: &[Tag], off_x: f64, off_y: f64, off_z: f64, pos_key: &str, block_key: &str) {
    for e in list {
        if out.len() >= MAX_ENTITIES {
            break;
        }
        if !matches!(e, Tag::Compound(_)) {
            continue;
        }
        let (x, y, z) = match vec3_of(e.get(pos_key)) {
            Some(p) => p,
            None => match vec3_of(e.get(block_key)) {
                Some((bx, by, bz)) => (bx + 0.5, by, bz + 0.5),
                None => continue,
            },
        };
        if !x.is_finite() || !y.is_finite() || !z.is_finite() {
            continue;
        }
        out.push(EntityInfo { id: entity_id_of(e), x: x - off_x, y: y - off_y, z: z - off_z });
    }
}

static EMPTY: Tag = Tag::Compound(Vec::new());

// ---------------------------------------------------------------------------
// 入口
// ---------------------------------------------------------------------------

fn load(path: &str) -> Result<Projection, String> {
    if !Path::new(path).is_file() {
        return Err("找不到投影文件".to_string());
    }
    let bytes = decode_file(path)?;
    let root = parse_root(&bytes).ok_or_else(|| "投影文件内容损坏，无法解析 NBT".to_string())?;
    let format = detect(&root, path);
    let mut proj = match format {
        Format::Litematica => read_litematica(&root)?,
        Format::Sponge => read_sponge(&root)?,
        Format::Structure => read_structure(&root)?,
        Format::Mcedit => read_mcedit(&root)?,
        Format::Unknown => {
            return Err("认不出这个投影格式，目前支持 .litematic / .schem / .nbt / .schematic".to_string());
        }
    };

    // 文件名（不含扩展名）优先于文件内的标题，与 C# 行为一致
    if let Some(stem) = Path::new(path).file_stem().and_then(|s| s.to_str()) {
        if !stem.trim().is_empty() {
            proj.name = stem.to_string();
        }
    }
    proj.format = format;

    // RebuildCounts：按种类合并统计（去掉 [state] 与 minecraft: 前缀）
    // 统计顺序与 C# 的 Dictionary + OrderByDescending（稳定排序）一致：并列时保留首次出现的顺序
    let display: Vec<String> = proj.palette.iter().map(|p| base_name(p)).collect();
    let mut counts: Vec<(String, i32)> = Vec::new();
    let mut count_index: HashMap<String, usize> = HashMap::new();
    let mut non_air: i64 = 0;
    for &v in &proj.blocks {
        if v == 0 {
            continue;
        }
        non_air += 1;
        let name = display.get(v as usize - 1).cloned().unwrap_or_else(|| "unknown".to_string());
        match count_index.get(&name) {
            Some(&at) => counts[at].1 += 1,
            None => {
                count_index.insert(name.clone(), counts.len());
                counts.push((name, 1));
            }
        }
    }
    counts.sort_by(|a, b| b.1.cmp(&a.1));
    proj.counts = counts;
    proj.non_air = non_air;
    Ok(proj)
}

fn blocks_gz_base64(blocks: &[u16]) -> String {
    let mut raw = Vec::with_capacity(blocks.len() * 2);
    for b in blocks {
        raw.extend_from_slice(&b.to_le_bytes());
    }
    let mut enc = GzEncoder::new(Vec::new(), Compression::fast());
    let _ = enc.write_all(&raw);
    let gz = enc.finish().unwrap_or_default();
    base64::engine::general_purpose::STANDARD.encode(gz)
}

/// 解析一份投影文件，返回 JSON 字符串（成功 / 失败都带 ok 字段）。
pub fn projection_load_json(path: &str) -> String {
    let started = Instant::now();
    match load(path) {
        Ok(proj) => {
            let blocks_gz = blocks_gz_base64(&proj.blocks);
            let counts: Vec<Value> = proj.counts.iter().map(|(name, count)| json!({ "name": name, "count": count })).collect();
            let unsupported: Vec<Value> = proj.unsupported.iter().map(|(name, count)| json!({ "name": name, "count": count })).collect();
            let entities: Vec<Value> = proj.entities.iter().map(|e| json!({ "id": e.id, "x": e.x, "y": e.y, "z": e.z })).collect();
            json!({
                "ok": true,
                "name": proj.name,
                "author": proj.author,
                "format": proj.format.name(),
                "formatVersion": proj.format_version,
                "dataVersion": proj.data_version,
                "sizeX": proj.size_x,
                "sizeY": proj.size_y,
                "sizeZ": proj.size_z,
                "nonAir": proj.non_air,
                "totalBlocks": proj.size_x as i64 * proj.size_y as i64 * proj.size_z as i64,
                "palette": proj.palette,
                "counts": counts,
                "unsupported": unsupported,
                "entities": entities,
                "entityCount": proj.entities.len(),
                "blocksGz": blocks_gz,
                "engine": "rust",
                "elapsedMs": started.elapsed().as_millis() as u64,
            })
            .to_string()
        }
        Err(e) => json!({
            "ok": false,
            "error": e,
            "engine": "rust",
            "elapsedMs": started.elapsed().as_millis() as u64,
        })
        .to_string(),
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn missing_file_is_error() {
        let v: Value = serde_json::from_str(&projection_load_json("Z:/definitely/not/here.schem")).unwrap();
        assert_eq!(v["ok"], false);
        assert_eq!(v["engine"], "rust");
    }

    #[test]
    fn legacy_states() {
        assert_eq!(legacy_state(1, 0).as_deref(), Some("minecraft:stone"));
        assert_eq!(
            legacy_state(53, 2).as_deref(),
            Some("minecraft:oak_stairs[facing=south,half=bottom,shape=straight,waterlogged=false]")
        );
        assert_eq!(legacy_state(35, 14).as_deref(), Some("minecraft:red_wool"));
        assert_eq!(legacy_state(9999, 0), None);
        assert_eq!(base_name("minecraft:oak_stairs[facing=east]"), "oak_stairs");
        assert_eq!(base_name("stone"), "stone");
    }
}
