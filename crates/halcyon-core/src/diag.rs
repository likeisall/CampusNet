use serde::{Deserialize, Serialize};

use crate::accounts::Account;
use crate::config::Config;
use crate::engine::{DiagResult, EngineStatus};
use crate::portal::discovery::DiscoveryResult;
use crate::util::{format_local_datetime, now_unix_secs, sanitize_secrets};

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct RedactedConfig {
    pub preset_id: String,
    pub protocol: String,
    pub portal_scheme: String,
    pub portal_host_masked: String,
    pub portal_port: u16,
    pub insecure_tls: bool,
    pub login_method: i32,
    pub account_prefix: String,
    pub terminal_type: i32,
    pub http_method: String,
    pub send_ipm: bool,
    pub has_wlan_user_ip: bool,
    pub has_wlan_user_mac: bool,
    pub has_wlan_ac_ip: bool,
    pub has_wlan_ac_name: bool,
    pub js_version: String,
    pub interval_seconds: i32,
    pub login_retry_count: i32,
    pub post_login_wait_sec: i32,
    pub has_self_service_url: bool,
    pub ui_theme: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct RedactedAccountSummary {
    pub index: usize,
    pub carrier: String,
    pub has_at_suffix: bool,
    pub has_password: bool,
    pub undecryptable: bool,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct DiagBundle {
    pub version: String,
    pub os: String,
    pub arch: String,
    pub daemon_mode: String,
    pub generated_at: String,
    pub config: RedactedConfig,
    pub accounts: Vec<RedactedAccountSummary>,
    pub status: EngineStatus,
    pub diag: DiagResult,
    pub discovery: Option<DiscoveryResult>,
    pub logs: Vec<String>,
}

#[allow(clippy::too_many_arguments)]
pub fn build_bundle(
    version: &str,
    daemon_mode: &str,
    cfg: &Config,
    accounts: &[Account],
    mut status: EngineStatus,
    mut diag: DiagResult,
    mut discovery: Option<DiscoveryResult>,
    raw_logs: &[String],
) -> DiagBundle {
    let mut secrets: Vec<String> = Vec::new();
    for a in accounts {
        if !a.password.is_empty() {
            secrets.push(a.password.clone());
            let enc: String = url::form_urlencoded::byte_serialize(a.password.as_bytes()).collect();
            if enc != a.password {
                secrets.push(enc);
            }
        }
        if let Some(ref ct) = a.preserved_ciphertext {
            if !ct.is_empty() {
                secrets.push(ct.clone());
            }
        }
        if a.id.len() >= 4 {
            secrets.push(a.id.clone());
            let enc: String = url::form_urlencoded::byte_serialize(a.id.as_bytes()).collect();
            if enc != a.id {
                secrets.push(enc);
            }
        }
        if a.full.len() >= 4 {
            secrets.push(a.full.clone());
            let enc: String = url::form_urlencoded::byte_serialize(a.full.as_bytes()).collect();
            if enc != a.full {
                secrets.push(enc);
            }
        }
        if a.name.chars().count() >= 2 && a.name != "主账号" && !a.name.starts_with("账号") {
            secrets.push(a.name.clone());
        }
    }
    if !cfg.portal_host.is_empty() {
        secrets.push(cfg.portal_host.clone());
    }
    if !cfg.wlan_user_ip.is_empty() {
        secrets.push(cfg.wlan_user_ip.clone());
    }
    if !cfg.wlan_user_mac.is_empty() {
        secrets.push(cfg.wlan_user_mac.clone());
    }
    if !status.ip.is_empty() {
        secrets.push(status.ip.clone());
    }
    if let Some(ref d) = discovery {
        if !d.wlan_ac_ip.is_empty() {
            secrets.push(d.wlan_ac_ip.clone());
        }
        if !d.wlan_ac_name.is_empty() {
            secrets.push(d.wlan_ac_name.clone());
        }
        if !d.wlan_user_ip.is_empty() {
            secrets.push(d.wlan_user_ip.clone());
        }
        if !d.wlan_user_mac.is_empty() {
            secrets.push(d.wlan_user_mac.clone());
        }
    }
    // Longest first so shorter substrings don't break replacement of longer IDs/passwords.
    secrets.sort_by_key(|a| std::cmp::Reverse(a.len()));
    secrets.dedup();

    let redact_query_params = |s: &str| -> String {
        static PARAM_RE: std::sync::OnceLock<regex_lite::Regex> = std::sync::OnceLock::new();
        let re = PARAM_RE.get_or_init(|| {
            regex_lite::Regex::new(
                r#"(?i)([?&](?:wlan_?user_?ip|wlan_?user_?mac|wlan_?ac_?ip|wlan_?ac_?name|user_?ip|usermac|mac|ip|user_?account|account|uid)=)[^&\s"'<>]*"#,
            )
            .unwrap()
        });
        re.replace_all(s, "${1}***").into_owned()
    };
    let redact = |s: &str| -> String {
        let mut out = redact_query_params(&sanitize_secrets(s));
        for sec in &secrets {
            if !sec.is_empty() {
                out = out.replace(sec.as_str(), "***");
            }
        }
        out
    };

    status.account = redact(&status.account);
    status.account_full = redact(&status.account_full);
    status.account_text = redact(&status.account_text);
    status.ip = mask_ip(&status.ip);
    status.portal = if cfg.portal_host.is_empty() {
        String::new()
    } else {
        format!("{}:{}", mask_host(&cfg.portal_host), cfg.portal_port)
    };
    for att in &mut status.last_attempts {
        att.name = redact(&att.name);
        att.full = "***".to_string();
        att.reason = redact(&att.reason);
    }

    for pr in &mut diag.probe_results {
        pr.url = redact(&pr.url);
        pr.reason = redact(&pr.reason);
        pr.redirect_url = redact(&pr.redirect_url);
    }
    for sc in &mut diag.self_check {
        *sc = redact(sc);
    }

    if let Some(ref mut d) = discovery {
        d.portal_host = mask_host(&d.portal_host);
        d.wlan_user_ip = mask_ip(&d.wlan_user_ip);
        d.wlan_ac_ip = mask_ip(&d.wlan_ac_ip);
        d.wlan_ac_name = if d.wlan_ac_name.is_empty() {
            String::new()
        } else {
            "***".to_string()
        };
        d.wlan_user_mac = if d.wlan_user_mac.is_empty() {
            String::new()
        } else {
            "***".to_string()
        };
        d.self_service_url = if d.self_service_url.is_empty() {
            String::new()
        } else {
            "(configured)".to_string()
        };
        for n in &mut d.notes {
            *n = redact(n);
        }
        for w in &mut d.protocol_warnings {
            *w = redact(w);
        }
    }

    let logs = raw_logs.iter().map(|l| redact(l)).collect();
    let acct_summary = accounts
        .iter()
        .enumerate()
        .map(|(i, a)| RedactedAccountSummary {
            index: i,
            carrier: a.carrier.clone(),
            has_at_suffix: a.full.contains('@'),
            has_password: !a.password.is_empty(),
            undecryptable: a.has_undecryptable_password(),
        })
        .collect();

    DiagBundle {
        version: version.to_string(),
        os: std::env::consts::OS.to_string(),
        arch: std::env::consts::ARCH.to_string(),
        daemon_mode: daemon_mode.to_string(),
        generated_at: format_local_datetime(now_unix_secs()),
        config: RedactedConfig {
            preset_id: cfg.preset_id.clone(),
            protocol: cfg.protocol.clone(),
            portal_scheme: cfg.portal_scheme.clone(),
            portal_host_masked: mask_host(&cfg.portal_host),
            portal_port: cfg.portal_port,
            insecure_tls: cfg.insecure_tls,
            login_method: cfg.login_method,
            account_prefix: cfg.account_prefix.clone(),
            terminal_type: cfg.terminal_type,
            http_method: cfg.http_method.clone(),
            send_ipm: cfg.send_ipm,
            has_wlan_user_ip: !cfg.wlan_user_ip.is_empty(),
            has_wlan_user_mac: !cfg.wlan_user_mac.is_empty(),
            has_wlan_ac_ip: !cfg.wlan_ac_ip.is_empty(),
            has_wlan_ac_name: !cfg.wlan_ac_name.is_empty(),
            js_version: cfg.js_version.clone(),
            interval_seconds: cfg.interval_seconds,
            login_retry_count: cfg.login_retry_count,
            post_login_wait_sec: cfg.post_login_wait_sec,
            has_self_service_url: !cfg.self_service_url.is_empty(),
            ui_theme: cfg.ui_theme.clone(),
        },
        accounts: acct_summary,
        status,
        diag,
        discovery,
        logs,
    }
}

fn mask_ip(ip: &str) -> String {
    let t = ip.trim();
    if t.is_empty() {
        return String::new();
    }
    let parts: Vec<&str> = t.split('.').collect();
    if parts.len() == 4 {
        return format!("{}.{}.*.*", parts[0], parts[1]);
    }
    "***".to_string()
}

fn mask_host(host: &str) -> String {
    let t = host.trim();
    if t.is_empty() {
        return String::new();
    }
    if t.parse::<std::net::Ipv4Addr>().is_ok() {
        return mask_ip(t);
    }
    let parts: Vec<&str> = t.split('.').collect();
    if parts.len() >= 2 {
        return format!("***.{}", parts[parts.len() - 1]);
    }
    "***".to_string()
}
