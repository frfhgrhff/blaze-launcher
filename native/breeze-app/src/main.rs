#![windows_subsystem = "windows"]
//! Breeze Launcher — 原生 Rust 界面（eframe/egui + glow OpenGL 硬件渲染）。
//!
//! 不再使用 Avalonia / Tauri / WebView / C# 宿主：窗口、绘制、事件循环全部在 Rust 里；
//! 数据读取直接用 `breeze-core` 的 Rust 实现（世界列表、服务器列表、模组元数据、服务器 SRV+SLP 探测）。

use eframe::egui::{
    self, Align, Align2, Color32, CornerRadius, FontData, FontDefinitions, FontFamily, FontId, Frame,
    Layout, Margin, Rect, RichText, ScrollArea, Sense, Stroke, Vec2, pos2, vec2,
};
use serde_json::Value;
use std::collections::{HashMap, HashSet};
use std::fs;
use std::path::{Path, PathBuf};
use std::process::Command;
use std::sync::mpsc::{self, Receiver, Sender};
use std::time::{Duration, Instant, SystemTime, UNIX_EPOCH};

// ------------------------------------------------------------------ 颜色 / 工具
const BG: Color32 = Color32::from_rgb(244, 246, 250);
const SURFACE: Color32 = Color32::from_rgb(255, 255, 255);
const SURFACE2: Color32 = Color32::from_rgb(247, 249, 252);
const BORDER: Color32 = Color32::from_rgb(228, 232, 240);
const TEXT: Color32 = Color32::from_rgb(28, 36, 48);
const TEXT2: Color32 = Color32::from_rgb(98, 111, 128);
const TEXT3: Color32 = Color32::from_rgb(140, 152, 168);
const ACCENT: Color32 = Color32::from_rgb(59, 130, 246);
const ACCENT_SOFT: Color32 = Color32::from_rgb(232, 241, 254);
const OK: Color32 = Color32::from_rgb(22, 163, 74);
const WARN: Color32 = Color32::from_rgb(217, 119, 6);
const DANGER: Color32 = Color32::from_rgb(220, 38, 38);

fn read_json(path: &Path) -> Value {
    fs::read_to_string(path).ok().and_then(|s| serde_json::from_str(&s).ok()).unwrap_or(Value::Null)
}

fn fmt_bytes(bytes: u64) -> String {
    if bytes >= 1024 * 1024 * 1024 {
        format!("{:.2} GB", bytes as f64 / 1024.0 / 1024.0 / 1024.0)
    } else if bytes >= 1024 * 1024 {
        format!("{:.1} MB", bytes as f64 / 1024.0 / 1024.0)
    } else if bytes >= 1024 {
        format!("{:.0} KB", bytes as f64 / 1024.0)
    } else {
        format!("{} B", bytes)
    }
}

fn open_folder(path: &Path) {
    let _ = fs::create_dir_all(path);
    let _ = Command::new("explorer.exe").arg(path).spawn();
}

fn now_ms() -> i64 {
    SystemTime::now().duration_since(UNIX_EPOCH).map(|d| d.as_millis() as i64).unwrap_or(0)
}

fn civil_from_days(z: i64) -> (i64, u32, u32) {
    let z = z + 719468;
    let era = if z >= 0 { z } else { z - 146096 } / 146097;
    let doe = (z - era * 146097) as u64;
    let yoe = (doe - doe / 1460 + doe / 36524 - doe / 146096) / 365;
    let y = yoe as i64 + era * 400;
    let doy = doe - (365 * yoe + yoe / 4 - yoe / 100);
    let mp = (5 * doy + 2) / 153;
    let d = (doy - (153 * mp + 2) / 5 + 1) as u32;
    let m = if mp < 10 { mp + 3 } else { mp - 9 } as u32;
    (y + if m <= 2 { 1 } else { 0 }, m, d)
}

fn days_from_civil(y: i64, m: u32, d: u32) -> i64 {
    let y = if m <= 2 { y - 1 } else { y };
    let era = if y >= 0 { y } else { y - 399 } / 400;
    let yoe = y - era * 400;
    let doy = (153 * (if m > 2 { m - 3 } else { m + 9 }) as i64 + 2) / 5 + d as i64 - 1;
    let doe = yoe * 365 + yoe / 4 - yoe / 100 + doy;
    era * 146097 + doe - 719468
}

fn local_now() -> (i64, u32, u32, u32, u32) {
    // 固定 UTC+8（本机时区），避免引入 chrono
    let secs = (now_ms() / 1000 + 8 * 3600) as i64;
    let days = secs.div_euclid(86400);
    let rem = secs.rem_euclid(86400);
    let (y, m, d) = civil_from_days(days);
    (y, m, d, (rem / 3600) as u32, ((rem % 3600) / 60) as u32)
}

fn is_leap(y: i64) -> bool { (y % 4 == 0 && y % 100 != 0) || y % 400 == 0 }
fn days_in_month(y: i64, m: u32) -> u32 {
    match m { 1 | 3 | 5 | 7 | 8 | 10 | 12 => 31, 4 | 6 | 9 | 11 => 30, 2 => if is_leap(y) { 29 } else { 28 }, _ => 30 }
}
fn weekday_mon(y: i64, m: u32, d: u32) -> u32 {
    // 1970-01-01 是周四；周一=0
    ((days_from_civil(y, m, d) + 3).rem_euclid(7)) as u32
}

fn fmt_unix_ms(ms: i64) -> String {
    if ms <= 0 { return "—".into(); }
    let secs = (ms / 1000 + 8 * 3600) as i64;
    let (y, m, d) = civil_from_days(secs.div_euclid(86400));
    format!("{:04}/{:02}/{:02}", y, m, d)
}

