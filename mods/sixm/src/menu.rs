//! The first-launch welcome and server browser: a panel listing servers, with their
//! names in large text. It opens by itself once the world is up and the game
//! is in no server, and **F7** (pad: RB + d-pad up) opens or closes it.
//! **Up/Down** choose, **Enter** (A) joins, **M** (Y) switches mode when asked, **R** (X) reads the list again,
//! **Esc** (B) closes it. While it is open the game gets no keys.
//! `no-browser.txt` in the mod's data folder keeps it from opening by itself.

use std::path::{Path, PathBuf};
use std::sync::Mutex;
use std::time::{Duration, Instant, SystemTime, UNIX_EPOCH};

use larp_mod_api::{Band, Mod, Panel, Surface, Tone, game, vk};
use larp_net::{flags, list::Listed};

use crate::{browse, console, keys, net, story, world};

const COLUMNS: u16 = 52;
/// Servers on a page.
const PAGE: usize = 5;
/// Characters of a name in large text (twice the width).
const NAME: usize = 26;
const REFRESH: Duration = Duration::from_secs(15);
/// How long a join may take before it is given up.
const JOIN_WAIT: Duration = Duration::from_secs(15);
const SETUP_TAG: &str = "first-join-v1";
const NAME_HINT: &str = "3–16 个字符：支持字母、数字、空格、_ 或 -。";
const NAME_INVALID: &str = "首尾需为字母或数字，不能包含连续两个空格。";
const RULES: [&str; 3] = [
    "尊重其他玩家，不骚扰、不恶意捣乱。",
    "不作弊、不利用漏洞。",
    "遵守你所进房间自己贴出的规矩。",
];

pub fn basic_rules() -> String {
    format!(
        "SixM 基本守则；也请遵守你所在服务器的规矩。\n{}",
        RULES.join("\n")
    )
}

fn named_join(server: &Listed) -> bool {
    server.listing.tags.iter().any(|tag| tag == SETUP_TAG)
}

pub(crate) fn unset_name(name: &str) -> bool {
    let name = name.trim();
    name.is_empty()
        || ["player", "unnamed"]
            .iter()
            .any(|n| name.eq_ignore_ascii_case(n))
}

fn valid_name(name: &str) -> bool {
    let s = name.as_bytes();
    (3..=16).contains(&s.len())
        && s.first().is_some_and(u8::is_ascii_alphanumeric)
        && s.last().is_some_and(u8::is_ascii_alphanumeric)
        && s.iter()
            .all(|c| c.is_ascii_alphanumeric() || matches!(c, b' ' | b'_' | b'-'))
        && !s.windows(2).any(|w| w == b"  ")
        && !unset_name(name)
}

fn name_refusal(reason: &str) -> Option<&'static str> {
    if reason.starts_with("Character name taken:") {
        Some("这个名字已经有人用了，换一个试试。")
    } else if reason.starts_with("Character name required:") {
        Some("请起一个有效、不是默认值的角色名。")
    } else {
        None
    }
}

#[derive(Clone)]
struct Join {
    server: Listed,
    since: Instant,
}

#[derive(Clone, Debug, PartialEq, Eq)]
struct RecentRoom {
    addr: String,
    name: String,
    has_password: bool,
    last_used: u64,
}

impl RecentRoom {
    fn to_json(&self) -> serde_json::Value {
        serde_json::json!({
            "addr": self.addr,
            "name": self.name,
            "has_password": self.has_password,
            "last_used": self.last_used,
        })
    }

    fn from_json(v: &serde_json::Value) -> Option<Self> {
        let addr = v.get("addr")?.as_str()?.trim().to_owned();
        if addr.is_empty() {
            return None;
        }
        Some(Self {
            addr: addr.clone(),
            name: v
                .get("name")
                .and_then(|x| x.as_str())
                .unwrap_or(&addr)
                .to_owned(),
            has_password: v
                .get("has_password")
                .and_then(|x| x.as_bool())
                .unwrap_or(false),
            last_used: v.get("last_used").and_then(|x| x.as_u64()).unwrap_or(0),
        })
    }
}

const RECENT_FILE: &str = "recent-rooms.json";
const RECENT_MAX: usize = 12;
const BOOKMARKS_FILE: &str = "bookmarks.json";
const BOOKMARKS_MAX: usize = 24;
const TOGGLE_DEBOUNCE: Duration = Duration::from_millis(250);

#[derive(Clone, Debug, PartialEq)]
struct Bookmark {
    name: String,
    x: f32,
    y: f32,
    z: f32,
}

impl Bookmark {
    fn to_json(&self) -> serde_json::Value {
        serde_json::json!({
            "name": self.name,
            "x": (self.x * 10.0).round() / 10.0,
            "y": (self.y * 10.0).round() / 10.0,
            "z": (self.z * 10.0).round() / 10.0,
        })
    }

    fn from_json(v: &serde_json::Value) -> Option<Self> {
        let name = v.get("name")?.as_str()?.trim().to_owned();
        if name.is_empty() {
            return None;
        }
        let x = v.get("x")?.as_f64()? as f32;
        let y = v.get("y")?.as_f64()? as f32;
        let z = v.get("z")?.as_f64()? as f32;
        if !(x.is_finite() && y.is_finite() && z.is_finite()) {
            return None;
        }
        Some(Self { name, x, y, z })
    }
}

fn epoch_secs() -> u64 {
    SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map_or(0, |d| d.as_secs())
}

fn recent_path(m: &Mod) -> PathBuf {
    m.data_dir().join(RECENT_FILE)
}

fn bookmarks_path(m: &Mod) -> PathBuf {
    m.data_dir().join(BOOKMARKS_FILE)
}

fn save_json_atomic(path: &Path, val: &serde_json::Value) {
    if let Some(dir) = path.parent() {
        let _ = std::fs::create_dir_all(dir);
    }
    if let Ok(bytes) = serde_json::to_vec_pretty(val) {
        let tmp = path.with_extension(format!("tmp-{}", std::process::id()));
        if std::fs::write(&tmp, &bytes).is_ok() {
            if std::fs::rename(&tmp, path).is_err() {
                let _ = std::fs::remove_file(&tmp);
                let _ = std::fs::write(path, &bytes);
            }
        }
    }
}

fn load_recent_at(path: &Path) -> Vec<RecentRoom> {
    std::fs::read(path)
        .ok()
        .filter(|b| b.len() <= 32 * 1024)
        .and_then(|b| serde_json::from_slice::<serde_json::Value>(&b).ok())
        .and_then(|v| {
            v.as_array()
                .map(|arr| arr.iter().filter_map(RecentRoom::from_json).collect())
        })
        .unwrap_or_default()
}

fn save_recent_at(path: &Path, rows: &[RecentRoom]) {
    let arr: Vec<serde_json::Value> = rows.iter().map(RecentRoom::to_json).collect();
    save_json_atomic(path, &serde_json::Value::Array(arr));
}

fn load_bookmarks_at(path: &Path) -> Vec<Bookmark> {
    std::fs::read(path)
        .ok()
        .filter(|b| b.len() <= 64 * 1024)
        .and_then(|b| serde_json::from_slice::<serde_json::Value>(&b).ok())
        .and_then(|v| {
            v.as_array()
                .map(|arr| arr.iter().filter_map(Bookmark::from_json).collect())
        })
        .unwrap_or_default()
}

fn save_bookmarks_at(path: &Path, rows: &[Bookmark]) {
    let arr: Vec<serde_json::Value> = rows.iter().map(Bookmark::to_json).collect();
    save_json_atomic(path, &serde_json::Value::Array(arr));
}

fn save_bookmark_at(path: &Path, name: &str, x: f32, y: f32, z: f32) -> Vec<Bookmark> {
    let clean: String = name.trim().chars().take(28).collect();
    let mut rows = load_bookmarks_at(path);
    let final_name = if clean.is_empty() {
        format!("地标 #{}", rows.len() + 1)
    } else {
        clean
    };
    rows.retain(|r| !r.name.eq_ignore_ascii_case(&final_name));
    rows.insert(0, Bookmark { name: final_name, x, y, z });
    rows.truncate(BOOKMARKS_MAX);
    save_bookmarks_at(path, &rows);
    rows
}

fn remove_bookmark_at(path: &Path, name: &str) -> Vec<Bookmark> {
    let key = name.trim();
    let mut rows = load_bookmarks_at(path);
    let before = rows.len();
    rows.retain(|r| !r.name.eq_ignore_ascii_case(key));
    if rows.len() != before {
        save_bookmarks_at(path, &rows);
    }
    rows
}

fn record_recent_at(path: &Path, addr: &str, name: &str, has_password: bool, now: u64) {
    let addr = addr.trim();
    if addr.is_empty() {
        return;
    }
    let clean_name = if name.trim().is_empty() { addr } else { name.trim() };
    let mut rows = load_recent_at(path);
    rows.retain(|r| !r.addr.eq_ignore_ascii_case(addr));
    rows.insert(
        0,
        RecentRoom {
            addr: addr.to_owned(),
            name: clean_name.chars().take(48).collect(),
            has_password,
            last_used: now,
        },
    );
    rows.truncate(RECENT_MAX);
    save_recent_at(path, &rows);
}

fn remove_recent_at(path: &Path, addr: &str) {
    let addr = addr.trim();
    if addr.is_empty() {
        return;
    }
    let mut rows = load_recent_at(path);
    let before = rows.len();
    rows.retain(|r| !r.addr.eq_ignore_ascii_case(addr));
    if rows.len() != before {
        save_recent_at(path, &rows);
    }
}

fn record_recent(m: &Mod, addr: &str, name: &str, has_password: bool) {
    record_recent_at(&recent_path(m), addr, name, has_password, epoch_secs());
}

