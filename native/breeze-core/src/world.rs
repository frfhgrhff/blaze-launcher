//! 本地存档扫描（level.dat）：list saves directory → parse NBT → 返回 JSON 供 C# 世界列表使用。
//! 与 C# WorldService.Scan 输出字段一致；Rust 负责读目录 / 解压 / NBT 解析 / 目录大小统计。
use crate::{decompress, parse_root, Tag};
use serde_json::{json, Value};
use std::fs;
use std::path::Path;

const GAME_MODES: [&str; 4] = ["生存", "创造", "冒险", "旁观"];
const DIFFICULTIES: [&str; 4] = ["和平", "简单", "普通", "困难"];

fn str_of<'a>(tag: Option<&'a Tag>) -> Option<&'a str> {
    tag.and_then(|t| t.as_str())
}

fn seed_of(root: &Tag) -> Option<i64> {
    if let Some(wgs) = root.get("WorldGenSettings") {
        if let Some(v) = wgs.get("seed").and_then(|t| t.as_i64()) {
            return Some(v);
        }
    }
    if let Some(gs) = root.get("generatorSettings").and_then(|t| t.as_str()) {
        if let Ok(value) = serde_json::from_str::<Value>(gs) {
            if let Some(seed) = value.get("seed") {
                if let Some(n) = seed.as_i64() {
                    return Some(n);
                }
                if let Some(s) = seed.as_str() {
                    if let Ok(n) = s.trim().parse::<i64>() {
                        return Some(n);
                    }
                }
            }
        }
    }
    root.get("RandomSeed").and_then(|t| t.as_i64())
}

fn dir_size(dir: &Path) -> u64 {
    let mut total = 0u64;
    let Ok(entries) = fs::read_dir(dir) else { return 0 };
    for entry in entries.flatten() {
        let path = entry.path();
        let Ok(meta) = fs::symlink_metadata(&path) else { continue };
        if meta.is_dir() {
            total = total.saturating_add(dir_size(&path));
        } else if meta.is_file() {
            total = total.saturating_add(meta.len());
        }
    }
    total
}

fn read_level(path: &Path) -> Option<Tag> {
    let raw = fs::read(path).ok()?;
    // level.dat 是 gzip（也有极少数旧版本是未压缩 NBT）：0x1F8B = gzip，0x0A = 未压缩 TAG_Compound
    let bytes = if raw.len() >= 2 && raw[0] == 0x1F && raw[1] == 0x8B {
        decompress(1, &raw)?
    } else if raw.first() == Some(&10) {
        raw
    } else {
        // 尝试 zlib 兜底
        decompress(2, &raw)?
    };
    parse_root(&bytes)
}