/// 手绘线性图标（1.6px 描边，无字体/emoji 依赖），风格与旧版 Vue 的线性 Icon 组件一致。
fn draw_nav_icon(p: &egui::Painter, c: egui::Pos2, page: Page, col: Color32) {
    let s = Stroke::new(1.6, col);
    let r = CornerRadius::same(2);
    let seg = |a: egui::Pos2, b: egui::Pos2| p.line_segment([a, b], s);
    let off = |x: f32, y: f32| pos2(c.x + x, c.y + y);
    match page {
        Page::Home => {
            seg(off(-8.0, 0.0), off(0.0, -8.0));
            seg(off(0.0, -8.0), off(8.0, 0.0));
            seg(off(-5.5, 1.0), off(-5.5, 8.0));
            seg(off(5.5, 1.0), off(5.5, 8.0));
            seg(off(-5.5, 8.0), off(-2.5, 8.0));
            seg(off(2.5, 8.0), off(5.5, 8.0));
            seg(off(-2.5, 8.0), off(-2.5, 3.0));
            seg(off(2.5, 8.0), off(2.5, 3.0));
            seg(off(-2.5, 3.0), off(2.5, 3.0));
        }
        Page::Instances => {
            p.rect_stroke(Rect::from_min_max(off(-7.0, -6.0), off(5.0, 7.0)), r, s, egui::StrokeKind::Inside);
            seg(off(-3.5, -2.0), off(1.5, -2.0));
            seg(off(-3.5, 1.5), off(1.5, 1.5));
            p.rect_stroke(Rect::from_min_max(off(1.0, -8.0), off(8.0, 2.0)), r, s, egui::StrokeKind::Inside);
        }
        Page::Worlds => {
            p.circle_stroke(c, 8.0, s);
            seg(off(-8.0, 0.0), off(8.0, 0.0));
            p.add(egui::Shape::line(vec![off(-5.8, -4.5), off(0.0, -2.8), off(5.8, -4.5)], s));
            p.add(egui::Shape::line(vec![off(-5.8, 4.5), off(0.0, 2.8), off(5.8, 4.5)], s));
        }
        Page::Mods => {
            // 包装盒 / 立方体线框
            let pts = [off(0.0, -8.0), off(7.5, -4.0), off(7.5, 4.5), off(0.0, 8.5), off(-7.5, 4.5), off(-7.5, -4.0), off(0.0, -8.0)];
            p.add(egui::Shape::line(pts.to_vec(), s));
            seg(off(0.0, -8.0), off(0.0, 0.0));
            seg(off(-7.5, -4.0), off(0.0, 0.0));
            seg(off(7.5, -4.0), off(0.0, 0.0));
            seg(off(0.0, 0.0), off(0.0, 8.5));
        }
        Page::Servers => {
            p.rect_stroke(Rect::from_min_max(off(-8.0, -8.0), off(8.0, -1.0)), r, s, egui::StrokeKind::Inside);
            p.rect_stroke(Rect::from_min_max(off(-8.0, 1.0), off(8.0, 8.0)), r, s, egui::StrokeKind::Inside);
            p.circle_filled(off(-5.0, -4.5), 1.2, col);
            p.circle_filled(off(-5.0, 4.5), 1.2, col);
            seg(off(-1.5, -4.5), off(4.5, -4.5));
            seg(off(-1.5, 4.5), off(4.5, 4.5));
        }
        Page::Settings => {
            p.circle_stroke(c, 3.4, s);
            for i in 0..8 {
                let a = i as f32 * std::f32::consts::PI / 4.0;
                seg(off(a.cos() * 5.4, a.sin() * 5.4), off(a.cos() * 8.2, a.sin() * 8.2));
            }
        }
        Page::About => {
            p.circle_stroke(c, 8.0, s);
            p.circle_filled(off(0.0, -4.6), 1.3, col);
            seg(off(0.0, -1.2), off(0.0, 5.0));
        }
    }
}

// ------------------------------------------------------------------ 数据模型
#[derive(Clone)]
struct Instance {
    name: String,
    display_name: String,
    version_id: String,
    loaders: String,
    game_dir: PathBuf,
    content_root: PathBuf,
    version_dir: PathBuf,
    size_bytes: u64,
}

fn dir_size(dir: &Path) -> u64 {
    let mut total = 0u64;
    let Ok(rd) = fs::read_dir(dir) else { return 0 };
    for e in rd.flatten() {
        let Ok(meta) = e.metadata() else { continue };
        if meta.is_dir() { total = total.saturating_add(dir_size(&e.path())); } else { total = total.saturating_add(meta.len()); }
    }
    total
}

fn loader_of(name: &str, vdir: &Path, main_class: &str) -> String {
    let s = format!("{} {} {} {}", name.to_lowercase(), main_class.to_lowercase(), vdir.join(".fabric").exists(), vdir.join(".quilt").exists());
    if s.contains("quilt") { "Quilt".into() }
    else if s.contains("fabric") || vdir.join(".fabric").exists() { "Fabric".into() }
    else if s.contains("neoforge") { "NeoForge".into() }
    else if s.contains("forge") { "Forge".into() }
    else { "原版".into() }
}

struct App {
    data_dir: PathBuf,
    settings: Value,
    instances: Vec<Instance>,
    selected: String,
    worlds: Vec<Value>,
    mods: Vec<Value>,
    servers: Vec<Value>,
    pings: HashMap<String, Value>,
    ping_tx: Option<Sender<(String, Value)>>,
    ping_rx: Option<Receiver<(String, Value)>>,
    pending_pings: HashSet<String>,
    last_ping: Instant,
    playtime_days: Vec<(String, i64)>,
    page: Page,
    refresh_note: String,
}

#[derive(Clone, Copy, PartialEq, Eq, Hash, Debug)]
enum Page { Home, Instances, Worlds, Mods, Servers, Settings, About }

const NAV: [(Page, &str, &str); 7] = [
    (Page::Home, "首", "首页"),
    (Page::Instances, "库", "实例"),
    (Page::Worlds, "界", "世界"),
    (Page::Mods, "模", "模组"),
    (Page::Servers, "服", "服务器"),
    (Page::Settings, "设", "设置"),
    (Page::About, "关", "关于"),
];

impl App {
    fn new(cc: &eframe::CreationContext<'_>) -> Self {
        // 中文字体：优先微软雅黑（ttc 第 0 个字面），失败则回退黑体 / 默认字体
        let mut fonts = FontDefinitions::default();
        for cand in ["C:/Windows/Fonts/msyh.ttc", "C:/Windows/Fonts/simhei.ttf", "C:/Windows/Fonts/msyh.ttf"] {
            if let Ok(bytes) = fs::read(cand) {
                fonts.font_data.insert("cjk".into(), FontData::from_owned(bytes).into());
                fonts.families.entry(FontFamily::Proportional).or_default().insert(0, "cjk".into());
                fonts.families.entry(FontFamily::Monospace).or_default().push("cjk".into());
                break;
            }
        }
        cc.egui_ctx.set_fonts(fonts);
        let mut style = (*cc.egui_ctx.style()).clone();
        style.visuals = egui::Visuals::light();
        style.visuals.panel_fill = BG;
        style.visuals.override_text_color = Some(TEXT);
        style.visuals.widgets.noninteractive.bg_stroke = Stroke::new(1.0, BORDER);
        style.spacing.item_spacing = vec2(8.0, 6.0);
        style.spacing.button_padding = vec2(10.0, 5.0);
        cc.egui_ctx.set_style(style);

        let mut app = Self {
            data_dir: data_dir(),
            settings: Value::Null,
            instances: Vec::new(),
            selected: String::new(),
            worlds: Vec::new(),
            mods: Vec::new(),
            servers: Vec::new(),
            pings: HashMap::new(),
            ping_tx: None,
            ping_rx: None,
            pending_pings: HashSet::new(),
            last_ping: Instant::now() - Duration::from_secs(30),
            playtime_days: Vec::new(),
            page: Page::Home,
            refresh_note: String::new(),
        };
        app.reload();
        app
    }