fn percent_decode_simple(s: &str) -> String {
    let bytes = s.as_bytes();
    let mut out = Vec::with_capacity(bytes.len());
    let mut i = 0;
    while i < bytes.len() {
        if bytes[i] == b'%'
            && i + 2 < bytes.len()
            && let Ok(hex) = std::str::from_utf8(&bytes[i + 1..i + 3])
            && let Ok(b) = u8::from_str_radix(hex, 16)
        {
            out.push(b);
            i += 3;
            continue;
        }
        out.push(if bytes[i] == b'+' { b' ' } else { bytes[i] });
        i += 1;
    }
    String::from_utf8_lossy(&out).into_owned()
}

fn is_multipath_input(raw: &str) -> bool {
    let low = raw.trim().to_ascii_lowercase();
    low.contains("sixm://p2p/")
        || low.contains("lcet1-")
        || (low.contains("sixm://") && (low.contains("et=") || low.contains("lan=")))
}

fn is_pure_p2p_input(raw: &str) -> bool {
    let low = raw.trim().to_ascii_lowercase();
    low.contains("sixm://p2p/") || low.contains("lcet1-")
}

/// 尝试通过本机 `SixM-Pro-Client` 桥接端口解析统一多路/P2P 链接，激活智能无感热切代理。
pub(crate) fn resolve_via_pro_bridge_on(
    raw: &str,
    pw_field: &str,
    bridge_port: u16,
) -> Result<Option<(String, Option<String>, String)>, String> {
    if !is_multipath_input(raw) {
        return Ok(None);
    }
    use std::io::{BufRead, BufReader, Write};
    use std::net::{SocketAddr, TcpStream};

    let sa: SocketAddr = format!("127.0.0.1:{bridge_port}")
        .parse()
        .map_err(|e| format!("{e}"))?;
    let Ok(mut stream) = TcpStream::connect_timeout(&sa, Duration::from_millis(260)) else {
        if is_pure_p2p_input(raw) {
            return Err("纯 P2P 专属链接需要先打开后台的 SixM-Pro-Client".into());
        }
        return Ok(None);
    };
    let _ = stream.set_read_timeout(Some(Duration::from_secs(12)));
    let _ = stream.set_write_timeout(Some(Duration::from_secs(3)));

    let req = serde_json::json!({
        "cmd": "resolve",
        "raw": raw.trim(),
        "password": pw_field.trim(),
    });
    if writeln!(stream, "{req}").is_err() || stream.flush().is_err() {
        if is_pure_p2p_input(raw) {
            return Err("向 SixM-Pro-Client 请求 P2P 桥接失败".into());
        }
        return Ok(None);
    }
    let mut line = String::new();
    let mut reader = BufReader::new(stream);
    if reader.read_line(&mut line).is_err() || line.trim().is_empty() {
        if is_pure_p2p_input(raw) {
            return Err("SixM-Pro-Client 未返回 P2P 代理地址".into());
        }
        return Ok(None);
    }
    let v: serde_json::Value = match serde_json::from_str(line.trim()) {
        Ok(v) => v,
        Err(_) => return Ok(None),
    };
    if v["ok"].as_bool() == Some(true)
        && let Some(addr) = v["addr"].as_str()
    {
        let pw = v["password"]
            .as_str()
            .map(str::trim)
            .filter(|s| !s.is_empty())
            .map(str::to_owned);
        let note = v["note"]
            .as_str()
            .unwrap_or("已接入 SixM Pro 智能多路代理")
            .to_string();
        return Ok(Some((addr.to_string(), pw, note)));
    }
    if let Some(err) = v["error"].as_str() {
        return Err(err.to_string());
    }
    Ok(None)
}

/// 规范化游戏内直连输入框的房间地址/指令（支持 `ip:port`、`connect ...`、`join ...`、`sixm://join/...`、纯端口）。
pub(crate) fn normalize_direct_target(
    raw: &str,
    pw_field: &str,
) -> Result<(String, Option<String>), String> {
    let line = raw
        .lines()
        .map(str::trim)
        .find(|l| !l.is_empty())
        .unwrap_or("")
        .trim_matches(|c| matches!(c, '`' | '"' | '\''))
        .trim();
    if line.is_empty() {
        return Err("请输入房间地址或 connect / sixm:// 指令".into());
    }
    let mut body = line;
    for prefix in ["/connect", "connect", "/join", "join"] {
        if body.len() > prefix.len() && body[..prefix.len()].eq_ignore_ascii_case(prefix) {
            let rest = &body[prefix.len()..];
            if rest.starts_with(char::is_whitespace) {
                body = rest.trim();
                break;
            }
        }
    }
    let mut parts = body.splitn(2, char::is_whitespace);
    let raw_target = parts
        .next()
        .unwrap_or("")
        .trim_matches(|c| matches!(c, '`' | '"' | '\''))
        .trim();
    let inline_pw = parts.next().map(str::trim).filter(|s| !s.is_empty());

    let mut target = raw_target;
    if target.len() >= 12 && target[..12].eq_ignore_ascii_case("sixm://join/") {
        target = &target[12..];
    } else if target.len() >= 7 && target[..7].eq_ignore_ascii_case("sixm://") {
        target = &target[7..];
    }
    let mut query_pw: Option<String> = None;
    if let Some((before_q, query)) = target.split_once('?') {
        for pair in query.split('&') {
            if let Some((k, v)) = pair.split_once('=')
                && (k.eq_ignore_ascii_case("pw") || k.eq_ignore_ascii_case("password"))
            {
                let dec = percent_decode_simple(v);
                if !dec.is_empty() {
                    query_pw = Some(dec);
                }
            }
        }
        target = before_q;
    }
    target = target.trim_end_matches('/').trim();
    if target.is_empty() || target.chars().any(char::is_control) {
        return Err("房间地址格式不正确".into());
    }

    let addr = if let Some(port_s) = target.strip_prefix(':') {
        let port: u16 = port_s
            .parse()
            .ok()
            .filter(|&p| p > 0)
            .ok_or_else(|| "端口号无效（1–65535）".to_owned())?;
        format!("127.0.0.1:{port}")
    } else if target.bytes().all(|b| b.is_ascii_digit()) {
        let port: u16 = target
            .parse()
            .ok()
            .filter(|&p| p > 0)
            .ok_or_else(|| "端口号无效（1–65535）".to_owned())?;
        format!("127.0.0.1:{port}")
    } else if target.starts_with('[') {
        if let Some(end_bracket) = target.find(']') {
            let host = &target[..=end_bracket];
            let tail = &target[end_bracket + 1..];
            if tail.is_empty() {
                format!("{host}:30120")
            } else if let Some(port_s) = tail.strip_prefix(':') {
                let port: u16 = port_s
                    .parse()
                    .ok()
                    .filter(|&p| p > 0)
                    .ok_or_else(|| "端口号无效（1–65535）".to_owned())?;
                format!("{host}:{port}")
            } else {
                return Err("IPv6 地址端口格式不正确".into());
            }
        } else {
            return Err("IPv6 地址缺少 ]".into());
        }
    } else if let Some((host, port_s)) = target.rsplit_once(':') {
        let host = host.trim();
        if host.is_empty() {
            return Err("服务器主机名不能为空".into());
        }
        let port: u16 = port_s
            .parse()
            .ok()
            .filter(|&p| p > 0)
            .ok_or_else(|| "端口号无效（1–65535）".to_owned())?;
        format!("{host}:{port}")
    } else {
        format!("{target}:30120")
    };

    let pw = Some(pw_field.trim())
        .filter(|s| !s.is_empty())
        .map(str::to_owned)
        .or_else(|| inline_pw.map(str::to_owned))
        .or(query_pw);
    Ok((addr, pw))
}

struct Setup {
    /// A specific server after a refusal, or none for startup setup.
    server: Option<Listed>,
    input: String,
    cursor: usize,
    note: Option<&'static str>,
}

const PINK: Tone = Tone::Rgb(255, 105, 180);
const STORY: Tone = Tone::Rgb(190, 140, 255);

#[derive(Default)]
struct State {
    open: bool,
    rebinds: bool,
    room_menu: bool,
    settings_controls: bool,
    classic: bool,
    directory_ready: bool,
    prewarm_checked: bool,
    prewarmed: bool,
    directory_opened: Option<Instant>,
    directory_retry: Option<Instant>,
    last_toggle: Option<Instant>,
    /// It has opened by itself, or must not (a server was joined first).
    offered: bool,
    /// The chosen server's key, so a new read keeps the choice.
    chosen: Option<String>,
    at: usize,
    read: Option<Instant>,
    joining: Option<Join>,
    direct_joining: Option<(String, bool, Instant)>,
    setup: Option<Setup>,
    refusal: Option<String>,
    /// The connection dropped while joining (net's Disconnected): why.
    join_error: Option<String>,
    /// A line about the last thing done.
    note: Option<(String, Tone)>,
    /// A mode switch asked for once: the server's key.
    confirm: Option<String>,
    shown: bool,
}

static STATE: Mutex<Option<State>> = Mutex::new(None);

fn with<R>(f: impl FnOnce(&mut State) -> R) -> R {
    f(STATE
        .lock()
        .unwrap_or_else(|e| e.into_inner())
        .get_or_insert_with(State::default))
}

pub fn is_open() -> bool {
    with(|s| s.open)
}

/// 始终使用中文 WebView2 NUI，不让 egui 接管大厅/控制中心页面。
pub fn drawn_with_egui() -> bool {
    false
}

pub fn wants_text() -> bool {
    with(|s| s.open && s.setup.is_some())
}

pub fn typed(text: &str) {
    with(|s| {
        if s.open
            && let Some(setup) = s.setup.as_mut()
        {
            setup.type_in(text);
        }
    });
}

impl Setup {
    fn type_in(&mut self, text: &str) {
        for ch in text.chars() {
            match ch {
                '\u{8}' if self.cursor > 0 => {
                    self.cursor -= 1;
                    self.input.remove(self.cursor);
                }
                ch if (ch.is_ascii_alphanumeric() || matches!(ch, ' ' | '_' | '-'))
                    && self.input.len() < 16 =>
                {
                    self.input.insert(self.cursor, ch);
                    self.cursor += 1;
                }
                _ => continue,
            }
            self.note = None;
        }
    }
}

