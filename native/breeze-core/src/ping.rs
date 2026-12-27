//! Minecraft Java 版服务器探测（Server List Ping, SLP）。
//!
//! 解决「服务器明明开着却显示关服」的根因：很多服务器用域名但不监听 25565，
//! 而是靠 DNS 的 SRV 记录（_minecraft._tcp.域名）把玩家指到真实主机和端口
//! （例如 mc.mchsj.top → be.mchsj.top:21328、www.hypixel.net → mc.hypixel.net:25565）。
//! 只直连 域名:25565 必然超时 / 解析失败。
//!
//! 流程：
//!   1. 解析地址（minecraft:// 前缀、[IPv6]:端口、显式端口）；
//!   2. 没有显式端口且不是 IP → 通过 DNS（UDP）查询 _minecraft._tcp.<host> 的 SRV 记录；
//!   3. 按优先级依次对 (目标主机, 端口) 做 SLP 握手（TCP 连接 + handshake + status request）；
//!   4. 解析响应 JSON：在线人数、上限、版本、协议、MOTD。
//!
//! 输出 JSON（ok=false 时带 error）：
//!   { ok, online, max, version, motd, protocol, host, port, resolvedHost, resolvedPort, srv, latencyMs }

use std::io::{Read, Write};
use std::net::{IpAddr, SocketAddr, TcpStream, ToSocketAddrs, UdpSocket};
use std::time::{Duration, Instant, SystemTime, UNIX_EPOCH};

use serde_json::{json, Value};

const DEFAULT_PORT: u16 = 25565;
// 8 秒总预算：DNS SRV（UDP，最多 ~1.5 秒）+ TCP + SLP 握手。国内访问部分海外服（如 Hypixel）
// 首次握手可能要 1–3 秒，旧的 4.2 秒预算常被首个 IPv6 地址耗光而把在线服务器误判成「连接超时」。
const TOTAL_BUDGET_MS: u64 = 8000;
const HANDSHAKE_PROTOCOL: i32 = 763; // 1.20.1；状态查询握手不校验协议号，仅作占位

#[derive(Debug, Clone)]
struct SrvRecord {
    priority: u16,
    weight: u16,
    port: u16,
    target: String,
}

struct Address {
    host: String,
    port: u16,
    explicit_port: bool,
}

fn parse_address(raw: &str) -> Address {
    let mut s = raw.trim();
    if s.len() >= 12 && s[..12].eq_ignore_ascii_case("minecraft://") {
        s = s[12..].trim();
    }
    let s = s.trim_end_matches('/').trim();
    if let Some(rest) = s.strip_prefix('[') {
        if let Some(end) = rest.find(']') {
            let host = rest[..end].to_string();
            let after = &rest[end + 1..];
            if let Some(p) = after.strip_prefix(':').and_then(|x| x.parse::<u16>().ok()) {
                return Address { host, port: p, explicit_port: true };
            }
            return Address { host, port: DEFAULT_PORT, explicit_port: false };
        }
    }
    let colons = s.matches(':').count();
    if colons == 1 {
        let (h, p) = s.split_once(':').unwrap();
        if let Ok(port) = p.parse::<u16>() {
            return Address { host: h.to_string(), port, explicit_port: true };
        }
    }
    Address { host: s.to_string(), port: DEFAULT_PORT, explicit_port: false }
}

// ---------------------------------------------------------------------------
// 极简 DNS（UDP，仅 SRV 查询）
// ---------------------------------------------------------------------------

fn build_srv_query(id: u16, qname: &str) -> Option<Vec<u8>> {
    let mut pkt = Vec::with_capacity(64);
    pkt.extend_from_slice(&id.to_be_bytes());
    pkt.extend_from_slice(&[0x01, 0x00]); // 标准查询 + 递归期望
    pkt.extend_from_slice(&1u16.to_be_bytes()); // QDCOUNT
    pkt.extend_from_slice(&[0, 0, 0, 0, 0, 0]); // AN / NS / AR
    for label in qname.trim_end_matches('.').split('.') {
        let b = label.as_bytes();
        if b.is_empty() || b.len() > 63 {
            return None;
        }
        pkt.push(b.len() as u8);
        pkt.extend_from_slice(b);
    }
    pkt.push(0);
    pkt.extend_from_slice(&33u16.to_be_bytes()); // QTYPE = SRV
    pkt.extend_from_slice(&1u16.to_be_bytes()); // QCLASS = IN
    Some(pkt)
}

