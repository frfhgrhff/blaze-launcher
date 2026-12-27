use breeze_core::ping_address_json;

fn main() {
    let args: Vec<String> = std::env::args().skip(1).collect();
    if args.is_empty() {
        eprintln!("用法: qc-ping <host[:port]> [...]");
        std::process::exit(2);
    }
    for a in &args {
        println!("{}", ping_address_json(a));
    }
}
