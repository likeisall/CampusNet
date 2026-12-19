use std::net::{IpAddr, Ipv4Addr, TcpStream, ToSocketAddrs, UdpSocket};
use std::sync::{Arc, Mutex};
use std::time::Duration;

use crate::util::normalize_mac;

#[derive(Debug, Clone)]
pub struct LocalIface {
    pub name: String,
    pub description: String,
    pub ipv4: String,
    pub mac: String,
    pub is_virtual: bool,
}

pub trait NetInfoProvider: Send + Sync {
    fn list_ipv4(&self) -> Vec<LocalIface> {
        Vec::new()
    }
    fn default_gateways(&self) -> Vec<String> {
        Vec::new()
    }
    fn dns_suffixes(&self) -> Vec<String> {
        Vec::new()
    }
}

pub struct DefaultNetInfo;
impl NetInfoProvider for DefaultNetInfo {}

struct Cache {
    host: String,
    port: u16,
    manual_ip: String,
    manual_mac: String,
    cached_ip: String,
    cached_mac: String,
    generation: u64,
}

pub struct NetAddrResolver {
    provider: Arc<dyn NetInfoProvider>,
    state: Mutex<Cache>,
}

impl NetAddrResolver {
    pub fn new(
        host: String,
        port: u16,
        manual_ip: String,
        manual_mac: String,
        provider: Arc<dyn NetInfoProvider>,
    ) -> Self {
        Self {
            provider,
            state: Mutex::new(Cache {
                host,
                port,
                manual_ip,
                manual_mac,
                cached_ip: String::new(),
                cached_mac: String::new(),
                generation: 0,
            }),
        }
    }

    pub fn update(&self, host: String, port: u16, manual_ip: String, manual_mac: String) {
        let mut g = self.state.lock().unwrap();
        g.host = host;
        g.port = port;
        g.manual_ip = manual_ip;
        g.manual_mac = manual_mac;
        g.cached_ip.clear();
        g.cached_mac.clear();
        g.generation = g.generation.wrapping_add(1);
    }

    pub fn reset(&self) {
        let mut g = self.state.lock().unwrap();
        g.cached_ip.clear();
        g.cached_mac.clear();
        g.generation = g.generation.wrapping_add(1);
    }

    pub fn resolve(&self) -> Result<(String, String), String> {
        let (host, port, manual_ip, manual_mac, cached_ip, cached_mac, gen) = {
            let g = self.state.lock().unwrap();
            (
                g.host.clone(),
                g.port,
                g.manual_ip.clone(),
                g.manual_mac.clone(),
                g.cached_ip.clone(),
                g.cached_mac.clone(),
                g.generation,
            )
        };

        let ifaces = self.provider.list_ipv4();
        let mac_for = |ip: &str| -> String {
            if let Some(ifc) = ifaces.iter().find(|i| i.ipv4 == ip) {
                let m = normalize_mac(&ifc.mac);
                if m.len() == 12 {
                    return m;
                }
            }
            "000000000000".to_string()
        };

        if !manual_ip.trim().is_empty() {
            let ip = manual_ip.trim().to_string();
            let m = normalize_mac(&manual_mac);
            let mac = if m.len() == 12 { m } else { mac_for(&ip) };
            return Ok((ip, mac));
        }

        if !cached_ip.is_empty() && ifaces.iter().any(|i| i.ipv4 == cached_ip && !i.is_virtual) {
            return Ok((cached_ip, cached_mac));
        }
        if ifaces.is_empty() {
            self.reset();
        }

        // 1. Prefer physical adapter whose source route reaches the portal host.
        if let Some(ip) = probe_udp_route(&host, port) {
            if is_usable_ipv4(&ip) {
                let mac = mac_for(&ip);
                self.store_cache(gen, &ip, &mac);
                return Ok((ip, mac));
            }
        }

        // 2. Fallback: first non-virtual physical IPv4 (deprioritize ICS 192.168.137.x).
        let mut fallback_ics = None;
        for ifc in &ifaces {
            if ifc.is_virtual || !is_usable_ipv4(&ifc.ipv4) {
                continue;
            }
            if ifc.ipv4.starts_with("192.168.137.") {
                if fallback_ics.is_none() {
                    fallback_ics = Some(ifc.ipv4.clone());
                }
            } else {
                let mac = mac_for(&ifc.ipv4);
                self.store_cache(gen, &ifc.ipv4, &mac);
                return Ok((ifc.ipv4.clone(), mac));
            }
        }
        if let Some(ip) = fallback_ics {
            let mac = mac_for(&ip);
            self.store_cache(gen, &ip, &mac);
            return Ok((ip, mac));
        }

        // 3. Fallback: UDP route to generic private/public targets.
        for (h, p) in [("10.255.255.255", 1u16), ("8.8.8.8", 53)] {
            if let Some(ip) = probe_udp_route(h, p) {
                if is_usable_ipv4(&ip) {
                    let mac = mac_for(&ip);
                    self.store_cache(gen, &ip, &mac);
                    return Ok((ip, mac));
                }
            }
        }

        Err("未能探测到用于登录的本机地址（wlan_user_ip）".to_string())
    }

    fn store_cache(&self, gen: u64, ip: &str, mac: &str) {
        let mut g = self.state.lock().unwrap();
        if g.generation == gen && g.manual_ip.trim().is_empty() {
            g.cached_ip = ip.to_string();
            g.cached_mac = mac.to_string();
        }
    }
}

fn is_usable_ipv4(ip: &str) -> bool {
    match ip.parse::<Ipv4Addr>() {
        Ok(a) => !a.is_unspecified() && !a.is_loopback() && !a.is_link_local(),
        Err(_) => false,
    }
}

pub fn probe_udp_route(host: &str, port: u16) -> Option<String> {
    let h = host.trim().trim_matches(['[', ']']);
    if h.is_empty() {
        return None;
    }
    let p = if port == 0 { 80 } else { port };
    let sock = UdpSocket::bind("0.0.0.0:0").ok()?;
    let target = format!("{h}:{p}");
    sock.connect(&target).ok()?;
    match sock.local_addr().ok()?.ip() {
        IpAddr::V4(v4) if !v4.is_unspecified() => Some(v4.to_string()),
        _ => None,
    }
}

pub fn tcp_reachable(host: &str, port: u16, timeout: Duration) -> bool {
    let h = host.trim().trim_matches(['[', ']']);
    if h.is_empty() || port == 0 {
        return false;
    }
    let Ok(addrs) = (h, port).to_socket_addrs() else {
        return false;
    };
    for addr in addrs {
        if TcpStream::connect_timeout(&addr, timeout).is_ok() {
            return true;
        }
    }
    false
}
