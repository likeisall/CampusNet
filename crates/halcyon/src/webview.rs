#![cfg(windows)]

use std::ffi::c_void;
use std::fs;
use std::path::{Path, PathBuf};
use std::ptr;
use std::time::{Duration, Instant};

use halcyon_core::ipc::{IpcClient, IpcInfo};
use tao::dpi::{LogicalSize, PhysicalPosition, PhysicalSize};
use tao::event::{Event, WindowEvent};
use tao::event_loop::{ControlFlow, EventLoopBuilder};
use tao::platform::windows::{WindowBuilderExtWindows, WindowExtWindows};
use tao::window::{Icon, ResizeDirection, Window, WindowBuilder};
use windows_sys::core::{GUID, HRESULT};
use windows_sys::Win32::Foundation::{COLORREF, HWND, POINT, RPC_E_CHANGED_MODE, S_FALSE, S_OK};
use windows_sys::Win32::Graphics::Dwm::{
    DwmSetWindowAttribute, DWMWA_BORDER_COLOR, DWMWA_CAPTION_COLOR,
    DWMWA_USE_IMMERSIVE_DARK_MODE, DWMWA_WINDOW_CORNER_PREFERENCE, DWMWCP_DONOTROUND, DWMWCP_ROUND,
};
use windows_sys::Win32::Graphics::Gdi::{GetMonitorInfoW, MonitorFromPoint, MONITORINFO, MONITOR_DEFAULTTONEAREST};
use windows_sys::Win32::System::Com::{
    CoCreateInstance, CoInitializeEx, CoTaskMemFree, CoUninitialize, CLSCTX_INPROC_SERVER,
    COINIT_APARTMENTTHREADED, COINIT_DISABLE_OLE1DDE,
};
use windows_sys::Win32::UI::HiDpi::GetDpiForWindow;
use windows_sys::Win32::UI::Shell::{
    FileOpenDialog, FOS_FORCEFILESYSTEM, FOS_NOCHANGEDIR, FOS_PATHMUSTEXIST, FOS_PICKFOLDERS,
    SIGDN_FILESYSPATH,
};
use windows_sys::Win32::UI::WindowsAndMessaging::{
    GetCursorPos, SetForegroundWindow, SetWindowLongW, SetWindowPos, GetWindowLongW,
    GWL_EXSTYLE, HWND_TOPMOST, SWP_NOACTIVATE, SWP_NOSIZE, SWP_NOMOVE, SWP_NOZORDER,
    SWP_FRAMECHANGED, WS_EX_TOOLWINDOW,
};
use wry::{WebContext, WebViewBuilder};

use crate::assets::icons;
use crate::assets::APP_ICO;
use crate::platform::{self, notify, security};
use crate::runtime;

const PANEL_LOGICAL_W: f64 = 328.0;
const PANEL_MIN_H: f64 = 180.0;
const PANEL_MAX_H: f64 = 560.0;
const MAIN_LOGICAL_W: f64 = 800.0;
const MAIN_LOGICAL_H: f64 = 580.0;

#[derive(Debug, Clone)]
enum WinCmd {
    Ready,
    ResizePanel(f64),
    SetTheme(String),
    PickFolder { auto_import: bool, initial: String },
    WinDrag,
    WinResize(ResizeDirection),
    WinMinimize,
    WinMaximize,
    WinTogglePin,
    EvalJs(String),
    Close,
    OpenMain,
}

