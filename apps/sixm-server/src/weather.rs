//! The server's weather cycle: one weather for everyone, changing now and
//! then, as FiveM servers' weather scripts do. Without it each game ran its
//! own weather and players stood in sun and rain side by side.
//!
//! Each change has a timed server segment. Legacy receivers take the new weather at once.

use std::sync::Mutex;
use std::sync::atomic::{AtomicBool, Ordering};
use std::time::{Duration, Instant};

use larp_net::World;
use larp_net::server::Handle;

/// The weathers this game takes (each set live and read back as changed,
/// 2026-12-12) and the ones each may turn to. `hurricane` works too but is
/// left to admins (`weather hurricane`).
const STEPS: &[(&str, &[&str])] = &[
    ("sunny", &["sunny", "clear", "clear"]),
    ("clear", &["clear", "sunny", "clouds"]),
    ("clouds", &["clouds", "clear", "overcast", "sunny"]),
    ("overcast", &["overcast", "clouds", "drizzle", "fog"]),
    ("fog", &["fog", "overcast", "clouds"]),
    ("drizzle", &["drizzle", "overcast", "rain", "clouds"]),
    ("rain", &["rain", "drizzle", "thunder", "overcast"]),
    ("thunder", &["thunder", "rain", "rain"]),
];
/// Where a cycle starts: fair weather.
const START: &[&str] = &["sunny", "clear", "clear", "clouds"];
/// How long one weather holds, real minutes.
const HOLD_MIN: u64 = 8;
const HOLD_MAX: u64 = 20;
/// Default smooth transition duration in seconds between weathers.
pub const DEFAULT_TRANSITION_SECS: u64 = 60;

/// Whether the cycle runs (`weather cycle`); a weather named by hand stops it.
static ON: AtomicBool = AtomicBool::new(false);
/// The weather now and when it changes next.
static NOW: Mutex<Option<(&'static str, Instant)>> = Mutex::new(None);
/// Mode, optional fixed interval override (secs), and optional pool filter.
static CFG: Mutex<WeatherConfig> = Mutex::new(WeatherConfig::new());

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum WeatherMode {
    Native,
    Random,
    Fixed,
}

impl WeatherMode {
    pub fn parse(raw: &str) -> Result<Self, String> {
        match raw.trim().to_ascii_lowercase().as_str() {
            "native" | "none" | "game" | "local" => Ok(Self::Native),
            "random" | "cycle" | "auto" | "dynamic" => Ok(Self::Random),
            "fixed" | "manual" | "lock" => Ok(Self::Fixed),
            other => Err(format!("unknown weather mode `{other}` (use native, random, or fixed)")),
        }
    }

    pub const fn as_str(self) -> &'static str {
        match self {
            Self::Native => "native",
            Self::Random => "random",
            Self::Fixed => "fixed",
        }
    }
}

struct WeatherConfig {
    mode: WeatherMode,
    interval_secs: Option<u64>,
    transition_secs: Option<u64>,
    pool: Vec<&'static str>,
}

impl WeatherConfig {
    const fn new() -> Self {
        Self {
            mode: WeatherMode::Random,
            interval_secs: None,
            transition_secs: None,
            pool: Vec::new(),
        }
    }

    fn hold_duration(&self, r: u64) -> Duration {
        match self.interval_secs {
            Some(secs) => Duration::from_secs(secs),
            None => hold(r),
        }
    }

    fn pick_initial(&self, r: u64) -> &'static str {
        if self.pool.is_empty() {
            pick(START, r)
        } else {
            pick(&self.pool, r)
        }
    }

    fn pick_next(&self, current: &str, r: u64) -> &'static str {
        if self.pool.is_empty() {
            return next(current, r);
        }
        let step_targets = if current == "hurricane" {
            &["thunder", "rain"][..]
        } else {
            STEPS.iter().find(|(w, _)| *w == current).map_or(START, |(_, to)| *to)
        };
        let filtered_steps: Vec<&'static str> = step_targets
            .iter()
            .copied()
            .filter(|cand| *cand != current && self.pool.contains(cand))
            .collect();
        if !filtered_steps.is_empty() {
            return pick(&filtered_steps, r);
        }
        let others: Vec<&'static str> = self
            .pool
            .iter()
            .copied()
            .filter(|cand| *cand != current)
            .collect();
        if !others.is_empty() {
            pick(&others, r)
        } else {
            self.pool[0]
        }
    }
}

