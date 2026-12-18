use std::fs;
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{Arc, Condvar, Mutex};
use std::thread;
use std::time::{Duration, Instant};

use campusnet_core::accounts::{default_carrier_options, AccountInput, AccountStore};
use campusnet_core::config::{Config, ConfigPatch};
use campusnet_core::diag;
use campusnet_core::engine::{DiagResult, LoginEngine};
#[cfg(windows)]
use campusnet_core::engine::EngineStatus;
use campusnet_core::ipc::{
    EventBus, HttpRequest, HttpResponse, IpcClient, IpcInfo, IpcServer, RequestHandler,
};
use campusnet_core::logging::Logger;
use campusnet_core::migrate;
use campusnet_core::netaddr::{NetAddrResolver, NetInfoProvider};
use campusnet_core::portal::discovery::{self, DiscoveryOptions, DiscoveryResult};
use campusnet_core::portal::{create_adapter, default_portal_agent, PortalSessionInfo};
use campusnet_core::presets;
use campusnet_core::selfservice::{SelfServiceClient, SelfServiceFetchResult};
use campusnet_core::traffic::TrafficMonitor;
use campusnet_core::update::{self, UpdateCheckResult};
use campusnet_core::util::{atomic_write, format_local_datetime, now_unix_secs};
use campusnet_core::VERSION;
use serde::Deserialize;
use serde_json::{json, Value};

use crate::assets::{APP_CSS, APP_ICO, APP_JS, INDEX_HTML};
use crate::platform::{self, NotifyHandle};

#[cfg(windows)]
use crate::tray::{self, TrayCallbacks, TrayUpdate};

const TRAFFIC_HISTORY_CAP: usize = 48;
const CHKSTATUS_MIN_INTERVAL: Duration = Duration::from_secs(15);

#[derive(Debug, Clone)]
pub struct DaemonOptions {
    pub data_dir: PathBuf,
    pub exe_path: PathBuf,
    pub is_service: bool,
    pub headless: bool,
    pub open_ui_on_start: bool,
    pub allow_multi: bool,
    pub console_log: bool,
}

pub fn resolve_data_dir(explicit: Option<&Path>) -> PathBuf {
    if let Some(p) = explicit {
        return p.to_path_buf();
    }
    if let Some(env_dir) = std::env::var_os("CAMPUSNET_DATA_DIR") {
        let p = PathBuf::from(env_dir);
        if !p.as_os_str().is_empty() {
            return p;
        }
    }
    if let Ok(exe) = std::env::current_exe() {
        if let Some(parent) = exe.parent() {
            return parent.to_path_buf();
        }
    }
    std::env::current_dir().unwrap_or_else(|_| PathBuf::from("."))
}

pub fn current_exe_path() -> PathBuf {
    std::env::current_exe().unwrap_or_else(|_| PathBuf::from("CampusNet.exe"))
}

fn env_status_port() -> u16 {
    std::env::var("CAMPUSNET_STATUS_PORT")
        .ok()
        .and_then(|s| s.trim().parse::<u16>().ok())
        .filter(|&p| p > 0)
        .unwrap_or(80)
}

pub fn make_account_store(data_dir: &Path, is_service: bool) -> Arc<AccountStore> {
    if is_service {
        #[cfg(windows)]
        let file = crate::platform::service::SERVICE_ACCOUNTS_FILE;
        #[cfg(not(windows))]
        let file = "accounts.txt";
        Arc::new(AccountStore::new(
            data_dir.join(file),
            platform::service_password_protector(),
            platform::service_file_restrictor(),
        ))
    } else {
        Arc::new(AccountStore::new(
            data_dir.join("accounts.txt"),
            platform::user_password_protector(),
            platform::user_file_restrictor(),
        ))
    }
}

struct ShutdownGate {
    flag: Mutex<bool>,
    cv: Condvar,
}

impl ShutdownGate {
    fn new() -> Arc<Self> {
        Arc::new(Self {
            flag: Mutex::new(false),
            cv: Condvar::new(),
        })
    }

    fn trigger(&self) {
        let mut g = self.flag.lock().unwrap();
        *g = true;
        self.cv.notify_all();
    }

    fn wait(&self) {
        let mut g = self.flag.lock().unwrap();
        while !*g {
            g = self.cv.wait(g).unwrap();
        }
    }
}

#[derive(Default)]
struct ChildSlots {
    panel_pid: Option<u32>,
    panel_closed_at: Option<Instant>,
    ui_pid: Option<u32>,
}

pub struct UiChildManager {
    exe_path: PathBuf,
    data_dir: PathBuf,
    theme: Mutex<String>,
    slots: Arc<Mutex<ChildSlots>>,
}

impl UiChildManager {
    pub fn new(exe_path: PathBuf, data_dir: PathBuf, initial_theme: String) -> Arc<Self> {
        Arc::new(Self {
            exe_path,
            data_dir,
            theme: Mutex::new(initial_theme),
            slots: Arc::new(Mutex::new(ChildSlots::default())),
        })
    }

    pub fn set_theme(&self, theme: &str) {
        *self.theme.lock().unwrap() = theme.to_string();
    }

    #[cfg(windows)]
    pub fn toggle_panel(&self, ax: i32, ay: i32) {
        let mut g = self.slots.lock().unwrap();
        if let Some(pid) = g.panel_pid.take() {
            g.panel_closed_at = Some(Instant::now());
            drop(g);
            terminate_pid(pid);
            return;
        }
        if g.panel_closed_at
            .is_some_and(|t| t.elapsed() < Duration::from_millis(240))
        {
            return;
        }
        let theme = self.theme.lock().unwrap().clone();
        let mut cmd = std::process::Command::new(&self.exe_path);
        cmd.arg("panel")
            .arg("--data-dir")
            .arg(&self.data_dir)
            .arg("--anchor")
            .arg(format!("{ax},{ay}"))
            .arg("--theme")
            .arg(&theme)
            .stdin(std::process::Stdio::null())
            .stdout(std::process::Stdio::null())
            .stderr(std::process::Stdio::null());
        if let Ok(mut child) = cmd.spawn() {
            let pid = child.id();
            g.panel_pid = Some(pid);
            drop(g);
            let slots = self.slots.clone();
            let _ = thread::Builder::new()
                .name("panel-wait".into())
                .spawn(move || {
                    let _ = child.wait();
                    let mut sg = slots.lock().unwrap();
                    if sg.panel_pid == Some(pid) {
                        sg.panel_pid = None;
                        sg.panel_closed_at = Some(Instant::now());
                    }
                });
        }
    }

