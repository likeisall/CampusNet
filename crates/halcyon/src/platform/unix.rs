use std::fs;
use std::os::unix::fs::PermissionsExt;
use std::path::Path;
use std::process::Command;

use halcyon_core::traffic::{is_virtual_adapter, CounterReader, CounterSample};

pub fn chmod_600(path: &Path) {
    let _ = fs::set_permissions(path, fs::Permissions::from_mode(0o600));
}

pub fn open_url(url: &str) -> Result<(), String> {
    let trimmed = url.trim();
    if !(halcyon_core::util::starts_with_ascii_ci(trimmed, "http://")
        || halcyon_core::util::starts_with_ascii_ci(trimmed, "https://"))
    {
        return Err("仅允许打开 http:// 或 https:// 链接".to_string());
    }
    let cmd = if cfg!(target_os = "macos") { "open" } else { "xdg-open" };
    let mut c = Command::new(cmd);
    if !cfg!(target_os = "macos") {
        c.arg("--");
    }
    c.arg(trimmed).spawn().map_err(|e| e.to_string())?;
    Ok(())
}

pub struct LinuxCounterReader;

impl CounterReader for LinuxCounterReader {
    fn read(&self, _preferred_ip: Option<&str>) -> Option<CounterSample> {
        let txt = fs::read_to_string("/proc/net/dev").ok()?;
        let mut best: Option<CounterSample> = None;
        let mut best_total = 0u64;
        for line in txt.lines().skip(2) {
            let Some((iface, rest)) = line.split_once(':') else { continue };
            let name = iface.trim();
            if name == "lo" || is_virtual_adapter(name, "") {
                continue;
            }
            let nums: Vec<&str> = rest.split_whitespace().collect();
            if nums.len() < 9 {
                continue;
            }
            let rx = nums[0].parse::<u64>().unwrap_or(0);
            let tx = nums[8].parse::<u64>().unwrap_or(0);
            let tot = rx.saturating_add(tx);
            if best.is_none() || tot > best_total {
                best_total = tot;
                best = Some(CounterSample {
                    id: name.to_string(),
                    name: name.to_string(),
                    rx_bytes: rx,
                    tx_bytes: tx,
                });
            }
        }
        best
    }
}