    fn reload(&mut self) {
        self.settings = read_json(&self.data_dir.join("settings.json"));
        let game_dirs: Vec<PathBuf> = self.settings.get("gameDirs").and_then(|v| v.as_array()).map(|a| a.iter().filter_map(|x| x.as_str().map(PathBuf::from)).collect()).unwrap_or_default();
        self.instances.clear();
        for gd in &game_dirs {
            let Ok(rd) = fs::read_dir(gd.join("versions")) else { continue };
            for e in rd.flatten() {
                let vdir = e.path();
                if !vdir.is_dir() { continue; }
                let name = e.file_name().to_string_lossy().into_owned();
                let json_path = vdir.join(format!("{}.json", name));
                let vj = read_json(&json_path);
                let qc = read_json(&vdir.join("quartzcraft.json"));
                let version_id = vj.get("id").and_then(|x| x.as_str()).unwrap_or(&name).to_string();
                let main_class = vj.get("mainClass").and_then(|x| x.as_str()).unwrap_or("");
                let display_name = qc.get("displayName").and_then(|x| x.as_str()).filter(|s| !s.is_empty()).unwrap_or(&name).to_string();
                let has_local = vdir.join("mods").exists() || vdir.join("saves").exists();
                let content_root = if has_local { vdir.clone() } else { gd.clone() };
                let loaders = loader_of(&name, &vdir, main_class);
                self.instances.push(Instance {
                    name, display_name, version_id, loaders, game_dir: gd.clone(), content_root, version_dir: vdir.clone(), size_bytes: dir_size(&vdir),
                });
            }
        }
        self.instances.sort_by(|a, b| a.name.cmp(&b.name));
        let sel = self.settings.get("selectedInstance").and_then(|x| x.as_str()).unwrap_or("");
        self.selected = if self.instances.iter().any(|i| i.name == sel) { sel.to_string() } else { self.instances.first().map(|i| i.name.clone()).unwrap_or_default() };
        // 游玩记录（兼容 C# 的 camelCase 与旧 PascalCase）
        let pt = read_json(&self.data_dir.join("playtime.json"));
        let obj = pt.get("days").or_else(|| pt.get("Days")).and_then(|v| v.as_object());
        self.playtime_days = obj.map(|m| m.iter().map(|(k, v)| (k.clone(), v.as_i64().unwrap_or(0))).collect()).unwrap_or_default();
        self.playtime_days.sort_by(|a, b| b.0.cmp(&a.0));
        self.reload_selected();
    }

    fn selected_inst(&self) -> Option<&Instance> { self.instances.iter().find(|i| i.name == self.selected) }

    fn reload_selected(&mut self) {
        let Some(inst) = self.selected_inst().cloned() else { self.worlds.clear(); self.mods.clear(); self.servers.clear(); return; };
        // 世界：GameDir/saves + 版本目录/saves（去重）
        self.worlds.clear();
        let mut seen = HashSet::new();
        for dir in [inst.game_dir.join("saves"), inst.version_dir.join("saves")] {
            if !dir.exists() { continue; }
            if let Ok(s) = serde_json::from_str::<Value>(&breeze_core::scan_worlds_json(&dir.to_string_lossy())) {
                if let Some(arr) = s.get("worlds").and_then(|x| x.as_array()) {
                    for w in arr {
                        let p = w.get("path").and_then(|x| x.as_str()).unwrap_or("").to_string();
                        if seen.insert(p) { self.worlds.push(w.clone()); }
                    }
                }
            }
        }
        // 模组
        let mods_dir = inst.content_root.join("mods");
        let m = serde_json::from_str::<Value>(&breeze_core::scan_mods_json(&mods_dir.to_string_lossy())).unwrap_or(Value::Null);
        self.mods = m.get("mods").and_then(|x| x.as_array()).cloned().unwrap_or_default();
        // 服务器列表
        self.servers.clear();
        for cand in [inst.content_root.join("servers.dat"), inst.game_dir.join("servers.dat")] {
            if !cand.exists() { continue; }
            let s = serde_json::from_str::<Value>(&breeze_core::read_servers_json(&cand.to_string_lossy())).unwrap_or(Value::Null);
            if s.get("ok").and_then(|x| x.as_bool()).unwrap_or(false) {
                self.servers = s.get("servers").and_then(|x| x.as_array()).cloned().unwrap_or_default();
                break;
            }
        }
        self.start_pings();
        self.refresh_note = format!("已重新读取：{} 实例 / 当前 {} 个世界 / {} 个模组 / {} 个服务器", self.instances.len(), self.worlds.len(), self.mods.len(), self.servers.len());
    }

    fn start_pings(&mut self) {
        self.pings.clear();
        self.pending_pings.clear();
        let (tx, rx) = mpsc::channel::<(String, Value)>();
        for s in &self.servers {
            let Some(ip) = s.get("ip").and_then(|x| x.as_str()) else { continue };
            let ip = ip.to_string();
            self.pending_pings.insert(ip.clone());
            let tx2 = tx.clone();
            std::thread::spawn(move || {
                let v = serde_json::from_str::<Value>(&breeze_core::ping_address_json(&ip)).unwrap_or(Value::Null);
                let _ = tx2.send((ip, v));
            });
        }
        self.ping_tx = Some(tx);
        self.ping_rx = Some(rx);
        self.last_ping = Instant::now();
    }

    fn selected_unix(&self) -> i64 { now_ms() }

    // -------------------------------------------------------------- 页面渲染
    fn show_topbar(&mut self, ctx: &egui::Context) {
        let bar = Frame::new().fill(SURFACE).inner_margin(Margin::symmetric(12, 0));
        egui::TopBottomPanel::top("titlebar").exact_height(42.0).frame(bar).show(ctx, |ui| {
            ui.horizontal_centered(|ui| {
                ui.label(RichText::new("Breeze Launcher").size(13.0).strong().color(TEXT));
                ui.label(RichText::new("5.5.1-native").size(10.0).color(TEXT3));
                ui.add_space(8.0);
                let avail = (ui.available_width() - 150.0).max(20.0);
                let (rect, resp) = ui.allocate_exact_size(vec2(avail, 38.0), Sense::click_and_drag());
                if resp.drag_started() { ctx.send_viewport_cmd(egui::ViewportCommand::StartDrag); }
                if resp.double_clicked() { ctx.send_viewport_cmd(egui::ViewportCommand::Maximized(!ctx.input(|i| i.viewport().maximized.unwrap_or(false)))); }
                let _ = rect;
                for (text, kind) in [("—", 0), ("□", 1), ("✕", 2)] {
                    let col = if kind == 2 { DANGER } else { TEXT2 };
                    let b = egui::Button::new(RichText::new(text).size(13.0).color(col)).fill(Color32::TRANSPARENT).corner_radius(CornerRadius::same(6));
                    if ui.add_sized([38.0, 30.0], b).clicked() {
                        match kind {
                            0 => ctx.send_viewport_cmd(egui::ViewportCommand::Minimized(true)),
                            1 => ctx.send_viewport_cmd(egui::ViewportCommand::Maximized(!ctx.input(|i| i.viewport().maximized.unwrap_or(false)))),
                            _ => ctx.send_viewport_cmd(egui::ViewportCommand::Close),
                        }
                    }
                }
            });
        });
    }

