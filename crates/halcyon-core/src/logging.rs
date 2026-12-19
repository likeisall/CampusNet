use std::collections::VecDeque;
use std::fs::{self, OpenOptions};
use std::io::Write;
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::mpsc::{self, Receiver, SyncSender};
use std::sync::Mutex;

use crate::util::{format_local_datetime, now_unix_secs, sanitize_secrets};

const MAX_RING_LINES: usize = 1000;
const MAX_FILE_BYTES: u64 = 512 * 1024;

struct Inner {
    ring: VecDeque<String>,
    dir_ok: bool,
    subs: Vec<(u64, SyncSender<String>)>,
    next_id: u64,
}

pub struct Logger {
    path: Option<PathBuf>,
    console: AtomicBool,
    inner: Mutex<Inner>,
}

impl Logger {
    pub fn new(path: Option<PathBuf>) -> Self {
        Self {
            path,
            console: AtomicBool::new(false),
            inner: Mutex::new(Inner {
                ring: VecDeque::with_capacity(128),
                dir_ok: false,
                subs: Vec::new(),
                next_id: 1,
            }),
        }
    }

    pub fn path(&self) -> Option<&Path> {
        self.path.as_deref()
    }

    pub fn set_console(&self, enabled: bool) {
        self.console.store(enabled, Ordering::Relaxed);
    }

    pub fn info(&self, msg: impl AsRef<str>) {
        self.write("INFO ", msg.as_ref());
    }
    pub fn ok(&self, msg: impl AsRef<str>) {
        self.write("OK   ", msg.as_ref());
    }
    pub fn warn(&self, msg: impl AsRef<str>) {
        self.write("WARN ", msg.as_ref());
    }
    pub fn error(&self, msg: impl AsRef<str>) {
        self.write("ERROR", msg.as_ref());
    }

    fn write(&self, level: &str, msg: &str) {
        let safe = sanitize_secrets(msg).replace(['\r', '\n'], " ");
        let ts = format_local_datetime(now_unix_secs());
        let line = format!("{ts} [{level}] {safe}");

        if let Ok(mut g) = self.inner.lock() {
            g.ring.push_back(line.clone());
            while g.ring.len() > MAX_RING_LINES {
                g.ring.pop_front();
            }
            self.append_file_locked(&mut g, &line);
            g.subs.retain(|(_, tx)| {
                !matches!(tx.try_send(line.clone()), Err(mpsc::TrySendError::Disconnected(_)))
            });
        }

        if self.console.load(Ordering::Relaxed) {
            let _ = writeln!(std::io::stderr(), "{line}");
        }
    }

    fn append_file_locked(&self, g: &mut Inner, line: &str) {
        let Some(ref path) = self.path else { return };
        if !g.dir_ok {
            if let Some(dir) = path.parent() {
                if !dir.as_os_str().is_empty() && fs::create_dir_all(dir).is_err() {
                    return;
                }
            }
            g.dir_ok = true;
        }
        if let Ok(meta) = fs::metadata(path) {
            if meta.len() > MAX_FILE_BYTES {
                let mut bak = path.as_os_str().to_os_string();
                bak.push(".1");
                let bak_path = PathBuf::from(bak);
                let mut tmp_bak = path.as_os_str().to_os_string();
                tmp_bak.push(".rot.tmp");
                let tmp_bak_path = PathBuf::from(tmp_bak);
                // Move current log aside before touching `.1` so a locked rename never drops `.1`.
                let _ = fs::remove_file(&tmp_bak_path);
                if fs::rename(path, &tmp_bak_path).is_ok() {
                    let _ = fs::remove_file(&bak_path);
                    if fs::rename(&tmp_bak_path, &bak_path).is_err() {
                        let _ = fs::rename(&tmp_bak_path, path);
                    }
                }
            }
        }
        match OpenOptions::new().create(true).append(true).open(path) {
            Ok(mut f) => {
                let _ = writeln!(f, "{line}");
            }
            Err(_) => {
                g.dir_ok = false;
            }
        }
    }

    pub fn tail(&self, count: usize) -> Vec<String> {
        if count == 0 {
            return Vec::new();
        }
        if let Ok(g) = self.inner.lock() {
            if !g.ring.is_empty() {
                let skip = g.ring.len().saturating_sub(count);
                return g.ring.iter().skip(skip).cloned().collect();
            }
        }
        let Some(ref path) = self.path else {
            return Vec::new();
        };
        let Ok(bytes) = fs::read(path) else {
            return Vec::new();
        };
        let raw = crate::util::decode_utf8_or_gbk(&bytes);
        let lines: Vec<String> = raw.lines().map(sanitize_secrets).collect();
        let skip = lines.len().saturating_sub(count);
        lines.into_iter().skip(skip).collect()
    }

    pub fn subscribe(&self) -> (u64, Receiver<String>) {
        let (tx, rx) = mpsc::sync_channel(64);
        let mut g = self.inner.lock().unwrap();
        let id = g.next_id;
        g.next_id += 1;
        g.subs.push((id, tx));
        (id, rx)
    }

    pub fn unsubscribe(&self, id: u64) {
        if let Ok(mut g) = self.inner.lock() {
            g.subs.retain(|(sid, _)| *sid != id);
        }
    }
}
