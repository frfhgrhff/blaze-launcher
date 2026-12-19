//! qc-mca —— Breeze Launcher 的 Minecraft Anvil 区域文件（`.mca`）检查工具。
//!
//! 只读文件头（前 8 KiB），不解析 NBT，也不依赖第三方库：
//!   · 位置表 1024 项：每项 4 字节，前 3 字节是 4 KiB 扇区偏移，第 4 字节是扇区数（0 表示空）
//!   · 时间戳表 1024 项：每项 4 字节，Unix 秒
//!
//! 用途：排查「某个 region 文件到底有没有区块 / 有没有被写坏 / 哪个文件特别大」这类问题，
//! 也用来在区块编辑器写完存档之后独立核对区块数有没有变化。
//!
//! 用法：
//!   qc-mca <file.mca>            列出一个区域文件里的区块（坐标、扇区偏移、大小、时间）
//!   qc-mca --check <file.mca>    校验位置表（越界、重叠、扇区数为 0）
//!   qc-mca --dir <region 目录>   汇总目录里所有 r.*.mca 的区块数量与占用

use std::env;
use std::fs::{self, File};
use std::io::{Read, Seek, SeekFrom};
use std::path::{Path, PathBuf};
use std::process::ExitCode;

const SECTOR: u64 = 4096;
const HEADER_BYTES: usize = 8192;
const SIDES: i32 = 32;

/// 位置表里的一项。
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct Location {
    /// 文件内扇区偏移（0 表示空槽）。
    pub offset: u32,
    /// 占用扇区数（0 表示空槽）。
    pub sectors: u8,
    /// 本地区块坐标（0..32）。
    pub local_x: u8,
    pub local_z: u8,
}

impl Location {
    pub fn is_empty(&self) -> bool {
        self.offset == 0 || self.sectors == 0
    }
    /// 字节偏移（扇区 × 4096）。
    pub fn byte_offset(&self) -> u64 {
        self.offset as u64 * SECTOR
    }
    /// 占用字节数。
    pub fn byte_len(&self) -> u64 {
        self.sectors as u64 * SECTOR
    }
}

/// 解析 4 KiB 的位置表。
pub fn parse_locations(header: &[u8]) -> Vec<Location> {
    let mut out = Vec::with_capacity(1024);
    for i in 0..1024usize {
        let o = i * 4;
        if o + 4 > header.len() {
            break;
        }
        let offset = ((header[o] as u32) << 16) | ((header[o + 1] as u32) << 8) | header[o + 2] as u32;
        let sectors = header[o + 3];
        out.push(Location {
            offset,
            sectors,
            local_x: (i % SIDES as usize) as u8,
            local_z: (i / SIDES as usize) as u8,
        });
    }
    out
}

/// 解析 4 KiB 的时间戳表（Unix 秒）。
pub fn parse_timestamps(header: &[u8]) -> Vec<u32> {
    let mut out = Vec::with_capacity(1024);
    for i in 0..1024usize {
        let o = 4096 + i * 4;
        if o + 4 > header.len() {
            break;
        }
        out.push(u32::from_be_bytes([header[o], header[o + 1], header[o + 2], header[o + 3]]));
    }
    out
}

/// 解析 `r.<x>.<z>.mca` 文件名里的区域坐标。
pub fn region_coords(path: &Path) -> Option<(i32, i32)> {
    let name = path.file_name()?.to_str()?;
    let stem = name.strip_prefix("r.")?.strip_suffix(".mca")?;
    let mut parts = stem.split('.');
    let x = parts.next()?.parse::<i32>().ok()?;
    let z = parts.next()?.parse::<i32>().ok()?;
    if parts.next().is_some() {
        return None;
    }
    Some((x, z))
}

#[derive(Debug, Default, PartialEq, Eq)]
pub struct Summary {
    pub chunks: usize,
    pub sectors_used: u64,
    pub largest_chunks: usize,
    pub bytes_total: u64,
}

