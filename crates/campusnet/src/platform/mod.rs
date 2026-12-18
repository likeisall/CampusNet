#[cfg(windows)]
pub mod autostart;
#[cfg(windows)]
pub mod dpapi;
#[cfg(windows)]
pub mod net;
#[cfg(windows)]
pub mod notify;
#[cfg(windows)]
pub mod security;
#[cfg(windows)]
pub mod service;
#[cfg(windows)]
pub mod single;
#[cfg(windows)]
pub mod sysmon;

#[cfg(not(windows))]
mod unix;

use std::path::{Path, PathBuf};
use std::sync::Arc;

use campusnet_core::accounts::{PasswordProtector, RestrictFn};
use campusnet_core::engine::Notifier;
use campusnet_core::logging::Logger;
use campusnet_core::netaddr::NetInfoProvider;
use campusnet_core::traffic::CounterReader;
use serde::{Deserialize, Serialize};

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
pub struct ServiceStatus {
    pub supported: bool,
    pub installed: bool,
    pub running: bool,
    pub state_text: String,
    pub account: String,
}

pub fn init_runtime() {
    #[cfg(windows)]
    {
        security::init_local_time_offset();
        security::enable_dpi_awareness();
    }
}

pub fn attach_parent_console() {
    #[cfg(windows)]
    security::attach_parent_console();
}

pub fn enter_background_efficiency() {
    #[cfg(windows)]
    {
        security::enable_eco_qos();
        security::trim_working_set();
    }
}

pub fn user_password_protector() -> Arc<dyn PasswordProtector> {
    #[cfg(windows)]
    {
        Arc::new(dpapi::DpapiProtector::user())
    }
    #[cfg(not(windows))]
    {
        Arc::new(campusnet_core::accounts::PlaintextProtector)
    }
}

pub fn service_password_protector() -> Arc<dyn PasswordProtector> {
    #[cfg(windows)]
    {
        Arc::new(dpapi::DpapiProtector::machine())
    }
    #[cfg(not(windows))]
    {
        Arc::new(campusnet_core::accounts::PlaintextProtector)
    }
}

pub fn user_file_restrictor() -> Option<RestrictFn> {
    #[cfg(windows)]
    {
        Some(Arc::new(|p: &Path| {
            let _ = security::restrict_file_user(p);
        }))
    }
    #[cfg(not(windows))]
    {
        Some(Arc::new(|p: &Path| {
            unix::chmod_600(p);
        }))
    }
}

pub fn service_file_restrictor() -> Option<RestrictFn> {
    #[cfg(windows)]
    {
        Some(Arc::new(|p: &Path| {
            let _ = security::restrict_file_service_only(p);
        }))
    }
    #[cfg(not(windows))]
    {
        user_file_restrictor()
    }
}

pub fn ipc_file_restrictor(data_dir: &Path, is_service: bool) -> Option<RestrictFn> {
    #[cfg(windows)]
    {
        if is_service {
            let owner_sid = std::fs::read_to_string(data_dir.join("service-owner.sid"))
                .ok()
                .map(|s| s.trim().to_string())
                .filter(|s| !s.is_empty());
            return Some(Arc::new(move |p: &Path| {
                let _ = security::restrict_file_service_ipc(p, owner_sid.as_deref());
            }));
        }
        user_file_restrictor()
    }
    #[cfg(not(windows))]
    {
        let _ = (data_dir, is_service);
        user_file_restrictor()
    }
}

pub fn net_info_provider() -> Arc<dyn NetInfoProvider> {
    #[cfg(windows)]
    {
        Arc::new(net::WinNetInfo)
    }
    #[cfg(not(windows))]
    {
        Arc::new(campusnet_core::netaddr::DefaultNetInfo)
    }
}

pub fn counter_reader() -> Arc<dyn CounterReader> {
    #[cfg(windows)]
    {
        Arc::new(net::WinCounterReader)
    }
    #[cfg(not(windows))]
    {
        Arc::new(unix::LinuxCounterReader)
    }
}

pub struct NotifyHandle {
    #[cfg(windows)]
    inner: Arc<notify::WinNotifier>,
    #[cfg(not(windows))]
    inner: Arc<campusnet_core::engine::NoopNotifier>,
}

