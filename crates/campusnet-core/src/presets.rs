use std::collections::BTreeMap;
use std::sync::OnceLock;

use serde::{Deserialize, Serialize};

const PRESETS_JSON: &str = include_str!("../../../assets/presets/schools.json");

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct Preset {
    pub id: String,
    pub name: String,
    #[serde(default, skip_serializing_if = "String::is_empty")]
    pub campus: String,
    #[serde(default)]
    pub vendor: String,
    #[serde(default)]
    pub tier: String,
    #[serde(default)]
    pub protocol: String,
    #[serde(default)]
    pub portal_scheme: String,
    #[serde(default)]
    pub portal_host: String,
    #[serde(default)]
    pub portal_port: u16,
    #[serde(default, skip_serializing_if = "is_false")]
    pub insecure_tls: bool,
    #[serde(default)]
    pub login_method: i32,
    #[serde(default)]
    pub account_prefix: String,
    #[serde(default, skip_serializing_if = "String::is_empty")]
    pub http_method: String,
    #[serde(default, skip_serializing_if = "is_false")]
    pub send_ipm: bool,
    #[serde(default, skip_serializing_if = "String::is_empty")]
    pub js_version: String,
    #[serde(default, skip_serializing_if = "BTreeMap::is_empty")]
    pub carriers: BTreeMap<String, String>,
    #[serde(default, skip_serializing_if = "String::is_empty")]
    pub notes: String,
    #[serde(default, skip_serializing_if = "String::is_empty")]
    pub source: String,
}

fn is_false(v: &bool) -> bool {
    !*v
}

impl Preset {
    pub fn display_name(&self) -> String {
        if self.campus.is_empty() {
            self.name.clone()
        } else {
            format!("{}（{}）", self.name, self.campus)
        }
    }
}

fn load_all() -> &'static [Preset] {
    static CACHE: OnceLock<Vec<Preset>> = OnceLock::new();
    CACHE.get_or_init(|| serde_json::from_str(PRESETS_JSON).expect("embedded schools.json valid"))
}

pub fn all() -> Vec<Preset> {
    load_all().to_vec()
}

pub fn find(id: &str) -> Option<Preset> {
    let target = id.trim().to_ascii_lowercase();
    if target.is_empty() {
        return None;
    }
    load_all()
        .iter()
        .find(|p| p.id.eq_ignore_ascii_case(&target))
        .cloned()
}

pub fn match_host(host: &str) -> Option<Preset> {
    let target = host.trim();
    if target.is_empty() {
        return None;
    }
    load_all()
        .iter()
        .find(|p| !p.portal_host.is_empty() && p.portal_host.eq_ignore_ascii_case(target))
        .cloned()
}

pub fn search(query: &str) -> Vec<Preset> {
    let q = query.trim().to_lowercase();
    if q.is_empty() {
        return all();
    }
    load_all()
        .iter()
        .filter(|p| {
            let hay = format!(
                "{} {} {} {} {} {}",
                p.id, p.name, p.campus, p.vendor, p.protocol, p.portal_host
            )
            .to_lowercase();
            hay.contains(&q)
        })
        .cloned()
        .collect()
}