impl State {
    fn forget_join(&mut self) {
        if self.joining.take().is_some() {
            self.note = None;
        }
        self.direct_joining = None;
        self.refusal = None;
        self.join_error = None;
        self.confirm = None;
    }

    fn clear_for_name_setup(&mut self) {
        self.joining = None;
        self.refusal = None;
        self.setup = Some(Setup {
            server: None,
            input: String::new(),
            cursor: 0,
            note: None,
        });
    }

    fn take_refusal(&mut self) -> Option<(Listed, String)> {
        let reason = self.refusal.take()?;
        Some((self.joining.take()?.server, reason))
    }

    fn take_direct_refusal(&mut self) -> Option<(String, String)> {
        if self.joining.is_some() || self.direct_joining.is_none() {
            return None;
        }
        let reason = self.refusal.take()?;
        let (addr, _, _) = self.direct_joining.take()?;
        Some((addr, reason))
    }

    fn take_join_error(&mut self) -> Option<(Listed, String)> {
        let reason = self.join_error.take()?;
        Some((self.joining.take()?.server, reason))
    }

    fn join_result(&mut self, connected: bool, now: Instant) -> Option<(Join, bool)> {
        let at = self.joining.as_ref()?.since;
        if connected || now.saturating_duration_since(at) >= JOIN_WAIT {
            self.joining.take().map(|join| (join, connected))
        } else {
            None
        }
    }

    fn direct_join_result(&mut self, connected: bool, now: Instant) -> Option<(String, bool, bool)> {
        let at = self.direct_joining.as_ref()?.2;
        if connected || now.saturating_duration_since(at) >= JOIN_WAIT {
            self.direct_joining
                .take()
                .map(|(addr, has_pw, _)| (addr, has_pw, connected))
        } else {
            None
        }
    }
}

pub fn forget_join() {
    with(State::forget_join);
}

// Called on the network tick: never acquire the net mutex from here.
pub fn refused(reason: &str) {
    with(|s| {
        if s.joining.is_some() || s.direct_joining.is_some() {
            s.refusal = Some(reason.to_owned());
        }
    });
}

pub fn join_dropped(reason: &str) {
    with(|s| {
        if s.joining.is_some() {
            s.join_error = Some(reason.to_owned());
        }
    });
}

pub fn join_from_console(m: &Mod, server: &Listed) -> Option<String> {
    if !named_join(server) {
        return None;
    }
    if !is_open() {
        set_open(m, true);
    }
    with(|s| s.chosen = Some(server.key.clone()));
    choose(m, server);
    Some(format!(
        "{}: close the console to continue in the server browser.",
        server.listing.name
    ))
}

/// `menu [open|close|enter]` (`enter`: as Enter in the browser).
pub fn command(m: &Mod, arg: Option<&str>) -> String {
    let open = match arg {
        Some("enter") => {
            let servers = sorted(browse::now().0, story::active(m));
            return match servers.get(with(|s| s.at)) {
                Some(server) => {
                    choose(m, server);
                    let note = with(|s| s.note.as_ref().map(|n| n.0.clone()));
                    format!(
                        "chose {}: {}",
                        server.listing.name,
                        note.unwrap_or_else(|| "joining".into())
                    )
                }
                None => "no server to choose".into(),
            };
        }
        Some("classic") => {
            set_open_for_name(m, true);
            classic(m);
            return "classic server browser open".into();
        }
        Some("open") => true,
        Some("close") => false,
        _ => !is_open(),
    };
    set_open_for_name(m, open);
    format!("server browser {}", if open { "open" } else { "closed" })
}

/// Explicit name resets work even after the startup menu has been offered.
pub(crate) fn open_character_setup(m: &Mod) {
    set_open(m, true);
    with(State::clear_for_name_setup);
}

/// Manual reopening must also show setup for a saved default name.
fn set_open_for_name(m: &Mod, open: bool) {
    if open && unset_name(&net::name(m)) {
        open_character_setup(m);
    } else {
        set_open(m, open);
    }
}

pub fn give_way_to_console(m: &Mod) {
    let (joining, asking) = with(|s| (s.joining.is_some(), s.setup.is_some()));
    let keep = joining || asking && unset_name(&net::name(m));
    if is_open() && !keep {
        set_open(m, false);
    }
}

pub fn choosing_keys() -> bool {
    false
}

pub(crate) fn rgb(tone: Tone) -> [u8; 3] {
    match tone {
        Tone::Text | Tone::Heading => [230, 230, 235],
        Tone::Dim => [150, 150, 160],
        Tone::Value => [140, 190, 255],
        Tone::Good => [120, 210, 140],
        Tone::Warn => [240, 190, 90],
        Tone::Accent => [255, 160, 60],
        Tone::Rgb(r, g, b) => [r, g, b],
    }
}

pub fn open_rebinds(m:&Mod, controls:bool) {
    set_open(m,true);
    with(|s| {s.rebinds=true;s.room_menu=false;s.settings_controls=controls;s.setup=None;s.classic=false;});
}

pub fn open_browser_from_who(m: &Mod) {
    set_open_for_name(m, true);
    with(|s| {
        s.room_menu = false;
        s.rebinds = false;
        s.last_toggle = Some(Instant::now());
    });
}

fn open_room_menu(m: &Mod) {
    crate::who::close(m);
    set_open(m, true);
    with(|s| {
        s.room_menu = true;
        s.rebinds = false;
        s.setup = None;
        s.classic = false;
        s.last_toggle = Some(Instant::now());
    });
}

fn set_open(m: &Mod, open: bool) {
    with(|s| {
        if open && !s.open {
            s.classic = false;
            s.directory_opened = Some(Instant::now());
            s.directory_retry = None;
        }
        s.open = open;
        s.last_toggle = Some(Instant::now());
        if !open {
            s.directory_ready = false;
            s.rebinds = false;
            s.room_menu = false;
            s.direct_joining = None;
        }
        s.offered = true;
        s.confirm = None;
        if !open {
            s.setup = None;
        }
        if open {
            s.read = None;
            s.note = None;
        }
    });
    if !open {
        crate::directory::close();
        hide(m);
    }
}

pub fn hide(m: &Mod) {
    if with(|s| std::mem::replace(&mut s.shown, false)) {
        m.hide_panel(Surface::Menu);
    }
}

/// The mode a split server's entry is for (`true`: story), and its name
/// without that.
fn mode(name: &str) -> (Option<bool>, &str) {
    if let Some(n) = name.strip_suffix(" (story mode)") {
        (Some(true), n)
    } else if let Some(n) = name.strip_suffix(" (free roam)") {
        (Some(false), n)
    } else {
        (None, name)
    }
}

/// Servers that can be joined first, those for the mode we are in before
/// the others (so the one highlighted at first is not a switch), then the
/// fullest.
fn sorted(mut servers: Vec<Listed>, story: bool) -> Vec<Listed> {
    servers.sort_by(|a, b| {
        let old = |s: &Listed| s.listing.version != larp_net::proto::VERSION;
        let other = |s: &Listed| mode(&s.listing.name).0.is_some_and(|wants| wants != story);
        old(a)
            .cmp(&old(b))
            .then(other(a).cmp(&other(b)))
            .then(b.listing.occupancy().cmp(&a.listing.occupancy()))
            .then(a.listing.name.cmp(&b.listing.name))
    });
    servers
}

fn cut(text: &str, most: usize) -> String {
    let ascii: String = text
        .chars()
        .map(|c| {
            if c.is_ascii() && !c.is_ascii_control() {
                c
            } else {
                '?'
            }
        })
        .collect();
    if ascii.len() <= most {
        ascii
    } else {
        format!("{}..", &ascii[..most - 2])
    }
}

const DIRECTORY_LIMIT: usize = 240;

fn directory_id(s: &Listed) -> String {
    let bytes = serde_json::to_vec(&(&s.key, &s.join, &s.listing.fingerprint, s.listing.version))
        .unwrap_or_default();
    larp_net::update::sha256_hex(&bytes)[..24].to_owned()
}
fn directory_text(s: &str, limit: usize) -> String {
    // Bound the JSON-encoded size, not just the Unicode scalar count.
    let mut used = 0;
    s.chars()
        .filter(|c| !c.is_control())
        .take_while(|c| {
            used += c.len_utf8() + usize::from(matches!(c, '\\' | '"'));
            used <= limit
        })
        .collect()
}
fn local_activity(m: &Mod, my_ped: Option<larp_mod_api::Guid>) -> &'static str {
    if crate::combat::dead() {
        return "dead";
    }
    if let Some(ped) = my_ped
        && let Some(car) = world::vehicle_of(m, ped)
    {
        return if world::seat_of(m, ped, car) == Some(-1) {
            "driver"
        } else {
            "passenger"
        };
    }
    "foot"
}

fn joaat_lower(name: &str) -> u32 {
    let mut h: u32 = 0;
    for b in name.bytes() {
        h = h.wrapping_add(u32::from(b.to_ascii_lowercase()));
        h = h.wrapping_add(h << 10);
        h ^= h >> 6;
    }
    h = h.wrapping_add(h << 3);
    h ^= h >> 11;
    h.wrapping_add(h << 15)
}

fn world_weather_label(hash: u32) -> String {
    let hash = world::normalize_weather_hash(hash);
    if hash == 0 {
        return "本体自由随机".to_owned();
    }
    const KNOWN: &[(&str, &str)] = &[
        ("sunny", "艳阳天"),
        ("clear", "晴朗"),
        ("clouds", "多云"),
        ("overcast", "阴天"),
        ("fog", "大雾"),
        ("drizzle", "细雨/放晴"),
        ("rain", "阵雨"),
        ("thunder", "雷暴"),
        ("hurricane", "飓风"),
    ];
    for &(name, zh) in KNOWN {
        if joaat_lower(name) == hash {
            return zh.to_owned();
        }
    }
    format!("0x{hash:08x}")
}

