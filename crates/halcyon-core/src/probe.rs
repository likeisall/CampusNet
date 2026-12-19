use std::sync::OnceLock;
use std::time::Duration;

use regex_lite::Regex;
use serde::{Deserialize, Serialize};
use url::Url;

use crate::util::{build_http_agent, decode_utf8_or_gbk, read_limited_bytes};

const HIJACK_MARKERS: &[&str] = &[
    "dr.com/",
    ".dr.com",
    "drcom",
    "eportal",
    "acsetting",
    "srun_portal",
    "interface.do",
    "注销页",
    "信息页",
    "认证登录",
];

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct ProbeResult {
    pub url: String,
    pub online: bool,
    pub reason: String,
    #[serde(default, skip_serializing_if = "String::is_empty")]
    pub redirect_url: String,
}

pub struct Prober {
    urls: Vec<String>,
    portal_host: String,
    agent: ureq::Agent,
}

impl Prober {
    pub fn default_agent() -> ureq::Agent {
        build_http_agent(Duration::from_secs(6), Duration::from_secs(4), false, None, false)
    }

    pub fn new(urls: Vec<String>, portal_host: String, agent: Option<ureq::Agent>) -> Self {
        Self {
            urls,
            portal_host: portal_host.trim().trim_matches(['[', ']']).to_string(),
            agent: agent.unwrap_or_else(Self::default_agent),
        }
    }

    pub fn check(&self) -> (bool, String) {
        let mut last = ProbeResult {
            url: String::new(),
            online: false,
            reason: "未配置探测地址".to_string(),
            redirect_url: String::new(),
        };
        for u in &self.urls {
            let r = self.check_one(u);
            if r.online {
                return (true, r.reason);
            }
            last = r;
        }
        (false, last.reason)
    }

    pub fn detail(&self) -> Vec<ProbeResult> {
        self.urls.iter().map(|u| self.check_one(u)).collect()
    }

    pub fn check_one(&self, raw_url: &str) -> ProbeResult {
        let resp = match self.agent.get(raw_url).call() {
            Ok(r) => r,
            Err(ureq::Error::Status(_, r)) => r,
            Err(e) => {
                return ProbeResult {
                    url: raw_url.to_string(),
                    online: false,
                    reason: format!("请求异常: {e}"),
                    redirect_url: String::new(),
                };
            }
        };

        let status = resp.status();
        if status == 204 {
            return ProbeResult {
                url: raw_url.to_string(),
                online: true,
                reason: "HTTP 204（标准在线应答）".to_string(),
                redirect_url: String::new(),
            };
        }

        if let Some(loc) = resp.header("Location").map(str::trim).filter(|s| !s.is_empty()) {
            let loc_owned = loc.to_string();
            if let Ok(orig) = Url::parse(raw_url) {
                if let Ok(resolved) = orig.join(&loc_owned) {
                    let rhost = resolved.host_str().unwrap_or("").trim_matches(['[', ']']);
                    let is_portal = !self.portal_host.is_empty()
                        && rhost.eq_ignore_ascii_case(&self.portal_host);
                    let resolved_port_ok = matches!(resolved.port(), None | Some(443));
                    let resolved_low = resolved.path().to_ascii_lowercase();
                    let looks_like_portal_path = resolved_low.contains("eportal")
                        || resolved_low.contains("acsetting")
                        || resolved_low.contains("srun_portal")
                        || resolved_low.contains("drcom");
                    if !is_portal
                        && resolved_port_ok
                        && !looks_like_portal_path
                        && matches!(status, 301 | 302 | 307 | 308)
                        && orig.host_str().is_some_and(|h| h.eq_ignore_ascii_case(rhost))
                        && orig.scheme().eq_ignore_ascii_case("http")
                        && resolved.scheme().eq_ignore_ascii_case("https")
                    {
                        return ProbeResult {
                            url: raw_url.to_string(),
                            online: true,
                            reason: format!("HTTP {status} 同主机 HTTPS 升级（在线）"),
                            redirect_url: String::new(),
                        };
                    }
                    let safe_loc = format!(
                        "{}://{}{}",
                        resolved.scheme(),
                        resolved.host_str().unwrap_or(""),
                        resolved.path()
                    );
                    return ProbeResult {
                        url: raw_url.to_string(),
                        online: false,
                        reason: if is_portal {
                            "被重定向到认证门户".to_string()
                        } else {
                            format!("HTTP {status} 重定向到 {safe_loc}")
                        },
                        redirect_url: resolved.to_string(),
                    };
                }
            }
            return ProbeResult {
                url: raw_url.to_string(),
                online: false,
                reason: format!("HTTP {status} 重定向"),
                redirect_url: loc_owned,
            };
        }

        if status == 200 {
            let bytes = read_limited_bytes(resp.into_reader(), 4096).unwrap_or_default();
            let text = decode_utf8_or_gbk(&bytes);
            if let Some(redir) = extract_html_redirect(&text) {
                return ProbeResult {
                    url: raw_url.to_string(),
                    online: false,
                    reason: "HTTP 200 但页面含门户跳转（HTTP 劫持）".to_string(),
                    redirect_url: redir,
                };
            }
            let low = text.to_lowercase();
            if HIJACK_MARKERS.iter().any(|m| low.contains(m)) {
                return ProbeResult {
                    url: raw_url.to_string(),
                    online: false,
                    reason: "HTTP 200 但内容实为门户页（HTTP 劫持）".to_string(),
                    redirect_url: String::new(),
                };
            }
            if raw_url.to_ascii_lowercase().contains("connecttest.txt") {
                let ok = text.trim() == "Microsoft Connect Test";
                return ProbeResult {
                    url: raw_url.to_string(),
                    online: ok,
                    reason: if ok {
                        "HTTP 200（Microsoft Connect Test）".to_string()
                    } else {
                        "HTTP 200 但 connecttest 内容不匹配".to_string()
                    },
                    redirect_url: String::new(),
                };
            }
            return ProbeResult {
                url: raw_url.to_string(),
                online: true,
                reason: "HTTP 200（正常响应）".to_string(),
                redirect_url: String::new(),
            };
        }

        ProbeResult {
            url: raw_url.to_string(),
            online: false,
            reason: format!("HTTP {status}"),
            redirect_url: String::new(),
        }
    }
}

pub fn extract_html_redirect(html: &str) -> Option<String> {
    static META_RE: OnceLock<Regex> = OnceLock::new();
    static JS_RE: OnceLock<Regex> = OnceLock::new();
    let meta = META_RE.get_or_init(|| {
        Regex::new(r#"(?i)<meta[^>]+http-equiv\s*=\s*["']?refresh["']?[^>]+content\s*=\s*["'][^"']*url\s*=\s*([^"'\s>]+)"#).unwrap()
    });
    if let Some(c) = meta.captures(html) {
        if let Some(m) = c.get(1) {
            return Some(m.as_str().trim().to_string());
        }
    }
    let js = JS_RE.get_or_init(|| {
        Regex::new(r#"(?i)(?:location(?:\.href)?|window\.location|top\.location|self\.location)\s*(?:=|\.replace\s*\()\s*["']([^"']+)["']"#).unwrap()
    });
    if let Some(c) = js.captures(html) {
        if let Some(m) = c.get(1) {
            return Some(m.as_str().trim().to_string());
        }
    }
    None
}
