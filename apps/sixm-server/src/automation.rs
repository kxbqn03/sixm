use std::fs;
use std::path::{Path, PathBuf};
use std::sync::{Arc, Mutex};
use std::time::{Duration, Instant, SystemTime, UNIX_EPOCH};

use larp_net::server::Server;
use serde_json::{json, Value};

use crate::control;
use crate::weather::WeatherController;

pub const ROLLING_KEEP_LAST: usize = 5;

pub struct AutomationState {
    pub welcome_msg: String,
    pub announce_msg: String,
    pub announce_interval_mins: u64,
    pub auto_save_mins: u64,
    pub last_announce_at: Instant,
    pub last_auto_save_at: Instant,
}

impl AutomationState {
    pub fn new(
        welcome_msg: String,
        announce_msg: String,
        announce_interval_mins: u64,
        auto_save_mins: u64,
    ) -> Self {
        let now = Instant::now();
        Self {
            welcome_msg: welcome_msg.trim().to_owned(),
            announce_msg: announce_msg.trim().to_owned(),
            announce_interval_mins: announce_interval_mins.min(240),
            auto_save_mins: auto_save_mins.min(240),
            last_announce_at: now,
            last_auto_save_at: now,
        }
    }

    pub fn update(
        &mut self,
        welcome_msg: Option<String>,
        announce_msg: Option<String>,
        announce_interval_mins: Option<u64>,
        auto_save_mins: Option<u64>,
    ) {
        if let Some(w) = welcome_msg {
            self.welcome_msg = w.trim().to_owned();
        }
        if let Some(a) = announce_msg {
            self.announce_msg = a.trim().to_owned();
        }
        if let Some(m) = announce_interval_mins {
            self.announce_interval_mins = m.min(240);
            self.last_announce_at = Instant::now();
        }
        if let Some(m) = auto_save_mins {
            self.auto_save_mins = m.min(240);
            self.last_auto_save_at = Instant::now();
        }
    }

    pub fn tick_announce(&mut self) -> Option<String> {
        if self.announce_interval_mins == 0 || self.announce_msg.is_empty() {
            return None;
        }
        let every = Duration::from_secs(self.announce_interval_mins * 60);
        if self.last_announce_at.elapsed() >= every {
            self.last_announce_at = Instant::now();
            return Some(self.announce_msg.clone());
        }
        None
    }

    pub fn tick_auto_save(&mut self) -> bool {
        if self.auto_save_mins == 0 {
            return false;
        }
        let every = Duration::from_secs(self.auto_save_mins * 60);
        if self.last_auto_save_at.elapsed() >= every {
            self.last_auto_save_at = Instant::now();
            return true;
        }
        false
    }

    pub fn status_json(&self, snapshot_dir: &Path) -> Value {
        json!({
            "welcome_msg": self.welcome_msg,
            "announce_msg": self.announce_msg,
            "announce_interval_mins": self.announce_interval_mins,
            "auto_save_mins": self.auto_save_mins,
            "snapshots_count": count_snapshots(snapshot_dir),
        })
    }
}

pub fn snapshots_dir(base_dir: &Path) -> PathBuf {
    base_dir.join("world-snapshots")
}

pub fn count_snapshots(base_dir: &Path) -> usize {
    let dir = snapshots_dir(base_dir);
    let Ok(rd) = fs::read_dir(dir) else {
        return 0;
    };
    rd.flatten()
        .filter(|e| {
            e.file_name()
                .to_str()
                .is_some_and(|n| n.starts_with("world-") && n.ends_with(".json"))
        })
        .count()
}

pub fn prune_snapshots(dir: &Path, keep_last: usize) {
    let Ok(rd) = fs::read_dir(dir) else {
        return;
    };
    let mut files: Vec<(String, PathBuf)> = rd
        .flatten()
        .filter_map(|e| {
            let name = e.file_name().to_str()?.to_owned();
            if name.starts_with("world-") && name.ends_with(".json") {
                Some((name, e.path()))
            } else {
                None
            }
        })
        .collect();
    if files.len() <= keep_last {
        return;
    }
    files.sort_by(|a, b| a.0.cmp(&b.0));
    let drop_n = files.len() - keep_last;
    for (_, path) in files.into_iter().take(drop_n) {
        let _ = fs::remove_file(path);
    }
}

pub fn rolling_save_snapshot(
    server: &Server,
    weather_ctl: &Arc<Mutex<WeatherController>>,
    base_dir: &Path,
    keep_last: usize,
) -> std::io::Result<(PathBuf, usize, usize)> {
    let (main_file, objects, players) = control::save_state(server, weather_ctl, base_dir)?;
    let snap_dir = snapshots_dir(base_dir);
    fs::create_dir_all(&snap_dir)?;
    let epoch = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map_or(0, |d| d.as_secs());
    let snap_file = snap_dir.join(format!("world-{epoch}.json"));
    if snap_file != main_file {
        let _ = fs::copy(&main_file, &snap_file);
    }
    prune_snapshots(&snap_dir, keep_last);
    Ok((main_file, objects, players))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn automation_ticks_and_rolling_prunes_to_five() {
        let mut st = AutomationState::new(
            "欢迎 {name}".into(),
            "记得按 END 菜单".into(),
            10,
            15,
        );
        assert!(st.tick_announce().is_none());
        assert!(!st.tick_auto_save());

        st.last_announce_at = Instant::now() - Duration::from_secs(601);
        assert_eq!(st.tick_announce().as_deref(), Some("记得按 END 菜单"));
        assert!(st.tick_announce().is_none());

        st.last_auto_save_at = Instant::now() - Duration::from_secs(901);
        assert!(st.tick_auto_save());
        assert!(!st.tick_auto_save());

        let tmp = std::env::temp_dir().join(format!("sixm_snap_prune_{}", std::process::id()));
        let _ = fs::remove_dir_all(&tmp);
        fs::create_dir_all(&tmp).unwrap();
        for i in 100..=107 {
            fs::write(tmp.join(format!("world-{i}.json")), b"{}").unwrap();
        }
        prune_snapshots(&tmp, ROLLING_KEEP_LAST);
        let kept: Vec<String> = fs::read_dir(&tmp)
            .unwrap()
            .flatten()
            .filter_map(|e| e.file_name().into_string().ok())
            .collect();
        assert_eq!(kept.len(), ROLLING_KEEP_LAST);
        assert!(!kept.contains(&"world-100.json".to_owned()));
        assert!(kept.contains(&"world-107.json".to_owned()));
        let _ = fs::remove_dir_all(&tmp);
    }
}
