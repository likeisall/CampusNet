use std::collections::HashMap;
use std::fs;
use std::io::{self, BufRead, BufReader, Read, Write};
use std::net::{SocketAddr, TcpListener, TcpStream};
use std::path::Path;
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::mpsc::{self, Receiver, SyncSender};
use std::sync::{Arc, Mutex};
use std::thread;
use std::time::{Duration, Instant};

use serde::{Deserialize, Serialize};
use serde_json::Value;
use url::Url;

use crate::util::{atomic_write, build_http_agent, constant_time_eq, random_hex};

pub const IPC_FILE_NAME: &str = ".ipc.json";
const MAX_REQ_BODY: usize = 2 * 1024 * 1024;
const SSE_HEARTBEAT_SECS: u64 = 25;

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct IpcInfo {
    pub port: u16,
    pub token: String,
    pub mode: String, // "user" | "service"
    pub pid: u32,
    pub version: String,
    pub started_at_unix: i64,
}

impl IpcInfo {
    pub fn write(&self, dir: &Path, restrict: Option<&dyn Fn(&Path)>) -> io::Result<()> {
        let path = dir.join(IPC_FILE_NAME);
        let bytes = serde_json::to_vec_pretty(self).map_err(io::Error::other)?;
        atomic_write(&path, &bytes, restrict)
    }

    pub fn read(dir: &Path) -> Option<Self> {
        let raw = fs::read(dir.join(IPC_FILE_NAME)).ok()?;
        serde_json::from_slice(&raw).ok()
    }

    pub fn remove_if_owned(dir: &Path, token: &str) {
        if let Some(cur) = Self::read(dir) {
            if cur.token == token {
                let _ = fs::remove_file(dir.join(IPC_FILE_NAME));
            }
        }
    }

    pub fn base_url(&self) -> String {
        format!("http://127.0.0.1:{}", self.port)
    }
}

#[derive(Debug, Clone)]
pub struct HttpRequest {
    pub method: String,
    pub path: String,
    pub query: HashMap<String, String>,
    pub headers: HashMap<String, String>,
    pub body: Vec<u8>,
}

impl HttpRequest {
    pub fn body_json<T: for<'de> Deserialize<'de>>(&self) -> Result<T, String> {
        if self.body.is_empty() {
            return serde_json::from_str("{}").map_err(|e| format!("JSON 参数无效: {e}"));
        }
        serde_json::from_slice(&self.body).map_err(|e| format!("JSON 参数无效: {e}"))
    }
}

#[derive(Debug, Clone)]
pub struct HttpResponse {
    pub status: u16,
    pub content_type: &'static str,
    pub body: Vec<u8>,
    pub extra_headers: Vec<(&'static str, String)>,
}

impl HttpResponse {
    pub fn json(status: u16, value: &impl Serialize) -> Self {
        let body = serde_json::to_vec(value).unwrap_or_else(|_| b"{}".to_vec());
        Self {
            status,
            content_type: "application/json; charset=utf-8",
            body,
            extra_headers: Vec::new(),
        }
    }

    pub fn ok_json(value: &impl Serialize) -> Self {
        Self::json(200, value)
    }

    pub fn err_json(status: u16, msg: &str) -> Self {
        Self::json(status, &serde_json::json!({ "ok": false, "error": msg }))
    }

    pub fn bytes(status: u16, content_type: &'static str, body: Vec<u8>) -> Self {
        Self {
            status,
            content_type,
            body,
            extra_headers: Vec::new(),
        }
    }

    pub fn text(status: u16, msg: &str) -> Self {
        Self::bytes(status, "text/plain; charset=utf-8", msg.as_bytes().to_vec())
    }
}

#[derive(Debug, Clone)]
pub struct SseMessage {
    pub event: String,
    pub data: String,
}

type SseSubscribers = (u64, Vec<(u64, SyncSender<SseMessage>)>);

pub struct EventBus {
    inner: Mutex<SseSubscribers>,
}

impl EventBus {
    pub fn new() -> Self {
        Self {
            inner: Mutex::new((1, Vec::new())),
        }
    }

    pub fn publish_json(&self, event: &str, payload: &impl Serialize) {
        if let Ok(data) = serde_json::to_string(payload) {
            self.publish(event, data);
        }
    }

    pub fn publish(&self, event: &str, data: String) {
        let msg = SseMessage {
            event: event.to_string(),
            data,
        };
        if let Ok(mut g) = self.inner.lock() {
            g.1.retain(|(_, tx)| {
                !matches!(tx.try_send(msg.clone()), Err(mpsc::TrySendError::Disconnected(_)))
            });
        }
    }

