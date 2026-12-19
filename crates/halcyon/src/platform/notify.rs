use std::fs;
use std::os::windows::process::CommandExt;
use std::path::{Path, PathBuf};
use std::process::Command;
use std::ptr;
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{Arc, Mutex};

use base64::Engine;
use halcyon_core::engine::Notifier;
use halcyon_core::logging::Logger;
use windows_sys::Win32::System::Registry::{
    RegCloseKey, RegCreateKeyExW, RegSetValueExW, HKEY, HKEY_CURRENT_USER, KEY_WRITE,
    REG_OPTION_NON_VOLATILE, REG_SZ,
};
use windows_sys::Win32::System::Threading::CREATE_NO_WINDOW;

use crate::assets::icons;
use crate::platform::security::to_wide;

const APP_ID_HALCYON: &str = "Halcyon.Desktop";
const APP_ID_51: &str = r"{1AC14E77-02E7-4E5D-B744-2EB1AE5198B7}\WindowsPowerShell\v1.0\powershell.exe";
const AUMID_SUBKEY: &str = r"Software\Classes\AppUserModelId\Halcyon.Desktop";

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

/// Registers a per-user `HKCU\Software\Classes\AppUserModelId\Halcyon.Desktop` entry so
/// Windows 10/11 Toast notifications show "Halcyon" instead of "Windows PowerShell".
fn ensure_aumid_registered(icon_dir: &Path) {
    unsafe {
        let mut hkey: HKEY = ptr::null_mut();
        let subkey = to_wide(AUMID_SUBKEY);
        let rc = RegCreateKeyExW(
            HKEY_CURRENT_USER,
            subkey.as_ptr(),
            0,
            ptr::null(),
            REG_OPTION_NON_VOLATILE,
            KEY_WRITE,
            ptr::null(),
            &mut hkey,
            ptr::null_mut(),
        );
        if rc != 0 || hkey.is_null() {
            return;
        }
        let set_sz = |name: &str, val: &str| {
            let wn = to_wide(name);
            let wv = to_wide(val);
            let _ = RegSetValueExW(
                hkey,
                wn.as_ptr(),
                0,
                REG_SZ,
                wv.as_ptr() as *const u8,
                (wv.len() * 2) as u32,
            );
        };
        set_sz("DisplayName", "Halcyon");
        set_sz("IconBackgroundColor", "00000000");
        let icon_file = icon_dir.join("blue.png");
        if icon_file.is_file() {
            set_sz("IconUri", &icon_file.to_string_lossy());
        }
        RegCloseKey(hkey);
    }
}

/// Sends a Windows 10/11 ToastGeneric notification immediately from the current interactive user session.
pub fn send_toast_now(data_dir: &Path, accent: &str, title: &str, body: &str) -> Result<(), String> {
    let icon_dir = extract_badges(data_dir);
    ensure_aumid_registered(&icon_dir);
    let safe_accent = match accent.trim().to_ascii_lowercase().as_str() {
        "green" | "blue" | "yellow" | "red" => accent.trim().to_ascii_lowercase(),
        _ => "blue".to_string(),
    };
    let icon = icon_dir.join(format!("{safe_accent}.png"));
    let icon_opt = if icon.is_file() { Some(icon.as_path()) } else { None };
    send_toast51(title, body, icon_opt)
}

/// Sends Windows 10/11 ToastGeneric notifications via hidden Windows PowerShell 5.1
/// (`-EncodedCommand`, `CREATE_NO_WINDOW`, percent-encoded `file:///` icon URI).
/// Only spawns on real state transitions (zero idle footprint).
pub struct WinNotifier {
    log: Arc<Logger>,
    data_dir: PathBuf,
    enabled: AtomicBool,
    gate: Arc<Mutex<()>>,
}

impl WinNotifier {
    pub fn new(log: Arc<Logger>, data_dir: PathBuf, enabled: bool) -> Self {
        let icon_dir = extract_badges(&data_dir);
        ensure_aumid_registered(&icon_dir);
        Self {
            log,
            data_dir,
            enabled: AtomicBool::new(enabled),
            gate: Arc::new(Mutex::new(())),
        }
    }

    pub fn set_enabled(&self, on: bool) {
        self.enabled.store(on, Ordering::Relaxed);
    }

    pub fn send_test(&self, accent: &str, title: &str, body: &str) -> Result<(), String> {
        let _g = self.gate.lock().unwrap();
        send_toast_now(&self.data_dir, accent, title, body)
    }
}

