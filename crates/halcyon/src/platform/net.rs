use std::collections::HashSet;
use std::net::Ipv4Addr;
use std::ptr;

use halcyon_core::netaddr::{LocalIface, NetInfoProvider};
use halcyon_core::traffic::{is_virtual_adapter, CounterReader, CounterSample};
use windows_sys::Win32::Foundation::ERROR_BUFFER_OVERFLOW;
use windows_sys::Win32::NetworkManagement::IpHelper::{
    FreeMibTable, GetAdaptersAddresses, GetIfTable2, GAA_FLAG_INCLUDE_GATEWAYS,
    GAA_FLAG_SKIP_ANYCAST, GAA_FLAG_SKIP_MULTICAST, IF_TYPE_SOFTWARE_LOOPBACK, IF_TYPE_TUNNEL,
    IP_ADAPTER_ADDRESSES_LH, MIB_IF_TABLE2,
};
use windows_sys::Win32::NetworkManagement::Ndis::IfOperStatusUp;
use windows_sys::Win32::Networking::WinSock::{AF_INET, SOCKADDR_IN};

pub struct WinNetInfo;

#[derive(Clone)]
struct AdapterRow {
    if_index: u32,
    luid: u64,
    name: String,
    desc: String,
    ips: Vec<String>,
    mac: String,
    gateways: Vec<String>,
    dns_suffix: String,
    is_virtual: bool,
}

fn enumerate_adapters() -> Vec<AdapterRow> {
    let mut out = Vec::new();
    let flags = GAA_FLAG_INCLUDE_GATEWAYS | GAA_FLAG_SKIP_ANYCAST | GAA_FLAG_SKIP_MULTICAST;
    let mut size = 16 * 1024u32;
    let mut buf: Vec<u64> = Vec::new();
    let mut ok = false;

    unsafe {
        for _ in 0..3 {
            let words = (size as usize).div_ceil(8).max(1);
            buf.resize(words, 0);
            let rc = GetAdaptersAddresses(
                AF_INET as u32,
                flags,
                ptr::null_mut(),
                buf.as_mut_ptr() as *mut IP_ADAPTER_ADDRESSES_LH,
                &mut size,
            );
            if rc == 0 {
                ok = true;
                break;
            }
            if rc != ERROR_BUFFER_OVERFLOW {
                return out;
            }
        }
        if !ok {
            return out;
        }
        let mut cur = buf.as_ptr() as *const IP_ADAPTER_ADDRESSES_LH;
        while !cur.is_null() {
            let a = &*cur;
            if a.OperStatus == IfOperStatusUp
                && a.IfType != IF_TYPE_SOFTWARE_LOOPBACK
                && a.IfType != IF_TYPE_TUNNEL
            {
                let name = pwstr_to_string(a.FriendlyName);
                let desc = pwstr_to_string(a.Description);
                let dns_suffix = pwstr_to_string(a.DnsSuffix).trim().trim_matches('.').to_string();
                let is_virt = is_virtual_adapter(&name, &desc);
                let mac = if a.PhysicalAddressLength == 6 {
                    format!(
                        "{:02x}{:02x}{:02x}{:02x}{:02x}{:02x}",
                        a.PhysicalAddress[0],
                        a.PhysicalAddress[1],
                        a.PhysicalAddress[2],
                        a.PhysicalAddress[3],
                        a.PhysicalAddress[4],
                        a.PhysicalAddress[5]
                    )
                } else {
                    String::new()
                };

                let mut ips = Vec::new();
                let mut ua = a.FirstUnicastAddress;
                while !ua.is_null() {
                    if let Some(ip) = sockaddr_v4(
                        (*ua).Address.lpSockaddr as *const _,
                        (*ua).Address.iSockaddrLength,
                    ) {
                        ips.push(ip);
                    }
                    ua = (*ua).Next;
                }

                let mut gateways = Vec::new();
                let mut gw = a.FirstGatewayAddress;
                while !gw.is_null() {
                    if let Some(ip) = sockaddr_v4(
                        (*gw).Address.lpSockaddr as *const _,
                        (*gw).Address.iSockaddrLength,
                    ) {
                        if ip != "0.0.0.0" {
                            gateways.push(ip);
                        }
                    }
                    gw = (*gw).Next;
                }

                out.push(AdapterRow {
                    if_index: a.Anonymous1.Anonymous.IfIndex,
                    luid: a.Luid.Value,
                    name,
                    desc,
                    ips,
                    mac,
                    gateways,
                    dns_suffix,
                    is_virtual: is_virt,
                });
            }
            cur = a.Next;
        }
    }
    out
}

