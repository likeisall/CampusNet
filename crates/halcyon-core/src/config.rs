use std::collections::BTreeMap;
use std::fs;
use std::net::IpAddr;
use std::path::Path;

use serde::{Deserialize, Serialize};
use serde_json::Value;
use url::Url;

use crate::presets::Preset;
use crate::util::atomic_write;

pub const PROTO_EPORTAL: &str = "eportal";
pub const PROTO_EPORTAL_LEGACY: &str = "eportal_legacy";
pub const PROTO_ACSETTING: &str = "acsetting";
pub const PROTO_DRCOM: &str = "drcom";

fn is_false(v: &bool) -> bool {
    !*v
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(default)]
pub struct Config {
    #[serde(skip_serializing_if = "String::is_empty")]
    pub preset_id: String,
    pub protocol: String,
    pub portal_scheme: String,
    pub portal_host: String,
    pub portal_port: u16,
    #[serde(skip_serializing_if = "is_false")]
    pub insecure_tls: bool,
    pub login_method: i32,
    pub account_prefix: String,
    pub terminal_type: i32,
    #[serde(skip_serializing_if = "String::is_empty")]
    pub http_method: String,
    #[serde(skip_serializing_if = "is_false")]
    pub send_ipm: bool,
    #[serde(skip_serializing_if = "String::is_empty")]
    pub wlan_user_ip: String,
    #[serde(skip_serializing_if = "String::is_empty")]
    pub wlan_user_mac: String,
    #[serde(skip_serializing_if = "String::is_empty")]
    pub wlan_ac_ip: String,
    #[serde(skip_serializing_if = "String::is_empty")]
    pub wlan_ac_name: String,
    pub js_version: String,
    #[serde(skip_serializing_if = "BTreeMap::is_empty")]
    pub carriers: BTreeMap<String, String>,

    pub probe_urls: Vec<String>,
    pub interval_seconds: i32,
    pub login_retry_count: i32,
    pub post_login_wait_sec: i32,
    pub post_login_poll_sec: i32,
    pub hard_fail_patterns: Vec<String>,
    pub notify_enabled: bool,

    pub self_service_url: String,

    #[serde(skip_serializing_if = "String::is_empty")]
    pub ui_theme: String,
    #[serde(skip_serializing_if = "String::is_empty")]
    pub ui_accent: String,
    #[serde(default = "default_ui_font_scale")]
    pub ui_font_scale: u16,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub window_x: Option<i32>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub window_y: Option<i32>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub window_width: Option<i32>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub window_height: Option<i32>,

    /// Preserves unknown fields from legacy v2.2.2 configs (e.g. `ui_surface`, `ui_accent`).
    #[serde(flatten)]
    pub extra: BTreeMap<String, Value>,
}

impl Default for Config {
    fn default() -> Self {
        Self {
            preset_id: String::new(),
            protocol: PROTO_EPORTAL.to_string(),
            portal_scheme: "http".to_string(),
            portal_host: String::new(),
            portal_port: 801,
            insecure_tls: false,
            login_method: 1,
            account_prefix: "auto".to_string(),
            terminal_type: 1,
            http_method: "get".to_string(),
            send_ipm: false,
            wlan_user_ip: String::new(),
            wlan_user_mac: String::new(),
            wlan_ac_ip: String::new(),
            wlan_ac_name: String::new(),
            js_version: "4.1.3".to_string(),
            carriers: BTreeMap::new(),
            probe_urls: default_probe_urls(),
            interval_seconds: 60,
            login_retry_count: 3,
            post_login_wait_sec: 45,
            post_login_poll_sec: 5,
            hard_fail_patterns: default_hard_fail_patterns(),
            notify_enabled: true,
            self_service_url: String::new(),
            ui_theme: "light".to_string(),
            ui_accent: "mono".to_string(),
            ui_font_scale: 100,
            window_x: None,
            window_y: None,
            window_width: None,
            window_height: None,
            extra: BTreeMap::new(),
        }
    }
}

pub fn default_probe_urls() -> Vec<String> {
    vec![
        "http://connect.rom.miui.com/generate_204".to_string(),
        "http://www.baidu.com".to_string(),
    ]
}