/// Maps FiveM/GTA/SixM weather aliases to the game weathers validated in `STEPS`.
pub fn normalize_name(raw: &str) -> Option<&'static str> {
    let low = raw.trim().to_ascii_lowercase();
    match low.as_str() {
        "extrasunny" | "sunny" => Some("sunny"),
        "clear" => Some("clear"),
        "clouds" => Some("clouds"),
        "overcast" => Some("overcast"),
        "fog" | "foggy" | "smog" => Some("fog"),
        "drizzle" | "clearing" => Some("drizzle"),
        "rain" => Some("rain"),
        "thunder" | "thunderstorm" => Some("thunder"),
        "hurricane" => Some("hurricane"),
        _ => None,
    }
}

fn sanitize_pool(items: Vec<String>) -> Vec<&'static str> {
    let mut out = Vec::new();
    for item in items {
        if let Some(canon) = normalize_name(&item)
            && !out.contains(&canon)
        {
            out.push(canon);
        }
    }
    out
}

/// Two endpoint selectors cannot express a third weather interrupting a live blend.
static PENDING: Mutex<Option<u32>> = Mutex::new(None);

/// Held while a weather is decided and set: the server's beat, its window and
/// scripts all do both, and an older decision must not land on a newer one.
static DECIDING: Mutex<()> = Mutex::new(());

fn deciding() -> std::sync::MutexGuard<'static, ()> {
    DECIDING.lock().unwrap_or_else(|e| e.into_inner())
}

fn request_into(w: &mut larp_net::World, to: u32, instant: bool, pending: &mut Option<u32>) -> bool {
    if !instant && to != 0 && w.weather_segment.is_some_and(|s| s.duration_ms > 0 && s.fraction() < 1.0) {
        *pending = (w.weather != to).then_some(to);
        return pending.is_some();
    }
    *pending = None;
    // There already, and no change running: nothing to tell anyone.
    if w.weather != to || w.weather_segment.is_none_or(|s| s.fraction() < 1.0) {
        change(w, to, instant);
    }
    false
}

fn request(w: &mut larp_net::World, to: u32, instant: bool) -> bool {
    request_into(w, to, instant, &mut PENDING.lock().unwrap_or_else(|e| e.into_inner()))
}

fn pending(w: &larp_net::World) -> Option<u32> {
    if w.weather_segment.is_some_and(|s| s.fraction() < 1.0) { return None; }
    PENDING.lock().unwrap_or_else(|e| e.into_inner()).take()
}

/// Configured smooth transition duration in milliseconds (clamped 5..=300 s, default 60 s).
pub fn transition_ms() -> u32 {
    let secs = CFG
        .lock()
        .unwrap_or_else(|e| e.into_inner())
        .transition_secs
        .unwrap_or(DEFAULT_TRANSITION_SECS)
        .clamp(5, 300);
    (secs * 1000) as u32
}

/// The world snapshot advances the monotonic anchor independently of game time.
pub fn change(w: &mut larp_net::World, to: u32, instant: bool) {
    static EPOCH: std::sync::OnceLock<u64> = std::sync::OnceLock::new();
    let old = w.weather_segment;
    let from = old.map_or(w.weather, |s| s.dominant());
    let start_ms = old.map_or(0, |s| s.sample_ms);
    let cut = instant || from == 0 || to == 0 || from == to;
    w.weather_segment = Some(larp_net::proto::WeatherSegment {
        epoch: *EPOCH.get_or_init(random), revision: old.map_or(1, |s| s.revision.saturating_add(1)),
        from: if cut { to } else { from }, to, start_ms, duration_ms: if cut { 0 } else { transition_ms() }, sample_ms: start_ms,
    });
    w.weather = to; // Legacy readers ignore the extra JSON member.
}

