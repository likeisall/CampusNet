use std::ptr;
use std::sync::{Arc, Condvar, Mutex, OnceLock};
use std::thread;
use std::time::{Duration, Instant};

use windows_sys::Win32::Foundation::{HANDLE, HWND, LPARAM, LRESULT, WPARAM};
use windows_sys::Win32::NetworkManagement::IpHelper::{
    MibAddInstance, MibDeleteInstance, NotifyUnicastIpAddressChange, MIB_NOTIFICATION_TYPE,
    MIB_UNICASTIPADDRESS_ROW,
};
use windows_sys::Win32::Networking::WinSock::AF_INET;
use windows_sys::Win32::System::LibraryLoader::GetModuleHandleW;
use windows_sys::Win32::System::Registry::{
    RegCloseKey, RegNotifyChangeKeyValue, RegOpenKeyExW, HKEY, HKEY_CURRENT_USER, KEY_NOTIFY,
    REG_NOTIFY_CHANGE_LAST_SET,
};
use windows_sys::Win32::UI::WindowsAndMessaging::{
    CreateWindowExW, DefWindowProcW, DispatchMessageW, GetMessageW, RegisterClassW,
    TranslateMessage, MSG, PBT_APMRESUMEAUTOMATIC, PBT_APMRESUMESUSPEND, WM_POWERBROADCAST,
    WNDCLASSW,
};

use super::security::to_wide;

struct Debouncer {
    state: Mutex<Option<(Instant, String)>>,
    cv: Condvar,
}

impl Debouncer {
    fn new<F: Fn(String) + Send + 'static>(cb: F) -> Arc<Self> {
        let d = Arc::new(Self {
            state: Mutex::new(None),
            cv: Condvar::new(),
        });
        let bg = d.clone();
        let _ = thread::Builder::new().name("sysmon-debounce".into()).spawn(move || {
            let mut g = bg.state.lock().unwrap();
            loop {
                let Some((when, _)) = g.as_ref() else {
                    g = bg.cv.wait(g).unwrap();
                    continue;
                };
                let now = Instant::now();
                if *when <= now {
                    let (_, reason) = g.take().unwrap();
                    drop(g);
                    cb(reason);
                    g = bg.state.lock().unwrap();
                } else {
                    let wait = *when - now;
                    let (ng, _) = bg.cv.wait_timeout(g, wait).unwrap();
                    g = ng;
                }
            }
        });
        d
    }

    fn schedule(&self, reason: &str, delay_ms: u64) {
        let mut g = self.state.lock().unwrap();
        *g = Some((Instant::now() + Duration::from_millis(delay_ms), reason.to_string()));
        self.cv.notify_one();
    }
}

static GLOBAL_DEBOUNCER: OnceLock<Arc<Debouncer>> = OnceLock::new();

unsafe extern "system" fn ip_change_cb(
    _ctx: *const core::ffi::c_void,
    row: *const MIB_UNICASTIPADDRESS_ROW,
    notif: MIB_NOTIFICATION_TYPE,
) {
    // Ignore DHCP lease/lifetime/DAD/metric metadata updates and initial notifications.
    if notif != MibAddInstance && notif != MibDeleteInstance {
        return;
    }
    if !row.is_null() {
        let r = &*row;
        if r.SkipAsSource != 0 {
            return;
        }
        if r.Address.si_family == AF_INET {
            let b = r.Address.Ipv4.sin_addr.S_un.S_un_b;
            // Ignore unspecified, loopback, APIPA, and Clash/TUN fake-ip (198.18.0.0/15).
            if b.s_b1 == 0
                || b.s_b1 == 127
                || (b.s_b1 == 169 && b.s_b2 == 254)
                || (b.s_b1 == 198 && (b.s_b2 == 18 || b.s_b2 == 19))
            {
                return;
            }
        }
    }
    if let Some(d) = GLOBAL_DEBOUNCER.get() {
        d.schedule("检测到网卡或 IP 变更", 2000);
    }
}

unsafe extern "system" fn power_wnd_proc(
    hwnd: HWND,
    msg: u32,
    wparam: WPARAM,
    lparam: LPARAM,
) -> LRESULT {
    if msg == WM_POWERBROADCAST {
        let p = wparam as u32;
        if p == PBT_APMRESUMEAUTOMATIC || p == PBT_APMRESUMESUSPEND {
            if let Some(d) = GLOBAL_DEBOUNCER.get() {
                d.schedule("检测到系统从休眠唤醒", 2500);
            }
        }
    }
    DefWindowProcW(hwnd, msg, wparam, lparam)
}

/// Starts event-driven listeners (zero polling) for IP address changes and system sleep resume.
pub fn start_network_and_power_watcher<F: Fn(String) + Send + 'static>(on_event: F) {
    let debouncer = Debouncer::new(on_event);
    let _ = GLOBAL_DEBOUNCER.set(debouncer);

    unsafe {
        let mut handle: HANDLE = ptr::null_mut();
        let _ = NotifyUnicastIpAddressChange(
            AF_INET,
            Some(ip_change_cb),
            ptr::null(),
            0, // do not invoke immediately at registration
            &mut handle,
        );
        // Keep handle alive for the lifetime of the daemon.
        let _ = handle;
    }

    // Hidden top-level window to receive WM_POWERBROADCAST (HWND_MESSAGE does not receive broadcasts).
    let _ = thread::Builder::new().name("power-watch".into()).spawn(|| unsafe {
        let class_name = to_wide("HalcyonPowerWatch");
        let hinst = GetModuleHandleW(ptr::null());
        let wc = WNDCLASSW {
            lpfnWndProc: Some(power_wnd_proc),
            hInstance: hinst,
            lpszClassName: class_name.as_ptr(),
            ..std::mem::zeroed()
        };
        RegisterClassW(&wc);
        let hwnd = CreateWindowExW(
            0,
            class_name.as_ptr(),
            ptr::null(),
            0,
            0,
            0,
            0,
            0,
            ptr::null_mut(),
            ptr::null_mut(),
            hinst,
            ptr::null(),
        );
        if hwnd.is_null() {
            return;
        }
        let mut msg: MSG = std::mem::zeroed();
        while GetMessageW(&mut msg, ptr::null_mut(), 0, 0) > 0 {
            TranslateMessage(&msg);
            DispatchMessageW(&msg);
        }
    });
}

/// Watches `HKCU\...\Personalize` via `RegNotifyChangeKeyValue` (zero polling) so tray icon
/// adapts immediately when Windows taskbar switches between light and dark theme.
pub fn start_taskbar_theme_watcher<F: Fn() + Send + 'static>(on_change: F) {
    let _ = thread::Builder::new().name("theme-watch".into()).spawn(move || unsafe {
        let subkey = to_wide(r"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
        let mut hkey: HKEY = ptr::null_mut();
        if RegOpenKeyExW(HKEY_CURRENT_USER, subkey.as_ptr(), 0, KEY_NOTIFY, &mut hkey) != 0 {
            return;
        }
        loop {
            let rc = RegNotifyChangeKeyValue(hkey, 0, REG_NOTIFY_CHANGE_LAST_SET, ptr::null_mut(), 0);
            if rc != 0 {
                break;
            }
            on_change();
        }
        RegCloseKey(hkey);
    });
}
