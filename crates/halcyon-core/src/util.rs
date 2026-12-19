use std::fs::{self, OpenOptions};
use std::io::{self, Read, Write};
use std::net::Ipv4Addr;
use std::path::Path;
use std::sync::atomic::{AtomicI32, Ordering};
use std::sync::OnceLock;
#[cfg(any(windows, feature = "unix-rustls"))]
use std::sync::Arc;
use std::time::{Duration, SystemTime, UNIX_EPOCH};

use regex_lite::Regex;
use serde_json::Value;

static LOCAL_OFFSET_SECS: AtomicI32 = AtomicI32::new(8 * 3600);

/// Sets the local UTC offset in seconds (e.g. +28800 for UTC+8) used for log formatting.
pub fn set_local_offset_secs(secs: i32) {
    LOCAL_OFFSET_SECS.store(secs, Ordering::Relaxed);
}

pub fn now_unix_secs() -> i64 {
    SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map(|d| d.as_secs() as i64)
        .unwrap_or(0)
}

pub fn now_unix_ms() -> i64 {
    SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map(|d| d.as_millis() as i64)
        .unwrap_or(0)
}

/// Formats a Unix timestamp (seconds) in local time as `YYYY-MM-DD HH:MM:SS`.
pub fn format_local_datetime(unix_secs: i64) -> String {
    let offset = LOCAL_OFFSET_SECS.load(Ordering::Relaxed) as i64;
    let shifted = unix_secs + offset;
    let days = shifted.div_euclid(86_400);
    let secs_of_day = shifted.rem_euclid(86_400);
    let (y, m, d) = civil_from_days(days);
    let hh = secs_of_day / 3600;
    let mm = (secs_of_day % 3600) / 60;
    let ss = secs_of_day % 60;
    format!("{y:04}-{m:02}-{d:02} {hh:02}:{mm:02}:{ss:02}")
}

/// Howard Hinnant's civil-from-days algorithm (days since 1970-01-01).
fn civil_from_days(z: i64) -> (i64, u32, u32) {
    let z = z + 719_468;
    let era = if z >= 0 { z } else { z - 146_096 } / 146_097;
    let doe = (z - era * 146_097) as u64; // [0, 146096]
    let yoe = (doe - doe / 1460 + doe / 36_524 - doe / 146_096) / 365; // [0, 399]
    let y = yoe as i64 + era * 400;
    let doy = doe - (365 * yoe + yoe / 4 - yoe / 100); // [0, 365]
    let mp = (5 * doy + 2) / 153; // [0, 11]
    let d = doy - (153 * mp + 2) / 5 + 1; // [1, 31]
    let m = if mp < 10 { mp + 3 } else { mp - 9 }; // [1, 12]
    let y = y + if m <= 2 { 1 } else { 0 };
    (y, m as u32, d as u32)
}

pub fn random_bytes(len: usize) -> Vec<u8> {
    let mut buf = vec![0u8; len];
    if getrandom::getrandom(&mut buf).is_err() {
        // Fallback entropy only if OS RNG somehow failed.
        let mut seed = now_unix_ms() as u64 ^ 0x9E37_79B9_7F4A_7C15;
        for b in &mut buf {
            seed ^= seed << 13;
            seed ^= seed >> 7;
            seed ^= seed << 17;
            *b = seed as u8;
        }
    }
    buf
}

pub fn random_hex(num_bytes: usize) -> String {
    const HEX: &[u8; 16] = b"0123456789abcdef";
    let raw = random_bytes(num_bytes);
    let mut out = String::with_capacity(num_bytes * 2);
    for b in raw {
        out.push(HEX[(b >> 4) as usize] as char);
        out.push(HEX[(b & 0x0f) as usize] as char);
    }
    out
}

pub fn random_u32() -> u32 {
    let b = random_bytes(4);
    u32::from_le_bytes([b[0], b[1], b[2], b[3]])
}

pub fn constant_time_eq(a: &[u8], b: &[u8]) -> bool {
    if a.len() != b.len() {
        return false;
    }
    let mut diff = 0u8;
    for (x, y) in a.iter().zip(b.iter()) {
        diff |= x ^ y;
    }
    diff == 0
}

pub fn starts_with_ascii_ci(s: &str, prefix: &str) -> bool {
    let sb = s.as_bytes();
    let pb = prefix.as_bytes();
    sb.len() >= pb.len() && sb[..pb.len()].eq_ignore_ascii_case(pb)
}

pub fn strip_prefix_ascii_ci<'a>(s: &'a str, prefix: &str) -> Option<&'a str> {
    if starts_with_ascii_ci(s, prefix) {
        Some(&s[prefix.len()..])
    } else {
        None
    }
}

