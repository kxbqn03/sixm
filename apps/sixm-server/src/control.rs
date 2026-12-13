//! The server's control channel: another program on this machine (the
//! server manager) asks who is in, kicks, bans and lifts bans, sets the
//! player limit and changes the world, over TCP on 127.0.0.1 only. One JSON
//! object a line in, one out:
//!
//!     {"token": "…", "id": 1, "cmd": "status"}
//!     {"token": "…", "id": 2, "cmd": "kick", "who": "#1", "reason": "afk"}
//!     {"token": "…", "id": 3, "cmd": "ban", "who": "alice", "reason": "cheating"}
//!     {"token": "…", "id": 4, "cmd": "unban", "who": "<key>"}
//!     {"token": "…", "id": 5, "cmd": "bans"}
//!     {"token": "…", "id": 6, "cmd": "maxplayers", "n": 8}
//!     {"token": "…", "id": 7, "cmd": "world", "time": "18:30", "weather": "rain", "ambient": true}
//!     {"token": "…", "id": 8, "cmd": "save"}
//!     {"token": "…", "id": 9, "cmd": "say", "text": "hello"}
//!
//! Answers: `{"id": 1, "ok": true, "result": …}` or
//! `{"id": 1, "ok": false, "error": "…"}`.
//!
//! The token is `control.token` beside `server.toml` (written at the first
//! start; the manager reads it). The channel listens only where `--control`
//! (or server.toml's `control`) says, `127.0.0.1:30121` by default: it is
//! off until asked for.

use std::path::{Path, PathBuf};
use std::sync::{Arc, Mutex};

use crate::automation::{self, AutomationState, ROLLING_KEEP_LAST};
use crate::weather::{WeatherController, WeatherMode};

use larp_net::server::Server;
use larp_net::{PlayerInfo, World};
use serde_json::{json, Value};
use tokio::io::{AsyncBufReadExt, AsyncWriteExt, BufReader};
use tokio::net::{TcpListener, TcpStream};

/// Where the token is kept, beside `bans.json` and `server.toml`.
pub const TOKEN_FILE: &str = "control.token";
/// How many requests one connection may send in a row.
const MAX_LINES: usize = 4096;

/// The bans on disk: `[{"key": "…", "name": "…", "reason": "…", "at": 0}]`.
pub fn read_bans(path: &Path) -> Vec<Value> {
    match std::fs::read_to_string(path) {
        Ok(text) if text.trim().is_empty() => Vec::new(),
        Ok(text) => serde_json::from_str::<Vec<Value>>(&text).unwrap_or_else(|e| {
            eprintln!("bans: {}: {e}", path.display());
            Vec::new()
        }),
        Err(_) => Vec::new(),
    }
}

fn write_bans(path: &Path, bans: &[Value]) -> std::io::Result<()> {
    let text = serde_json::to_string_pretty(bans).unwrap_or_else(|_| "[]".to_owned());
    std::fs::write(path, format!("{text}\n"))
}

/// The keys in `bans` (`key`, lowercased).
pub fn ban_keys(bans: &[Value]) -> Vec<String> {
    bans.iter()
        .filter_map(|b| b.get("key").and_then(Value::as_str))
        .map(|k| k.trim().to_ascii_lowercase())
        .filter(|k| !k.is_empty())
        .collect()
}

/// Adds a ban to `path` and returns the file's bans after it.
pub fn ban(path: &Path, key: &str, name: &str, reason: &str) -> std::io::Result<Vec<Value>> {
    let key = key.trim().to_ascii_lowercase();
    let mut bans = read_bans(path);
    bans.retain(|b| b.get("key").and_then(Value::as_str).map(|k| k.trim().to_ascii_lowercase()) != Some(key.clone()));
    let at = std::time::SystemTime::now().duration_since(std::time::UNIX_EPOCH).map(|d| d.as_secs()).unwrap_or(0);
    bans.push(json!({ "key": key, "name": name, "reason": reason, "at": at }));
    write_bans(path, &bans)?;
    Ok(bans)
}

/// Lifts a ban in `path`; returns whether there was one.
pub fn unban(path: &Path, key: &str) -> std::io::Result<bool> {
    let key = key.trim().to_ascii_lowercase();
    let mut bans = read_bans(path);
    let before = bans.len();
    bans.retain(|b| b.get("key").and_then(Value::as_str).map(|k| k.trim().to_ascii_lowercase()) != Some(key.clone()));
    if bans.len() == before {
        return Ok(false);
    }
    write_bans(path, &bans)?;
    Ok(true)
}