    pub fn subscribe(&self) -> (u64, Receiver<SseMessage>) {
        let (tx, rx) = mpsc::sync_channel(64);
        let mut g = self.inner.lock().unwrap();
        let id = g.0;
        g.0 += 1;
        g.1.push((id, tx));
        (id, rx)
    }

    pub fn unsubscribe(&self, id: u64) {
        if let Ok(mut g) = self.inner.lock() {
            g.1.retain(|(sid, _)| *sid != id);
        }
    }

    pub fn subscriber_count(&self) -> usize {
        self.inner.lock().map(|g| g.1.len()).unwrap_or(0)
    }
}

impl Default for EventBus {
    fn default() -> Self {
        Self::new()
    }
}

pub trait RequestHandler: Send + Sync + 'static {
    fn handle(&self, req: &HttpRequest) -> HttpResponse;
}

pub struct IpcServer {
    addr: SocketAddr,
    token: String,
    stopped: Arc<AtomicBool>,
    bus: Arc<EventBus>,
}

impl IpcServer {
    pub fn start(
        handler: Arc<dyn RequestHandler>,
        bus: Arc<EventBus>,
        token_override: Option<String>,
    ) -> io::Result<Self> {
        let listener = TcpListener::bind("127.0.0.1:0")?;
        let addr = listener.local_addr()?;
        let token = token_override.unwrap_or_else(|| random_hex(32));
        let stopped = Arc::new(AtomicBool::new(false));

        let srv_token = token.clone();
        let srv_stopped = stopped.clone();
        let srv_bus = bus.clone();

        thread::Builder::new()
            .name("ipc-accept".into())
            .spawn(move || {
                for incoming in listener.incoming() {
                    if srv_stopped.load(Ordering::SeqCst) {
                        break;
                    }
                    let Ok(stream) = incoming else { continue };
                    let h = handler.clone();
                    let t = srv_token.clone();
                    let s = srv_stopped.clone();
                    let b = srv_bus.clone();
                    let _ = thread::Builder::new().name("ipc-conn".into()).spawn(move || {
                        handle_conn(stream, &h, &t, &s, &b);
                    });
                }
            })?;

        Ok(Self {
            addr,
            token,
            stopped,
            bus,
        })
    }

    pub fn port(&self) -> u16 {
        self.addr.port()
    }

    pub fn token(&self) -> &str {
        &self.token
    }

    pub fn bus(&self) -> &Arc<EventBus> {
        &self.bus
    }

    pub fn stop(&self) {
        self.stopped.store(true, Ordering::SeqCst);
        self.bus.publish("shutdown", "{}".to_string());
        // Wake blocking `accept()`.
        let _ = TcpStream::connect_timeout(&self.addr, Duration::from_millis(100));
    }
}

fn handle_conn(
    mut stream: TcpStream,
    handler: &Arc<dyn RequestHandler>,
    token: &str,
    stopped: &Arc<AtomicBool>,
    bus: &Arc<EventBus>,
) {
    let _ = stream.set_nodelay(true);
    let _ = stream.set_read_timeout(Some(Duration::from_secs(10)));
    let _ = stream.set_write_timeout(Some(Duration::from_secs(10)));

    let Some(req) = read_http_request(&mut stream) else {
        return;
    };

    // Static assets (CSS/JS/favicon) are public within loopback after HTML loads;
    // `/` and all `/api/*` require valid bearer/header/query token.
    let is_public_asset = matches!(req.path.as_str(), "/app.css" | "/app.js" | "/favicon.ico")
        && req.method == "GET";
    if !is_public_asset && !is_authorized(&req, token) {
        let resp = HttpResponse::err_json(401, "unauthorized");
        let _ = write_http_response(&mut stream, &resp);
        return;
    }

    if req.method == "GET" && req.path == "/api/events" {
        serve_sse(stream, stopped, bus);
        return;
    }

    let resp = handler.handle(&req);
    let _ = write_http_response(&mut stream, &resp);
}