/// 从 buf[pos] 开始跳过一个（可能带压缩指针的）域名，返回该域名之后的偏移。
fn skip_name(buf: &[u8], mut pos: usize) -> Option<usize> {
    for _ in 0..64 {
        let len = *buf.get(pos)? as usize;
        if len == 0 {
            return Some(pos + 1);
        }
        if len & 0xC0 == 0xC0 {
            return Some(pos + 2);
        }
        if len & 0xC0 != 0 {
            return None;
        }
        pos += 1 + len;
        if pos > buf.len() {
            return None;
        }
    }
    None
}

/// 读取域名（处理压缩指针），返回 (域名, 紧随其后的偏移)。
fn read_name(buf: &[u8], start: usize) -> Option<(String, usize)> {
    let mut pos = start;
    let mut out = String::new();
    let mut end = start;
    let mut jumped = false;
    let mut hops = 0;
    for _ in 0..256 {
        let len = *buf.get(pos)? as usize;
        if len == 0 {
            if !jumped {
                end = pos + 1;
            }
            return Some((out, end));
        }
        if len & 0xC0 == 0xC0 {
            let ptr = (((len & 0x3F) as usize) << 8) | (*buf.get(pos + 1)? as usize);
            if !jumped {
                end = pos + 2;
                jumped = true;
            }
            hops += 1;
            if hops > 24 {
                return None;
            }
            pos = ptr;
            continue;
        }
        if len & 0xC0 != 0 {
            return None;
        }
        let label = std::str::from_utf8(buf.get(pos + 1..pos + 1 + len)?).ok()?;
        if !out.is_empty() {
            out.push('.');
        }
        out.push_str(label);
        if out.len() > 300 {
            return None;
        }
        pos += 1 + len;
    }
    None
}

/// 解析 DNS 响应。Ok(records) 表示查询本身成功（可能没有 SRV 记录）；Err 表示响应异常 / 被拒绝。
fn parse_srv_response(buf: &[u8]) -> Result<Vec<SrvRecord>, ()> {
    if buf.len() < 12 {
        return Err(());
    }
    let flags = u16::from_be_bytes([buf[2], buf[3]]);
    let rcode = flags & 0x0F;
    let qd = u16::from_be_bytes([buf[4], buf[5]]) as usize;
    let an = u16::from_be_bytes([buf[6], buf[7]]) as usize;
    if rcode != 0 && rcode != 3 {
        return Err(()); // 被拒绝 / 服务器故障 → 换下一个解析器
    }
    let mut pos = 12;
    for _ in 0..qd {
        pos = skip_name(buf, pos).ok_or(())?;
        pos += 4;
        if pos > buf.len() {
            return Err(());
        }
    }
    let mut out = Vec::new();
    for _ in 0..an {
        let (_, next) = read_name(buf, pos).ok_or(())?;
        pos = next;
        if pos + 10 > buf.len() {
            break;
        }
        let rtype = u16::from_be_bytes([buf[pos], buf[pos + 1]]);
        let rdlen = u16::from_be_bytes([buf[pos + 8], buf[pos + 9]]) as usize;
        pos += 10;
        if pos + rdlen > buf.len() {
            break;
        }
        if rtype == 33 && rdlen >= 7 {
            let priority = u16::from_be_bytes([buf[pos], buf[pos + 1]]);
            let weight = u16::from_be_bytes([buf[pos + 2], buf[pos + 3]]);
            let port = u16::from_be_bytes([buf[pos + 4], buf[pos + 5]]);
            if let Some((target, _)) = read_name(buf, pos + 6) {
                let target = target.trim_end_matches('.').to_string();
                if !target.is_empty() {
                    out.push(SrvRecord { priority, weight, port, target });
                }
            }
        }
        pos += rdlen;
    }
    Ok(out)
}

