use std::ffi::OsStr;
use std::os::windows::ffi::OsStrExt;
use std::os::windows::process::CommandExt;
use std::path::Path;
use std::process::Command;
use std::ptr;

use windows_sys::Win32::Foundation::{
    CloseHandle, LocalFree, GENERIC_ALL, HANDLE, INVALID_HANDLE_VALUE,
};
use windows_sys::Win32::Security::Authorization::{
    ConvertSidToStringSidW, ConvertStringSidToSidW, SetEntriesInAclW, SetNamedSecurityInfoW,
    EXPLICIT_ACCESS_W, GRANT_ACCESS, SE_FILE_OBJECT, TRUSTEE_IS_SID,
    TRUSTEE_IS_USER, TRUSTEE_IS_WELL_KNOWN_GROUP, TRUSTEE_W,
};
use windows_sys::Win32::Security::{
    CreateWellKnownSid, GetTokenInformation, TokenElevation, TokenUser, WinBuiltinAdministratorsSid,
    WinLocalSystemSid, ACL, DACL_SECURITY_INFORMATION, PROTECTED_DACL_SECURITY_INFORMATION, PSID,
    TOKEN_ELEVATION, TOKEN_QUERY, TOKEN_USER,
};
use windows_sys::Win32::Storage::FileSystem::{
    GetFileType, FILE_TYPE_CHAR, FILE_TYPE_DISK, FILE_TYPE_PIPE,
};
use windows_sys::Win32::System::Console::{
    AttachConsole, GetConsoleMode, GetConsoleWindow, GetStdHandle, ATTACH_PARENT_PROCESS,
    STD_OUTPUT_HANDLE,
};
use windows_sys::Win32::System::Registry::{
    RegCloseKey, RegOpenKeyExW, RegQueryValueExW, HKEY, HKEY_CURRENT_USER, KEY_QUERY_VALUE,
    REG_DWORD, REG_SZ,
};
use windows_sys::Win32::System::SystemInformation::{GetLocalTime, GetSystemTime};
use windows_sys::Win32::System::Threading::{
    GetCurrentProcess, OpenProcessToken, ProcessPowerThrottling, SetProcessInformation,
    SetProcessWorkingSetSize, CREATE_NO_WINDOW, PROCESS_POWER_THROTTLING_CURRENT_VERSION,
    PROCESS_POWER_THROTTLING_EXECUTION_SPEED, PROCESS_POWER_THROTTLING_STATE,
};
use windows_sys::Win32::UI::HiDpi::{
    SetProcessDpiAwarenessContext, DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2,
};
use windows_sys::Win32::UI::WindowsAndMessaging::SetProcessDPIAware;

pub fn to_wide(s: &str) -> Vec<u16> {
    OsStr::new(s).encode_wide().chain(Some(0)).collect()
}

pub fn enable_dpi_awareness() {
    unsafe {
        if SetProcessDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2) == 0 {
            SetProcessDPIAware();
        }
    }
}

/// Computes local UTC offset in seconds by comparing `GetLocalTime` and `GetSystemTime`.
pub fn init_local_time_offset() {
    unsafe {
        let mut st = std::mem::zeroed();
        let mut lt = std::mem::zeroed();
        GetSystemTime(&mut st);
        GetLocalTime(&mut lt);
        let to_mins = |h: u16, m: u16| h as i32 * 60 + m as i32;
        let mut diff = to_mins(lt.wHour, lt.wMinute) - to_mins(st.wHour, st.wMinute);
        if diff > 14 * 60 {
            diff -= 24 * 60;
        } else if diff < -10 * 60 {
            diff += 24 * 60;
        }
        // Round to nearest 15 minutes to avoid minute-boundary jitter.
        let rounded = ((diff as f64) / 15.0).round() as i32 * 15;
        halcyon_core::util::set_local_offset_secs(rounded * 60);
    }
}

/// Enables Windows 11 Efficiency Mode (EcoQoS) for the idle background daemon.
pub fn enable_eco_qos() {
    unsafe {
        let state = PROCESS_POWER_THROTTLING_STATE {
            Version: PROCESS_POWER_THROTTLING_CURRENT_VERSION,
            ControlMask: PROCESS_POWER_THROTTLING_EXECUTION_SPEED,
            StateMask: PROCESS_POWER_THROTTLING_EXECUTION_SPEED,
        };
        let _ = SetProcessInformation(
            GetCurrentProcess(),
            ProcessPowerThrottling,
            &state as *const _ as _,
            std::mem::size_of::<PROCESS_POWER_THROTTLING_STATE>() as u32,
        );
    }
}

