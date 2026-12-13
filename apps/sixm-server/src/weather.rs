use std::time::{Duration, Instant, SystemTime, UNIX_EPOCH};

use serde_json::{json, Value};

pub struct WeatherPreset {
    pub name: &'static str,
    pub label_zh: &'static str,
    pub weight: u32,
}

pub const PRESETS: &[WeatherPreset] = &[
    WeatherPreset { name: "extrasunny", label_zh: "艳阳天", weight: 24 },
    WeatherPreset { name: "clear", label_zh: "晴朗", weight: 26 },
    WeatherPreset { name: "clouds", label_zh: "多云", weight: 20 },
    WeatherPreset { name: "overcast", label_zh: "阴天", weight: 10 },
    WeatherPreset { name: "clearing", label_zh: "雨后放晴", weight: 8 },
    WeatherPreset { name: "foggy", label_zh: "大雾", weight: 6 },
    WeatherPreset { name: "smog", label_zh: "薄霾", weight: 4 },
    WeatherPreset { name: "rain", label_zh: "阵雨", weight: 12 },
    WeatherPreset { name: "thunder", label_zh: "雷暴", weight: 6 },
];

pub fn default_pool() -> Vec<String> {
    PRESETS.iter().map(|p| p.name.to_owned()).collect()
}

/// The game's hash of a name (Jenkins one-at-a-time, lower case).
pub fn joaat(name: &str) -> u32 {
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

/// `""` / `none` -> `0` (leave each game's native weather), `0x...` hex hash, or name.
pub fn parse_weather_hash(w: &str) -> Result<u32, String> {
    let w = w.trim();
    if w.is_empty() || w.eq_ignore_ascii_case("none") || w.eq_ignore_ascii_case("native") {
        return Ok(0);
    }
    if let Some(hex) = w.strip_prefix("0x").or_else(|| w.strip_prefix("0X")) {
        return u32::from_str_radix(hex, 16).map_err(|e| format!("{w}: {e}"));
    }
    Ok(joaat(w))
}

pub fn name_for_hash(hash: u32) -> Option<&'static str> {
    if hash == 0 {
        return None;
    }
    PRESETS
        .iter()
        .find(|p| joaat(p.name) == hash)
        .map(|p| p.name)
}

fn preset_weight(name: &str) -> u32 {
    PRESETS
        .iter()
        .find(|p| p.name.eq_ignore_ascii_case(name))
        .map_or(10, |p| p.weight)
}

fn transition_weight(current: &str, candidate: &str) -> u32 {
    let base = preset_weight(candidate);
    if current.is_empty() {
        return base;
    }
    let cur = current.to_ascii_lowercase();
    let cand = candidate.to_ascii_lowercase();
    let natural_neighbor = match cur.as_str() {
        "extrasunny" => matches!(cand.as_str(), "clear" | "clouds"),
        "clear" => matches!(cand.as_str(), "extrasunny" | "clouds" | "smog" | "foggy"),
        "clouds" => matches!(cand.as_str(), "clear" | "overcast" | "foggy" | "smog"),
        "overcast" => matches!(cand.as_str(), "clouds" | "rain" | "clearing" | "foggy"),
        "rain" => matches!(cand.as_str(), "overcast" | "thunder" | "clearing"),
        "thunder" => matches!(cand.as_str(), "rain" | "clearing" | "overcast"),
        "clearing" => matches!(cand.as_str(), "clear" | "clouds" | "extrasunny"),
        "foggy" | "smog" => matches!(cand.as_str(), "clear" | "clouds" | "overcast"),
        _ => false,
    };
    if natural_neighbor {
        base.saturating_mul(3)
    } else {
        base
    }
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum WeatherMode {
    Native,
    Random,
    Fixed,
}

impl WeatherMode {
    pub fn as_str(self) -> &'static str {
        match self {
            WeatherMode::Native => "native",
            WeatherMode::Random => "random",
            WeatherMode::Fixed => "fixed",
        }
    }

    pub fn parse(s: &str) -> Result<Self, String> {
        match s.trim().to_ascii_lowercase().as_str() {
            "" | "native" | "none" | "game" => Ok(WeatherMode::Native),
            "random" | "dynamic" | "auto" => Ok(WeatherMode::Random),
            "fixed" | "static" | "lock" => Ok(WeatherMode::Fixed),
            other => Err(format!("unknown weather_mode `{other}` (use native|random|fixed)")),
        }
    }
}

pub struct WeatherController {
    pub mode: WeatherMode,
    pub interval_secs: u64,
    pub pool: Vec<String>,
    pub current_name: String,
    pub next_change_at: Option<Instant>,
    rng: u64,
}

impl WeatherController {
    fn seed_rng() -> u64 {
        let nanos = SystemTime::now()
            .duration_since(UNIX_EPOCH)
            .map_or(0x9e37_79b9_7f4a_7c15, |d| d.as_nanos() as u64);
        let pid = u64::from(std::process::id()).wrapping_mul(0xbf58_476d_1ce4_e5b9);
        nanos ^ pid ^ 0x94d0_49bb_1331_11eb
    }

