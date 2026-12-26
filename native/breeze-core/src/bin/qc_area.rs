//! qc-area：命令行调用 breeze-core 的选区分析，便于研发验证（只读）。
//! 用法：qc-area <region 目录> <x0> <z0> <x1> <z1> [--json]

use breeze_core::area_analyze_json;

fn main() {
    let args: Vec<String> = std::env::args().collect();
    if args.len() < 6 {
        eprintln!("用法：qc-area <region 目录> <x0> <z0> <x1> <z1> [--json]");
        std::process::exit(2);
    }
    let dir = &args[1];
    let n = |i: usize| args[i].parse::<i32>().expect("坐标必须是整数");
    let (x0, z0, x1, z1) = (n(2), n(3), n(4), n(5));
    let (xa, xb) = if x0 <= x1 { (x0, x1) } else { (x1, x0) };
    let (za, zb) = if z0 <= z1 { (z0, z1) } else { (z1, z0) };
    let mut chunks = Vec::new();
    for x in xa..=xb {
        for z in za..=zb {
            chunks.push((x, z));
        }
    }
    if chunks.len() > 4096 {
        eprintln!("一次最多 4096 个区块");
        std::process::exit(2);
    }
    let json = area_analyze_json(dir, &chunks);
    if args.iter().any(|a| a == "--json") {
        println!("{}", json);
        return;
    }
    let v: serde_json::Value = serde_json::from_str(&json).unwrap();
    println!(
        "区块 {} 个（请求 {}，缺 {}） · 矿石 {} 个 · 容器 {} 个 · 方块实体 {} · 实体 {} · {} ms",
        v["scanned"], v["chunksRequested"], v["missing"], v["oresTotal"], v["containerCount"], v["blockEntityCount"], v["entityCount"], v["elapsedMs"]
    );
    if let Some(ores) = v["ores"].as_array() {
        for o in ores {
            println!("  矿石 {:<28} {}", o["id"].as_str().unwrap_or("?"), o["count"]);
        }
    }
    if let Some(cs) = v["containers"].as_array() {
        for c in cs {
            let items = c["items"]
                .as_array()
                .map(|a| a.iter().map(|i| format!("{}×{}", i["id"].as_str().unwrap_or("?"), i["count"])).collect::<Vec<_>>().join(", "))
                .unwrap_or_default();
            println!(
                "  容器 {} @({},{},{}) 战利品表 {} 物品 [{}]",
                c["id"].as_str().unwrap_or("?"),
                c["x"], c["y"], c["z"], c["lootTable"].as_str().unwrap_or(""),
                items
            );
        }
    }
}
