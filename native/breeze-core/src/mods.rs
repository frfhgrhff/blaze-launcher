//! 模组 JAR 元数据扫描：解析 Fabric / Quilt / Forge / NeoForge / 旧版 mcmod.info 的 mod 描述文件。
//! 不加载任何模组代码，只读 zip 目录 + 所需的小文本条目（deflate 解压上限 2 MB）。
use flate2::read::DeflateDecoder;
use serde_json::{json, Value};
use std::fs;
use std::io::Read;
use std::path::Path;

const MAX_META: usize = 2 * 1024 * 1024;

struct ZipEntry {
    name: String,
    method: u16,
    comp_size: usize,
    local_off: usize,
}

fn le16(d: &[u8], p: usize) -> Option<u16> {
    let s = d.get(p..p + 2)?;
    Some(u16::from_le_bytes([s[0], s[1]]))
}
fn le32(d: &[u8], p: usize) -> Option<u32> {
    let s = d.get(p..p + 4)?;
    Some(u32::from_le_bytes([s[0], s[1], s[2], s[3]]))
}

fn read_entries(data: &[u8]) -> Vec<ZipEntry> {
    let mut entries = Vec::new();
    if data.len() < 22 {
        return entries;
    }
    let min = data.len().saturating_sub(65557);
    let mut eocd = None;
    let mut p = data.len() - 22;
    loop {
        if data[p] == 0x50 && data[p + 1] == 0x4b && data[p + 2] == 0x05 && data[p + 3] == 0x06 {
            eocd = Some(p);
            break;
        }
        if p == min {
            break;
        }
        p -= 1;
    }
    let Some(e) = eocd else { return entries };
    let Some(total) = le16(data, e + 10).map(|v| v as usize) else { return entries };
    let Some(cd_off) = le32(data, e + 16).map(|v| v as usize) else { return entries };
    let mut off = cd_off;
    for _ in 0..total.min(65535) {
        if off + 46 > data.len() || le32(data, off) != Some(0x02014b50) {
            break;
        }
        let Some(method) = le16(data, off + 10) else { break };
        let Some(comp) = le32(data, off + 20).map(|v| v as usize) else { break };
        let Some(nlen) = le16(data, off + 28).map(|v| v as usize) else { break };
        let Some(xlen) = le16(data, off + 30).map(|v| v as usize) else { break };
        let Some(clen) = le16(data, off + 32).map(|v| v as usize) else { break };
        let Some(local) = le32(data, off + 42).map(|v| v as usize) else { break };
        let Some(name_bytes) = data.get(off + 46..off + 46 + nlen) else { break };
        entries.push(ZipEntry {
            name: String::from_utf8_lossy(name_bytes).replace('\\', "/"),
            method,
            comp_size: comp,
            local_off: local,
        });
        off = off.saturating_add(46 + nlen + xlen + clen);
    }
    entries
}

fn extract(data: &[u8], ent: &ZipEntry) -> Option<Vec<u8>> {
    let lo = ent.local_off;
    if lo + 30 > data.len() || le32(data, lo) != Some(0x04034b50) {
        return None;
    }
    let nlen = le16(data, lo + 26)? as usize;
    let xlen = le16(data, lo + 28)? as usize;
    let start = lo + 30 + nlen + xlen;
    let end = start.checked_add(ent.comp_size)?;
    let comp = data.get(start..end)?;
    match ent.method {
        0 => Some(comp.to_vec()),
        8 => {
            let mut out = Vec::new();
            let dec = DeflateDecoder::new(comp);
            dec.take((MAX_META as u64) + 1).read_to_end(&mut out).ok()?;
            if out.len() > MAX_META {
                None
            } else {
                Some(out)
            }
        }
        _ => None,
    }
}

fn clean_text(s: &str) -> String {
    let mut out = String::new();
    for ch in s.chars() {
        if ch == '§' {
            continue;
        }
        if ch.is_control() && ch != '\n' && ch != '\t' {
            continue;
        }
        out.push(ch);
    }
    let trimmed = out.trim();
    if trimmed.chars().count() > 1200 {
        trimmed.chars().take(1200).collect::<String>() + "…"
    } else {
        trimmed.to_string()
    }
}