/// Runs the isolated UI child process (`panel` = Magpie-style borderless tray popover,
/// `ui` = full 4-tab window). Exits completely when closed so the daemon carries 0 UI RAM.
pub fn run_window(
    data_dir: &Path,
    ipc: &IpcInfo,
    is_panel: bool,
    anchor: Option<(i32, i32)>,
    initial_theme: &str,
) {
    let udf_dir = data_dir.join(".webview2");
    let _ = fs::create_dir_all(&udf_dir);

    let dark = resolve_dark(initial_theme);
    let bg = bg_rgba(is_panel, dark);
    let (ax, ay) = anchor.unwrap_or_else(cursor_pos);

    let event_loop = EventLoopBuilder::<WinCmd>::with_user_event().build();
    let proxy = event_loop.create_proxy();

    let mut wb = WindowBuilder::new()
        .with_title(if is_panel { "Halcyon Panel" } else { "Halcyon" })
        .with_visible(false) // show only after first frame renders (zero white/black flash)
        .with_resizable(!is_panel)
        .with_decorations(false)
        .with_undecorated_shadow(true)
        .with_always_on_top(is_panel);

    if is_panel {
        wb = wb
            .with_inner_size(LogicalSize::new(PANEL_LOGICAL_W, 290.0))
            .with_skip_taskbar(true);
    } else {
        wb = wb
            .with_inner_size(LogicalSize::new(MAIN_LOGICAL_W, MAIN_LOGICAL_H))
            .with_min_inner_size(LogicalSize::new(660.0, 460.0));
        if let Some((rgba, w, h)) = icons::ico_to_rgba(APP_ICO, 32) {
            if let Ok(ic) = Icon::from_rgba(rgba, w, h) {
                wb = wb.with_window_icon(Some(ic));
            }
        }
    }

    let window = match wb.build(&event_loop) {
        Ok(w) => w,
        Err(_) => return,
    };

    let hwnd = window.hwnd() as HWND;
    apply_dwm_style(hwnd, dark, false);
    if is_panel {
        apply_toolwindow(hwnd);
        position_panel(&window, hwnd, ax, ay, 290.0);
    } else {
        center_window(&window, hwnd);
    }

    let mode = if is_panel { "panel" } else { "window" };
    let url = format!("{}/?token={}&mode={mode}", ipc.base_url(), ipc.token);

    let mut web_ctx = WebContext::new(Some(udf_dir));
    let proxy_ipc = proxy.clone();
    let ipc_for_open = ipc.clone();
    let ipc_for_migrate = ipc.clone();
    let data_dir_for_ipc = data_dir.to_path_buf();
    let allowed_port = ipc.port;

    let webview = match WebViewBuilder::with_web_context(&mut web_ctx)
        .with_background_color(bg)
        .with_devtools(cfg!(debug_assertions))
        .with_url(&url)
        .with_navigation_handler(move |target| {
            // Only allow loopback daemon navigation inside WebView2.
            url::Url::parse(&target).is_ok_and(|u| {
                u.scheme() == "http"
                    && u.host_str() == Some("127.0.0.1")
                    && u.port() == Some(allowed_port)
            })
        })
        .with_ipc_handler(move |req| {
            let body = req.body().trim();
            if body == "ready" {
                let _ = proxy_ipc.send_event(WinCmd::Ready);
            } else if body == "close" {
                let _ = proxy_ipc.send_event(WinCmd::Close);
            } else if body == "open-main" {
                let c = IpcClient::new(ipc_for_open.clone());
                let _ = c.post_json("/api/open-ui", &serde_json::json!({}));
                let _ = proxy_ipc.send_event(WinCmd::OpenMain);
            } else if let Some(rest) = body.strip_prefix("resize:") {
                if let Ok(h) = rest.trim().parse::<f64>() {
                    if h.is_finite() {
                        let _ = proxy_ipc.send_event(WinCmd::ResizePanel(h.clamp(PANEL_MIN_H, PANEL_MAX_H)));
                    }
                }
            } else if let Some(rest) = body.strip_prefix("theme:") {
                let _ = proxy_ipc.send_event(WinCmd::SetTheme(rest.trim().to_string()));
            } else if body == "win-drag" {
                let _ = proxy_ipc.send_event(WinCmd::WinDrag);
            } else if let Some(dir_str) = body.strip_prefix("win-resize:") {
                if let Some(dir) = parse_resize_dir(dir_str.trim()) {
                    let _ = proxy_ipc.send_event(WinCmd::WinResize(dir));
                }
            } else if body == "win-minimize" {
                let _ = proxy_ipc.send_event(WinCmd::WinMinimize);
            } else if body == "win-maximize" {
                let _ = proxy_ipc.send_event(WinCmd::WinMaximize);
            } else if body == "win-pin" {
                let _ = proxy_ipc.send_event(WinCmd::WinTogglePin);
            } else if let Some(rest) = body.strip_prefix("pick-folder:") {
                let (mode, initial) = rest.split_once(':').unwrap_or((rest, ""));
                let _ = proxy_ipc.send_event(WinCmd::PickFolder {
                    auto_import: mode.trim() == "import",
                    initial: initial.trim().to_string(),
                });
            } else if body == "notify-test" {
                let p = proxy_ipc.clone();
                let dir = data_dir_for_ipc.clone();
                let _ = std::thread::spawn(move || {
                    let payload = match notify::send_toast_now(
                        &dir,
                        "green",
                        "Halcyon · 测试通知",
                        "桌面通知工作正常。",
                    ) {
                        Ok(()) => serde_json::json!({ "ok": true }),
                        Err(e) => serde_json::json!({ "ok": false, "error": e }),
                    };
                    if let Ok(arg) = serde_json::to_string(&payload) {
                        let _ = p.send_event(WinCmd::EvalJs(format!(
                            "window.__cnNotifyResult && window.__cnNotifyResult({arg});"
                        )));
                    }
                });
            } else if let Some(dir_str) = body.strip_prefix("migrate-from:") {
                let from_dir = dir_str.trim().to_string();
                let p = proxy_ipc.clone();
                let ipc_c = ipc_for_migrate.clone();
                let _ = std::thread::spawn(move || {
                    let (accounts, accounts_warning) =
                        runtime::prepare_user_migrate_accounts(Path::new(&from_dir));
                    let req_body = serde_json::json!({
                        "from_dir": from_dir,
                        "accounts": accounts,
                        "accounts_warning": accounts_warning,
                    });
                    let payload = match IpcClient::new(ipc_c).post_json("/api/migrate", &req_body) {
                        Ok(v) => v,
                        Err(e) => serde_json::json!({ "ok": false, "error": e }),
                    };
                    if let Ok(arg) = serde_json::to_string(&payload) {
                        let _ = p.send_event(WinCmd::EvalJs(format!(
                            "window.__cnMigrateResult && window.__cnMigrateResult({arg});"
                        )));
                    }
                });
            } else if body == "autostart-query" {
                let exe = runtime::current_exe_path();
                let enabled = platform::autostart_is_installed(&exe);
                let payload = serde_json::json!({ "ok": true, "enabled": enabled, "silent": true });
                if let Ok(arg) = serde_json::to_string(&payload) {
                    let _ = proxy_ipc.send_event(WinCmd::EvalJs(format!(
                        "window.__cnAutostartResult && window.__cnAutostartResult({arg});"
                    )));
                }
            } else if let Some(flag) = body.strip_prefix("autostart-set:") {
                let want = flag.trim() == "1" || flag.trim().eq_ignore_ascii_case("true");
                let exe = runtime::current_exe_path();
                let payload = match platform::autostart_set(&exe, want) {
                    Ok(()) => serde_json::json!({
                        "ok": true,
                        "enabled": platform::autostart_is_installed(&exe),
                    }),
                    Err(e) => serde_json::json!({
                        "ok": false,
                        "enabled": platform::autostart_is_installed(&exe),
                        "error": e,
                    }),
                };
                if let Ok(arg) = serde_json::to_string(&payload) {
                    let _ = proxy_ipc.send_event(WinCmd::EvalJs(format!(
                        "window.__cnAutostartResult && window.__cnAutostartResult({arg});"
                    )));
                }
            }
        })
        .build(&window)
    {
        Ok(wv) => wv,
        Err(e) => {
            // Do not leak the IPC bearer token into an external browser URL/history.
            eprintln!("WebView2 初始化失败：{e}");
            return;
        }
    };

    let data_dir_owned = data_dir.to_path_buf();

    // Safety fallback: show window after 800ms even if ready message was somehow delayed
    // (Run 1 with empty WebView2 UDF takes ~510-540ms to reach ready).
    let started = Instant::now();
    let mut shown = false;
    let mut shown_at: Option<Instant> = None;
    let mut current_dark = dark;
    let mut pinned = false;
    let mut last_maximized = false;

    let proxy_fallback = proxy.clone();
    std::thread::spawn(move || {
        std::thread::sleep(Duration::from_millis(800));
        let _ = proxy_fallback.send_event(WinCmd::Ready);
    });

    let _ = started;
    event_loop.run(move |event, _, control_flow| {
        *control_flow = ControlFlow::Wait;
        match event {
            Event::UserEvent(WinCmd::Ready) => {
                if !shown {
                    shown = true;
                    shown_at = Some(Instant::now());
                    window.set_visible(true);
                    window.set_focus();
                    unsafe {
                        SetForegroundWindow(hwnd);
                        if is_panel {
                            SetWindowPos(hwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE);
                        }
                    }
                }
            }
            Event::UserEvent(WinCmd::ResizePanel(h)) if is_panel => {
                position_panel(&window, hwnd, ax, ay, h);
            }
            Event::UserEvent(WinCmd::SetTheme(t)) => {
                current_dark = resolve_dark(&t);
                apply_dwm_style(hwnd, current_dark, !is_panel && window.is_maximized());
            }
            Event::UserEvent(WinCmd::WinDrag) if !is_panel => {
                let _ = window.drag_window();
            }
            Event::UserEvent(WinCmd::WinResize(dir)) if !is_panel => {
                if !window.is_maximized() {
                    let _ = window.drag_resize_window(dir);
                }
            }
            Event::UserEvent(WinCmd::WinMinimize) if !is_panel => {
                window.set_minimized(true);
            }
            Event::UserEvent(WinCmd::WinMaximize) if !is_panel => {
                let next = !window.is_maximized();
                window.set_maximized(next);
                last_maximized = next;
                apply_dwm_style(hwnd, current_dark, next);
                let _ = webview.evaluate_script(&format!(
                    "window.__cnWinState && window.__cnWinState({{\"maximized\":{next},\"pinned\":{pinned}}});"
                ));
            }
            Event::UserEvent(WinCmd::WinTogglePin) if !is_panel => {
                pinned = !pinned;
                window.set_always_on_top(pinned);
                let _ = webview.evaluate_script(&format!(
                    "window.__cnWinState && window.__cnWinState({{\"maximized\":{},\"pinned\":{pinned}}});",
                    window.is_maximized()
                ));
            }
            Event::WindowEvent {
                event: WindowEvent::Resized(_),
                ..
            } if !is_panel => {
                let now_max = window.is_maximized();
                if now_max != last_maximized {
                    last_maximized = now_max;
                    apply_dwm_style(hwnd, current_dark, now_max);
                    let _ = webview.evaluate_script(&format!(
                        "window.__cnWinState && window.__cnWinState({{\"maximized\":{now_max},\"pinned\":{pinned}}});"
                    ));
                }
            }
            Event::UserEvent(WinCmd::PickFolder { auto_import, initial }) if !is_panel => {
                let init_dir = resolve_initial_folder(&initial, &data_dir_owned);
                let picked = pick_folder(hwnd, "选择旧版配置所在文件夹", init_dir.as_deref());
                let payload = serde_json::json!({
                    "path": picked,
                    "auto_import": auto_import,
                });
                if let Ok(js_arg) = serde_json::to_string(&payload) {
                    let _ = webview.evaluate_script(&format!(
                        "window.__cnFolderPicked && window.__cnFolderPicked({js_arg});"
                    ));
                }
            }
            Event::UserEvent(WinCmd::EvalJs(js)) => {
                let _ = webview.evaluate_script(&js);
            }
            Event::UserEvent(WinCmd::Close) | Event::UserEvent(WinCmd::OpenMain) => {
                *control_flow = ControlFlow::Exit;
            }
            Event::WindowEvent {
                event: WindowEvent::CloseRequested,
                ..
            } => {
                *control_flow = ControlFlow::Exit;
            }
            Event::WindowEvent {
                event: WindowEvent::Focused(false),
                ..
            } if is_panel => {
                // Ignore brief focus bounce immediately after appearing.
                if shown_at.is_some_and(|t| t.elapsed() > Duration::from_millis(180)) {
                    *control_flow = ControlFlow::Exit;
                }
            }
            _ => {}
        }
    });
}

