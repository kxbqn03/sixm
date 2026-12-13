//! `/tp <player>`: puts you beside another player.
//!
//! Arriving somewhere far at once makes the game load it all while still
//! holding where you were, which often crashed it. So the trip is in stages,
//! held still: high above where you are (the ground there is let go), then
//! high above where you are going (it loads from far, a little at a time),
//! then down. Others' puppets, cars and people are not made meanwhile.

use std::sync::{Mutex, PoisonError};
use std::time::{Duration, Instant};

use larp_mod_api::{Args, Guid, Mod, Vector3, game, natives as n};

use crate::{net, world};
#[path = "tp_target.rs"]
mod target;

/// How high above the ground the trip goes (m).
const HIGH: f32 = 350.0;
/// How long above where we were, above where we go, and set down there
/// before we are let go.
const LEAVE: Duration = Duration::from_millis(1200);
const APPROACH: Duration = Duration::from_millis(2000);
const LAND: Duration = Duration::from_millis(800);
/// After landing, how long before others' things are made again.
const SETTLE: Duration = Duration::from_secs(3);
/// A trip shorter than this (m) goes straight there.
const NEAR: f32 = 150.0;
/// Trips farther than this (m) fly through intermediate high-altitude hops
/// so the streaming/collision engine never swaps distant regions at once.
const SEGMENT_THRESHOLD: f32 = 1000.0;
const MAX_HOP_DIST: f32 = 900.0;
const HOP_WAIT: Duration = Duration::from_millis(1200);
const COLLISION_MAX_WAIT: Duration = Duration::from_secs(4);
/// Hard total watchdog so a teleport can never leave the player frozen indefinitely.
const MAX_TP_DURATION: Duration = Duration::from_secs(22);

#[derive(Clone, Copy, PartialEq)]
enum Stage {
    Leaving,
    Hopping,
    Above,
    Landing,
    Settling,
}

struct Held {
    entity: Guid,
    to: Vector3,
    probe_ground: bool,
    hops: Vec<Vector3>,
    hop_index: usize,
    stage: Stage,
    started_at: Instant,
    since: Instant,
    collision_wait_start: Option<Instant>,
    ground_tries: u8,
    settling_unfroze: bool,
}

static HELD: Mutex<Option<Held>> = Mutex::new(None);

fn held() -> std::sync::MutexGuard<'static, Option<Held>> {
    HELD.lock().unwrap_or_else(PoisonError::into_inner)
}

fn freeze(m: &Mod, entity: Guid, on: bool) {
    m.call(n::FREEZE_ENTITY_POSITION, &Args::new().guid(entity).bool(on));
}

fn unfreeze_all(m: &Mod, entity: Guid) {
    freeze(m, entity, false);
    if let Some(me) = game::player_ped(m) {
        if me != entity {
            freeze(m, me, false);
        }
        if let Some(car) = world::vehicle_of(m, me) {
            freeze(m, car, false);
            world::on_ground(m, car);
        }
    }
}

/// Force-clears any active teleport and unfreezes player + current vehicle immediately.
pub fn unfreeze_now(m: &Mod) {
    let active = held().take();
    *PLACE.lock().unwrap_or_else(PoisonError::into_inner) = None;
    *ASKED.lock().unwrap_or_else(PoisonError::into_inner) = None;
    if let Some(h) = active {
        unfreeze_all(m, h.entity);
    } else if let Some(me) = game::player_ped(m) {
        unfreeze_all(m, me);
    }
}

/// Whether a teleport is under way.
pub fn busy() -> bool {
    held().is_some()
}

/// Lets go at once (the mod is going).
pub fn stop(m: &Mod) {
    if let Some(h) = held().take() {
        if h.stage != Stage::Settling {
            world::set_coords(m, h.entity, h.to);
        }
        unfreeze_all(m, h.entity);
    }
}

fn high(at: Vector3) -> Vector3 {
    Vector3::new(at.x, at.y, at.z + HIGH)
}

fn build_waypoints(from: Vector3, to: Vector3) -> Vec<Vector3> {
    let dist = (to.x - from.x).hypot(to.y - from.y);
    if !dist.is_finite() || dist <= SEGMENT_THRESHOLD {
        return Vec::new();
    }
    let steps = (dist / MAX_HOP_DIST).ceil() as usize;
    let sky_z = from.z.max(to.z) + HIGH;
    (1..steps)
        .map(|i| {
            let t = i as f32 / steps as f32;
            Vector3::new(
                from.x + (to.x - from.x) * t,
                from.y + (to.y - from.y) * t,
                sky_z,
            )
        })
        .collect()
}

fn request_collision(m: &Mod, entity: Guid, at: Vector3) {
    m.call(n::SET_ENTITY_LOAD_COLLISION_FLAG, &Args::new().guid(entity).bool(true));
    m.call(n::REQUEST_COLLISION_AT_COORD, &Args::new().vector(at));
}