pub fn default_hard_fail_patterns() -> Vec<String> {
    [
        "停机",
        "欠费",
        "余额不足",
        "缴费",
        "已过期",
        "过期",
        "到期",
        "时长耗尽",
        "时长已用完",
        "时长不足",
        "流量耗尽",
        "流量已用完",
        "流量不足",
        "密码错误",
        "密码不正确",
        "密码有误",
        "认证失败",
        "账号不存在",
        "用户不存在",
        "未注册",
        "未开通",
        "已锁定",
        "被锁定",
        "已停用",
        "已禁用",
        "已销户",
    ]
    .into_iter()
    .map(String::from)
    .collect()
}

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
pub struct ConfigPatch {
    pub preset_id: Option<String>,
    pub protocol: Option<String>,
    pub portal_scheme: Option<String>,
    pub portal_host: Option<String>,
    pub portal_port: Option<u16>,
    pub insecure_tls: Option<bool>,
    pub login_method: Option<i32>,
    pub account_prefix: Option<String>,
    pub terminal_type: Option<i32>,
    pub http_method: Option<String>,
    pub send_ipm: Option<bool>,
    pub wlan_user_ip: Option<String>,
    pub wlan_user_mac: Option<String>,
    pub wlan_ac_ip: Option<String>,
    pub wlan_ac_name: Option<String>,
    pub js_version: Option<String>,
    pub carriers: Option<BTreeMap<String, String>>,
    pub probe_urls: Option<Vec<String>>,
    pub interval_seconds: Option<i32>,
    pub login_retry_count: Option<i32>,
    pub post_login_wait_sec: Option<i32>,
    pub post_login_poll_sec: Option<i32>,
    pub hard_fail_patterns: Option<Vec<String>>,
    pub notify_enabled: Option<bool>,
    pub self_service_url: Option<String>,
    pub ui_theme: Option<String>,
    pub ui_accent: Option<String>,
    pub ui_font_scale: Option<u16>,
    pub window_x: Option<i32>,
    pub window_y: Option<i32>,
    pub window_width: Option<i32>,
    pub window_height: Option<i32>,
}

impl ConfigPatch {
    pub fn apply(&self, cfg: &mut Config) {
        macro_rules! set_if {
            ($field:ident) => {
                if let Some(ref v) = self.$field {
                    cfg.$field = v.clone();
                }
            };
        }
        set_if!(preset_id);
        set_if!(protocol);
        set_if!(portal_scheme);
        set_if!(portal_host);
        set_if!(portal_port);
        set_if!(insecure_tls);
        set_if!(login_method);
        set_if!(account_prefix);
        set_if!(terminal_type);
        set_if!(http_method);
        set_if!(send_ipm);
        set_if!(wlan_user_ip);
        set_if!(wlan_user_mac);
        set_if!(wlan_ac_ip);
        set_if!(wlan_ac_name);
        set_if!(js_version);
        set_if!(carriers);
        set_if!(probe_urls);
        set_if!(interval_seconds);
        set_if!(login_retry_count);
        set_if!(post_login_wait_sec);
        set_if!(post_login_poll_sec);
        set_if!(hard_fail_patterns);
        set_if!(notify_enabled);
        set_if!(self_service_url);
        set_if!(ui_theme);
        set_if!(ui_accent);
        set_if!(ui_font_scale);
        if let Some(v) = self.window_x {
            cfg.window_x = Some(v);
        }
        if let Some(v) = self.window_y {
            cfg.window_y = Some(v);
        }
        if let Some(v) = self.window_width {
            cfg.window_width = Some(v);
        }
        if let Some(v) = self.window_height {
            cfg.window_height = Some(v);
        }
        cfg.normalize();
    }
}