    fn show_rail(&mut self, ctx: &egui::Context) {
        let frame = Frame::new().fill(SURFACE).inner_margin(Margin::symmetric(8, 12));
        egui::SidePanel::left("rail").exact_width(60.0).frame(frame).show(ctx, |ui| {
            ui.with_layout(Layout::top_down(Align::Center), |ui| {
                for (p, ico, tip) in NAV {
                    let active = self.page == p;
                    let fill = if active { ACCENT_SOFT } else { Color32::TRANSPARENT };
                    let col = if active { ACCENT } else { TEXT2 };
                    let (rect, resp) = ui.allocate_exact_size(vec2(40.0, 36.0), Sense::click());
                    let resp = resp.on_hover_text(tip);
                    if active { ui.painter().rect_filled(rect, CornerRadius::same(12), fill); ui.painter().rect_stroke(rect, CornerRadius::same(12), Stroke::new(1.0, ACCENT), egui::StrokeKind::Inside); }
                    else if resp.hovered() { ui.painter().rect_filled(rect, CornerRadius::same(12), SURFACE2); }
                    draw_nav_icon(ui.painter(), rect.center(), p, col);
                    let _ = ico;
                    if resp.clicked() { self.page = p; }
                }
            });
        });
    }

    fn card(&self, ui: &mut egui::Ui, title: &str, icon: &str, add_contents: impl FnOnce(&mut egui::Ui)) {
        let f = Frame::new().fill(SURFACE).stroke(Stroke::new(1.0, BORDER)).corner_radius(CornerRadius::same(16)).inner_margin(Margin::same(16));
        f.show(ui, |ui| {
            let w = ui.available_width();
            ui.set_min_width(w);
            ui.set_max_width(w);
            ui.horizontal(|ui| {
                let ico = Frame::new().fill(SURFACE2).corner_radius(CornerRadius::same(9)).inner_margin(Margin::same(5)).show(ui, |ui| ui.label(RichText::new(icon).size(15.0).color(TEXT2)));
                let _ = ico;
                ui.label(RichText::new(title).size(15.0).strong().color(TEXT));
            });
            ui.add_space(4.0);
            add_contents(ui);
        });
    }

    fn row_title(&self, ui: &mut egui::Ui, title: &str, sub: &str) {
        ui.vertical(|ui| {
            ui.label(RichText::new(title).size(13.0).strong().color(TEXT));
            ui.label(RichText::new(sub).size(11.0).color(TEXT2));
        });
    }