pub fn scan_worlds_json(saves_dir: &str) -> String {
    let base = Path::new(saves_dir);
    let mut worlds: Vec<Value> = Vec::new();
    let Ok(entries) = fs::read_dir(base) else {
        return json!({ "ok": true, "worlds": [] }).to_string();
    };
    for entry in entries.flatten() {
        let world_dir = entry.path();
        let Ok(ft) = entry.file_type() else { continue };
        if !ft.is_dir() {
            continue;
        }
        let folder = entry.file_name().to_string_lossy().into_owned();
        if folder.starts_with('.') {
            continue;
        }
        let level = world_dir.join("level.dat");
        let mut name = folder.clone();
        let mut version: Option<String> = None;
        let mut game_mode: Option<String> = None;
        let mut difficulty: Option<String> = None;
        let mut allow_commands = false;
        let mut seed: i64 = 0;
        let mut last_played: i64 = 0;
        let mut hardcore = false;
        let mut has_level = false;
        if level.exists() {
            if let Some(root_all) = read_level(&level) {
                has_level = true;
                let root = root_all.get("Data").unwrap_or(&root_all);
                if let Some(level_name) = str_of(root.get("LevelName")) {
                    if !level_name.trim().is_empty() {
                        name = level_name.to_string();
                    }
                }
                if let Some(v) = str_of(root.get("Version")) {
                    version = Some(v.to_string());
                }
                if let Some(vc) = root.get("Version") {
                    if let Some(vn) = str_of(vc.get("Name")) {
                        version = Some(vn.to_string());
                    }
                }
                if let Some(gt) = root.get("GameType").and_then(|t| t.as_i64()) {
                    game_mode = Some(GAME_MODES.get(gt as usize).copied().unwrap_or("生存").to_string());
                }
                if let Some(diff) = root.get("Difficulty").and_then(|t| t.as_i64()) {
                    if diff >= 0 && (diff as usize) < DIFFICULTIES.len() {
                        difficulty = Some(DIFFICULTIES[diff as usize].to_string());
                    }
                }
                allow_commands = root.get("allowCommands").and_then(|t| t.as_i64()).map(|v| v != 0).unwrap_or(false);
                hardcore = root.get("hardcore").and_then(|t| t.as_i64()).map(|v| (v & 1) != 0).unwrap_or(false);
                if let Some(lp) = root.get("LastPlayed").and_then(|t| t.as_i64()) {
                    last_played = lp;
                }
                if let Some(s) = seed_of(root) {
                    seed = s;
                }
            }
        }
        let size = dir_size(&world_dir);
        let path_string = world_dir.to_string_lossy().into_owned();
        worlds.push(json!({
            "folder": folder,
            "name": name,
            "path": path_string,
            "version": version,
            "gameMode": game_mode,
            "difficulty": difficulty,
            "allowCommands": allow_commands,
            "seed": seed,
            "lastPlayedUnix": last_played,
            "hardcore": hardcore,
            "sizeBytes": size,
            "hasLevelDat": has_level,
            "iconPath": world_dir.join("icon.png").to_string_lossy(),
        }));
    }
    worlds.sort_by(|a, b| {
        let la = a.get("lastPlayedUnix").and_then(|v| v.as_i64()).unwrap_or(0);
        let lb = b.get("lastPlayedUnix").and_then(|v| v.as_i64()).unwrap_or(0);
        lb.cmp(&la)
    });
    json!({ "ok": true, "worlds": worlds }).to_string()
}

/// 解析 `servers.dat`（未压缩或 gzip NBT）：返回 {"ok":true,"servers":[{name,ip,icon,acceptTextures}]}。
pub fn read_servers_json(path: &str) -> String {
    let raw = match fs::read(path) {
        Ok(b) => b,
        Err(e) => return json!({ "ok": false, "error": e.to_string() }).to_string(),
    };
    let bytes = if raw.len() >= 2 && raw[0] == 0x1F && raw[1] == 0x8B {
        match decompress(1, &raw) {
            Some(b) => b,
            None => return json!({ "ok": false, "error": "gzip 解压失败" }).to_string(),
        }
    } else if raw.first() == Some(&10) {
        raw
    } else {
        match decompress(2, &raw) {
            Some(b) => b,
            None => return json!({ "ok": false, "error": "NBT 数据格式无法识别" }).to_string(),
        }
    };
    let Some(root) = parse_root(&bytes) else {
        return json!({ "ok": false, "error": "NBT 解析失败" }).to_string();
    };
    let mut servers: Vec<Value> = Vec::new();
    if let Some(list) = root.get("servers").and_then(|t| t.as_list()) {
        for item in list {
            let Tag::Compound(fields) = item else { continue };
            let mut name = String::new();
            let mut ip = String::new();
            let mut icon = String::new();
            let mut accept = false;
            for (k, v) in fields {
                match k.as_str() {
                    "name" => name = v.as_str().unwrap_or("").to_string(),
                    "ip" => ip = v.as_str().unwrap_or("").to_string(),
                    "icon" => icon = v.as_str().unwrap_or("").to_string(),
                    "acceptTextures" => accept = v.as_i64().map(|n| n != 0).unwrap_or(false),
                    _ => {}
                }
            }
            servers.push(json!({ "name": name, "ip": ip, "icon": icon, "acceptTextures": accept }));
        }
    }
    json!({ "ok": true, "servers": servers }).to_string()
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn missing_dir_is_empty_ok() {
        let s = scan_worlds_json("Z:/definitely/not/exists/qc-ref-test");
        let v: Value = serde_json::from_str(&s).unwrap();
        assert_eq!(v["ok"], true);
        assert_eq!(v["worlds"].as_array().unwrap().len(), 0);
    }
}
