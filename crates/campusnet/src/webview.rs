#![cfg(windows)]

use std::fs;
use std::path::Path;
use std::time::{Duration, Instant};

use campusnet_core::ipc::{IpcClient, IpcInfo};
use tao::dpi::{LogicalSize, PhysicalPosition, PhysicalSize};
use tao::event::{Event, WindowEvent};
use tao::event_loop::{ControlFlow, EventLoopBuilder};
use tao::platform::windows::{WindowBuilderExtWindows, WindowExtWindows};
use tao::window::{Icon, Window, WindowBuilder};
use windows_sys::Win32::Foundation::{COLORREF, HWND, POINT};
use windows_sys::Win32::Graphics::Dwm::{
    DwmSetWindowAttribute, DWMWA_BORDER_COLOR, DWMWA_CAPTION_COLOR,
    DWMWA_USE_IMMERSIVE_DARK_MODE, DWMWA_WINDOW_CORNER_PREFERENCE, DWMWCP_ROUND,
};
use windows_sys::Win32::Graphics::Gdi::{GetMonitorInfoW, MonitorFromPoint, MONITORINFO, MONITOR_DEFAULTTONEAREST};
use windows_sys::Win32::UI::HiDpi::GetDpiForWindow;
use windows_sys::Win32::UI::WindowsAndMessaging::{
    GetCursorPos, SetForegroundWindow, SetWindowLongW, SetWindowPos, GetWindowLongW,
    GWL_EXSTYLE, HWND_TOPMOST, SWP_NOACTIVATE, SWP_NOSIZE, SWP_NOMOVE, SWP_NOZORDER,
    SWP_FRAMECHANGED, WS_EX_TOOLWINDOW,
};
use wry::{WebContext, WebViewBuilder};

use crate::assets::icons;
use crate::assets::APP_ICO;
use crate::platform::security;

const PANEL_LOGICAL_W: f64 = 328.0;
const PANEL_MIN_H: f64 = 180.0;
const PANEL_MAX_H: f64 = 560.0;
const MAIN_LOGICAL_W: f64 = 680.0;
const MAIN_LOGICAL_H: f64 = 620.0;

#[derive(Debug, Clone)]
enum WinCmd {
    Ready,
    ResizePanel(f64),
    SetTheme(String),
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
        .with_title(if is_panel { "CampusNet Panel" } else { "CampusNet" })
        .with_visible(false) // show only after first frame renders (zero white/black flash)
        .with_resizable(!is_panel)
        .with_decorations(!is_panel)
        .with_always_on_top(is_panel);

    if is_panel {
        wb = wb
            .with_inner_size(LogicalSize::new(PANEL_LOGICAL_W, 290.0))
            .with_skip_taskbar(true);
    } else {
        wb = wb
            .with_inner_size(LogicalSize::new(MAIN_LOGICAL_W, MAIN_LOGICAL_H))
            .with_min_inner_size(LogicalSize::new(520.0, 440.0));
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
    apply_dwm_style(hwnd, is_panel, dark);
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
    let allowed_port = ipc.port;

    let _webview = match WebViewBuilder::with_web_context(&mut web_ctx)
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
                    let _ = proxy_ipc.send_event(WinCmd::ResizePanel(h.clamp(PANEL_MIN_H, PANEL_MAX_H)));
                }
            } else if let Some(rest) = body.strip_prefix("theme:") {
                let _ = proxy_ipc.send_event(WinCmd::SetTheme(rest.trim().to_string()));
            }
        })
        .build(&window)
    {
        Ok(wv) => wv,
        Err(_) => {
            // Graceful fallback to default browser if WebView2 creation fails.
            if !is_panel {
                let _ = security::open_url(&url);
            }
            return;
        }
    };

    // Safety fallback: show window after 800ms even if ready message was somehow delayed
    // (Run 1 with empty WebView2 UDF takes ~510-540ms to reach ready).
    let started = Instant::now();
    let mut shown = false;
    let mut shown_at: Option<Instant> = None;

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
                let d = resolve_dark(&t);
                apply_dwm_style(hwnd, is_panel, d);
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

fn bg_rgba(is_panel: bool, dark: bool) -> (u8, u8, u8, u8) {
    if dark {
        (0x1A, 0x1A, 0x1E, 255)
    } else if is_panel {
        (0xF2, 0xF2, 0xF5, 255)
    } else {
        (0xF4, 0xF4, 0xF6, 255)
    }
}

fn colorref(r: u8, g: u8, b: u8) -> COLORREF {
    (r as u32) | ((g as u32) << 8) | ((b as u32) << 16)
}

fn apply_dwm_style(hwnd: HWND, is_panel: bool, dark: bool) {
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
            colorref(0xF4, 0xF4, 0xF6)
        };
        let _ = DwmSetWindowAttribute(hwnd, DWMWA_CAPTION_COLOR as u32, &cap as *const _ as _, 4);
        if is_panel {
            let corner: u32 = DWMWCP_ROUND as u32;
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
            let x = mi.rcWork.left + (mi.rcWork.right - mi.rcWork.left - pw) / 2;
            let y = mi.rcWork.top + (mi.rcWork.bottom - mi.rcWork.top - ph) / 2;
            window.set_outer_position(PhysicalPosition::new(x, y));
        }
    }
}

fn cursor_pos() -> (i32, i32) {
    let mut pt = POINT { x: 0, y: 0 };
    unsafe { GetCursorPos(&mut pt) };
    (pt.x, pt.y)
}
