use std::fs;
use std::path::Path;

use serde::{Deserialize, Serialize};

use crate::config::Config;
use crate::util::{atomic_write, format_local_datetime, now_unix_secs};

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct MigrateResult {
    pub ok: bool,
    pub imported_config: bool,
    pub imported_accounts: bool,
    pub backup_dir: String,
    pub notes: Vec<String>,
    pub error: String,
}

/// Safely imports `config.json` and `accounts.txt` from a legacy WinUI 3 or Go v1 directory.
/// Existing files in `to_dir` are backed up before overwriting.
pub fn migrate_from_dir(
    from_dir: &Path,
    to_dir: &Path,
    restrict: Option<&dyn Fn(&Path)>,
) -> MigrateResult {
    let mut res = MigrateResult {
        ok: false,
        imported_config: false,
        imported_accounts: false,
        backup_dir: String::new(),
        notes: Vec::new(),
        error: String::new(),
    };
    if !from_dir.is_dir() {
        res.error = format!("源目录不存在：{}", from_dir.display());
        return res;
    }
    if let (Ok(a), Ok(b)) = (fs::canonicalize(from_dir), fs::canonicalize(to_dir)) {
        if a == b {
            res.error = "源目录与当前数据目录相同，无需导入。".to_string();
            return res;
        }
    }

    let src_cfg = from_dir.join("config.json");
    let src_acc = from_dir.join("accounts.txt");
    if !src_cfg.is_file() && !src_acc.is_file() {
        res.error = "源目录中未找到 config.json 或 accounts.txt。".to_string();
        return res;
    }

    let dst_cfg = to_dir.join("config.json");
    let dst_acc = to_dir.join("accounts.txt");
    let stamp = format_local_datetime(now_unix_secs())
        .replace(['-', ':'], "")
        .replace(' ', "_");
    let mut bak_dir = to_dir.join(format!("backup-before-migrate-{stamp}"));
    let mut seq = 1u32;
    while bak_dir.exists() {
        bak_dir = to_dir.join(format!("backup-before-migrate-{stamp}-{seq}"));
        seq += 1;
    }

    if dst_cfg.is_file() || dst_acc.is_file() {
        if let Err(e) = fs::create_dir_all(&bak_dir) {
            res.error = format!("创建备份目录失败：{e}");
            return res;
        }
        if dst_cfg.is_file() {
            if let Err(e) = fs::copy(&dst_cfg, bak_dir.join("config.json")) {
                res.error = format!("备份现有 config.json 失败：{e}");
                return res;
            }
        }
        if dst_acc.is_file() {
            let bak_acc = bak_dir.join("accounts.txt");
            if let Err(e) = fs::copy(&dst_acc, &bak_acc) {
                res.error = format!("备份现有 accounts.txt 失败：{e}");
                return res;
            }
            if let Some(cb) = restrict {
                cb(&bak_acc);
            }
        }
        res.backup_dir = bak_dir.display().to_string();
        res.notes.push(format!("已备份现有配置至：{}", res.backup_dir));
    }

    if src_cfg.is_file() {
        let (mut loaded, err) = Config::load_read_only(&src_cfg);
        if let Some(e) = err {
            res.notes.push(format!("警告：旧 config.json 解析异常（{e}），已按默认值跳过"));
        } else {
            // Preserve user's legacy ui_theme if explicitly light/dark/system, default to light for Magpie look.
            if let Err(e) = loaded.save(&dst_cfg) {
                res.error = format!("写入新 config.json 失败：{e}");
                return res;
            }
            res.imported_config = true;
            res.notes.push("已成功导入并规范化 config.json（保留旧版扩展字段）。".to_string());
        }
    }

    let rollback_cfg = |bak_dir: &Path, dst_cfg: &Path, imported: bool| {
        if imported {
            let bak_cfg = bak_dir.join("config.json");
            if bak_cfg.is_file() {
                let _ = fs::copy(&bak_cfg, dst_cfg);
            }
        }
    };

    if src_acc.is_file() {
        match fs::read(&src_acc) {
            Ok(bytes) => {
                if let Err(e) = atomic_write(&dst_acc, &bytes, restrict) {
                    rollback_cfg(&bak_dir, &dst_cfg, res.imported_config);
                    res.imported_config = false;
                    res.error = format!("写入 accounts.txt 失败：{e}");
                    return res;
                }
                res.imported_accounts = true;
                res.notes.push(
                    "已导入 accounts.txt（同 Windows 用户的 dpapi: 密文将自动原地解密，无需重输密码）。"
                        .to_string(),
                );
            }
            Err(e) => {
                rollback_cfg(&bak_dir, &dst_cfg, res.imported_config);
                res.imported_config = false;
                res.error = format!("读取旧 accounts.txt 失败：{e}");
                return res;
            }
        }
    }

    res.ok = res.imported_config || res.imported_accounts;
    if !res.ok && res.error.is_empty() {
        res.error = "未能导入任何有效文件。".to_string();
    }
    res
}
