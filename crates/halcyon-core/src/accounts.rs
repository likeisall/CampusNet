use std::collections::BTreeMap;
use std::fs;
use std::path::{Path, PathBuf};
use std::sync::{Arc, Mutex};

use serde::{Deserialize, Serialize};

use crate::util::{atomic_write, decode_text_bytes, starts_with_ascii_ci};

pub const DPAPI_USER_PREFIX: &str = "dpapi:";
pub const DPAPI_MACHINE_PREFIX: &str = "dpapi-lm:";

pub trait PasswordProtector: Send + Sync {
    fn is_protected(&self, stored: &str) -> bool {
        starts_with_ascii_ci(stored.trim_start(), DPAPI_USER_PREFIX)
    }
    fn protect(&self, plain: &str) -> Result<String, String>;
    fn unprotect(&self, stored: &str) -> Option<String>;
    fn encrypts(&self) -> bool {
        true
    }
}

/// Fallback protector used on non-Windows platforms (or tests) where DPAPI is unavailable.
/// Keeps existing `dpapi:` ciphertexts untouched when encountered.
pub struct PlaintextProtector;

impl PasswordProtector for PlaintextProtector {
    fn protect(&self, plain: &str) -> Result<String, String> {
        Ok(plain.to_string())
    }
    fn unprotect(&self, stored: &str) -> Option<String> {
        if self.is_protected(stored) {
            None
        } else {
            Some(stored.to_string())
        }
    }
    fn encrypts(&self) -> bool {
        false
    }
}

#[derive(Debug, Clone)]
pub struct Account {
    pub line_no: usize,
    pub name: String,
    pub id: String,
    pub carrier: String,
    pub full: String,
    pub password: String,
    pub preserved_ciphertext: Option<String>,
}

impl Account {
    pub fn has_undecryptable_password(&self) -> bool {
        self.password.is_empty() && self.preserved_ciphertext.is_some()
    }

    pub fn bare_id(&self) -> &str {
        match self.id.find('@') {
            Some(i) => self.id[..i].trim(),
            None => self.id.trim(),
        }
    }

    pub fn label(&self) -> String {
        format!("{}（{} / {}）", self.name, self.full, self.carrier)
    }

    pub fn matches_uid(&self, uid_or_full: &str) -> bool {
        let clean = uid_or_full.trim();
        if clean.is_empty() {
            return false;
        }
        let bare = match clean.find('@') {
            Some(i) => &clean[..i],
            None => clean,
        };
        self.full.eq_ignore_ascii_case(clean)
            || self.id.eq_ignore_ascii_case(clean)
            || self.id.eq_ignore_ascii_case(bare)
    }

    pub fn resolve_full(&self, carriers: &BTreeMap<String, String>) -> String {
        if self.id.contains('@') {
            return self.id.clone();
        }
        format!("{}{}", self.id, carrier_suffix(&self.carrier, carriers))
    }

    pub fn to_view(&self, index: usize, encrypted: bool) -> AccountView {
        AccountView {
            index,
            is_primary: index == 0,
            line_no: self.line_no,
            name: self.name.clone(),
            id: self.id.clone(),
            carrier: self.carrier.clone(),
            full: self.full.clone(),
            has_password: !self.password.is_empty(),
            undecryptable: self.has_undecryptable_password(),
            encrypted: encrypted && (!self.password.is_empty() || self.preserved_ciphertext.is_some()),
        }
    }
}

/// Public API view of an account. **Never** contains plaintext or raw ciphertext.
#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct AccountView {
    pub index: usize,
    pub is_primary: bool,
    pub line_no: usize,
    pub name: String,
    pub id: String,
    pub carrier: String,
    pub full: String,
    pub has_password: bool,
    pub undecryptable: bool,
    pub encrypted: bool,
}

/// Write-only input payload submitted when editing/saving the account list.
#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct AccountInput {
    #[serde(default)]
    pub name: String,
    pub id: String,
    #[serde(default)]
    pub carrier: String,
    /// When empty and `keep_password` is true (default), preserves existing password for matching account.
    #[serde(default)]
    pub password: String,
    #[serde(default = "default_true")]
    pub keep_password: bool,
    /// Optional previous `id` to match existing password when user edits `id`.
    #[serde(default)]
    pub prev_id: String,
}