fn room_model(m: &Mod) -> serde_json::Value {
    use serde_json::json;
    let Some(v) = net::view() else {
        return json!({"type": "sixm-room", "players": [], "disconnected": true});
    };
    let my_ped = game::player_ped(m);
    let my_pos = my_ped.and_then(|ped| game::coords(m, ped));
    let my_name = net::name(m);

    struct Row {
        id: u32,
        name: String,
        mine: bool,
        rtt_ms: Option<u32>,
        dist_m: Option<i32>,
        state: &'static str,
        talking: bool,
        muted: bool,
    }
    #[cfg(windows)]
    let mutes = crate::voice::mutes();
    #[cfg(not(windows))]
    let mutes: Vec<u32> = Vec::new();
    let mut rows = Vec::new();
    if let Some(id) = v.id {
        rows.push(Row {
            id,
            name: my_name.clone(),
            mine: true,
            rtt_ms: v.server_rtt.map(|d| d.as_millis().min(99_999) as u32),
            dist_m: Some(0),
            state: local_activity(m, my_ped),
            talking: false,
            muted: false,
        });
    }
    for p in v.players.values() {
        let (dist_m, state) = match v.states.get(&p.id) {
            Some((st, _)) => {
                let d = my_pos.map(|me| {
                    let dx = st.pos[0] - me.x;
                    let dy = st.pos[1] - me.y;
                    let dz = st.pos[2] - me.z;
                    (dx * dx + dy * dy + dz * dz).sqrt().round() as i32
                });
                let s_lbl = if st.flags & flags::DEAD != 0 {
                    "dead"
                } else if st.flags & flags::IN_VEHICLE != 0 {
                    if st.flags & flags::DRIVER != 0 {
                        "driver"
                    } else {
                        "passenger"
                    }
                } else {
                    "foot"
                };
                (d, s_lbl)
            }
            None => (None, "syncing"),
        };
        #[cfg(windows)]
        let talking = crate::voice::talking(Some(p.id));
        #[cfg(not(windows))]
        let talking = false;
        rows.push(Row {
            id: p.id,
            name: p.name.clone(),
            mine: false,
            rtt_ms: v
                .player_rtt
                .get(&p.id)
                .map(|d| d.as_millis().min(99_999) as u32),
            dist_m,
            state,
            talking,
            muted: mutes.contains(&p.id),
        });
    }
    rows.sort_by_key(|r| (!r.mine, r.dist_m.unwrap_or(i32::MAX), r.id));
    let players_json: Vec<_> = rows
        .iter()
        .map(|r| {
            json!({
                "id": r.id,
                "name": directory_text(&r.name, 48),
                "mine": r.mine,
                "rttMs": r.rtt_ms,
                "distM": r.dist_m,
                "state": r.state,
                "talking": r.talking,
                "muted": r.muted,
            })
        })
        .collect();
    let world_now = v.world_now();
    let in_vehicle = my_ped.and_then(|p| world::vehicle_of(m, p)).is_some();
    let bookmarks: Vec<_> = load_bookmarks_at(&bookmarks_path(m))
        .iter()
        .map(Bookmark::to_json)
        .collect();
    json!({
        "type": "sixm-room",
        "serverAddr": net::server_addr().unwrap_or_else(|| "已连接服务器".into()),
        "mode": if story::active(m) { "story" } else { "free" },
        "serverRttMs": v.server_rtt.map(|d| d.as_millis().min(99_999) as u32),
        "worldTime": world_now.map(|w| format!("{:02}:{:02}", w.hour, w.minute)),
        "worldWeather": world_now.map(|w| world_weather_label(w.weather)),
        "godMode": crate::combat::god_mode(),
        "inVehicle": in_vehicle,
        "bookmarks": bookmarks,
        "myId": v.id,
        "myName": my_name,
        "tpBusy": crate::tp::busy(),
        "closeKey": keys::name(m, keys::Action::Menu),
        "insertKey": "Insert",
        "consoleKey": keys::name(m, keys::Action::Console),
        "players": players_json,
    })
}