fn dequote(s: &str) -> String {
    let t = s.trim();
    if t.len() >= 2 && ((t.starts_with('"') && t.ends_with('"')) || (t.starts_with('\'') && t.ends_with('\''))) {
        t[1..t.len() - 1].to_string()
    } else {
        t.to_string()
    }
}

struct Meta {
    id: String,
    name: String,
    version: String,
    loader: String,
    description: String,
    authors: Vec<String>,
    dependencies: Vec<Value>,
    provides: Vec<String>,
}

fn json_authors(v: Option<&Value>) -> Vec<String> {
    let mut out = Vec::new();
    match v {
        Some(Value::Array(items)) => {
            for it in items {
                if let Some(s) = it.as_str() {
                    out.push(s.to_string());
                } else if let Some(n) = it.get("name").and_then(|x| x.as_str()) {
                    out.push(n.to_string());
                } else if let Some(n) = it.get("login").and_then(|x| x.as_str()) {
                    out.push(n.to_string());
                }
            }
        }
        Some(Value::String(s)) => out.push(s.clone()),
        Some(Value::Object(map)) => {
            for (k, val) in map {
                if let Some(n) = val.get("name").and_then(|x| x.as_str()) {
                    out.push(n.to_string());
                } else {
                    out.push(k.clone());
                }
            }
        }
        _ => {}
    }
    out.truncate(12);
    out
}

fn parse_fabric(text: &str) -> Option<Meta> {
    let v: Value = serde_json::from_str(text).ok()?;
    let id = v.get("id").and_then(|x| x.as_str())?.to_string();
    let name = v.get("name").and_then(|x| x.as_str()).unwrap_or(&id).to_string();
    let version = v.get("version").and_then(|x| x.as_str()).unwrap_or("").to_string();
    let description = v.get("description").and_then(|x| x.as_str()).map(clean_text).unwrap_or_default();
    let authors = json_authors(v.get("authors"));
    let provides: Vec<String> = v.get("provides").and_then(|x| x.as_array()).map(|arr| arr.iter().filter_map(|x| x.as_str().map(String::from)).collect()).unwrap_or_default();
    let mut deps = Vec::new();
    if let Some(Value::Object(map)) = v.get("depends") {
        for (k, val) in map {
            if matches!(k.as_str(), "minecraft" | "java" | "fabricloader" | "fabric-loader" | "quilt_loader" | "forge" | "neoforge") {
                continue;
            }
            let range = match val {
                Value::String(s) => s.clone(),
                Value::Array(items) => items.iter().filter_map(|x| x.as_str()).collect::<Vec<_>>().join(" || "),
                _ => String::new(),
            };
            deps.push(json!({ "id": k, "versionRange": range, "mandatory": true }));
        }
    }
    Some(Meta { id, name, version, loader: "fabric".into(), description, authors, dependencies: deps, provides })
}

fn parse_quilt(text: &str) -> Option<Meta> {
    let v: Value = serde_json::from_str(text).ok()?;
    let q = v.get("quilt_loader")?;
    let id = q.get("id").and_then(|x| x.as_str())?.to_string();
    let version = q.get("version").and_then(|x| x.as_str()).unwrap_or("").to_string();
    let md = q.get("metadata");
    let name = md.and_then(|m| m.get("name")).and_then(|x| x.as_str()).unwrap_or(&id).to_string();
    let description = md.and_then(|m| m.get("description")).and_then(|x| x.as_str()).map(clean_text).unwrap_or_default();
    let authors = json_authors(md.and_then(|m| m.get("contributors")));
    let provides: Vec<String> = q.get("provides").and_then(|x| x.as_array()).map(|arr| arr.iter().filter_map(|x| x.as_str().map(String::from)).collect()).unwrap_or_default();
    let mut deps = Vec::new();
    if let Some(Value::Object(map)) = q.get("depends") {
        for (key, item) in map {
            if matches!(key.as_str(), "minecraft" | "java" | "fabricloader" | "fabric-loader" | "quilt_loader" | "forge" | "neoforge") {
                continue;
            }
            if let Value::Array(list) = item {
                for dep in list {
                    if let Some(id2) = dep.get("id").and_then(|x| x.as_str()) {
                        if id2 != "minecraft" && id2 != "java" {
                            deps.push(json!({ "id": id2, "versionRange": dep.get("versions").and_then(|x| x.as_str()).unwrap_or(""), "mandatory": true }));
                        }
                    }
                }
            }
        }
    }
    Some(Meta { id, name, version, loader: "quilt".into(), description, authors, dependencies: deps, provides })
}

