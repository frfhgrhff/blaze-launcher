//! qc-proj：命令行调用 breeze-core 的投影解析，便于研发验证（只读）。
//! 用法：qc-proj <投影文件> [--json]

use breeze_core::projection_load_json;

fn main() {
    let args: Vec<String> = std::env::args().collect();
    if args.len() < 2 {
        eprintln!("用法：qc-proj <投影文件> [--json]");
        std::process::exit(2);
    }
    let json = projection_load_json(&args[1]);
    if args.iter().any(|a| a == "--json") {
        println!("{}", json);
        return;
    }
    let v: serde_json::Value = serde_json::from_str(&json).unwrap();
    if v["ok"] != true {
        eprintln!("解析失败：{}", v["error"].as_str().unwrap_or("?"));
        std::process::exit(1);
    }
    println!(
        "{} · {} v{} · {}×{}×{} · 非空气 {} / 总计 {} · 调色板 {} 种 · {} ms（engine={}）",
        v["name"].as_str().unwrap_or("?"),
        v["format"].as_str().unwrap_or("?"),
        v["formatVersion"],
        v["sizeX"],
        v["sizeY"],
        v["sizeZ"],
        v["nonAir"],
        v["totalBlocks"],
        v["palette"].as_array().map(|a| a.len()).unwrap_or(0),
        v["elapsedMs"],
        v["engine"].as_str().unwrap_or("?"),
    );
    println!("blocksGz base64 长度 {}", v["blocksGz"].as_str().map(|s| s.len()).unwrap_or(0));
    if let Some(cs) = v["counts"].as_array() {
        for c in cs.iter().take(12) {
            println!("  {:>8}  {}", c["count"], c["name"].as_str().unwrap_or("?"));
        }
    }
}