impl Config {
    pub fn normalize(&mut self) {
        let raw_host = self.portal_host.trim().to_string();
        if raw_host.len() >= 8 && raw_host[..8].eq_ignore_ascii_case("https://") {
            self.portal_scheme = "https".to_string();
        } else if raw_host.len() >= 7
            && raw_host[..7].eq_ignore_ascii_case("http://")
            && self.portal_scheme.is_empty()
        {
            self.portal_scheme = "http".to_string();
        }
        self.portal_host = sanitize_host(&raw_host);
        self.portal_scheme = normalize_choice(&self.portal_scheme, &["http", "https"], "http");
        self.protocol = normalize_choice(
            &self.protocol,
            &[
                PROTO_EPORTAL,
                PROTO_EPORTAL_LEGACY,
                PROTO_ACSETTING,
                PROTO_DRCOM,
            ],
            PROTO_EPORTAL,
        );

        if self.portal_port == 0 {
            self.portal_port = if self.protocol == PROTO_DRCOM {
                80
            } else if self.portal_scheme == "https" {
                802
            } else {
                801
            };
        }
        if !(0..=99).contains(&self.login_method) {
            self.login_method = if self.protocol == PROTO_DRCOM { 0 } else { 1 };
        }
        if self.terminal_type != 1 && self.terminal_type != 2 {
            self.terminal_type = 1;
        }
        let pref = self.account_prefix.trim().to_string();
        self.account_prefix = if pref.eq_ignore_ascii_case("none") || pref == "0" {
            String::new()
        } else if pref.eq_ignore_ascii_case("auto") {
            "auto".to_string()
        } else {
            pref
        };
        let default_method = if self.protocol == PROTO_ACSETTING {
            "post"
        } else {
            "get"
        };
        self.http_method = normalize_choice(&self.http_method, &["get", "post"], default_method);

        if self.interval_seconds < 10 {
            self.interval_seconds = 60;
        } else if self.interval_seconds > 86_400 {
            self.interval_seconds = 86_400;
        }
        if self.login_retry_count < 1 {
            self.login_retry_count = 3;
        } else if self.login_retry_count > 20 {
            self.login_retry_count = 20;
        }
        if self.post_login_wait_sec < 5 {
            self.post_login_wait_sec = 45;
        } else if self.post_login_wait_sec > 600 {
            self.post_login_wait_sec = 600;
        }
        if self.post_login_poll_sec < 1 {
            self.post_login_poll_sec = 5;
        }
        if self.post_login_poll_sec > self.post_login_wait_sec {
            self.post_login_poll_sec = self.post_login_wait_sec;
        }
        self.js_version = self.js_version.trim().to_string();
        if self.js_version.is_empty() {
            self.js_version = "4.1.3".to_string();
        }
        self.probe_urls = self
            .probe_urls
            .iter()
            .map(|s| s.trim().to_string())
            .filter(|s| !s.is_empty())
            .collect();
        if self.probe_urls.is_empty() {
            self.probe_urls = default_probe_urls();
        }
        self.hard_fail_patterns = self
            .hard_fail_patterns
            .iter()
            .map(|s| s.trim().to_string())
            .filter(|s| !s.is_empty())
            .collect();
        if self.hard_fail_patterns.is_empty() {
            self.hard_fail_patterns = default_hard_fail_patterns();
        }

        self.wlan_user_ip = self.wlan_user_ip.trim().to_string();
        self.wlan_user_mac = self.wlan_user_mac.trim().to_string();
        self.wlan_ac_ip = self.wlan_ac_ip.trim().to_string();
        self.wlan_ac_name = self.wlan_ac_name.trim().to_string();
        self.self_service_url = normalize_self_service_url(&self.self_service_url);
        self.ui_theme = normalize_choice(&self.ui_theme, &["light", "dark", "system"], "light");
        self.ui_accent = normalize_choice(
            &self.ui_accent,
            &["mono", "teal", "blue", "green", "amber", "indigo"],
            "mono",
        );
        self.ui_font_scale = match self.ui_font_scale {
            95 | 100 | 110 | 120 => self.ui_font_scale,
            0 => 100,
            v if v < 98 => 95,
            v if v < 105 => 100,
            v if v < 115 => 110,
            _ => 120,
        };
        self.preset_id = self.preset_id.trim().to_string();

        if let Some(x) = self.window_x {
            if !(-16_000..=16_000).contains(&x) {
                self.window_x = None;
            }
        }
        if let Some(y) = self.window_y {
            if !(-16_000..=16_000).contains(&y) {
                self.window_y = None;
            }
        }
        self.window_width = self
            .window_width
            .and_then(|w| if w <= 0 { None } else { Some(w.clamp(480, 7680)) });
        self.window_height = self
            .window_height
            .and_then(|h| if h <= 0 { None } else { Some(h.clamp(420, 4320)) });
    }

    pub fn apply_preset(&mut self, p: &Preset) {
        self.preset_id = p.id.clone();
        if !p.protocol.is_empty() {
            self.protocol = p.protocol.clone();
        }
        if !p.portal_scheme.is_empty() {
            self.portal_scheme = p.portal_scheme.clone();
        }
        if !p.portal_host.is_empty() {
            self.portal_host = p.portal_host.clone();
        }
        if p.portal_port > 0 {
            self.portal_port = p.portal_port;
        }
        self.insecure_tls = p.insecure_tls;
        self.login_method = p.login_method;
        self.account_prefix = p.account_prefix.clone();
        if !p.http_method.is_empty() {
            self.http_method = p.http_method.clone();
        }
        self.send_ipm = p.send_ipm;
        if !p.js_version.is_empty() {
            self.js_version = p.js_version.clone();
        }
        self.carriers = p.carriers.clone();
        self.normalize();
    }

    pub fn formatted_host(&self) -> String {
        if self.portal_host.contains(':') && !self.portal_host.starts_with('[') {
            format!("[{}]", self.portal_host)
        } else {
            self.portal_host.clone()
        }
    }

    /// Formats `host[:port]`, omitting default ports (`http:80`, `https:443`) to match browser requests.
    pub fn portal_authority(&self) -> String {
        let h = self.formatted_host();
        if h.is_empty() {
            return String::new();
        }
        if (self.portal_scheme == "http" && self.portal_port == 80)
            || (self.portal_scheme == "https" && self.portal_port == 443)
        {
            h
        } else {
            format!("{h}:{}", self.portal_port)
        }
    }