    #[cfg(windows)]
    pub fn close_panel(&self) {
        let pid = {
            let mut g = self.slots.lock().unwrap();
            let p = g.panel_pid.take();
            if p.is_some() {
                g.panel_closed_at = Some(Instant::now());
            }
            p
        };
        if let Some(pid) = pid {
            terminate_pid(pid);
        }
    }

    #[cfg(windows)]
    pub fn open_ui(&self) {
        self.close_panel();
        let mut g = self.slots.lock().unwrap();
        if let Some(_pid) = g.ui_pid {
            drop(g);
            if focus_window_by_title("CampusNet") {
                return;
            }
            g = self.slots.lock().unwrap();
        }
        let theme = self.theme.lock().unwrap().clone();
        let mut cmd = std::process::Command::new(&self.exe_path);
        cmd.arg("ui")
            .arg("--data-dir")
            .arg(&self.data_dir)
            .arg("--theme")
            .arg(&theme)
            .stdin(std::process::Stdio::null())
            .stdout(std::process::Stdio::null())
            .stderr(std::process::Stdio::null());
        if let Ok(mut child) = cmd.spawn() {
            let pid = child.id();
            g.ui_pid = Some(pid);
            drop(g);
            let slots = self.slots.clone();
            let _ = thread::Builder::new()
                .name("ui-wait".into())
                .spawn(move || {
                    let _ = child.wait();
                    let mut sg = slots.lock().unwrap();
                    if sg.ui_pid == Some(pid) {
                        sg.ui_pid = None;
                    }
                });
        }
    }

    #[cfg(not(windows))]
    pub fn open_ui(&self) {}

    pub fn close_all(&self) {
        #[cfg(windows)]
        {
            let (p, u) = {
                let mut g = self.slots.lock().unwrap();
                (g.panel_pid.take(), g.ui_pid.take())
            };
            if let Some(pid) = p {
                terminate_pid(pid);
            }
            if let Some(pid) = u {
                terminate_pid(pid);
            }
        }
        #[cfg(not(windows))]
        {
            let _ = (&self.exe_path, &self.data_dir, &self.slots);
        }
    }
}

#[cfg(windows)]
fn terminate_pid(pid: u32) {
    use windows_sys::Win32::Foundation::CloseHandle;
    use windows_sys::Win32::System::Threading::{OpenProcess, TerminateProcess, PROCESS_TERMINATE};
    unsafe {
        let h = OpenProcess(PROCESS_TERMINATE, 0, pid);
        if !h.is_null() {
            let _ = TerminateProcess(h, 0);
            CloseHandle(h);
        }
    }
}

#[cfg(windows)]
pub fn focus_window_by_title(title: &str) -> bool {
    use windows_sys::Win32::UI::WindowsAndMessaging::{
        FindWindowW, SetForegroundWindow, ShowWindow, SW_RESTORE,
    };
    let w = crate::platform::security::to_wide(title);
    unsafe {
        let hwnd = FindWindowW(std::ptr::null(), w.as_ptr());
        if hwnd.is_null() {
            return false;
        }
        ShowWindow(hwnd, SW_RESTORE);
        SetForegroundWindow(hwnd);
        true
    }
}

struct AppState {
    data_dir: PathBuf,
    exe_path: PathBuf,
    cfg_path: PathBuf,
    mode: &'static str, // "user" | "service"
    status_port: u16,
    log: Arc<Logger>,
    notifier: NotifyHandle,
    store: Arc<AccountStore>,
    net_info: Arc<dyn NetInfoProvider>,
    engine: Arc<LoginEngine>,
    self_service: Arc<SelfServiceClient>,
    traffic: Arc<TrafficMonitor>,
    bus: Arc<EventBus>,
    ui_mgr: Arc<UiChildManager>,
    shutdown: Arc<ShutdownGate>,

    #[cfg(windows)]
    tray_tx: Mutex<Option<std::sync::mpsc::SyncSender<TrayUpdate>>>,

    last_session: Mutex<Option<PortalSessionInfo>>,
    last_session_at: Mutex<Option<Instant>>,
    session_syncing: AtomicBool,
    last_self_service: Mutex<Option<SelfServiceFetchResult>>,
    last_discovery: Mutex<Option<DiscoveryResult>>,
    last_diag: Mutex<Option<DiagResult>>,
    last_update: Mutex<Option<UpdateCheckResult>>,
}

impl AppState {
    fn trigger_chkstatus_sync(self: &Arc<Self>, force: bool) {
        if !force {
            let recent = self
                .last_session_at
                .lock()
                .unwrap()
                .is_some_and(|t| t.elapsed() < CHKSTATUS_MIN_INTERVAL);
            if recent {
                return;
            }
        }
        if self
            .session_syncing
            .compare_exchange(false, true, Ordering::SeqCst, Ordering::SeqCst)
            .is_err()
        {
            return;
        }
        let me = self.clone();
        let _ = thread::Builder::new()
            .name("chkstatus-sync".into())
            .spawn(move || {
                let cfg = me.engine.config();
                if !cfg.portal_host.is_empty() && me.engine.status().state == "online" {
                    let adapter = create_adapter(
                        &cfg,
                        Some(default_portal_agent(cfg.insecure_tls)),
                        me.status_port,
                    );
                    let sess = adapter.session_status();
                    *me.last_session_at.lock().unwrap() = Some(Instant::now());
                    if let Some(ref s) = sess {
                        if s.online {
                            me.engine.apply_session_hint(&s.uid, &s.ipv4);
                        }
                    }
                    *me.last_session.lock().unwrap() = sess.clone();
                    me.bus.publish_json("session", &sess);
                }
                me.session_syncing.store(false, Ordering::SeqCst);
            });
    }