fn random() -> u64 {
    // Enough for picking weathers: the clock's nanoseconds, mixed.
    let mut x = std::time::SystemTime::now().duration_since(std::time::UNIX_EPOCH).map_or(1, |d| d.as_nanos() as u64) | 1;
    x ^= x << 13;
    x ^= x >> 7;
    x ^= x << 17;
    x
}

fn pick<'a>(from: &[&'a str], r: u64) -> &'a str {
    from[(r % from.len() as u64) as usize]
}

fn hold(r: u64) -> Duration {
    Duration::from_secs(60 * (HOLD_MIN + r % (HOLD_MAX - HOLD_MIN + 1)))
}

/// The next weather after `now`.
fn next(now: &str, r: u64) -> &'static str {
    let to = if now == "hurricane" {
        &["thunder", "rain"][..]
    } else {
        STEPS.iter().find(|(w, _)| *w == now).map_or(START, |(_, to)| *to)
    };
    let name = pick(to, r);
    STEPS.iter().map(|(w, _)| *w).find(|w| *w == name).unwrap_or("clear")
}

/// Starts the cycle: the weather to set now (its name).
pub fn start() -> &'static str {
    ON.store(true, Ordering::Relaxed);
    let r = random();
    let (first, dur) = {
        let mut cfg = CFG.lock().unwrap_or_else(|e| e.into_inner());
        cfg.mode = WeatherMode::Random;
        (cfg.pick_initial(r), cfg.hold_duration(r >> 8))
    };
    *NOW.lock().unwrap_or_else(|e| e.into_inner()) = Some((first, Instant::now() + dur));
    first
}

fn stop(mode: WeatherMode) {
    ON.store(false, Ordering::Relaxed);
    CFG.lock().unwrap_or_else(|e| e.into_inner()).mode = mode;
}

/// Sets one weather for good. `true`: it waits for the running change to end.
pub fn set(server: &Handle, to: u32, instant: bool) -> (World, bool) {
    let _one = deciding();
    stop(if to == 0 { WeatherMode::Native } else { WeatherMode::Fixed });
    let mut queued = false;
    let w = server.set_world(|w| queued = request(w, to, instant));
    (w, queued)
}

/// Starts the cycle (again). `true`: its first weather waits for the running
/// change to end.
pub fn cycle(server: &Handle) -> (World, bool) {
    let _one = deciding();
    begin_cycle(server, false)
}

/// With [`DECIDING`] held.
fn begin_cycle(server: &Handle, instant: bool) -> (World, bool) {
    let to = crate::joaat(start());
    let mut queued = false;
    let w = server.set_world(|w| queued = request(w, to, instant));
    (w, queued)
}

/// Called often: sets a weather that waited, and the cycle's next when it is
/// time (its name).
pub fn beat(server: &Handle) -> Option<(&'static str, World)> {
    let _one = deciding();
    server.set_world(|w| if let Some(to) = pending(w) { change(w, to, false) });
    let name = due()?;
    Some((name, server.set_world(|w| { request(w, crate::joaat(name), false); })))
}

/// Smoothly rolls to another weather in random/cycle mode.
pub fn roll_now(server: &Handle) -> (&'static str, World) {
    let _one = deciding();
    roll_inner(server, false)
}

fn roll_inner(server: &Handle, instant: bool) -> (&'static str, World) {
    ON.store(true, Ordering::Relaxed);
    let r = random();
    let cur_world = server.world().weather;
    let cur_name = name_of(cur_world).filter(|n| *n != "none");
    let (to, dur) = {
        let mut cfg = CFG.lock().unwrap_or_else(|e| e.into_inner());
        cfg.mode = WeatherMode::Random;
        let current = cur_name.unwrap_or_else(|| {
            NOW.lock()
                .unwrap_or_else(|e| e.into_inner())
                .map(|(w, _)| w)
                .unwrap_or("sunny")
        });
        let mut picked = cfg.pick_next(current, r);
        if picked == current && cfg.pool.is_empty() {
            let step_targets = if current == "hurricane" {
                &["thunder", "rain"][..]
            } else {
                STEPS.iter().find(|(w, _)| *w == current).map_or(START, |(_, to)| *to)
            };
            let others: Vec<&'static str> = step_targets.iter().copied().filter(|c| *c != current).collect();
            if !others.is_empty() {
                picked = pick(&others, r >> 4);
            }
        }
        (picked, cfg.hold_duration(r >> 8))
    };
    *NOW.lock().unwrap_or_else(|e| e.into_inner()) = Some((to, Instant::now() + dur));
    let w = server.set_world(|w| {
        request(w, crate::joaat(to), instant);
    });
    (to, w)
}

