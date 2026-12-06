//! qc-hash —— Blaze Launcher 的资源哈希校验工具。
//!
//! 为什么要单独做一个 Rust 工具：
//! 启动器下载资源时要校验 Mojang / Modrinth 给的 sha1/sha256。
//! 大文件（客户端 jar 32MB、整合包几百 MB）在 C# 里算哈希不算慢，
//! 但发布流程里要批量校验整个 `libraries/` + `assets/` 目录（几万个文件），
//! 这时用多线程 + 零拷贝的 Rust 版本快得多，也不占用启动器进程。
//!
//! 用法：
//!   qc-hash <文件或目录>...          计算 sha1 与 sha256
//!   qc-hash --sha1 <文件>...         只算 sha1（Mojang 资源用这个）
//!   qc-hash --sha256 <文件>...       只算 sha256（Modrinth 用这个）
//!   qc-hash --verify <清单文件>      按清单校验（每行 "<hash>  <路径>"）

use sha1::Sha1;
use sha2::{Digest, Sha256};
use std::env;
use std::fs::{self, File};
use std::io::{BufRead, BufReader, Read};
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicUsize, Ordering};
use std::sync::Arc;
use std::thread;

const BUF_SIZE: usize = 256 * 1024;

#[derive(Clone, Copy, PartialEq)]
enum Mode {
    Both,
    Sha1,
    Sha256,
}

#[derive(Default)]
struct Hashes {
    sha1: String,
    sha256: String,
    size: u64,
}

/// 流式计算哈希：分块读取，避免把整个 jar 读进内存。
fn hash_file(path: &Path, mode: Mode) -> std::io::Result<Hashes> {
    let mut file = File::open(path)?;
    let mut buf = vec![0u8; BUF_SIZE];

    let mut h1 = Sha1::new();
    let mut h256 = Sha256::new();
    let mut size: u64 = 0;

    loop {
        let n = file.read(&mut buf)?;
        if n == 0 {
            break;
        }
        size += n as u64;
        if mode != Mode::Sha256 {
            h1.update(&buf[..n]);
        }
        if mode != Mode::Sha1 {
            h256.update(&buf[..n]);
        }
    }

    Ok(Hashes {
        sha1: if mode == Mode::Sha256 {
            String::new()
        } else {
            hex::encode(h1.finalize())
        },
        sha256: if mode == Mode::Sha1 {
            String::new()
        } else {
            hex::encode(h256.finalize())
        },
        size,
    })
}

/// 递归收集目录下的所有文件（跳过空文件，它们通常是下载失败的残骸）。
fn collect_files(root: &Path, out: &mut Vec<PathBuf>) {
    if root.is_file() {
        out.push(root.to_path_buf());
        return;
    }
    let entries = match fs::read_dir(root) {
        Ok(e) => e,
        Err(e) => {
            eprintln!("跳过 {}：{e}", root.display());
            return;
        }
    };
    for entry in entries.flatten() {
        let path = entry.path();
        if path.is_dir() {
            collect_files(&path, out);
        } else if let Ok(meta) = entry.metadata() {
            if meta.len() > 0 {
                out.push(path);
            }
        }
    }
}