fn strip_comment(line: &str) -> &str {
    // 简单的行内注释剥离：不在引号中的第一个 #
    let mut in_s = false;
    let mut in_d = false;
    let mut esc = false;
    for (i, ch) in line.char_indices() {
        if esc {
            esc = false;
            continue;
        }
        if ch == '\\' && in_d {
            esc = true;
            continue;
        }
        if ch == '\'' && !in_d {
            in_s = !in_s;
        } else if ch == '"' && !in_s {
            in_d = !in_d;
        } else if ch == '#' && !in_s && !in_d {
            return &line[..i];
        }
    }
    line
}

fn parse_forge(text: &str, manifest_ver: &str) -> Option<Meta> {
    let mut id = String::new();
    let mut name = String::new();
    let mut version = String::new();
    let mut desc = String::new();
    let mut authors: Vec<String> = Vec::new();
    let mut deps: Vec<Value> = Vec::new();
    let mut section = String::new();
    let mut cur_dep_id = String::new();
    let mut cur_range = String::new();
    let mut cur_mandatory = true;
    let mut in_desc = false;
    let mut desc_stop = "\"\"\"";
    let mut buf_desc = String::new();
    let mut seen_mods = false;
    for raw in text.lines() {
        let line = strip_comment(raw).trim();
        if in_desc {
            if let Some(end) = line.find(desc_stop) {
                buf_desc.push_str(&line[..end]);
                desc = clean_text(&buf_desc);
                buf_desc.clear();
                in_desc = false;
            } else {
                buf_desc.push_str(line);
                buf_desc.push('\n');
            }
            continue;
        }
        if line.is_empty() {
            continue;
        }
        if line.starts_with("[[") && line.ends_with("]]") {
            if section.starts_with("dependencies.") && !cur_dep_id.is_empty() && cur_dep_id != "minecraft" && cur_dep_id != "forge" && cur_dep_id != "neoforge" && cur_mandatory {
                deps.push(json!({ "id": cur_dep_id, "versionRange": cur_range, "mandatory": true }));
            }
            section = line.trim_matches('[').trim_matches(']').to_string();
            if section == "mods" {
                seen_mods = true;
            }
            cur_dep_id.clear();
            cur_range.clear();
            cur_mandatory = true;
            continue;
        }
        let Some(eq) = line.find('=') else { continue };
        let key = line[..eq].trim();
        let mut val = line[eq + 1..].trim().to_string();
        let desc_end = if val.starts_with("\"\"\"") { Some("\"\"\"") } else if val.starts_with("'''") { Some("'''") } else { None };
        if let Some(end_tok) = desc_end {
            let rest = &val[3..];
            if let Some(end) = rest.find(end_tok) {
                val = rest[..end].to_string();
                if section == "mods" && (key == "description" || key == "name" || key == "displayName") {
                    if key == "description" { desc = clean_text(&val); } else if name.is_empty() { name = val.clone(); }
                }
                continue;
            } else {
                in_desc = key == "description" && section == "mods";
                if in_desc {
                    desc_stop = end_tok;
                    buf_desc.clear();
                    buf_desc.push_str(rest);
                    buf_desc.push('\n');
                    continue;
                }
            }
        }
        if section == "mods" {
            let v = dequote(&val);
            match key {
                "modId" if id.is_empty() => id = v,
                "displayName" if !v.is_empty() => name = v,
                "version" if version.is_empty() => version = v,
                "description" if !v.is_empty() => desc = clean_text(&v),
                "authors" if authors.is_empty() => {
                    authors = v.trim_matches(|c| c == '[' || c == ']').split(',').map(|s| dequote(s)).filter(|s| !s.is_empty()).collect();
                }
                _ => {}
            }
        } else if section.starts_with("dependencies.") {
            let v = dequote(&val);
            match key {
                "modId" => cur_dep_id = v,
                "versionRange" => cur_range = v,
                "mandatory" => cur_mandatory = v == "true",
                _ => {}
            }
        }
    }
    if section.starts_with("dependencies.") && !cur_dep_id.is_empty() && cur_dep_id != "minecraft" && cur_dep_id != "forge" && cur_dep_id != "neoforge" && cur_mandatory {
        deps.push(json!({ "id": cur_dep_id, "versionRange": cur_range, "mandatory": true }));
    }
    if id.is_empty() && !seen_mods {
        return None;
    }
    if version.contains("${file.jarVersion}") || version.is_empty() {
        if !manifest_ver.is_empty() {
            version = version.replace("${file.jarVersion}", manifest_ver);
        }
    }
    let loader = if text.contains("neoforge") || text.contains("NeoForge") { "neoforge" } else { "forge" };
    Some(Meta {
        id: if id.is_empty() { "unknown".into() } else { id },
        name: if name.is_empty() { "Unknown".into() } else { name },
        version, loader: loader.into(), description: desc, authors, dependencies: deps, provides: Vec::new(),
    })
}