fn directory_model(m: &Mod, servers: &[Listed], reading: bool, error: bool) -> serde_json::Value {
    use serde_json::json;
    let found: Vec<_> = servers.iter().take(DIRECTORY_LIMIT).map(|s| {
        let (mode, name) = mode(&s.listing.name);
        json!({
            "id": directory_id(s),
            "name": directory_text(name, 68),
            "description": directory_text(&s.listing.description, 150),
            "tags": s.listing.tags.iter().take(4).map(|v| directory_text(v, 19)).collect::<Vec<_>>(),
            "mode": match mode { Some(true) => "story", Some(false) => "free", _ => "other" },
            "players": s.listing.occupancy(), "capacity": s.listing.max_players,
            "compatible": s.listing.version == larp_net::proto::VERSION,
        })
    }).collect();
    let (setup, note, joining, confirmed) = with(|s| {
        (
        s.setup.as_ref().map(|p| json!({
            "name": p.input, "note": p.note,
            "target": p.server.as_ref().map(|server| directory_text(mode(&server.listing.name).1, 68))
        })),
        s.note.as_ref().map(|(v,_)| v.clone()),
        s.joining.is_some() || s.direct_joining.is_some(),
        s.confirm.clone(),
    )
    });
    let confirm = confirmed.as_ref().and_then(|key| {
        servers
            .iter()
            .take(DIRECTORY_LIMIT)
            .find(|s| &s.key == key)
            .map(directory_id)
    });
    let recent: Vec<_> = load_recent_at(&recent_path(m))
        .iter()
        .map(RecentRoom::to_json)
        .collect();
    json!({"type":"sixm-directory", "mode":if story::active(m) {"story"} else {"free"},
         "servers":found, "recent":recent, "reading":reading, "error":error, "note":note,
         "setup":setup, "joining":joining, "confirm":confirm, "total":servers.len(),
         "connected": net::view().is_some(),
         "currentServer": net::server_addr(),
         "playerName": net::name(m),
         "insertKey": "Insert",
         "endKey": keys::name(m, keys::Action::Menu),
         "closeKey":keys::name(m, keys::Action::Menu), "consoleKey":keys::name(m, keys::Action::Console)})
}
fn submit_name(m: &Mod, input: &str) {
    let input = input.trim();
    let Some(server) = with(|s| s.setup.as_ref().map(|e| e.server.clone())) else {
        return;
    };
    let note = if !valid_name(input) {
        Some("名字不合法（不能是 Player 或 Unnamed）。")
    } else if let Err(e) = net::set_name(m, input) {
        m.log(&format!("menu: could not save character name: {e}"));
        Some("这个名字在这台电脑上没保存成功。")
    } else {
        if let Some(server) = server {
            begin_join(m, &server);
        } else {
            with(|s| {
                s.setup = None;
                s.note = Some((
                    "名字已保存，去挑自由漫游或故事模式的房间吧。".into(),
                    Tone::Good,
                ));
            });
        }
        return;
    };
    with(|s| {
        if let Some(setup) = s.setup.as_mut() {
            setup.note = note;
        }
    });
}
fn back(m: &Mod) {
    let close = with(|s| s.setup.take().is_none_or(|p| p.server.is_none()));
    if close {
        set_open(m, false);
    }
}
fn classic(m: &Mod) {
    crate::directory::hide();
    with(|s| s.classic = true);
    hide(m);
}
fn browser_calls(m: &Mod, servers: &[Listed]) {
    use serde_json::json;
    for (route, token, data) in crate::directory::calls() {
        if !is_open() || !crate::directory::ready() {
            break;
        }
        let server = || {
            data["id"]
                .as_str()
                .filter(|id| id.len() == 24)
                .and_then(|id| {
                    servers
                        .iter()
                        .take(DIRECTORY_LIMIT)
                        .find(|s| directory_id(s) == id)
                })
        };
        if with(|s| s.rebinds) {
            let result = match route.as_str() {
                "voice-save" => crate::voice::save_settings(m, &data).map(|()| json!({"ok":true})),
                "nameplates-save" => {
                    let shown = data["shown"].as_bool().unwrap_or_else(crate::nameplates::shown);
                    let range = data["range"]
                        .as_u64()
                        .and_then(|v| u32::try_from(v).ok())
                        .unwrap_or_else(crate::nameplates::range);
                    crate::nameplates::set_shown(m, shown)
                        .and_then(|_| crate::nameplates::set_range(m, range))
                        .map(|msg| json!({"ok":true,"msg":msg,"shown":crate::nameplates::shown(),"range":crate::nameplates::range()}))
                }
                "binding-set" => crate::keys::set_one(m, &data),
                "bindings-save" => crate::keys::save_model(m, &data).map(|()| json!({"ok":true})),
                "close" | "back" => Ok(json!({"ok":true})),
                _ => Err("SixM 设置里没有这项。".into()),
            };
            crate::nui::reply(crate::directory::OWNER, token, result);
            if matches!(route.as_str(), "close" | "back") {
                set_open(m, false);
            }
            continue;
        }
        if with(|s| s.room_menu) {
            let mut close_now = false;
            let result: Result<serde_json::Value, String> = match route.as_str() {
                "close" | "back" => {
                    close_now = true;
                    Ok(json!({"ok":true}))
                }
                "settings" => {
                    open_rebinds(m, false);
                    Ok(json!({"ok":true}))
                }
                "room-open-browser" => {
                    with(|st| {
                        st.room_menu = false;
                        st.classic = false;
                    });
                    Ok(json!({"ok":true}))
                }
                "room-ping" => {
                    net::ping_all();
                    m.notify("已向全房发送延迟探测", 2500);
                    Ok(json!({"ok":true}))
                }
                "room-tp" => {
                    if let Some(id) = data["id"].as_u64() {
                        match crate::tp::go(m, &format!("#{id}")) {
                            Ok(msg) => {
                                close_now = true;
                                m.notify(&format!("sixm：{msg}"), 4000);
                                Ok(json!({"ok":true}))
                            }
                            Err(e) => Err(e),
                        }
                    } else {
                        Err("无效的玩家编号".into())
                    }
                }
                "room-disconnect" => {
                    net::disconnect_and_clear(m);
                    close_now = true;
                    m.notify("已断开当前联机房间", 4000);
                    Ok(json!({"ok":true}))
                }
                "room-fix-car" => crate::combat::fix_my_vehicle(m).map(|msg| {
                    m.notify(&format!("sixm：{msg}"), 3000);
                    json!({"ok":true, "msg": msg})
                }),
                "room-heal" => crate::combat::heal_self(m).map(|msg| {
                    m.notify(&format!("sixm：{msg}"), 2500);
                    json!({"ok":true, "msg": msg})
                }),
                "room-clear-wanted" => crate::combat::clear_my_wanted(m).map(|msg| {
                    m.notify(&format!("sixm：{msg}"), 2500);
                    json!({"ok":true, "msg": msg})
                }),
                "room-god" => {
                    let next = !crate::combat::god_mode();
                    crate::combat::set_god_mode(m, next).map(|on| {
                        let msg = if on { "已开启本机联机无敌" } else { "已关闭本机联机无敌" };
                        m.notify(&format!("sixm：{msg}"), 2500);
                        json!({"ok":true, "godMode": on, "msg": msg})
                    })
                }
                "room-tp-waypoint" => match crate::tp::ask_waypoint(m) {
                    Ok(msg) => {
                        close_now = true;
                        m.notify(&format!("sixm：{msg}"), 4000);
                        Ok(json!({"ok":true, "msg": msg}))
                    }
                    Err(e) => {
                        m.log(&format!("menu: room-tp-waypoint failed: {e}"));
                        m.notify(&format!("sixm：{e}"), 4000);
                        Err(e)
                    }
                },
                "room-unfreeze" => {
                    crate::tp::unfreeze_now(m);
                    close_now = true;
                    let msg = "已解除角色/载具锁定并恢复控制";
                    m.notify(&format!("sixm：{msg}"), 2500);
                    Ok(json!({"ok":true, "msg": msg}))
                }
                "room-bm-save" => match game::player_ped(m).and_then(|ped| game::coords(m, ped)) {
                    None => Err("当前无法获取玩家坐标".to_owned()),
                    Some(pos) => {
                        let name = data["name"].as_str().unwrap_or("");
                        let list = save_bookmark_at(&bookmarks_path(m), name, pos.x, pos.y, pos.z);
                        let bms: Vec<_> = list.iter().map(Bookmark::to_json).collect();
                        let saved_name = list.first().map(|b| b.name.as_str()).unwrap_or("地标");
                        m.notify(&format!("已收藏坐标：{saved_name}"), 2500);
                        Ok(json!({"ok":true, "bookmarks": bms, "msg": format!("已保存「{saved_name}」")}))
                    }
                },
                "room-bm-tp" => {
                    let name = data["name"].as_str().unwrap_or("").trim();
                    let list = load_bookmarks_at(&bookmarks_path(m));
                    if let Some(bm) = list.iter().find(|b| b.name.eq_ignore_ascii_case(name)) {
                        crate::tp::ask_at(bm.x, bm.y, bm.z);
                        close_now = true;
                        m.notify(&format!("正分段传送至地标「{}」", bm.name), 3500);
                        Ok(json!({"ok":true}))
                    } else {
                        Err("未找到该收藏坐标".into())
                    }
                }
                "room-bm-del" => {
                    let name = data["name"].as_str().unwrap_or("");
                    let list = remove_bookmark_at(&bookmarks_path(m), name);
                    let bms: Vec<_> = list.iter().map(Bookmark::to_json).collect();
                    Ok(json!({"ok":true, "bookmarks": bms}))
                }
                "room-mute" => {
                    if let Some(id) = data["id"].as_u64().and_then(|v| u32::try_from(v).ok()) {
                        #[cfg(windows)]
                        let next = {
                            let cur = crate::voice::mutes().contains(&id);
                            let target = data["mute"].as_bool().unwrap_or(!cur);
                            crate::voice::set_muted(id, target);
                            target
                        };
                        #[cfg(not(windows))]
                        let next = false;
                        let msg = if next { format!("已静音玩家 #{id}") } else { format!("已取消静音 #{id}") };
                        Ok(json!({"ok":true, "id": id, "muted": next, "msg": msg}))
                    } else {
                        Err("无效的玩家编号".into())
                    }
                }
                "room-race" => {
                    crate::resources::execute_line("/race");
                    close_now = true;
                    crate::ui::notify(m, "已打开赛跑模式菜单 (/race)", 2500);
                    Ok(json!({"ok":true}))
                }
                "room-weapon" => {
                    crate::resources::execute_line("/weapon");
                    close_now = true;
                    crate::ui::notify(m, "已打开武器装备菜单 (/weapon)", 2500);
                    Ok(json!({"ok":true}))
                }
                "classic" => {
                    close_now = true;
                    crate::who::toggle(m);
                    Ok(json!({"ok":true}))
                }
                _ => Err("房间菜单暂不支持该操作".into()),
            };
            crate::nui::reply(crate::directory::OWNER, token, result);
            if close_now {
                set_open(m, false);
            }
            continue;
        }
        let result: Result<(), String> = match route.as_str() {
            "close" => {
                set_open(m, false);
                Ok(())
            }
            "settings" if !wants_text() => {
                open_rebinds(m, false);
                Ok(())
            }
            "open-room" => {
                if net::view().is_some() {
                    open_room_menu(m);
                    Ok(())
                } else {
                    Err("当前尚未加入任何房间".into())
                }
            }
            "classic" => {
                classic(m);
                Ok(())
            }
            "back" => {
                back(m);
                Ok(())
            }
            "refresh" => {
                browse::refresh(m);
                with(|s| s.read = Some(Instant::now()));
                Ok(())
            }
            "name" if wants_text() => {
                if let Some(name) = data["name"].as_str().filter(|s| s.len() <= 32) {
                    submit_name(m, name);
                    Ok(())
                } else {
                    Err("角色名不合法：3-16 个字符，首尾必须是字母或数字。".into())
                }
            }
            "direct-connect" if !wants_text() => {
                let raw = data["addr"].as_str().unwrap_or("");
                let pw_in = data["password"].as_str().unwrap_or("");
                let bridged = resolve_via_pro_bridge_on(raw, pw_in, 30128);
                let resolved = match bridged {
                    Ok(Some((proxy_addr, pw, note))) => Ok((proxy_addr, pw, note, Some(raw.trim().to_string()))),
                    Ok(None) => normalize_direct_target(raw, pw_in).map(|(addr, pw)| {
                        let note = if is_multipath_input(raw) {
                            format!("未开 SixM Pro 客户端，已降级直连 {addr}...")
                        } else {
                            format!("正在直连 {addr}...")
                        };
                        (addr, pw, note, None)
                    }),
                    Err(e) => Err(e),
                };
                match resolved {
                    Ok((addr, pw, note_msg, raw_record)) => {
                        let has_pw = pw.is_some();
                        let res = match pw.as_deref() {
                            Some(p) => net::connect_with_password(m, &addr, None, Some(p)),
                            None => net::connect(m, &addr),
                        };
                        match res {
                            Ok(_) => {
                                if let Some(orig) = raw_record.filter(|s| !s.is_empty()) {
                                    record_recent(m, &orig, "SixM 多路专线", has_pw);
                                }
                                with(|st| {
                                    st.joining = None;
                                    st.direct_joining = Some((addr.clone(), has_pw, Instant::now()));
                                    st.refusal = None;
                                    st.confirm = None;
                                    st.note = Some((note_msg, Tone::Good));
                                });
                                Ok(())
                            }
                            Err(e) => {
                                let msg = cut(&e, 60);
                                with(|st| st.note = Some((msg.clone(), Tone::RED)));
                                Err(msg)
                            }
                        }
                    }
                    Err(e) => {
                        with(|st| st.note = Some((e.clone(), Tone::Warn)));
                        Err(e)
                    }
                }
            }
            "recent-remove" => {
                if let Some(addr) = data["addr"].as_str() {
                    remove_recent_at(&recent_path(m), addr);
                }
                Ok(())
            }
            "join" if !wants_text() => {
                if let Some(s) = server() {
                    with(|st| st.chosen = Some(s.key.clone()));
                    choose(m, s);
                    Ok(())
                } else {
                    Err("这个房间已经不在列表里了，刷新一下。".into())
                }
            }
            "switch" if !wants_text() => {
                if let Some(s) = server().filter(|s| with(|st| st.confirm.as_ref() == Some(&s.key)))
                {
                    switch(m, s);
                    Ok(())
                } else {
                    Err("先点「加入房间」确认要切换模式。".into())
                }
            }
            _ => Err("这个操作现在不可用。".into()),
        };
        crate::nui::reply(
            crate::directory::OWNER,
            token,
            result.map(|_| json!({"ok":true})),
        );
    }
}
impl State {
    fn retry_directory(&mut self, now: Instant) -> bool {
        if self.directory_ready
            || self.directory_retry.is_some()
            || self
                .directory_opened
                .is_none_or(|at| now.saturating_duration_since(at) > Duration::from_secs(4))
        {
            return false;
        }
        self.directory_retry = Some(now);
        true
    }
}

fn opening_directory(m: &Mod) {
    if keys::pressed(m, keys::Action::Back) || m.key_pressed(vk::ESCAPE) {
        return set_open(m, false);
    }
    if with(|s| {
        s.directory_opened
            .is_some_and(|at| at.elapsed() < Duration::from_millis(280))
    }) {
        return hide(m);
    }
    let mut panel = Panel::new(43);
    panel.row(Band::Title, [(1, "SIXM  /  联机平台".into(), Tone::Heading)]);
    panel.text(
        if with(|s| s.room_menu) {
            "正在打开房间控制中心..."
        } else if with(|s| s.setup.is_some()) {
            "正在准备角色昵称向导..."
        } else {
            "正在打开房间加入与直连界面..."
        },
        PINK,
    );
    panel.text("按 Esc / 手柄 B 关闭", Tone::Dim);
    if m.show_panel(Surface::Menu, &panel) {
        with(|s| s.shown = true);
    }
}

