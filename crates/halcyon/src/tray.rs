#![cfg(windows)]

use std::sync::mpsc::Receiver;
use std::sync::{Arc, Mutex};
use std::time::{Duration, Instant};

use halcyon_core::engine::EngineStatus;
use tao::event::{Event, StartCause};
use tao::event_loop::{ControlFlow, EventLoopBuilder, EventLoopProxy};
use tray_icon::menu::{Menu, MenuEvent, MenuItem, PredefinedMenuItem};
use tray_icon::{Icon, MouseButton, MouseButtonState, TrayIcon, TrayIconBuilder, TrayIconEvent};
use windows_sys::Win32::Foundation::POINT;
use windows_sys::Win32::UI::WindowsAndMessaging::GetCursorPos;

use crate::assets::icons;
use crate::platform::{security, sysmon};

#[derive(Debug, Clone)]
pub enum TrayUpdate {
    Status(Box<EngineStatus>),
    ThemeChanged,
    Quit,
}

#[derive(Clone)]
pub struct TrayCallbacks {
    pub on_toggle_panel: Arc<dyn Fn(i32, i32) + Send + Sync>,
    pub on_open_ui: Arc<dyn Fn() + Send + Sync>,
    pub on_login: Arc<dyn Fn(bool) + Send + Sync>,
    pub on_logout: Arc<dyn Fn() + Send + Sync>,
    pub on_quit: Arc<dyn Fn() + Send + Sync>,
}

/// Runs the event-driven Windows system tray on the current thread (zero polling!).
/// Left-click opens/toggles the Magpie-style Mini floating panel near the tray icon;
/// right-click shows a minimal fallback context menu.
pub fn run_tray(
    initial: EngineStatus,
    rx: Receiver<TrayUpdate>,
    cb: TrayCallbacks,
    on_ready: impl FnOnce(bool) + Send + 'static,
) {
    let event_loop = EventLoopBuilder::<TrayUpdate>::with_user_event().build();
    let proxy: EventLoopProxy<TrayUpdate> = event_loop.create_proxy();

    let proxy_rx = proxy.clone();
    std::thread::Builder::new()
        .name("tray-bridge".into())
        .spawn(move || {
            for msg in rx {
                let is_quit = matches!(msg, TrayUpdate::Quit);
                let _ = proxy_rx.send_event(msg);
                if is_quit {
                    break;
                }
            }
        })
        .ok();

    let proxy_theme = proxy.clone();
    sysmon::start_taskbar_theme_watcher(move || {
        let _ = proxy_theme.send_event(TrayUpdate::ThemeChanged);
    });

    let mut tray_holder: Option<TrayIcon> = None;
    let status_item = MenuItem::new(format_status_label(&initial), false, None);
    let m_login = MenuItem::new(
        if initial.state == "online" { "重新检测" } else { "立即登录" },
        true,
        None,
    );
    let m_logout = MenuItem::new("下线并暂停", !initial.paused, None);
    let m_open = MenuItem::new("打开主窗口", true, None);
    let m_quit = MenuItem::new("退出", true, None);

    let id_login = m_login.id().clone();
    let id_logout = m_logout.id().clone();
    let id_open = m_open.id().clone();
    let id_quit = m_quit.id().clone();

    let menu = Menu::new();
    let _ = menu.append(&status_item);
    let _ = menu.append(&PredefinedMenuItem::separator());
    let _ = menu.append(&m_login);
    let _ = menu.append(&m_logout);
    let _ = menu.append(&PredefinedMenuItem::separator());
    let _ = menu.append(&m_open);
    let _ = menu.append(&PredefinedMenuItem::separator());
    let _ = menu.append(&m_quit);

    let last_state = Arc::new(Mutex::new((initial.state.clone(), security::is_light_taskbar())));
    let last_click = Arc::new(Mutex::new(Instant::now() - Duration::from_secs(5)));
    let mut ready_cb = Some(on_ready);

    // Note: tray_icon / muda deliver clicks via global channels; wake the event loop cleanly
    // when a click arrives so `ControlFlow::Wait` stays completely asleep at idle!
    let proxy_wake1 = proxy.clone();
    let cb_menu = cb.clone();
    let id_l = id_login.clone();
    let id_o = id_logout.clone();
    let id_u = id_open.clone();
    let id_q = id_quit.clone();
    MenuEvent::set_event_handler(Some(move |ev: MenuEvent| {
        if ev.id == id_l {
            (cb_menu.on_login)(false);
        } else if ev.id == id_o {
            (cb_menu.on_logout)();
        } else if ev.id == id_u {
            (cb_menu.on_open_ui)();
        } else if ev.id == id_q {
            (cb_menu.on_quit)();
            let _ = proxy_wake1.send_event(TrayUpdate::Quit);
        }
    }));

    let cb_tray = cb.clone();
    let click_gate = last_click.clone();
    TrayIconEvent::set_event_handler(Some(move |ev: TrayIconEvent| {
        if let TrayIconEvent::Click {
            button: MouseButton::Left,
            button_state: MouseButtonState::Up,
            position,
            rect,
            ..
        } = ev
        {
            let mut prev = click_gate.lock().unwrap();
            if prev.elapsed() < Duration::from_millis(220) {
                return;
            }
            *prev = Instant::now();
            drop(prev);

            let (ax, ay) = if rect.size.width > 0 && rect.size.height > 0 {
                (
                    rect.position.x as i32 + (rect.size.width as i32) / 2,
                    rect.position.y as i32,
                )
            } else if position.x != 0.0 || position.y != 0.0 {
                (position.x as i32, position.y as i32)
            } else {
                cursor_pos()
            };
            (cb_tray.on_toggle_panel)(ax, ay);
        }
    }));

    event_loop.run(move |event, _, control_flow| {
        *control_flow = ControlFlow::Wait;
        match event {
            Event::NewEvents(StartCause::Init) => {
                let light = security::is_light_taskbar();
                let icon = make_icon(&initial.state, light);
                let mut builder = TrayIconBuilder::new()
                    .with_menu(Box::new(menu.clone()))
                    .with_menu_on_left_click(false)
                    .with_tooltip(format_tooltip(&initial));
                if let Some(ic) = icon {
                    builder = builder.with_icon(ic);
                }
                match builder.build() {
                    Ok(t) => {
                        tray_holder = Some(t);
                        if let Some(f) = ready_cb.take() {
                            f(true);
                        }
                    }
                    Err(_) => {
                        if let Some(f) = ready_cb.take() {
                            f(false);
                        }
                    }
                }
            }
            Event::UserEvent(TrayUpdate::Status(st)) => {
                let light = security::is_light_taskbar();
                let icon_changed = {
                    let mut g = last_state.lock().unwrap();
                    let changed = g.0 != st.state || g.1 != light;
                    g.0 = st.state.clone();
                    g.1 = light;
                    changed
                };
                status_item.set_text(format_status_label(&st));
                m_login.set_text(if st.state == "online" { "重新检测" } else { "立即登录" });
                m_logout.set_enabled(!st.paused);
                if let Some(ref t) = tray_holder {
                    let _ = t.set_tooltip(Some(format_tooltip(&st)));
                    if icon_changed {
                        if let Some(ic) = make_icon(&st.state, light) {
                            let _ = t.set_icon(Some(ic));
                        }
                    }
                }
            }
            Event::UserEvent(TrayUpdate::ThemeChanged) => {
                let light = security::is_light_taskbar();
                let st = {
                    let mut g = last_state.lock().unwrap();
                    g.1 = light;
                    g.0.clone()
                };
                if let Some(ref t) = tray_holder {
                    if let Some(ic) = make_icon(&st, light) {
                        let _ = t.set_icon(Some(ic));
                    }
                }
            }
            Event::UserEvent(TrayUpdate::Quit) => {
                tray_holder.take();
                *control_flow = ControlFlow::Exit;
            }
            _ => {}
        }
    });
}