/// 返回 (SRV 记录, DNS 是否给出了明确答复)。
fn query_srv(host: &str) -> (Vec<SrvRecord>, bool) {
    let qname = format!("_minecraft._tcp.{}", host.trim_end_matches('.'));
    let nanos = SystemTime::now().duration_since(UNIX_EPOCH).map(|d| d.subsec_nanos()).unwrap_or(1);
    let id = ((nanos ^ (nanos >> 16)) as u16) | 1;
    let Some(pkt) = build_srv_query(id, &qname) else { return (Vec::new(), false) };
    // 国内公共解析器优先，其次 Google / Cloudflare
    const RESOLVERS: [&str; 4] = ["223.5.5.5:53", "119.29.29.29:53", "8.8.8.8:53", "1.1.1.1:53"];
    for server in RESOLVERS {
        let Ok(addr) = server.parse::<SocketAddr>() else { continue };
        let Ok(sock) = UdpSocket::bind("0.0.0.0:0") else { continue };
        // 单个解析器最多等 2×450ms：四个解析器全不通时 SRV 阶段也有上限，不会把首页状态卡住十几秒
        let _ = sock.set_read_timeout(Some(Duration::from_millis(450)));
        if sock.send_to(&pkt, addr).is_err() {
            continue;
        }
        let mut buf = [0u8; 1024];
        for _ in 0..2 {
            let Ok((n, _)) = sock.recv_from(&mut buf) else { break };
            if n < 12 || u16::from_be_bytes([buf[0], buf[1]]) != id {
                continue;
            }
            if let Ok(mut recs) = parse_srv_response(&buf[..n]) {
                recs.sort_by(|a, b| a.priority.cmp(&b.priority).then_with(|| b.weight.cmp(&a.weight)));
                return (recs, true);
            }
            break; // 这个解析器响应异常（REFUSED / SERVFAIL 等），换下一个
        }
    }
    (Vec::new(), false)
}

// ---------------------------------------------------------------------------
// SLP
// ---------------------------------------------------------------------------

fn write_varint(out: &mut Vec<u8>, value: i32) {
    let mut v = value as u32;
    loop {
        let mut b = (v & 0x7F) as u8;
        v >>= 7;
        if v != 0 {
            b |= 0x80;
        }
        out.push(b);
        if v == 0 {
            break;
        }
    }
}

fn read_varint_from_stream(s: &mut TcpStream) -> Result<i32, String> {
    let mut result: i32 = 0;
    let mut b = [0u8; 1];
    for i in 0..5 {
        if s.read(&mut b).map_err(|e| e.to_string())? == 0 {
            return Err("服务器关闭了连接".to_string());
        }
        result |= ((b[0] & 0x7F) as i32) << (7 * i);
        if b[0] & 0x80 == 0 {
            return Ok(result);
        }
    }
    Err("VarInt 过长".to_string())
}

#[allow(dead_code)]
fn varint_len(value: i32) -> usize {
    let mut v = value as u32;
    let mut n = 1;
    while v >= 0x80 {
        v >>= 7;
        n += 1;
    }
    n
}

fn flatten_motd(v: &Value, out: &mut String) {
    match v {
        Value::String(s) => out.push_str(s),
        Value::Array(items) => {
            for it in items {
                flatten_motd(it, out);
            }
        }
        Value::Object(map) => {
            if let Some(Value::String(t)) = map.get("text") {
                out.push_str(t);
            }
            if let Some(extra) = map.get("extra") {
                flatten_motd(extra, out);
            }
        }
        _ => {}
    }
}

struct PingInfo {
    online: Option<i64>,
    max: Option<i64>,
    version: String,
    motd: String,
    protocol: Option<i64>,
}