/// The token for the channel, made at the first start (`control.token`).
fn token(path: &Path) -> std::io::Result<String> {
    if let Ok(text) = std::fs::read_to_string(path) {
        let text = text.trim().to_owned();
        if !text.is_empty() {
            return Ok(text);
        }
    }
    let mut bytes = [0u8; 16];
    ring::rand::SecureRandom::fill(&ring::rand::SystemRandom::new(), &mut bytes)
        .map_err(|_| std::io::Error::new(std::io::ErrorKind::Other, "no randomness"))?;
    let text: String = bytes.iter().map(|b| format!("{b:02x}")).collect();
    std::fs::write(path, format!("{text}\n"))?;
    Ok(text)
}

/// Starts the channel on `bind` (`host:port`); the bans are `bans.json`,
/// whose folder also keeps `control.token`. Called from the server's
/// runtime; a listener of its own, so the game's traffic never waits on it.
pub fn spawn(
    server: Server,
    bind: String,
    bans: PathBuf,
    weather_ctl: Arc<Mutex<WeatherController>>,
    auto_ctl: Arc<Mutex<AutomationState>>,
) {
    let token_path = bans.with_file_name(TOKEN_FILE);
    let token = match token(&token_path) {
        Ok(t) => t,
        Err(e) => return eprintln!("control: {}: {e}", token_path.display()),
    };
    let addr = match larp_net::client::resolve(&bind) {
        Ok(a) => a,
        Err(e) => return eprintln!("control: --control {bind}: {e}"),
    };
    if !addr.ip().is_loopback() {
        eprintln!("control: {addr} is not this machine's own address: anything that reaches it may manage the server");
    }
    let token = Arc::new(token);
    tokio::spawn(async move {
        let listener = match TcpListener::bind(addr).await {
            Ok(l) => l,
            Err(e) => return eprintln!("control: {addr}: {e}"),
        };
        println!("control on {addr}; token in {}", token_path.display());
        loop {
            match listener.accept().await {
                Ok((stream, from)) => {
                    let (server, token, bans, weather_ctl, auto_ctl) = (
                        server.clone(),
                        token.clone(),
                        bans.clone(),
                        weather_ctl.clone(),
                        auto_ctl.clone(),
                    );
                    if !from.ip().is_loopback() {
                        continue;
                    }
                    tokio::spawn(handle(stream, server, token, bans, weather_ctl, auto_ctl));
                }
                Err(e) => {
                    eprintln!("control: {e}");
                    tokio::time::sleep(std::time::Duration::from_millis(200)).await;
                }
            }
        }
    });
}

async fn handle(
    stream: TcpStream,
    server: Server,
    token: Arc<String>,
    bans: PathBuf,
    weather_ctl: Arc<Mutex<WeatherController>>,
    auto_ctl: Arc<Mutex<AutomationState>>,
) {
    let (read, mut write) = stream.into_split();
    let mut lines = BufReader::new(read).lines();
    for _ in 0..MAX_LINES {
        let line = match lines.next_line().await {
            Ok(Some(line)) => line,
            _ => return,
        };
        if line.trim().is_empty() {
            continue;
        }
        let (mut reply, id) = answer(&server, &token, &bans, &weather_ctl, &auto_ctl, &line);
        if let Value::Object(map) = &mut reply {
            map.insert("id".into(), id);
        }
        if write.write_all(format!("{reply}\n").as_bytes()).await.is_err() {
            return;
        }
    }
}

fn ok(result: Value) -> Value {
    json!({ "ok": true, "result": result })
}

fn err(reason: impl Into<String>) -> Value {
    json!({ "ok": false, "error": reason.into() })
}

fn player_json(server: &Server, p: &PlayerInfo) -> Value {
    let at = server.player(p.id).and_then(|(_, at)| at);
    json!({
        "id": p.id,
        "name": p.name,
        "key": p.key,
        "short_key": p.short_key(),
        "zone": server.zone(p.id),
        "pos": at.map(|q| json!([q[0], q[1], q[2]])),
    })
}