fn resolve_dark(theme: &str) -> bool {
    match theme.trim().to_ascii_lowercase().as_str() {
        "dark" => true,
        "light" => false,
        _ => security::is_dark_apps(),
    }
}

fn parse_resize_dir(s: &str) -> Option<ResizeDirection> {
    match s {
        "n" | "north" => Some(ResizeDirection::North),
        "s" | "south" => Some(ResizeDirection::South),
        "e" | "east" => Some(ResizeDirection::East),
        "w" | "west" => Some(ResizeDirection::West),
        "ne" | "northeast" => Some(ResizeDirection::NorthEast),
        "nw" | "northwest" => Some(ResizeDirection::NorthWest),
        "se" | "southeast" => Some(ResizeDirection::SouthEast),
        "sw" | "southwest" => Some(ResizeDirection::SouthWest),
        _ => None,
    }
}

fn bg_rgba(is_panel: bool, dark: bool) -> (u8, u8, u8, u8) {
    if dark {
        (0x1A, 0x1A, 0x1E, 255)
    } else if is_panel {
        (0xF3, 0xF4, 0xF6, 255)
    } else {
        (0xF5, 0xF5, 0xF7, 255)
    }
}

fn colorref(r: u8, g: u8, b: u8) -> COLORREF {
    (r as u32) | ((g as u32) << 8) | ((b as u32) << 16)
}