    fn small_btn(text: &str) -> egui::Button<'static> {
        egui::Button::new(RichText::new(text).size(12.0).color(TEXT2)).fill(SURFACE2).corner_radius(CornerRadius::same(8)).stroke(Stroke::new(1.0, BORDER))
    }

    fn show_home(&mut self, ui: &mut egui::Ui, ctx: &egui::Context) {
        let (y, m, d, hh, _) = local_now();
        let greet = if hh < 5 { "夜深了" } else if hh < 11 { "早上好" } else if hh < 13 { "中午好" } else if hh < 18 { "下午好" } else { "晚上好" };
        ui.horizontal(|ui| {
            ui.vertical(|ui| {
                ui.label(RichText::new(format!("{}，欢迎回来", greet)).size(26.0).strong().color(TEXT));
                ui.label(RichText::new(format!("{:04} 年 {:02} 月 {:02} 日 · 原生 Rust 界面（eframe / egui / glow OpenGL，无 Avalonia / Tauri / WebView）", y, m, d)).size(12.5).color(TEXT3));
            });
            ui.with_layout(Layout::right_to_left(Align::Center), |ui| {
                if ui.add(Self::small_btn("刷新读取")).clicked() { self.reload(); }
                if ui.add(Self::small_btn("重新测速服务器")).clicked() { self.start_pings(); }
            });
        });
        ui.add_space(12.0);
        ScrollArea::vertical().auto_shrink([false, false]).show(ui, |ui| {
            ui.columns(2, |cols| {
                // 左上：最近游玩
                self.card(&mut cols[0], "最近游玩", "近", |ui| {
                    if self.playtime_days.is_empty() {
                        ui.label(RichText::new("还没有游玩记录（playtime.json 为空）。").size(12.0).color(TEXT3));
                    }
                    for (day, min) in self.playtime_days.iter().take(6) {
                        ui.horizontal(|ui| {
                            ui.label(RichText::new(day).size(13.0).strong().color(TEXT));
                            ui.with_layout(Layout::right_to_left(Align::Center), |ui| { ui.label(RichText::new(format!("{} 分钟", min)).size(12.0).color(TEXT2)); });
                        });
                    }
                    ui.add_space(6.0);
                    ui.label(RichText::new("游玩记录来自 Breeze Data/playtime.json；实例列表见「实例」。").size(11.0).color(TEXT3));
                });
                cols[0].add_space(12.0);
                // 左下：游戏日历
                self.card(&mut cols[0], "游戏日历", "历", |ui| {
                    let first_wd = weekday_mon(y, m, 1);
                    let total = days_in_month(y, m);
                    let map: HashMap<&str, i64> = self.playtime_days.iter().map(|(k, v)| (k.as_str(), *v)).collect();
                    let avg = ui.available_width() / 7.0;
                    egui::Grid::new("cal").num_columns(7).spacing([4.0, 4.0]).show(ui, |ui| {
                        for wd in ["一", "二", "三", "四", "五", "六", "日"] { ui.allocate_ui_with_layout(vec2(avg, 16.0), Layout::centered_and_justified(egui::Direction::LeftToRight), |ui| { ui.label(RichText::new(wd).size(10.5).color(TEXT3)); }); }
                        ui.end_row();
                        let mut day = 1u32;
                        for _ in 0..6 {
                            for c in 0..7u32 {
                                if (day == 1 && c < first_wd) || day > total {
                                    ui.allocate_ui_with_layout(vec2(avg, 30.0), Layout::centered_and_justified(egui::Direction::LeftToRight), |ui| { ui.label(""); });
                                } else {
                                    let key = format!("{:04}-{:02}-{:02}", y, m, day);
                                    let mins = map.get(key.as_str()).copied().unwrap_or(0);
                                    let today = (y, m, d) == (local_now().0, local_now().1, local_now().2) && day == d;
                                    let t = ((1.0 + mins as f32).log10() / (241.0f32).log10()).clamp(0.0, 1.0);
                                    let fill = if mins > 0 { Color32::from_rgb((232.0 - t * 130.0) as u8, (241.0 - t * 82.0) as u8, (254.0 - t * 50.0) as u8) } else { SURFACE2 };
                                    let (rect, resp) = ui.allocate_exact_size(vec2(avg, 30.0), Sense::hover());
                                    let r = Rect::from_min_size(rect.min, vec2(avg - 2.0, 28.0));
                                    ui.painter().rect_filled(r, CornerRadius::same(6), fill);
                                    if today { ui.painter().rect_stroke(r, CornerRadius::same(6), Stroke::new(1.5, ACCENT), egui::StrokeKind::Inside); }
                                    ui.painter().text(r.center(), Align2::CENTER_CENTER, format!("{}", day), FontId::proportional(11.0), TEXT);
                                    resp.on_hover_text(format!("{}：{} 分钟", key, mins));
                                    day += 1;
                                }
                            }
                            ui.end_row();
                            if day > total { break; }
                        }
                    });
                    let month_total: i64 = self.playtime_days.iter().filter(|(k, _)| k.starts_with(&format!("{:04}-{:02}", y, m))).map(|(_, v)| *v).sum();
                    ui.label(RichText::new(format!("本月已玩 {} 天 · 共 {} 分钟 · 总计 {} 天", self.playtime_days.iter().filter(|(k,_)| k.starts_with(&format!("{:04}-{:02}", y, m))).count(), month_total, self.playtime_days.len())).size(11.0).color(TEXT2));
                });
                // 右上：固定世界
                self.card(&mut cols[1], "固定的世界", "界", |ui| {
                    if self.worlds.is_empty() { ui.label(RichText::new("当前实例没有存档（或在「设置」里选择实例后刷新）。").size(12.0).color(TEXT3)); }
                    for w in self.worlds.iter().take(5) {
                        let name = w.get("name").and_then(|x| x.as_str()).unwrap_or("?").to_string();
                        let ver = w.get("version").and_then(|x| x.as_str()).unwrap_or("").to_string();
                        let gm = w.get("gameMode").and_then(|x| x.as_str()).unwrap_or("").to_string();
                        let size = w.get("sizeBytes").and_then(|x| x.as_u64()).unwrap_or(0);
                        let seed = w.get("seed").and_then(|x| x.as_i64()).unwrap_or(0);
                        ui.horizontal(|ui| {
                            ui.vertical(|ui| { ui.label(RichText::new(&name).size(13.0).strong().color(TEXT)); ui.label(RichText::new(format!("{} · {} · {} · 种子 {}", ver, gm, fmt_bytes(size), seed)).size(11.0).color(TEXT2)); });
                            ui.with_layout(Layout::right_to_left(Align::Center), |ui| { if ui.add(Self::small_btn("打开")).clicked() { if let Some(p) = w.get("path").and_then(|x| x.as_str()) { open_folder(Path::new(p)); } } });
                        });
                    }
                });
                cols[1].add_space(12.0);
                // 右下：固定服务器
                self.card(&mut cols[1], "固定的服务器（breeze-core：DNS SRV + IPv4 优先 + SLP）", "服", |ui| {
                    if self.servers.is_empty() { ui.label(RichText::new("servers.dat 里没有保存的服务器。").size(12.0).color(TEXT3)); }
                    for s in self.servers.clone() {
                        let name = s.get("name").and_then(|x| x.as_str()).unwrap_or("Minecraft 服务器").to_string();
                        let ip = s.get("ip").and_then(|x| x.as_str()).unwrap_or("").to_string();
                        ui.horizontal(|ui| {
                            ui.vertical(|ui| {
                                ui.label(RichText::new(format!("{}  ·  {}", name, ip)).size(12.5).strong().color(TEXT));
                                match self.pings.get(&ip) {
                                    None => { ui.label(RichText::new("正在检测…").size(11.0).color(TEXT3)); }
                                    Some(v) if v.get("ok").and_then(|x| x.as_bool()).unwrap_or(false) => {
                                        let online = v.get("online").and_then(|x| x.as_i64()).unwrap_or(0);
                                        let max = v.get("max").and_then(|x| x.as_i64()).unwrap_or(0);
                                        let ms = v.get("latencyMs").and_then(|x| x.as_i64()).unwrap_or(0);
                                        let srv = v.get("resolvedHost").and_then(|x| x.as_str()).unwrap_or("");
                                        ui.label(RichText::new(format!("开服 · 在线 {}/{} · {} ms · SRV → {}", online, max, ms, srv)).size(11.5).color(OK));
                                    }
                                    Some(v) => { let err = v.get("error").and_then(|x| x.as_str()).unwrap_or("连接失败"); ui.label(RichText::new(format!("无法连接 · {}", err)).size(11.5).color(WARN)); }
                                }
                            });
                        });
                    }
                });
            });
            ui.add_space(10.0);
            ui.label(RichText::new(&self.refresh_note).size(11.0).color(TEXT3));
        });
    }

    fn show_instances(&mut self, ui: &mut egui::Ui, ctx: &egui::Context) {
        let mut goto: Option<Page> = None;
        let mut new_sel: Option<String> = None;
        ui.horizontal(|ui| {
            ui.label(RichText::new(format!("实例（{}）", self.instances.len())).size(20.0).strong().color(TEXT));
            ui.with_layout(Layout::right_to_left(Align::Center), |ui| { if ui.add(Self::small_btn("刷新")).clicked() { self.reload(); } });
        });
        ui.label(RichText::new("原生 Rust 列表：读取 versions/*.json 与 quartzcraft.json；世界、模组由 breeze-core 解析。").size(12.0).color(TEXT3));
        ui.add_space(10.0);
        ScrollArea::vertical().auto_shrink([false, false]).show(ui, |ui| {
            for inst in self.instances.clone() {
                let is_sel = inst.name == self.selected;
                Frame::new().fill(SURFACE).stroke(Stroke::new(if is_sel { 1.5 } else { 1.0 }, if is_sel { ACCENT } else { BORDER })).corner_radius(CornerRadius::same(14)).inner_margin(Margin::same(14)).show(ui, |ui| {
                    ui.set_min_width(ui.available_width());
                    ui.horizontal(|ui| {
                        let icon = Frame::new().fill(ACCENT_SOFT).corner_radius(CornerRadius::same(11)).inner_margin(Margin::same(9)).show(ui, |ui| ui.label(RichText::new(if inst.loaders == "Fabric" { "F" } else if inst.loaders == "原版" { "原" } else { "L" }).size(18.0).strong().color(ACCENT)));
                        let _ = icon;
                        ui.vertical(|ui| {
                            ui.horizontal(|ui| {
                                ui.label(RichText::new(&inst.display_name).size(15.0).strong().color(TEXT));
                                if is_sel { ui.label(RichText::new("当前").size(10.0).color(ACCENT)); }
                                ui.label(RichText::new(inst.loaders.clone()).size(10.5).color(TEXT2));
                            });
                            ui.label(RichText::new(format!("{} · {} · {}", inst.version_id, fmt_bytes(inst.size_bytes), inst.version_dir.to_string_lossy())).size(11.0).color(TEXT2));
                        });
                        ui.with_layout(Layout::right_to_left(Align::Center), |ui| {
                            if ui.add(Self::small_btn("打开目录")).clicked() { open_folder(&inst.version_dir); }
                            if ui.add(Self::small_btn("模组")).clicked() { new_sel = Some(inst.name.clone()); goto = Some(Page::Mods); }
                            if ui.add(Self::small_btn("世界")).clicked() { new_sel = Some(inst.name.clone()); goto = Some(Page::Worlds); }
                            if ui.add(Self::small_btn("设为当前")).clicked() { new_sel = Some(inst.name.clone()); }
                        });
                    });
                });
                ui.add_space(8.0);
            }
        });
        if let Some(n) = new_sel { if self.selected != n { self.selected = n; self.reload_selected(); } }
        if let Some(p) = goto { self.page = p; ctx.request_repaint(); }
    }

    fn page_header(&self, ui: &mut egui::Ui, title: &str, sub: &str) -> bool {
        let mut refresh = false;
        ui.horizontal(|ui| {
            ui.vertical(|ui| { ui.label(RichText::new(title).size(20.0).strong().color(TEXT)); ui.label(RichText::new(sub).size(12.0).color(TEXT3)); });
            ui.with_layout(Layout::right_to_left(Align::Center), |ui| {
                if ui.add(Self::small_btn("刷新")).clicked() { refresh = true; }
                ui.label(RichText::new(format!("当前实例：{}", if self.selected.is_empty() { "—" } else { &self.selected })).size(12.0).color(TEXT2));
            });
        });
        ui.add_space(10.0);
        refresh
    }

    fn show_worlds(&mut self, ui: &mut egui::Ui) {
        if self.page_header(ui, &format!("世界（{}）", self.worlds.len()), "breeze-core::scan_worlds_json：解压 level.dat → NBT 解析 + 目录大小，全部在 Rust 中完成") { self.reload_selected(); }
        ScrollArea::vertical().auto_shrink([false, false]).show(ui, |ui| {
            for w in self.worlds.clone() {
                let name = w.get("name").and_then(|x| x.as_str()).unwrap_or("?").to_string();
                let folder = w.get("folder").and_then(|x| x.as_str()).unwrap_or("").to_string();
                let ver = w.get("version").and_then(|x| x.as_str()).unwrap_or("—").to_string();
                let gm = w.get("gameMode").and_then(|x| x.as_str()).unwrap_or("—").to_string();
                let df = w.get("difficulty").and_then(|x| x.as_str()).unwrap_or("—").to_string();
                let seed = w.get("seed").and_then(|x| x.as_i64()).unwrap_or(0);
                let size = w.get("sizeBytes").and_then(|x| x.as_u64()).unwrap_or(0);
                let last = w.get("lastPlayedUnix").and_then(|x| x.as_i64()).unwrap_or(0);
                let hardcore = w.get("hardcore").and_then(|x| x.as_bool()).unwrap_or(false);
                let path = w.get("path").and_then(|x| x.as_str()).unwrap_or("").to_string();
                Frame::new().fill(SURFACE).stroke(Stroke::new(1.0, BORDER)).corner_radius(CornerRadius::same(12)).inner_margin(Margin::same(12)).show(ui, |ui| {
                    ui.set_min_width(ui.available_width());
                    ui.horizontal(|ui| {
                        ui.vertical(|ui| {
                            ui.horizontal(|ui| {
                                ui.label(RichText::new(&name).size(14.0).strong().color(TEXT));
                                if hardcore { ui.label(RichText::new("极限").size(10.0).color(DANGER)); }
                                ui.label(RichText::new(format!("{} · {} · {} · {}", folder, ver, gm, df)).size(11.0).color(TEXT2));
                            });
                            ui.label(RichText::new(format!("种子 {} · {} · 最后游玩 {} · {}", seed, fmt_bytes(size), fmt_unix_ms(last), path)).size(11.0).color(TEXT2));
                        });
                        ui.with_layout(Layout::right_to_left(Align::Center), |ui| { if ui.add(Self::small_btn("打开目录")).clicked() { open_folder(Path::new(&path)); } });
                    });
                });
                ui.add_space(6.0);
            }
        });
    }

    fn show_mods(&mut self, ui: &mut egui::Ui) {
        if self.page_header(ui, &format!("模组（{}）", self.mods.len()), "breeze-core::scan_mods_json：纯 Rust 解析 ZIP + Fabric / Quilt / Forge / NeoForge / mcmod.info 元数据") { self.reload_selected(); }
        // 依赖检查
        let enabled: Vec<&Value> = self.mods.iter().filter(|m| m.get("enabled").and_then(|x| x.as_bool()).unwrap_or(false) && m.get("hasMeta").and_then(|x| x.as_bool()).unwrap_or(false)).collect();
        let mut provided: HashSet<String> = HashSet::new();
        for m in &enabled {
            if let Some(id) = m.get("id").and_then(|x| x.as_str()) { provided.insert(id.to_lowercase()); }
            if let Some(arr) = m.get("provides").and_then(|x| x.as_array()) { for p in arr { if let Some(s) = p.as_str() { provided.insert(s.to_lowercase()); } } }
        }
        let fab = provided.contains("fabric-api") || provided.contains("fabric");
        let virt = |id: &str| -> bool {
            let s = id.to_lowercase();
            (fab && (s.starts_with("fabric-") || s.starts_with("quilt-"))) || s == "mixinextras" || s == "mixinextras-fabric" || s == "fabricloader" || (s == "xaerolib" && (provided.contains("xaeroworldmap") || provided.contains("xaerominimap"))) || (s.ends_with("_protocol") && provided.contains("worldedit"))
        };
        let mut missing: Vec<(String, Vec<String>)> = Vec::new();
        for m in &enabled {
            let mut need = Vec::new();
            if let Some(deps) = m.get("dependencies").and_then(|x| x.as_array()) {
                for d in deps {
                    if !d.get("mandatory").and_then(|x| x.as_bool()).unwrap_or(false) { continue; }
                    let Some(id) = d.get("id").and_then(|x| x.as_str()) else { continue };
                    if !provided.contains(&id.to_lowercase()) && !virt(id) { need.push(id.to_string()); }
                }
            }
            if !need.is_empty() { missing.push((m.get("name").or_else(|| m.get("file")).and_then(|x| x.as_str()).unwrap_or("?").to_string(), need)); }
        }
        let health_fill = if missing.is_empty() { Color32::from_rgb(244, 252, 246) } else { Color32::from_rgb(255, 249, 238) };
        Frame::new().fill(health_fill).stroke(Stroke::new(1.0, if missing.is_empty() { Color32::from_rgb(190, 232, 200) } else { Color32::from_rgb(245, 210, 150) })).corner_radius(CornerRadius::same(10)).inner_margin(Margin::same(10)).show(ui, |ui| {
            ui.set_min_width(ui.available_width());
            if missing.is_empty() {
                ui.label(RichText::new(format!("依赖检查：已解析 {} 个启用模组的元数据与 provides，没有发现缺少的必需前置。", enabled.len())).size(12.0).color(OK));
            } else {
                ui.label(RichText::new(format!("依赖检查：{} 个模组声明的必需前置可能缺失", missing.len())).size(12.0).color(WARN));
                for (name, need) in &missing { ui.label(RichText::new(format!("  · {} 需要 {}", name, need.join("、"))).size(11.5).color(TEXT)); }
            }
        });
        ui.add_space(8.0);
        ScrollArea::vertical().auto_shrink([false, false]).show(ui, |ui| {
            for m in self.mods.clone() {
                let file = m.get("file").and_then(|x| x.as_str()).unwrap_or("").to_string();
                let has_meta = m.get("hasMeta").and_then(|x| x.as_bool()).unwrap_or(false);
                let enabled = m.get("enabled").and_then(|x| x.as_bool()).unwrap_or(false);
                if !has_meta {
                    ui.horizontal(|ui| { ui.label(RichText::new(format!("{} （未识别的 mod 元数据）", file)).size(12.0).color(TEXT2)); });
                    continue;
                }
                let name = m.get("name").and_then(|x| x.as_str()).unwrap_or(&file).to_string();
                let ver = m.get("version").and_then(|x| x.as_str()).unwrap_or("").to_string();
                let loader = m.get("loader").and_then(|x| x.as_str()).unwrap_or("").to_string();
                let authors = m.get("authors").and_then(|x| x.as_array()).map(|a| a.iter().filter_map(|x| x.as_str()).collect::<Vec<_>>().join("、")).unwrap_or_default();
                let desc = m.get("description").and_then(|x| x.as_str()).unwrap_or("").replace('\n', " ");
                Frame::new().fill(SURFACE).stroke(Stroke::new(1.0, BORDER)).corner_radius(CornerRadius::same(11)).inner_margin(Margin::same(10)).show(ui, |ui| {
                    ui.set_min_width(ui.available_width());
                    ui.horizontal_wrapped(|ui| {
                        ui.label(RichText::new(&name).size(13.5).strong().color(TEXT));
                        if !ver.is_empty() { ui.label(RichText::new(format!("v{}", ver)).size(10.5).color(TEXT2)); }
                        ui.label(RichText::new(format!("[{}]", loader)).size(10.5).color(ACCENT));
                        if !authors.is_empty() { ui.label(RichText::new(format!("by {}", authors)).size(10.5).color(TEXT3)); }
                        if !enabled { ui.label(RichText::new("已禁用").size(10.5).color(WARN)); }
                    });
                    ui.label(RichText::new(format!("{} · {}", file, if desc.is_empty() { "（无说明）".to_string() } else { desc.chars().take(150).collect::<String>() })).size(11.0).color(TEXT2));
                });
                ui.add_space(4.0);
            }
        });
    }

    fn show_servers(&mut self, ui: &mut egui::Ui) {
        let mut refresh = self.page_header(ui, &format!("服务器（{}）", self.servers.len()), "breeze-core::read_servers_json 读列表，breeze_server_ping 做 DNS SRV + IPv4 优先 + 硬超时 8s 的 SLP 握手");
        if ui.add(Self::small_btn("重新探测全部")).clicked() || refresh { refresh = true; }
        if refresh { self.reload_selected(); }
        ui.add_space(8.0);
        ScrollArea::vertical().auto_shrink([false, false]).show(ui, |ui| {
            for s in self.servers.clone() {
                let name = s.get("name").and_then(|x| x.as_str()).unwrap_or("Minecraft 服务器").to_string();
                let ip = s.get("ip").and_then(|x| x.as_str()).unwrap_or("").to_string();
                Frame::new().fill(SURFACE).stroke(Stroke::new(1.0, BORDER)).corner_radius(CornerRadius::same(12)).inner_margin(Margin::same(12)).show(ui, |ui| {
                    ui.set_min_width(ui.available_width());
                    ui.horizontal(|ui| {
                        ui.vertical(|ui| {
                            ui.label(RichText::new(format!("{}  ·  {}", name, ip)).size(14.0).strong().color(TEXT));
                            match self.pings.get(&ip) {
                                None => { ui.label(RichText::new("正在检测…").size(11.5).color(TEXT3)); }
                                Some(v) if v.get("ok").and_then(|x| x.as_bool()).unwrap_or(false) => {
                                    let online = v.get("online").and_then(|x| x.as_i64()).unwrap_or(0);
                                    let max = v.get("max").and_then(|x| x.as_i64()).unwrap_or(0);
                                    let ms = v.get("latencyMs").and_then(|x| x.as_i64()).unwrap_or(0);
                                    let srv = v.get("srv").and_then(|x| x.as_bool()).unwrap_or(false);
                                    let ver = v.get("version").and_then(|x| x.as_str()).unwrap_or("");
                                    let host = v.get("resolvedHost").and_then(|x| x.as_str()).unwrap_or("");
                                    let port = v.get("resolvedPort").and_then(|x| x.as_i64()).unwrap_or(0);
                                    ui.label(RichText::new(format!("开服 · 在线 {}/{} · {} ms · {} {}{}", online, max, ms, ver, if srv { format!(" · SRV → {}:{}", host, port) } else { String::new() }, "")).size(11.5).color(OK));
                                    let motd = v.get("motd").and_then(|x| x.as_str()).unwrap_or("");
                                    if !motd.is_empty() { ui.label(RichText::new(motd.replace('\n', " ").chars().take(160).collect::<String>()).size(11.0).color(TEXT2)); }
                                }
                                Some(v) => { let err = v.get("error").and_then(|x| x.as_str()).unwrap_or("连接失败"); ui.label(RichText::new(format!("无法连接 · {}", err)).size(11.5).color(WARN)); }
                            }
                        });
                    });
                });
                ui.add_space(6.0);
            }
        });
    }

    fn show_settings(&mut self, ui: &mut egui::Ui) {
        let mut refresh = false;
        ui.label(RichText::new("设置 / 状态").size(20.0).strong().color(TEXT));
        ui.label(RichText::new("原生 Rust 界面下的只读状态（完整设置编辑仍在迁移中）；修改 settings.json 后点刷新。").size(12.0).color(TEXT3));
        ui.add_space(10.0);
        if ui.add(Self::small_btn("刷新")).clicked() { refresh = true; }
        if refresh { self.reload(); }
        ui.add_space(8.0);
        ScrollArea::vertical().auto_shrink([false, false]).show(ui, |ui| {
            self.card(ui, "概览", "设", |ui| {
                ui.label(format!("当前实例：{}", self.selected));
                ui.label(format!("最大内存：{} MB", self.settings.get("maxMemoryMb").and_then(|x| x.as_i64()).unwrap_or(0)));
                ui.label(format!("主题：{} · 强调色：{}", self.settings.get("theme").and_then(|x| x.as_str()).unwrap_or("light"), self.settings.get("accentColor").and_then(|x| x.as_str()).unwrap_or("")));
                ui.label(format!("助手提供方：{}", self.settings.get("assistantProvider").and_then(|x| x.as_str()).unwrap_or("local")));
                ui.label(RichText::new(&self.refresh_note).size(11.5).color(TEXT3));
            });
            ui.add_space(10.0);
            self.card(ui, "游戏目录", "目", |ui| {
                if let Some(a) = self.settings.get("gameDirs").and_then(|x| x.as_array()) {
                    for g in a { ui.label(RichText::new(g.as_str().unwrap_or("")).size(12.0).color(TEXT2)); }
                }
            });
            ui.add_space(10.0);
            self.card(ui, "当前实例列表（Rust 原生发现）", "列", |ui| {
                for i in &self.instances { ui.label(format!("{} · {} · {}", i.display_name, i.version_id, i.loaders)); }
            });
        });
    }

    fn show_about(&mut self, ui: &mut egui::Ui) {
        ScrollArea::vertical().auto_shrink([false, false]).show(ui, |ui| {
            ui.label(RichText::new("关于 Breeze Native").size(20.0).strong().color(TEXT));
            ui.label(RichText::new("Breeze Launcher 的原生 Rust 界面版本：彻底脱离 Avalonia、Tauri、WebView 与 C# 宿主。").size(12.5).color(TEXT3));
            ui.add_space(10.0);
            self.card(ui, "技术栈", "栈", |ui| {
                ui.label("UI 框架：eframe 0.31 + egui（原生 winit 窗口 / 事件循环）");
                ui.label("渲染后端：glow → OpenGL（GPU 硬件渲染，不是 WebView / WebGPU / wgpu）");
                ui.label("原生核心：breeze-core（Rust）——世界扫描、servers.dat、模组元数据、服务器 SRV+SLP、选区分析、投影解析、启动参数展开");
                ui.label(format!("版本：{}（native）", env!("CARGO_PKG_VERSION")));
            });
            ui.add_space(10.0);
            self.card(ui, "数据目录 / 文件", "档", |ui| {
                ui.label(RichText::new(self.data_dir.to_string_lossy()).size(12.0).color(TEXT2));
                ui.horizontal(|ui| {
                    if ui.add(Self::small_btn("打开数据目录")).clicked() { open_folder(&self.data_dir); }
                    if ui.add(Self::small_btn("打开日志目录")).clicked() { open_folder(&self.data_dir.join("logs")); }
                });
            });
            ui.add_space(10.0);
            self.card(ui, "能力状态（如实）", "实", |ui| {
                for line in [
                    "已迁移到原生 Rust 界面：首页（最近游玩 / 游戏日历 / 固定世界 / 固定服务器）、实例、世界、模组（含依赖检查）、服务器探测、设置只读状态、关于。",
                    "复用 breeze-core 的 Rust 实现：scan_worlds / read_servers / scan_mods / ping(SRV+SLP) / area_analyze / projection_load / expand_arguments。",
                    "尚未迁移到原生界面的页面：种子地图 3D 漫游、区块编辑（Java 引擎）、投影预览、联机、皮肤、文件编辑器、Breez Agent、账号管理、新闻。这些页面目前仍在旧的 C# + WebView 版本（BreezeLauncher.exe）里可用；本原生版本不包含它们。",
                ] { ui.label(RichText::new(line).size(12.0).color(TEXT2)); }
            });
        });
    }
}