    fn next_u64(&mut self) -> u64 {
        self.rng = self.rng.wrapping_add(0x9e37_79b9_7f4a_7c15);
        let mut z = self.rng;
        z = (z ^ (z >> 30)).wrapping_mul(0xbf58_476d_1ce4_e5b9);
        z = (z ^ (z >> 27)).wrapping_mul(0x94d0_49bb_1331_11eb);
        z ^ (z >> 31)
    }

    fn normalize_pool(raw: Option<Vec<String>>) -> Vec<String> {
        let mut out = Vec::new();
        if let Some(items) = raw {
            for item in items {
                let norm = item.trim().to_ascii_lowercase();
                if !norm.is_empty()
                    && !matches!(norm.as_str(), "none" | "native" | "random")
                    && !out.contains(&norm)
                {
                    out.push(norm);
                }
            }
        }
        if out.is_empty() {
            default_pool()
        } else {
            out
        }
    }

    fn clamp_interval_secs(mins: u64) -> u64 {
        mins.clamp(1, 120) * 60
    }

    pub fn new_from_config(
        mode: Option<&str>,
        weather: Option<&str>,
        interval_mins: u64,
        pool: Option<Vec<String>>,
    ) -> Result<(Self, u32), String> {
        let w_trim = weather.map(str::trim).unwrap_or("");
        let resolved_mode = if w_trim.eq_ignore_ascii_case("random") {
            WeatherMode::Random
        } else if let Some(m) = mode.map(str::trim).filter(|s| !s.is_empty()) {
            WeatherMode::parse(m)?
        } else if w_trim.is_empty() || w_trim.eq_ignore_ascii_case("none") {
            WeatherMode::Native
        } else {
            WeatherMode::Fixed
        };

        let mut ctl = Self {
            mode: resolved_mode,
            interval_secs: Self::clamp_interval_secs(interval_mins),
            pool: Self::normalize_pool(pool),
            current_name: String::new(),
            next_change_at: None,
            rng: Self::seed_rng(),
        };

        let hash = match resolved_mode {
            WeatherMode::Native => 0,
            WeatherMode::Random => ctl.roll_now().1,
            WeatherMode::Fixed => {
                let target = if w_trim.is_empty() || w_trim.eq_ignore_ascii_case("none") {
                    "clear"
                } else {
                    w_trim
                };
                let h = parse_weather_hash(target)?;
                ctl.current_name = name_for_hash(h).unwrap_or(target).to_owned();
                h
            }
        };
        Ok((ctl, hash))
    }

    pub fn roll_now(&mut self) -> (String, u32) {
        if self.pool.is_empty() {
            self.pool = default_pool();
        }
        let candidates: Vec<String> = if self.pool.len() > 1 && !self.current_name.is_empty() {
            let filtered: Vec<String> = self
                .pool
                .iter()
                .filter(|n| !n.eq_ignore_ascii_case(&self.current_name))
                .cloned()
                .collect();
            if filtered.is_empty() {
                self.pool.clone()
            } else {
                filtered
            }
        } else {
            self.pool.clone()
        };

        let total_weight: u64 = candidates
            .iter()
            .map(|n| u64::from(transition_weight(&self.current_name, n)))
            .sum();
        let mut pick = if total_weight > 0 {
            self.next_u64() % total_weight
        } else {
            0
        };
        let mut chosen = candidates[0].clone();
        for cand in &candidates {
            let w = u64::from(transition_weight(&self.current_name, cand));
            if pick < w {
                chosen = cand.clone();
                break;
            }
            pick -= w;
        }

        let hash = parse_weather_hash(&chosen).unwrap_or_else(|_| joaat("clear"));
        self.current_name = name_for_hash(hash).map_or(chosen.clone(), str::to_owned);
        self.next_change_at = Some(Instant::now() + Duration::from_secs(self.interval_secs));
        (self.current_name.clone(), hash)
    }

    pub fn tick(&mut self) -> Option<(String, u32)> {
        if self.mode != WeatherMode::Random {
            return None;
        }
        let due = self.next_change_at.is_some_and(|at| Instant::now() >= at);
        if !due {
            return None;
        }
        Some(self.roll_now())
    }