    fn reload_from_disk(&self) {
        let (cfg, err) = Config::load_read_only(&self.cfg_path);
        if let Some(e) = err {
            self.log.warn(format!("重载配置异常：{e}"));
        }
        self.notifier.set_enabled(cfg.notify_enabled);
        self.self_service.update_base_url(&cfg.self_service_url);
        self.ui_mgr.set_theme(&cfg.ui_theme);
        self.engine.reload(cfg.clone());
        self.engine.refresh_accounts();
        self.bus.publish_json("config", &cfg);
        let (views, warn) = self.store.load_views();
        self.bus.publish_json(
            "accounts",
            &json!({
                "accounts": views,
                "warning": warn,
                "carrier_options": default_carrier_options(&cfg.carriers),
            }),
        );
    }

    fn request_shutdown(&self) {
        self.ui_mgr.close_all();
        #[cfg(windows)]
        if let Some(ref tx) = *self.tray_tx.lock().unwrap() {
            let _ = tx.try_send(TrayUpdate::Quit);
        }
        self.engine.stop();
        self.shutdown.trigger();
    }
}

struct ApiHandler {
    state: Arc<AppState>,
}

impl RequestHandler for ApiHandler {
    fn handle(&self, req: &HttpRequest) -> HttpResponse {
        let s = &self.state;
        match (req.method.as_str(), req.path.as_str()) {
            ("GET", "/") => HttpResponse::bytes(200, "text/html; charset=utf-8", INDEX_HTML.as_bytes().to_vec()),
            ("GET", "/app.css") => HttpResponse::bytes(200, "text/css; charset=utf-8", APP_CSS.as_bytes().to_vec()),
            ("GET", "/app.js") => HttpResponse::bytes(200, "application/javascript; charset=utf-8", APP_JS.as_bytes().to_vec()),
            ("GET", "/favicon.ico") => HttpResponse::bytes(200, "image/x-icon", APP_ICO.to_vec()),

            ("GET", "/api/bootstrap") => {
                let status = s.engine.status();
                if status.state == "online" {
                    s.trigger_chkstatus_sync(false);
                }
                let cfg = s.engine.config();
                let (accounts, accounts_warning) = s.store.load_views();
                let session = s.last_session.lock().unwrap().clone();
                let self_service = s.last_self_service.lock().unwrap().clone();
                let last_update = s.last_update.lock().unwrap().clone();
                let autostart = platform::autostart_is_installed(&s.exe_path);
                let service = platform::query_service_status();
                let legacy_dirs = platform::detect_legacy_dirs(&s.data_dir);
                let logs = s.log.tail(150);
                HttpResponse::ok_json(&json!({
                    "version": VERSION,
                    "mode": s.mode,
                    "os": std::env::consts::OS,
                    "arch": std::env::consts::ARCH,
                    "is_windows": cfg!(windows),
                    "data_dir": s.data_dir.display().to_string(),
                    "status": status,
                    "session": session,
                    "config": cfg,
                    "accounts": accounts,
                    "accounts_warning": accounts_warning,
                    "carrier_options": default_carrier_options(&cfg.carriers),
                    "presets_count": presets::all().len(),
                    "autostart": autostart,
                    "service": service,
                    "self_service": self_service,
                    "legacy_dirs": legacy_dirs,
                    "logs": logs,
                    "last_update": last_update,
                }))
            }

            ("GET", "/api/status") => {
                let st = s.engine.status();
                if req.query.get("sync").is_some_and(|v| v == "1" || v == "true") && st.state == "online" {
                    s.trigger_chkstatus_sync(true);
                }
                HttpResponse::ok_json(&st)
            }

            ("POST", "/api/login") => {
                #[derive(Deserialize, Default)]
                struct Body {
                    #[serde(default)]
                    force: bool,
                }
                let b: Body = req.body_json().unwrap_or_default();
                s.engine.kick(b.force);
                HttpResponse::ok_json(&json!({ "ok": true }))
            }

            ("POST", "/api/logout") => {
                s.engine.request_logout_and_pause();
                HttpResponse::ok_json(&json!({ "ok": true }))
            }

            ("POST", "/api/switch") => {
                #[derive(Deserialize, Default)]
                struct Body {
                    index: Option<usize>,
                    #[serde(default)]
                    expected_full: Option<String>,
                    #[serde(default)]
                    id: Option<String>,
                }
                let b: Body = match req.body_json() {
                    Ok(v) => v,
                    Err(e) => return HttpResponse::err_json(400, &e),
                };
                let (idx, exp) = if let Some(i) = b.index {
                    (i, b.expected_full)
                } else if let Some(ref target_id) = b.id {
                    let (list, _) = s.store.load();
                    if let Some((i, a)) = list.iter().enumerate().find(|(_, a)| {
                        a.matches_uid(target_id) || a.name.eq_ignore_ascii_case(target_id.trim())
                    }) {
                        (i, Some(a.full.clone()))
                    } else {
                        return HttpResponse::err_json(404, "未找到匹配账号");
                    }
                } else {
                    return HttpResponse::err_json(400, "缺少 index 或 id 参数");
                };
                s.engine.request_switch_account(idx, exp);
                HttpResponse::ok_json(&json!({ "ok": true }))
            }

            ("GET", "/api/traffic") => {
                let ip = s.engine.status().ip;
                let snap = s.traffic.sample(if ip.is_empty() { None } else { Some(&ip) });
                HttpResponse::ok_json(&snap)
            }

            ("GET", "/api/accounts") => {
                let cfg = s.engine.config();
                let (accounts, warning) = s.store.load_views();
                HttpResponse::ok_json(&json!({
                    "accounts": accounts,
                    "warning": warning,
                    "carrier_options": default_carrier_options(&cfg.carriers),
                }))
            }

            ("POST" | "PUT", "/api/accounts") => {
                let inputs: Vec<AccountInput> = if let Ok(v) = serde_json::from_slice::<Vec<AccountInput>>(&req.body) {
                    v
                } else {
                    #[derive(Deserialize)]
                    struct Wrap {
                        accounts: Vec<AccountInput>,
                    }
                    match req.body_json::<Wrap>() {
                        Ok(w) => w.accounts,
                        Err(e) => return HttpResponse::err_json(400, &e),
                    }
                };
                if let Err(e) = s.store.save_inputs(&inputs) {
                    return HttpResponse::err_json(400, &e);
                }
                s.engine.refresh_accounts();
                let cfg = s.engine.config();
                let (accounts, warning) = s.store.load_views();
                let payload = json!({
                    "ok": true,
                    "accounts": accounts,
                    "warning": warning,
                    "carrier_options": default_carrier_options(&cfg.carriers),
                });
                s.bus.publish_json("accounts", &payload);
                HttpResponse::ok_json(&payload)
            }

            ("GET", "/api/config") => HttpResponse::ok_json(&s.engine.config()),

            ("POST" | "PUT" | "PATCH", "/api/config") => {
                let raw_val: Value = match req.body_json() {
                    Ok(v) => v,
                    Err(e) => return HttpResponse::err_json(400, &e),
                };
                let mut cfg = s.engine.config();
                if raw_val.get("reset_defaults").and_then(|v| v.as_bool()) == Some(true) {
                    cfg = Config::default();
                }
                if let Some(pid) = raw_val.get("apply_preset_id").and_then(|v| v.as_str()) {
                    if let Some(p) = presets::find(pid) {
                        cfg.apply_preset(&p);
                    } else {
                        return HttpResponse::err_json(404, "未找到对应高校预设");
                    }
                } else {
                    match serde_json::from_value::<ConfigPatch>(raw_val) {
                        Ok(patch) => patch.apply(&mut cfg),
                        Err(e) => return HttpResponse::err_json(400, &format!("配置字段无效: {e}")),
                    }
                }
                if let Err(e) = cfg.save(&s.cfg_path) {
                    return HttpResponse::err_json(500, &format!("保存配置失败: {e}"));
                }
                s.notifier.set_enabled(cfg.notify_enabled);
                s.self_service.update_base_url(&cfg.self_service_url);
                s.ui_mgr.set_theme(&cfg.ui_theme);
                s.engine.reload(cfg.clone());
                s.bus.publish_json("config", &cfg);
                let (accounts, warning) = s.store.load_views();
                let carrier_options = default_carrier_options(&cfg.carriers);
                s.bus.publish_json(
                    "accounts",
                    &json!({
                        "accounts": accounts,
                        "warning": warning,
                        "carrier_options": carrier_options,
                    }),
                );
                HttpResponse::ok_json(&json!({
                    "ok": true,
                    "config": cfg,
                    "accounts": accounts,
                    "carrier_options": default_carrier_options(&cfg.carriers),
                }))
            }

            ("GET", "/api/presets") => {
                let q = req.query.get("q").map(String::as_str).unwrap_or("");
                HttpResponse::ok_json(&presets::search(q))
            }

            ("POST", "/api/discover") => {
                #[derive(Deserialize, Default)]
                struct Body {
                    #[serde(default)]
                    portal_hint: String,
                    #[serde(default)]
                    self_service_hint: String,
                    #[serde(default)]
                    apply: bool,
                    #[serde(default)]
                    allow_loopback: bool,
                }
                let b: Body = req.body_json().unwrap_or_default();
                let cfg = s.engine.config();
                let opts = DiscoveryOptions {
                    portal_hint: b.portal_hint,
                    existing_portal_host: cfg.portal_host.clone(),
                    existing_portal_port: cfg.portal_port,
                    existing_portal_scheme: cfg.portal_scheme.clone(),
                    self_service_hint: b.self_service_hint,
                    existing_self_service_url: cfg.self_service_url.clone(),
                    captive_probe_urls: Vec::new(),
                    allow_loopback: b.allow_loopback,
                };
                let res = discovery::discover(&opts, s.net_info.as_ref());
                *s.last_discovery.lock().unwrap() = Some(res.clone());
                if b.apply && (res.portal_found || res.self_service_found) {
                    let mut next = cfg;
                    res.apply_to_config(&mut next);
                    if let Err(e) = next.save(&s.cfg_path) {
                        s.log.warn(format!("应用探测结果保存失败：{e}"));
                    } else {
                        s.self_service.update_base_url(&next.self_service_url);
                        s.engine.reload(next.clone());
                        s.bus.publish_json("config", &next);
                    }
                }
                HttpResponse::ok_json(&res)
            }

            ("GET", "/api/diag") => {
                let res = s.engine.run_diag();
                *s.last_diag.lock().unwrap() = Some(res.clone());
                HttpResponse::ok_json(&res)
            }

            ("GET" | "POST", "/api/diag/export") => {
                let cfg = s.engine.config();
                let (accounts, _) = s.store.load();
                let status = s.engine.status();
                let diag_res = match s.last_diag.lock().unwrap().clone() {
                    Some(d) => d,
                    None => s.engine.run_diag(),
                };
                let disc = s.last_discovery.lock().unwrap().clone();
                let logs = s.log.tail(400);
                let bundle = diag::build_bundle(VERSION, s.mode, &cfg, &accounts, status, diag_res, disc, &logs);
                let stamp = format_local_datetime(now_unix_secs())
                    .replace(['-', ':'], "")
                    .replace(' ', "-");
                let fname = format!("diag-{stamp}.json");
                if req.query.get("save").is_some_and(|v| v == "1" || v == "true") {
                    let dst = s.data_dir.join(&fname);
                    let bytes = serde_json::to_vec_pretty(&bundle).unwrap_or_else(|_| b"{}".to_vec());
                    if let Err(e) = atomic_write(&dst, &bytes, None) {
                        return HttpResponse::err_json(500, &format!("写出诊断包失败: {e}"));
                    }
                    return HttpResponse::ok_json(&json!({
                        "ok": true,
                        "path": dst.display().to_string(),
                        "filename": fname,
                        "bundle": bundle,
                    }));
                }
                let mut resp = HttpResponse::ok_json(&bundle);
                resp.body = serde_json::to_vec_pretty(&bundle).unwrap_or_else(|_| b"{}".to_vec());
                resp.extra_headers.push((
                    "Content-Disposition",
                    format!("attachment; filename=\"{fname}\""),
                ));
                resp
            }

            ("GET", "/api/selfservice") => {
                let cfg = s.engine.config();
                let cached = s.last_self_service.lock().unwrap().clone();
                HttpResponse::ok_json(&json!({
                    "configured": !cfg.self_service_url.trim().is_empty(),
                    "result": cached,
                }))
            }

            ("POST", "/api/selfservice") => {
                #[derive(Deserialize, Default)]
                struct Body {
                    account_index: Option<usize>,
                    #[serde(default)]
                    uid: Option<String>,
                    #[serde(default)]
                    captcha: Option<String>,
                }
                let b: Body = req.body_json().unwrap_or_default();
                let (uid, pwd) = match pick_selfservice_account(s, b.account_index, b.uid.as_deref()) {
                    Ok(v) => v,
                    Err(e) => return HttpResponse::ok_json(&json!({
                        "ok": false,
                        "needs_captcha": false,
                        "error_message": e,
                        "info": null,
                    })),
                };
                let res = s.self_service.fetch_account_info(&uid, &pwd, b.captcha.as_deref());
                if res.ok || res.needs_captcha {
                    *s.last_self_service.lock().unwrap() = Some(res.clone());
                }
                s.bus.publish_json("selfservice", &res);
                HttpResponse::ok_json(&res)
            }

            ("POST", "/api/selfservice/captcha") => {
                #[derive(Deserialize, Default)]
                struct Body {
                    account_index: Option<usize>,
                    #[serde(default)]
                    uid: Option<String>,
                }
                let b: Body = req.body_json().unwrap_or_default();
                let (uid, _) = match pick_selfservice_account(s, b.account_index, b.uid.as_deref()) {
                    Ok(v) => v,
                    Err(e) => return HttpResponse::ok_json(&json!({
                        "ok": false,
                        "needs_captcha": false,
                        "error_message": e,
                        "info": null,
                    })),
                };
                let res = s.self_service.refresh_captcha(&uid);
                HttpResponse::ok_json(&res)
            }

            ("POST", "/api/selfservice/kick") => {
                #[derive(Deserialize, Default)]
                struct Body {
                    #[serde(default)]
                    session_id: String,
                    #[serde(default)]
                    expected_uid: Option<String>,
                }
                let b: Body = match req.body_json() {
                    Ok(v) => v,
                    Err(e) => return HttpResponse::err_json(400, &e),
                };
                let res = s.self_service.kick_device(&b.session_id, b.expected_uid.as_deref());
                HttpResponse::ok_json(&res)
            }

            ("GET", "/api/logs") => {
                let count = req
                    .query
                    .get("lines")
                    .and_then(|v| v.parse::<usize>().ok())
                    .unwrap_or(200)
                    .clamp(1, 1000);
                HttpResponse::ok_json(&json!({ "lines": s.log.tail(count) }))
            }

            ("GET", "/api/autostart") => HttpResponse::ok_json(&json!({
                "enabled": platform::autostart_is_installed(&s.exe_path),
            })),

            ("POST", "/api/autostart") => {
                #[derive(Deserialize)]
                struct Body {
                    enabled: bool,
                }
                let b: Body = match req.body_json() {
                    Ok(v) => v,
                    Err(e) => return HttpResponse::err_json(400, &e),
                };
                match platform::autostart_set(&s.exe_path, b.enabled) {
                    Ok(()) => HttpResponse::ok_json(&json!({
                        "ok": true,
                        "enabled": platform::autostart_is_installed(&s.exe_path),
                    })),
                    Err(e) => HttpResponse::err_json(500, &e),
                }
            }

            ("GET", "/api/service") => HttpResponse::ok_json(&platform::query_service_status()),

            ("POST", "/api/service/install") => {
                if s.mode == "service" {
                    return HttpResponse::ok_json(&json!({
                        "ok": true,
                        "service": platform::query_service_status(),
                        "message": "当前已在 Windows 系统服务模式下运行",
                    }));
                }
                #[cfg(windows)]
                {
                    let payload = s.store.export_transfer_payload();
                    match platform::service::install_elevated(&s.exe_path, &s.data_dir, &payload) {
                        Ok(()) => {
                            let _ = platform::autostart_set(&s.exe_path, false);
                            s.log.ok("已安装并启动 Windows 系统服务 CampusNetService。");
                            HttpResponse::ok_json(&json!({
                                "ok": true,
                                "service": platform::query_service_status(),
                                "message": "系统服务已安装并启动，已关闭重复的用户态开机自启。下次重启程序将自动切换为轻量托盘前端。",
                            }))
                        }
                        Err(e) => HttpResponse::err_json(500, &e),
                    }
                }
                #[cfg(not(windows))]
                {
                    HttpResponse::err_json(400, "当前平台不支持 Windows 系统服务")
                }
            }

            ("POST", "/api/service/uninstall") => {
                #[cfg(windows)]
                {
                    match platform::service::uninstall_elevated(&s.exe_path, &s.data_dir) {
                        Ok(()) => {
                            s.log.ok("已卸载 Windows 系统服务 CampusNetService，原 accounts.txt 已保留。");
                            HttpResponse::ok_json(&json!({
                                "ok": true,
                                "service": platform::query_service_status(),
                                "message": "系统服务已卸载，已清理服务凭据文件并保留原 accounts.txt。",
                            }))
                        }
                        Err(e) => HttpResponse::err_json(500, &e),
                    }
                }
                #[cfg(not(windows))]
                {
                    HttpResponse::err_json(400, "当前平台不支持 Windows 系统服务")
                }
            }

            ("POST", "/api/migrate") => {
                #[derive(Deserialize)]
                struct Body {
                    from_dir: String,
                }
                let b: Body = match req.body_json() {
                    Ok(v) => v,
                    Err(e) => return HttpResponse::err_json(400, &e),
                };
                let restrict_opt = platform::user_file_restrictor();
                let res = if let Some(ref r) = restrict_opt {
                    let cb = |p: &Path| r(p);
                    migrate::migrate_from_dir(Path::new(&b.from_dir), &s.data_dir, Some(&cb))
                } else {
                    migrate::migrate_from_dir(Path::new(&b.from_dir), &s.data_dir, None)
                };
                if res.ok {
                    s.reload_from_disk();
                }
                HttpResponse::ok_json(&res)
            }

            ("GET" | "POST", "/api/update/check") => {
                let proxy = platform::system_proxy_url();
                let res = update::check_latest(VERSION, proxy.as_deref());
                *s.last_update.lock().unwrap() = Some(res.clone());
                HttpResponse::ok_json(&res)
            }

            ("POST", "/api/notify/test") => {
                match s
                    .notifier
                    .send_test("green", "CampusNet · 测试通知", "桌面通知工作正常。")
                {
                    Ok(()) => HttpResponse::ok_json(&json!({ "ok": true })),
                    Err(e) => HttpResponse::err_json(500, &e),
                }
            }

            ("POST", "/api/open-url") => {
                #[derive(Deserialize)]
                struct Body {
                    url: String,
                }
                let b: Body = match req.body_json() {
                    Ok(v) => v,
                    Err(e) => return HttpResponse::err_json(400, &e),
                };
                match platform::open_url(&b.url) {
                    Ok(()) => HttpResponse::ok_json(&json!({ "ok": true })),
                    Err(e) => HttpResponse::err_json(400, &e),
                }
            }

            ("POST", "/api/open-ui") => {
                if s.mode == "service" {
                    s.bus.publish("open-ui", "{}".to_string());
                } else {
                    s.ui_mgr.open_ui();
                }
                HttpResponse::ok_json(&json!({ "ok": true }))
            }

            ("POST", "/api/quit") => {
                if s.mode == "service" {
                    s.bus.publish("quit-tray", "{}".to_string());
                    return HttpResponse::ok_json(&json!({
                        "ok": true,
                        "service_running": true,
                    }));
                }
                let me = s.clone();
                let _ = thread::spawn(move || {
                    thread::sleep(Duration::from_millis(80));
                    me.request_shutdown();
                });
                HttpResponse::ok_json(&json!({ "ok": true }))
            }

            _ => HttpResponse::err_json(404, "not found"),
        }
    }
}