fn apply_dwm_style(hwnd: HWND, dark: bool, maximized: bool) {
    unsafe {
        let dark_flag: u32 = if dark { 1 } else { 0 };
        let _ = DwmSetWindowAttribute(
            hwnd,
            DWMWA_USE_IMMERSIVE_DARK_MODE as u32,
            &dark_flag as *const _ as _,
            4,
        );
        let cap: COLORREF = if dark {
            colorref(0x1A, 0x1A, 0x1E)
        } else {
            colorref(0xF5, 0xF5, 0xF7)
        };
        let _ = DwmSetWindowAttribute(hwnd, DWMWA_CAPTION_COLOR as u32, &cap as *const _ as _, 4);
        let corner: u32 = if maximized {
            DWMWCP_DONOTROUND as u32
        } else {
            DWMWCP_ROUND as u32
        };
        let _ = DwmSetWindowAttribute(
            hwnd,
            DWMWA_WINDOW_CORNER_PREFERENCE as u32,
            &corner as *const _ as _,
            4,
        );
        let border: COLORREF = if dark {
            colorref(0x33, 0x33, 0x39)
        } else {
            colorref(0xDC, 0xDC, 0xE2)
        };
        let _ = DwmSetWindowAttribute(
            hwnd,
            DWMWA_BORDER_COLOR as u32,
            &border as *const _ as _,
            4,
        );
    }
}