impl eframe::App for App {
    fn update(&mut self, ctx: &egui::Context, _frame: &mut eframe::Frame) {
        // 收服务器探测结果
        let mut got = Vec::new();
        if let Some(rx) = &self.ping_rx {
            while let Ok(item) = rx.try_recv() { got.push(item); }
        }
        for (ip, v) in got { self.pending_pings.remove(&ip); self.pings.insert(ip, v); }
        if !self.pending_pings.is_empty() { ctx.request_repaint_after(Duration::from_millis(300)); }
        if self.last_ping.elapsed() > Duration::from_secs(25) && self.pending_pings.is_empty() && !self.servers.is_empty() { self.start_pings(); }

        self.show_topbar(ctx);
        self.show_rail(ctx);
        let central = Frame::new().fill(BG).inner_margin(Margin::symmetric(20, 16));
        egui::CentralPanel::default().frame(central).show(ctx, |ui| {
            match self.page {
                Page::Home => self.show_home(ui, ctx),
                Page::Instances => self.show_instances(ui, ctx),
                Page::Worlds => self.show_worlds(ui),
                Page::Mods => self.show_mods(ui),
                Page::Servers => self.show_servers(ui),
                Page::Settings => self.show_settings(ui),
                Page::About => self.show_about(ui),
            }
        });
    }
}