fn probe_once(host: &str, port: u16, timeout: Duration) -> Result<PingInfo, String> {
    let mut addrs: Vec<SocketAddr> = (host, port).to_socket_addrs().map_err(|e| e.to_string())?.collect();
    if addrs.is_empty() {
        return Err("不知道这样的主机。".to_string());
    }
    // IPv4 优先，避免本机「有 IPv6 地址但没有 IPv6 出口」时把整个预算耗在不可达的 IPv6 上；
    // 每个地址分享剩余预算，前面地址失败后仍有机会尝试后面的（Happy Eyeballs 的简化版）。
    addrs.sort_by_key(|a| if a.is_ipv4() { 0 } else { 1 });
    let probe_started = Instant::now();
    let mut last_err = String::new();
    let mut stream_opt: Option<TcpStream> = None;
    let total = addrs.len() as u32;
    for (i, addr) in addrs.iter().enumerate() {
        let used = probe_started.elapsed();
        let remaining = timeout.saturating_sub(used);
        if remaining.is_zero() {
            break;
        }
        let per = (remaining / (total - i as u32)).max(Duration::from_millis(250));
        match TcpStream::connect_timeout(addr, per.min(remaining)) {
            Ok(s) => {
                stream_opt = Some(s);
                break;
            }
            Err(e) => last_err = e.to_string(),
        }
    }
    let Some(mut stream) = stream_opt else {
        return Err(last_err);
    };
    let _ = stream.set_read_timeout(Some(timeout.max(Duration::from_millis(300))));
    let _ = stream.set_write_timeout(Some(timeout.max(Duration::from_millis(300))));
    let _ = stream.set_nodelay(true);

    // handshake + status request
    let mut body = Vec::new();
    write_varint(&mut body, 0x00);
    write_varint(&mut body, HANDSHAKE_PROTOCOL);
    let hb = host.as_bytes();
    write_varint(&mut body, hb.len() as i32);
    body.extend_from_slice(hb);
    body.extend_from_slice(&port.to_be_bytes());
    write_varint(&mut body, 1); // next state = status
    let mut packet = Vec::with_capacity(body.len() + 8);
    write_varint(&mut packet, body.len() as i32);
    packet.extend_from_slice(&body);
    packet.extend_from_slice(&[0x01, 0x00]); // 状态请求包：长度 1 + 包 ID 0
    stream.write_all(&packet).map_err(|e| e.to_string())?;

    let length = read_varint_from_stream(&mut stream)?;
    if length <= 0 || length > 2 * 1024 * 1024 {
        return Err("服务器返回的数据长度异常".to_string());
    }
    let mut payload = vec![0u8; length as usize];
    stream.read_exact(&mut payload).map_err(|e| e.to_string())?;

    let mut p = 0usize;
    let mut packet_id = 0i32;
    let mut shift = 0;
    for i in 0..5 {
        let Some(&b) = payload.get(p) else { return Err("状态响应不完整".to_string()) };
        p += 1;
        packet_id |= ((b & 0x7F) as i32) << (7 * i);
        shift += 7;
        if b & 0x80 == 0 {
            break;
        }
        if shift > 35 {
            return Err("状态响应包 ID 异常".to_string());
        }
    }
    if packet_id != 0x00 {
        return Err("不是状态响应包".to_string());
    }
    let mut slen = 0i32;
    let mut shift = 0;
    for i in 0..5 {
        let Some(&b) = payload.get(p) else { return Err("状态响应不完整".to_string()) };
        p += 1;
        slen |= ((b & 0x7F) as i32) << (7 * i);
        if b & 0x80 == 0 {
            break;
        }
        shift += 7;
        if shift > 35 {
            return Err("字符串长度异常".to_string());
        }
    }
    if slen < 0 || slen as usize > payload.len().saturating_sub(p) + 4 || slen > 2 * 1024 * 1024 {
        return Err("字符串长度异常".to_string());
    }
    let end = (p + slen as usize).min(payload.len());
    let json_text = String::from_utf8_lossy(&payload[p..end]).to_string();
    let root: Value = serde_json::from_str(&json_text).map_err(|_| "服务器响应不是合法 JSON".to_string())?;

    let mut info = PingInfo { online: None, max: None, version: String::new(), motd: String::new(), protocol: None };
    if let Some(players) = root.get("players") {
        info.online = players.get("online").and_then(|v| v.as_i64());
        info.max = players.get("max").and_then(|v| v.as_i64());
    }
    if let Some(v) = root.get("version") {
        if let Some(name) = v.get("name").and_then(|x| x.as_str()) {
            info.version = name.to_string();
        }
        info.protocol = v.get("protocol").and_then(|x| x.as_i64());
    }
    if let Some(desc) = root.get("description") {
        flatten_motd(desc, &mut info.motd);
    }
    Ok(info)
}