/// Goes to the player named by `who`: an id (`2`, `#2`) or the start of a name.
pub fn go(m: &Mod, who: &str) -> Result<String, String> {
    let v = net::view().ok_or("not connected")?;
    let id = target::resolve(who,v.id,v.players.values().map(|p|(p.id,p.name.as_str())))?;
    let player = v.players.get(&id).ok_or("That player is no longer visible.")?;
    let (s, received) = v.states.get(&id).ok_or("Player is visible, but no position has arrived yet.")?;
    if busy() { return Err("still teleporting".into()); }
    let [x,y,z]=target::destination(s.pos,received.elapsed())?;
    let to=Vector3::new(x,y,z);
    start(m, to, &format!("#{}", player.id), false)?;
    Ok(format!("teleporting to {} (#{})", player.name, player.id))
}

/// Sets off to `to`.
fn start(m: &Mod, to: Vector3, what: &str, probe_ground: bool) -> Result<(), String> {
    if busy() {
        return Err("still teleporting".into());
    }
    let me = game::player_ped(m).ok_or("no player")?;
    // A driver takes the car along; a passenger gets out of it.
    let entity = match world::vehicle_of(m, me) {
        Some(car) if world::seat_of(m, me, car) == Some(-1) => car,
        _ => me,
    };
    let from = game::coords(m, entity).ok_or("no position")?;
    let hops = build_waypoints(from, to);
    let (stage, first) = if from.distance(to) < NEAR { (Stage::Landing, to) } else { (Stage::Leaving, high(from)) };
    request_collision(m, entity, first);
    world::set_coords(m, entity, first).ok_or("the teleport failed")?;
    freeze(m, entity, true);
    // Puppets go before the ground under them does; they are made again after.
    if stage == Stage::Leaving {
        crate::puppets::purge_streamed(m);
    }
    *held() = Some(Held {
        entity,
        to,
        probe_ground,
        hops,
        hop_index: 0,
        stage,
        started_at: Instant::now(),
        since: Instant::now(),
        collision_wait_start: None,
        ground_tries: 0,
        settling_unfroze: false,
    });
    m.log(&format!("tp: to {what} at {to}, {:.0} m away", from.distance(to)));
    Ok(())
}

/// A place a server's script asked for, kept for [`tick`].
static PLACE: Mutex<Option<(Vector3, bool)>> = Mutex::new(None);

pub fn ask_at(x: f32, y: f32, z: f32) {
    *PLACE.lock().unwrap_or_else(PoisonError::into_inner) = Some((Vector3::new(x, y, z), false));
}

pub fn ask_waypoint(m: &Mod) -> Result<String, String> {
    if busy() {
        return Err("正在传送中，请等待当前传送完成".into());
    }
    let pos = world::waypoint_coords(m).ok_or("请先在地图 (M / Esc) 打一个紫色目标标点")?;
    let init_z = if pos.z.is_finite() && pos.z.abs() > 0.5 && (-100.0..=2000.0).contains(&pos.z) {
        pos.z + 2.0
    } else {
        80.0
    };
    *PLACE.lock().unwrap_or_else(PoisonError::into_inner) =
        Some((Vector3::new(pos.x, pos.y, init_z), true));
    Ok(format!("正飞往地图标点 ({:.0}, {:.0}) 并自动探测地面高度", pos.x, pos.y))
}

/// Whether a teleport is asked for or under way.
pub fn pending() -> bool {
    PLACE.lock().unwrap_or_else(PoisonError::into_inner).is_some() || busy()
}

/// A `/tp` typed in chat, kept for [`tick`].
static ASKED: Mutex<Option<String>> = Mutex::new(None);

/// Asks for [`go`] at the next tick: for a caller that holds the connection,
/// which `go` locks too (calling it there hung the game).
pub fn ask(who: &str) {
    *ASKED.lock().unwrap_or_else(PoisonError::into_inner) = Some(who.to_owned());
}