fn parse_legacy_mcmod(text: &str) -> Option<Meta> {
    let v: Value = serde_json::from_str(text).ok()?;
    let item = if let Some(arr) = v.as_array() { arr.first()?.clone() } else if let Some(arr) = v.get("modList").and_then(|x| x.as_array()) { arr.first()?.clone() } else { v };
    let id = item.get("modid").and_then(|x| x.as_str())?.to_string();
    let name = item.get("name").and_then(|x| x.as_str()).unwrap_or(&id).to_string();
    let version = item.get("version").and_then(|x| x.as_str()).unwrap_or("").to_string();
    let description = item.get("description").and_then(|x| x.as_str()).map(clean_text).unwrap_or_default();
    let authors = json_authors(item.get("authors").or_else(|| item.get("authorList")));
    Some(Meta { id, name, version, loader: "legacy".into(), description, authors, dependencies: Vec::new(), provides: Vec::new() })
}

fn manifest_version(entries: &[ZipEntry], data: &[u8]) -> String {
    let Some(ent) = entries.iter().find(|e| e.name.eq_ignore_ascii_case("META-INF/MANIFEST.MF")) else { return String::new() };
    let Some(bytes) = extract(data, ent) else { return String::new() };
    let text = String::from_utf8_lossy(&bytes);
    for line in text.lines() {
        if let Some(rest) = line.strip_prefix("Implementation-Version:") {
            return rest.trim().to_string();
        }
    }
    String::new()
}

fn scan_one(file: &str, data: &[u8]) -> Option<Meta> {
    let entries = read_entries(data);
    let find = |name: &str| entries.iter().find(|e| e.name.eq_ignore_ascii_case(name));
    if let Some(ent) = find("fabric.mod.json") {
        if let Some(bytes) = extract(data, ent) {
            if let Some(m) = parse_fabric(&String::from_utf8_lossy(&bytes)) {
                return Some(m);
            }
        }
    }
    if let Some(ent) = find("quilt.mod.json") {
        if let Some(bytes) = extract(data, ent) {
            if let Some(m) = parse_quilt(&String::from_utf8_lossy(&bytes)) {
                return Some(m);
            }
        }
    }
    if let Some(ent) = entries.iter().find(|e| e.name.eq_ignore_ascii_case("META-INF/neoforge.mods.toml") || e.name.eq_ignore_ascii_case("META-INF/mods.toml")) {
        if let Some(bytes) = extract(data, ent) {
            let mv = manifest_version(&entries, data);
            if let Some(m) = parse_forge(&String::from_utf8_lossy(&bytes), &mv) {
                return Some(m);
            }
        }
    }
    if let Some(ent) = find("mcmod.info") {
        if let Some(bytes) = extract(data, ent) {
            if let Some(m) = parse_legacy_mcmod(&String::from_utf8_lossy(&bytes)) {
                return Some(m);
            }
        }
    }
    let _ = file;
    None
}