/// Hints Windows to trim unused startup pages from the daemon's working set.
pub fn trim_working_set() {
    unsafe {
        let _ = SetProcessWorkingSetSize(GetCurrentProcess(), usize::MAX, usize::MAX);
    }
}

pub fn attach_parent_console() {
    unsafe {
        let h = GetStdHandle(STD_OUTPUT_HANDLE);
        if !h.is_null() && h != INVALID_HANDLE_VALUE {
            let mut mode = 0u32;
            if GetConsoleMode(h, &mut mode) != 0 {
                return;
            }
            let ft = GetFileType(h);
            if ft == FILE_TYPE_PIPE || ft == FILE_TYPE_DISK || ft == FILE_TYPE_CHAR {
                return;
            }
        }
        if !GetConsoleWindow().is_null() {
            return;
        }
        if AttachConsole(ATTACH_PARENT_PROCESS) != 0 {
            // Re-open CONOUT$ only if needed via Rust stdio isn't directly assignable;
            // Windows CUI users use `Halcyon.com` which passes inherited handles.
        }
    }
}

pub fn open_url(raw_url: &str) -> Result<(), String> {
    let u = url::Url::parse(raw_url).map_err(|e| format!("URL 无效: {e}"))?;
    if u.scheme() != "http" && u.scheme() != "https" {
        return Err("仅允许打开 http/https 链接".to_string());
    }
    let windir = std::env::var("WINDIR").unwrap_or_else(|_| r"C:\Windows".to_string());
    Command::new(format!(r"{windir}\System32\rundll32.exe"))
        .args(["url.dll,FileProtocolHandler", u.as_str()])
        .creation_flags(CREATE_NO_WINDOW)
        .spawn()
        .map_err(|e| e.to_string())?;
    Ok(())
}

pub fn is_light_taskbar() -> bool {
    read_hkcu_dword(
        r"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
        "SystemUsesLightTheme",
    )
    .is_some_and(|v| v != 0)
}

pub fn is_dark_apps() -> bool {
    read_hkcu_dword(
        r"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
        "AppsUseLightTheme",
    )
    .is_some_and(|v| v == 0)
}

pub fn get_system_proxy() -> Option<String> {
    let enabled = read_hkcu_dword(
        r"Software\Microsoft\Windows\CurrentVersion\Internet Settings",
        "ProxyEnable",
    )?;
    if enabled == 0 {
        return None;
    }
    let server = read_hkcu_string(
        r"Software\Microsoft\Windows\CurrentVersion\Internet Settings",
        "ProxyServer",
    )?;
    let s = server.trim();
    if s.is_empty() {
        return None;
    }
    if s.contains("://") {
        Some(s.to_string())
    } else if s.contains('=') {
        // Per-scheme format: `http=127.0.0.1:7890;https=127.0.0.1:7890`
        let mut http_fallback: Option<String> = None;
        for part in s.split(';') {
            let p = part.trim();
            if let Some(rest) = halcyon_core::util::strip_prefix_ascii_ci(p, "https=") {
                let addr = rest.trim();
                if !addr.is_empty() {
                    return Some(if addr.contains("://") {
                        addr.to_string()
                    } else {
                        format!("http://{addr}")
                    });
                }
            } else if http_fallback.is_none() {
                if let Some(rest) = halcyon_core::util::strip_prefix_ascii_ci(p, "http=") {
                    let addr = rest.trim();
                    if !addr.is_empty() {
                        http_fallback = Some(if addr.contains("://") {
                            addr.to_string()
                        } else {
                            format!("http://{addr}")
                        });
                    }
                }
            }
        }
        http_fallback
    } else {
        Some(format!("http://{s}"))
    }
}

