//! 房间里的人与快捷交互（经典 / 无 NUI 回退的 ROOM 菜单）。
//!
//! 这是客户端自绘面板，不依赖服务端下发 `roster` / `playerlist` 资源，
//! 所以进任何房间都能用。支持方向键选择玩家、回车传送（/tp）、刷新延迟、切到房间目录。

use std::{
    sync::atomic::{AtomicBool, AtomicUsize, Ordering},
    time::Duration,
};

use larp_mod_api::{
    Mod, game,
    panel::{Band, Panel, Surface, Tone},
    vk,
};
use larp_net::flags;

use crate::{keys, menu, net, tp, world};

static OPEN: AtomicBool = AtomicBool::new(false);
static SELECTED: AtomicUsize = AtomicUsize::new(0);

/// 名单最多列这么多行，再多就折成一行「还有 N 人」。
const MOST: usize = 20;

pub fn is_open() -> bool {
    OPEN.load(Ordering::Relaxed)
}

pub fn toggle() {
    OPEN.fetch_xor(true, Ordering::Relaxed);
}

pub fn close(m: &Mod) {
    if OPEN.swap(false, Ordering::Relaxed) {
        m.hide_panel(Surface::Menu);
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
                Tone::RED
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
        "[伤]"
    } else if flags_bits & flags::IN_VEHICLE != 0 {
        if flags_bits & flags::DRIVER != 0 {
            "[驾]"
        } else {
            "[乘]"
        }
    } else {
        "[步]"
    }
}

pub fn tick(m: &Mod) {
    if !is_open() {
        return;
    }
    if menu::is_open() || crate::console::is_open() {
        m.hide_panel(Surface::Menu);
        return;
    }
    let Some(v) = net::view() else {
        close(m);
        return;
    };

    if keys::pressed(m, keys::Action::Back) || m.key_pressed(vk::ESCAPE) {
        close(m);
        return;
    }

    let my_ped = game::player_ped(m);
    let my_pos = my_ped.and_then(|ped| game::coords(m, ped));

    struct Row {
        id: u32,
        name: String,
        ping: String,
        ping_tone: Tone,
        dist: String,
        tag: &'static str,
        mine: bool,
    }

    let mut rows: Vec<Row> = Vec::new();
    if let Some(id) = v.id {
        let (text, tone) = ms(v.server_rtt.as_ref());
        let local_tag = if crate::combat::dead() {
            "[伤]"
        } else if let Some(ped) = my_ped
            && let Some(car) = world::vehicle_of(m, ped)
        {
            if world::seat_of(m, ped, car) == Some(-1) {
                "[驾]"
            } else {
                "[乘]"
            }
        } else {
            "[步]"
        };
        rows.push(Row {
            id,
            name: net::name(m),
            ping: text,
            ping_tone: tone,
            dist: "本机".into(),
            tag: local_tag,
            mine: true,
        });
    }
    for p in v.players.values() {
        let (text, tone) = ms(v.player_rtt.get(&p.id));
        let (dist_f, state_tag) = match v.states.get(&p.id) {
            Some((st, _)) => {
                let d = my_pos.map(|me| {
                    let dx = st.pos[0] - me.x;
                    let dy = st.pos[1] - me.y;
                    let dz = st.pos[2] - me.z;
                    (dx * dx + dy * dy + dz * dz).sqrt()
                });
                (d, activity_tag(st.flags))
            }
            None => (None, "[同步]"),
        };
        rows.push(Row {
            id: p.id,
            name: p.name.clone(),
            ping: text,
            ping_tone: tone,
            dist: dist_text(dist_f),
            tag: state_tag,
            mine: false,
        });
    }
    rows.sort_by_key(|r| (!r.mine, r.id));

    let shown_count = rows.len().min(MOST);
    let mut sel = SELECTED.load(Ordering::Relaxed);
    if shown_count > 0 {
        sel %= shown_count;
        if keys::pressed(m, keys::Action::Down) {
            sel = (sel + 1) % shown_count;
            SELECTED.store(sel, Ordering::Relaxed);
        } else if keys::pressed(m, keys::Action::Up) {
            sel = (sel + shown_count - 1) % shown_count;
            SELECTED.store(sel, Ordering::Relaxed);
        }
    }

    if keys::pressed(m, keys::Action::Secondary) {
        net::ping_all();
        m.notify("已刷新全房延迟探测", 2500);
    }

    if keys::pressed(m, keys::Action::Tertiary) {
        close(m);
        menu::open_browser_from_who(m);
        return;
    }

    if keys::pressed(m, keys::Action::Accept)
        && let Some(r) = rows.get(sel)
    {
        if r.mine {
            m.notify("这是你本人；方向键选好友后按确认可传送过去", 2500);
        } else {
            match tp::go(m, &format!("#{}", r.id)) {
                Ok(msg) => {
                    m.notify(&format!("sixm：{msg}"), 4000);
                    close(m);
                    return;
                }
                Err(e) => m.notify(&format!("无法传送：{e}"), 3500),
            }
        }
    }

    let total = rows.len();
    let mut panel = Panel::new(52);
    panel.title(format!("SIXM 房间菜单  /  在线 {total} 人"));
    if let Some(addr) = net::server_addr() {
        let addr_cut: String = addr.chars().take(34).collect();
        panel.pair("当前房间", addr_cut, Tone::Value);
    }
    let (rtt, tone) = ms(v.server_rtt.as_ref());
    panel.pair("服务器延迟", rtt, tone);
    panel.rule();
    for (idx, r) in rows.iter().take(MOST).enumerate() {
        let here = idx == sel;
        let mark = if here { ">" } else { " " };
        let mine_lbl = if r.mine { "(你)" } else { "" };
        let left: String = format!("{mark}#{} {}{}", r.id, r.name, mine_lbl)
            .chars()
            .take(24)
            .collect();
        let band = if here { Band::Selected } else { Band::Plain };
        panel.row(
            band,
            [
                (0, left, if r.mine { Tone::Good } else if here { Tone::Heading } else { Tone::Text }),
                (25, format!("{} {}", r.tag, r.dist), Tone::Dim),
                (40, r.ping.clone(), r.ping_tone),
            ],
        );
    }
    if total > MOST {
        panel.text(format!("……还有 {} 名玩家", total - MOST), Tone::Dim);
    }
    panel.rule();
    panel.row(
        Band::Plain,
        [
            (0, "上下选人 · 回车传送".into(), Tone::Good),
            (24, "R 测速 · M 切换房间".into(), Tone::Dim),
        ],
    );
    panel.row(
        Band::Plain,
        [
            (0, format!("{} / Esc 关闭", keys::name(m, keys::Action::Menu)), Tone::Dim),
            (24, "INSERT 房间加入页".into(), Tone::Dim),
        ],
    );
    m.show_panel(Surface::Menu, &panel);
}