/// Does an asked teleport, and moves one under way on.
pub fn tick(m: &Mod) {
    let asked = ASKED.lock().unwrap_or_else(PoisonError::into_inner).take();
    if let Some(who) = asked {
        match go(m, &who) {
            Ok(done) => m.notify(&done, 3000),
            Err(e) => m.notify(&e, 4000),
        }
    }
    let place = PLACE.lock().unwrap_or_else(PoisonError::into_inner).take();
    if let Some((to, probe_ground)) = place
        && let Err(e) = start(m, to, if probe_ground { "waypoint" } else { "a place" }, probe_ground)
    {
        m.notify(&e, 4000);
    }
    let mut held = held();
    let Some(h) = held.as_mut() else { return };
    if h.stage != Stage::Settling && h.started_at.elapsed() >= MAX_TP_DURATION {
        if h.probe_ground {
            for probe_z in [800.0_f32, 500.0, 300.0, 180.0, 100.0, 50.0, 20.0] {
                if let Some(gz) = world::ground_z_at(m, h.to.x, h.to.y, probe_z) {
                    h.to.z = clamp_ground_z(gz);
                    break;
                }
            }
        }
        world::set_coords(m, h.entity, h.to);
        unfreeze_all(m, h.entity);
        m.log("tp: watchdog forced release");
        m.notify("sixm：传送超时已自动解除锁定", 3500);
        *held = None;
        return;
    }
    match h.stage {
        Stage::Hopping => {
            if let Some(&wp) = h.hops.get(h.hop_index) {
                request_collision(m, h.entity, Vector3::new(wp.x, wp.y, h.to.z));
            }
        }
        Stage::Above | Stage::Landing => request_collision(m, h.entity, h.to),
        _ => {}
    }
    let wait = match h.stage {
        Stage::Leaving => LEAVE,
        Stage::Hopping => HOP_WAIT,
        Stage::Above => APPROACH,
        Stage::Landing => LAND,
        Stage::Settling => SETTLE,
    };
    if h.since.elapsed() < wait {
        return;
    }
    match h.stage {
        Stage::Leaving => {
            h.since = Instant::now();
            if let Some(&wp) = h.hops.first() {
                request_collision(m, h.entity, wp);
                world::set_coords(m, h.entity, wp);
                h.hop_index = 0;
                h.stage = Stage::Hopping;
                m.notify(&format!("sixm：分段传送 1/{}…", h.hops.len()), 1500);
            } else {
                request_collision(m, h.entity, high(h.to));
                world::set_coords(m, h.entity, high(h.to));
                h.stage = Stage::Above;
            }
        }
        Stage::Hopping => {
            h.since = Instant::now();
            h.hop_index += 1;
            if let Some(&wp) = h.hops.get(h.hop_index) {
                request_collision(m, h.entity, wp);
                world::set_coords(m, h.entity, wp);
                m.notify(&format!("sixm：分段传送 {}/{}…", h.hop_index + 1, h.hops.len()), 1500);
            } else {
                request_collision(m, h.entity, high(h.to));
                world::set_coords(m, h.entity, high(h.to));
                h.stage = Stage::Above;
            }
        }
        Stage::Above => {
            h.since = Instant::now();
            request_collision(m, h.entity, h.to);
            world::set_coords(m, h.entity, h.to);
            h.collision_wait_start = None;
            h.ground_tries = 0;
            h.stage = Stage::Landing;
        }
        Stage::Landing => {
            let wait_started = *h.collision_wait_start.get_or_insert_with(Instant::now);
            let collision_ready = m
                .call(n::HAS_COLLISION_LOADED_AROUND_ENTITY, &Args::new().guid(h.entity))
                .is_none_or(|r| r.bool());
            if !collision_ready && wait_started.elapsed() < COLLISION_MAX_WAIT {
                request_collision(m, h.entity, h.to);
                return;
            }
            if h.probe_ground {
                let mut found_z = None;
                for probe_z in [800.0_f32, 500.0, 300.0, 180.0, 100.0, 50.0, 20.0] {
                    if let Some(gz) = world::ground_z_at(m, h.to.x, h.to.y, probe_z) {
                        found_z = Some(clamp_ground_z(gz));
                        break;
                    }
                }
                if let Some(gz) = found_z {
                    h.to.z = gz;
                } else if h.ground_tries < 4 && wait_started.elapsed() < COLLISION_MAX_WAIT {
                    h.ground_tries += 1;
                    request_collision(m, h.entity, h.to);
                    return;
                }
            }
            h.since = Instant::now();
            h.collision_wait_start = None;
            world::set_coords(m, h.entity, h.to);
            unfreeze_all(m, h.entity);
            h.stage = Stage::Settling;
            m.log("tp: there");
            m.notify("sixm：已安全落地并解除锁定", 2500);
        }
        Stage::Settling => {
            if !h.settling_unfroze {
                unfreeze_all(m, h.entity);
                h.settling_unfroze = true;
            }
            *held = None;
        }
    }
}

fn clamp_ground_z(z: f32) -> f32 {
    if !z.is_finite() {
        return 25.0;
    }
    (z + 1.2).clamp(-100.0, 3500.0)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn clamp_ground_z_lifts_safely_and_guards_bounds() {
        assert!((clamp_ground_z(12.0) - 13.2).abs() < 0.01);
        assert_eq!(clamp_ground_z(f32::NAN), 25.0);
        assert_eq!(clamp_ground_z(-999.0), -100.0);
    }

    #[test]
    fn waypoints_stay_empty_below_threshold_and_cap_hop_span() {
        let from = Vector3::new(0.0, 0.0, 10.0);
        assert!(build_waypoints(from, Vector3::new(800.0, 0.0, 20.0)).is_empty());

        let w1500 = build_waypoints(from, Vector3::new(1500.0, 0.0, 50.0));
        assert_eq!(w1500.len(), 1);
        assert!((w1500[0].z - (50.0 + HIGH)).abs() < 0.01);

        let dest = Vector3::new(4500.0, 0.0, 30.0);
        let w4500 = build_waypoints(from, dest);
        assert_eq!(w4500.len(), 4);
        let mut prev = from;
        for wp in w4500.iter().chain(std::iter::once(&dest)) {
            let d = (wp.x - prev.x).hypot(wp.y - prev.y);
            assert!(d <= MAX_HOP_DIST + 0.01, "hop distance {d} exceeded limit");
            prev = *wp;
        }
    }
}