pub fn read_hkcu_dword(subkey: &str, name: &str) -> Option<u32> {
    unsafe {
        let mut hkey: HKEY = ptr::null_mut();
        let sk = to_wide(subkey);
        if RegOpenKeyExW(HKEY_CURRENT_USER, sk.as_ptr(), 0, KEY_QUERY_VALUE, &mut hkey) != 0 {
            return None;
        }
        let vn = to_wide(name);
        let mut ty = 0u32;
        let mut val = 0u32;
        let mut len = 4u32;
        let rc = RegQueryValueExW(hkey, vn.as_ptr(), ptr::null_mut(), &mut ty, &mut val as *mut _ as _, &mut len);
        RegCloseKey(hkey);
        if rc == 0 && ty == REG_DWORD {
            Some(val)
        } else {
            None
        }
    }
}

pub fn read_hkcu_string(subkey: &str, name: &str) -> Option<String> {
    unsafe {
        let mut hkey: HKEY = ptr::null_mut();
        let sk = to_wide(subkey);
        if RegOpenKeyExW(HKEY_CURRENT_USER, sk.as_ptr(), 0, KEY_QUERY_VALUE, &mut hkey) != 0 {
            return None;
        }
        let vn = to_wide(name);
        let mut ty = 0u32;
        let mut len = 0u32;
        let rc = RegQueryValueExW(hkey, vn.as_ptr(), ptr::null_mut(), &mut ty, ptr::null_mut(), &mut len);
        if rc != 0 || (ty != REG_SZ && ty != 2) || len == 0 {
            RegCloseKey(hkey);
            return None;
        }
        let mut buf: Vec<u16> = Vec::new();
        let mut ok = false;
        for _ in 0..3 {
            buf.resize((len as usize).div_ceil(2).max(1), 0);
            let rc2 = RegQueryValueExW(
                hkey,
                vn.as_ptr(),
                ptr::null_mut(),
                &mut ty,
                buf.as_mut_ptr() as _,
                &mut len,
            );
            if rc2 == 0 {
                ok = true;
                break;
            }
            // ERROR_MORE_DATA = 234
            if rc2 != 234 {
                break;
            }
        }
        RegCloseKey(hkey);
        if !ok {
            return None;
        }
        let used_u16 = (len as usize) / 2;
        buf.truncate(used_u16.min(buf.len()));
        while buf.last() == Some(&0) {
            buf.pop();
        }
        Some(String::from_utf16_lossy(&buf))
    }
}

pub fn is_elevated() -> bool {
    unsafe {
        let mut tok: HANDLE = ptr::null_mut();
        if OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &mut tok) == 0 {
            return false;
        }
        let mut elev = TOKEN_ELEVATION { TokenIsElevated: 0 };
        let mut len = 0u32;
        let ok = GetTokenInformation(
            tok,
            TokenElevation,
            &mut elev as *mut _ as _,
            std::mem::size_of::<TOKEN_ELEVATION>() as u32,
            &mut len,
        );
        CloseHandle(tok);
        ok != 0 && elev.TokenIsElevated != 0
    }
}

pub fn current_user_sid_string() -> Option<String> {
    let buf = current_user_sid_bytes()?;
    unsafe {
        let mut ptr_str = ptr::null_mut();
        if ConvertSidToStringSidW(buf.as_ptr() as PSID, &mut ptr_str) == 0 || ptr_str.is_null() {
            return None;
        }
        let mut len = 0usize;
        while *ptr_str.add(len) != 0 {
            len += 1;
        }
        let s = String::from_utf16_lossy(std::slice::from_raw_parts(ptr_str, len));
        LocalFree(ptr_str as _);
        Some(s)
    }
}

fn current_user_sid_bytes() -> Option<Vec<u8>> {
    unsafe {
        let mut tok: HANDLE = ptr::null_mut();
        if OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &mut tok) == 0 {
            return None;
        }
        let mut needed = 0u32;
        GetTokenInformation(tok, TokenUser, ptr::null_mut(), 0, &mut needed);
        if needed == 0 {
            CloseHandle(tok);
            return None;
        }
        let mut buf = vec![0u64; needed.div_ceil(8).max(1) as usize];
        let ok = GetTokenInformation(tok, TokenUser, buf.as_mut_ptr() as _, needed, &mut needed);
        CloseHandle(tok);
        if ok == 0 {
            return None;
        }
        let tu = &*(buf.as_ptr() as *const TOKEN_USER);
        if tu.User.Sid.is_null() {
            return None;
        }
        let sid_len = windows_sys::Win32::Security::GetLengthSid(tu.User.Sid) as usize;
        Some(std::slice::from_raw_parts(tu.User.Sid as *const u8, sid_len).to_vec())
    }
}

