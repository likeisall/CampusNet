#![allow(clippy::field_reassign_with_default)]

use std::collections::BTreeMap;
use std::fs;
use std::io::{BufRead, BufReader, Read, Write};
use std::net::{TcpListener, TcpStream};
use std::path::PathBuf;
use std::sync::atomic::{AtomicBool, AtomicUsize, Ordering};
use std::sync::{Arc, Mutex};
use std::thread;
use std::time::{Duration, Instant};

use halcyon_core::accounts::{Account, AccountInput, AccountStore, PasswordProtector, PlaintextProtector};
use halcyon_core::config::{
    normalize_self_service_url, sanitize_host, Config, ConfigPatch, PROTO_ACSETTING, PROTO_DRCOM,
    PROTO_EPORTAL, PROTO_EPORTAL_LEGACY,
};
use halcyon_core::diag::build_bundle;
use halcyon_core::engine::{DiagResult, LoginEngine, NoopNotifier};
use halcyon_core::ipc::{EventBus, HttpRequest, HttpResponse, IpcClient, IpcInfo, IpcServer, RequestHandler};
use halcyon_core::logging::Logger;
use halcyon_core::migrate::migrate_from_dir;
use halcyon_core::netaddr::{DefaultNetInfo, NetAddrResolver};
use halcyon_core::portal::discovery::{discover, DiscoveryOptions};
use halcyon_core::portal::{
    classify, create_adapter, parse_legacy_response, Adapter, DrComAdapter, FailureKind,
    LoginRequest, PortalResult,
};
use halcyon_core::presets;
use halcyon_core::probe::Prober;
use halcyon_core::selfservice::{is_captcha_visible, resolve_url, SelfServiceClient};
use halcyon_core::traffic::{is_virtual_adapter, CounterReader, CounterSample, TrafficMonitor};
use halcyon_core::update::is_newer;
use halcyon_core::util::{ipv4_to_hex, random_hex};

fn temp_dir(tag: &str) -> PathBuf {
    let base = std::env::temp_dir().join(format!("cn_test_{tag}_{}", random_hex(6)));
    fs::create_dir_all(&base).unwrap();
    base
}

struct MockHttp {
    port: u16,
    stop: Arc<AtomicBool>,
}

impl MockHttp {
    fn start<F>(handler: F) -> Self
    where
        F: Fn(&str, &str, &str) -> String + Send + Sync + 'static,
    {
        let listener = TcpListener::bind("127.0.0.1:0").unwrap();
        let port = listener.local_addr().unwrap().port();
        let stop = Arc::new(AtomicBool::new(false));
        let stop_bg = stop.clone();
        let handler = Arc::new(handler);
        thread::spawn(move || {
            for conn in listener.incoming() {
                if stop_bg.load(Ordering::SeqCst) {
                    break;
                }
                let Ok(mut stream) = conn else { continue };
                let h = handler.clone();
                thread::spawn(move || {
                    let _ = stream.set_read_timeout(Some(Duration::from_secs(3)));
                    let mut reader = BufReader::new(&stream);
                    let mut first = String::new();
                    if reader.read_line(&mut first).unwrap_or(0) == 0 {
                        return;
                    }
                    let mut parts = first.split_whitespace();
                    let method = parts.next().unwrap_or("GET").to_string();
                    let target = parts.next().unwrap_or("/").to_string();
                    let mut cl = 0usize;
                    let mut line = String::new();
                    loop {
                        line.clear();
                        if reader.read_line(&mut line).unwrap_or(0) == 0 {
                            break;
                        }
                        if line == "\r\n" || line == "\n" {
                            break;
                        }
                        if let Some((k, v)) = line.split_once(':') {
                            if k.eq_ignore_ascii_case("content-length") {
                                cl = v.trim().parse().unwrap_or(0);
                            }
                        }
                    }
                    let mut body = vec![0u8; cl];
                    if cl > 0 {
                        let _ = reader.read_exact(&mut body);
                    }
                    drop(reader);
                    let resp = h(&method, &target, &String::from_utf8_lossy(&body));
                    let _ = stream.write_all(resp.as_bytes());
                    let _ = stream.flush();
                });
            }
        });
        Self { port, stop }
    }
}

impl Drop for MockHttp {
    fn drop(&mut self) {
        self.stop.store(true, Ordering::SeqCst);
        let _ = TcpStream::connect_timeout(
            &format!("127.0.0.1:{}", self.port).parse().unwrap(),
            Duration::from_millis(50),
        );
    }
}

fn http_ok(body: &str) -> String {
    format!(
        "HTTP/1.1 200 OK\r\nContent-Type: text/plain; charset=utf-8\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{}",
        body.len(),
        body
    )
}