/// A player by `#id`, id, name (any case) or key (all of it, or its start).
fn find_player(server: &Server, who: &str) -> Option<PlayerInfo> {
    let who_trimmed = who.trim();
    let id = who_trimmed.trim_start_matches('#').parse::<u32>().ok();
    let players = server.players();
    players
        .iter()
        .find(|p| Some(p.id) == id)
        .or_else(|| players.iter().find(|p| p.name.eq_ignore_ascii_case(who_trimmed)))
        .or_else(|| players.iter().find(|p| p.key.eq_ignore_ascii_case(who_trimmed)))
        .cloned()
}

fn world_json(w: &World, weather_ctl: &WeatherController) -> Value {
    let ws = weather_ctl.status_json(w.weather);
    json!({
        "time": format!("{:02}:{:02}", w.hour, w.minute),
        "hour": w.hour,
        "minute": w.minute,
        "second": w.second,
        "ms_per_minute": w.ms_per_minute,
        "weather": format!("{:08x}", w.weather),
        "weather_name": ws["name"],
        "weather_mode": ws["mode"],
        "weather_interval_mins": ws["interval_mins"],
        "weather_next_secs": ws["next_in_secs"],
        "weather_pool": ws["pool"],
        "ambient": w.ambient,
    })
}

/// `HH:MM` into `w`.
fn set_time(w: &mut World, t: &str) -> Result<(), String> {
    let (h, m) = t.split_once(':').ok_or_else(|| format!("`{t}` is not HH:MM"))?;
    let (h, m): (u8, u8) = (h.trim().parse().map_err(|_| format!("`{t}`: hour"))?, m.trim().parse().map_err(|_| format!("`{t}`: minute"))?);
    if h > 23 || m > 59 {
        return Err(format!("`{t}` is no time of day"));
    }
    (w.hour, w.minute, w.second) = (h, m, 0);
    Ok(())
}

/// Writes the world, the players and the shared objects to
/// `world-state.json` in `dir` (the manager's `save`, and the console's).
pub fn save_state(
    server: &Server,
    weather_ctl: &Arc<Mutex<WeatherController>>,
    dir: &Path,
) -> std::io::Result<(PathBuf, usize, usize)> {
    let objects: Vec<Value> = server
        .objects()
        .iter()
        .map(|o| {
            json!({
                "id": o.id,
                "kind": format!("{:?}", o.kind),
                "model": format!("{:x}", o.model),
                "owner": o.owner,
                "pos": o.pos,
                "heading": o.heading,
            })
        })
        .collect();
    let players: Vec<Value> = server.players().iter().map(|p| player_json(server, p)).collect();
    let w_snap = {
        let ctl = weather_ctl.lock().unwrap_or_else(|e| e.into_inner());
        world_json(&server.world(), &ctl)
    };
    let state = json!({
        "at": std::time::SystemTime::now().duration_since(std::time::UNIX_EPOCH).map(|d| d.as_secs()).unwrap_or(0),
        "world": w_snap,
        "players": players,
        "objects": objects,
    });
    let file = dir.join("world-state.json");
    std::fs::write(&file, format!("{state:#}\n"))?;
    Ok((file, objects.len(), players.len()))
}

