//! END 键房间玩家雷达、实时延迟与快捷工具面板（基于 build 191 `Surface::Hud` 右下角自绘渲染）。

use std::{
    sync::atomic::{AtomicBool, AtomicUsize, Ordering},
    time::Duration,
};

use larp_mod_api::{
    Band, Mod, Panel, Surface, Tone, game, vk,
};
use larp_net::flags;

use crate::{combat, console, menu, net, tp};

static OPEN: AtomicBool = AtomicBool::new(false);
static SELECTED: AtomicUsize = AtomicUsize::new(0);

const MOST: usize = 12;

pub fn is_open() -> bool {
    OPEN.load(Ordering::Relaxed)
}

pub fn open() {
    OPEN.store(true, Ordering::Relaxed);
}

pub fn close(m: &Mod) {
    if OPEN.swap(false, Ordering::Relaxed) {
        crate::ui::hide_panel(Surface::Hud);
        m.hide_panel(Surface::Hud);
    }
}

pub fn toggle(m: &Mod) {
    if is_open() {
        close(m);
    } else {
        open();
    }
}

fn ms(d: Option<&Duration>) -> (String, Tone) {
    match d {
        None => ("测量中".to_owned(), Tone::Dim),
        Some(d) => {
            let n = d.as_secs_f64() * 1000.0;
            let tone = if n < 80.0 {
                Tone::Good
            } else if n < 160.0 {
                Tone::Warn
            } else {
                Tone::Rgb(236, 96, 96)
            };
            (format!("{n:.0}ms"), tone)
        }
    }
}

fn dist_text(d: Option<f32>) -> String {
    match d {
        None => "-".into(),
        Some(v) if v < 1000.0 => format!("{:.0}m", v.max(0.0)),
        Some(v) => format!("{:.1}km", v / 1000.0),
    }
}

fn activity_tag(flags_bits: u16) -> &'static str {
    if flags_bits & flags::DEAD != 0 {
        "已倒地"
    } else if flags_bits & flags::DRIVER != 0 {
        "驾驶中"
    } else if flags_bits & flags::IN_VEHICLE != 0 {
        "乘车中"
    } else {
        "步行中"
    }
}