pub fn tick(m: &Mod) {
    // Start the hidden helper while the game is loading, not on F7. It has
    // no focus or visible pane until a directory snapshot is ready to show.
    if m.seconds() >= 0.8 && !with(|s| std::mem::replace(&mut s.prewarm_checked, true)) {
        let dir = m.data_dir();
        if !dir.join("no-nui-browser.txt").exists() && !dir.join("no-nui-preload.txt").exists() {
            match crate::directory::prewarm() {
                Ok(()) => m.log("menu: starting hidden NUI preload"),
                Err(error) => m.log(&format!("menu: could not preload NUI: {error}")),
            };
        }
    }
    let connected = net::view().is_some();
    // Offered once: when the world is first seen and no server is joined.
    if !with(|s| s.offered) {
        if connected || m.data_dir().join("no-browser.txt").exists() {
            with(|s| s.offered = true);
        } else if m.seconds() > 5.0
            && world::screen_faded_in(m)
            && larp_mod_api::game::player_ped(m).is_some()
        {
            set_open_for_name(m, true);
        }
    }
    let chord = keys::pad_pressed(m, keys::Action::Menu);
    let recently_toggled = with(|s| s.last_toggle.is_some_and(|t| t.elapsed() < TOGGLE_DEBOUNCE));
    if !console::is_open() && !recently_toggled {
        let menu_key = keys::of(m, keys::Action::Menu);
        let console_key = keys::of(m, keys::Action::Console);
        let insert_unbound = menu_key != vk::INSERT && console_key != vk::INSERT;
        let home_unbound = menu_key != vk::HOME && console_key != vk::HOME;
        let insert_pressed = insert_unbound && m.key_pressed(vk::INSERT);
        let menu_pressed = keys::pressed(m, keys::Action::Menu)
            && (!with(|s| s.rebinds) || !crate::directory::ready());
        let home_pressed = menu_pressed || (home_unbound && connected && m.key_pressed(vk::HOME));

        if insert_pressed {
            if is_open() && !with(|s| s.room_menu || s.rebinds) {
                set_open(m, false);
            } else {
                crate::who::close(m);
                open_browser_from_who(m);
            }
        } else if home_pressed {
            if connected {
                if !is_open() {
                    if !with(|s| s.classic) && !m.data_dir().join("no-nui-browser.txt").exists() {
                        open_room_menu(m);
                    } else {
                        crate::who::toggle(m);
                    }
                } else if with(|s| s.room_menu) {
                    set_open(m, false);
                } else {
                    open_room_menu(m);
                }
            } else {
                crate::who::close(m);
                set_open_for_name(m, !is_open());
            }
        }
    }
    if !is_open() {
        if crate::directory::idle() && !with(|s| std::mem::replace(&mut s.prewarmed, true)) {
            m.log("menu: NUI preloaded while hidden");
        }
        return;
    }
    // Process a join while the console is open too; it may have started there.
    let refused = with(State::take_refusal);
    if let Some((server, reason)) = refused {
        net::disconnect_and_clear(m);
        if let Some(hint) = name_refusal(&reason) {
            set_setup(m, Some(&server), Some(hint));
        } else {
            with(|s| s.note = Some((cut(&reason, 50), Tone::RED)));
        }
    }
    if let Some((addr, reason)) = with(State::take_direct_refusal) {
        net::disconnect_and_clear(m);
        with(|s| s.note = Some((format!("无法加入 {addr}：{}", cut(&reason, 42)), Tone::RED)));
    }
    if let Some((server, why)) = with(State::take_join_error) {
        net::disconnect_and_clear(m);
        let (_, name) = mode(&server.listing.name);
        with(|s| s.note = Some((format!("连不上 {}：{}", cut(name, 20), cut(&why, 30)), Tone::RED)));
    }
    let connected = net::joined();
    if let Some((join, accepted)) = with(|s| s.join_result(connected, Instant::now())) {
        let (_, name) = mode(&join.server.listing.name);
        if accepted {
            record_recent(m, &join.server.join, name, false);
            m.notify(
                &format!(
                    "sixm：已进入房间 {name}（按 {} 打开房间菜单，按 Insert 切换房间，按 {} 打开控制台）",
                    keys::name(m, keys::Action::Menu),
                    keys::name(m, keys::Action::Console)
                ),
                6000,
            );
            return set_open(m, false);
        }
        net::disconnect_and_clear(m);
        with(|s| s.note = Some((format!("连不上 {}", cut(name, 30)), Tone::RED)));
        if named_join(&join.server) {
            set_setup(
                m,
                Some(&join.server),
                Some("连不上这个房间，再试一次。"),
            );
        }
    }
    if let Some((addr, has_pw, accepted)) = with(|s| s.direct_join_result(connected, Instant::now()))
    {
        if accepted {
            record_recent(m, &addr, &addr, has_pw);
            m.notify(
                &format!(
                    "sixm：已直连房间 {addr}（按 {} 打开房间菜单，按 Insert 切换房间，按 {} 打开控制台）",
                    keys::name(m, keys::Action::Menu),
                    keys::name(m, keys::Action::Console)
                ),
                6000,
            );
            return set_open(m, false);
        }
        net::disconnect_and_clear(m);
        with(|s| {
            s.note = Some((
                format!("连接超时：{addr}（请确认服务端和端口可达）"),
                Tone::RED,
            ))
        });
    }
    if console::is_open() {
        return hide(m);
    }

    if with(|s| s.rebinds) {
        browser_calls(m, &[]);
        if !is_open() {
            return;
        }
        let mut payload = keys::model(m);
        payload["controlsFirst"] = serde_json::Value::Bool(with(|s| s.settings_controls));
        payload["nameplates"] = serde_json::json!({
            "shown": crate::nameplates::shown(),
            "range": crate::nameplates::range(),
        });
        match crate::directory::present(payload) {
            crate::directory::Visible::Active => hide(m),
            crate::directory::Visible::Waiting => opening_directory(m),
            crate::directory::Visible::Released => set_open(m, false),
            crate::directory::Visible::Failed(_) => {
                m.notify("SixM 设置需要浏览器窗口；可以先用 F8 里的语音和按键设置。", 5000);
                set_open(m, false);
            }
        }
        return;
    }

    if with(|s| s.room_menu) {
        browser_calls(m, &[]);
        if !is_open() {
            return;
        }
        if net::view().is_none() {
            set_open(m, false);
            return;
        }
        match crate::directory::present(room_model(m)) {
            crate::directory::Visible::Active => hide(m),
            crate::directory::Visible::Waiting => opening_directory(m),
            crate::directory::Visible::Released => set_open(m, false),
            crate::directory::Visible::Failed(_) => {
                set_open(m, false);
                crate::who::toggle(m);
            }
        }
        return;
    }

    let (servers, reading, error) = browse::now();
    let servers = sorted(servers, story::active(m));
    if with(|s| s.read.is_none_or(|at| at.elapsed() >= REFRESH)) {
        browse::refresh(m);
        with(|s| s.read = Some(Instant::now()));
    }

    browser_calls(m, &servers);
    if !is_open() {
        return;
    }
    if !with(|s| s.classic) && !m.data_dir().join("no-nui-browser.txt").exists() {
        if with(|s| {
            s.directory_retry
                .is_some_and(|at| at.elapsed() < Duration::from_millis(350))
        }) {
            return opening_directory(m);
        }
        match crate::directory::present(directory_model(m, &servers, reading, error.is_some())) {
            crate::directory::Visible::Active => {
                if !with(|s| std::mem::replace(&mut s.directory_ready, true)) {
                    m.log("menu: NUI directory ready on the game window");
                }
                hide(m);

                return;
            }
            crate::directory::Visible::Released => {
                set_open(m, false);
                return;
            }
            crate::directory::Visible::Failed(err) => {
                let retry = with(|s| s.retry_directory(Instant::now()));
                if retry {
                    m.log(&format!("menu: retrying early NUI startup: {err}"));
                    crate::directory::hide();
                    return opening_directory(m);
                }
                m.log(&format!("menu: classic fallback: {err}"));
                classic(m);
            }
            crate::directory::Visible::Waiting => return opening_directory(m),
        }
    }
    if wants_text() {
        return setup_tick(m);
    }
    // The keys.
    with(|s| {
        if let Some(i) = s
            .chosen
            .as_ref()
            .and_then(|k| servers.iter().position(|v| &v.key == k))
        {
            s.at = i;
        }
        s.at = s.at.min(servers.len().saturating_sub(1));
        let step = if keys::pressed(m,keys::Action::Down) {
            1
        } else if keys::pressed(m,keys::Action::Up) && !chord {
            servers.len().saturating_sub(1)
        } else {
            0
        };
        if step != 0 && !servers.is_empty() {
            s.at = (s.at + step) % servers.len();
            s.confirm = None;
            s.note = None;
        }
        s.chosen = servers.get(s.at).map(|v| v.key.clone());
    });
    if keys::pressed(m,keys::Action::Back) || m.key_pressed(vk::ESCAPE) {
        return set_open(m, false);
    }
    if keys::pressed(m,keys::Action::Secondary) {
        browse::refresh(m);
        with(|s| s.read = Some(Instant::now()));
    }
    if (keys::pressed(m,keys::Action::Accept))
        && let Some(server) = servers.get(with(|s| s.at))
    {
        choose(m, server);
    }
    // Switching mode has a key of its own: pressing join twice (A is also
    // sprint, and the list opens by itself) changed it unasked.
    if (keys::pressed(m,keys::Action::Tertiary))
        && let Some(server) = servers.get(with(|s| s.at))
        && with(|s| s.confirm.as_ref() == Some(&server.key))
    {
        switch(m, server);
    }
    draw(m, &servers, reading, error);
}