pub fn scan_mods_json(mods_dir: &str) -> String {
    let dir = Path::new(mods_dir);
    let mut out: Vec<Value> = Vec::new();
    let Ok(rd) = fs::read_dir(dir) else {
        return json!({ "ok": true, "mods": [] }).to_string();
    };
    for ent in rd.flatten() {
        let ft = match ent.file_type() { Ok(t) => t, Err(_) => continue };
        if !ft.is_file() {
            continue;
        }
        let fname = ent.file_name().to_string_lossy().into_owned();
        let lower = fname.to_lowercase();
        if !(lower.ends_with(".jar") || lower.ends_with(".jar.disabled")) {
            continue;
        }
        let enabled = lower.ends_with(".jar");
        let data = match fs::read(ent.path()) { Ok(d) => d, Err(_) => continue };
        match scan_one(&fname, &data) {
            Some(m) => out.push(json!({
                "file": fname, "enabled": enabled, "hasMeta": true,
                "id": m.id, "name": m.name, "version": m.version, "loader": m.loader,
                "description": m.description, "authors": m.authors, "dependencies": m.dependencies, "provides": m.provides,
            })),
            None => out.push(json!({ "file": fname, "enabled": enabled, "hasMeta": false })),
        }
    }
    out.sort_by(|a, b| {
        let fa = a.get("file").and_then(|v| v.as_str()).unwrap_or("").to_lowercase();
        let fb = b.get("file").and_then(|v| v.as_str()).unwrap_or("").to_lowercase();
        fa.cmp(&fb)
    });
    json!({ "ok": true, "mods": out }).to_string()
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn fabric_json_parses() {
        let m = parse_fabric(r#"{"schemaVersion":1,"id":"sodium","version":"0.8.15+mc1.21.11","name":"Sodium","description":"Fast renderer","authors":["jellysquid3"],"depends":{"fabricloader":">=0.15","minecraft":"~1.21.11","fabric-api":"*"}}"#).unwrap();
        assert_eq!(m.id, "sodium");
        assert_eq!(m.name, "Sodium");
        assert_eq!(m.authors, vec!["jellysquid3"]);
        assert_eq!(m.dependencies.len(), 1); // 只保留真正的模组依赖（fabric-api）；minecraft / java / fabricloader 不算
        assert_eq!(m.loader, "fabric");
    }

    #[test]
    fn forge_toml_parses() {
        let t = "modLoader=\"javafml\"\n[[mods]]\nmodId=\"examplemod\"\nversion=\"1.2.3\"\ndisplayName=\"Example Mod\"\ndescription='''\nA multi\nline desc\n'''\nauthors=\"Alice, Bob\"\n[[dependencies.examplemod]]\nmodId=\"minecraft\"\nmandatory=true\nversionRange=\"[1.20,)\"\n[[dependencies.examplemod]]\nmodId=\"cloth-config\"\nmandatory=true\nversionRange=\"[11,)\"\n";
        let m = parse_forge(t, "").unwrap();
        assert_eq!(m.id, "examplemod");
        assert_eq!(m.name, "Example Mod");
        assert_eq!(m.description, "A multi\nline desc");
        assert_eq!(m.dependencies.len(), 1);
        assert_eq!(m.authors.len(), 2);
    }

    #[test]
    fn garbage_jar_does_not_panic() {
        assert!(scan_one("x.jar", &[0u8; 64]).is_none());
    }
}