fn data_dir() -> PathBuf {
    if let Ok(p) = std::env::var("QC_NATIVE_DATA_DIR") { return PathBuf::from(p); }
    let exe = std::env::current_exe().unwrap_or_default();
    let exe_dir = exe.parent().map(|p| p.to_path_buf()).unwrap_or_else(|| PathBuf::from("."));
    for c in [exe_dir.join("Breeze Data"), exe_dir.join("QuartzcraftData"), PathBuf::from("Breeze Data")] {
        if c.exists() { return c; }
    }
    if let Ok(ad) = std::env::var("APPDATA") {
        let c = PathBuf::from(ad).join("BreezeLauncher");
        if c.exists() { return c; }
    }
    let d = exe_dir.join("Breeze Data");
    let _ = fs::create_dir_all(&d);
    d
}

fn main() -> eframe::Result<()> {
    // 应用图标：用启动器自己的 breeze-256.png 生成原生窗口图标（任务栏 / Alt-Tab）
    let icon = image::load_from_memory(include_bytes!("../../../src/Quartzcraft/Assets/breeze-256.png"))
        .ok()
        .map(|img| {
            let rgba = img.to_rgba8();
            egui::IconData { rgba: rgba.as_raw().clone(), width: rgba.width(), height: rgba.height() }
        });
    let mut viewport = egui::ViewportBuilder::default().with_inner_size([1240.0, 800.0]).with_min_inner_size([980.0, 640.0]).with_decorations(false).with_app_id("BreezeLauncher");
    if let Some(ic) = icon { viewport = viewport.with_icon(ic); }
    let options = eframe::NativeOptions {
        viewport,
        ..Default::default()
    };
    eframe::run_native("Breeze Launcher (Native Rust)", options, Box::new(|cc| Ok(Box::new(App::new(cc)))))
}