#[test]
fn presets_cover_all_33_schools_and_tust_host_is_empty() {
    let all = presets::all();
    assert_eq!(all.len(), 34, "expected 1 generic + 33 school presets");
    let tust = presets::find("tust").unwrap();
    assert!(tust.portal_host.is_empty(), "TUST portal_host must stay empty");
    let szu = presets::find("szu-dorm").unwrap();
    assert_eq!(szu.account_prefix, ",1,");
    let njupt = presets::find("njupt").unwrap();
    assert_eq!(njupt.portal_scheme, "https");
    assert_eq!(njupt.portal_port, 802);
    assert!(njupt.insecure_tls);
    assert_eq!(njupt.account_prefix, ",0,");
    let csu = presets::find("csu").unwrap();
    assert_eq!(csu.portal_scheme, "https");
    assert_eq!(csu.portal_port, 802);
    let lcu = presets::find("lcu").unwrap();
    assert_eq!(lcu.protocol, PROTO_ACSETTING);
    assert!(lcu.send_ipm);
    assert_eq!(lcu.http_method, "get");
    let aust_hn = presets::find("aust-hn").unwrap();
    assert_eq!(aust_hn.protocol, PROTO_DRCOM);
    assert_eq!(aust_hn.portal_port, 80);
    let ntst = presets::find("ntst").unwrap();
    assert_eq!(ntst.protocol, PROTO_EPORTAL_LEGACY);
    assert_eq!(ntst.account_prefix, ",0,");
    assert!(presets::search("南邮").is_empty()); // searches full name/id
    assert!(!presets::search("南京邮电").is_empty());
}

#[test]
fn config_compat_patch_and_normalization() {
    let dir = temp_dir("cfg");
    let p = dir.join("config.json");
    let legacy = r#"{
        "portal_host": "http://10.1.2.3:801/eportal/",
        "portal_port": 801,
        "interval_seconds": 5,
        "js_version": "4.2.1",
        "probe_urls": ["http://example.org/204"],
        "ui_surface": "mica",
        "ui_accent": "apple-blue",
        "self_service_url": "10.1.2.3:8080/Self/login/?foo=1"
    }"#;
    fs::write(&p, legacy).unwrap();
    let (mut cfg, err) = Config::load(&p);
    assert!(err.is_none());
    assert_eq!(cfg.portal_host, "10.1.2.3");
    assert_eq!(cfg.interval_seconds, 60); // <10 normalized to 60
    assert_eq!(cfg.js_version, "4.2.1");
    assert_eq!(cfg.self_service_url, "http://10.1.2.3:8080/Self/login");
    assert!(cfg.extra.contains_key("ui_surface"));
    // Legacy invalid ui_accent normalizes to default monochrome; default scale is 100.
    assert_eq!(cfg.ui_accent, "mono");
    assert_eq!(cfg.ui_font_scale, 100);

    // Partial patch must NOT reset probe_urls or js_version, and normalizes UI preferences.
    let patch = ConfigPatch {
        interval_seconds: Some(120),
        ui_accent: Some("teal".into()),
        ui_font_scale: Some(110),
        ..Default::default()
    };
    patch.apply(&mut cfg);
    assert_eq!(cfg.interval_seconds, 120);
    assert_eq!(cfg.js_version, "4.2.1");
    assert_eq!(cfg.probe_urls, vec!["http://example.org/204"]);
    assert_eq!(cfg.ui_accent, "teal");
    assert_eq!(cfg.ui_font_scale, 110);

    ConfigPatch {
        ui_font_scale: Some(135),
        ..Default::default()
    }
    .apply(&mut cfg);
    assert_eq!(cfg.ui_font_scale, 120);

    // Default port omitted.
    cfg.portal_scheme = "http".into();
    cfg.portal_port = 80;
    assert_eq!(cfg.portal_authority(), "10.1.2.3");
    cfg.portal_scheme = "https".into();
    cfg.portal_port = 443;
    assert_eq!(cfg.portal_authority(), "10.1.2.3");

    cfg.save(&p).unwrap();
    let saved = fs::read_to_string(&p).unwrap();
    assert!(saved.contains("ui_surface"));
    assert_eq!(sanitize_host("https://[fe80::1]:802/x"), "[fe80::1]");
    assert_eq!(normalize_self_service_url("javascript:alert(1)"), "");
    let _ = fs::remove_dir_all(dir);
}

struct XorProtector;
impl PasswordProtector for XorProtector {
    fn is_protected(&self, stored: &str) -> bool {
        stored.trim_start().starts_with("mock:")
    }
    fn protect(&self, plain: &str) -> Result<String, String> {
        let rev: String = plain.chars().rev().collect();
        Ok(format!("mock:{rev}"))
    }
    fn unprotect(&self, stored: &str) -> Option<String> {
        let rest = stored.trim().strip_prefix("mock:")?;
        if rest == "BAD" {
            return None;
        }
        Some(rest.chars().rev().collect())
    }
}