pub fn sanitize_secrets(input: &str) -> String {
    static PARAM_RE: OnceLock<Regex> = OnceLock::new();
    static JSON_PWD_RE: OnceLock<Regex> = OnceLock::new();
    static BEARER_RE: OnceLock<Regex> = OnceLock::new();
    static DPAPI_RE: OnceLock<Regex> = OnceLock::new();
    let param_re = PARAM_RE.get_or_init(|| {
        Regex::new(r#"(?i)((?:user_|old_|new_)?password|upass|passwd|pwd|token)=[^&\s"'<>]*"#)
            .unwrap()
    });
    let json_pwd_re = JSON_PWD_RE.get_or_init(|| {
        Regex::new(r#"(?i)("(?:user_|old_|new_)?(?:password|upass|passwd|pwd|token)"\s*:\s*")[^"]*(")"#)
            .unwrap()
    });
    let bearer_re =
        BEARER_RE.get_or_init(|| Regex::new(r#"(?i)(bearer\s+)[A-Za-z0-9._\-+/=]+"#).unwrap());
    let dpapi_re =
        DPAPI_RE.get_or_init(|| Regex::new(r"(?i)dpapi(?:-lm)?:[A-Za-z0-9+/=]{6,}").unwrap());
    let step1 = param_re.replace_all(input, "${1}=***");
    let step2 = json_pwd_re.replace_all(&step1, "${1}***${2}");
    let step3 = bearer_re.replace_all(&step2, "${1}***");
    dpapi_re.replace_all(&step3, "dpapi:***").into_owned()
}

pub fn decode_utf8_or_gbk(bytes: &[u8]) -> String {
    if bytes.is_empty() {
        return String::new();
    }
    if let Ok(s) = std::str::from_utf8(bytes) {
        return s.to_string();
    }
    let (cow, _, _) = encoding_rs::GB18030.decode(bytes);
    cow.into_owned()
}

pub fn decode_with_charset(bytes: &[u8], charset: Option<&str>) -> String {
    if bytes.is_empty() {
        return String::new();
    }
    if let Some(cs) = charset {
        let label = cs.trim().trim_matches('"');
        if !label.is_empty() {
            if let Some(enc) = encoding_rs::Encoding::for_label(label.as_bytes()) {
                let (cow, _, _) = enc.decode(bytes);
                return cow.into_owned();
            }
        }
    }
    decode_utf8_or_gbk(bytes)
}

/// Decodes an accounts/config text file supporting UTF-8 BOM, UTF-16 LE/BE, UTF-8, and GB18030.
pub fn decode_text_bytes(bytes: &[u8]) -> String {
    if bytes.is_empty() {
        return String::new();
    }
    if bytes.starts_with(&[0xEF, 0xBB, 0xBF]) {
        return decode_utf8_or_gbk(&bytes[3..]);
    }
    if bytes.starts_with(&[0xFF, 0xFE]) {
        let (cow, _, _) = encoding_rs::UTF_16LE.decode(&bytes[2..]);
        return cow.into_owned();
    }
    if bytes.starts_with(&[0xFE, 0xFF]) {
        let (cow, _, _) = encoding_rs::UTF_16BE.decode(&bytes[2..]);
        return cow.into_owned();
    }
    decode_utf8_or_gbk(bytes)
}

pub fn read_limited_bytes(reader: impl Read, max_bytes: usize) -> io::Result<Vec<u8>> {
    let mut buf = Vec::with_capacity(max_bytes.min(8192));
    reader.take(max_bytes as u64).read_to_end(&mut buf)?;
    Ok(buf)
}

pub fn extract_charset(content_type: Option<&str>) -> Option<String> {
    let ct = content_type?;
    for part in ct.split(';').skip(1) {
        let p = part.trim();
        if let Some(val) = strip_prefix_ascii_ci(p, "charset=") {
            if !val.is_empty() {
                return Some(val.trim().trim_matches('"').to_string());
            }
        }
    }
    None
}

pub fn unwrap_jsonp(body: &str) -> &str {
    static JSONP_RE: OnceLock<Regex> = OnceLock::new();
    let re = JSONP_RE
        .get_or_init(|| Regex::new(r"(?s)^\s*[A-Za-z_$][\w$]*\s*\((\{.*\})\)\s*;?\s*$").unwrap());
    if let Some(caps) = re.captures(body) {
        if let Some(m) = caps.get(1) {
            return m.as_str();
        }
    }
    body.trim()
}

pub fn loose_string(obj: &Value, key: &str) -> String {
    match obj.get(key) {
        Some(Value::String(s)) => s.clone(),
        Some(Value::Number(n)) => n.to_string(),
        Some(Value::Bool(b)) => b.to_string(),
        _ => String::new(),
    }
}

pub fn loose_i32(obj: &Value, key: &str) -> i32 {
    let s = loose_string(obj, key);
    let t = s.trim();
    t.parse::<i32>()
        .or_else(|_| t.parse::<f64>().map(|v| v.round() as i32))
        .unwrap_or(0)
}

pub fn loose_i64(obj: &Value, key: &str) -> i64 {
    let s = loose_string(obj, key);
    let t = s.trim();
    t.parse::<i64>()
        .or_else(|_| t.parse::<f64>().map(|v| v.round() as i64))
        .unwrap_or(0)
}

pub fn loose_f64(obj: &Value, key: &str) -> f64 {
    loose_string(obj, key).trim().parse::<f64>().unwrap_or(0.0)
}

pub fn loose_bool(obj: &Value, key: &str) -> bool {
    match obj.get(key) {
        Some(Value::Bool(b)) => *b,
        Some(Value::Number(n)) => n.as_i64() == Some(1) || n.as_f64() == Some(1.0),
        Some(Value::String(s)) => {
            let t = s.trim();
            t == "1" || t.eq_ignore_ascii_case("true")
        }
        _ => false,
    }
}

pub fn normalize_mac(s: &str) -> String {
    s.trim()
        .chars()
        .filter(|c| c.is_ascii_hexdigit())
        .collect::<String>()
        .to_ascii_lowercase()
}

pub fn format_mac_dash(s: &str, uppercase: bool) -> String {
    let hex = normalize_mac(s);
    if hex.len() != 12 {
        return if uppercase {
            "00-00-00-00-00-00".to_string()
        } else {
            s.trim().to_string()
        };
    }
    let hex = if uppercase {
        hex.to_ascii_uppercase()
    } else {
        hex
    };
    format!(
        "{}-{}-{}-{}-{}-{}",
        &hex[0..2],
        &hex[2..4],
        &hex[4..6],
        &hex[6..8],
        &hex[8..10],
        &hex[10..12]
    )
}

pub fn ipv4_to_hex(ip: &str) -> String {
    match ip.trim().parse::<Ipv4Addr>() {
        Ok(addr) => {
            let o = addr.octets();
            format!("{:02x}{:02x}{:02x}{:02x}", o[0], o[1], o[2], o[3])
        }
        Err(_) => String::new(),
    }
}

pub fn percent_encode(s: &str) -> String {
    url::form_urlencoded::byte_serialize(s.as_bytes()).collect()
}

pub fn build_query(pairs: &[(&str, &str)]) -> String {
    let mut ser = url::form_urlencoded::Serializer::new(String::new());
    for (k, v) in pairs {
        ser.append_pair(k, v);
    }
    ser.finish()
}

/// Atomically writes `data` to `path` using a same-directory temp file and rename with retry.
pub fn atomic_write(
    path: &Path,
    data: &[u8],
    restrict: Option<&dyn Fn(&Path)>,
) -> io::Result<()> {
    if let Some(dir) = path.parent() {
        if !dir.as_os_str().is_empty() {
            fs::create_dir_all(dir)?;
        }
    }
    let file_name = path
        .file_name()
        .map(|n| n.to_string_lossy().into_owned())
        .unwrap_or_else(|| "file".to_string());
    let tmp_path = path.with_file_name(format!("{file_name}.{}.tmp", random_hex(6)));
    {
        let mut f = OpenOptions::new()
            .create_new(true)
            .write(true)
            .open(&tmp_path)?;
        f.write_all(data)?;
        f.sync_all().ok();
    }
    if let Some(cb) = restrict {
        cb(&tmp_path);
    }
    let mut last_err = None;
    for attempt in 0..3 {
        match fs::rename(&tmp_path, path) {
            Ok(()) => return Ok(()),
            Err(e) => {
                // On Windows, fs::rename may fail if dst exists with certain flags/locks.
                // Move the existing file aside to a backup rather than deleting it outright,
                // so a failed second rename can roll back without losing both copies.
                #[cfg(windows)]
                if path.exists() {
                    let bak_path =
                        path.with_file_name(format!("{file_name}.{}.bak", random_hex(6)));
                    if fs::rename(path, &bak_path).is_ok() {
                        match fs::rename(&tmp_path, path) {
                            Ok(()) => {
                                let _ = fs::remove_file(&bak_path);
                                return Ok(());
                            }
                            Err(e2) => {
                                let _ = fs::rename(&bak_path, path);
                                last_err = Some(e2);
                                if attempt < 2 {
                                    std::thread::sleep(Duration::from_millis(30));
                                }
                                continue;
                            }
                        }
                    }
                }
                last_err = Some(e);
                if attempt < 2 {
                    std::thread::sleep(Duration::from_millis(30));
                }
            }
        }
    }
    let _ = fs::remove_file(&tmp_path);
    Err(last_err.unwrap_or_else(|| io::Error::other("atomic write rename failed")))
}

/// Builds a synchronous `ureq::Agent` with proxy explicitly disabled by default
/// (never inherit FlClash/system proxy for campus portal probes/login).
pub fn build_http_agent(
    timeout: Duration,
    connect_timeout: Duration,
    insecure_tls: bool,
    proxy_url: Option<&str>,
    with_cookies: bool,
) -> ureq::Agent {
    let mut builder = ureq::AgentBuilder::new()
        .timeout(timeout)
        .timeout_connect(connect_timeout)
        .redirects(0)
        .no_delay(true)
        .user_agent("Mozilla/5.0 (Windows NT 10.0; Win64; x64) Halcyon/3.0");

    if with_cookies {
        builder = builder.cookie_store(cookie_store::CookieStore::default());
    }

    if let Some(p) = proxy_url.map(str::trim).filter(|s| !s.is_empty()) {
        if let Ok(proxy) = ureq::Proxy::new(p) {
            builder = builder.proxy(proxy);
        }
    } else {
        // Explicit no-op; ureq 2.x already ignores env proxy unless try_from_env is called.
    }

    #[cfg(windows)]
    {
        if let Ok(conn) = native_tls::TlsConnector::builder()
            .danger_accept_invalid_certs(insecure_tls)
            .danger_accept_invalid_hostnames(insecure_tls)
            .build()
        {
            builder = builder.tls_connector(Arc::new(conn));
        }
    }

    #[cfg(all(not(windows), feature = "unix-rustls"))]
    {
        if insecure_tls {
            let cfg = build_insecure_rustls();
            builder = builder.tls_config(Arc::new(cfg));
        }
    }

    #[cfg(all(not(windows), not(feature = "unix-rustls")))]
    let _ = insecure_tls;

    builder.build()
}

#[cfg(all(not(windows), feature = "unix-rustls"))]
fn build_insecure_rustls() -> rustls::ClientConfig {
    use rustls::client::danger::{HandshakeSignatureValid, ServerCertVerified, ServerCertVerifier};
    use rustls::pki_types::{CertificateDer, ServerName, UnixTime};
    use rustls::{DigitallySignedStruct, Error, SignatureScheme};

    #[derive(Debug)]
    struct NoVerify;

    impl ServerCertVerifier for NoVerify {
        fn verify_server_cert(
            &self,
            _: &CertificateDer<'_>,
            _: &[CertificateDer<'_>],
            _: &ServerName<'_>,
            _: &[u8],
            _: UnixTime,
        ) -> Result<ServerCertVerified, Error> {
            Ok(ServerCertVerified::assertion())
        }
        fn verify_tls12_signature(
            &self,
            _: &[u8],
            _: &CertificateDer<'_>,
            _: &DigitallySignedStruct,
        ) -> Result<HandshakeSignatureValid, Error> {
            Ok(HandshakeSignatureValid::assertion())
        }
        fn verify_tls13_signature(
            &self,
            _: &[u8],
            _: &CertificateDer<'_>,
            _: &DigitallySignedStruct,
        ) -> Result<HandshakeSignatureValid, Error> {
            Ok(HandshakeSignatureValid::assertion())
        }
        fn supported_verify_schemes(&self) -> Vec<SignatureScheme> {
            vec![
                SignatureScheme::RSA_PKCS1_SHA256,
                SignatureScheme::RSA_PKCS1_SHA384,
                SignatureScheme::RSA_PKCS1_SHA512,
                SignatureScheme::ECDSA_NISTP256_SHA256,
                SignatureScheme::ECDSA_NISTP384_SHA384,
                SignatureScheme::RSA_PSS_SHA256,
                SignatureScheme::RSA_PSS_SHA384,
                SignatureScheme::ED25519,
            ]
        }
    }

    // Intentionally keep `ring` (no CMake/NASM needed on Linux/router builds) despite rustls post-quantum deprecation notice.
    #[allow(deprecated)]
    let provider = Arc::new(rustls::crypto::ring::default_provider());
    rustls::ClientConfig::builder_with_provider(provider)
        .with_safe_default_protocol_versions()
        .expect("valid default TLS protocol versions")
        .dangerous()
        .with_custom_certificate_verifier(Arc::new(NoVerify))
        .with_no_client_auth()
}
