//! Local TCP JSON control channel for `SixM-Pro-Server` (`127.0.0.1` loopback).
//! Reads auth token from `control.token` beside `bans.json` / `server.toml`.

use std::net::SocketAddr;
use std::path::{Path, PathBuf};
use std::sync::{Arc, Mutex};

use larp_net::World;
use larp_net::server::Handle;
use serde_json::{Value, json};
use tokio::io::{AsyncBufReadExt, AsyncWriteExt, BufReader};
use tokio::net::{TcpListener, TcpStream};

use crate::automation::{self, AutomationState, ROLLING_KEEP_LAST};
use crate::weather::{self, WeatherMode};

/// Token file name written beside `bans.json` and `server.toml`.
pub const TOKEN_FILE: &str = "control.token";
/// Maximum line-delimited JSON requests processed per loopback connection.
const MAX_LINES: usize = 4096;

#[derive(Clone)]
pub struct ControlTarget {
    pub handle: Handle,
    pub addr: SocketAddr,
    pub fingerprint: String,
}

fn ensure_token(path: &Path) -> std::io::Result<String> {
    if let Ok(text) = std::fs::read_to_string(path) {
        let trimmed = text.trim().to_owned();
        if !trimmed.is_empty() {
            return Ok(trimmed);
        }
    }
    let identity = larp_net::Identity::generate()
        .map_err(|e| std::io::Error::other(format!("token rng: {e}")))?;
    let hex = identity.public_hex();
    let text = hex[..32.min(hex.len())].to_owned();
    std::fs::write(path, format!("{text}\n"))?;
    Ok(text)
}

/// Spawns the loopback control listener on `bind` (`host:port`).
pub fn spawn(
    target: ControlTarget,
    bind: String,
    bans_path: PathBuf,
    auto_ctl: Arc<Mutex<AutomationState>>,
) {
    let token_path = bans_path.with_file_name(TOKEN_FILE);
    let token = match ensure_token(&token_path) {
        Ok(t) => t,
        Err(e) => return eprintln!("control: {}: {e}", token_path.display()),
    };
    let addr = match larp_net::client::resolve(&bind) {
        Ok(a) => a,
        Err(e) => return eprintln!("control: --control {bind}: {e}"),
    };
    if !addr.ip().is_loopback() {
        eprintln!(
            "control: {addr} is not a loopback address: any reachable host could manage the server"
        );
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
                    if !from.ip().is_loopback() {
                        continue;
                    }
                    let (target, token, bans_path, auto_ctl) = (
                        target.clone(),
                        token.clone(),
                        bans_path.clone(),
                        auto_ctl.clone(),
                    );
                    tokio::spawn(handle_conn(stream, target, token, bans_path, auto_ctl));
                }
                Err(e) => {
                    eprintln!("control: {e}");
                    tokio::time::sleep(std::time::Duration::from_millis(200)).await;
                }
            }
        }
    });
}

async fn handle_conn(
    stream: TcpStream,
    target: ControlTarget,
    token: Arc<String>,
    bans_path: PathBuf,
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
        let (mut reply, id) = answer(&target, &token, &bans_path, &auto_ctl, &line);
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

fn world_json(w: &World) -> Value {
    let ws = weather::status_json(w.weather);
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
        "weather_transition_secs": ws["transition_secs"],
        "weather_next_secs": ws["next_in_secs"],
        "weather_pool": ws["pool"],
        "ambient": w.ambient,
    })
}

/// Writes current world, online players, and shared objects to `world-state.json`.
pub fn save_state(handle: &Handle, dir: &Path) -> std::io::Result<(PathBuf, usize, usize)> {
    let objects: Vec<Value> = handle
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
    let players = handle.players_detail();
    let w_snap = world_json(&handle.world());
    let state = json!({
        "at": std::time::SystemTime::now()
            .duration_since(std::time::UNIX_EPOCH)
            .map(|d| d.as_secs())
            .unwrap_or(0),
        "world": w_snap,
        "players": players,
        "objects": objects,
    });
    let file = dir.join("world-state.json");
    std::fs::write(&file, format!("{state:#}\n"))?;
    Ok((file, objects.len(), players.len()))
}

