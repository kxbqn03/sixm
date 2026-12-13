//! 房间里的人：人数、名字、延迟。
//!
//! 这是客户端自己画的名单，不依赖服务端下发 `roster` / `playerlist` 资源，
//! 所以进任何房间都能用。进房后按菜单键（默认 END）开关；不在房间时菜单键
//! 仍然是服务器列表（见 [`crate::menu`]）。控制台里 `players` 也打印同样的内容。

use std::{
    sync::atomic::{AtomicBool, Ordering},
    time::Duration,
};

use larp_mod_api::{
    Mod,
    panel::{Band, Panel, Surface, Tone},
};

use crate::{keys, menu, net};

static OPEN: AtomicBool = AtomicBool::new(false);

/// 名单最多列这么多行，再多就折成一行「还有 N 人」。
const MOST: usize = 24;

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
            (format!("{n:.0} ms"), tone)
        }
    }
}

pub fn tick(m: &Mod) {
    if !is_open() {
        return;
    }
    if menu::is_open() || crate::console::is_open() {
        // 别的窗在上面：先让开，不把开关状态改掉
        m.hide_panel(Surface::Menu);
        return;
    }
    let Some(v) = net::view() else {
        // 已经断开房间，名单自然收起来
        close(m);
        return;
    };

    let mut rows: Vec<(u32, String, String, bool)> = Vec::new();
    if let Some(id) = v.id {
        let (text, _) = ms(v.server_rtt.as_ref());
        rows.push((id, net::name(m), text, true));
    }
    for p in v.players.values() {
        let (text, _) = ms(v.player_rtt.get(&p.id));
        rows.push((p.id, p.name.clone(), text, false));
    }
    rows.sort_by_key(|r| (!r.3, r.0));

    let total = rows.len();
    let mut panel = Panel::new(46);
    panel.title(format!("SIXM  /  房间里 {total} 人"));
    let (rtt, tone) = ms(v.server_rtt.as_ref());
    panel.pair("服务器延迟", rtt, tone);
    panel.rule();
    for (id, name, ping, mine) in rows.iter().take(MOST) {
        let tag = if *mine { "（你）" } else { "" };
        let left = format!("#{id} {name}{tag}");
        let left: String = left.chars().take(30).collect();
        panel.row(
            Band::Plain,
            [
                (0, left, if *mine { Tone::Good } else { Tone::Text }),
                (34, ping.clone(), Tone::Value),
            ],
        );
    }
    if total > MOST {
        panel.text(format!("……还有 {} 人", total - MOST), Tone::Dim);
    }
    panel.rule();
    panel.row(
        Band::Plain,
        [
            (0, format!("{} 关闭", keys::name(m, keys::Action::Menu)), Tone::Dim),
            (14, "F8 控制台 · players".into(), Tone::Dim),
        ],
    );
    m.show_panel(Surface::Menu, &panel);
}