fn pick_selfservice_account(
    s: &AppState,
    index: Option<usize>,
    uid: Option<&str>,
) -> Result<(String, String), String> {
    let (list, _) = s.store.load();
    if list.is_empty() {
        return Err("尚未添加账号".to_string());
    }
    if let Some(i) = index {
        if let Some(a) = list.get(i) {
            return Ok((a.bare_id().to_string(), a.password.clone()));
        }
        return Err("指定账号序号不存在".to_string());
    }
    if let Some(u) = uid.map(str::trim).filter(|v| !v.is_empty()) {
        if let Some(a) = list.iter().find(|a| a.matches_uid(u)) {
            return Ok((a.bare_id().to_string(), a.password.clone()));
        }
    }
    let st = s.engine.status();
    if !st.account_full.is_empty() {
        if let Some(a) = list.iter().find(|a| a.matches_uid(&st.account_full)) {
            return Ok((a.bare_id().to_string(), a.password.clone()));
        }
    }
    Ok((list[0].bare_id().to_string(), list[0].password.clone()))
}

pub fn run_daemon(opts: DaemonOptions) -> i32 {
    let _ = fs::create_dir_all(&opts.data_dir);

    // Non-service desktop start: check if another daemon (or Windows service) is already live.
    if !opts.is_service && !opts.allow_multi {
        if let Some(client) = IpcClient::from_dir(&opts.data_dir) {
            let info = client.info().clone();
            if info.mode == "service" {
                #[cfg(windows)]
                if !opts.headless {
                    return run_service_tray_frontend(opts, info);
                }
                if opts.open_ui_on_start {
                    #[cfg(windows)]
                    crate::webview::run_window(&opts.data_dir, &info, false, None, "light");
                }
                return 0;
            }
            if opts.open_ui_on_start {
                #[cfg(windows)]
                {
                    if !platform::single::signal_show_ui() {
                        let _ = client.post_json("/api/open-ui", &json!({}));
                    }
                }
            }
            return 0;
        }
    }

    #[cfg(windows)]
    let _single_guard = if !opts.is_service && !opts.allow_multi {
        match platform::single::acquire() {
            Some(g) => Some(g),
            None => {
                if opts.open_ui_on_start {
                    let _ = platform::single::signal_show_ui();
                }
                return 0;
            }
        }
    } else {
        None
    };

    let cfg_path = opts.data_dir.join("config.json");
    let (cfg, cfg_err) = Config::load(&cfg_path);
    let log = Arc::new(Logger::new(Some(opts.data_dir.join("campusnet.log"))));
    log.set_console(opts.console_log);
    let mode_str: &'static str = if opts.is_service { "service" } else { "user" };
    log.info(format!(
        "CampusNet v{VERSION} 启动（模式={mode_str}，数据目录={}）",
        opts.data_dir.display()
    ));
    if let Some(e) = cfg_err {
        log.warn(format!("加载 config.json 异常（已使用默认值）：{e}"));
    }

    let store = make_account_store(&opts.data_dir, opts.is_service);
    if !opts.is_service {
        store.ensure_exists();
    }
    store.set_carriers(cfg.carriers.clone());

    let net_info = platform::net_info_provider();
    let resolver = Arc::new(NetAddrResolver::new(
        cfg.portal_host.clone(),
        cfg.portal_port,
        cfg.wlan_user_ip.clone(),
        cfg.wlan_user_mac.clone(),
        net_info.clone(),
    ));
    let notifier = platform::create_notifier(log.clone(), &opts.data_dir, cfg.notify_enabled && !opts.is_service);
    let engine = Arc::new(LoginEngine::new(
        cfg.clone(),
        store.clone(),
        resolver,
        log.clone(),
        notifier.as_notifier(),
    ));
    let status_port = env_status_port();
    if status_port != 80 {
        engine.set_tuning(Duration::from_secs(3), Duration::from_millis(500), status_port);
    }

    let self_service = Arc::new(SelfServiceClient::new(&cfg.self_service_url));
    let traffic = Arc::new(TrafficMonitor::new(TRAFFIC_HISTORY_CAP, platform::counter_reader()));
    let bus = Arc::new(EventBus::new());
    let ui_mgr = UiChildManager::new(opts.exe_path.clone(), opts.data_dir.clone(), cfg.ui_theme.clone());
    let shutdown = ShutdownGate::new();

    let state = Arc::new(AppState {
        data_dir: opts.data_dir.clone(),
        exe_path: opts.exe_path.clone(),
        cfg_path,
        mode: mode_str,
        status_port,
        log: log.clone(),
        notifier,
        store,
        net_info,
        engine: engine.clone(),
        self_service,
        traffic,
        bus: bus.clone(),
        ui_mgr: ui_mgr.clone(),
        shutdown: shutdown.clone(),
        #[cfg(windows)]
        tray_tx: Mutex::new(None),
        last_session: Mutex::new(None),
        last_session_at: Mutex::new(None),
        session_syncing: AtomicBool::new(false),
        last_self_service: Mutex::new(None),
        last_discovery: Mutex::new(None),
        last_diag: Mutex::new(None),
        last_update: Mutex::new(None),
    });

    let handler = Arc::new(ApiHandler { state: state.clone() });
    let ipc_server = match IpcServer::start(handler, bus.clone(), None) {
        Ok(s) => s,
        Err(e) => {
            log.error(format!("启动本机 IPC 服务失败：{e}"));
            return 1;
        }
    };
    let ipc_info = IpcInfo {
        port: ipc_server.port(),
        token: ipc_server.token().to_string(),
        mode: mode_str.to_string(),
        pid: std::process::id(),
        version: VERSION.to_string(),
        started_at_unix: now_unix_secs(),
    };
    let restrict_opt = platform::ipc_file_restrictor(&opts.data_dir, opts.is_service);
    let write_res = if let Some(ref r) = restrict_opt {
        let cb = |p: &Path| r(p);
        ipc_info.write(&opts.data_dir, Some(&cb))
    } else {
        ipc_info.write(&opts.data_dir, None)
    };
    if let Err(e) = write_res {
        log.error(format!("写入 .ipc.json 失败：{e}"));
        ipc_server.stop();
        return 1;
    }

    // Bridge engine status changes to SSE (+ Windows tray + /drcom/chkstatus sync).
    let (sub_id, sub_rx) = engine.subscribe();
    let st_bridge = state.clone();
    let _ = thread::Builder::new()
        .name("status-bridge".into())
        .spawn(move || {
            let mut prev_state = String::new();
            for st in sub_rx {
                st_bridge.bus.publish_json("status", &st);
                #[cfg(windows)]
                if let Some(ref tx) = *st_bridge.tray_tx.lock().unwrap() {
                    let _ = tx.try_send(TrayUpdate::Status(Box::new(st.clone())));
                }
                if st.state == "online" {
                    if prev_state != "online" || st.account_full.is_empty() || st.ip.is_empty() {
                        st_bridge.trigger_chkstatus_sync(false);
                    }
                } else if prev_state == "online" {
                    *st_bridge.last_session.lock().unwrap() = None;
                    st_bridge.bus.publish("session", "null".to_string());
                }
                prev_state = st.state;
            }
        });

    // Bridge log lines to SSE.
    let (log_sub_id, log_rx) = log.subscribe();
    let bus_log = bus.clone();
    let _ = thread::Builder::new()
        .name("log-bridge".into())
        .spawn(move || {
            for line in log_rx {
                bus_log.publish_json("log", &line);
            }
        });

    // OS network/power watcher (Windows, zero polling).
    #[cfg(windows)]
    {
        let eng_net = engine.clone();
        platform::sysmon::start_network_and_power_watcher(move |reason| {
            eng_net.trigger_network_event(&reason);
        });
    }

    // Start blocking engine loop in background thread.
    let eng_thread_ref = engine.clone();
    let eng_handle = thread::Builder::new()
        .name("login-engine".into())
        .spawn(move || eng_thread_ref.run())
        .ok();

    // Service stop watcher (zero polling via Condvar).
    #[cfg(windows)]
    if opts.is_service {
        let st_stop = state.clone();
        let _ = thread::Builder::new()
            .name("svc-stop-wait".into())
            .spawn(move || {
                platform::service::wait_for_stop();
                st_stop.request_shutdown();
            });
    }

    // Apply EcoQoS & trim startup working set on the persistent daemon.
    platform::enter_background_efficiency();

    #[cfg(windows)]
    let run_with_tray = !opts.headless && !opts.is_service;
    #[cfg(not(windows))]
    let run_with_tray = false;

    if run_with_tray {
        #[cfg(windows)]
        {
            let (tx, rx) = std::sync::mpsc::sync_channel::<TrayUpdate>(32);
            *state.tray_tx.lock().unwrap() = Some(tx);

            let ui_show = ui_mgr.clone();
            platform::single::spawn_show_ui_watcher(move || {
                ui_show.open_ui();
            });

            if opts.open_ui_on_start {
                ui_mgr.open_ui();
            }

            let ui_toggle = ui_mgr.clone();
            let ui_open = ui_mgr.clone();
            let eng_login = engine.clone();
            let eng_logout = engine.clone();
            let st_quit = state.clone();
            let log_ready = log.clone();
            let cb = TrayCallbacks {
                on_toggle_panel: Arc::new(move |ax, ay| ui_toggle.toggle_panel(ax, ay)),
                on_open_ui: Arc::new(move || ui_open.open_ui()),
                on_login: Arc::new(move |force| eng_login.kick(force)),
                on_logout: Arc::new(move || eng_logout.request_logout_and_pause()),
                on_quit: Arc::new(move || st_quit.request_shutdown()),
            };
            tray::run_tray(engine.status(), rx, cb, move |ok| {
                if !ok {
                    log_ready.warn("创建系统托盘图标失败（可能处于受限/无桌面会话），守护仍在后台运行。");
                }
            });
        }
    } else {
        shutdown.wait();
    }

    // Clean shutdown.
    ui_mgr.close_all();
    engine.stop();
    engine.unsubscribe(sub_id);
    log.unsubscribe(log_sub_id);
    ipc_server.stop();
    IpcInfo::remove_if_owned(&opts.data_dir, &ipc_info.token);
    if let Some(h) = eng_handle {
        let _ = h.join();
    }
    log.info("CampusNet 守护进程已退出。");
    0
}

