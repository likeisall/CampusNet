use std::sync::{Mutex, OnceLock};
use std::time::Duration;

use base64::Engine;
use regex_lite::Regex;
use serde::{Deserialize, Serialize};
use serde_json::Value;
use url::Url;

use crate::config::normalize_self_service_url;
use crate::util::{
    build_http_agent, build_query, decode_with_charset, extract_charset, format_mac_dash,
    loose_bool, loose_f64, loose_i32, loose_i64, loose_string, now_unix_secs, random_u32,
    read_limited_bytes,
};

const MAX_BYTES: usize = 4 * 1024 * 1024;

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct SelfServiceDevice {
    pub session_id: String,
    pub login_time: String,
    pub ip: String,
    pub mac: String,
    pub use_time_seconds: i64,
    pub down_flow_kb: i64,
    pub up_flow_kb: i64,
    pub host_name: String,
    pub terminal_type: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct SelfServiceAccountInfo {
    pub user_name: String,
    pub real_name: String,
    pub left_money: f64,
    pub status_text: String,
    pub is_stopped: bool,
    pub stop_reason: String,
    pub package_name: String,
    pub max_devices: i32,
    pub left_flow_kb: i64,
    pub use_flow_kb: i64,
    pub online_devices: Vec<SelfServiceDevice>,
    pub fetched_at_unix: i64,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct SelfServiceFetchResult {
    pub ok: bool,
    pub needs_captcha: bool,
    #[serde(default, skip_serializing_if = "String::is_empty")]
    pub captcha_data_url: String,
    pub error_message: String,
    pub info: Option<SelfServiceAccountInfo>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct SelfServiceKickResult {
    pub ok: bool,
    pub message: String,
}

struct Session {
    base_url: String,
    agent: ureq::Agent,
    logged_in_uid: Option<String>,
    pending_uid: Option<String>,
    pending_checkcode: Option<String>,
    pending_action: Option<String>,
}

impl Session {
    fn new(base_url: String) -> Self {
        Self {
            base_url,
            agent: build_http_agent(Duration::from_secs(15), Duration::from_secs(5), false, None, true),
            logged_in_uid: None,
            pending_uid: None,
            pending_checkcode: None,
            pending_action: None,
        }
    }

    fn reset(&mut self) {
        self.logged_in_uid = None;
        self.reset_pending();
        self.agent = build_http_agent(Duration::from_secs(15), Duration::from_secs(5), false, None, true);
    }

    fn reset_pending(&mut self) {
        self.pending_uid = None;
        self.pending_checkcode = None;
        self.pending_action = None;
    }
}

pub struct SelfServiceClient {
    inner: Mutex<Session>,
}

impl SelfServiceClient {
    pub fn new(base_url: &str) -> Self {
        Self {
            inner: Mutex::new(Session::new(normalize_self_service_url(base_url))),
        }
    }

    pub fn update_base_url(&self, base_url: &str) {
        let norm = normalize_self_service_url(base_url);
        let mut s = self.inner.lock().unwrap();
        if !s.base_url.eq_ignore_ascii_case(&norm) {
            s.base_url = norm;
            s.reset();
        }
    }

    pub fn fetch_account_info(
        &self,
        uid: &str,
        password: &str,
        captcha_code: Option<&str>,
    ) -> SelfServiceFetchResult {
        let clean_uid = clean_uid(uid);
        if clean_uid.is_empty() {
            return err_res("账号不能为空");
        }
        let mut s = self.inner.lock().unwrap();
        let base_url = s.base_url.clone();
        if base_url.is_empty() {
            return err_res("尚未配置自助服务地址，请先在设置中填写或点击「自动探测门户」");
        }
        let cap = captcha_code.unwrap_or("").trim();
        for attempt in 0..2 {
            match fetch_core(&mut s, &base_url, &clean_uid, password, cap) {
                Ok(r) => return r,
                Err(CoreErr::Mismatch(actual)) if attempt == 0 && cap.is_empty() => {
                    let _ = actual;
                    s.reset();
                }
                Err(CoreErr::Mismatch(actual)) => {
                    s.reset();
                    return err_res(&format!(
                        "自助服务返回账号（{actual}）与目标账号（{clean_uid}）不一致，请稍后重试"
                    ));
                }
                Err(CoreErr::SessionExpired) if attempt == 0 && cap.is_empty() => {
                    s.reset();
                }
                Err(CoreErr::SessionExpired) => {
                    s.reset();
                    return err_res("自助服务会话已过期，请刷新重试");
                }
                Err(CoreErr::Msg(m)) => return err_res(&m),
            }
        }
        err_res("获取账户信息失败，请重试")
    }

    pub fn refresh_captcha(&self, uid: &str) -> SelfServiceFetchResult {
        let clean_uid = clean_uid(uid);
        if clean_uid.is_empty() {
            return err_res("账号不能为空");
        }
        let mut s = self.inner.lock().unwrap();
        let base_url = s.base_url.clone();
        if base_url.is_empty() {
            return err_res("尚未配置自助服务地址，请先在设置中填写或点击「自动探测门户」");
        }
        s.reset();
        let (status, html) = match fetch_login_page(&mut s, &base_url) {
            Ok(v) => v,
            Err(e) => return err_res(&format!("刷新验证码失败：{e}")),
        };
        if !(200..300).contains(&status) {
            return err_res(&format!("刷新验证码失败（HTTP {status}）"));
        }
        let checkcode = extract_checkcode(&html);
        let action = extract_form_action(&html);
        let cap_url = fetch_random_code(&s.agent, &base_url);
        s.pending_uid = Some(clean_uid);
        s.pending_checkcode = Some(checkcode);
        s.pending_action = Some(action);
        SelfServiceFetchResult {
            ok: false,
            needs_captcha: true,
            captcha_data_url: cap_url,
            error_message: "请输入新验证码".to_string(),
            info: None,
        }
    }

    pub fn kick_device(&self, session_id: &str, expected_uid: Option<&str>) -> SelfServiceKickResult {
        let sid = session_id.trim();
        if sid.is_empty() {
            return SelfServiceKickResult {
                ok: false,
                message: "会话 ID 不能为空".to_string(),
            };
        }
        let mut s = self.inner.lock().unwrap();
        let base_url = s.base_url.clone();
        if base_url.is_empty() {
            return SelfServiceKickResult {
                ok: false,
                message: "尚未配置自助服务地址".to_string(),
            };
        }
        let Some(ref logged) = s.logged_in_uid else {
            return SelfServiceKickResult {
                ok: false,
                message: "自助服务尚未登录，请先刷新账户信息".to_string(),
            };
        };
        if let Some(exp) = expected_uid.map(clean_uid).filter(|v| !v.is_empty()) {
            if !logged.eq_ignore_ascii_case(&exp) {
                return SelfServiceKickResult {
                    ok: false,
                    message: "自助服务会话已切换至其他账号，请先刷新后再执行下线".to_string(),
                };
            }
        }

        let url = format!(
            "{base_url}/dashboard/tooffline?sessionid={}",
            url::form_urlencoded::byte_serialize(sid.as_bytes()).collect::<String>()
        );
        let (status, _, body) = match http_get(&s.agent, &url) {
            Ok(v) => v,
            Err(e) => {
                return SelfServiceKickResult {
                    ok: false,
                    message: format!("强制下线请求失败：{e}"),
                }
            }
        };
        if is_redirect(status) || contains_login_verify_form(&body) {
            s.logged_in_uid = None;
            return SelfServiceKickResult {
                ok: false,
                message: "自助服务会话已过期，请先刷新账户信息".to_string(),
            };
        }
        if status != 200 {
            return SelfServiceKickResult {
                ok: false,
                message: format!("强制下线请求失败（HTTP {status}）"),
            };
        }
        let Ok(root) = serde_json::from_str::<Value>(&body) else {
            return SelfServiceKickResult {
                ok: false,
                message: "强制下线响应格式异常".to_string(),
            };
        };
        let ok = loose_bool(&root, "success");
        let mut msg = loose_string(&root, "msg");
        if msg.is_empty() {
            msg = loose_string(&root, "message");
        }
        SelfServiceKickResult {
            ok,
            message: if msg.is_empty() {
                if ok { "已强制下线该设备" } else { "强制下线失败" }.to_string()
            } else {
                msg
            },
        }
    }
}

enum CoreErr {
    Mismatch(String),
    SessionExpired,
    Msg(String),
}

fn fetch_core(
    s: &mut Session,
    base_url: &str,
    clean_uid: &str,
    password: &str,
    captcha_code: &str,
) -> Result<SelfServiceFetchResult, CoreErr> {
    if s.logged_in_uid
        .as_deref()
        .is_some_and(|u| !u.eq_ignore_ascii_case(clean_uid))
    {
        s.reset();
    }

    if s.logged_in_uid
        .as_deref()
        .is_some_and(|u| u.eq_ignore_ascii_case(clean_uid))
        && captcha_code.is_empty()
    {
        if let Some(html) = try_fetch_dashboard(&s.agent, base_url)? {
            let info = parse_dashboard_and_devices(s, base_url, clean_uid, &html)?;
            return Ok(ok_res(info));
        }
        s.reset();
    }

    if password.is_empty() {
        return Err(CoreErr::Msg("密码不能为空".to_string()));
    }

    let reuse_pending = s
        .pending_uid
        .as_deref()
        .is_some_and(|u| u.eq_ignore_ascii_case(clean_uid))
        && !captcha_code.is_empty()
        && s.pending_checkcode.is_some();

    let (checkcode, verify_action, submit_code) = if reuse_pending {
        (
            s.pending_checkcode.clone().unwrap_or_default(),
            s.pending_action
                .clone()
                .filter(|a| !a.trim().is_empty())
                .unwrap_or_else(|| "/login/verify".to_string()),
            captcha_code.to_string(),
        )
    } else {
        s.reset();
        let (status, html) = fetch_login_page(s, base_url).map_err(CoreErr::Msg)?;
        if !(200..300).contains(&status) {
            return Err(CoreErr::Msg(format!("无法访问自助服务登录页（HTTP {status}）")));
        }
        let cc = extract_checkcode(&html);
        let act = extract_form_action(&html);
        let needs_cap = is_captcha_visible(&html);
        let cap_url = fetch_random_code(&s.agent, base_url);
        if needs_cap {
            s.pending_uid = Some(clean_uid.to_string());
            s.pending_checkcode = Some(cc);
            s.pending_action = Some(act);
            return Ok(SelfServiceFetchResult {
                ok: false,
                needs_captcha: true,
                captcha_data_url: cap_url,
                error_message: if captcha_code.is_empty() {
                    "需要输入验证码".to_string()
                } else {
                    "验证码已更新，请重新输入".to_string()
                },
                info: None,
            });
        }
        (cc, act, String::new())
    };

    let verify_url = resolve_url(base_url, &verify_action).map_err(CoreErr::Msg)?;
    let form = build_query(&[
        ("foo", ""),
        ("bar", ""),
        ("checkcode", &checkcode),
        ("account", clean_uid),
        ("password", password),
        ("code", &submit_code),
    ]);
    s.reset_pending();

    let referer = format!("{base_url}/login/");
    let (status, loc, body) = http_post_form(&s.agent, &verify_url, &form, &referer).map_err(CoreErr::Msg)?;

    let (mut dashboard_html, mut fail_html) = (None, None);
    if is_redirect(status) {
        let l = loc.as_deref().unwrap_or("");
        let target = if l.trim().is_empty() {
            format!("{base_url}/login/")
        } else {
            resolve_url(base_url, l).map_err(CoreErr::Msg)?
        };
        let page = get_with_single_redirect(&s.agent, base_url, &target).map_err(CoreErr::Msg)?;
        if looks_like_dashboard(&page) {
            dashboard_html = Some(page);
        } else {
            fail_html = Some(page);
        }
    } else if status == 200 {
        if looks_like_dashboard(&body) {
            dashboard_html = Some(body);
        } else {
            fail_html = Some(body);
        }
    } else {
        return Err(CoreErr::Msg(format!("自助服务登录请求失败（HTTP {status}）")));
    }

    if let Some(html) = dashboard_html.filter(|h| looks_like_dashboard(h)) {
        let info = parse_dashboard_and_devices(s, base_url, clean_uid, &html)?;
        s.logged_in_uid = Some(clean_uid.to_string());
        return Ok(ok_res(info));
    }

    let fh = fail_html.unwrap_or_default();
    let err_msg = extract_login_error(&fh);
    if is_captcha_visible(&fh) {
        let fresh_cc = extract_checkcode(&fh);
        let fresh_act = extract_form_action(&fh);
        let cap_url = fetch_random_code(&s.agent, base_url);
        s.pending_uid = Some(clean_uid.to_string());
        s.pending_checkcode = Some(if fresh_cc.is_empty() { checkcode } else { fresh_cc });
        s.pending_action = Some(fresh_act);
        return Ok(SelfServiceFetchResult {
            ok: false,
            needs_captcha: true,
            captcha_data_url: cap_url,
            error_message: if err_msg.is_empty() {
                "需要输入验证码".to_string()
            } else {
                err_msg
            },
            info: None,
        });
    }

    Err(CoreErr::Msg(if err_msg.is_empty() {
        "自助服务登录失败，请检查账号或密码".to_string()
    } else {
        err_msg
    }))
}

fn fetch_login_page(s: &mut Session, base_url: &str) -> Result<(u16, String), String> {
    let url = format!("{base_url}/login/");
    let (st, _, html) = http_get(&s.agent, &url)?;
    if is_redirect(st) {
        s.reset();
        let (st2, _, html2) = http_get(&s.agent, &url)?;
        return Ok((st2, html2));
    }
    Ok((st, html))
}

fn try_fetch_dashboard(agent: &ureq::Agent, base_url: &str) -> Result<Option<String>, CoreErr> {
    let url = format!("{base_url}/dashboard");
    let (st, loc, body) = http_get(agent, &url).map_err(CoreErr::Msg)?;
    if is_redirect(st) {
        let l = loc.as_deref().unwrap_or("");
        if l.to_ascii_lowercase().contains("/login") || l.trim().is_empty() {
            return Ok(None);
        }
        let target = resolve_url(base_url, l).map_err(CoreErr::Msg)?;
        let html = get_with_single_redirect(agent, base_url, &target).map_err(CoreErr::Msg)?;
        return Ok(if looks_like_dashboard(&html) { Some(html) } else { None });
    }
    if st != 200 || contains_login_verify_form(&body) {
        return Ok(None);
    }
    Ok(if looks_like_dashboard(&body) { Some(body) } else { None })
}

fn get_with_single_redirect(agent: &ureq::Agent, base_url: &str, url: &str) -> Result<String, String> {
    let (st, loc, body) = http_get(agent, url)?;
    if is_redirect(st) {
        if let Some(l) = loc.as_deref().filter(|v| !v.trim().is_empty()) {
            let next = resolve_url(base_url, l)?;
            let (_, _, body2) = http_get(agent, &next)?;
            return Ok(body2);
        }
    }
    Ok(body)
}

fn fetch_random_code(agent: &ureq::Agent, base_url: &str) -> String {
    let t = format!("0.{:010}", random_u32());
    let url = format!("{base_url}/login/randomCode?t={t}");
    let Ok(resp) = agent.get(&url).call() else {
        return String::new();
    };
    if resp.status() < 200 || resp.status() >= 300 {
        return String::new();
    }
    let mime = resp
        .header("Content-Type")
        .unwrap_or("image/png")
        .split(';')
        .next()
        .unwrap_or("image/png")
        .trim()
        .to_string();
    let Ok(bytes) = read_limited_bytes(resp.into_reader(), 512 * 1024) else {
        return String::new();
    };
    if bytes.is_empty() {
        return String::new();
    }
    let b64 = base64::engine::general_purpose::STANDARD.encode(bytes);
    format!("data:{mime};base64,{b64}")
}

fn parse_dashboard_and_devices(
    s: &mut Session,
    base_url: &str,
    clean_uid_val: &str,
    html: &str,
) -> Result<SelfServiceAccountInfo, CoreErr> {
    let user_json = extract_window_user_json(html)
        .ok_or_else(|| CoreErr::Msg("未能从自助服务页面解析到用户信息（window.user）".into()))?;
    let root: Value = serde_json::from_str(&user_json)
        .map_err(|_| CoreErr::Msg("自助服务用户信息 JSON 格式异常".into()))?;
    if !root.is_object() {
        return Err(CoreErr::Msg("自助服务用户信息格式异常".into()));
    }
    let raw_user = loose_string(&root, "userName").trim().to_string();
    if !raw_user.is_empty() && !clean_uid(&raw_user).eq_ignore_ascii_case(clean_uid_val) {
        return Err(CoreErr::Mismatch(raw_user));
    }
    let user_name = if raw_user.is_empty() {
        clean_uid_val.to_string()
    } else {
        raw_user
    };
    let real_name = loose_string(&root, "userRealName").trim().to_string();
    let left_money = loose_f64(&root, "leftMoney");
    let use_flag = if root.get("useFlag").is_some() {
        loose_i32(&root, "useFlag")
    } else {
        1
    };
    let stop_reason = loose_string(&root, "stopReason").trim().to_string();
    let left_flow_kb = (loose_f64(&root, "leftFlow") * 1024.0).round() as i64;
    let use_flow_kb = (loose_f64(&root, "useFlow") * 1024.0).round() as i64;
    let package_name = extract_package_name(&root);
    let max_devices = root
        .get("userGroup")
        .filter(|v| v.is_object())
        .map(|ug| loose_i32(ug, "ipMaxCount"))
        .unwrap_or(0);

    static STATUS_RE: OnceLock<Regex> = OnceLock::new();
    let mut status_text = STATUS_RE
        .get_or_init(|| {
            Regex::new(r#"(?i)<span\s+class\s*=\s*["'][^"']*\blabel\s+label-[^"']+["'][^>]*>([^<]+)</span>"#).unwrap()
        })
        .captures(html)
        .and_then(|c| c.get(1))
        .map(|m| m.as_str().trim().to_string())
        .unwrap_or_default();
    if status_text.is_empty() {
        status_text = if use_flag == 0 && !stop_reason.is_empty() {
            "停机".to_string()
        } else {
            "正常".to_string()
        };
    }
    let is_stopped = status_text.contains('停') || (!stop_reason.is_empty() && use_flag == 0);
    let devices = fetch_online_devices(s, base_url)?;

    Ok(SelfServiceAccountInfo {
        user_name,
        real_name,
        left_money,
        status_text,
        is_stopped,
        stop_reason,
        package_name,
        max_devices,
        left_flow_kb,
        use_flow_kb,
        online_devices: devices,
        fetched_at_unix: now_unix_secs(),
    })
}

fn fetch_online_devices(s: &mut Session, base_url: &str) -> Result<Vec<SelfServiceDevice>, CoreErr> {
    let url = format!("{base_url}/dashboard/getOnlineList");
    let (st, _, body) = http_get(&s.agent, &url).map_err(CoreErr::Msg)?;
    if is_redirect(st) || contains_login_verify_form(&body) {
        s.logged_in_uid = None;
        return Err(CoreErr::SessionExpired);
    }
    if st != 200 || body.trim().is_empty() {
        return Ok(Vec::new());
    }
    let Ok(Value::Array(arr)) = serde_json::from_str::<Value>(&body) else {
        return Ok(Vec::new());
    };
    let mut out = Vec::with_capacity(arr.len());
    for item in arr {
        if !item.is_object() {
            continue;
        }
        let mac_raw = loose_string(&item, "mac");
        let mac = if mac_raw.trim().is_empty() {
            String::new()
        } else {
            format_mac_dash(&mac_raw, true)
        };
        out.push(SelfServiceDevice {
            session_id: loose_string(&item, "sessionId").trim().to_string(),
            login_time: loose_string(&item, "loginTime").trim().to_string(),
            ip: loose_string(&item, "ip").trim().to_string(),
            mac,
            use_time_seconds: loose_i64(&item, "useTime"),
            down_flow_kb: loose_i64(&item, "downFlow"),
            up_flow_kb: loose_i64(&item, "upFlow"),
            host_name: loose_string(&item, "hostName").trim().to_string(),
            terminal_type: loose_string(&item, "terminalType")
                .trim()
                .trim_start_matches('#')
                .trim()
                .to_string(),
        });
    }
    Ok(out)
}

fn http_get(agent: &ureq::Agent, url: &str) -> Result<(u16, Option<String>, String), String> {
    let resp = match agent.get(url).call() {
        Ok(r) => r,
        Err(ureq::Error::Status(_, r)) => r,
        Err(e) => return Err(e.to_string()),
    };
    let st = resp.status();
    let loc = resp.header("Location").map(String::from);
    let cs = extract_charset(resp.header("Content-Type"));
    let bytes = read_limited_bytes(resp.into_reader(), MAX_BYTES).map_err(|e| e.to_string())?;
    Ok((st, loc, decode_with_charset(&bytes, cs.as_deref())))
}

fn http_post_form(
    agent: &ureq::Agent,
    url: &str,
    form: &str,
    referer: &str,
) -> Result<(u16, Option<String>, String), String> {
    let resp = match agent
        .post(url)
        .set("Content-Type", "application/x-www-form-urlencoded")
        .set("Referer", referer)
        .send_string(form)
    {
        Ok(r) => r,
        Err(ureq::Error::Status(_, r)) => r,
        Err(e) => return Err(e.to_string()),
    };
    let st = resp.status();
    let loc = resp.header("Location").map(String::from);
    let cs = extract_charset(resp.header("Content-Type"));
    let bytes = read_limited_bytes(resp.into_reader(), MAX_BYTES).map_err(|e| e.to_string())?;
    Ok((st, loc, decode_with_charset(&bytes, cs.as_deref())))
}

pub fn clean_uid(uid: &str) -> String {
    let s = uid.trim();
    match s.find('@') {
        Some(i) if i > 0 => s[..i].trim().to_string(),
        _ => s.to_string(),
    }
}

pub fn is_captcha_visible(html: &str) -> bool {
    static TAG_RE: OnceLock<Regex> = OnceLock::new();
    static CLASS_RE: OnceLock<Regex> = OnceLock::new();
    static STYLE_RE: OnceLock<Regex> = OnceLock::new();
    static NONE_RE: OnceLock<Regex> = OnceLock::new();
    let Some(m) = TAG_RE
        .get_or_init(|| Regex::new(r#"(?i)<[^>]*\bid\s*=\s*["']randomDiv["'][^>]*>"#).unwrap())
        .find(html)
    else {
        return false;
    };
    let tag = m.as_str();
    if let Some(c) = CLASS_RE
        .get_or_init(|| Regex::new(r#"(?i)\bclass\s*=\s*["']([^"']*)["']"#).unwrap())
        .captures(tag)
    {
        for cls in c[1].split_whitespace() {
            if cls.eq_ignore_ascii_case("hide")
                || cls.eq_ignore_ascii_case("hidden")
                || cls.eq_ignore_ascii_case("d-none")
            {
                return false;
            }
        }
    }
    if let Some(c) = STYLE_RE
        .get_or_init(|| Regex::new(r#"(?i)\bstyle\s*=\s*["']([^"']*)["']"#).unwrap())
        .captures(tag)
    {
        if NONE_RE
            .get_or_init(|| Regex::new(r"(?i)display\s*:\s*none").unwrap())
            .is_match(&c[1])
        {
            return false;
        }
    }
    true
}

pub fn extract_checkcode(html: &str) -> String {
    static R1: OnceLock<Regex> = OnceLock::new();
    static R2: OnceLock<Regex> = OnceLock::new();
    if let Some(c) = R1
        .get_or_init(|| Regex::new(r#"(?i)name\s*=\s*["']checkcode["'][^>]*value\s*=\s*["']([^"']+)["']"#).unwrap())
        .captures(html)
    {
        return c[1].trim().to_string();
    }
    if let Some(c) = R2
        .get_or_init(|| Regex::new(r#"(?i)value\s*=\s*["']([^"']+)["'][^>]*name\s*=\s*["']checkcode["']"#).unwrap())
        .captures(html)
    {
        return c[1].trim().to_string();
    }
    String::new()
}

pub fn extract_form_action(html: &str) -> String {
    static RE: OnceLock<Regex> = OnceLock::new();
    RE.get_or_init(|| Regex::new(r#"(?i)<form[^>]*action\s*=\s*["']([^"']+)["']"#).unwrap())
        .captures(html)
        .and_then(|c| c.get(1))
        .map(|m| m.as_str().trim().to_string())
        .filter(|s| !s.is_empty())
        .unwrap_or_else(|| "/login/verify".to_string())
}

pub fn extract_login_error(html: &str) -> String {
    static RE: OnceLock<Regex> = OnceLock::new();
    let re = RE.get_or_init(|| {
        Regex::new(r#"\}\)\s*\(\s*(?:"([^"{}]{1,200})"|'([^'{}]{1,200})')\s*\)\s*;"#).unwrap()
    });
    let matches: Vec<_> = re.captures_iter(html).collect();
    for cap in matches.into_iter().rev() {
        let cand = cap
            .get(1)
            .or_else(|| cap.get(2))
            .map(|m| m.as_str().trim())
            .unwrap_or("");
        if cand.is_empty()
            || cand.eq_ignore_ascii_case("window")
            || cand.eq_ignore_ascii_case("document")
            || cand.eq_ignore_ascii_case("jQuery")
            || cand.eq_ignore_ascii_case("undefined")
        {
            continue;
        }
        return cand.to_string();
    }
    String::new()
}

pub fn extract_window_user_json(html: &str) -> Option<String> {
    static R1: OnceLock<Regex> = OnceLock::new();
    if let Some(m) = R1
        .get_or_init(|| {
            Regex::new(r"(?s)window\.user\s*=\s*user\s*\|\|\s*\{\}\s*;\s*\}\)\s*\(\s*").unwrap()
        })
        .find(html)
    {
        if let Some(obj) = extract_balanced_json(html, m.end()) {
            return Some(obj);
        }
    }
    if let Some(idx) = html.find("\"accessGrant\"") {
        // Walk backwards tracking brace depth to locate the enclosing top-level object start.
        let bytes = html.as_bytes();
        let mut depth = 0i32;
        let mut i = idx;
        while i > 0 {
            i -= 1;
            match bytes[i] {
                b'}' => depth += 1,
                b'{' => {
                    if depth == 0 {
                        if let Some(obj) = extract_balanced_json(html, i) {
                            if obj.contains("\"accessGrant\"") {
                                return Some(obj);
                            }
                        }
                    } else {
                        depth -= 1;
                    }
                }
                _ => {}
            }
        }
    }
    None
}

fn extract_balanced_json(text: &str, mut start: usize) -> Option<String> {
    let bytes = text.as_bytes();
    while start < bytes.len() && bytes[start].is_ascii_whitespace() {
        start += 1;
    }
    if start >= bytes.len() || bytes[start] != b'{' {
        return None;
    }
    let mut depth = 0usize;
    let mut in_str = false;
    let mut escaped = false;
    for (off, ch) in text[start..].char_indices() {
        if in_str {
            if escaped {
                escaped = false;
            } else if ch == '\\' {
                escaped = true;
            } else if ch == '"' {
                in_str = false;
            }
            continue;
        }
        match ch {
            '"' => in_str = true,
            '{' => depth += 1,
            '}' => {
                depth = depth.saturating_sub(1);
                if depth == 0 {
                    return Some(text[start..start + off + 1].to_string());
                }
            }
            _ => {}
        }
    }
    None
}

fn extract_package_name(root: &Value) -> String {
    if let Some(sd) = root.get("serviceDefault").filter(|v| v.is_object()) {
        let name = loose_string(sd, "defaultName").trim().to_string();
        if !name.is_empty() {
            return name;
        }
    }
    if let Some(ug) = root.get("userGroup").filter(|v| v.is_object()) {
        let name = loose_string(ug, "userGroupName");
        let cleaned = match name.to_ascii_lowercase().find("|dn=") {
            Some(i) => &name[..i],
            None => name.as_str(),
        }
        .trim()
        .trim_end_matches('|')
        .trim();
        if !cleaned.is_empty() {
            return cleaned.to_string();
        }
    }
    String::new()
}

fn looks_like_dashboard(html: &str) -> bool {
    html.contains("window.user") || html.contains("\"accessGrant\"")
}

fn is_redirect(status: u16) -> bool {
    matches!(status, 301 | 302 | 303 | 307 | 308)
}

fn contains_login_verify_form(body: &str) -> bool {
    let low = body.to_ascii_lowercase();
    low.contains("/login/verify\"") || low.contains("/login/verify'")
}

pub fn resolve_url(base_url: &str, target: &str) -> Result<String, String> {
    let base_slash = format!("{}/", base_url.trim_end_matches('/'));
    let base = Url::parse(&base_slash).map_err(|_| "自助服务基础地址无效".to_string())?;
    let t = target.trim();
    if t.is_empty() {
        return Ok(format!(
            "{}://{}{}",
            base.scheme(),
            base.host_str().unwrap_or(""),
            base.path()
        ));
    }
    let resolved = if t.starts_with('/') && !t.starts_with("//") {
        let base_path = base.path().trim_end_matches('/');
        if !base_path.is_empty()
            && (t.eq_ignore_ascii_case(base_path)
                || t.to_ascii_lowercase().starts_with(&format!("{}/", base_path.to_ascii_lowercase()))
                || t.to_ascii_lowercase().starts_with(&format!("{}?", base_path.to_ascii_lowercase())))
        {
            base.join(t)
        } else {
            Url::parse(&format!("{}{}", base_url.trim_end_matches('/'), t))
        }
    } else {
        base.join(t)
    }
    .map_err(|_| "自助服务跳转目标跨源或协议降级，已拒绝".to_string())?;

    let valid_scheme = resolved.scheme() == "http" || resolved.scheme() == "https";
    let same_host = base
        .host_str()
        .zip(resolved.host_str())
        .is_some_and(|(a, b)| a.eq_ignore_ascii_case(b));
    let same_port = base.port_or_known_default() == resolved.port_or_known_default();
    let downgraded = base.scheme() == "https" && resolved.scheme() == "http";
    if !valid_scheme || !same_host || !same_port || downgraded {
        return Err("自助服务跳转目标跨源或协议降级，已拒绝".to_string());
    }
    Ok(resolved.to_string())
}

fn ok_res(info: SelfServiceAccountInfo) -> SelfServiceFetchResult {
    SelfServiceFetchResult {
        ok: true,
        needs_captcha: false,
        captcha_data_url: String::new(),
        error_message: String::new(),
        info: Some(info),
    }
}

fn err_res(msg: &str) -> SelfServiceFetchResult {
    SelfServiceFetchResult {
        ok: false,
        needs_captcha: false,
        captcha_data_url: String::new(),
        error_message: msg.to_string(),
        info: None,
    }
}