fn well_known_sid(kind: i32) -> Option<Vec<u8>> {
    let mut size = 68u32;
    let mut buf = vec![0u8; size as usize];
    unsafe {
        if CreateWellKnownSid(kind, ptr::null_mut(), buf.as_mut_ptr() as PSID, &mut size) != 0 {
            buf.truncate(size as usize);
            Some(buf)
        } else {
            None
        }
    }
}

pub fn restrict_file_user(path: &Path) -> Result<(), String> {
    let user = current_user_sid_bytes().ok_or("读取当前用户 SID 失败")?;
    let sys = well_known_sid(WinLocalSystemSid).ok_or("创建 SYSTEM SID 失败")?;
    let adm = well_known_sid(WinBuiltinAdministratorsSid).ok_or("创建 Administrators SID 失败")?;
    apply_dacl(path, &[(user, true), (sys, false), (adm, false)])
}

pub fn restrict_file_service_only(path: &Path) -> Result<(), String> {
    let sys = well_known_sid(WinLocalSystemSid).ok_or("创建 SYSTEM SID 失败")?;
    let adm = well_known_sid(WinBuiltinAdministratorsSid).ok_or("创建 Administrators SID 失败")?;
    apply_dacl(path, &[(sys, false), (adm, false)])
}

pub fn restrict_file_service_ipc(path: &Path, owner_sid: Option<&str>) -> Result<(), String> {
    let sys = well_known_sid(WinLocalSystemSid).ok_or("创建 SYSTEM SID 失败")?;
    let adm = well_known_sid(WinBuiltinAdministratorsSid).ok_or("创建 Administrators SID 失败")?;
    let mut sids = vec![(sys, false), (adm, false)];
    if let Some(sid_str) = owner_sid.filter(|s| !s.trim().is_empty()) {
        let wide = to_wide(sid_str.trim());
        let mut raw: PSID = ptr::null_mut();
        unsafe {
            if ConvertStringSidToSidW(wide.as_ptr(), &mut raw) != 0 && !raw.is_null() {
                let len = windows_sys::Win32::Security::GetLengthSid(raw) as usize;
                let bytes = std::slice::from_raw_parts(raw as *const u8, len).to_vec();
                LocalFree(raw as _);
                sids.push((bytes, true));
            } else {
                return Err(format!("无效的所有者 SID：{sid_str}"));
            }
        }
    }
    apply_dacl(path, &sids)
}

fn apply_dacl(path: &Path, sids: &[(Vec<u8>, bool)]) -> Result<(), String> {
    let mut entries: Vec<EXPLICIT_ACCESS_W> = sids
        .iter()
        .map(|(sid, is_user)| EXPLICIT_ACCESS_W {
            grfAccessPermissions: GENERIC_ALL,
            grfAccessMode: GRANT_ACCESS,
            grfInheritance: 0, // NO_INHERITANCE
            Trustee: TRUSTEE_W {
                pMultipleTrustee: ptr::null_mut(),
                MultipleTrusteeOperation: 0,
                TrusteeForm: TRUSTEE_IS_SID,
                TrusteeType: if *is_user {
                    TRUSTEE_IS_USER
                } else {
                    TRUSTEE_IS_WELL_KNOWN_GROUP
                },
                ptstrName: sid.as_ptr() as _,
            },
        })
        .collect();
    let mut acl: *mut ACL = ptr::null_mut();
    unsafe {
        let rc = SetEntriesInAclW(entries.len() as u32, entries.as_mut_ptr(), ptr::null_mut(), &mut acl);
        if rc != 0 {
            return Err(format!("SetEntriesInAclW 失败: {rc}"));
        }
        let wide = to_wide(&path.to_string_lossy());
        let rc2 = SetNamedSecurityInfoW(
            wide.as_ptr(),
            SE_FILE_OBJECT,
            DACL_SECURITY_INFORMATION | PROTECTED_DACL_SECURITY_INFORMATION,
            ptr::null_mut(),
            ptr::null_mut(),
            acl,
            ptr::null_mut(),
        );
        LocalFree(acl as _);
        if rc2 != 0 {
            return Err(format!("SetNamedSecurityInfoW 失败: {rc2}"));
        }
    }
    Ok(())
}