fn choose(m: &Mod, server: &Listed) {
    let l = &server.listing;
    let (wants, _) = mode(&l.name);
    if with(|s| s.joining.is_some()) {
        return;
    }
    if l.version != larp_net::proto::VERSION {
        return with(|s| {
            s.note = Some((
                "这个房间跑的是另一个版本的 SixM".into(),
                Tone::Warn,
            ))
        });
    }
    // A story entry needs a story game, and the other way round: the
    // mode only changes at the next start.
    if let Some(wants) = wants
        && story::must_switch(m, wants)
    {
        let to = if wants { "故事" } else { "自由漫游" };
        return with(|s| {
            s.confirm = Some(server.key.clone());
            s.note = Some((
                format!("需要{to}模式：按 M（手柄 Y）切换。"),
                Tone::Warn,
            ));
        });
    }
    if named_join(server) && !valid_name(&net::name(m)) {
        set_setup(m, Some(server), None);
    } else {
        begin_join(m, server);
    }
}

fn begin_join(m: &Mod, server: &Listed) {
    match net::connect_pinned(m, &server.join, Some(&server.listing.fingerprint)) {
        Ok(_) => with(|s| {
            s.joining = Some(Join {
                server: server.clone(),
                since: Instant::now(),
            });
            s.refusal = None;
            s.setup = None;
            s.note = None;
        }),
        Err(e) => {
            with(|s| s.note = Some((cut(&e, 50), Tone::RED)));
            if named_join(server) {
                set_setup(
                    m,
                    Some(server),
                    Some("没能开始连接，再试一次。"),
                );
            }
        }
    }
}

fn set_setup(m: &Mod, server: Option<&Listed>, note: Option<&'static str>) {
    let saved = net::name(m);
    let input = if valid_name(&saved) {
        saved
    } else {
        String::new()
    };
    with(|s| {
        s.note = None;
        s.setup = Some(Setup {
            server: server.cloned(),
            cursor: input.len(),
            input,
            note,
        });
    });
}

fn setup_tick(m: &Mod) {
    if keys::pressed(m,keys::Action::Back) || m.key_pressed(vk::ESCAPE) {
        let was_startup = with(|s| s.setup.take().is_some_and(|v| v.server.is_none()));
        if was_startup {
            set_open(m, false);
        }
        return;
    }
    if keys::pressed(m,keys::Action::Left) || keys::pressed(m,keys::Action::Right) {
        with(|s| {
            if let Some(setup) = s.setup.as_mut() {
                if keys::pressed(m,keys::Action::Left) {
                    setup.cursor = setup.cursor.saturating_sub(1);
                } else {
                    setup.cursor = (setup.cursor + 1).min(setup.input.len());
                }
            }
        });
    }
    if keys::pressed(m,keys::Action::Accept) {
        if let Some((server, input)) = with(|s| {
            s.setup
                .as_ref()
                .map(|e| (e.server.clone(), e.input.trim().to_owned()))
        }) {
            let note = if !valid_name(&input) {
                Some("名字不合法（不能是 Player 或 Unnamed）。")
            } else if let Err(e) = net::set_name(m, &input) {
                m.log(&format!("menu: could not save character name: {e}"));
                Some("这个名字在这台电脑上没保存成功。")
            } else {
                if let Some(server) = server {
                    begin_join(m, &server);
                } else {
                    with(|s| {
                        s.setup = None;
                        s.note = Some((
                            "名字已保存，去挑自由漫游或故事模式的房间吧。".into(),
                            Tone::Good,
                        ));
                    });
                }
                return;
            };
            with(|s| {
                if let Some(e) = s.setup.as_mut() {
                    e.note = note;
                }
            });
        }
    }
    let Some((entry, input, cursor, note)) = with(|s| {
        s.setup.as_ref().map(|e| {
            (
                e.server.as_ref().map(|v| v.listing.name.clone()),
                e.input.clone(),
                e.cursor,
                e.note,
            )
        })
    }) else {
        return;
    };
    let mut p = Panel::new(COLUMNS);
    p.row(
        Band::Title,
        [(1, "SIXM  /  多人联机向导".into(), Tone::Heading)],
    );
    p.row(
        Band::Meter {
            fill: 1.0,
            colour: (255, 105, 180),
            thick: 3,
        },
        [],
    );
    p.row(
        Band::Head,
        [(
            1,
            if entry.is_some() {
                "设置角色名字"
            } else {
                "欢迎来到 SIXM"
            }
            .into(),
            PINK,
        )],
    );
    if let Some(entry) = &entry {
        p.text(cut(entry, 46), Tone::Value);
    } else {
        p.text("先起一个别人能看到的联机角色名", Tone::Text);
    }
    p.rule();
    p.row(Band::Plain, [(1, "01   角色昵称".into(), PINK)]);
    let field = format!("{}|{}", &input[..cursor], &input[cursor..]);
    p.row(
        Band::Selected,
        [(2, format!("[ {field:<17} ]"), Tone::Heading)],
    );
    p.text(NAME_HINT, Tone::Dim);
    p.text(NAME_INVALID, Tone::Dim);
    if let Some(note) = note {
        p.text(note, Tone::Warn);
    }
    p.rule();
    p.row(Band::Plain, [(1, "02   基本守则".into(), PINK)]);
    for r in RULES {
        p.text(r, Tone::Text);
    }
    p.text("进服后也请遵守该房间的管理规则。", Tone::Dim);
    p.rule();
    p.row(Band::Plain, [(1, "03   聊天速查".into(), PINK)]);
    p.text("按 T 打开聊天 · /help 查看所有指令", Tone::Text);
    p.text("/me <动作>    /l <附近频道>", Tone::Text);
    p.text("/w <名字或 #id> <消息>    /r <回复私聊>", Tone::Text);
    p.rule();
    if entry.is_some() {
        p.text("回车 / A 确认并加入     Esc / B 返回", Tone::Good);
    } else {
        p.text("回车 / A 保存并继续     Esc / B 关闭", Tone::Good);
    }
    if m.show_panel(Surface::Menu, &p) {
        with(|s| s.shown = true);
    }
}

/// Changes to the mode `server`'s entry is for, and joins it there.
fn switch(m: &Mod, server: &Listed) {
    let Some(wants) = mode(&server.listing.name).0 else {
        return;
    };
    match crate::modeswitch::begin(m, wants, Some(server.clone())) {
        Ok(_) => set_open(m, false),
        Err(e) => with(|s| {
            s.confirm = None;
            s.note = Some((cut(&e, 50), Tone::RED));
        }),
    }
}

pub fn resume(m: &Mod, server: &Listed) {
    set_open(m, true);
    with(|s| s.chosen = Some(server.key.clone()));
    choose(m, server);
}