fn main() {
    let args: Vec<String> = env::args().skip(1).collect();
    if args.is_empty() {
        eprintln!("qc-hash —— Blaze Launcher 资源哈希校验\n");
        eprintln!("用法：");
        eprintln!("  qc-hash <文件或目录>...");
        eprintln!("  qc-hash --sha1 <文件>...");
        eprintln!("  qc-hash --sha256 <文件>...");
        eprintln!("  qc-hash --verify <清单文件>");
        std::process::exit(2);
    }

    let mut mode = Mode::Both;
    let mut verify: Option<String> = None;
    let mut targets: Vec<PathBuf> = Vec::new();

    let mut i = 0;
    while i < args.len() {
        match args[i].as_str() {
            "--sha1" => mode = Mode::Sha1,
            "--sha256" => mode = Mode::Sha256,
            "--verify" => {
                i += 1;
                verify = args.get(i).cloned();
            }
            "-h" | "--help" => {
                println!("qc-hash <文件或目录>... [--sha1|--sha256] | --verify <清单>");
                return;
            }
            other => targets.push(PathBuf::from(other)),
        }
        i += 1;
    }

    if let Some(manifest) = verify {
        std::process::exit(verify_manifest(&manifest, mode));
    }

    // 展开目录
    let mut files = Vec::new();
    for t in &targets {
        collect_files(t, &mut files);
    }
    if files.is_empty() {
        eprintln!("没有可处理的文件");
        std::process::exit(1);
    }

    // 多线程：按 CPU 核心数分配，大目录下明显更快
    let threads = thread::available_parallelism()
        .map(|n| n.get())
        .unwrap_or(4)
        .min(files.len());
    let files = Arc::new(files);
    let next = Arc::new(AtomicUsize::new(0));
    let errors = Arc::new(AtomicUsize::new(0));

    let mut handles = Vec::with_capacity(threads);
    for _ in 0..threads {
        let files = Arc::clone(&files);
        let next = Arc::clone(&next);
        let errors = Arc::clone(&errors);
        handles.push(thread::spawn(move || {
            loop {
                let idx = next.fetch_add(1, Ordering::Relaxed);
                if idx >= files.len() {
                    break;
                }
                let path = &files[idx];
                match hash_file(path, mode) {
                    Ok(h) => {
                        if mode == Mode::Sha1 {
                            println!("{}  {}", h.sha1, path.display());
                        } else if mode == Mode::Sha256 {
                            println!("{}  {}", h.sha256, path.display());
                        } else {
                            println!("{}  {}  {}  {}", h.sha1, h.sha256, h.size, path.display());
                        }
                    }
                    Err(e) => {
                        errors.fetch_add(1, Ordering::Relaxed);
                        eprintln!("失败 {}：{e}", path.display());
                    }
                }
            }
        }));
    }

    for h in handles {
        let _ = h.join();
    }

    let failed = errors.load(Ordering::Relaxed);
    if failed > 0 {
        std::process::exit(1);
    }
}

/// 按清单校验：清单每行 `<hash>  <路径>`，与 sha1sum 输出格式兼容。
fn verify_manifest(path: &str, mode: Mode) -> i32 {
    let file = match File::open(path) {
        Ok(f) => f,
        Err(e) => {
            eprintln!("打不开清单：{e}");
            return 2;
        }
    };

    let mut total = 0;
    let mut bad = 0;
    for line in BufReader::new(file).lines().map_while(Result::ok) {
        let line = line.trim();
        if line.is_empty() || line.starts_with('#') {
            continue;
        }
        // 兼容 "hash  path" 与 "hash *path"
        let mut parts = line.splitn(2, char::is_whitespace);
        let (expected, rest) = match (parts.next(), parts.next()) {
            (Some(a), Some(b)) => (a, b.trim_start_matches('*').trim()),
            _ => continue,
        };
        total += 1;

        let p = Path::new(rest);
        if !p.exists() {
            println!("缺失  {rest}");
            bad += 1;
            continue;
        }

        match hash_file(p, mode) {
            Ok(h) => {
                let actual = if mode == Mode::Sha256 { &h.sha256 } else { &h.sha1 };
                if actual.eq_ignore_ascii_case(expected) {
                    println!("通过  {rest}");
                } else {
                    println!("不符  {rest}\n  期望 {expected}\n  实际 {actual}");
                    bad += 1;
                }
            }
            Err(e) => {
                println!("错误  {rest}：{e}");
                bad += 1;
            }
        }
    }

    println!("\n共 {total} 个文件，{bad} 个有问题");
    if bad == 0 { 0 } else { 1 }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn hashes_known_content() {
        // sha1("abc") = a9993e364706816aba3e25717850c26c9cd0d89d
        // sha256("abc") = ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad
        let mut h1 = Sha1::new();
        h1.update(b"abc");
        assert_eq!(hex::encode(h1.finalize()), "a9993e364706816aba3e25717850c26c9cd0d89d");

        let mut h2 = Sha256::new();
        h2.update(b"abc");
        assert_eq!(
            hex::encode(h2.finalize()),
            "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad"
        );
    }
}