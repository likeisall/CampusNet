use std::collections::VecDeque;
use std::sync::{Arc, Mutex, OnceLock};
use std::time::Instant;

use regex_lite::Regex;
use serde::{Deserialize, Serialize};

const VIRTUAL_KEYWORDS: &[&str] = &[
    "virtual",
    "vmware",
    "virtualbox",
    "hyper-v",
    "vethernet",
    "wsl",
    "loopback",
    "teredo",
    "isatap",
    "bluetooth",
    "wintun",
    "utun",
    "tun-",
    "tap-",
    "clash",
    "flclash",
    "mihomo",
    "sing-box",
    "tailscale",
    "zerotier",
    "wireguard",
    "docker",
    "openvpn",
    "sangfor",
    "easyconnect",
    "npcap",
    "radmin",
    "hamachi",
    "meta tunnel",
];

pub fn is_virtual_adapter(name: &str, description: &str) -> bool {
    let combined = format!("{name} {description}").to_lowercase();
    if VIRTUAL_KEYWORDS.iter().any(|k| combined.contains(k)) {
        return true;
    }
    static TUN_RE: OnceLock<Regex> = OnceLock::new();
    let re = TUN_RE.get_or_init(|| Regex::new(r"(?i)\btun\d+\b").unwrap());
    re.is_match(&combined)
}

#[derive(Debug, Clone)]
pub struct CounterSample {
    pub id: String,
    pub name: String,
    pub rx_bytes: u64,
    pub tx_bytes: u64,
}

pub trait CounterReader: Send + Sync {
    fn read(&self, preferred_ip: Option<&str>) -> Option<CounterSample>;
}

#[derive(Debug, Clone, Copy, Serialize, Deserialize)]
pub struct SpeedPoint {
    pub down_bps: f64,
    pub up_bps: f64,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct TrafficSnapshot {
    pub adapter_name: String,
    pub down_bps: f64,
    pub up_bps: f64,
    pub session_down_bytes: u64,
    pub session_up_bytes: u64,
    pub history: Vec<SpeedPoint>,
}

struct State {
    active_id: String,
    active_name: String,
    last_rx: u64,
    last_tx: u64,
    last_at: Option<Instant>,
    session_rx: u64,
    session_tx: u64,
    last_down: f64,
    last_up: f64,
    history: VecDeque<SpeedPoint>,
}

/// On-demand traffic monitor. Does NOT run any background timer; callers invoke `sample`
/// only while a UI window (main window or Mini panel) is visible.
pub struct TrafficMonitor {
    capacity: usize,
    reader: Arc<dyn CounterReader>,
    state: Mutex<State>,
}

impl TrafficMonitor {
    pub fn new(capacity: usize, reader: Arc<dyn CounterReader>) -> Self {
        let cap = capacity.max(10);
        Self {
            capacity: cap,
            reader,
            state: Mutex::new(State {
                active_id: String::new(),
                active_name: "本机网卡".to_string(),
                last_rx: 0,
                last_tx: 0,
                last_at: None,
                session_rx: 0,
                session_tx: 0,
                last_down: 0.0,
                last_up: 0.0,
                history: VecDeque::with_capacity(cap),
            }),
        }
    }

    pub fn sample(&self, preferred_ip: Option<&str>) -> TrafficSnapshot {
        self.sample_at(preferred_ip, Instant::now())
    }

    pub fn sample_at(&self, preferred_ip: Option<&str>, now: Instant) -> TrafficSnapshot {
        let sample = self.reader.read(preferred_ip);
        let mut s = self.state.lock().unwrap();
        let Some(cur) = sample else {
            s.last_down = 0.0;
            s.last_up = 0.0;
            push_point(&mut s.history, self.capacity, 0.0, 0.0);
            return build_snap(&s);
        };
        if cur.id.is_empty() {
            s.last_down = 0.0;
            s.last_up = 0.0;
            push_point(&mut s.history, self.capacity, 0.0, 0.0);
            return build_snap(&s);
        }

        let same = s.active_id == cur.id;
        if let Some(prev) = s.last_at {
            if now < prev {
                return build_snap(&s);
            }
            let elapsed = now.duration_since(prev).as_secs_f64();
            if same && elapsed <= 0.1 {
                return build_snap(&s);
            }
            if !same {
                s.active_id = cur.id;
                s.active_name = cur.name;
                s.last_rx = cur.rx_bytes;
                s.last_tx = cur.tx_bytes;
                s.last_at = Some(now);
                s.last_down = 0.0;
                s.last_up = 0.0;
                if s.history.is_empty() {
                    push_point(&mut s.history, self.capacity, 0.0, 0.0);
                }
                return build_snap(&s);
            }

            let d_rx = cur.rx_bytes.saturating_sub(s.last_rx);
            let d_tx = cur.tx_bytes.saturating_sub(s.last_tx);
            s.last_rx = cur.rx_bytes;
            s.last_tx = cur.tx_bytes;
            s.last_at = Some(now);
            s.active_name = cur.name;
            s.session_rx = s.session_rx.saturating_add(d_rx);
            s.session_tx = s.session_tx.saturating_add(d_tx);

            if elapsed > 10.0 {
                // Window was closed for > 10s: keep cumulative bytes, zero instantaneous rate to avoid spike.
                s.last_down = 0.0;
                s.last_up = 0.0;
                push_point(&mut s.history, self.capacity, 0.0, 0.0);
                return build_snap(&s);
            }
            s.last_down = d_rx as f64 / elapsed;
            s.last_up = d_tx as f64 / elapsed;
            let (d, u) = (s.last_down, s.last_up);
            push_point(&mut s.history, self.capacity, d, u);
            build_snap(&s)
        } else {
            s.active_id = cur.id;
            s.active_name = cur.name;
            s.last_rx = cur.rx_bytes;
            s.last_tx = cur.tx_bytes;
            s.last_at = Some(now);
            s.last_down = 0.0;
            s.last_up = 0.0;
            if s.history.is_empty() {
                push_point(&mut s.history, self.capacity, 0.0, 0.0);
            }
            build_snap(&s)
        }
    }

    pub fn snapshot(&self) -> TrafficSnapshot {
        build_snap(&self.state.lock().unwrap())
    }
}

fn push_point(history: &mut VecDeque<SpeedPoint>, cap: usize, down_bps: f64, up_bps: f64) {
    while history.len() >= cap {
        history.pop_front();
    }
    history.push_back(SpeedPoint { down_bps, up_bps });
}

fn build_snap(s: &State) -> TrafficSnapshot {
    TrafficSnapshot {
        adapter_name: s.active_name.clone(),
        down_bps: s.last_down,
        up_bps: s.last_up,
        session_down_bytes: s.session_rx,
        session_up_bytes: s.session_tx,
        history: s.history.iter().copied().collect(),
    }
}