    pub fn portal_base_url(&self) -> String {
        let auth = self.portal_authority();
        if auth.is_empty() {
            String::new()
        } else {
            format!("{}://{auth}", self.portal_scheme)
        }
    }

    pub fn load(path: &Path) -> (Self, Option<String>) {
        Self::load_internal(path, true)
    }

    pub fn load_read_only(path: &Path) -> (Self, Option<String>) {
        Self::load_internal(path, false)
    }

    fn load_internal(path: &Path, create_if_missing: bool) -> (Self, Option<String>) {
        let mut def = Self::default();
        let raw = match fs::read(path) {
            Ok(b) => b,
            Err(e) if e.kind() == std::io::ErrorKind::NotFound => {
                if create_if_missing {
                    let _ = def.save(path);
                }
                return (def, None);
            }
            Err(e) => return (def, Some(e.to_string())),
        };
        let slice = raw.strip_prefix(&[0xEF, 0xBB, 0xBF]).unwrap_or(&raw);
        let text = match std::str::from_utf8(slice) {
            Ok(s) => s,
            Err(e) => return (def, Some(format!("config.json UTF-8 无效: {e}"))),
        };
        if text.trim().is_empty() {
            return (def, None);
        }
        match serde_json::from_str::<Config>(text) {
            Ok(mut loaded) => {
                loaded.normalize();
                (loaded, None)
            }
            Err(e) => (def, Some(format!("解析 config.json 失败: {e}"))),
        }
    }

    pub fn save(&mut self, path: &Path) -> Result<(), String> {
        self.normalize();
        let mut bytes = serde_json::to_vec_pretty(self).map_err(|e| e.to_string())?;
        bytes.push(b'\n');
        atomic_write(path, &bytes, None).map_err(|e| e.to_string())
    }
}

pub fn sanitize_host(host: &str) -> String {
    let mut h = host.trim();
    if h.len() >= 7 && h[..7].eq_ignore_ascii_case("http://") {
        h = &h[7..];
    } else if h.len() >= 8 && h[..8].eq_ignore_ascii_case("https://") {
        h = &h[8..];
    }
    if let Some(i) = h.find(['/', '?', '#']) {
        h = &h[..i];
    }
    if let Some(at) = h.rfind('@') {
        h = &h[at + 1..];
    }
    let clean: String = h.chars().filter(|c| !c.is_whitespace()).collect();
    if clean.is_empty() {
        return String::new();
    }
    if clean.starts_with('[') {
        return match clean.find(']') {
            Some(c) if c > 0 => clean[..=c].to_string(),
            _ => clean,
        };
    }
    if clean.matches(':').count() >= 2 {
        if let Ok(IpAddr::V6(_)) = clean.parse::<IpAddr>() {
            return clean;
        }
    }
    if let Some(colon) = clean.rfind(':') {
        let tail = &clean[colon + 1..];
        if !tail.is_empty() && tail.bytes().all(|b| b.is_ascii_digit()) {
            return clean[..colon].trim().to_string();
        }
    }
    clean
}

pub fn normalize_self_service_url(raw: &str) -> String {
    let mut s = raw.trim();
    if s.is_empty() {
        return String::new();
    }
    if let Some(i) = s.find(['?', '#']) {
        s = s[..i].trim();
    }
    if s.is_empty() {
        return String::new();
    }
    let low = s.to_ascii_lowercase();
    let owned = if low.starts_with("http://") || low.starts_with("https://") {
        s.to_string()
    } else if s.contains("://")
        || low.starts_with("javascript:")
        || low.starts_with("data:")
        || low.starts_with("file:")
    {
        return String::new();
    } else {
        format!("http://{s}")
    };
    let Ok(u) = Url::parse(&owned) else {
        return String::new();
    };
    let scheme = u.scheme().to_ascii_lowercase();
    if scheme != "http" && scheme != "https" {
        return String::new();
    }
    let Some(host) = u.host_str() else {
        return String::new();
    };
    let host_part = match u.port() {
        Some(p) => format!("{host}:{p}"),
        None => host.to_string(),
    };
    format!("{scheme}://{host_part}{}", u.path())
        .trim_end_matches('/')
        .to_string()
}

fn default_ui_font_scale() -> u16 {
    100
}

fn normalize_choice(val: &str, allowed: &[&str], fallback: &str) -> String {
    let v = val.trim().to_ascii_lowercase();
    if allowed.iter().any(|&a| a == v) {
        v
    } else {
        fallback.to_string()
    }
}