unsafe fn sockaddr_v4(sa: *const SOCKADDR_IN, len: i32) -> Option<String> {
    if sa.is_null() || len < std::mem::size_of::<SOCKADDR_IN>() as i32 {
        return None;
    }
    if (*sa).sin_family != AF_INET {
        return None;
    }
    let bytes = (*sa).sin_addr.S_un.S_un_b;
    Some(Ipv4Addr::new(bytes.s_b1, bytes.s_b2, bytes.s_b3, bytes.s_b4).to_string())
}

unsafe fn pwstr_to_string(p: *const u16) -> String {
    if p.is_null() {
        return String::new();
    }
    let mut len = 0usize;
    while *p.add(len) != 0 && len < 1024 {
        len += 1;
    }
    String::from_utf16_lossy(std::slice::from_raw_parts(p, len))
}

impl NetInfoProvider for WinNetInfo {
    fn list_ipv4(&self) -> Vec<LocalIface> {
        let mut out = Vec::new();
        for a in enumerate_adapters() {
            for ip in a.ips {
                out.push(LocalIface {
                    name: a.name.clone(),
                    description: a.desc.clone(),
                    ipv4: ip,
                    mac: a.mac.clone(),
                    is_virtual: a.is_virtual,
                });
            }
        }
        out
    }

    fn default_gateways(&self) -> Vec<String> {
        let mut seen = HashSet::new();
        let mut out = Vec::new();
        for a in enumerate_adapters() {
            if a.is_virtual {
                continue;
            }
            for gw in a.gateways {
                if seen.insert(gw.clone()) {
                    out.push(gw);
                }
            }
        }
        out
    }

    fn dns_suffixes(&self) -> Vec<String> {
        let mut seen = HashSet::new();
        let mut out = Vec::new();
        for a in enumerate_adapters() {
            if a.is_virtual {
                continue;
            }
            if a.dns_suffix.contains('.') && seen.insert(a.dns_suffix.to_ascii_lowercase()) {
                out.push(a.dns_suffix);
            }
        }
        out
    }
}

/// 64-bit network byte counter reader backed by `GetIfTable2` (immune to 4 GB wrap).
pub struct WinCounterReader;

impl CounterReader for WinCounterReader {
    fn read(&self, preferred_ip: Option<&str>) -> Option<CounterSample> {
        let adapters = enumerate_adapters();
        let mut table_ptr: *mut MIB_IF_TABLE2 = ptr::null_mut();
        let rc = unsafe { GetIfTable2(&mut table_ptr) };
        if rc != 0 || table_ptr.is_null() {
            return None;
        }
        let rows = unsafe {
            let count = (*table_ptr).NumEntries as usize;
            std::slice::from_raw_parts((*table_ptr).Table.as_ptr(), count)
        };

        let find_counts = |luid: u64, if_idx: u32| -> Option<(u64, u64)> {
            rows.iter()
                .find(|r| unsafe { r.InterfaceLuid.Value } == luid || (if_idx != 0 && r.InterfaceIndex == if_idx))
                .map(|r| (r.InOctets, r.OutOctets))
        };

        let result = (|| {
            if let Some(ip) = preferred_ip.map(str::trim).filter(|s| !s.is_empty()) {
                if let Some(a) = adapters.iter().find(|a| a.ips.iter().any(|x| x == ip)) {
                    if let Some((rx, tx)) = find_counts(a.luid, a.if_index) {
                        return Some(CounterSample {
                            id: format!("luid:{}", a.luid),
                            name: a.name.clone(),
                            rx_bytes: rx,
                            tx_bytes: tx,
                        });
                    }
                }
            }
            let mut best: Option<CounterSample> = None;
            let mut best_total: u64 = 0;
            for a in &adapters {
                if a.is_virtual {
                    continue;
                }
                if let Some((rx, tx)) = find_counts(a.luid, a.if_index) {
                    let tot = rx.saturating_add(tx);
                    if best.is_none() || tot > best_total {
                        best_total = tot;
                        best = Some(CounterSample {
                            id: format!("luid:{}", a.luid),
                            name: a.name.clone(),
                            rx_bytes: rx,
                            tx_bytes: tx,
                        });
                    }
                }
            }
            best
        })();

        unsafe { FreeMibTable(table_ptr as _) };
        result
    }
}