pub fn summarize(locs: &[Location], file_len: u64) -> Summary {
    let mut s = Summary::default();
    s.bytes_total = file_len;
    let mut max_sectors = 0u8;
    for l in locs {
        if l.is_empty() {
            continue;
        }
        s.chunks += 1;
        s.sectors_used += l.sectors as u64;
        if l.sectors > max_sectors {
            max_sectors = l.sectors;
        }
    }
    // 超过 16 个扇区（64 KiB）的区块通常值得注意——常见于玩家活动多的区域
    s.largest_chunks = locs.iter().filter(|l| !l.is_empty() && l.sectors > 16).count();
    s
}

/// 校验位置表，返回问题列表（空 = 看起来正常）。
pub fn check(locs: &[Location], file_len: u64) -> Vec<String> {
    let mut problems = Vec::new();
    let total_sectors = file_len.div_ceil(SECTOR);
    let mut owner: Vec<(i32, i32)> = vec![(-1, -1); total_sectors as usize];
    for l in locs {
        if l.is_empty() {
            if l.offset != 0 && l.sectors == 0 {
                problems.push(format!("区块 ({}, {}) 有偏移但扇区数为 0", l.local_x, l.local_z));
            }
            continue;
        }
        let start = l.offset as u64;
        let end = start + l.sectors as u64;
        if start < 2 {
            problems.push(format!("区块 ({}, {}) 的偏移 {} 落在文件头里", l.local_x, l.local_z, start));
        }
        if end > total_sectors {
            problems.push(format!(
                "区块 ({}, {}) 越界：需要到扇区 {}，文件只有 {} 个扇区",
                l.local_x, l.local_z, end, total_sectors
            ));
        }
        for s in start..end.min(total_sectors) {
            let idx = s as usize;
            let prev = owner[idx];
            if prev != (-1, -1) {
                problems.push(format!(
                    "扇区 {} 同时被 ({}, {}) 和 ({}, {}) 占用",
                    s, prev.0, prev.1, l.local_x, l.local_z
                ));
                break;
            }
            owner[idx] = (l.local_x as i32, l.local_z as i32);
        }
    }
    problems
}

fn read_header(path: &Path) -> Result<([u8; HEADER_BYTES], u64), String> {
    let mut f = File::open(path).map_err(|e| format!("打不开 {}：{}", path.display(), e))?;
    let len = f.metadata().map(|m| m.len()).unwrap_or(0);
    let mut buf = [0u8; HEADER_BYTES];
    let mut n = 0usize;
    while n < HEADER_BYTES {
        match f.read(&mut buf[n..]) {
            Ok(0) => break,
            Ok(k) => n += k,
            Err(e) => return Err(format!("读取失败：{}", e)),
        }
    }
    if n == 0 {
        return Err("文件是空的".into());
    }
    f.seek(SeekFrom::Start(0)).ok();
    Ok((buf, len))
}

fn list_file(path: &Path) -> Result<Summary, String> {
    let (header, len) = read_header(path)?;
    let locs = parse_locations(&header[..]);
    let stamps = parse_timestamps(&header[..]);
    let summary = summarize(&locs, len);
    let region = region_coords(path);
    println!("文件：{}（{} 字节，{} 个扇区）", path.display(), len, len.div_ceil(SECTOR));
    if let Some((rx, rz)) = region {
        println!("区域坐标：({}, {})，覆盖区块 X {}..{} / Z {}..{}", rx, rz, rx * 32, rx * 32 + 31, rz * 32, rz * 32 + 31);
    }
    println!("已用区块：{} 个，占用 {} 个扇区（{} KiB）", summary.chunks, summary.sectors_used, summary.sectors_used * 4);
    println!("  局部X  局部Z     世界X     世界Z   扇区偏移  扇区数     字节数   修改时间(Unix)");
    let mut shown = 0usize;
    for (i, l) in locs.iter().enumerate() {
        if l.is_empty() {
            continue;
        }
        if shown >= 80 {
            println!("  …还有 {} 个区块未列出（用 --check 或 --dir 看汇总）", summary.chunks - shown);
            break;
        }
        let (wx, wz) = region.map(|(rx, rz)| (rx * 32 + l.local_x as i32, rz * 32 + l.local_z as i32)).unwrap_or((l.local_x as i32, l.local_z as i32));
        println!(
            "  {:>5}   {:>5}   {:>7}   {:>7}   {:>8}   {:>6}   {:>9}   {}",
            l.local_x, l.local_z, wx, wz, l.offset, l.sectors, l.byte_len(), stamps.get(i).copied().unwrap_or(0)
        );
        shown += 1;
    }
    Ok(summary)
}