    pub fn configure(
        &mut self,
        mode: Option<WeatherMode>,
        weather: Option<&str>,
        interval_mins: Option<u64>,
        pool: Option<Vec<String>>,
    ) -> Result<Option<u32>, String> {
        let prev_mode = self.mode;
        if let Some(p) = pool {
            self.pool = Self::normalize_pool(Some(p));
        }
        if let Some(mins) = interval_mins {
            self.interval_secs = Self::clamp_interval_secs(mins);
        }

        let w_trim = weather.map(str::trim);
        let next_mode = if w_trim.is_some_and(|w| w.eq_ignore_ascii_case("random")) {
            WeatherMode::Random
        } else if let Some(m) = mode {
            m
        } else if let Some(w) = w_trim {
            if w.is_empty() || w.eq_ignore_ascii_case("none") || w.eq_ignore_ascii_case("native") {
                WeatherMode::Native
            } else {
                WeatherMode::Fixed
            }
        } else {
            self.mode
        };

        self.mode = next_mode;
        match next_mode {
            WeatherMode::Native => {
                self.current_name.clear();
                self.next_change_at = None;
                Ok(Some(0))
            }
            WeatherMode::Random => {
                let in_pool = !self.current_name.is_empty()
                    && self
                        .pool
                        .iter()
                        .any(|p| p.eq_ignore_ascii_case(&self.current_name));
                if prev_mode != WeatherMode::Random || !in_pool {
                    Ok(Some(self.roll_now().1))
                } else {
                    self.next_change_at =
                        Some(Instant::now() + Duration::from_secs(self.interval_secs));
                    Ok(None)
                }
            }
            WeatherMode::Fixed => {
                let target = w_trim
                    .filter(|w| {
                        !w.is_empty()
                            && !w.eq_ignore_ascii_case("none")
                            && !w.eq_ignore_ascii_case("native")
                            && !w.eq_ignore_ascii_case("random")
                    })
                    .map(str::to_owned)
                    .or_else(|| {
                        (!self.current_name.is_empty()).then(|| self.current_name.clone())
                    })
                    .unwrap_or_else(|| "clear".to_owned());
                let h = parse_weather_hash(&target)?;
                self.current_name = name_for_hash(h).map_or(target, str::to_owned);
                self.next_change_at = None;
                Ok(Some(h))
            }
        }
    }

    pub fn next_in_secs(&self) -> u64 {
        if self.mode != WeatherMode::Random {
            return 0;
        }
        self.next_change_at
            .map_or(0, |at| at.saturating_duration_since(Instant::now()).as_secs())
    }

    pub fn status_json(&self, current_hash: u32) -> Value {
        let name = if self.mode == WeatherMode::Native && current_hash == 0 {
            String::new()
        } else if !self.current_name.is_empty() {
            self.current_name.clone()
        } else {
            name_for_hash(current_hash)
                .map_or_else(|| format!("{current_hash:08x}"), str::to_owned)
        };
        json!({
            "mode": self.mode.as_str(),
            "name": name,
            "hash": format!("{current_hash:08x}"),
            "interval_mins": self.interval_secs / 60,
            "next_in_secs": self.next_in_secs(),
            "pool": self.pool,
        })
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn joaat_and_parse_handles_none_empty_and_hex() {
        assert_eq!(parse_weather_hash("").unwrap(), 0);
        assert_eq!(parse_weather_hash("none").unwrap(), 0);
        assert_eq!(parse_weather_hash("native").unwrap(), 0);
        assert_eq!(parse_weather_hash("0xdeadbeef").unwrap(), 0xdead_beef);
        let rain_h = parse_weather_hash("rain").unwrap();
        assert_eq!(rain_h, joaat("RAIN"));
        assert_eq!(name_for_hash(rain_h), Some("rain"));
        assert_eq!(name_for_hash(0), None);
    }

    #[test]
    fn random_mode_rolls_and_avoids_immediate_repeats() {
        let (mut ctl, first_hash) = WeatherController::new_from_config(
            Some("random"),
            None,
            10,
            Some(vec!["clear".into(), "rain".into(), "thunder".into()]),
        )
        .unwrap();
        assert_ne!(first_hash, 0);
        assert_eq!(ctl.mode, WeatherMode::Random);

        let mut prev = ctl.current_name.clone();
        for _ in 0..20 {
            let (next_name, next_hash) = ctl.roll_now();
            assert_ne!(next_name, prev);
            assert_ne!(next_hash, 0);
            assert!(ctl.pool.contains(&next_name));
            prev = next_name;
        }
    }

    #[test]
    fn tick_only_fires_in_random_mode_when_timer_due() {
        let (mut ctl, _) =
            WeatherController::new_from_config(Some("native"), None, 15, None).unwrap();
        assert!(ctl.tick().is_none());

        ctl.configure(
            Some(WeatherMode::Random),
            None,
            Some(5),
            Some(vec!["clear".into(), "foggy".into()]),
        )
        .unwrap();
        assert!(ctl.tick().is_none());

        ctl.next_change_at = Some(Instant::now() - Duration::from_secs(1));
        let rolled = ctl.tick();
        assert!(rolled.is_some());
        assert!(ctl.next_in_secs() >= 290);

        ctl.configure(Some(WeatherMode::Fixed), Some("rain"), None, None)
            .unwrap();
        assert!(ctl.tick().is_none());
    }

    #[test]
    fn markov_transition_prefers_natural_neighbors_and_stays_positive() {
        assert!(transition_weight("overcast", "rain") > preset_weight("rain"));
        assert!(transition_weight("thunder", "rain") > preset_weight("rain"));
        assert!(transition_weight("thunder", "extrasunny") >= 1);
    }
}