#[cfg(windows)]
fn run_service_tray_frontend(opts: DaemonOptions, initial_info: IpcInfo) -> i32 {
    use std::io::{BufRead, BufReader, Write};
    use std::net::TcpStream;

    let _single = match platform::single::acquire() {
        Some(g) => g,
        None => {
            if opts.open_ui_on_start {
                let _ = platform::single::signal_show_ui();
            }
            return 0;
        }
    };

    let (cfg, _) = Config::load_read_only(&opts.data_dir.join("config.json"));
    let ui_mgr = UiChildManager::new(opts.exe_path.clone(), opts.data_dir.clone(), cfg.ui_theme);
    let client = IpcClient::new(initial_info.clone());
    let initial_status: EngineStatus = client
        .get_json("/api/status")
        .ok()
        .and_then(|v| serde_json::from_value(v).ok())
        .unwrap_or(EngineStatus {
            state: "starting".into(),
            state_text: "连接服务中".into(),
            account: String::new(),
            account_full: String::new(),
            account_text: "未登录".into(),
            ip: String::new(),
            portal: String::new(),
            protocol: String::new(),
            interval: 60,
            cooldown_sec: 0,
            last_check_unix: None,
            last_attempts: Vec::new(),
            accounts: 0,
            paused: false,
        });

    let (tx, rx) = std::sync::mpsc::sync_channel::<TrayUpdate>(32);
    let stopped = Arc::new(AtomicBool::new(false));
    let shared_info = Arc::new(Mutex::new(initial_info));

    let sse_tx = tx.clone();
    let sse_stop = stopped.clone();
    let sse_dir = opts.data_dir.clone();
    let sse_info = shared_info.clone();
    let sse_ui = ui_mgr.clone();
    let _ = thread::Builder::new()
        .name("service-tray-sse".into())
        .spawn(move || {
            while !sse_stop.load(Ordering::SeqCst) {
                let info = sse_info.lock().unwrap().clone();
                let addr = format!("127.0.0.1:{}", info.port);
                if let Ok(mut stream) = TcpStream::connect(&addr) {
                    let req = format!(
                        "GET /api/events HTTP/1.1\r\nHost: 127.0.0.1\r\nAuthorization: Bearer {}\r\nAccept: text/event-stream\r\nConnection: keep-alive\r\n\r\n",
                        info.token
                    );
                    if stream.write_all(req.as_bytes()).is_ok() && stream.flush().is_ok() {
                        let mut reader = BufReader::new(stream);
                        let mut line = String::new();
                        // Skip HTTP response headers.
                        loop {
                            line.clear();
                            if reader.read_line(&mut line).unwrap_or(0) == 0 {
                                break;
                            }
                            if line.trim().is_empty() {
                                break;
                            }
                        }
                        let mut ev_name = String::new();
                        while !sse_stop.load(Ordering::SeqCst) {
                            line.clear();
                            if reader.read_line(&mut line).unwrap_or(0) == 0 {
                                break;
                            }
                            let t = line.trim_end_matches(['\r', '\n']);
                            if let Some(rest) = t.strip_prefix("event:") {
                                ev_name = rest.trim().to_string();
                            } else if let Some(rest) = t.strip_prefix("data:") {
                                let data = rest.trim();
                                match ev_name.as_str() {
                                    "status" => {
                                        if let Ok(st) = serde_json::from_str::<EngineStatus>(data) {
                                            let _ = sse_tx.try_send(TrayUpdate::Status(Box::new(st)));
                                        }
                                    }
                                    "open-ui" => sse_ui.open_ui(),
                                    "config" => {
                                        if let Ok(c) = serde_json::from_str::<Config>(data) {
                                            sse_ui.set_theme(&c.ui_theme);
                                        }
                                    }
                                    "quit-tray" | "shutdown" => {
                                        sse_stop.store(true, Ordering::SeqCst);
                                        let _ = sse_tx.try_send(TrayUpdate::Quit);
                                        break;
                                    }
                                    _ => {}
                                }
                            } else if t.is_empty() {
                                ev_name.clear();
                            }
                        }
                    }
                }
                if sse_stop.load(Ordering::SeqCst) {
                    break;
                }
                thread::sleep(Duration::from_secs(2));
                if let Some(fresh) = IpcClient::from_dir(&sse_dir) {
                    let fi = fresh.info().clone();
                    if fi.mode == "service" {
                        *sse_info.lock().unwrap() = fi;
                        if let Ok(v) = fresh.get_json("/api/status") {
                            if let Ok(st) = serde_json::from_value::<EngineStatus>(v) {
                                let _ = sse_tx.try_send(TrayUpdate::Status(Box::new(st)));
                            }
                        }
                    }
                } else if !platform::query_service_status().running {
                    let _ = sse_tx.try_send(TrayUpdate::Quit);
                    break;
                }
            }
        });

    let ui_show = ui_mgr.clone();
    platform::single::spawn_show_ui_watcher(move || ui_show.open_ui());
    if opts.open_ui_on_start {
        ui_mgr.open_ui();
    }

    platform::enter_background_efficiency();

    let ui_toggle = ui_mgr.clone();
    let ui_open = ui_mgr.clone();
    let info_login = shared_info.clone();
    let info_logout = shared_info.clone();
    let stop_quit = stopped.clone();
    let ui_quit = ui_mgr.clone();
    let cb = TrayCallbacks {
        on_toggle_panel: Arc::new(move |ax, ay| ui_toggle.toggle_panel(ax, ay)),
        on_open_ui: Arc::new(move || ui_open.open_ui()),
        on_login: Arc::new(move |force| {
            let i = info_login.lock().unwrap().clone();
            let _ = thread::spawn(move || {
                let _ = IpcClient::new(i).post_json("/api/login", &json!({ "force": force }));
            });
        }),
        on_logout: Arc::new(move || {
            let i = info_logout.lock().unwrap().clone();
            let _ = thread::spawn(move || {
                let _ = IpcClient::new(i).post_json("/api/logout", &json!({}));
            });
        }),
        on_quit: Arc::new(move || {
            stop_quit.store(true, Ordering::SeqCst);
            ui_quit.close_all();
        }),
    };
    tray::run_tray(initial_status, rx, cb, |_| {});
    stopped.store(true, Ordering::SeqCst);
    ui_mgr.close_all();
    0
}