impl Notifier for WinNotifier {
    fn notify(&self, accent: &str, title: &str, lines: &[String]) {
        if !self.enabled.load(Ordering::Relaxed) {
            return;
        }
        let body = lines.join("\n");
        let accent = accent.to_string();
        let title = title.to_string();
        let data_dir = self.data_dir.clone();
        let gate = self.gate.clone();
        let log = self.log.clone();
        let _ = std::thread::Builder::new()
            .name("toast-notify".into())
            .spawn(move || {
                let _g = gate.lock().unwrap();
                if let Err(e) = send_toast_now(&data_dir, &accent, &title, &body) {
                    log.warn(format!("通知发送失败：{e}"));
                }
            });
    }
}

fn send_toast51(title: &str, body: &str, icon: Option<&Path>) -> Result<(), String> {
    let b64 = base64::engine::general_purpose::STANDARD;
    let t_b64 = b64.encode(title.as_bytes());
    let b_b64 = b64.encode(body.as_bytes());
    let img_xml = match icon.and_then(|p| url::Url::from_file_path(p).ok()) {
        Some(u) => {
            // Escape XML attribute chars first, then PowerShell single-quoted string literal quotes.
            let xml_src = u
                .as_str()
                .replace('&', "&amp;")
                .replace('"', "&quot;")
                .replace('<', "&lt;")
                .replace('>', "&gt;");
            let ps_src = xml_src.replace('\'', "''");
            format!(r#"<image placement="appLogoOverride" hint-crop="circle" src="{ps_src}"/>"#)
        }
        None => String::new(),
    };
    let script = format!(
        "$ErrorActionPreference='Stop';\
[Console]::OutputEncoding=[Text.Encoding]::UTF8;\
[Windows.UI.Notifications.ToastNotificationManager,Windows.UI.Notifications,ContentType=WindowsRuntime]|Out-Null;\
[Windows.Data.Xml.Dom.XmlDocument,Windows.Data.Xml.Dom,ContentType=WindowsRuntime]|Out-Null;\
$t=[Text.Encoding]::UTF8.GetString([Convert]::FromBase64String('{t_b64}'));\
$b=[Text.Encoding]::UTF8.GetString([Convert]::FromBase64String('{b_b64}'));\
$x='<toast><visual><binding template=\"ToastGeneric\">{img_xml}<text>'+[Security.SecurityElement]::Escape($t)+'</text>';\
foreach($l in [regex]::Split($b,'\\r?\\n')){{if($l.Trim()){{$x+='<text>'+[Security.SecurityElement]::Escape($l)+'</text>'}}}};\
$x+='</binding></visual></toast>';\
$d=New-Object Windows.Data.Xml.Dom.XmlDocument;$d.LoadXml($x);\
$n=New-Object Windows.UI.Notifications.ToastNotification $d;\
try{{[Windows.UI.Notifications.ToastNotificationManager]::CreateToastNotifier('{APP_ID_HALCYON}').Show($n)}}catch{{\
try{{[Windows.UI.Notifications.ToastNotificationManager]::CreateToastNotifier('{APP_ID_51}').Show($n)}}catch{{\
[Console]::Error.WriteLine($_.Exception.Message);exit 1}}}}"
    );
    let mut utf16 = Vec::with_capacity(script.len() * 2);
    for u in script.encode_utf16() {
        utf16.extend_from_slice(&u.to_le_bytes());
    }
    let enc = b64.encode(utf16);
    let ps_exe = std::env::var_os("SystemRoot")
        .map(|r| {
            std::path::PathBuf::from(r)
                .join("System32")
                .join("WindowsPowerShell")
                .join("v1.0")
                .join("powershell.exe")
        })
        .filter(|p| p.is_file())
        .unwrap_or_else(|| std::path::PathBuf::from("powershell.exe"));
    let out = Command::new(ps_exe)
        .args(["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-EncodedCommand", &enc])
        .creation_flags(CREATE_NO_WINDOW)
        .output()
        .map_err(|e| format!("启动 PowerShell 失败：{e}"))?;
    if out.status.success() {
        Ok(())
    } else {
        let stderr = String::from_utf8_lossy(&out.stderr);
        let detail = stderr
            .lines()
            .map(str::trim)
            .find(|l| !l.is_empty())
            .unwrap_or("");
        if detail.is_empty() {
            Err(format!("桌面通知发送失败（exit {}）", out.status.code().unwrap_or(-1)))
        } else {
            Err(format!("桌面通知发送失败：{detail}"))
        }
    }
}