fn draw(m: &Mod, servers: &[Listed], reading: bool, error: Option<String>) {
    let (at, joining, note) = with(|s| (s.at, s.joining.clone(), s.note.clone()));
    let mut p = Panel::new(COLUMNS);
    let online: usize = servers.iter().map(|s| s.listing.occupancy()).sum();
    let count = format!("{} 房 / {online} 人", servers.len());
    p.row(
        Band::Title,
        [
            (1, "SIXM 联机房间列表".into(), Tone::Heading),
            (32, count, PINK),
        ],
    );
    p.row(
        Band::Meter {
            fill: 1.0,
            colour: (255, 105, 180),
            thick: 3,
        },
        [],
    );
    if servers.is_empty() {
        let text = match &error {
            Some(e) => cut(&format!("目录读取失败：{e}"), 46),
            None if reading => "正在刷新房间目录...".into(),
            None => "当前暂无在线公开房间（按 Insert 可直接粘贴地址）".into(),
        };
        p.text("", Tone::Text)
            .row(Band::Plain, [(1, text, Tone::Text)])
            .text("", Tone::Text);
    }
    let first = at / PAGE * PAGE;
    for (i, s) in servers.iter().enumerate().skip(first).take(PAGE) {
        let l = &s.listing;
        let (wants, name) = mode(&l.name);
        let here = i == at;
        let old = l.version != larp_net::proto::VERSION;
        let tone = if old {
            Tone::Dim
        } else if here {
            PINK
        } else {
            Tone::Heading
        };
        p.row(
            Band::Head,
            [(
                0,
                format!("{}{}", if here { ">" } else { " " }, cut(name, NAME - 1)),
                tone,
            )],
        );
        let (badge, colour) = match wants {
            Some(true) => ("故事模式", STORY),
            Some(false) => ("自由漫游", Tone::Value),
            None => ("通用模式", Tone::Dim),
        };
        let players = format!("{} / {} 人", l.occupancy(), l.max_players);
        let busy = if l.occupancy() == 0 {
            Tone::Dim
        } else {
            Tone::Good
        };
        let band = if here { Band::Selected } else { Band::Plain };
        let end = if old {
            "协议版本不符".to_owned()
        } else if here {
            "回车加入".to_owned()
        } else {
            String::new()
        };
        p.row(
            band,
            [
                (2, badge.into(), colour),
                (16, players, busy),
                (34, end, Tone::Heading),
            ],
        );
        let fill = (l.occupancy() as f32 / l.max_players.max(1) as f32).min(1.0);
        p.row(
            Band::Meter {
                fill,
                colour: (96, 220, 130),
                thick: 3,
            },
            [],
        );
    }
    if servers.len() > PAGE {
        p.row(
            Band::Plain,
            [(
                1,
                format!("第 {} / {} 页", at / PAGE + 1, servers.len().div_ceil(PAGE)),
                Tone::Dim,
            )],
        );
    }
    if let Some(s) = servers.get(at) {
        let l = &s.listing;
        p.rule();
        if !l.description.is_empty() {
            p.row(Band::Plain, [(1, cut(&l.description, 48), Tone::Text)]);
        }
        let who = if l.players.is_empty() {
            "房间当前无人".to_owned()
        } else {
            format!("当前在线：{}", l.players.join(", "))
        };
        p.row(Band::Plain, [(1, cut(&who, 48), Tone::Dim)]);
    }
    if let Some(join) = &joining {
        let (_, name) = mode(&join.server.listing.name);
        let dots = ".".repeat(1 + (m.seconds() * 3.0) as usize % 3);
        p.row(
            Band::Plain,
            [(
                1,
                format!("正在加入 {}{dots}", cut(name, 30)),
                Tone::Good,
            )],
        );
    } else if let Some((text, tone)) = note {
        p.row(Band::Plain, [(1, text, tone)]);
    }
    p.rule();
    p.row(
        Band::Plain,
        [
            (1, "上下选择 · 回车加入".into(), Tone::Dim),
            (30, "R 刷新 · Esc 关闭".into(), Tone::Dim),
        ],
    );
    p.row(
        Band::Plain,
        [(
            1,
            format!(
                "Insert 列表 · {} 菜单 · 当前：{}",
                keys::name(m, keys::Action::Menu),
                if story::active(m) {
                    "故事模式"
                } else {
                    "自由漫游"
                }
            ),
            Tone::Dim,
        )],
    );
    if m.show_panel(Surface::Menu, &p) {
        with(|s| s.shown = true);
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn listed(mode: &str) -> Listed {
        Listed {
            listing: larp_net::list::Listing {
                name: format!("Test ({mode})"),
                tags: vec![SETUP_TAG.to_owned()],
                ..Default::default()
            },
            key: mode.to_owned(),
            join: "localhost:30120".to_owned(),
            seen: 0,
        }
    }

    #[test]
    fn typing_edits_setup_field_without_accepting_controls_or_unicode() {
        let mut field = Setup {
            server: Some(listed("story mode")),
            input: String::new(),
            cursor: 0,
            note: None,
        };
        field.type_in("trod");
        field.cursor = 3;
        field.type_in("i\r🌞");
        assert_eq!(field.input, "troid");
        field.type_in("\u{8}");
        assert_eq!(field.input, "trod");
        field.type_in("abcdefghijklmnopq");
        assert_eq!(field.input.len(), 16);
        assert!(field.input.is_ascii());
    }

    #[test]
    fn join_refusal_retains_exact_mode_for_explicit_retry_and_acceptance() {
        let story = listed("story mode");
        let roam = listed("free roam");
        assert_eq!(mode(&story.listing.name), (Some(true), "Test"));
        assert_eq!(mode(&roam.listing.name), (Some(false), "Test"));
        let now = Instant::now();
        let mut state = State {
            joining: Some(Join {
                server: story.clone(),
                since: now,
            }),
            refusal: Some("Character name taken: try another name".into()),
            ..State::default()
        };
        let (retry, reason) = state.take_refusal().unwrap();
        assert_eq!(retry.key, story.key);
        assert!(name_refusal(&reason).is_some());
        assert!(state.join_result(false, now).is_none());
        state.joining = Some(Join {
            server: retry,
            since: now,
        });
        assert!(state.join_result(false, now).is_none());
        let (accepted, ok) = state.join_result(true, now).unwrap();
        assert_eq!(accepted.server.key, story.key);
        assert!(ok);
        assert!(state.joining.is_none());
    }

    #[test]
    fn resetting_name_enters_setup_after_startup_offer() {
        let mut state = State {
            open: true,
            offered: true,
            joining: Some(Join {
                server: listed("story mode"),
                since: Instant::now(),
            }),
            refusal: Some("old request".into()),
            ..State::default()
        };
        state.clear_for_name_setup();
        assert!(state.open && state.offered);
        assert!(state.joining.is_none() && state.refusal.is_none());
        let setup = state.setup.as_mut().unwrap();
        assert!(setup.server.is_none());
        assert!(setup.input.is_empty());
        setup.type_in("troid");
        assert_eq!(setup.input, "troid");
    }

    #[test]
    fn automatic_welcome_is_for_unset_names_only() {
        for name in ["", "   ", "Player", "UnNamed"] {
            assert!(unset_name(name));
        }
        for name in ["troid", "Player One", "A.B.", "ab"] {
            assert!(!unset_name(name));
        }
    }

    #[test]
    fn onboarding_name_policy() {
        for name in ["troid", "Rae Dawn", "A_b-C", "123", "abcdefghijklmnop"] {
            assert!(valid_name(name), "{name}");
        }
        for name in [
            "",
            "ab",
            "abcdefghijklmnopq",
            "player",
            "PLAYER",
            "Unnamed",
            "A__",
            " ab",
            "ab ",
            "A  B",
            "foo.bar",
            "sun🌞",
            "A\tB",
        ] {
            assert!(!valid_name(name), "{name}");
        }
    }

    #[test]
    fn name_refusals_are_retryable_without_parsing_server_text() {
        assert!(name_refusal("Character name taken: select another name").is_some());
        assert!(name_refusal("Character name required: use a valid name").is_some());
        assert!(name_refusal("the server is full").is_none());
    }
}

#[cfg(test)]
mod directory_tests {
    use super::*;
    #[test]
    fn directory_tokens_bind_endpoint_and_certificate_not_population() {
        let mut listed = Listed {
            listing: larp_net::list::Listing {
                fingerprint: "key-one".into(),
                version: 11,
                ..Default::default()
            },
            key: "listing-key".into(),
            join: "test.invalid:30120".into(),
            seen: 0,
        };
        let token = directory_id(&listed);
        listed.listing.players.push("player".into());
        assert_eq!(token, directory_id(&listed));
        listed.listing.fingerprint = "key-two".into();
        assert_ne!(token, directory_id(&listed));
        listed.listing.fingerprint = "key-one".into();
        listed.join = "other.invalid:30120".into();
        assert_ne!(token, directory_id(&listed));
    }
    #[test]
    fn directory_text_fits_escaped_unicode_budget() {
        let s = directory_text(&"😎\n\"\\".repeat(90), 80);
        assert!(serde_json::to_vec(&s).unwrap().len() <= 82);
        assert!(!s.contains('\n'));
    }
}

#[cfg(test)]
mod directory_startup_tests {
    use super::*;
    #[test]
    fn retries_one_early_failure_only() {
        let now = Instant::now();
        let mut startup = State {
            directory_opened: Some(now),
            ..Default::default()
        };
        assert!(startup.retry_directory(now));
        assert!(!startup.retry_directory(now));
        let mut returned = State {
            directory_opened: Some(now),
            directory_ready: true,
            ..Default::default()
        };
        assert!(!returned.retry_directory(now));
        let mut late = State {
            directory_opened: Some(now),
            ..Default::default()
        };
        assert!(!late.retry_directory(now + Duration::from_secs(20)));
    }
}

#[cfg(test)]
mod direct_and_recent_tests {
    use super::*;

    #[test]
    fn normalizes_direct_connect_variants() {
        assert_eq!(
            normalize_direct_target("bj.2.frp.one:35917", "").unwrap(),
            ("bj.2.frp.one:35917".into(), None)
        );
        assert_eq!(
            normalize_direct_target("connect gz.3.frp.one:35917 secret", "").unwrap(),
            ("gz.3.frp.one:35917".into(), Some("secret".into()))
        );
        assert_eq!(
            normalize_direct_target("sixm://join/192.168.1.15:30120?fp=abcd", "pw1").unwrap(),
            ("192.168.1.15:30120".into(), Some("pw1".into()))
        );
        assert_eq!(
            normalize_direct_target("30120", "").unwrap(),
            ("127.0.0.1:30120".into(), None)
        );
        assert_eq!(
            normalize_direct_target("play.example.com", "").unwrap(),
            ("play.example.com:30120".into(), None)
        );
        assert!(normalize_direct_target("   ", "").is_err());
        assert!(normalize_direct_target("host:99999", "").is_err());
        assert_eq!(
            normalize_direct_target(
                "sixm://join/bj.2.frp.one:35917?lan=192.168.10.105%3A9809&et=sixmabc%3Akey%3A9809&pw=vip%2088",
                ""
            )
            .unwrap(),
            ("bj.2.frp.one:35917".into(), Some("vip 88".into()))
        );
        assert!(resolve_via_pro_bridge_on("sixm://p2p/net1:sec1:9809", "", 1).is_err());
        assert!(
            resolve_via_pro_bridge_on("sixm://join/bj.2.frp.one:35917?et=net1:sec1:9809", "", 1)
                .unwrap()
                .is_none()
        );
    }

    #[test]
    fn recent_rooms_dedup_cap_and_remove() {
        let dir = tempfile::tempdir().unwrap();
        let path = dir.path().join(RECENT_FILE);
        for i in 1..=14 {
            record_recent_at(&path, &format!("10.0.0.{i}:30120"), &format!("Room {i}"), false, i);
        }
        let rows = load_recent_at(&path);
        assert_eq!(rows.len(), RECENT_MAX);
        assert_eq!(rows[0].addr, "10.0.0.14:30120");

        record_recent_at(&path, "10.0.0.10:30120", "Renamed", true, 99);
        let rows2 = load_recent_at(&path);
        assert_eq!(rows2[0].addr, "10.0.0.10:30120");
        assert!(rows2[0].has_password);

        remove_recent_at(&path, "10.0.0.10:30120");
        assert!(!load_recent_at(&path).iter().any(|r| r.addr == "10.0.0.10:30120"));
    }

    #[test]
    fn bookmarks_save_dedup_cap_and_remove() {
        let dir = tempfile::tempdir().unwrap();
        let path = dir.path().join(BOOKMARKS_FILE);
        for i in 1..=28 {
            save_bookmark_at(&path, &format!("Spot {i}"), i as f32, 10.0, 20.0);
        }
        let rows = load_bookmarks_at(&path);
        assert_eq!(rows.len(), BOOKMARKS_MAX);
        assert_eq!(rows[0].name, "Spot 28");

        save_bookmark_at(&path, "Spot 20", 99.0, 88.0, 77.0);
        let rows2 = load_bookmarks_at(&path);
        assert_eq!(rows2[0].name, "Spot 20");
        assert!((rows2[0].x - 99.0).abs() < 0.01);

        let rows3 = remove_bookmark_at(&path, "Spot 20");
        assert!(!rows3.iter().any(|b| b.name == "Spot 20"));
    }
}