/// Initial weather configuration from CLI/`server.toml` before serving starts.
pub fn configure_init(
    mode: Option<WeatherMode>,
    weather_arg: Option<&str>,
    interval_mins: Option<u64>,
    transition_secs: Option<u64>,
    pool: Option<Vec<String>>,
) -> Result<u32, String> {
    {
        let mut cfg = CFG.lock().unwrap_or_else(|e| e.into_inner());
        if let Some(m) = interval_mins {
            cfg.interval_secs = Some(m.clamp(1, 120) * 60);
        }
        if let Some(s) = transition_secs {
            cfg.transition_secs = Some(s.clamp(5, 300));
        }
        if let Some(items) = pool {
            cfg.pool = sanitize_pool(items);
        }
    }
    let resolved_mode = match (mode, weather_arg.map(str::trim).filter(|s| !s.is_empty())) {
        (Some(m), _) => m,
        (None, Some("cycle")) | (None, None) => WeatherMode::Random,
        (None, Some(w)) if w.eq_ignore_ascii_case("none") => WeatherMode::Native,
        (None, Some(_)) => WeatherMode::Fixed,
    };
    match resolved_mode {
        WeatherMode::Native => {
            stop(WeatherMode::Native);
            Ok(0)
        }
        WeatherMode::Random => Ok(crate::joaat(start())),
        WeatherMode::Fixed => {
            stop(WeatherMode::Fixed);
            let w_str = weather_arg.map(str::trim).filter(|s| !s.is_empty()).unwrap_or("sunny");
            if let Some(canon) = normalize_name(w_str) {
                Ok(crate::joaat(canon))
            } else {
                crate::weather_hash(w_str)
            }
        }
    }
}

/// Dynamically reconfigures weather mode, fixed weather, interval, transition duration, or pool at runtime.
pub fn configure(
    server: &Handle,
    mode: Option<WeatherMode>,
    weather_arg: Option<&str>,
    interval_mins: Option<u64>,
    transition_secs: Option<u64>,
    pool: Option<Vec<String>>,
    roll: bool,
    instant: bool,
) -> Result<World, String> {
    let _one = deciding();
    let target_mode = {
        let mut cfg = CFG.lock().unwrap_or_else(|e| e.into_inner());
        if let Some(m) = interval_mins {
            cfg.interval_secs = Some(m.clamp(1, 120) * 60);
        }
        if let Some(s) = transition_secs {
            cfg.transition_secs = Some(s.clamp(5, 300));
        }
        if let Some(items) = pool {
            cfg.pool = sanitize_pool(items);
        }
        if let Some(m) = mode {
            cfg.mode = m;
        } else if let Some(w) = weather_arg.map(str::trim).filter(|s| !s.is_empty()) {
            cfg.mode = if w.eq_ignore_ascii_case("none") {
                WeatherMode::Native
            } else if w.eq_ignore_ascii_case("cycle") {
                WeatherMode::Random
            } else {
                WeatherMode::Fixed
            };
        }
        cfg.mode
    };
    match target_mode {
        WeatherMode::Native => {
            stop(WeatherMode::Native);
            Ok(server.set_world(|w| {
                request(w, 0, true);
            }))
        }
        WeatherMode::Fixed => {
            stop(WeatherMode::Fixed);
            let raw = weather_arg
                .map(str::trim)
                .filter(|s| !s.is_empty())
                .unwrap_or("sunny");
            let hash = if let Some(canon) = normalize_name(raw) {
                crate::joaat(canon)
            } else {
                crate::weather_hash(raw)?
            };
            Ok(server.set_world(|w| {
                request(w, hash, instant);
            }))
        }
        WeatherMode::Random => {
            if roll || !cycling() {
                return Ok(roll_inner(server, instant).1);
            }
            if interval_mins.is_some() {
                let dur = CFG.lock().unwrap_or_else(|e| e.into_inner()).hold_duration(random() >> 8);
                let mut now = NOW.lock().unwrap_or_else(|e| e.into_inner());
                if let Some((cur, until)) = &mut *now {
                    let candidate = Instant::now() + dur;
                    if *until > candidate {
                        *until = candidate;
                    }
                    let _ = cur;
                }
            }
            Ok(server.world())
        }
    }
}