/// 把一次探测放进工作线程并用通道做硬超时：`to_socket_addrs`（系统 DNS）本身不接受超时，
/// 个别网络下会卡十几秒；无论 DNS、连接还是读取卡住，调用方最多只等 `timeout + 80ms`。
fn probe_with_hard_timeout(host: String, port: u16, timeout: Duration) -> Result<PingInfo, String> {
    let (tx, rx) = std::sync::mpsc::channel::<Result<PingInfo, String>>();
    std::thread::spawn(move || {
        let _ = tx.send(probe_once(&host, port, timeout));
    });
    match rx.recv_timeout(timeout + Duration::from_millis(80)) {
        Ok(result) => result,
        Err(_) => Err("连接超时".to_string()),
    }
}

fn friendly_err(e: &str) -> String {
    let lower = e.to_lowercase();
    if lower.contains("timed out") || lower.contains("would block") || lower.contains("10060") {
        "连接超时（服务器未在限定时间内响应）".to_string()
    } else if lower.contains("refused") || lower.contains("10061") {
        "连接被拒绝（服务器可能没开）".to_string()
    } else if lower.contains("no such host") || lower.contains("failed to lookup") || lower.contains("11001") || lower.contains("11002") || lower.contains("不知道") || lower.contains("解析") {
        "域名解析失败（域名可能已失效，或本机 DNS 无法解析）".to_string()
    } else {
        e.to_string()
    }
}

fn emit_error(address: &str, host: &str, port: u16, srv: bool, err: &str, started: &Instant) -> String {
    json!({
        "ok": false,
        "address": address,
        "host": host,
        "port": port,
        "srv": srv,
        "error": err,
        "latencyMs": started.elapsed().as_millis() as u64,
    })
    .to_string()
}