#[test]
fn account_store_encrypts_preserves_and_never_exposes_passwords() {
    let dir = temp_dir("acc");
    let p = dir.join("accounts.txt");
    fs::write(&p, "\u{FEFF}# comment\r\n20230001|中国联通|secret123|主号\r\n20230002|移动|mock:BAD|坏密文\r\n").unwrap();
    let store = AccountStore::new(p.clone(), Arc::new(XorProtector), None);
    let (list, warn) = store.load();
    assert_eq!(list.len(), 2);
    assert_eq!(list[0].full, "20230001@unicom");
    assert_eq!(list[0].password, "secret123");
    assert!(list[1].has_undecryptable_password());
    assert!(warn.unwrap_or_default().contains("无法在本机解密"));

    // File must now have encrypted password for first account and preserved ciphertext for second.
    let disk = fs::read_to_string(&p).unwrap();
    assert!(!disk.contains("secret123"));
    assert!(disk.contains("mock:321terces"));
    assert!(disk.contains("mock:BAD"));

    // Public views must NEVER contain passwords.
    let (views, _) = store.load_views();
    let json = serde_json::to_string(&views).unwrap();
    assert!(!json.contains("secret123"));
    assert!(!json.contains("321terces"));
    assert!(!json.contains("BAD"));

    // Save with empty password + keep_password=true preserves existing password.
    store
        .save_inputs(&[AccountInput {
            name: "改名主号".into(),
            id: "20230001".into(),
            carrier: "中国联通".into(),
            password: String::new(),
            keep_password: true,
            prev_id: String::new(),
        }])
        .unwrap();
    let (reloaded, _) = store.load();
    assert_eq!(reloaded[0].name, "改名主号");
    assert_eq!(reloaded[0].password, "secret123");

    // Reject pipe delimiter.
    let err = store.save_inputs(&[AccountInput {
        name: "bad".into(),
        id: "1".into(),
        carrier: "校园网".into(),
        password: "a|b".into(),
        keep_password: false,
        prev_id: String::new(),
    }]);
    assert!(err.is_err());

    // Custom carriers (LCU @dx).
    let mut custom = BTreeMap::new();
    custom.insert("中国电信".into(), "@dx".into());
    store.set_carriers(custom);
    let _ = fs::remove_dir_all(dir);
}

#[test]
fn prober_detects_204_upgrade_redirect_and_hijack() {
    let srv = MockHttp::start(|_, target, _| match target {
        "/204" => "HTTP/1.1 204 No Content\r\nConnection: close\r\n\r\n".to_string(),
        "/ok" => http_ok("hello world"),
        "/upgrade" => "HTTP/1.1 302 Found\r\nLocation: https://127.0.0.1/ok\r\nConnection: close\r\n\r\n".to_string(),
        "/portal" => {
            "HTTP/1.1 302 Found\r\nLocation: http://10.9.9.9/eportal/index.jsp?wlanacip=10.0.0.1\r\nConnection: close\r\n\r\n".to_string()
        }
        "/hijack" => http_ok("<html><title>Dr.COM 注销页</title></html>"),
        "/meta" => http_ok("<meta http-equiv='refresh' content='0;url=http://10.9.9.9/a79.htm'>"),
        _ => "HTTP/1.1 404 Not Found\r\nConnection: close\r\n\r\n".to_string(),
    });
    let base = format!("http://127.0.0.1:{}", srv.port);
    let p = Prober::new(vec![], "10.9.9.9".into(), None);
    assert!(p.check_one(&format!("{base}/204")).online);
    assert!(p.check_one(&format!("{base}/ok")).online);
    assert!(p.check_one(&format!("{base}/upgrade")).online);
    let r_portal = p.check_one(&format!("{base}/portal"));
    assert!(!r_portal.online);
    assert!(r_portal.reason.contains("认证门户"));
    assert!(!p.check_one(&format!("{base}/hijack")).online);
    let r_meta = p.check_one(&format!("{base}/meta"));
    assert!(!r_meta.online);
    assert!(r_meta.redirect_url.contains("10.9.9.9"));
}