fn is_authorized(req: &HttpRequest, expected: &str) -> bool {
    if expected.is_empty() {
        return false;
    }
    if let Some(auth) = req.headers.get("authorization") {
        if let Some(token) = crate::util::strip_prefix_ascii_ci(auth.trim(), "bearer ") {
            if !token.is_empty() && constant_time_eq(token.trim().as_bytes(), expected.as_bytes()) {
                return true;
            }
        }
    }
    if let Some(hdr) = req
        .headers
        .get("x-halcyon-token")
        .or_else(|| req.headers.get("x-campusnet-token"))
    {
        if constant_time_eq(hdr.trim().as_bytes(), expected.as_bytes()) {
            return true;
        }
    }
    // Allow `?token=` only on initial document/static asset load and EventSource SSE
    // (never on JSON API endpoints such as /api/accounts, /api/config, or /api/diag/export).
    let query_token_allowed = req.method == "GET"
        && (req.path == "/"
            || req.path == "/index.html"
            || req.path == "/api/events"
            || !req.path.starts_with("/api/"));
    if query_token_allowed {
        if let Some(q) = req.query.get("token") {
            if constant_time_eq(q.trim().as_bytes(), expected.as_bytes()) {
                return true;
            }
        }
    }
    false
}

fn serve_sse(mut stream: TcpStream, stopped: &Arc<AtomicBool>, bus: &Arc<EventBus>) {
    let hdr = "HTTP/1.1 200 OK\r\n\
Content-Type: text/event-stream; charset=utf-8\r\n\
Cache-Control: no-cache, no-store\r\n\
Connection: keep-alive\r\n\
X-Content-Type-Options: nosniff\r\n\
\r\n\
: connected\n\n";
    if stream.write_all(hdr.as_bytes()).is_err() || stream.flush().is_err() {
        return;
    }
    let _ = stream.set_write_timeout(Some(Duration::from_secs(5)));
    let (id, rx) = bus.subscribe();
    let mut last_ping = Instant::now();
    loop {
        if stopped.load(Ordering::SeqCst) {
            break;
        }
        match rx.recv_timeout(Duration::from_secs(5)) {
            Ok(msg) => {
                if msg.event == "shutdown" {
                    let _ = stream.write_all(b"event: shutdown\ndata: {}\n\n");
                    let _ = stream.flush();
                    break;
                }
                let safe_ev: String = msg
                    .event
                    .chars()
                    .filter(|c| c.is_ascii_alphanumeric() || *c == '-' || *c == '_')
                    .collect();
                let safe_data = msg.data.replace('\r', "").replace('\n', "\\n");
                let frame = format!("event: {safe_ev}\ndata: {safe_data}\n\n");
                if stream.write_all(frame.as_bytes()).is_err() || stream.flush().is_err() {
                    break;
                }
                last_ping = Instant::now();
            }
            Err(mpsc::RecvTimeoutError::Timeout) => {
                if last_ping.elapsed() >= Duration::from_secs(SSE_HEARTBEAT_SECS) {
                    if stream.write_all(b": ping\n\n").is_err() || stream.flush().is_err() {
                        break;
                    }
                    last_ping = Instant::now();
                }
            }
            Err(mpsc::RecvTimeoutError::Disconnected) => break,
        }
    }
    bus.unsubscribe(id);
}

const MAX_HEADER_LINE: usize = 16 * 1024;

fn read_line_bounded(reader: &mut BufReader<&mut TcpStream>, max: usize) -> Option<String> {
    let mut buf = Vec::with_capacity(256);
    let mut total = 0usize;
    loop {
        let avail = reader.fill_buf().ok()?;
        if avail.is_empty() {
            break;
        }
        if let Some(pos) = avail.iter().position(|&b| b == b'\n') {
            let take = pos + 1;
            if total + take > max {
                return None;
            }
            buf.extend_from_slice(&avail[..take]);
            reader.consume(take);
            break;
        } else {
            let n = avail.len();
            if total + n > max {
                return None;
            }
            buf.extend_from_slice(avail);
            reader.consume(n);
            total += n;
        }
    }
    String::from_utf8(buf).ok()
}

fn read_http_request(stream: &mut TcpStream) -> Option<HttpRequest> {
    let mut reader = BufReader::new(stream);
    let first = read_line_bounded(&mut reader, MAX_HEADER_LINE)?;
    if first.is_empty() {
        return None;
    }
    let mut parts = first.trim_end_matches(['\r', '\n']).split_whitespace();
    let method = parts.next()?.to_ascii_uppercase();
    let target = parts.next()?;

    let mut headers = HashMap::new();
    let mut header_count = 0usize;
    loop {
        let line = read_line_bounded(&mut reader, MAX_HEADER_LINE)?;
        if line.is_empty() {
            break;
        }
        let trimmed = line.trim_end_matches(['\r', '\n']);
        if trimmed.is_empty() {
            break;
        }
        header_count += 1;
        if header_count > 64 {
            return None;
        }
        if let Some((k, v)) = trimmed.split_once(':') {
            headers.insert(k.trim().to_ascii_lowercase(), v.trim().to_string());
        }
    }

    let content_len: usize = headers
        .get("content-length")
        .and_then(|v| v.parse::<usize>().ok())
        .unwrap_or(0);
    if content_len > MAX_REQ_BODY {
        return None;
    }
    let mut body = vec![0u8; content_len];
    if content_len > 0 {
        reader.read_exact(&mut body).ok()?;
    }

    let (path, query) = match Url::parse(&format!("http://127.0.0.1{target}")) {
        Ok(u) => {
            let mut q = HashMap::new();
            for (k, v) in u.query_pairs() {
                q.insert(k.into_owned(), v.into_owned());
            }
            (u.path().to_string(), q)
        }
        Err(_) => (target.split('?').next().unwrap_or("/").to_string(), HashMap::new()),
    };

    Some(HttpRequest {
        method,
        path,
        query,
        headers,
        body,
    })
}