/// 探测一个服务器地址，返回 JSON 字符串。
pub fn ping_address_json(address: &str) -> String {
    let address = address.trim();
    if address.is_empty() {
        return json!({ "ok": false, "error": "请输入服务器地址" }).to_string();
    }
    let parsed = parse_address(address);
    if parsed.host.is_empty() {
        return json!({ "ok": false, "error": "服务器地址不合法" }).to_string();
    }

    let is_ip = parsed.host.parse::<IpAddr>().is_ok();
    let mut candidates: Vec<(String, u16, bool)> = Vec::new();
    let mut srv_found = false;
    let mut dns_answered = true;
    if !parsed.explicit_port && !is_ip {
        let (recs, answered) = query_srv(&parsed.host);
        dns_answered = answered;
        for rec in recs {
            srv_found = true;
            candidates.push((rec.target, rec.port, true));
        }
    }
    if candidates.is_empty() {
        candidates.push((parsed.host.clone(), parsed.port, false));
    }

    let started = Instant::now();
    let mut last_err = String::from("连接失败");
    for (i, (h, p, via_srv)) in candidates.iter().enumerate() {
        let elapsed = started.elapsed().as_millis() as u64;
        if elapsed >= TOTAL_BUDGET_MS {
            break;
        }
        // 多个 SRV 目标时每个分到一点时间；第一个目标用剩余预算的大部分
        let remain = TOTAL_BUDGET_MS.saturating_sub(elapsed);
        let timeout = if candidates.len() == 1 {
            Duration::from_millis(remain)
        } else {
            let each = (remain / (candidates.len() - i) as u64).max(800);
            Duration::from_millis(each.min(remain))
        };
        match probe_with_hard_timeout(h.clone(), *p, timeout) {
            Ok(info) => {
                return json!({
                    "ok": true,
                    "address": address,
                    "host": parsed.host,
                    "port": parsed.port,
                    "resolvedHost": h,
                    "resolvedPort": p,
                    "srv": *via_srv,
                    "online": info.online,
                    "max": info.max,
                    "version": info.version,
                    "motd": info.motd,
                    "protocol": info.protocol,
                    "latencyMs": started.elapsed().as_millis() as u64,
                })
                .to_string();
            }
            Err(e) => last_err = friendly_err(&e),
        }
    }
    if started.elapsed().as_millis() as u64 >= TOTAL_BUDGET_MS && last_err.contains("超时") {
        last_err = "连接超时（服务器未在限定时间内响应）".to_string();
    }
    if !dns_answered && last_err.contains("域名解析失败") {
        last_err = "域名解析失败（DNS 没有响应或返回 SERVFAIL，域名可能已失效）".to_string();
    }
    emit_error(address, &parsed.host, parsed.port, srv_found, &last_err, &started)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn address_parsing() {
        let a = parse_address("minecraft://play.example.com/");
        assert_eq!((a.host.as_str(), a.port, a.explicit_port), ("play.example.com", 25565, false));
        let b = parse_address("example.com:25566");
        assert_eq!((b.host.as_str(), b.port, b.explicit_port), ("example.com", 25566, true));
        let c = parse_address("[::1]:25567");
        assert_eq!((c.host.as_str(), c.port, c.explicit_port), ("::1", 25567, true));
        let d = parse_address("[2001:db8::1]");
        assert_eq!((d.host.as_str(), d.port, d.explicit_port), ("2001:db8::1", 25565, false));
    }

    #[test]
    fn srv_query_packet() {
        let pkt = build_srv_query(0x1234, "_minecraft._tcp.mc.example.com").unwrap();
        assert_eq!(&pkt[..2], &[0x12, 0x34]);
        assert_eq!(&pkt[4..6], &[0, 1]); // QDCOUNT
        // 末尾 4 字节：QTYPE=33、QCLASS=1
        assert_eq!(&pkt[pkt.len() - 4..], &[0, 33, 0, 1]);
    }

    #[test]
    fn srv_response_parsing() {
        // 手工构造一个响应：1 个问题 + 1 条 SRV 答案（be.example.com:21328）
        let mut buf: Vec<u8> = Vec::new();
        buf.extend_from_slice(&[0x12, 0x34, 0x81, 0x80, 0, 1, 0, 1, 0, 0, 0, 0]);
        // 问题名（指向偏移 12 的 _minecraft._tcp.example.com）
        for label in ["_minecraft", "_tcp", "example", "com"] {
            buf.push(label.len() as u8);
            buf.extend_from_slice(label.as_bytes());
        }
        buf.push(0);
        buf.extend_from_slice(&[0, 33, 0, 1]);
        // 答案：名字用指针指向问题名
        buf.extend_from_slice(&[0xC0, 0x0C]);
        buf.extend_from_slice(&[0, 33, 0, 1]);
        buf.extend_from_slice(&[0, 0, 0, 60]); // TTL
        let target = "be.example.com";
        let mut rdata = Vec::new();
        rdata.extend_from_slice(&5u16.to_be_bytes());
        rdata.extend_from_slice(&0u16.to_be_bytes());
        rdata.extend_from_slice(&21328u16.to_be_bytes());
        let mut tname = Vec::new();
        for label in ["be", "example", "com"] {
            tname.push(label.len() as u8);
            tname.extend_from_slice(label.as_bytes());
        }
        tname.push(0);
        rdata.extend_from_slice(&tname);
        buf.extend_from_slice(&(rdata.len() as u16).to_be_bytes());
        buf.extend_from_slice(&rdata);
        let recs = parse_srv_response(&buf).unwrap();
        assert_eq!(recs.len(), 1);
        assert_eq!(recs[0].port, 21328);
        assert_eq!(recs[0].priority, 5);
        assert_eq!(recs[0].target, format!("{target}"));
    }

    #[test]
    fn empty_address_is_error() {
        let v: Value = serde_json::from_str(&ping_address_json("  ")).unwrap();
        assert_eq!(v["ok"], false);
    }
}
