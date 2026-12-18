use std::fs;
use std::os::windows::process::CommandExt;
use std::path::{Path, PathBuf};
use std::process::Command;
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{Arc, Mutex};

use base64::Engine;
use campusnet_core::engine::Notifier;
use campusnet_core::logging::Logger;
use windows_sys::Win32::System::Threading::CREATE_NO_WINDOW;

use crate::assets::icons;

const APP_ID_51: &str = r"{1AC14E77-02E7-4E5D-B744-2EB1AE5198B7}\WindowsPowerShell\v1.0\powershell.exe";

pub fn extract_badges(data_dir: &Path) -> PathBuf {
    let dir = data_dir.join("icons");
    let _ = fs::create_dir_all(&dir);
    for (name, bytes) in [
        ("green.png", icons::BADGE_GREEN),
        ("blue.png", icons::BADGE_BLUE),
        ("yellow.png", icons::BADGE_YELLOW),
        ("red.png", icons::BADGE_RED),
    ] {
        let dst = dir.join(name);
        if fs::read(&dst).ok().as_deref() != Some(bytes) {
            let _ = fs::write(&dst, bytes);
        }
    }
    dir
}

/// Sends Windows 10/11 ToastGeneric notifications via hidden Windows PowerShell 5.1
/// (`-EncodedCommand`, `CREATE_NO_WINDOW`, percent-encoded `file:///` icon URI).
/// Only spawns on real state transitions (zero idle footprint).
pub struct WinNotifier {
    log: Arc<Logger>,
    icon_dir: PathBuf,
    enabled: AtomicBool,
    gate: Mutex<()>,
}

impl WinNotifier {
    pub fn new(log: Arc<Logger>, icon_dir: PathBuf, enabled: bool) -> Self {
        Self {
            log,
            icon_dir,
            enabled: AtomicBool::new(enabled),
            gate: Mutex::new(()),
        }
    }

    pub fn set_enabled(&self, on: bool) {
        self.enabled.store(on, Ordering::Relaxed);
    }

    pub fn send_test(&self, accent: &str, title: &str, body: &str) -> Result<(), String> {
        let _g = self.gate.lock().unwrap();
        let icon = self.icon_dir.join(format!("{accent}.png"));
        let icon_opt = if icon.is_file() { Some(icon.as_path()) } else { None };
        send_toast51(title, body, icon_opt)
    }
}

impl Notifier for WinNotifier {
    fn notify(&self, accent: &str, title: &str, lines: &[String]) {
        if !self.enabled.load(Ordering::Relaxed) {
            return;
        }
        let body = lines.join("\n");
        let icon = self.icon_dir.join(format!("{accent}.png"));
        let icon_opt = if icon.is_file() { Some(icon.as_path()) } else { None };
        let _g = self.gate.lock().unwrap();
        if let Err(e) = send_toast51(title, &body, icon_opt) {
            self.log.warn(format!("通知发送失败：{e}"));
        }
    }
}

fn send_toast51(title: &str, body: &str, icon: Option<&Path>) -> Result<(), String> {
    let b64 = base64::engine::general_purpose::STANDARD;
    let t_b64 = b64.encode(title.as_bytes());
    let b_b64 = b64.encode(body.as_bytes());
    let img_xml = match icon.and_then(|p| url::Url::from_file_path(p).ok()) {
        Some(u) => format!(
            r#"<image placement="appLogoOverride" hint-crop="circle" src="{}"/>"#,
            u.as_str()
        ),
        None => String::new(),
    };
    let script = format!(
        "$ErrorActionPreference='Stop';\
[Windows.UI.Notifications.ToastNotificationManager,Windows.UI.Notifications,ContentType=WindowsRuntime]|Out-Null;\
[Windows.Data.Xml.Dom.XmlDocument,Windows.Data.Xml.Dom,ContentType=WindowsRuntime]|Out-Null;\
$t=[Text.Encoding]::UTF8.GetString([Convert]::FromBase64String('{t_b64}'));\
$b=[Text.Encoding]::UTF8.GetString([Convert]::FromBase64String('{b_b64}'));\
$x='<toast><visual><binding template=\"ToastGeneric\">{img_xml}<text>'+[Security.SecurityElement]::Escape($t)+'</text>';\
foreach($l in [regex]::Split($b,'\\r?\\n')){{if($l.Trim()){{$x+='<text>'+[Security.SecurityElement]::Escape($l)+'</text>'}}}};\
$x+='</binding></visual></toast>';\
$d=New-Object Windows.Data.Xml.Dom.XmlDocument;$d.LoadXml($x);\
[Windows.UI.Notifications.ToastNotificationManager]::CreateToastNotifier('{APP_ID_51}').Show((New-Object Windows.UI.Notifications.ToastNotification $d));"
    );
    let mut utf16 = Vec::with_capacity(script.len() * 2);
    for u in script.encode_utf16() {
        utf16.extend_from_slice(&u.to_le_bytes());
    }
    let enc = b64.encode(utf16);
    let status = Command::new("powershell.exe")
        .args(["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-EncodedCommand", &enc])
        .creation_flags(CREATE_NO_WINDOW)
        .status()
        .map_err(|e| e.to_string())?;
    if status.success() {
        Ok(())
    } else {
        Err(format!("powershell exit {}", status.code().unwrap_or(-1)))
    }
}
