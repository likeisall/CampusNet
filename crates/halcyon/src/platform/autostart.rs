use std::fs;
use std::path::{Path, PathBuf};
use std::ptr;

use windows_sys::Win32::System::Registry::{
    RegCloseKey, RegCreateKeyExW, RegDeleteValueW, RegOpenKeyExW, RegQueryValueExW, RegSetValueExW,
    HKEY, HKEY_CURRENT_USER, KEY_QUERY_VALUE, KEY_SET_VALUE, REG_SZ,
};

use super::security::{read_hkcu_string, to_wide};

const RUN_KEY: &str = r"Software\Microsoft\Windows\CurrentVersion\Run";
const APPROVED_RUN_KEY: &str = r"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
const APPROVED_FOLDER_KEY: &str = r"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\StartupFolder";
const VALUE_NAME: &str = "Halcyon";
const LEGACY_VALUE_NAME: &str = "CampusNet";
const STARTUP_CMD_NAME: &str = "Halcyon-AutoLogin.cmd";

pub fn is_installed(exe: &Path) -> bool {
    let norm = normalize_path(exe);
    if norm.is_empty() || norm.contains(['"', '\r', '\n']) {
        return false;
    }
    if startup_cmd_matches(&norm) {
        return !is_startup_disabled(APPROVED_FOLDER_KEY, STARTUP_CMD_NAME);
    }
    if let Some(cmd) = read_hkcu_string(RUN_KEY, VALUE_NAME) {
        return matches_command(&cmd, &norm) && !is_startup_disabled(APPROVED_RUN_KEY, VALUE_NAME);
    }
    false
}

pub fn enable(exe: &Path) -> Result<(), String> {
    let norm = normalize_path(exe);
    if norm.is_empty() || norm.contains(['"', '\r', '\n']) {
        return Err("程序路径无效（为空或包含引号/换行符），无法配置开机自启".to_string());
    }
    let cmd_value = format!("\"{norm}\" -background");
    match write_run_key(&cmd_value) {
        Ok(()) => {
            clear_startup_approved(APPROVED_RUN_KEY, VALUE_NAME);
            clear_startup_approved(APPROVED_FOLDER_KEY, STARTUP_CMD_NAME);
            let _ = delete_run_value(LEGACY_VALUE_NAME);
            if let Some(cmd_path) = startup_cmd_path() {
                let _ = fs::remove_file(cmd_path);
            }
            Ok(())
        }
        Err(reg_err) => {
            let cmd_path = startup_cmd_path().ok_or_else(|| {
                format!("写入开机自启失败（注册表：{reg_err}；且无法定位启动目录）")
            })?;
            let escaped = norm.replace('%', "%%");
            let content = format!(
                "@chcp 65001 >nul\r\n@rem Halcyon autostart\r\n@start \"\" \"{escaped}\" -background\r\n"
            );
            fs::write(&cmd_path, content.as_bytes()).map_err(|cmd_err| {
                format!(
                    "写入开机自启失败（注册表：{reg_err}；启动目录：{cmd_err}；请将程序放到非低完整性目录后重试）"
                )
            })?;
            clear_startup_approved(APPROVED_FOLDER_KEY, STARTUP_CMD_NAME);
            Ok(())
        }
    }
}

pub fn disable() -> Result<(), String> {
    let mut first_err: Option<String> = None;
    if let Some(cmd_path) = startup_cmd_path() {
        if cmd_path.exists() {
            if let Err(e) = fs::remove_file(&cmd_path) {
                first_err = Some(e.to_string());
            }
        }
    }
    if let Err(e) = delete_run_value(VALUE_NAME) {
        if first_err.is_none() {
            first_err = Some(e);
        }
    }
    clear_startup_approved(APPROVED_RUN_KEY, VALUE_NAME);
    clear_startup_approved(APPROVED_FOLDER_KEY, STARTUP_CMD_NAME);
    match first_err {
        Some(e) => Err(e),
        None => Ok(()),
    }
}

fn write_run_key(value: &str) -> Result<(), String> {
    unsafe {
        let mut hkey: HKEY = ptr::null_mut();
        let sk = to_wide(RUN_KEY);
        let rc = RegCreateKeyExW(
            HKEY_CURRENT_USER,
            sk.as_ptr(),
            0,
            ptr::null(),
            0,
            KEY_SET_VALUE,
            ptr::null(),
            &mut hkey,
            ptr::null_mut(),
        );
        if rc != 0 {
            return Err(format!("RegCreateKeyExW={rc}"));
        }
        let vn = to_wide(VALUE_NAME);
        let vw = to_wide(value);
        let rc2 = RegSetValueExW(
            hkey,
            vn.as_ptr(),
            0,
            REG_SZ,
            vw.as_ptr() as *const u8,
            (vw.len() * 2) as u32,
        );
        RegCloseKey(hkey);
        if rc2 != 0 {
            Err(format!("RegSetValueExW={rc2}"))
        } else {
            Ok(())
        }
    }
}