#[test]
fn portal_adapters_cover_all_four_protocols_and_prefixes() {
    let seen = Arc::new(Mutex::new(Vec::<(String, String, String)>::new()));
    let seen_bg = seen.clone();
    let srv = MockHttp::start(move |method, target, body| {
        seen_bg
            .lock()
            .unwrap()
            .push((method.to_string(), target.to_string(), body.to_string()));
        if target.starts_with("/eportal/portal/page/loadConfig") {
            return http_ok(r#"cb({"data":{"login_method":1,"en_md5":0,"account_prefix":1}})"#);
        }
        if target.starts_with("/eportal/portal/login") {
            return http_ok(r#"jsonpReturn({"result":1,"msg":"ok","ret_code":0});"#);
        }
        if target.contains("c=Portal&a=login") {
            return http_ok(r#"jsonpReturn({"result":"1","msg":"Portal ok"})"#);
        }
        if target.contains("c=ACSetting&a=Login") {
            if method == "POST" {
                return "HTTP/1.1 302 Found\r\nLocation: http://10.0.0.1/3.htm\r\nConnection: close\r\n\r\n".to_string();
            }
            return http_ok("<html><body>您已经成功登录</body></html>");
        }
        if target.starts_with("/drcom/login") {
            return http_ok("dr1003({\"result\":1,\"msg\":\"ok\"})");
        }
        if target.starts_with("/drcom/chkstatus") {
            return http_ok("dr1002({\"result\":1,\"uid\":\"20230001\",\"flow\":2048,\"time\":120,\"v4ip\":\"10.1.2.3\"})");
        }
        http_ok("{}")
    });

    // 1. ePortal with auto prefix (PC -> ,0,).
    let mut cfg = Config::default();
    cfg.portal_host = "127.0.0.1".into();
    cfg.portal_port = srv.port;
    cfg.protocol = PROTO_EPORTAL.into();
    cfg.account_prefix = "auto".into();
    cfg.terminal_type = 1;
    let ad = DrComAdapter::new(cfg.clone(), None, srv.port);
    let r = ad
        .login(&LoginRequest {
            account_full: "20230001@unicom",
            password: "pw",
            ip: "10.0.0.1",
            mac: "aabbccddeeff",
        })
        .unwrap();
    assert!(r.ok);
    let sess = ad.session_status().unwrap();
    assert!(sess.online);
    assert_eq!(sess.uid, "20230001");
    assert_eq!(sess.used_flow_kb, 2048);

    // 2. ePortal explicit ,1, (SZU dorm).
    cfg.account_prefix = ",1,".into();
    let ad2 = create_adapter(&cfg, None, srv.port);
    ad2.login(&LoginRequest {
        account_full: "20230001",
        password: "pw",
        ip: "10.0.0.1",
        mac: "",
    })
    .unwrap();

    // 3. ePortal legacy c=Portal.
    cfg.protocol = PROTO_EPORTAL_LEGACY.into();
    cfg.account_prefix = String::new();
    create_adapter(&cfg, None, srv.port)
        .login(&LoginRequest {
            account_full: "u1",
            password: "pw",
            ip: "10.0.0.1",
            mac: "",
        })
        .unwrap();

    // 4. ACSetting POST (CQNU) + GET with ipm (LCU).
    cfg.protocol = PROTO_ACSETTING.into();
    cfg.http_method = "post".into();
    cfg.account_prefix = ",0,".into();
    let r_ac_post = create_adapter(&cfg, None, srv.port)
        .login(&LoginRequest {
            account_full: "u2@telecom",
            password: "pw",
            ip: "10.0.0.1",
            mac: "aabbccddeeff",
        })
        .unwrap();
    assert!(r_ac_post.ok);

    cfg.http_method = "get".into();
    cfg.account_prefix = String::new();
    cfg.send_ipm = true;
    let r_ac_get = create_adapter(&cfg, None, srv.port)
        .login(&LoginRequest {
            account_full: "u3@dx",
            password: "pw",
            ip: "10.0.0.1",
            mac: "",
        })
        .unwrap();
    assert!(r_ac_get.ok);

    // 5. Classic /drcom/login GET.
    cfg.protocol = PROTO_DRCOM.into();
    cfg.http_method = "get".into();
    let r_dr = create_adapter(&cfg, None, srv.port)
        .login(&LoginRequest {
            account_full: "u4",
            password: "pw",
            ip: "10.0.0.1",
            mac: "",
        })
        .unwrap();
    assert!(r_dr.ok);

    let log = seen.lock().unwrap();
    assert!(log.iter().any(|(_, t, _)| t.contains("user_account=%2C0%2C20230001%40unicom")));
    assert!(log.iter().any(|(_, t, _)| t.contains("user_account=%2C1%2C20230001")));
    assert!(log.iter().any(|(_, t, _)| t.contains("c=Portal&a=login")));
    assert!(log.iter().any(|(m, t, b)| m == "POST" && t.contains("mac=aa-bb-cc-dd-ee-ff") && b.contains("DDDDD=%2C0%2Cu2%40telecom")));
    assert!(log.iter().any(|(m, t, _)| m == "GET" && t.contains("ipm=0a000001")));
    assert!(log.iter().any(|(_, t, _)| t.starts_with("/drcom/login?callback=dr1003")));

    assert_eq!(ipv4_to_hex("10.0.0.1"), "0a000001");
    let fail = parse_legacy_response(200, None, "Msg=04;msga='';").unwrap();
    assert!(!fail.ok);
    assert_eq!(classify(&cfg, &fail), FailureKind::Hard);
}

#[test]
fn discovery_detects_eportal_srun_and_ruijie() {
    let eportal_srv = MockHttp::start(|_, target, _| {
        if target == "/captive" {
            return "HTTP/1.1 302 Found\r\nLocation: http://10.0.0.1/a79.htm?wlanacip=10.2.3.4&wlanacname=AC01&wlanusermac=11-22-33-44-55-66\r\nConnection: close\r\n\r\n".to_string();
        }
        if target.starts_with("/eportal/portal/page/loadConfig") {
            return http_ok(r#"{"login_method":1,"en_md5":0,"account_prefix":1}"#);
        }
        if target == "/login/" {
            return http_ok(r#"<form action="/login/verify"><input name="checkcode" value="1"></form>"#);
        }
        "HTTP/1.1 404 Not Found\r\nConnection: close\r\n\r\n".to_string()
    });
    let opts = DiscoveryOptions {
        portal_hint: format!("127.0.0.1:{}", eportal_srv.port),
        self_service_hint: format!("http://127.0.0.1:{}", eportal_srv.port),
        captive_probe_urls: vec![format!("http://127.0.0.1:{}/captive", eportal_srv.port)],
        allow_loopback: true,
        ..Default::default()
    };
    let res = discover(&opts, &DefaultNetInfo);
    assert!(res.portal_found);
    assert_eq!(res.protocol, PROTO_EPORTAL);
    assert_eq!(res.account_prefix, "auto");
    assert_eq!(res.wlan_ac_ip, "10.2.3.4");
    assert_eq!(res.wlan_ac_name, "AC01");
    assert_eq!(res.wlan_user_mac, "112233445566");
    assert!(res.self_service_found);

    // Srun & Ruijie detection.
    let srun_srv = MockHttp::start(|_, _, _| {
        "HTTP/1.1 302 Found\r\nLocation: http://10.5.5.5/srun_portal_pc?ac_id=1\r\nConnection: close\r\n\r\n".to_string()
    });
    let srun_res = discover(
        &DiscoveryOptions {
            captive_probe_urls: vec![format!("http://127.0.0.1:{}/", srun_srv.port)],
            allow_loopback: true,
            ..Default::default()
        },
        &DefaultNetInfo,
    );
    assert_eq!(srun_res.unsupported_vendor, "srun");

    let ruijie_srv = MockHttp::start(|_, _, _| {
        "HTTP/1.1 302 Found\r\nLocation: http://10.6.6.6/eportal/index.jsp?wlanuserip=10.1.1.2\r\nConnection: close\r\n\r\n".to_string()
    });
    let ruijie_res = discover(
        &DiscoveryOptions {
            captive_probe_urls: vec![format!("http://127.0.0.1:{}/", ruijie_srv.port)],
            allow_loopback: true,
            ..Default::default()
        },
        &DefaultNetInfo,
    );
    assert_eq!(ruijie_res.unsupported_vendor, "ruijie");
}

#[test]
fn self_service_dashboard_captcha_and_kick() {
    let srv = MockHttp::start(|method, target, body| {
        if target == "/login/" {
            return http_ok(r#"<form action="/login/verify"><input name="checkcode" value="cc99"><div id="randomDiv" class="hide"></div></form>"#);
        }
        if target.starts_with("/login/randomCode") {
            return http_ok("PNG");
        }
        if method == "POST" && target == "/login/verify" {
            assert!(body.contains("checkcode=cc99"));
            return "HTTP/1.1 302 Found\r\nLocation: /dashboard\r\nSet-Cookie: JSESSIONID=abc; Path=/\r\nConnection: close\r\n\r\n".to_string();
        }
        if target == "/dashboard" {
            return http_ok(r#"<script>(function(user){window.user=user||{};})({"userName":"20230001","userRealName":"Test","leftMoney":18.5,"useFlag":1,"leftFlow":10,"useFlow":2,"userGroup":{"ipMaxCount":3,"userGroupName":"标准套餐|dn=ou"}});</script><span class="label label-success">正常</span>"#);
        }
        if target == "/dashboard/getOnlineList" {
            return http_ok(r##"[{"sessionId":"s1","ip":"10.1.1.2","mac":"aabbccddeeff","terminalType":"#PC"}]"##);
        }
        if target.starts_with("/dashboard/tooffline?sessionid=s1") {
            return http_ok(r#"{"success":true,"msg":"ok"}"#);
        }
        "HTTP/1.1 404 Not Found\r\nConnection: close\r\n\r\n".to_string()
    });

    let client = SelfServiceClient::new(&format!("http://127.0.0.1:{}", srv.port));
    let r = client.fetch_account_info("20230001@unicom", "pw", None);
    assert!(r.ok, "err={}", r.error_message);
    let info = r.info.unwrap();
    assert_eq!(info.left_money, 18.5);
    assert_eq!(info.package_name, "标准套餐");
    assert_eq!(info.max_devices, 3);
    assert_eq!(info.online_devices.len(), 1);
    assert_eq!(info.online_devices[0].mac, "AA-BB-CC-DD-EE-FF");

    let kick = client.kick_device("s1", Some("20230001"));
    assert!(kick.ok);
    let wrong_uid = client.kick_device("s1", Some("99999999"));
    assert!(!wrong_uid.ok);

    assert!(!is_captcha_visible(r#"<div id="randomDiv" class="hide"></div>"#));
    assert!(!is_captcha_visible(r#"<div id="randomDiv" style="display: none"></div>"#));
    assert!(is_captcha_visible(r#"<div id="randomDiv" class="row"></div>"#));
    assert!(resolve_url("http://10.0.0.1:8080/Self", "http://evil.com/x").is_err());
    assert!(resolve_url("https://10.0.0.1/Self", "http://10.0.0.1/Self/dashboard").is_err());
}

#[test]
fn engine_failover_logout_pause_and_backoff() {
    let online = Arc::new(AtomicBool::new(false));
    let online_bg = online.clone();
    let hits = Arc::new(AtomicUsize::new(0));
    let hits_bg = hits.clone();
    let srv = MockHttp::start(move |_, target, _| {
        if target == "/probe" {
            if online_bg.load(Ordering::SeqCst) {
                return "HTTP/1.1 204 No Content\r\nConnection: close\r\n\r\n".to_string();
            }
            return "HTTP/1.1 302 Found\r\nLocation: http://127.0.0.1/login\r\nConnection: close\r\n\r\n".to_string();
        }
        if target.starts_with("/eportal/portal/login") {
            hits_bg.fetch_add(1, Ordering::SeqCst);
            if target.contains("baduser") {
                return http_ok(r#"{"result":0,"msg":"余额不足","ret_code":1}"#);
            }
            if target.contains("gooduser") {
                online_bg.store(true, Ordering::SeqCst);
                return http_ok(r#"{"result":1,"msg":"ok"}"#);
            }
        }
        if target.starts_with("/eportal/portal/logout") || target.starts_with("/drcom/logout") {
            online_bg.store(false, Ordering::SeqCst);
            return http_ok(r#"{"result":1,"msg":"ok"}"#);
        }
        "HTTP/1.1 404 Not Found\r\nConnection: close\r\n\r\n".to_string()
    });

    let dir = temp_dir("eng");
    let store = Arc::new(AccountStore::new(dir.join("accounts.txt"), Arc::new(PlaintextProtector), None));
    store
        .save_accounts(&[
            Account { line_no: 1, name: "主".into(), id: "baduser".into(), carrier: "校园网".into(), full: "baduser".into(), password: "p1".into(), preserved_ciphertext: None },
            Account { line_no: 2, name: "备".into(), id: "gooduser".into(), carrier: "校园网".into(), full: "gooduser".into(), password: "p2".into(), preserved_ciphertext: None },
        ])
        .unwrap();
    let mut cfg = Config::default();
    cfg.portal_host = "127.0.0.1".into();
    cfg.portal_port = srv.port;
    cfg.account_prefix = String::new();
    cfg.wlan_user_ip = "10.0.0.2".into();
    cfg.probe_urls = vec![format!("http://127.0.0.1:{}/probe", srv.port)];
    cfg.post_login_poll_sec = 1;
    cfg.post_login_wait_sec = 5;

    let resolver = Arc::new(NetAddrResolver::new("127.0.0.1".into(), srv.port, "10.0.0.2".into(), String::new(), Arc::new(DefaultNetInfo)));
    let log = Arc::new(Logger::new(None));
    let eng = LoginEngine::new(cfg, store, resolver, log, Arc::new(NoopNotifier));
    eng.set_tuning(Duration::from_millis(10), Duration::from_millis(10), srv.port);

    eng.cycle_once(false);
    let st = eng.status();
    assert_eq!(st.state, "online");
    assert_eq!(st.account_full, "gooduser");
    assert_eq!(hits.load(Ordering::SeqCst), 2, "hard fail must NOT retry primary");

    eng.logout_and_pause_sync();
    assert_eq!(eng.status().state, "paused");
    assert!(eng.is_paused());
    let before = hits.load(Ordering::SeqCst);
    eng.cycle_once(false);
    assert_eq!(hits.load(Ordering::SeqCst), before, "paused must ignore non-forced check");
    let _ = fs::remove_dir_all(dir);
}

#[test]
fn diag_bundle_redacts_all_secrets() {
    let mut cfg = Config::default();
    cfg.portal_host = "10.22.33.44".into();
    cfg.wlan_user_ip = "10.99.88.77".into();
    let accts = vec![Account {
        line_no: 1,
        name: "张三".into(),
        id: "20990001".into(),
        carrier: "中国联通".into(),
        full: "20990001@unicom".into(),
        password: "SuperSecret!Pass".into(),
        preserved_ciphertext: Some("dpapi:QUJDREVGR0hJSktMTU5PUA==".into()),
    }];
    let store = Arc::new(AccountStore::new(temp_dir("diag").join("a.txt"), Arc::new(PlaintextProtector), None));
    let eng = LoginEngine::new(
        cfg.clone(),
        store,
        Arc::new(NetAddrResolver::new("".into(), 0, "".into(), "".into(), Arc::new(DefaultNetInfo))),
        Arc::new(Logger::new(None)),
        Arc::new(NoopNotifier),
    );
    let logs = vec![
        "GET /login?user_account=20990001@unicom&user_password=SuperSecret!Pass".to_string(),
        "张三 dpapi:QUJDREVGR0hJSktMTU5PUA== host=10.22.33.44 upass=AnotherPwd".to_string(),
    ];
    let bundle = build_bundle(
        "3.0.0",
        "user",
        &cfg,
        &accts,
        eng.status(),
        DiagResult { probe_results: vec![], portal_ok: false, self_check: vec![], accounts: 1, online: false },
        None,
        &logs,
    );
    let json = serde_json::to_string(&bundle).unwrap();
    for forbidden in ["SuperSecret!Pass", "AnotherPwd", "20990001", "张三", "QUJDREVGR0hJSktMTU5PUA==", "10.22.33.44", "10.99.88.77"] {
        assert!(!json.contains(forbidden), "leaked {forbidden} in {json}");
    }
    assert!(json.contains("10.22.*.*"));
}

struct FakeCounter(Mutex<CounterSample>);
impl CounterReader for FakeCounter {
    fn read(&self, _: Option<&str>) -> Option<CounterSample> {
        Some(self.0.lock().unwrap().clone())
    }
}

#[test]
fn traffic_monitor_and_virtual_filter_and_migrate_and_update() {
    assert!(is_virtual_adapter("FlClash", "Wintun Userspace Tunnel"));
    assert!(is_virtual_adapter("tun0", ""));
    assert!(!is_virtual_adapter("WLAN", "Intel Wi-Fi 6E AX211"));

    let fc = Arc::new(FakeCounter(Mutex::new(CounterSample { id: "a".into(), name: "WLAN".into(), rx_bytes: 1000, tx_bytes: 500 })));
    let mon = TrafficMonitor::new(16, fc.clone());
    let t0 = Instant::now();
    let s1 = mon.sample_at(None, t0);
    assert_eq!(s1.down_bps, 0.0);
    {
        let mut g = fc.0.lock().unwrap();
        g.rx_bytes = 3000;
        g.tx_bytes = 1500;
    }
    let s2 = mon.sample_at(None, t0 + Duration::from_secs(2));
    assert!((s2.down_bps - 1000.0).abs() < 1.0);
    assert_eq!(s2.session_down_bytes, 2000);
    {
        let mut g = fc.0.lock().unwrap();
        g.rx_bytes = 13000;
    }
    let s3 = mon.sample_at(None, t0 + Duration::from_secs(20));
    assert_eq!(s3.down_bps, 0.0, "gap > 10s must suppress rate spike");
    assert_eq!(s3.session_down_bytes, 12000, "cumulative bytes preserved");

    // Migrate.
    let src = temp_dir("mig_src");
    let dst = temp_dir("mig_dst");
    fs::write(src.join("config.json"), r#"{"portal_host":"10.1.1.1","portal_port":801}"#).unwrap();
    fs::write(src.join("accounts.txt"), "1|校园网|p|主\n").unwrap();
    fs::write(dst.join("config.json"), r#"{"portal_host":"old"}"#).unwrap();
    let mr = migrate_from_dir(&src, &dst, None);
    assert!(mr.ok && mr.imported_config && mr.imported_accounts);
    assert!(!mr.backup_dir.is_empty());
    let _ = fs::remove_dir_all(src);
    let _ = fs::remove_dir_all(dst);

    // Update semver.
    assert!(is_newer("3.0.0", "3.0.1"));
    assert!(is_newer("2.2.2", "v3.0.0"));
    assert!(!is_newer("3.0.0", "3.0.0"));
    assert!(!is_newer("3.1.0", "3.0.9"));

    // Classify smoke.
    let cfg = Config::default();
    assert_eq!(classify(&cfg, &PortalResult { ok: false, msg: "x".into(), ret_code: "2".into() }), FailureKind::AlreadyOnline);
}

struct TestHandler;
impl RequestHandler for TestHandler {
    fn handle(&self, req: &HttpRequest) -> HttpResponse {
        match (req.method.as_str(), req.path.as_str()) {
            ("GET", "/api/status") => HttpResponse::ok_json(&serde_json::json!({"state": "online"})),
            ("POST", "/api/echo") => {
                let v: serde_json::Value = req.body_json().unwrap();
                HttpResponse::ok_json(&v)
            }
            _ => HttpResponse::err_json(404, "not found"),
        }
    }
}

#[test]
fn ipc_auth_and_client_roundtrip() {
    let bus = Arc::new(EventBus::new());
    let srv = IpcServer::start(Arc::new(TestHandler), bus, Some("secret-tok".into())).unwrap();

    // Unauthenticated request rejected with 401.
    let unauth = ureq::get(&format!("http://127.0.0.1:{}/api/status", srv.port())).call();
    assert!(matches!(unauth, Err(ureq::Error::Status(401, _))));

    // Authenticated client succeeds.
    let client = IpcClient::new(IpcInfo {
        port: srv.port(),
        token: "secret-tok".into(),
        mode: "user".into(),
        pid: 1,
        version: "3.0.0".into(),
        started_at_unix: 0,
    });
    assert!(client.is_alive());
    let st = client.get_json("/api/status").unwrap();
    assert_eq!(st["state"], "online");
    let echo = client.post_json("/api/echo", &serde_json::json!({"k": 42})).unwrap();
    assert_eq!(echo["k"], 42);
    srv.stop();
}

#[test]
fn audit_regression_fixes() {
    use halcyon_core::config::sanitize_host;
    use halcyon_core::portal::discovery::parse_scheme_host_port;
    use halcyon_core::portal::parse_legacy_response;
    use halcyon_core::util::{extract_charset, sanitize_secrets, starts_with_ascii_ci, strip_prefix_ascii_ci};

    // UTF-8 prefix helpers must never panic on multi-byte boundaries.
    assert!(!starts_with_ascii_ci("a密码", "dpapi:"));
    assert!(!starts_with_ascii_ci("12中文", "dpapi:"));
    assert_eq!(strip_prefix_ascii_ci("Bearer abc", "bearer "), Some("abc"));
    assert_eq!(strip_prefix_ascii_ci("密密麻麻", "bearer "), None);
    assert_eq!(sanitize_host("校园网门户"), "校园网门户");
    assert_eq!(parse_scheme_host_port("校园网门户").1, "xn--fcsq6xzvep41af8y");
    assert_eq!(extract_charset(Some("text/html; 字符集=utf-8")), None);
    assert_eq!(extract_charset(Some("text/html; charset=gbk")), Some("gbk".into()));

    // Pasting http://host:port over an https config must switch scheme to http.
    let mut cfg = Config {
        portal_scheme: "https".into(),
        portal_host: "http://10.0.0.1:801".into(),
        ..Config::default()
    };
    cfg.normalize();
    assert_eq!(cfg.portal_scheme, "http");
    assert_eq!(cfg.portal_host, "10.0.0.1");

    // Non-ASCII password must not panic in AccountStore::is_protected.
    struct DummyProt;
    impl PasswordProtector for DummyProt {
        fn protect(&self, p: &str) -> Result<String, String> { Ok(format!("dpapi:{p}")) }
        fn unprotect(&self, s: &str) -> Option<String> { s.strip_prefix("dpapi:").map(str::to_string) }
    }
    let dp = DummyProt;
    assert!(!dp.is_protected("a密码"));
    assert!(!dp.is_protected("12中文"));
    assert!(dp.is_protected("DPAPI:abc"));

    // Secret redaction covers JSON password, old_password/new_password, Bearer, and token.
    let red = sanitize_secrets(
        r#"{"password":"s1","old_password":"s2"} token=tok123 new_password=np Authorization: Bearer jwt.abc.def"#,
    );
    assert!(!red.contains("s1"));
    assert!(!red.contains("s2"));
    assert!(!red.contains("tok123"));
    assert!(!red.contains("np"));
    assert!(!red.contains("jwt.abc.def"));

    // Legacy response parser rejects explicit failure redirects and Msg error pages with empty UID=''.
    let r_redir =
        parse_legacy_response(302, Some("http://10.0.0.1/3.htm?ErrorMsg=fail&RetCode=1"), "")
            .unwrap();
    assert!(!r_redir.ok);
    assert_eq!(r_redir.msg, "fail");

    let r_html = parse_legacy_response(
        200,
        None,
        "<script>Msg=01;msga='密码错误';</script><title>DrCOM Web Login</title>UID=''",
    )
    .unwrap();
    assert!(!r_html.ok);
    assert_eq!(r_html.ret_code, "1");
}
