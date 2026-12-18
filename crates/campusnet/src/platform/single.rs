use std::ptr;
use std::thread;

use windows_sys::Win32::Foundation::{CloseHandle, GetLastError, ERROR_ALREADY_EXISTS, HANDLE};
use windows_sys::Win32::System::Threading::{
    CreateEventW, CreateMutexW, OpenEventW, SetEvent, WaitForSingleObject, EVENT_MODIFY_STATE,
    INFINITE,
};

use super::security::to_wide;

const MUTEX_NAME: &str = r"Local\CampusNet-v3-Daemon";
const SHOW_EVENT_NAME: &str = r"Local\CampusNet-v3-ShowUI";

pub struct SingleInstance {
    mutex: HANDLE,
}

unsafe impl Send for SingleInstance {}
unsafe impl Sync for SingleInstance {}

impl Drop for SingleInstance {
    fn drop(&mut self) {
        if !self.mutex.is_null() {
            unsafe { CloseHandle(self.mutex) };
        }
    }
}

/// Attempts to acquire the single-instance mutex. Returns `None` if another instance holds it.
pub fn acquire() -> Option<SingleInstance> {
    let name = to_wide(MUTEX_NAME);
    unsafe {
        let h = CreateMutexW(ptr::null(), 0, name.as_ptr());
        if h.is_null() {
            // If OS mutex creation failed unexpectedly, fail open so networking still works.
            return Some(SingleInstance { mutex: ptr::null_mut() });
        }
        if GetLastError() == ERROR_ALREADY_EXISTS {
            CloseHandle(h);
            return None;
        }
        Some(SingleInstance { mutex: h })
    }
}

/// Signals an already-running daemon instance to open its main UI window.
pub fn signal_show_ui() -> bool {
    let name = to_wide(SHOW_EVENT_NAME);
    unsafe {
        let h = OpenEventW(EVENT_MODIFY_STATE, 0, name.as_ptr());
        if h.is_null() {
            return false;
        }
        let ok = SetEvent(h) != 0;
        CloseHandle(h);
        ok
    }
}

/// Spawns a blocking waiter thread (zero CPU polling) that invokes `on_show` whenever signaled.
pub fn spawn_show_ui_watcher<F: Fn() + Send + 'static>(on_show: F) {
    let name = to_wide(SHOW_EVENT_NAME);
    let h = unsafe { CreateEventW(ptr::null(), 0, 0, name.as_ptr()) };
    if h.is_null() {
        return;
    }
    let raw = h as usize;
    let _ = thread::Builder::new().name("show-ui-wait".into()).spawn(move || {
        let handle = raw as HANDLE;
        loop {
            let r = unsafe { WaitForSingleObject(handle, INFINITE) };
            if r != 0 {
                break;
            }
            on_show();
        }
    });
}
