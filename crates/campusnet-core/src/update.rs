use std::time::Duration;

use serde::{Deserialize, Serialize};
use serde_json::Value;

use crate::util::build_http_agent;

pub const RELEASES_API: &str = "https://api.github.com/repos/likeisall/CampusNet/releases/latest";
pub const RELEASES_PAGE: &str = "https://github.com/likeisall/CampusNet/releases";

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct UpdateCheckResult {
    pub ok: bool,
    pub current_version: String,
    pub latest_version: String,
    pub has_update: bool,
    pub release_url: String,
    pub published_at: String,
    pub notes: String,
    pub error: String,
}

/// Manually checks GitHub Releases for a newer version. Never downloads or overwrites binaries.
pub fn check_latest(current_version: &str, proxy_url: Option<&str>) -> UpdateCheckResult {
    check_url(RELEASES_API, current_version, proxy_url)
}

pub fn check_url(api_url: &str, current_version: &str, proxy_url: Option<&str>) -> UpdateCheckResult {
    let mut out = UpdateCheckResult {
        ok: false,
        current_version: current_version.trim_start_matches('v').to_string(),
        latest_version: String::new(),
        has_update: false,
        release_url: RELEASES_PAGE.to_string(),
        published_at: String::new(),
        notes: String::new(),
        error: String::new(),
    };
    let env_proxy = proxy_url
        .map(String::from)
        .or_else(|| std::env::var("HTTPS_PROXY").ok())
        .or_else(|| std::env::var("https_proxy").ok())
        .or_else(|| std::env::var("HTTP_PROXY").ok());

    let agent = build_http_agent(
        Duration::from_secs(10),
        Duration::from_secs(5),
        false,
        env_proxy.as_deref(),
        false,
    );
    let resp = match agent
        .get(api_url)
        .set("Accept", "application/vnd.github+json")
        .call()
    {
        Ok(r) => r,
        Err(e) => {
            out.error = format!("检查更新失败：{e}");
            return out;
        }
    };
    let Ok(val) = resp.into_json::<Value>() else {
        out.error = "解析 GitHub Release 响应失败".to_string();
        return out;
    };
    let tag = val
        .get("tag_name")
        .and_then(|v| v.as_str())
        .unwrap_or("")
        .trim();
    if tag.is_empty() {
        out.error = "未找到有效版本标签".to_string();
        return out;
    }
    let latest = tag.trim_start_matches('v').to_string();
    out.has_update = is_newer(&out.current_version, &latest);
    out.latest_version = latest;
    if let Some(u) = val.get("html_url").and_then(|v| v.as_str()) {
        if u.starts_with("https://github.com/") {
            out.release_url = u.to_string();
        }
    }
    out.published_at = val
        .get("published_at")
        .and_then(|v| v.as_str())
        .unwrap_or("")
        .to_string();
    out.notes = val
        .get("body")
        .and_then(|v| v.as_str())
        .unwrap_or("")
        .chars()
        .take(600)
        .collect();
    out.ok = true;
    out
}

pub fn is_newer(current: &str, candidate: &str) -> bool {
    parse_semver(candidate) > parse_semver(current)
}

fn parse_semver(s: &str) -> (u32, u32, u32) {
    let clean = s
        .trim()
        .trim_start_matches('v')
        .split(['-', '+'])
        .next()
        .unwrap_or("");
    let mut it = clean.split('.').map(|p| p.parse::<u32>().unwrap_or(0));
    (
        it.next().unwrap_or(0),
        it.next().unwrap_or(0),
        it.next().unwrap_or(0),
    )
}
