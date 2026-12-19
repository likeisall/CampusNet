pub mod discovery;

use std::sync::OnceLock;
use std::time::Duration;

use regex_lite::Regex;
use serde::{Deserialize, Serialize};
use serde_json::Value;
use url::Url;

use crate::config::{Config, PROTO_ACSETTING, PROTO_DRCOM, PROTO_EPORTAL_LEGACY};
use crate::util::{
    build_http_agent, build_query, decode_with_charset, extract_charset, format_mac_dash,
    ipv4_to_hex, loose_i32, loose_i64, loose_string, now_unix_secs, random_u32, read_limited_bytes,
    sanitize_secrets, unwrap_jsonp,
};

const MAX_BODY_BYTES: usize = 2 * 1024 * 1024;

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum FailureKind {
    Soft,
    Hard,
    AlreadyOnline,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct PortalResult {
    pub ok: bool,
    pub msg: String,
    pub ret_code: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct PortalConfigInfo {
    pub login_method: i32,
    pub en_md5: i32,
    pub account_prefix: i32,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct PortalSessionInfo {
    pub online: bool,
    pub uid: String,
    pub used_flow_kb: i64,
    pub used_time_minutes: i64,
    pub session_duration_sec: i64,
    pub ipv4: String,
    pub ipv6: String,
    pub fetched_at_unix: i64,
}

#[derive(Debug, Clone)]
pub struct LoginRequest<'a> {
    pub account_full: &'a str,
    pub password: &'a str,
    pub ip: &'a str,
    pub mac: &'a str,
}

/// Unified portal protocol adapter abstraction (Dr.COM/Huawei variants today;
/// Srun / Ruijie adapters can be added later without changing engine code).
pub trait Adapter: Send + Sync {
    fn name(&self) -> &'static str;
    fn login(&self, req: &LoginRequest<'_>) -> Result<PortalResult, String>;
    fn logout(&self, ip: &str, mac: &str) -> Result<PortalResult, String>;
    fn load_config(&self) -> Result<PortalConfigInfo, String>;
    fn session_status(&self) -> Option<PortalSessionInfo>;
    fn self_check(&self) -> Vec<String>;
}

pub fn default_portal_agent(insecure_tls: bool) -> ureq::Agent {
    build_http_agent(
        Duration::from_secs(15),
        Duration::from_secs(5),
        insecure_tls,
        None,
        false,
    )
}

pub fn create_adapter(cfg: &Config, agent: Option<ureq::Agent>, status_port: u16) -> Box<dyn Adapter> {
    Box::new(DrComAdapter::new(cfg.clone(), agent, status_port))
}

pub fn classify(cfg: &Config, res: &PortalResult) -> FailureKind {
    if res.ok {
        return FailureKind::Soft;
    }
    match res.ret_code.trim() {
        "1" | "4" => return FailureKind::Hard,
        "2" => return FailureKind::AlreadyOnline,
        "3" => return FailureKind::Soft,
        _ => {}
    }
    for pat in &cfg.hard_fail_patterns {
        if !pat.is_empty() && res.msg.contains(pat.as_str()) {
            return FailureKind::Hard;
        }
    }
    FailureKind::Soft
}

pub struct DrComAdapter {
    cfg: Config,
    agent: ureq::Agent,
    status_port: u16,
}

impl DrComAdapter {
    pub fn new(cfg: Config, agent: Option<ureq::Agent>, status_port: u16) -> Self {
        let a = agent.unwrap_or_else(|| default_portal_agent(cfg.insecure_tls));
        Self {
            cfg,
            agent: a,
            status_port: if status_port == 0 { 80 } else { status_port },
        }
    }

    fn base_url(&self) -> String {
        self.cfg.portal_base_url()
    }

    fn status_base_url(&self) -> String {
        let h = self.cfg.formatted_host();
        if h.is_empty() {
            return String::new();
        }
        if self.status_port == 80 {
            format!("http://{h}")
        } else {
            format!("http://{h}:{}", self.status_port)
        }
    }

    /// Resolves the account prefix per Dr.COM `_a40.js` rules:
    /// when `account_prefix == "auto"`, reads `loadConfig` (`1` -> `,0,` for PC, `,1,` for mobile).
    /// Explicit strings (`,0,`, `,1,`, `,a,`, `,b,`, etc.) are returned directly.
    fn resolve_prefix(&self, raw_account: &str) -> String {
        // Avoid double-prefixing if user already stored `,0,...` or `,1,...`.
        if raw_account.starts_with(',') && raw_account.len() >= 3 && raw_account.as_bytes()[2] == b',' {
            return String::new();
        }
        let pref = self.cfg.account_prefix.trim();
        if pref.is_empty() || pref.eq_ignore_ascii_case("none") || pref == "0" {
            return String::new();
        }
        if pref.eq_ignore_ascii_case("auto") {
            if let Ok(info) = self.load_config() {
                if info.account_prefix == 1 {
                    return if self.cfg.terminal_type == 2 {
                        ",1,".to_string()
                    } else {
                        ",0,".to_string()
                    };
                }
            }
            return String::new();
        }
        pref.to_string()
    }

    fn prefixed_account(&self, raw_account: &str) -> String {
        let p = self.resolve_prefix(raw_account);
        if p.is_empty() {
            raw_account.to_string()
        } else {
            format!("{p}{raw_account}")
        }
    }

    fn login_eportal(&self, req: &LoginRequest<'_>, legacy_query_path: bool) -> Result<PortalResult, String> {
        let base = self.base_url();
        if base.is_empty() {
            return Err("门户地址未配置".to_string());
        }
        let user_account = self.prefixed_account(req.account_full);
        let v = (1_000_000_000u32 + (random_u32() % 1_147_483_647)).to_string();
        let lm = self.cfg.login_method.to_string();
        let tt = self.cfg.terminal_type.to_string();

        let mut pairs: Vec<(&str, &str)> = Vec::with_capacity(16);
        if legacy_query_path {
            pairs.push(("c", "Portal"));
            pairs.push(("a", "login"));
        }
        pairs.extend_from_slice(&[
            ("callback", "jsonpReturn"),
            ("login_method", &lm),
            ("user_account", &user_account),
            ("user_password", req.password),
            ("wlan_user_ip", req.ip),
            ("wlan_user_ipv6", ""),
            ("wlan_user_mac", req.mac),
            ("wlan_ac_ip", &self.cfg.wlan_ac_ip),
            ("wlan_ac_name", &self.cfg.wlan_ac_name),
            ("jsVersion", &self.cfg.js_version),
            ("terminal_type", &tt),
            ("lang", "zh-cn"),
            ("v", &v),
        ]);
        let query = build_query(&pairs);
        let url = if legacy_query_path {
            format!("{base}/eportal/?{query}")
        } else {
            format!("{base}/eportal/portal/login?{query}")
        };

        let (status, location, body) = self.http_get(&url)?;
        if (300..400).contains(&status) {
            return parse_legacy_response(status, location.as_deref(), &body);
        }
        if status != 200 {
            return Err(format!("门户返回 HTTP {status}"));
        }
        parse_portal_json(&body)
    }

    fn login_acsetting(&self, req: &LoginRequest<'_>) -> Result<PortalResult, String> {
        let base = self.base_url();
        if base.is_empty() {
            return Err("门户地址未配置".to_string());
        }
        let account = self.prefixed_account(req.account_full);
        let ipm = ipv4_to_hex(req.ip);
        let mac_clean = if req.mac.is_empty() {
            "000000000000".to_string()
        } else {
            req.mac.to_string()
        };
        let mac_dash = format_mac_dash(&mac_clean, false);
        let ac_ip = if self.cfg.wlan_ac_ip.is_empty() {
            "null"
        } else {
            self.cfg.wlan_ac_ip.as_str()
        };
        let ac_name = if self.cfg.wlan_ac_name.is_empty() {
            "null"
        } else {
            self.cfg.wlan_ac_name.as_str()
        };
        let proto_str = format!("{}:", self.cfg.portal_scheme);
        let lm = self.cfg.login_method.to_string();
        let tt = self.cfg.terminal_type.to_string();

        if self.cfg.http_method.eq_ignore_ascii_case("get") {
            let mut pairs: Vec<(&str, &str)> = vec![
                ("c", "ACSetting"),
                ("a", "Login"),
                ("DDDDD", &account),
                ("upass", req.password),
                ("R1", "0"),
                ("R2", "0"),
                ("R3", "0"),
                ("R6", "0"),
                ("para", "00"),
                ("0MKKey", "123456"),
                ("buttonClicked", ""),
                ("redirect_url", ""),
                ("err_flag", ""),
                ("username", ""),
                ("password", ""),
                ("user", ""),
                ("cmd", "Login"),
                ("ip", req.ip),
                ("mac", &mac_clean),
                ("wlanacip", ac_ip),
                ("wlanacname", ac_name),
            ];
            if self.cfg.send_ipm && !ipm.is_empty() {
                pairs.push(("ipm", &ipm));
            }
            let url = format!("{base}/eportal/?{}", build_query(&pairs));
            let (status, location, body) = self.http_get(&url)?;
            return parse_legacy_response(status, location.as_deref(), &body);
        }

        let url_q = build_query(&[
            ("c", "ACSetting"),
            ("a", "Login"),
            ("protocol", &proto_str),
            ("hostname", &self.cfg.portal_host),
            ("iTermType", &tt),
            ("wlanuserip", req.ip),
            ("wlanacip", ac_ip),
            ("wlanacname", ac_name),
            ("mac", &mac_dash),
            ("enAdvert", "0"),
            ("queryACIP", "0"),
            ("loginMethod", &lm),
        ]);
        let url = format!("{base}/eportal/?{url_q}");
        let mut form: Vec<(&str, &str)> = vec![
            ("DDDDD", &account),
            ("upass", req.password),
            ("R1", "0"),
            ("R2", "0"),
            ("R3", "0"),
            ("R6", "0"),
            ("para", "00"),
            ("0MKKey", "123456"),
            ("buttonClicked", ""),
            ("redirect_url", ""),
            ("err_flag", ""),
            ("username", ""),
            ("password", ""),
            ("user", ""),
            ("cmd", ""),
            ("Login", ""),
            ("v6ip", ""),
        ];
        if self.cfg.send_ipm && !ipm.is_empty() {
            form.push(("ipm", &ipm));
        }
        let body_str = build_query(&form);
        let referer = format!("{}://{}/", self.cfg.portal_scheme, self.cfg.formatted_host());
        let (status, location, body) = self.http_post_form(&url, &body_str, Some(&referer))?;
        parse_legacy_response(status, location.as_deref(), &body)
    }

    fn login_drcom(&self, req: &LoginRequest<'_>) -> Result<PortalResult, String> {
        let base = self.base_url();
        if base.is_empty() {
            return Err("门户地址未配置".to_string());
        }
        let account = self.prefixed_account(req.account_full);
        let ipm = ipv4_to_hex(req.ip);
        let mut pairs: Vec<(&str, &str)> = vec![
            ("DDDDD", &account),
            ("upass", req.password),
            ("R1", "0"),
            ("R2", "0"),
            ("R3", "0"),
            ("R6", "0"),
            ("para", "00"),
            ("0MKKey", "123456"),
            ("wlanuserip", req.ip),
            ("wlanacip", &self.cfg.wlan_ac_ip),
            ("wlanacname", &self.cfg.wlan_ac_name),
        ];
        if self.cfg.send_ipm && !ipm.is_empty() {
            pairs.push(("ipm", &ipm));
        }

        if self.cfg.http_method.eq_ignore_ascii_case("post") {
            let url = format!("{base}/drcom/login");
            let form = build_query(&pairs);
            let referer = format!("{base}/");
            let (status, location, body) = self.http_post_form(&url, &form, Some(&referer))?;
            return parse_legacy_response(status, location.as_deref(), &body);
        }

        let mut get_pairs = vec![("callback", "dr1003")];
        get_pairs.extend(pairs);
        let url = format!("{base}/drcom/login?{}", build_query(&get_pairs));
        let (status, location, body) = self.http_get(&url)?;
        parse_legacy_response(status, location.as_deref(), &body)
    }

    fn http_get(&self, url: &str) -> Result<(u16, Option<String>, String), String> {
        let resp = match self.agent.get(url).call() {
            Ok(r) => r,
            Err(ureq::Error::Status(_, r)) => r,
            Err(e) => return Err(sanitize_secrets(&e.to_string())),
        };
        read_response(resp)
    }

    fn http_post_form(
        &self,
        url: &str,
        body: &str,
        referer: Option<&str>,
    ) -> Result<(u16, Option<String>, String), String> {
        let mut r = self
            .agent
            .post(url)
            .set("Content-Type", "application/x-www-form-urlencoded");
        if let Some(rf) = referer {
            r = r.set("Referer", rf);
        }
        let resp = match r.send_string(body) {
            Ok(r) => r,
            Err(ureq::Error::Status(_, r)) => r,
            Err(e) => return Err(sanitize_secrets(&e.to_string())),
        };
        read_response(resp)
    }

    fn fallback_drcom_logout(&self) -> Result<PortalResult, String> {
        let base = if self.cfg.protocol == PROTO_DRCOM {
            self.base_url()
        } else {
            self.status_base_url()
        };
        let url = format!("{base}/drcom/logout?callback=dr1004");
        let (status, loc, body) = self.http_get(&url)?;
        if status != 200 && !(300..400).contains(&status) {
            return Err(format!("注销接口返回 HTTP {status}"));
        }
        parse_legacy_response(status, loc.as_deref(), &body)
    }
}

fn read_response(resp: ureq::Response) -> Result<(u16, Option<String>, String), String> {
    let status = resp.status();
    let loc = resp.header("Location").map(|s| s.to_string());
    let charset = extract_charset(resp.header("Content-Type"));
    let bytes = read_limited_bytes(resp.into_reader(), MAX_BODY_BYTES)
        .map_err(|e| format!("读取响应失败: {e}"))?;
    let text = decode_with_charset(&bytes, charset.as_deref());
    Ok((status, loc, text))
}

impl Adapter for DrComAdapter {
    fn name(&self) -> &'static str {
        match self.cfg.protocol.as_str() {
            PROTO_EPORTAL_LEGACY => "ePortal (c=Portal)",
            PROTO_ACSETTING => "Dr.COM ACSetting",
            PROTO_DRCOM => "Dr.COM Classic",
            _ => "Dr.COM ePortal",
        }
    }

    fn login(&self, req: &LoginRequest<'_>) -> Result<PortalResult, String> {
        match self.cfg.protocol.as_str() {
            PROTO_EPORTAL_LEGACY => self.login_eportal(req, true),
            PROTO_ACSETTING => self.login_acsetting(req),
            PROTO_DRCOM => self.login_drcom(req),
            _ => self.login_eportal(req, false),
        }
    }

    fn logout(&self, ip: &str, mac: &str) -> Result<PortalResult, String> {
        let base = self.base_url();
        if base.is_empty() {
            return Ok(PortalResult {
                ok: false,
                msg: "门户地址未配置".to_string(),
                ret_code: String::new(),
            });
        }
        let v = (1_000_000_000u32 + (random_u32() % 1_147_483_647)).to_string();
        let lm = self.cfg.login_method.to_string();

        match self.cfg.protocol.as_str() {
            PROTO_DRCOM => self.fallback_drcom_logout(),
            PROTO_ACSETTING => {
                let url = format!("{base}/eportal/?c=ACSetting&a=Logout");
                if let Ok((st, loc, body)) = self.http_get(&url) {
                    if st == 200 || (300..400).contains(&st) {
                        if let Ok(r) = parse_legacy_response(st, loc.as_deref(), &body) {
                            return Ok(r);
                        }
                    }
                }
                self.fallback_drcom_logout()
            }
            _ => {
                let legacy = self.cfg.protocol == PROTO_EPORTAL_LEGACY;
                let mut pairs: Vec<(&str, &str)> = Vec::new();
                if legacy {
                    pairs.push(("c", "Portal"));
                    pairs.push(("a", "logout"));
                }
                pairs.extend_from_slice(&[
                    ("callback", "dr1003"),
                    ("login_method", &lm),
                    ("user_account", "drcom"),
                    ("user_password", "123"),
                    ("ac_logout", "0"),
                    ("register_mode", "1"),
                    ("wlan_user_ip", ip),
                    ("wlan_user_ipv6", ""),
                    ("wlan_vlan_id", "0"),
                    ("wlan_user_mac", mac),
                    ("wlan_ac_ip", &self.cfg.wlan_ac_ip),
                    ("wlan_ac_name", &self.cfg.wlan_ac_name),
                    ("jsVersion", &self.cfg.js_version),
                    ("v", &v),
                ]);
                let url = if legacy {
                    format!("{base}/eportal/?{}", build_query(&pairs))
                } else {
                    format!("{base}/eportal/portal/logout?{}", build_query(&pairs))
                };
                if let Ok((200, _, body)) = self.http_get(&url) {
                    if let Ok(res) = parse_portal_json(&body) {
                        return Ok(res);
                    }
                }
                self.fallback_drcom_logout()
            }
        }
    }

    fn load_config(&self) -> Result<PortalConfigInfo, String> {
        let base = self.base_url();
        if base.is_empty() {
            return Err("门户地址未配置".to_string());
        }
        let url = format!("{base}/eportal/portal/page/loadConfig?program_index=&wlan_vlan_id=0");
        let (status, _, body) = self.http_get(&url)?;
        if status != 200 {
            return Err(format!("loadConfig 返回 HTTP {status}"));
        }
        parse_load_config(&body)
    }

    fn session_status(&self) -> Option<PortalSessionInfo> {
        if self.cfg.portal_host.is_empty() {
            return None;
        }
        let base = self.status_base_url();
        let url = format!("{base}/drcom/chkstatus?callback=dr1002");
        let (200, _, body) = self.http_get(&url).ok()? else {
            return None;
        };
        let json_str = unwrap_jsonp(&body);
        let root: Value = serde_json::from_str(json_str).ok()?;
        if !root.is_object() {
            return None;
        }
        let rs = loose_string(&root, "result");
        let online = rs.trim() == "1" || rs.trim().eq_ignore_ascii_case("ok");
        Some(PortalSessionInfo {
            online,
            uid: loose_string(&root, "uid").trim().to_string(),
            used_flow_kb: loose_i64(&root, "flow"),
            used_time_minutes: loose_i64(&root, "time"),
            session_duration_sec: loose_i64(&root, "actt"),
            ipv4: loose_string(&root, "v4ip").trim().to_string(),
            ipv6: loose_string(&root, "v6ip").trim().to_string(),
            fetched_at_unix: now_unix_secs(),
        })
    }

    fn self_check(&self) -> Vec<String> {
        if self.cfg.protocol == PROTO_ACSETTING || self.cfg.protocol == PROTO_DRCOM {
            return Vec::new();
        }
        let info = match self.load_config() {
            Ok(i) => i,
            Err(e) => return vec![format!("loadConfig 不可达: {e}")],
        };
        let mut issues = Vec::new();
        if info.login_method != self.cfg.login_method {
            issues.push(format!(
                "门户 login_method={}（当前配置为 {}，可在设置中调整）",
                info.login_method, self.cfg.login_method
            ));
        }
        if info.en_md5 != 0 {
            issues.push(format!(
                "门户要求 en_md5={}（密码 MD5 加密，当前版本未启用）",
                info.en_md5
            ));
        }
        if info.account_prefix == 1
            && self.cfg.account_prefix.is_empty()
        {
            issues.push(
                "门户要求账号前缀（account_prefix=1），建议在设置中改为「自动」或显式填写 ,0, / ,1,"
                    .to_string(),
            );
        }
        issues
    }
}

pub fn parse_load_config(body: &str) -> Result<PortalConfigInfo, String> {
    let json_text = unwrap_jsonp(body);
    let root: Value = serde_json::from_str(json_text).map_err(|_| {
        let snippet: String = sanitize_secrets(body).chars().take(240).collect();
        format!("loadConfig 响应不是 JSONP/JSON（前 240 字符: {snippet}）")
    })?;
    let obj = root
        .get("data")
        .filter(|v| v.is_object())
        .unwrap_or(&root);
    if !obj.is_object() {
        return Err("loadConfig 响应根节点不是 JSON 对象".to_string());
    }
    Ok(PortalConfigInfo {
        login_method: loose_i32(obj, "login_method"),
        en_md5: loose_i32(obj, "en_md5"),
        account_prefix: loose_i32(obj, "account_prefix"),
    })
}

pub fn parse_portal_json(body: &str) -> Result<PortalResult, String> {
    let json_text = unwrap_jsonp(body);
    let root: Value = serde_json::from_str(json_text).map_err(|_| {
        let snippet: String = sanitize_secrets(body).chars().take(240).collect();
        format!("响应不是 JSONP/JSON（原文前 240 字符: {snippet}）")
    })?;
    if !root.is_object() {
        return Err("门户响应根节点不是 JSON 对象".to_string());
    }
    let result_str = loose_string(&root, "result");
    let ok = result_str.trim() == "1" || result_str.trim().eq_ignore_ascii_case("ok");
    let msg = loose_string(&root, "msg");
    let ret_code = loose_string(&root, "ret_code");
    Ok(PortalResult { ok, msg, ret_code })
}

/// Parses responses from legacy `ACSetting` and `/drcom/login` portals which may return
/// JSONP/JSON, 302 redirects to `3.htm` / `2.htm?ErrorMsg=...&RetCode=...`, or HTML pages.
pub fn parse_legacy_response(
    status: u16,
    location: Option<&str>,
    body: &str,
) -> Result<PortalResult, String> {
    if let Some(loc) = location.map(str::trim).filter(|s| !s.is_empty()) {
        let low = loc.to_ascii_lowercase();
        let parsed = Url::parse(loc)
            .ok()
            .or_else(|| Url::parse(&format!("http://portal.local/{}", loc.trim_start_matches('/'))).ok());
        let mut ret_code = String::new();
        let mut err_msg = String::new();
        if let Some(u) = parsed {
            for (k, v) in u.query_pairs() {
                if (k.eq_ignore_ascii_case("retcode")
                    || k.eq_ignore_ascii_case("ret_code")
                    || k.eq_ignore_ascii_case("msg"))
                    && ret_code.is_empty()
                    && v.chars().all(|c| c.is_ascii_digit())
                {
                    ret_code = v.to_string();
                }
                if k.eq_ignore_ascii_case("errormsg") {
                    err_msg = decode_maybe_base64_or_plain(&v);
                }
            }
        }
        let has_failure = !err_msg.is_empty()
            || (!ret_code.is_empty() && ret_code != "0")
            || low.contains("2.htm")
            || low.contains("error");
        if has_failure {
            let msg = if err_msg.is_empty() {
                if ret_code.is_empty() {
                    "门户返回失败跳转（2.htm）".to_string()
                } else {
                    format!("门户拒绝登录（RetCode={ret_code}）")
                }
            } else {
                err_msg
            };
            return Ok(PortalResult {
                ok: false,
                msg,
                ret_code,
            });
        }
        if low.contains("3.htm")
            || (low.contains("drcomac") && ret_code.is_empty())
            || low.contains("loginok")
            || low.contains("success")
        {
            return Ok(PortalResult {
                ok: true,
                msg: "登录成功（门户跳转确认）".to_string(),
                ret_code,
            });
        }
    }

    if let Ok(r) = parse_portal_json(body) {
        return Ok(r);
    }

    if status != 200 && !(300..400).contains(&status) {
        return Err(format!("门户返回 HTTP {status}"));
    }

    // Parse explicit Dr.COM Msg/msga error codes BEFORE checking HTML success heuristics,
    // so error pages with template placeholders (e.g. UID='') never false-positive as online.
    static MSG_RE: OnceLock<Regex> = OnceLock::new();
    let msg_re = MSG_RE.get_or_init(|| Regex::new(r"(?i)\bMsg\s*=\s*(\d+)").unwrap());
    static ERR_RE: OnceLock<Regex> = OnceLock::new();
    let err_re = ERR_RE.get_or_init(|| Regex::new(r#"(?i)msga\s*=\s*['"]([^'"]*)['"]"#).unwrap());
    static UID_RE: OnceLock<Regex> = OnceLock::new();
    let uid_re = UID_RE.get_or_init(|| Regex::new(r#"(?i)\bUID\s*=\s*['"]?([A-Za-z0-9_.@-]+)"#).unwrap());
    let ret_code = msg_re
        .captures(body)
        .and_then(|c| c.get(1))
        .map(|m| m.as_str().to_string())
        .unwrap_or_default();
    let msga = err_re
        .captures(body)
        .and_then(|c| c.get(1))
        .map(|m| m.as_str().trim().to_string())
        .unwrap_or_default();

    if !ret_code.is_empty() || !msga.is_empty() {
        let translated = match ret_code.as_str() {
            "01" | "1" => "账号或密码错误（或账号受限）",
            "02" | "2" => "该账号正在使用中",
            "03" | "3" => "此账号只能在指定地址使用",
            "04" | "4" => "本账号费用超支或时长流量保险",
            "05" | "5" => "本账号暂停使用",
            "14" => "注销成功",
            _ => "",
        };
        if ret_code == "14" {
            return Ok(PortalResult {
                ok: true,
                msg: "注销成功".to_string(),
                ret_code,
            });
        }
        let msg = if !msga.is_empty() {
            msga
        } else if !translated.is_empty() {
            translated.to_string()
        } else {
            format!("门户返回 Msg={ret_code}")
        };
        // Map Dr.COM HTML Msg=01/04/05 -> hard ret_code 1/4, Msg=02 -> 2.
        let norm_rc = match ret_code.as_str() {
            "01" | "1" | "05" | "5" => "1".to_string(),
            "04" | "4" => "4".to_string(),
            "02" | "2" => "2".to_string(),
            other => other.to_string(),
        };
        return Ok(PortalResult {
            ok: false,
            msg,
            ret_code: norm_rc,
        });
    }

    // HTML heuristics for Dr.COM classic / ACSetting pages.
    let low = body.to_lowercase();
    if body.contains("您已经成功登录")
        || body.contains("登录成功")
        || body.contains("注销页")
        || (low.contains("drcom web login") && uid_re.is_match(body))
    {
        return Ok(PortalResult {
            ok: true,
            msg: "登录成功（HTML 页确认）".to_string(),
            ret_code: String::new(),
        });
    }

    if body.contains("认证成功") || body.contains("注销成功") {
        return Ok(PortalResult {
            ok: true,
            msg: "操作成功".to_string(),
            ret_code: String::new(),
        });
    }

    Ok(PortalResult {
        ok: false,
        msg: "门户返回未知 HTML 响应，请导出诊断确认".to_string(),
        ret_code: String::new(),
    })
}

fn decode_maybe_base64_or_plain(s: &str) -> String {
    use base64::Engine;
    let t = s.trim();
    if t.len() >= 4
        && t.len().is_multiple_of(4)
        && t.bytes()
            .all(|b| b.is_ascii_alphanumeric() || b == b'+' || b == b'/' || b == b'=')
    {
        let looks_encoded = t.contains('=')
            || t.contains('+')
            || t.contains('/')
            || t.len() >= 8
            || (t.bytes().any(|b| b.is_ascii_uppercase())
                && t.bytes().any(|b| b.is_ascii_lowercase()));
        if looks_encoded {
            if let Ok(bytes) = base64::engine::general_purpose::STANDARD.decode(t) {
                let decoded = if let Ok(s) = std::str::from_utf8(&bytes) {
                    s.to_string()
                } else if t.contains('=') || t.contains('+') || t.contains('/') || t.len() >= 8 {
                    let (cow, _, had_err) = encoding_rs::GB18030.decode(&bytes);
                    if had_err {
                        return t.to_string();
                    }
                    cow.into_owned()
                } else {
                    return t.to_string();
                };
                if !decoded.trim().is_empty()
                    && !decoded.contains('\u{FFFD}')
                    && decoded.chars().all(|c| !c.is_control())
                {
                    return decoded.trim().to_string();
                }
            }
        }
    }
    t.to_string()
}