fn check_file(path: &Path) -> ExitCode {
    match read_header(path) {
        Err(e) => {
            eprintln!("错误：{}", e);
            ExitCode::from(2)
        }
        Ok((header, len)) => {
            let locs = parse_locations(&header[..]);
            let s = summarize(&locs, len);
            let problems = check(&locs, len);
            println!("{}：{} 个区块，文件 {} 字节", path.display(), s.chunks, len);
            if problems.is_empty() {
                println!("  位置表校验通过：没有越界、重叠或残留偏移");
                ExitCode::SUCCESS
            } else {
                for p in problems.iter().take(40) {
                    println!("  ⚠ {}", p);
                }
                if problems.len() > 40 {
                    println!("  …共 {} 个问题", problems.len());
                }
                ExitCode::from(1)
            }
        }
    }
}

fn scan_dir(dir: &Path) -> ExitCode {
    let entries = match fs::read_dir(dir) {
        Ok(e) => e,
        Err(e) => {
            eprintln!("打不开目录 {}：{}", dir.display(), e);
            return ExitCode::from(2);
        }
    };
    let mut files: Vec<PathBuf> = entries
        .filter_map(|e| e.ok().map(|e| e.path()))
        .filter(|p| {
            let name = p.file_name().and_then(|n| n.to_str()).unwrap_or("");
            name.starts_with("r.") && name.ends_with(".mca")
        })
        .collect();
    files.sort();
    let mut total_chunks = 0usize;
    let mut total_sectors = 0u64;
    let mut total_bytes = 0u64;
    let mut bad = 0usize;
    println!("目录：{}（{} 个 .mca 文件）", dir.display(), files.len());
    for f in &files {
        match read_header(f) {
            Err(e) => {
                bad += 1;
                println!("  {:<16} 读取失败：{}", f.file_name().and_then(|n| n.to_str()).unwrap_or("?"), e);
            }
            Ok((header, len)) => {
                let locs = parse_locations(&header[..]);
                let s = summarize(&locs, len);
                let problems = check(&locs, len);
                total_chunks += s.chunks;
                total_sectors += s.sectors_used;
                total_bytes += len;
                if !problems.is_empty() {
                    bad += 1;
                }
                println!(
                    "  {:<16} 区块 {:>5}   占用扇区 {:>6}   文件 {:>9} 字节   {}",
                    f.file_name().and_then(|n| n.to_str()).unwrap_or("?"),
                    s.chunks,
                    s.sectors_used,
                    len,
                    if problems.is_empty() { "校验通过" } else { "⚠ 有问题" }
                );
            }
        }
    }
    println!("合计：{} 个区块，{} 个扇区（{} MiB），文件共 {} 字节；有问题的文件 {} 个", total_chunks, total_sectors, total_sectors * 4 / 1024, total_bytes, bad);
    if bad == 0 {
        ExitCode::SUCCESS
    } else {
        ExitCode::from(1)
    }
}

fn usage() {
    eprintln!("用法：");
    eprintln!("  qc-mca <file.mca>            列出区块（坐标、扇区偏移、大小、时间）");
    eprintln!("  qc-mca --check <file.mca>    校验位置表");
    eprintln!("  qc-mca --dir <region 目录>   汇总目录下所有 r.*.mca");
}