fn apply_toolwindow(hwnd: HWND) {
    unsafe {
        let ex = GetWindowLongW(hwnd, GWL_EXSTYLE);
        SetWindowLongW(hwnd, GWL_EXSTYLE, ex | (WS_EX_TOOLWINDOW as i32));
        SetWindowPos(
            hwnd,
            std::ptr::null_mut(),
            0,
            0,
            0,
            0,
            SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_FRAMECHANGED,
        );
    }
}

fn dpi_scale(hwnd: HWND) -> f64 {
    let dpi = unsafe { GetDpiForWindow(hwnd) };
    if dpi >= 96 {
        dpi as f64 / 96.0
    } else {
        1.0
    }
}

fn position_panel(window: &Window, hwnd: HWND, ax: i32, ay: i32, logical_h: f64) {
    let scale = dpi_scale(hwnd);
    let pw = (PANEL_LOGICAL_W * scale).round() as i32;
    let ph = (logical_h * scale).round() as i32;
    let gap = (8.0 * scale).round() as i32;

    let mut mi: MONITORINFO = unsafe { std::mem::zeroed() };
    mi.cbSize = std::mem::size_of::<MONITORINFO>() as u32;
    let (wl, wt, wr, wb) = unsafe {
        let mon = MonitorFromPoint(POINT { x: ax, y: ay }, MONITOR_DEFAULTTONEAREST);
        if !mon.is_null() && GetMonitorInfoW(mon, &mut mi) != 0 {
            (mi.rcWork.left, mi.rcWork.top, mi.rcWork.right, mi.rcWork.bottom)
        } else {
            (0, 0, 1920, 1040)
        }
    };

    // Place horizontally centered on tray icon, clamped inside monitor work area.
    let mut x = ax - pw / 2;
    if x + pw > wr - gap {
        x = wr - gap - pw;
    }
    if x < wl + gap {
        x = wl + gap;
    }

    // Place above bottom taskbar, below top taskbar, or beside left/right taskbar.
    let mut y = if ay >= wb - 40 {
        wb - gap - ph
    } else if ay <= wt + 40 {
        wt + gap
    } else if ay + gap + ph <= wb {
        ay + gap
    } else {
        ay - gap - ph
    };
    if y + ph > wb - gap {
        y = wb - gap - ph;
    }
    if y < wt + gap {
        y = wt + gap;
    }

    window.set_inner_size(PhysicalSize::new(pw as u32, ph as u32));
    window.set_outer_position(PhysicalPosition::new(x, y));
}