fn delete_run_value(name: &str) -> Result<(), String> {
    unsafe {
        let mut hkey: HKEY = ptr::null_mut();
        let sk = to_wide(RUN_KEY);
        let rc = RegOpenKeyExW(HKEY_CURRENT_USER, sk.as_ptr(), 0, KEY_SET_VALUE, &mut hkey);
        if rc != 0 {
            return Ok(());
        }
        let vn = to_wide(name);
        let rc2 = RegDeleteValueW(hkey, vn.as_ptr());
        RegCloseKey(hkey);
        // ERROR_FILE_NOT_FOUND = 2
        if rc2 == 0 || rc2 == 2 {
            Ok(())
        } else {
            Err(format!("RegDeleteValueW={rc2}"))
        }
    }
}

fn is_startup_disabled(subkey: &str, name: &str) -> bool {
    unsafe {
        let mut hkey: HKEY = ptr::null_mut();
        let sk = to_wide(subkey);
        if RegOpenKeyExW(HKEY_CURRENT_USER, sk.as_ptr(), 0, KEY_QUERY_VALUE, &mut hkey) != 0 {
            return false;
        }
        let vn = to_wide(name);
        let mut buf = [0u8; 16];
        let mut len = buf.len() as u32;
        let mut ty = 0u32;
        let rc = RegQueryValueExW(
            hkey,
            vn.as_ptr(),
            ptr::null(),
            &mut ty,
            buf.as_mut_ptr(),
            &mut len,
        );
        RegCloseKey(hkey);
        // In Windows StartupApproved blobs, odd first byte (e.g. 0x01, 0x03) means disabled.
        rc == 0 && len > 0 && (buf[0] & 1) == 1
    }
}

fn clear_startup_approved(subkey: &str, name: &str) {
    unsafe {
        let mut hkey: HKEY = ptr::null_mut();
        let sk = to_wide(subkey);
        if RegOpenKeyExW(HKEY_CURRENT_USER, sk.as_ptr(), 0, KEY_SET_VALUE, &mut hkey) != 0 {
            return;
        }
        let vn = to_wide(name);
        let _ = RegDeleteValueW(hkey, vn.as_ptr());
        RegCloseKey(hkey);
    }
}

fn startup_cmd_path() -> Option<PathBuf> {
    let appdata = std::env::var_os("APPDATA")?;
    Some(
        PathBuf::from(appdata)
            .join("Microsoft")
            .join("Windows")
            .join("Start Menu")
            .join("Programs")
            .join("Startup")
            .join(STARTUP_CMD_NAME),
    )
}

fn startup_cmd_matches(expected_norm: &str) -> bool {
    let Some(path) = startup_cmd_path() else { return false };
    let Ok(txt) = fs::read_to_string(path) else { return false };
    for raw in txt.lines() {
        let line = raw.trim();
        let low = line.to_ascii_lowercase();
        if line.starts_with("::") || low == "rem" || low == "@rem" || low.starts_with("@rem ") || low.starts_with("rem ") {
            continue;
        }
        let mut rest = line;
        while let Some(q1) = rest.find('"') {
            rest = &rest[q1 + 1..];
            let Some(q2) = rest.find('"') else { break };
            let tok = rest[..q2].replace("%%", "%");
            rest = &rest[q2 + 1..];
            if !tok.is_empty() && normalize_path(Path::new(&tok)).eq_ignore_ascii_case(expected_norm) {
                return true;
            }
        }
    }
    false
}

fn matches_command(cmdline: &str, expected_norm: &str) -> bool {
    let t = cmdline.trim();
    let target = if let Some(rest) = t.strip_prefix('"') {
        let Some(end) = rest.find('"') else { return false };
        &rest[..end]
    } else {
        t.split_whitespace().next().unwrap_or("")
    };
    !target.is_empty() && normalize_path(Path::new(target)).eq_ignore_ascii_case(expected_norm)
}

fn normalize_path(p: &Path) -> String {
    let raw = p.to_string_lossy().trim().to_string();
    if raw.is_empty() {
        return raw;
    }
    raw.replace('/', "\\").trim_end_matches('\\').to_string()
}