fn main() -> ExitCode {
    let args: Vec<String> = env::args().skip(1).collect();
    match args.as_slice() {
        [] => {
            usage();
            ExitCode::from(2)
        }
        [flag] if flag == "-h" || flag == "--help" => {
            usage();
            ExitCode::SUCCESS
        }
        [flag, path] if flag == "--check" => check_file(Path::new(path)),
        [flag, path] if flag == "--dir" => scan_dir(Path::new(path)),
        [path] => match list_file(Path::new(path)) {
            Ok(_) => ExitCode::SUCCESS,
            Err(e) => {
                eprintln!("错误：{}", e);
                ExitCode::from(2)
            }
        },
        _ => {
            usage();
            ExitCode::from(2)
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn header_with(entries: &[(usize, u32, u8)]) -> Vec<u8> {
        let mut h = vec![0u8; HEADER_BYTES];
        for &(index, offset, sectors) in entries {
            let o = index * 4;
            h[o] = ((offset >> 16) & 0xFF) as u8;
            h[o + 1] = ((offset >> 8) & 0xFF) as u8;
            h[o + 2] = (offset & 0xFF) as u8;
            h[o + 3] = sectors;
            let t = 4096 + index * 4;
            h[t..t + 4].copy_from_slice(&1_700_000_000u32.to_be_bytes());
        }
        h
    }

    #[test]
    fn empty_header_has_no_chunks() {
        let locs = parse_locations(&header_with(&[]));
        assert_eq!(locs.len(), 1024);
        assert!(locs.iter().all(|l| l.is_empty()));
        assert_eq!(summarize(&locs, 8192).chunks, 0);
        assert!(check(&locs, 8192).is_empty());
    }

    #[test]
    fn decodes_offset_and_sectors() {
        let h = header_with(&[(0, 2, 1), (31, 3, 4), (1023, 20, 2)]);
        let locs = parse_locations(&h);
        assert_eq!(locs[0].offset, 2);
        assert_eq!(locs[0].sectors, 1);
        assert_eq!(locs[0].local_x, 0);
        assert_eq!(locs[0].local_z, 0);
        assert_eq!(locs[31].local_x, 31);
        assert_eq!(locs[31].local_z, 0);
        assert_eq!(locs[1023].local_x, 31);
        assert_eq!(locs[1023].local_z, 31);
        assert_eq!(locs[31].byte_offset(), 3 * 4096);
        assert_eq!(locs[31].byte_len(), 4 * 4096);
        let stamps = parse_timestamps(&h);
        assert_eq!(stamps[0], 1_700_000_000);
        assert_eq!(stamps[31], 1_700_000_000);
        let s = summarize(&locs, 22 * 4096);
        assert_eq!(s.chunks, 3);
        assert_eq!(s.sectors_used, 7);
        assert!(check(&locs, 22 * 4096).is_empty());
    }

    #[test]
    fn detects_overlap_out_of_range_and_residual() {
        // 扇区 3 被两个区块同时占用；区块 (1,0) 越界；(2,0) 有偏移但扇区数为 0
        let h = header_with(&[(0, 2, 2), (1, 3, 1), (2, 50, 1), (3, 7, 0)]);
        let locs = parse_locations(&h);
        let problems = check(&locs, 10 * 4096);
        assert!(problems.iter().any(|p| p.contains("同时被")));
        assert!(problems.iter().any(|p| p.contains("越界")));
        assert!(problems.iter().any(|p| p.contains("扇区数为 0")));
    }

    #[test]
    fn parses_region_file_coordinates() {
        assert_eq!(region_coords(Path::new("/x/r.-1.2.mca")), Some((-1, 2)));
        assert_eq!(region_coords(Path::new("r.0.-3.mca")), Some((0, -3)));
        assert_eq!(region_coords(Path::new("r.1.2.mcc")), None);
        assert_eq!(region_coords(Path::new("random.mca")), None);
    }

    #[test]
    fn large_chunks_are_counted() {
        let h = header_with(&[(0, 2, 20), (1, 22, 3), (2, 25, 40)]);
        let locs = parse_locations(&h);
        let s = summarize(&locs, 65 * 4096);
        assert_eq!(s.chunks, 3);
        assert_eq!(s.largest_chunks, 2);
    }
}