fn default_true() -> bool {
    true
}

pub fn carrier_suffix(carrier: &str, custom: &BTreeMap<String, String>) -> String {
    let key = carrier.trim();
    if !custom.is_empty() {
        for (k, v) in custom {
            if k.eq_ignore_ascii_case(key) {
                return v.clone();
            }
        }
    }
    if key.starts_with('@') {
        return key.to_string();
    }
    match key.to_ascii_lowercase().as_str() {
        "" | "campus" => String::new(),
        "unicom" => "@unicom".to_string(),
        "cmcc" => "@cmcc".to_string(),
        "telecom" => "@telecom".to_string(),
        _ => match key {
            "校园网" => String::new(),
            "联通" | "中国联通" => "@unicom".to_string(),
            "移动" | "中国移动" => "@cmcc".to_string(),
            "电信" | "中国电信" => "@telecom".to_string(),
            _ => String::new(),
        },
    }
}

pub fn default_carrier_options(custom: &BTreeMap<String, String>) -> Vec<(String, String)> {
    let mut out = vec![
        ("校园网".to_string(), String::new()),
        ("中国联通".to_string(), "@unicom".to_string()),
        ("中国移动".to_string(), "@cmcc".to_string()),
        ("中国电信".to_string(), "@telecom".to_string()),
    ];
    for (k, v) in custom {
        if let Some(slot) = out.iter_mut().find(|(name, _)| name.eq_ignore_ascii_case(k)) {
            slot.1 = v.clone();
        } else {
            out.push((k.clone(), v.clone()));
        }
    }
    out
}

pub type RestrictFn = Arc<dyn Fn(&Path) + Send + Sync>;

struct Cache {
    last_ok: Vec<Account>,
    last_raw: Option<Vec<u8>>,
    last_warning: Option<String>,
}

pub struct AccountStore {
    path: PathBuf,
    protector: Arc<dyn PasswordProtector>,
    restrict: Option<RestrictFn>,
    carriers: Mutex<BTreeMap<String, String>>,
    cache: Mutex<Cache>,
}

impl AccountStore {
    pub fn new(
        path: PathBuf,
        protector: Arc<dyn PasswordProtector>,
        restrict: Option<RestrictFn>,
    ) -> Self {
        Self {
            path,
            protector,
            restrict,
            carriers: Mutex::new(BTreeMap::new()),
            cache: Mutex::new(Cache {
                last_ok: Vec::new(),
                last_raw: None,
                last_warning: None,
            }),
        }
    }

    pub fn path(&self) -> &Path {
        &self.path
    }

    pub fn encrypts(&self) -> bool {
        self.protector.encrypts()
    }

    pub fn set_carriers(&self, carriers: BTreeMap<String, String>) {
        if let Ok(mut g) = self.carriers.lock() {
            *g = carriers;
        }
        if let Ok(mut c) = self.cache.lock() {
            c.last_raw = None;
        }
    }

    pub fn ensure_exists(&self) {
        if self.path.exists() {
            return;
        }
        let sample = "\u{FEFF}# ============================================\r\n\
#  校园网自动登录 —— 账号密码表\r\n\
#  一行一个账号：学号|运营商|密码|名字(可选)（各字段不能含 | 或换行符）\r\n\
#  运营商：校园网 / 中国联通 / 中国移动 / 中国电信\r\n\
#  密码在 Windows 上使用当前账户 DPAPI 加密存储（dpapi: 前缀）；手工填入明文后下次读取自动加密\r\n\
#  第 1 行是主账号，后面是备选；# 开头为注释\r\n\
# ============================================\r\n";
        let _ = self.write_raw(sample.as_bytes());
    }