/// One request: the answer, and the request's `id` to put in it.
fn answer(
    server: &Server,
    token: &str,
    bans_path: &Path,
    weather_ctl: &Arc<Mutex<WeatherController>>,
    auto_ctl: &Arc<Mutex<AutomationState>>,
    line: &str,
) -> (Value, Value) {
    let req: Value = match serde_json::from_str(line) {
        Ok(v) => v,
        Err(e) => return (err(format!("not JSON: {e}")), Value::Null),
    };
    let id = req.get("id").cloned().unwrap_or(Value::Null);
    if req.get("token").and_then(Value::as_str) != Some(token) {
        return (err("bad token"), id);
    }
    let text = |k: &str| req.get(k).and_then(Value::as_str).unwrap_or("").trim().to_owned();
    let port = |k: &str| req.get(k).and_then(Value::as_u64).map(|n| n as u32);
    let base_dir = bans_path.parent().unwrap_or(Path::new("."));
    let cmd = text("cmd");
    match cmd.as_str() {
        "status" => {
            let players = server.players();
            let objects = server.objects();
            let bans = read_bans(bans_path);
            let w_snap = {
                let ctl = weather_ctl.lock().unwrap_or_else(|e| e.into_inner());
                world_json(&server.world(), &ctl)
            };
            let a_snap = {
                let au = auto_ctl.lock().unwrap_or_else(|e| e.into_inner());
                au.status_json(base_dir)
            };
            (
                ok(json!({
                    "addr": server.addr.to_string(),
                    "fingerprint": server.fingerprint,
                    "players": players.len(),
                    "max_players": server.max_players(),
                    "objects": objects.len(),
                    "bans": bans.len(),
                    "locked": server.password().is_some(),
                    "police": server.police_on(),
                    "world": w_snap,
                    "automation": a_snap,
                })),
                id,
            )
        }
        "players" => {
            let list: Vec<Value> = server.players().iter().map(|p| player_json(server, p)).collect();
            (ok(json!(list)), id)
        }
        "kick" => {
            let who = text("who");
            match find_player(server, &who) {
                None => (err(format!("no player `{who}` in")), id),
                Some(p) => {
                    let reason = match text("reason") {
                        r if r.is_empty() => "kicked by an admin".to_owned(),
                        r => r,
                    };
                    let kicked = server.kick(p.id, &reason);
                    (ok(json!({ "kicked": kicked, "id": p.id, "name": p.name })), id)
                }
            }
        }
        "ban" => {
            let who = text("who");
            let reason = text("reason");
            // A key, in or out of the server: ban it as it is.
            let (key, name) = match find_player(server, &who) {
                Some(p) => (p.key.clone(), p.name.clone()),
                None if who.trim().len() >= 32 => (who.trim().to_ascii_lowercase(), String::new()),
                None => return (err(format!("no player `{who}` in, and `{who}` is no key")), id),
            };
            if key.is_empty() {
                return (err("no key"), id);
            }
            match ban(bans_path, &key, &name, &reason) {
                Ok(bans) => {
                    server.set_bans(ban_keys(&bans));
                    if let Some(p) = find_player(server, &key) {
                        server.kick(p.id, if reason.is_empty() { "banned" } else { &reason });
                    }
                    (ok(json!({ "key": key, "name": name, "bans": bans.len() })), id)
                }
                Err(e) => (err(format!("not saved: {e}")), id),
            }
        }
        "unban" => {
            let who = text("who");
            let key = find_player(server, &who).map(|p| p.key.clone()).unwrap_or_else(|| who.to_ascii_lowercase());
            match unban(bans_path, &key) {
                Ok(true) => {
                    let bans = read_bans(bans_path);
                    server.set_bans(ban_keys(&bans));
                    (ok(json!({ "key": key, "bans": bans.len() })), id)
                }
                Ok(false) => (err(format!("`{who}` is no ban")), id),
                Err(e) => (err(format!("not saved: {e}")), id),
            }
        }
        "bans" => (ok(json!(read_bans(bans_path))), id),
        "maxplayers" => match port("n") {
            None => (err("give `n`"), id),
            Some(0) => (err("at least one player"), id),
            Some(n) => (ok(json!({ "max_players": server.set_max_players(n as usize) })), id),
        },
        // Sets the password new joins must give: `{"cmd":"password","password":"x"}`,
        // an empty one (or `null`) opens the server again.
        "password" | "pass" => {
            let new = req.get("password").and_then(Value::as_str).map(str::trim).filter(|p| !p.is_empty() && *p != "none");
            let set = server.set_password(new);
            (ok(json!({ "locked": set.is_some() })), id)
        }
        "world" => {
            let sync_real_time = req
                .get("sync_real_time")
                .and_then(Value::as_bool)
                .unwrap_or(false);
            let time = req.get("time").and_then(Value::as_str).map(str::to_owned);
            let minute_ms = req
                .get("minute_ms")
                .and_then(Value::as_u64)
                .map(|n| n as u32)
                .or_else(|| sync_real_time.then_some(60_000));
            let ambient = req.get("ambient").and_then(Value::as_bool);
            let mode = match req.get("weather_mode").and_then(Value::as_str) {
                None => None,
                Some(m) => match WeatherMode::parse(m) {
                    Ok(v) => Some(v),
                    Err(e) => return (err(e), id),
                },
            };
            let weather_arg = req.get("weather").and_then(Value::as_str);
            let interval_mins = req.get("weather_interval_mins").and_then(Value::as_u64);
            let pool = req.get("weather_pool").and_then(Value::as_array).map(|arr| {
                arr.iter()
                    .filter_map(Value::as_str)
                    .map(str::to_owned)
                    .collect::<Vec<_>>()
            });
            let roll = req
                .get("weather_roll")
                .and_then(Value::as_bool)
                .unwrap_or(false);

            let has_weather_cfg = mode.is_some()
                || weather_arg.is_some()
                || interval_mins.is_some()
                || pool.is_some()
                || roll;
            if time.is_none() && minute_ms.is_none() && ambient.is_none() && !has_weather_cfg {
                let ctl = weather_ctl.lock().unwrap_or_else(|e| e.into_inner());
                return (ok(world_json(&server.world(), &ctl)), id);
            }

            let weather_hash_out = if has_weather_cfg {
                let mut ctl = weather_ctl.lock().unwrap_or_else(|e| e.into_inner());
                if roll && mode.is_none() && weather_arg.is_none() && pool.is_none() {
                    if let Some(mins) = interval_mins {
                        ctl.interval_secs = mins.clamp(1, 120) * 60;
                    }
                    ctl.mode = WeatherMode::Random;
                    Some(ctl.roll_now().1)
                } else {
                    match ctl.configure(mode, weather_arg, interval_mins, pool) {
                        Ok(h) => {
                            if roll && ctl.mode == WeatherMode::Random && h.is_none() {
                                Some(ctl.roll_now().1)
                            } else {
                                h
                            }
                        }
                        Err(e) => return (err(e), id),
                    }
                }
            } else {
                None
            };

            let mut bad = None;
            let world = server.set_world(|w| {
                if let Some(t) = &time {
                    bad = set_time(w, t).err();
                }
                if let Some(ms) = minute_ms {
                    w.ms_per_minute = ms;
                }
                if let Some(h) = weather_hash_out {
                    w.weather = h;
                }
                if let Some(a) = ambient {
                    w.ambient = a;
                }
            });
            match bad {
                Some(e) => (err(e), id),
                None => {
                    let ctl = weather_ctl.lock().unwrap_or_else(|e| e.into_inner());
                    (ok(world_json(&world, &ctl)), id)
                }
            }
        }
        "save" => match automation::rolling_save_snapshot(server, weather_ctl, base_dir, ROLLING_KEEP_LAST) {
            Ok((file, objects, players)) => (
                ok(json!({
                    "file": file.display().to_string(),
                    "objects": objects,
                    "players": players,
                    "snapshots_count": automation::count_snapshots(base_dir),
                })),
                id,
            ),
            Err(e) => (err(format!("not saved: {e}")), id),
        },
        "automation" => {
            let welcome = req.get("welcome_msg").and_then(Value::as_str).map(str::to_owned);
            let announce = req.get("announce_msg").and_then(Value::as_str).map(str::to_owned);
            let ann_mins = req.get("announce_interval_mins").and_then(Value::as_u64);
            let save_mins = req.get("auto_save_mins").and_then(Value::as_u64);
            if let Some(ref w) = welcome {
                server.set_welcome_msg(w);
            }
            let snap = {
                let mut au = auto_ctl.lock().unwrap_or_else(|e| e.into_inner());
                au.update(welcome, announce, ann_mins, save_mins);
                au.status_json(base_dir)
            };
            (ok(snap), id)
        }
        "gather" => {
            let who = text("who");
            match find_player(server, &who) {
                None => (err(format!("no player `{who}` in")), id),
                Some(p) => match server.gather_to(p.id) {
                    Ok((target, moved)) => (ok(json!({ "target": target, "moved": moved })), id),
                    Err(e) => (err(e), id),
                },
            }
        }
        "police" => {
            let on = req.get("on").and_then(Value::as_bool).unwrap_or(false);
            server.set_police(on);
            (ok(json!({ "police": on, "told": server.players().len() })), id)
        }
        "say" => {
            let say = text("text");
            if say.is_empty() {
                return (err("give `text`"), id);
            }
            let players = server.players();
            for p in &players {
                server.notice(p.id, &say);
            }
            (ok(json!({ "told": players.len() })), id)
        }
        "" => (err("give `cmd`"), id),
        other => (err(format!("no command `{other}`")), id),
    }
}