impl NotifyHandle {
    pub fn as_notifier(&self) -> Arc<dyn Notifier> {
        self.inner.clone()
    }

    pub fn set_enabled(&self, enabled: bool) {
        #[cfg(windows)]
        self.inner.set_enabled(enabled);
        #[cfg(not(windows))]
        let _ = enabled;
    }

    pub fn send_test(&self, accent: &str, title: &str, body: &str) -> Result<(), String> {
        #[cfg(windows)]
        {
            self.inner.send_test(accent, title, body)
        }
        #[cfg(not(windows))]
        {
            let _ = (accent, title, body);
            Err("当前平台暂不支持桌面通知".to_string())
        }
    }
}

pub fn create_notifier(log: Arc<Logger>, data_dir: &Path, enabled: bool) -> NotifyHandle {
    #[cfg(windows)]
    {
        let icon_dir = notify::extract_badges(data_dir);
        NotifyHandle {
            inner: Arc::new(notify::WinNotifier::new(log, icon_dir, enabled)),
        }
    }
    #[cfg(not(windows))]
    {
        let _ = (log, data_dir, enabled);
        NotifyHandle {
            inner: Arc::new(campusnet_core::engine::NoopNotifier),
        }
    }
}

pub fn open_url(url: &str) -> Result<(), String> {
    #[cfg(windows)]
    {
        security::open_url(url)
    }
    #[cfg(not(windows))]
    {
        unix::open_url(url)
    }
}

pub fn system_proxy_url() -> Option<String> {
    #[cfg(windows)]
    {
        security::get_system_proxy()
    }
    #[cfg(not(windows))]
    {
        None
    }
}

pub fn autostart_is_installed(exe: &Path) -> bool {
    #[cfg(windows)]
    {
        autostart::is_installed(exe)
    }
    #[cfg(not(windows))]
    {
        let _ = exe;
        false
    }
}

pub fn autostart_set(exe: &Path, enabled: bool) -> Result<(), String> {
    #[cfg(windows)]
    {
        if enabled {
            autostart::enable(exe)
        } else {
            autostart::disable()
        }
    }
    #[cfg(not(windows))]
    {
        let _ = (exe, enabled);
        Err("当前平台暂不支持一键开机自启".to_string())
    }
}

pub fn query_service_status() -> ServiceStatus {
    #[cfg(windows)]
    {
        service::query_status()
    }
    #[cfg(not(windows))]
    {
        ServiceStatus {
            supported: false,
            installed: false,
            running: false,
            state_text: "当前平台不支持 Windows 服务".to_string(),
            account: String::new(),
        }
    }
}

pub fn detect_legacy_dirs(current_data_dir: &Path) -> Vec<String> {
    let mut out = Vec::new();
    let mut cands: Vec<PathBuf> = Vec::new();
    let cur_canon = std::fs::canonicalize(current_data_dir).ok();

    if let Some(parent) = current_data_dir.parent() {
        for name in ["CampusNet-WinUI", "CampusNet", "CampusNet-v2", "CampusNet-go"] {
            cands.push(parent.join(name));
        }
    }
    if let Ok(exe) = std::env::current_exe() {
        if let Some(parent) = exe.parent().and_then(|p| p.parent()) {
            for name in ["CampusNet-WinUI", "CampusNet", "CampusNet-v2"] {
                cands.push(parent.join(name));
            }
        }
    }
    #[cfg(windows)]
    if let Some(local) = std::env::var_os("LOCALAPPDATA") {
        let base = PathBuf::from(local);
        cands.push(base.join("CampusNet-WinUI"));
        cands.push(base.join("CampusNet"));
    }

    for p in cands {
        if !p.is_dir() {
            continue;
        }
        if let (Some(ref cur), Ok(cand_c)) = (&cur_canon, std::fs::canonicalize(&p)) {
            if cur == &cand_c {
                continue;
            }
        }
        if p.join("config.json").is_file() || p.join("accounts.txt").is_file() {
            let s = p.display().to_string();
            if !out.iter().any(|x: &String| x.eq_ignore_ascii_case(&s)) {
                out.push(s);
            }
        }
    }
    out
}