/// JSON summary for `SixM-Pro-Server` (`name`, `mode`, `interval_mins`, `next_in_secs`, `pool`).
pub fn status_json(current_hash: u32) -> serde_json::Value {
    let cfg = CFG.lock().unwrap_or_else(|e| e.into_inner());
    let next_in_secs = if ON.load(Ordering::Relaxed) && cfg.mode == WeatherMode::Random {
        NOW.lock()
            .unwrap_or_else(|e| e.into_inner())
            .map_or(0, |(_, until)| until.saturating_duration_since(Instant::now()).as_secs())
    } else {
        0
    };
    let interval_mins = cfg.interval_secs.map_or(15, |s| (s / 60).max(1));
    let transition_secs = cfg.transition_secs.unwrap_or(DEFAULT_TRANSITION_SECS).clamp(5, 300);
    let name = name_of(current_hash)
        .map(str::to_owned)
        .unwrap_or_else(|| format!("0x{current_hash:08x}"));
    let pool: Vec<&str> = if cfg.pool.is_empty() {
        STEPS.iter().map(|(w, _)| *w).collect()
    } else {
        cfg.pool.clone()
    };
    serde_json::json!({
        "name": name,
        "mode": cfg.mode.as_str(),
        "interval_mins": interval_mins,
        "transition_secs": transition_secs,
        "next_in_secs": next_in_secs,
        "pool": pool,
    })
}

/// The weather to change to, when it is time.
fn due() -> Option<&'static str> {
    if !ON.load(Ordering::Relaxed) {
        return None;
    }
    let mut now = NOW.lock().unwrap_or_else(|e| e.into_inner());
    let (current, until) = (*now)?;
    if Instant::now() < until {
        return None;
    }
    let r = random();
    let (to, dur) = {
        let cfg = CFG.lock().unwrap_or_else(|e| e.into_inner());
        (cfg.pick_next(current, r), cfg.hold_duration(r >> 8))
    };
    *now = Some((to, Instant::now() + dur));
    (to != current).then_some(to)
}

/// Whether the weather changes by itself.
pub fn cycling() -> bool {
    ON.load(Ordering::Relaxed)
}

/// The weathers scripts and admins may name: the cycle's and `hurricane`.
pub fn names() -> impl Iterator<Item = &'static str> {
    STEPS.iter().map(|(w, _)| *w).chain(["hurricane"])
}

/// The name of a weather's hash, `none` for each game's own.
pub fn name_of(hash: u32) -> Option<&'static str> {
    if hash == 0 { Some("none") } else { names().find(|n| crate::joaat(n) == hash) }
}

/// A weather by name, `none` or `cycle`, for scripts. `Ok(true)`: it waits for
/// the running change to end. A name the game doesn't have is refused, since
/// its hash would quietly do nothing.
pub fn choose(server: &Handle, name: &str, instant: bool) -> Result<bool, String> {
    let name = name.trim().to_ascii_lowercase();
    let to = match name.as_str() {
        "cycle" => {
            let _one = deciding();
            return Ok(!cycling() && begin_cycle(server, instant).1);
        }
        "none" => return Ok(set(server, 0, instant).1),
        n => names().find(|w| *w == n).ok_or_else(|| format!("no weather `{n}`: {} none cycle", names().collect::<Vec<_>>().join(" ")))?,
    };
    Ok(set(server, crate::joaat(to), instant).1)
}