fn answer(
    target: &ControlTarget,
    token: &str,
    bans_path: &Path,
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
    let handle = &target.handle;
    let cmd = text("cmd");
    match cmd.as_str() {
        "status" => {
            let players = handle.players();
            let objects = handle.objects();
            let bans = handle.bans_json();
            let w_snap = world_json(&handle.world());
            let a_snap = {
                let au = auto_ctl.lock().unwrap_or_else(|e| e.into_inner());
                au.status_json(base_dir)
            };
            (
                ok(json!({
                    "addr": target.addr.to_string(),
                    "fingerprint": target.fingerprint,
                    "players": players.len(),
                    "max_players": handle.max_players(),
                    "objects": objects.len(),
                    "bans": bans.len(),
                    "locked": handle.has_password(),
                    "police": handle.police(),
                    "world": w_snap,
                    "automation": a_snap,
                    "build": larp_net::BUILD,
                    "protocol": larp_net::proto::VERSION,
                })),
                id,
            )
        }
        "players" => (ok(json!(handle.players_detail())), id),
        "kick" => {
            let who = text("who");
            let reason = text("reason");
            match handle.kick_by_query(&who, &reason) {
                Ok((pid, name)) => (ok(json!({ "kicked": true, "id": pid, "name": name })), id),
                Err(e) => (err(e), id),
            }
        }
        "ban" => {
            let who = text("who");
            let reason = text("reason");
            match handle.ban_by_query(&who, "console", &reason) {
                Ok((key, name, count)) => (ok(json!({ "key": key, "name": name, "bans": count })), id),
                Err(e) => (err(e), id),
            }
        }
        "unban" => {
            let who = text("who");
            match handle.unban_by_query(&who) {
                Ok(count) => (ok(json!({ "key": who, "bans": count })), id),
                Err(e) => (err(e), id),
            }
        }
        "bans" => (ok(json!(handle.bans_json())), id),
        "maxplayers" => match port("n") {
            None => (err("give `n`"), id),
            Some(0) => (err("at least one player"), id),
            Some(n) => (ok(json!({ "max_players": handle.set_max_players(n as usize) })), id),
        },
        "password" | "pass" => {
            let new = req.get("password").and_then(Value::as_str);
            (ok(json!({ "locked": handle.set_password(new) })), id)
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
            let transition_secs = req.get("weather_transition_secs").and_then(Value::as_u64);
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
            let instant = req
                .get("instant")
                .and_then(Value::as_bool)
                .unwrap_or_else(|| matches!(mode, Some(WeatherMode::Native)));
            let has_weather_cfg = mode.is_some()
                || weather_arg.is_some()
                || interval_mins.is_some()
                || transition_secs.is_some()
                || pool.is_some()
                || roll;

            if time.is_none() && minute_ms.is_none() && ambient.is_none() && !has_weather_cfg {
                return (ok(world_json(&handle.world())), id);
            }

            if has_weather_cfg
                && let Err(e) = weather::configure(
                    handle,
                    mode,
                    weather_arg,
                    interval_mins,
                    transition_secs,
                    pool,
                    roll,
                    instant,
                )
            {
                return (err(e), id);
            }

            let mut bad = None;
            let world = handle.set_world(|w| {
                if let Some(t) = &time {
                    bad = crate::set_time(w, t).err();
                }
                if let Some(ms) = minute_ms {
                    w.ms_per_minute = ms;
                }
                if let Some(a) = ambient {
                    w.ambient = a;
                }
            });
            match bad {
                Some(e) => (err(e), id),
                None => (ok(world_json(&world)), id),
            }
        }
        "save" => match automation::rolling_save_snapshot(handle, base_dir, ROLLING_KEEP_LAST) {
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
                handle.set_welcome_msg(w);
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
            let players = handle.players();
            let q = who.trim();
            let id_num = q.trim_start_matches('#').parse::<u32>().ok();
            let found = players
                .iter()
                .find(|p| Some(p.id) == id_num)
                .or_else(|| players.iter().find(|p| p.name.eq_ignore_ascii_case(q)))
                .or_else(|| players.iter().find(|p| p.key.eq_ignore_ascii_case(q)))
                .cloned();
            match found {
                None => (err(format!("no player `{who}` in")), id),
                Some(p) => match handle.gather_to(p.id) {
                    Ok((target_name, moved)) => (ok(json!({ "target": target_name, "moved": moved })), id),
                    Err(e) => (err(e), id),
                },
            }
        }
        "police" => {
            let on = req.get("on").and_then(Value::as_bool).unwrap_or(false);
            handle.set_police(on);
            (ok(json!({ "police": on, "told": handle.players().len() })), id)
        }
        "say" => {
            let say = text("text");
            if say.is_empty() {
                return (err("give `text`"), id);
            }
            let told = handle.broadcast_notice(&say);
            (ok(json!({ "told": told })), id)
        }
        "" => (err("give `cmd`"), id),
        other => (err(format!("no command `{other}`")), id),
    }
}