fn center_window(window: &Window, hwnd: HWND) {
    let scale = dpi_scale(hwnd);
    let pw = (MAIN_LOGICAL_W * scale).round() as i32;
    let ph = (MAIN_LOGICAL_H * scale).round() as i32;
    let (cx, cy) = cursor_pos();
    let mut mi: MONITORINFO = unsafe { std::mem::zeroed() };
    mi.cbSize = std::mem::size_of::<MONITORINFO>() as u32;
    unsafe {
        let mon = MonitorFromPoint(POINT { x: cx, y: cy }, MONITOR_DEFAULTTONEAREST);
        if !mon.is_null() && GetMonitorInfoW(mon, &mut mi) != 0 {
            let mut x = mi.rcWork.left + (mi.rcWork.right - mi.rcWork.left - pw) / 2;
            let mut y = mi.rcWork.top + (mi.rcWork.bottom - mi.rcWork.top - ph) / 2;
            x = x.clamp(mi.rcWork.left, (mi.rcWork.right - pw).max(mi.rcWork.left));
            y = y.clamp(mi.rcWork.top, (mi.rcWork.bottom - ph).max(mi.rcWork.top));
            window.set_outer_position(PhysicalPosition::new(x, y));
        }
    }
}

fn cursor_pos() -> (i32, i32) {
    let mut pt = POINT { x: 0, y: 0 };
    unsafe { GetCursorPos(&mut pt) };
    (pt.x, pt.y)
}

fn resolve_initial_folder(initial: &str, data_dir: &Path) -> Option<PathBuf> {
    if !initial.is_empty() {
        let p = PathBuf::from(initial);
        if p.is_dir() {
            return Some(p);
        }
        if let Some(parent) = p.parent() {
            if parent.is_dir() {
                return Some(parent.to_path_buf());
            }
        }
    }
    data_dir.parent().filter(|p| p.is_dir()).map(Path::to_path_buf)
}

// ---- Native Windows modern folder picker (IFileOpenDialog + FOS_PICKFOLDERS) ----

const IID_IFILE_DIALOG: GUID = GUID::from_u128(0x42f85136_db7e_439c_85f1_e4075d135fc8);
const IID_ISHELL_ITEM: GUID = GUID::from_u128(0x43826d1e_e718_42ee_bc55_a1e261c37bfe);

#[link(name = "shell32")]
extern "system" {
    fn SHCreateItemFromParsingName(
        psz_path: *const u16,
        pbc: *mut c_void,
        riid: *const GUID,
        ppv: *mut *mut c_void,
    ) -> HRESULT;
}

#[repr(C)]
#[allow(dead_code, non_snake_case)]
struct IUnknownVtbl {
    QueryInterface: unsafe extern "system" fn(*mut c_void, *const GUID, *mut *mut c_void) -> HRESULT,
    AddRef: unsafe extern "system" fn(*mut c_void) -> u32,
    Release: unsafe extern "system" fn(*mut c_void) -> u32,
}

#[repr(C)]
#[allow(dead_code, non_snake_case)]
struct IFileDialogVtbl {
    base: IUnknownVtbl,
    Show: unsafe extern "system" fn(*mut c_void, HWND) -> HRESULT,
    SetFileTypes: usize,
    SetFileTypeIndex: usize,
    GetFileTypeIndex: usize,
    Advise: usize,
    Unadvise: usize,
    SetOptions: unsafe extern "system" fn(*mut c_void, u32) -> HRESULT,
    GetOptions: unsafe extern "system" fn(*mut c_void, *mut u32) -> HRESULT,
    SetDefaultFolder: unsafe extern "system" fn(*mut c_void, *mut c_void) -> HRESULT,
    SetFolder: unsafe extern "system" fn(*mut c_void, *mut c_void) -> HRESULT,
    GetFolder: usize,
    GetCurrentSelection: usize,
    SetFileName: usize,
    GetFileName: usize,
    SetTitle: unsafe extern "system" fn(*mut c_void, *const u16) -> HRESULT,
    SetOkButtonLabel: unsafe extern "system" fn(*mut c_void, *const u16) -> HRESULT,
    SetFileNameLabel: usize,
    GetResult: unsafe extern "system" fn(*mut c_void, *mut *mut c_void) -> HRESULT,
}

#[repr(C)]
#[allow(dead_code, non_snake_case)]
struct IShellItemVtbl {
    base: IUnknownVtbl,
    BindToHandler: usize,
    GetParent: usize,
    GetDisplayName: unsafe extern "system" fn(*mut c_void, i32, *mut *mut u16) -> HRESULT,
}