fn make_icon(state: &str, light_taskbar: bool) -> Option<Icon> {
    let bytes = icons::tray_ico_for(state, light_taskbar);
    let (rgba, w, h) = icons::ico_to_rgba(bytes, 32)?;
    Icon::from_rgba(rgba, w, h).ok()
}

fn format_status_label(st: &EngineStatus) -> String {
    if st.cooldown_sec > 0 {
        format!("状态：{}（{}s）", st.state_text, st.cooldown_sec)
    } else {
        format!("状态：{}", st.state_text)
    }
}

fn truncate_utf16(s: &str, max_units: usize) -> String {
    let mut out = String::new();
    let mut units = 0usize;
    for ch in s.chars() {
        let need = ch.len_utf16();
        if units + need > max_units {
            break;
        }
        out.push(ch);
        units += need;
    }
    out
}

fn format_tooltip(st: &EngineStatus) -> String {
    let raw = match st.state.as_str() {
        "online" => {
            if st.ip.is_empty() {
                format!("Halcyon · 在线（{}）", st.account_text)
            } else {
                format!("Halcyon · 在线（{}）{}", st.account_text, st.ip)
            }
        }
        "reconnecting" => format!("Halcyon · 正在重连（{}）", st.account_text),
        "paused" => "Halcyon · 已手动下线".to_string(),
        "failed" => {
            if st.cooldown_sec > 0 {
                format!("Halcyon · 登录失败（{} 秒后重试）", st.cooldown_sec)
            } else {
                "Halcyon · 登录失败".to_string()
            }
        }
        "nocampus" => "Halcyon · 不在校园网".to_string(),
        _ => "Halcyon · 启动中…".to_string(),
    };
    // Windows NOTIFYICONDATAW::szTip holds at most 127 UTF-16 code units (plus NUL).
    truncate_utf16(&raw, 127)
}

fn cursor_pos() -> (i32, i32) {
    let mut pt = POINT { x: 0, y: 0 };
    unsafe { GetCursorPos(&mut pt) };
    (pt.x, pt.y)
}