/// `weather` with nothing after it: what the cycle is doing.
pub fn report() -> String {
    match *NOW.lock().unwrap_or_else(|e| e.into_inner()) {
        Some((w, until)) if ON.load(Ordering::Relaxed) => {
            format!("weather cycle: {w} for {} more min", until.saturating_duration_since(Instant::now()).as_secs() / 60)
        }
        _ => "weather cycle off".into(),
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn steps_stay_among_known_weathers() {
        for (w, to) in STEPS {
            for t in *to {
                assert!(STEPS.iter().any(|(x, _)| x == t), "{w} -> {t}");
            }
            for r in 0..20 {
                assert!(STEPS.iter().any(|(x, _)| *x == next(w, r)));
            }
        }
        assert!(START.iter().all(|s| STEPS.iter().any(|(x, _)| x == s)));
        // No jump from sun straight to a storm.
        for r in 0..50 {
            assert_ne!(next("sunny", r), "thunder");
            assert_ne!(next("clear", r), "rain");
        }
    }

    #[test]
    fn a_weather_holds_minutes() {
        for r in 0..100 {
            let h = hold(r).as_secs();
            assert!((HOLD_MIN * 60..=HOLD_MAX * 60).contains(&h));
        }
    }

    #[test]
    fn tab_offers_the_weathers_this_server_knows() {
        // The stock world resource's /weather lists them for the chat's Tab.
        let (_, source) = crate::config::bundled_files()
            .iter()
            .find(|(p, _)| *p == "world/server.luau")
            .expect("the world resource");
        let vm = sixm_script::Vm::new("world", sixm_script::Limits::SERVER, |_| {}).unwrap();
        vm.load("server.luau", source).unwrap();
        let words = vm.command_info("weather").unwrap().complete;
        let mut known: Vec<&str> = names().chain(["cycle", "none"]).collect();
        let mut listed: Vec<&str> = words[0].iter().map(String::as_str).collect();
        known.sort_unstable();
        listed.sort_unstable();
        assert_eq!(listed, known);
        assert_eq!(words[1], ["now"]);
    }

    #[test]
    fn weather_mode_aliases_and_pool_filtering_work() {
        assert_eq!(WeatherMode::parse("random").unwrap(), WeatherMode::Random);
        assert_eq!(WeatherMode::parse("cycle").unwrap(), WeatherMode::Random);
        assert_eq!(WeatherMode::parse("fixed").unwrap(), WeatherMode::Fixed);
        assert_eq!(WeatherMode::parse("native").unwrap(), WeatherMode::Native);
        assert!(WeatherMode::parse("invalid").is_err());

        let pool = sanitize_pool(vec![
            "extrasunny".into(),
            "foggy".into(),
            "smog".into(),
            "clearing".into(),
            "rain".into(),
        ]);
        assert_eq!(pool, vec!["sunny", "fog", "drizzle", "rain"]);

        let cfg = WeatherConfig {
            mode: WeatherMode::Random,
            interval_secs: Some(600),
            transition_secs: None,
            pool,
        };
        for r in 0..25 {
            let picked = cfg.pick_next("sunny", r);
            assert_ne!(picked, "sunny");
            assert!(cfg.pool.contains(&picked));
        }

        let snap = status_json(crate::joaat("clear"));
        assert_eq!(snap["name"], "clear");
        assert!(snap["mode"].is_string());
        assert!(snap["pool"].is_array());
    }
}

#[cfg(test)]
mod segment_tests {
    use super::*;
    static TEST_CFG_LOCK: Mutex<()> = Mutex::new(());

    #[test]
    fn no_third_type_jump_during_transition() {
        let _g = TEST_CFG_LOCK.lock().unwrap_or_else(|e| e.into_inner());
        CFG.lock().unwrap_or_else(|e| e.into_inner()).transition_secs = None;
        let mut w=larp_net::World::default();
        let mut pending=None;
        assert!(!request_into(&mut w,1,false,&mut pending));
        let there=w;
        assert!(!request_into(&mut w,1,false,&mut pending));
        assert_eq!(w,there,"asked for again: nothing to send");
        assert!(!request_into(&mut w,2,false,&mut pending));
        w=w.advanced(Duration::from_secs(10));
        let before=w;
        assert!(request_into(&mut w,3,false,&mut pending));
        assert_eq!((w,pending),(before,Some(3)));
        assert!(!request_into(&mut w,4,true,&mut pending));
        assert_eq!(pending,None);
        assert_eq!(w.weather_segment.unwrap().duration_ms,0);
    }
    #[test]
    fn cut_blend_interrupt_release_and_reacquire() {
        let _g = TEST_CFG_LOCK.lock().unwrap_or_else(|e| e.into_inner());
        CFG.lock().unwrap_or_else(|e| e.into_inner()).transition_secs = None;
        let mut w=larp_net::World::default();
        change(&mut w,1,false);
        let first=w.weather_segment.unwrap();
        assert_eq!((first.from,first.to,first.fraction()),(1,1,1.0));
        change(&mut w,2,false);
        w=w.advanced(Duration::from_secs(40));
        change(&mut w,3,false);
        let swapped=w.weather_segment.unwrap();
        assert_eq!((swapped.from,swapped.to,swapped.revision),(2,3,3));
        assert_eq!(swapped.epoch,first.epoch);
        change(&mut w,1,true);
        assert_eq!(w.weather_segment.unwrap().duration_ms,0);
        change(&mut w,0,false);
        assert_eq!(w.weather,0);
        change(&mut w,4,false);
        assert_eq!(w.weather_segment.unwrap().from,4);
    }

    #[test]
    fn configure_instant_overrides_in_flight_blend() {
        let _g = TEST_CFG_LOCK.lock().unwrap_or_else(|e| e.into_inner());
        CFG.lock().unwrap_or_else(|e| e.into_inner()).transition_secs = None;
        let rt = tokio::runtime::Runtime::new().unwrap();
        let options = larp_net::server::ServerOptions {
            bind: "127.0.0.1:0".parse().unwrap(),
            max_players: 4,
            ..Default::default()
        };
        let server = rt.block_on(larp_net::server::start(options, |_| {})).unwrap();
        let handle = server.handle();
        // Start an active 60s blend from sunny -> overcast.
        let _ = configure(&handle, Some(WeatherMode::Fixed), Some("sunny"), None, None, None, false, true).unwrap();
        let _ = configure(&handle, Some(WeatherMode::Fixed), Some("overcast"), None, None, None, false, false).unwrap();
        assert_eq!(handle.world().weather_segment.unwrap().duration_ms, 60_000);

        // Fixed + instant=true cuts immediately to rain with duration_ms == 0.
        let fixed = configure(&handle, Some(WeatherMode::Fixed), Some("rain"), None, None, None, false, true).unwrap();
        assert_eq!(fixed.weather, crate::joaat("rain"));
        assert_eq!(fixed.weather_segment.unwrap().duration_ms, 0);

        // Custom transition_secs=15 applies on smooth Fixed switch (instant=false) and Random + roll.
        let smooth15 = configure(&handle, Some(WeatherMode::Fixed), Some("clear"), None, Some(15), None, false, false).unwrap();
        assert_eq!(smooth15.weather_segment.unwrap().duration_ms, 15_000);
        let rolled = configure(&handle, Some(WeatherMode::Random), None, None, None, None, true, true).unwrap();
        assert_ne!(rolled.weather, 0);
        assert_eq!(rolled.weather_segment.unwrap().duration_ms, 0);

        // Direct roll_now after an immediate state is smooth by default and restores default 60s.
        CFG.lock().unwrap_or_else(|e| e.into_inner()).transition_secs = None;
        let _ = configure(&handle, Some(WeatherMode::Fixed), Some("sunny"), None, None, None, false, true).unwrap();
        let (_, smooth_roll) = roll_now(&handle);
        assert_eq!(smooth_roll.weather_segment.unwrap().duration_ms, 60_000);
    }
}