struct ComInitGuard(bool);
impl Drop for ComInitGuard {
    fn drop(&mut self) {
        if self.0 {
            unsafe { CoUninitialize() };
        }
    }
}

struct ComObj(*mut c_void);
impl ComObj {
    unsafe fn vtbl<T>(&self) -> &T {
        let ptr = *(self.0 as *const *const T);
        &*ptr
    }
}
impl Drop for ComObj {
    fn drop(&mut self) {
        if !self.0.is_null() {
            unsafe {
                let vtbl = *(self.0 as *const *const IUnknownVtbl);
                ((*vtbl).Release)(self.0);
            }
        }
    }
}

struct CoTaskMemStr(*mut u16);
impl Drop for CoTaskMemStr {
    fn drop(&mut self) {
        if !self.0.is_null() {
            unsafe { CoTaskMemFree(self.0 as *const c_void) };
        }
    }
}

fn pick_folder(owner: HWND, title: &str, initial_dir: Option<&Path>) -> Option<String> {
    unsafe {
        let hr_init = CoInitializeEx(
            ptr::null(),
            (COINIT_APARTMENTTHREADED | COINIT_DISABLE_OLE1DDE) as u32,
        );
        let should_uninit = if hr_init == S_OK || hr_init == S_FALSE {
            true
        } else if hr_init == RPC_E_CHANGED_MODE {
            false
        } else {
            return None;
        };
        let _com_guard = ComInitGuard(should_uninit);

        let mut dlg_raw: *mut c_void = ptr::null_mut();
        let hr = CoCreateInstance(
            &FileOpenDialog,
            ptr::null_mut(),
            CLSCTX_INPROC_SERVER,
            &IID_IFILE_DIALOG,
            &mut dlg_raw,
        );
        if hr < 0 || dlg_raw.is_null() {
            return None;
        }
        let dlg = ComObj(dlg_raw);
        let vtbl = dlg.vtbl::<IFileDialogVtbl>();

        let mut opts: u32 = 0;
        let _ = (vtbl.GetOptions)(dlg.0, &mut opts);
        let new_opts = opts
            | FOS_PICKFOLDERS
            | FOS_FORCEFILESYSTEM
            | FOS_PATHMUSTEXIST
            | FOS_NOCHANGEDIR;
        if (vtbl.SetOptions)(dlg.0, new_opts) < 0 {
            return None;
        }

        let w_title = security::to_wide(title);
        let _ = (vtbl.SetTitle)(dlg.0, w_title.as_ptr());
        let w_ok = security::to_wide("选择此文件夹");
        let _ = (vtbl.SetOkButtonLabel)(dlg.0, w_ok.as_ptr());

        if let Some(dir) = initial_dir {
            let w_dir = security::to_wide(&dir.to_string_lossy());
            let mut folder_raw: *mut c_void = ptr::null_mut();
            if SHCreateItemFromParsingName(
                w_dir.as_ptr(),
                ptr::null_mut(),
                &IID_ISHELL_ITEM,
                &mut folder_raw,
            ) >= 0
                && !folder_raw.is_null()
            {
                let folder = ComObj(folder_raw);
                let _ = (vtbl.SetFolder)(dlg.0, folder.0);
            }
        }

        if (vtbl.Show)(dlg.0, owner) < 0 {
            return None;
        }

        let mut item_raw: *mut c_void = ptr::null_mut();
        if (vtbl.GetResult)(dlg.0, &mut item_raw) < 0 || item_raw.is_null() {
            return None;
        }
        let item = ComObj(item_raw);
        let item_vtbl = item.vtbl::<IShellItemVtbl>();

        let mut path_ptr: *mut u16 = ptr::null_mut();
        if (item_vtbl.GetDisplayName)(item.0, SIGDN_FILESYSPATH, &mut path_ptr) < 0
            || path_ptr.is_null()
        {
            return None;
        }
        let _mem = CoTaskMemStr(path_ptr);

        let mut len = 0usize;
        while *path_ptr.add(len) != 0 {
            len += 1;
        }
        let slice = std::slice::from_raw_parts(path_ptr, len);
        let picked = String::from_utf16_lossy(slice).trim().to_string();
        if picked.is_empty() {
            None
        } else {
            Some(picked)
        }
    }
}