    pub fn load(&self) -> (Vec<Account>, Option<String>) {
        let carriers = self.carriers.lock().unwrap().clone();
        let mut cache = self.cache.lock().unwrap();
        let raw = match fs::read(&self.path) {
            Ok(b) => b,
            Err(e) => {
                if e.kind() == std::io::ErrorKind::NotFound {
                    cache.last_raw = None;
                    cache.last_ok.clear();
                    cache.last_warning = None;
                    return (Vec::new(), Some(e.to_string()));
                }
                if !cache.last_ok.is_empty() {
                    return (cache.last_ok.clone(), Some(e.to_string()));
                }
                return (Vec::new(), Some(e.to_string()));
            }
        };

        if let Some(ref prev) = cache.last_raw {
            if !cache.last_ok.is_empty() && prev == &raw {
                return (cache.last_ok.clone(), cache.last_warning.clone());
            }
        }

        let parsed = self.parse_bytes(&raw, &carriers);
        if parsed.accounts.is_empty() {
            if !cache.last_ok.is_empty() && !parsed.warnings.is_empty() {
                return (
                    cache.last_ok.clone(),
                    Some("accounts.txt 这次未读出有效账号（可能正在保存中），沿用上一次列表".to_string()),
                );
            }
            let warn = if parsed.warnings.is_empty() {
                None
            } else {
                Some(parsed.warnings.join("；"))
            };
            cache.last_ok.clear();
            cache.last_raw = Some(raw);
            cache.last_warning = warn.clone();
            return (Vec::new(), warn);
        }

        let mut warnings = parsed.warnings;
        let mut raw_for_cache = Some(raw);
        if parsed.had_plaintext && self.protector.encrypts() {
            if parsed.has_malformed {
                warnings.push("检测到格式异常行，已跳过明文密码自动加密，请先修正异常行后保存".to_string());
            } else {
                match self.write_accounts(&parsed.accounts, Some(&parsed.preserved_raw)) {
                    Ok(()) => {
                        raw_for_cache = fs::read(&self.path).ok();
                    }
                    Err(e) => {
                        raw_for_cache = None;
                        warnings.push(format!("明文密码自动加密写回失败（下次读取将重试）：{e}"));
                    }
                }
            }
        }

        let warn_msg = if warnings.is_empty() {
            None
        } else {
            Some(warnings.join("；"))
        };
        cache.last_ok = parsed.accounts.clone();
        cache.last_raw = raw_for_cache;
        cache.last_warning = warn_msg.clone();
        (parsed.accounts, warn_msg)
    }

    /// Reads and decrypts accounts without mutating the file on disk (safe for legacy read-only directories).
    pub fn load_read_only(&self) -> (Vec<Account>, Option<String>) {
        let carriers = self.carriers.lock().unwrap().clone();
        let raw = match fs::read(&self.path) {
            Ok(b) => b,
            Err(e) => return (Vec::new(), Some(e.to_string())),
        };
        let parsed = self.parse_bytes(&raw, &carriers);
        let warn = if parsed.warnings.is_empty() {
            None
        } else {
            Some(parsed.warnings.join("；"))
        };
        (parsed.accounts, warn)
    }

    pub fn load_views(&self) -> (Vec<AccountView>, Option<String>) {
        let (list, err) = self.load();
        let enc = self.protector.encrypts();
        let views = list
            .iter()
            .enumerate()
            .map(|(i, a)| a.to_view(i, enc))
            .collect();
        (views, err)
    }

    pub fn save_inputs(&self, inputs: &[AccountInput]) -> Result<(), String> {
        let (existing, _) = self.load();
        let carriers = self.carriers.lock().unwrap().clone();
        let mut out = Vec::with_capacity(inputs.len());

        for (i, inp) in inputs.iter().enumerate() {
            let id = sanitize_field(&inp.id);
            if id.is_empty() {
                continue;
            }
            if contains_illegal(&inp.id)
                || contains_illegal(&inp.carrier)
                || contains_illegal(&inp.password)
                || contains_illegal(&inp.name)
            {
                let label = if inp.name.trim().is_empty() {
                    &id
                } else {
                    inp.name.trim()
                };
                return Err(format!(
                    "第 {} 个账号（{label}）包含非法分隔符「|」或换行符",
                    i + 1
                ));
            }
            let carrier = {
                let c = sanitize_field(&inp.carrier);
                if c.is_empty() {
                    "校园网".to_string()
                } else {
                    c
                }
            };
            let name = {
                let n = sanitize_field(&inp.name);
                if n.is_empty() {
                    format!("账号{}", out.len() + 1)
                } else {
                    n
                }
            };
            let mut password = inp.password.replace(['\r', '\n'], "");
            let mut preserved = None;
            if password.is_empty() && inp.keep_password {
                let lookup_id = if !inp.prev_id.trim().is_empty() {
                    inp.prev_id.trim()
                } else {
                    &id
                };
                let matched = existing
                    .iter()
                    .find(|a| {
                        a.id.eq_ignore_ascii_case(lookup_id)
                            && (a.carrier.eq_ignore_ascii_case(&carrier)
                                || existing
                                    .iter()
                                    .filter(|b| b.id.eq_ignore_ascii_case(lookup_id))
                                    .count()
                                    == 1)
                    })
                    .or_else(|| {
                        existing
                            .get(i)
                            .filter(|a| a.id.eq_ignore_ascii_case(lookup_id))
                    });
                if let Some(old) = matched {
                    if !old.password.is_empty() {
                        password = old.password.clone();
                    } else if let Some(ref ct) = old.preserved_ciphertext {
                        preserved = Some(ct.clone());
                    }
                }
            }
            let full = if id.contains('@') {
                id.clone()
            } else {
                format!("{id}{}", carrier_suffix(&carrier, &carriers))
            };
            out.push(Account {
                line_no: out.len() + 1,
                name,
                id,
                carrier,
                full,
                password,
                preserved_ciphertext: preserved,
            });
        }

        self.save_accounts(&out)
    }