fn status_reason(code: u16) -> &'static str {
    match code {
        200 => "OK",
        204 => "No Content",
        400 => "Bad Request",
        401 => "Unauthorized",
        403 => "Forbidden",
        404 => "Not Found",
        405 => "Method Not Allowed",
        409 => "Conflict",
        500 => "Internal Server Error",
        _ => "OK",
    }
}

fn write_http_response(stream: &mut TcpStream, resp: &HttpResponse) -> io::Result<()> {
    let mut head = format!(
        "HTTP/1.1 {} {}\r\n\
Content-Type: {}\r\n\
Content-Length: {}\r\n\
Cache-Control: no-store\r\n\
X-Content-Type-Options: nosniff\r\n\
X-Frame-Options: DENY\r\n\
Referrer-Policy: no-referrer\r\n\
Connection: close\r\n",
        resp.status,
        status_reason(resp.status),
        resp.content_type,
        resp.body.len()
    );
    for (k, v) in &resp.extra_headers {
        head.push_str(k);
        head.push_str(": ");
        head.push_str(v);
        head.push_str("\r\n");
    }
    head.push_str("\r\n");
    stream.write_all(head.as_bytes())?;
    stream.write_all(&resp.body)?;
    stream.flush()
}

/// Lightweight IPC client used by CLI commands and service-mode tray frontends.
pub struct IpcClient {
    info: IpcInfo,
    agent: ureq::Agent,
}

impl IpcClient {
    pub fn new(info: IpcInfo) -> Self {
        Self {
            info,
            agent: build_http_agent(Duration::from_secs(30), Duration::from_secs(2), false, None, false),
        }
    }

    pub fn from_dir(dir: &Path) -> Option<Self> {
        let info = IpcInfo::read(dir)?;
        let c = Self::new(info);
        if c.is_alive() {
            Some(c)
        } else {
            None
        }
    }

    pub fn info(&self) -> &IpcInfo {
        &self.info
    }

    pub fn is_alive(&self) -> bool {
        let url = format!("{}/api/status", self.info.base_url());
        let fast = build_http_agent(Duration::from_millis(800), Duration::from_millis(500), false, None, false);
        fast.get(&url)
            .set("Authorization", &format!("Bearer {}", self.info.token))
            .call()
            .is_ok_and(|r| r.status() == 200)
    }

    pub fn get_json(&self, path: &str) -> Result<Value, String> {
        let url = format!("{}{}", self.info.base_url(), path);
        let resp = match self
            .agent
            .get(&url)
            .set("Authorization", &format!("Bearer {}", self.info.token))
            .call()
        {
            Ok(r) => r,
            Err(ureq::Error::Status(code, r)) => {
                let txt = r.into_string().unwrap_or_default();
                return Err(format!("HTTP {code}: {txt}"));
            }
            Err(e) => return Err(e.to_string()),
        };
        resp.into_json::<Value>().map_err(|e| e.to_string())
    }

    pub fn post_json(&self, path: &str, body: &impl Serialize) -> Result<Value, String> {
        let url = format!("{}{}", self.info.base_url(), path);
        let resp = match self
            .agent
            .post(&url)
            .set("Authorization", &format!("Bearer {}", self.info.token))
            .send_json(serde_json::to_value(body).map_err(|e| e.to_string())?)
        {
            Ok(r) => r,
            Err(ureq::Error::Status(code, r)) => {
                let txt = r.into_string().unwrap_or_default();
                return Err(format!("HTTP {code}: {txt}"));
            }
            Err(e) => return Err(e.to_string()),
        };
        resp.into_json::<Value>().map_err(|e| e.to_string())
    }
}