pub fn tick(m: &Mod) {
    if menu::is_open() || console::is_open() || crate::resources::has_running("playerlist") {
        close(m);
        return;
    }
    if m.key_pressed(vk::END) {
        if is_open() {
            close(m);
            return;
        } else if !crate::resources::holding_input() {
            open();
        }
    }
    if !is_open() {
        return;
    }
    if m.key_pressed(vk::ESCAPE) {
        close(m);
        return;
    }

    let mut players: Vec<_> = net::view()
        .map(|v| v.players.values().cloned().collect())
        .unwrap_or_default();
    players.sort_by_key(|p| p.id);

    let view = net::view();
    let count = players.len();
    if count > 0 {
        let cur = SELECTED.load(Ordering::Relaxed);
        if cur >= count {
            SELECTED.store(count - 1, Ordering::Relaxed);
        }
        if m.key_pressed(vk::UP) {
            let next = if cur == 0 { count - 1 } else { cur - 1 };
            SELECTED.store(next, Ordering::Relaxed);
        } else if m.key_pressed(vk::DOWN) {
            SELECTED.store((cur + 1) % count, Ordering::Relaxed);
        } else if m.key_pressed(vk::ENTER) {
            if let Some(target) = players.get(SELECTED.load(Ordering::Relaxed)) {
                tp::ask(&format!("#{}", target.id));
                close(m);
                return;
            }
        }
    }

    if m.key_pressed(vk::key('R')) {
        net::ping_all();
        crate::ui::notify(m, "已发送全员延迟探测", 2000);
    } else if m.key_pressed(vk::key('H')) {
        match combat::heal_self(m) {
            Ok(msg) | Err(msg) => crate::ui::notify(m, &msg, 3000),
        }
    } else if m.key_pressed(vk::key('F')) {
        match combat::fix_my_vehicle(m) {
            Ok(msg) | Err(msg) => crate::ui::notify(m, &msg, 3000),
        }
    } else if m.key_pressed(vk::key('G')) {
        match combat::set_god_mode(m, !combat::god_mode()) {
            Ok(on) => crate::ui::notify(m, if on { "个人无敌已开启" } else { "个人无敌已关闭" }, 2500),
            Err(e) => crate::ui::notify(m, &e, 3000),
        }
    } else if m.key_pressed(vk::key('W')) {
        match tp::ask_waypoint(m) {
            Ok(msg) | Err(msg) => crate::ui::notify(m, &msg, 3000),
        }
    } else if m.key_pressed(vk::key('U')) {
        tp::unfreeze_now(m);
        crate::ui::notify(m, "已解除冻结/卡住状态", 2500);
    } else if m.key_pressed(vk::key('M')) {
        #[cfg(windows)]
        if let Some(target) = players.get(SELECTED.load(Ordering::Relaxed)) {
            let was_muted = crate::voice::mutes().contains(&target.id);
            crate::voice::set_muted(target.id, !was_muted);
            crate::ui::notify(
                m,
                &format!(
                    "{} #{} {}",
                    if was_muted { "已取消静音" } else { "已静音" },
                    target.id,
                    target.name
                ),
                2500,
            );
        }
    }

    #[cfg(windows)]
    let mutes = crate::voice::mutes();
    #[cfg(not(windows))]
    let mutes: Vec<u32> = Vec::new();

    let mut p = Panel::new(56);
    let addr = net::server_addr().unwrap_or_else(|| "未联机".into());
    let (srv_rtt, srv_tone) = ms(view.as_ref().and_then(|v| v.server_rtt.as_ref()));
    let self_id = view.as_ref().and_then(|v| v.id);
    p.row(
        Band::Title,
        [
            (0, format!("玩家雷达 ({}) · END", count + usize::from(self_id.is_some())), Tone::Accent),
            (36, format!("服 {srv_rtt}"), srv_tone),
        ],
    );
    p.row(
        Band::Plain,
        [(0, format!("房间: {addr}"), Tone::Dim)],
    );

    let me_pos = game::player_ped(m).and_then(|ped| game::coords(m, ped));
    if players.is_empty() {
        p.row(Band::Plain, [(0, "当前房间暂无其他玩家".to_owned(), Tone::Dim)]);
    } else {
        let sel = SELECTED.load(Ordering::Relaxed);
        for (idx, info) in players.iter().take(MOST).enumerate() {
            let dist = view
                .as_ref()
                .and_then(|v| v.states.get(&info.id))
                .and_then(|(st, _)| {
                    me_pos.map(|mp| (st.pos[0] - mp.x).hypot(st.pos[1] - mp.y))
                });
            let tag = view
                .as_ref()
                .and_then(|v| v.states.get(&info.id))
                .map_or("连线中", |(st, _)| activity_tag(st.flags));
            #[cfg(windows)]
            let talking = crate::voice::talking(Some(info.id));
            #[cfg(not(windows))]
            let talking = false;
            let voice_tag = if mutes.contains(&info.id) {
                "[静]"
            } else if talking {
                "[麦]"
            } else {
                ""
            };
            let (prtt, ptone) = ms(view.as_ref().and_then(|v| v.ping_of(info.id)).as_ref());
            let band = if idx == sel { Band::Selected } else { Band::Plain };
            let prefix = if idx == sel { ">" } else { " " };
            p.row(
                band,
                [
                    (0, format!("{prefix}#{} {} {}{}", info.id, info.name, tag, voice_tag), Tone::Text),
                    (34, dist_text(dist), Tone::Dim),
                    (44, prtt, ptone),
                ],
            );
        }
        if players.len() > MOST {
            p.row(
                Band::Plain,
                [(0, format!("... 还有 {} 人", players.len() - MOST), Tone::Dim)],
            );
        }
    }

    let god_txt = if combat::god_mode() { "G无敌开" } else { "G无敌关" };
    p.row(Band::Rule, []);
    p.row(
        Band::Plain,
        [(
            0,
            format!("↑↓选 Enter传 M静音 R测速 H血 F修 {god_txt} W路点 U解冻"),
            Tone::Dim,
        )],
    );
    p.row(
        Band::Plain,
        [(
            0,
            format!(
                "联机: {}中心 · INSERT切房 · {}副驾 · F3刷车 · {}聊 · {}麦",
                crate::keys::name(m, crate::keys::Action::Menu),
                crate::keys::name(m, crate::keys::Action::Ride),
                crate::keys::name(m, crate::keys::Action::Chat),
                crate::keys::name(m, crate::keys::Action::Talk),
            ),
            Tone::Dim,
        )],
    );

    if !crate::ui::show_panel(m, Surface::Hud, &p) {
        m.show_panel(Surface::Hud, &p);
    }
}