    pub fn save_accounts(&self, accounts: &[Account]) -> Result<(), String> {
        for (i, a) in accounts.iter().enumerate() {
            if contains_illegal(&a.id)
                || contains_illegal(&a.carrier)
                || contains_illegal(&a.password)
                || contains_illegal(&a.name)
            {
                let label = if a.name.trim().is_empty() {
                    a.id.as_str()
                } else {
                    a.name.as_str()
                };
                return Err(format!(
                    "第 {} 个账号（{label}）包含非法分隔符「|」或换行符",
                    i + 1
                ));
            }
        }
        let mut cache = self.cache.lock().unwrap();
        self.write_accounts(accounts, None)?;
        cache.last_raw = None;
        cache.last_ok.clear();
        Ok(())
    }

    /// Exports decrypted `id|carrier|password|name` lines for in-memory transfer (e.g. UAC named pipe to service).
    pub fn export_transfer_payload(&self) -> String {
        let (list, _) = self.load();
        let mut out = String::new();
        for a in list {
            if a.id.trim().is_empty() {
                continue;
            }
            out.push_str(&format!(
                "{}|{}|{}|{}\n",
                sanitize_field(&a.id),
                sanitize_field(&a.carrier),
                a.password.replace(['\r', '\n', '|'], ""),
                sanitize_field(&a.name),
            ));
        }
        out
    }

    fn write_accounts(
        &self,
        accounts: &[Account],
        preserved_override: Option<&[Option<String>]>,
    ) -> Result<(), String> {
        let mut sb = String::from("\u{FEFF}");
        sb.push_str("# ============================================\r\n");
        sb.push_str("#  校园网自动登录 —— 账号密码表\r\n");
        sb.push_str("#  一行一个账号：学号|运营商|密码|名字(可选)（密码中不能包含 | 或换行符）\r\n");
        sb.push_str("#  运营商：校园网 / 中国联通 / 中国移动 / 中国电信\r\n");
        sb.push_str("#  密码在 Windows 上使用 DPAPI 加密存储；手工填入明文后下次读取自动加密\r\n");
        sb.push_str("#  第 1 行是主账号，后面是备选；# 开头为注释\r\n");
        sb.push_str("# ============================================\r\n");

        let mut idx = 0usize;
        for (i, a) in accounts.iter().enumerate() {
            let id = sanitize_field(&a.id);
            if id.is_empty() {
                continue;
            }
            idx += 1;
            let carrier = {
                let c = sanitize_field(&a.carrier);
                if c.is_empty() {
                    "校园网".to_string()
                } else {
                    c
                }
            };
            let name = {
                let n = sanitize_field(&a.name);
                if n.is_empty() {
                    format!("账号{idx}")
                } else {
                    n
                }
            };
            let pwd = a.password.replace(['\r', '\n'], "");
            let stored = if !pwd.is_empty() {
                self.protector.protect(&pwd)?
            } else if let Some(ov) = preserved_override.and_then(|s| s.get(i)).and_then(|x| x.as_ref()) {
                ov.trim().to_string()
            } else if let Some(ref ct) = a.preserved_ciphertext {
                ct.trim().to_string()
            } else {
                String::new()
            };
            sb.push_str(&format!("{id}|{carrier}|{stored}|{name}\r\n"));
        }

        self.write_raw(sb.as_bytes())
    }

    fn write_raw(&self, bytes: &[u8]) -> Result<(), String> {
        let closure;
        let cb: Option<&dyn Fn(&Path)> = if let Some(ref r) = self.restrict {
            closure = move |p: &Path| r(p);
            Some(&closure)
        } else {
            None
        };
        atomic_write(&self.path, bytes, cb).map_err(|e| e.to_string())
    }

    fn parse_bytes(&self, raw: &[u8], carriers: &BTreeMap<String, String>) -> Parsed {
        let text = decode_text_bytes(raw);
        let mut parsed = Parsed {
            accounts: Vec::new(),
            had_plaintext: false,
            has_malformed: false,
            warnings: Vec::new(),
            preserved_raw: Vec::new(),
        };
        if text.trim().is_empty() {
            return parsed;
        }
        for (i, line) in text.split('\n').enumerate() {
            let line_no = i + 1;
            let raw_line = line.trim_end_matches('\r').trim_start_matches('\u{FEFF}');
            if raw_line.trim().is_empty() || raw_line.trim_start().starts_with('#') {
                continue;
            }
            let parts: Vec<&str> = raw_line.split('|').collect();
            if parts.len() < 3 || parts.len() > 4 {
                parsed.has_malformed = true;
                parsed.warnings.push(format!(
                    "第 {line_no} 行格式无效（应为 3 或 4 个以「|」分隔的字段，已跳过）"
                ));
                continue;
            }
            let id = parts[0].trim().to_string();
            if id.is_empty() {
                parsed.has_malformed = true;
                parsed.warnings.push(format!("第 {line_no} 行学号为空，已跳过"));
                continue;
            }
            let carrier = {
                let c = parts[1].trim();
                if c.is_empty() {
                    "校园网".to_string()
                } else {
                    c.to_string()
                }
            };
            let raw_pwd = parts[2];
            let name = {
                let n = if parts.len() == 4 { parts[3].trim() } else { "" };
                if n.is_empty() {
                    format!("账号{}", parsed.accounts.len() + 1)
                } else {
                    n.to_string()
                }
            };

            let (password, preserved) = if raw_pwd.is_empty() {
                (String::new(), None)
            } else if self.protector.is_protected(raw_pwd) {
                match self.protector.unprotect(raw_pwd) {
                    Some(p) => (p, None),
                    None => {
                        parsed.warnings.push(format!(
                            "第 {line_no} 行账号「{name}」密码无法在本机解密（可能来自其他电脑或重装系统），请重新输入"
                        ));
                        (String::new(), Some(raw_pwd.trim().to_string()))
                    }
                }
            } else if starts_with_ascii_ci(raw_pwd.trim_start(), DPAPI_USER_PREFIX)
                || starts_with_ascii_ci(raw_pwd.trim_start(), DPAPI_MACHINE_PREFIX)
            {
                // Foreign DPAPI prefix (e.g. dpapi-lm in user mode): preserve without overwriting.
                parsed.warnings.push(format!(
                    "第 {line_no} 行账号「{name}」密文前缀与当前模式不匹配，已保留原密文"
                ));
                (String::new(), Some(raw_pwd.trim().to_string()))
            } else {
                parsed.had_plaintext = true;
                (raw_pwd.to_string(), None)
            };

            let full = if id.contains('@') {
                id.clone()
            } else {
                format!("{id}{}", carrier_suffix(&carrier, carriers))
            };
            parsed.preserved_raw.push(preserved.clone());
            parsed.accounts.push(Account {
                line_no,
                name,
                id,
                carrier,
                full,
                password,
                preserved_ciphertext: preserved,
            });
        }
        parsed
    }
}

struct Parsed {
    accounts: Vec<Account>,
    had_plaintext: bool,
    has_malformed: bool,
    warnings: Vec<String>,
    preserved_raw: Vec<Option<String>>,
}

fn contains_illegal(s: &str) -> bool {
    s.contains('|') || s.contains('\r') || s.contains('\n')
}

fn sanitize_field(s: &str) -> String {
    s.replace(['\r', '\n'], "").trim().to_string()
}
