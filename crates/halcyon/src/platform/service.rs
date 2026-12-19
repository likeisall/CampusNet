use std::fs;
use std::io::{Read, Write};
use std::os::windows::io::FromRawHandle;
use std::path::{Path, PathBuf};
use std::ptr;
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{Arc, Condvar, Mutex, OnceLock};
use std::thread;
use std::time::{Duration, Instant};

use halcyon_core::accounts::{AccountInput, AccountStore};
use halcyon_core::util::{atomic_write, constant_time_eq, random_hex};
use windows_sys::Win32::Foundation::{
    CloseHandle, GetLastError, LocalFree, ERROR_PIPE_CONNECTED, GENERIC_READ, GENERIC_WRITE,
    HANDLE, INVALID_HANDLE_VALUE,
};
use windows_sys::Win32::Security::Authorization::{
    ConvertStringSecurityDescriptorToSecurityDescriptorW, SDDL_REVISION_1,
};
use windows_sys::Win32::Security::{SECURITY_ATTRIBUTES, SECURITY_DESCRIPTOR};
use windows_sys::Win32::Storage::FileSystem::{
    CreateFileW, FILE_ATTRIBUTE_NORMAL, FILE_FLAG_FIRST_PIPE_INSTANCE, OPEN_EXISTING,
    PIPE_ACCESS_DUPLEX,
};
use windows_sys::Win32::System::Pipes::{
    ConnectNamedPipe, CreateNamedPipeW, DisconnectNamedPipe, PIPE_READMODE_BYTE,
    PIPE_REJECT_REMOTE_CLIENTS, PIPE_TYPE_BYTE, PIPE_WAIT,
};
use windows_sys::Win32::System::Services::{
    ChangeServiceConfig2W, CloseServiceHandle, ControlService, CreateServiceW, DeleteService,
    OpenSCManagerW, OpenServiceW, QueryServiceStatusEx, RegisterServiceCtrlHandlerExW,
    SetServiceStatus, StartServiceCtrlDispatcherW, StartServiceW, SC_HANDLE, SC_MANAGER_ALL_ACCESS,
    SC_MANAGER_CONNECT, SC_STATUS_PROCESS_INFO, SERVICE_ALL_ACCESS, SERVICE_AUTO_START,
    SERVICE_CONFIG_DESCRIPTION, SERVICE_CONTROL_INTERROGATE, SERVICE_CONTROL_SHUTDOWN,
    SERVICE_CONTROL_STOP, SERVICE_DESCRIPTIONW, SERVICE_ERROR_NORMAL, SERVICE_PAUSED,
    SERVICE_QUERY_STATUS, SERVICE_RUNNING, SERVICE_START_PENDING, SERVICE_STATUS,
    SERVICE_STATUS_HANDLE, SERVICE_STATUS_PROCESS, SERVICE_STOPPED, SERVICE_STOP_PENDING,
    SERVICE_TABLE_ENTRYW, SERVICE_WIN32_OWN_PROCESS,
};
use windows_sys::Win32::System::Threading::{GetExitCodeProcess, WaitForSingleObject, INFINITE};
use windows_sys::Win32::UI::Shell::{ShellExecuteExW, SEE_MASK_NOCLOSEPROCESS, SHELLEXECUTEINFOW};
use windows_sys::Win32::UI::WindowsAndMessaging::SW_HIDE;

use super::dpapi::DpapiProtector;
use super::security::{
    current_user_sid_string, is_elevated, restrict_file_service_only, to_wide,
};
use super::ServiceStatus;

pub const SERVICE_NAME: &str = "HalcyonService";
const SERVICE_DISPLAY: &str = "Halcyon Campus Network Service";
const SERVICE_DESC: &str = "Halcyon 校园网自动登录与断网守护服务（支持开机登录前联网）";
pub const SERVICE_ACCOUNTS_FILE: &str = "service-accounts.txt";
pub const SERVICE_OWNER_SID_FILE: &str = "service-owner.sid";

pub fn query_status() -> ServiceStatus {
    let mut out = ServiceStatus {
        supported: true,
        installed: false,
        running: false,
        state_text: "未安装".to_string(),
        account: String::new(),
    };
    unsafe {
        let scm = OpenSCManagerW(ptr::null(), ptr::null(), SC_MANAGER_CONNECT);
        if scm.is_null() {
            out.state_text = "无法查询服务管理器".to_string();
            return out;
        }
        let name = to_wide(SERVICE_NAME);
        let svc = OpenServiceW(scm, name.as_ptr(), SERVICE_QUERY_STATUS);
        if svc.is_null() {
            CloseServiceHandle(scm);
            return out;
        }
        out.installed = true;
        out.account = "LocalSystem".to_string();
        let mut ssp: SERVICE_STATUS_PROCESS = std::mem::zeroed();
        let mut needed = 0u32;
        if QueryServiceStatusEx(
            svc,
            SC_STATUS_PROCESS_INFO,
            &mut ssp as *mut _ as *mut u8,
            std::mem::size_of::<SERVICE_STATUS_PROCESS>() as u32,
            &mut needed,
        ) != 0
        {
            match ssp.dwCurrentState {
                SERVICE_RUNNING => {
                    out.running = true;
                    out.state_text = "运行中".to_string();
                }
                SERVICE_START_PENDING => out.state_text = "启动中".to_string(),
                SERVICE_STOP_PENDING => out.state_text = "停止中".to_string(),
                SERVICE_STOPPED => out.state_text = "已安装（未运行）".to_string(),
                SERVICE_PAUSED => out.state_text = "已暂停".to_string(),
                _ => out.state_text = "未知状态".to_string(),
            }
        }
        CloseServiceHandle(svc);
        CloseServiceHandle(scm);
    }
    out
}

/// Transfers decrypted accounts over a one-time DACL-restricted local named pipe to an
/// elevated UAC worker process (zero plaintext on disk or in command-line arguments).
pub fn install_elevated(
    exe_path: &Path,
    data_dir: &Path,
    plaintext_payload: &str,
) -> Result<(), String> {
    let owner_sid = current_user_sid_string().unwrap_or_default();
    if is_elevated() {
        return install_worker_apply(exe_path, data_dir, plaintext_payload, &owner_sid);
    }

    let pipe_short = format!("Halcyon-Elev-{}", random_hex(12));
    let pipe_path = format!(r"\\.\pipe\{pipe_short}");
    let nonce = random_hex(24);

    // SDDL: Protected DACL granting full access only to SYSTEM (SY), Administrators (BA), and current user.
    let sddl = if owner_sid.is_empty() {
        "D:P(A;;GA;;;SY)(A;;GA;;;BA)".to_string()
    } else {
        format!("D:P(A;;GA;;;SY)(A;;GA;;;BA)(A;;GA;;;{owner_sid})")
    };

    let pipe_handle = create_secure_pipe(&pipe_path, &sddl)?;
    let payload_bytes = format!("{owner_sid}\n{plaintext_payload}").into_bytes();
    let nonce_clone = nonce.clone();
    let raw_h = pipe_handle as usize;

    let server_thread = thread::spawn(move || -> Result<(), String> {
        let h = raw_h as HANDLE;
        unsafe {
            let connected = ConnectNamedPipe(h, ptr::null_mut()) != 0
                || GetLastError() == ERROR_PIPE_CONNECTED;
            if !connected {
                CloseHandle(h);
                return Err("等待提权进程连接命名管道失败".to_string());
            }
            let mut file = fs::File::from_raw_handle(h as _);
            // Read handshake nonce line from elevated worker (loop handles fragmented pipe reads).
            let mut buf = Vec::with_capacity(128);
            let mut byte = [0u8; 1];
            while buf.len() < 128 {
                match file.read(&mut byte) {
                    Ok(0) => break,
                    Ok(_) => {
                        if byte[0] == b'\n' {
                            break;
                        }
                        buf.push(byte[0]);
                    }
                    Err(e) => return Err(e.to_string()),
                }
            }
            let got = std::str::from_utf8(&buf).unwrap_or("").trim();
            if !constant_time_eq(got.as_bytes(), nonce_clone.as_bytes()) {
                DisconnectNamedPipe(h);
                return Err("命名管道校验口令不匹配，已中止".to_string());
            }
            file.write_all(&payload_bytes).map_err(|e| e.to_string())?;
            file.flush().map_err(|e| e.to_string())?;
            drop(file);
        }
        Ok(())
    });

    let args = format!(
        "service install-worker --data-dir \"{}\" --pipe \"{}\" --nonce \"{}\"",
        quote_arg_inner(&data_dir.to_string_lossy()),
        pipe_short,
        nonce
    );
    let exec_res = run_elevated_and_wait(exe_path, &args);
    // If UAC was cancelled or failed, open/close the pipe from client side to unblock server thread.
    if exec_res.is_err() {
        let _ = open_pipe_client(&pipe_path);
        let _ = server_thread.join();
        return exec_res;
    }
    match server_thread.join() {
        Ok(res) => res?,
        Err(_) => return Err("命名管道校验线程异常终止".to_string()),
    }
    Ok(())
}

pub fn run_install_worker(
    exe_path: &Path,
    data_dir: &Path,
    pipe_short: &str,
    nonce: &str,
) -> Result<(), String> {
    if !is_elevated() {
        return Err("需要管理员权限才能安装 Windows 服务".to_string());
    }
    if pipe_short.contains(['\\', '/', '.']) || pipe_short.is_empty() {
        return Err("无效的管道名称".to_string());
    }
    let pipe_path = format!(r"\\.\pipe\{pipe_short}");
    let mut file = open_pipe_client(&pipe_path)?;
    file.write_all(format!("{nonce}\n").as_bytes())
        .map_err(|e| e.to_string())?;
    file.flush().map_err(|e| e.to_string())?;
    let mut payload = String::new();
    file.read_to_string(&mut payload).map_err(|e| e.to_string())?;
    drop(file);

    let (owner_sid, accounts_body) = payload.split_once('\n').unwrap_or(("", ""));
    install_worker_apply(exe_path, data_dir, accounts_body, owner_sid.trim())
}

fn install_worker_apply(
    exe_path: &Path,
    data_dir: &Path,
    accounts_body: &str,
    owner_sid: &str,
) -> Result<(), String> {
    fs::create_dir_all(data_dir).map_err(|e| e.to_string())?;

    // Save owner SID so the service grants IPC access to the installing user.
    if !owner_sid.is_empty() {
        let sid_path = data_dir.join(SERVICE_OWNER_SID_FILE);
        atomic_write(&sid_path, owner_sid.as_bytes(), Some(&|p| { let _ = restrict_file_service_only(p); }))
            .map_err(|e| format!("写入服务所有者 SID 失败：{e}"))?;
    }

    // Encrypt accounts directly in memory using DPAPI LOCAL_MACHINE (independent entropy,
    // SYSTEM/Admin ACL only) so plaintext never touches disk.
    let svc_acc_path = data_dir.join(SERVICE_ACCOUNTS_FILE);
    let svc_store = AccountStore::new(
        svc_acc_path,
        Arc::new(DpapiProtector::machine()),
        Some(Arc::new(|p: &Path| { let _ = restrict_file_service_only(p); })),
    );
    let mut inputs = Vec::new();
    for line in accounts_body.lines() {
        let trimmed = line.trim_end_matches('\r');
        if trimmed.trim().is_empty() || trimmed.trim_start().starts_with('#') {
            continue;
        }
        let parts: Vec<&str> = trimmed.split('|').collect();
        if parts.len() >= 3 {
            inputs.push(AccountInput {
                id: parts[0].trim().to_string(),
                carrier: parts[1].trim().to_string(),
                password: parts[2].to_string(),
                name: parts.get(3).map(|s| s.trim().to_string()).unwrap_or_default(),
                keep_password: false,
                prev_id: String::new(),
            });
        }
    }
    svc_store
        .save_inputs(&inputs)
        .map_err(|e| format!("写入加密服务账号表失败：{e}"))?;

    let bin_path = format!(
        "\"{}\" service run --data-dir \"{}\"",
        quote_arg_inner(&exe_path.to_string_lossy()),
        quote_arg_inner(&data_dir.to_string_lossy())
    );

    unsafe {
        let scm = OpenSCManagerW(ptr::null(), ptr::null(), SC_MANAGER_ALL_ACCESS);
        if scm.is_null() {
            return Err("无法以管理员权限打开 Windows 服务管理器".to_string());
        }
        let name_w = to_wide(SERVICE_NAME);
        let disp_w = to_wide(SERVICE_DISPLAY);
        let bin_w = to_wide(&bin_path);

        let mut svc = OpenServiceW(scm, name_w.as_ptr(), SERVICE_ALL_ACCESS);
        if !svc.is_null() {
            stop_and_wait(svc);
            let _ = DeleteService(svc);
            CloseServiceHandle(svc);
            thread::sleep(Duration::from_millis(300));
        }

        // Retry when SCM briefly reports ERROR_SERVICE_MARKED_FOR_DELETE (1072).
        let mut last_err = 0u32;
        svc = ptr::null_mut();
        for attempt in 0..25 {
            svc = CreateServiceW(
                scm,
                name_w.as_ptr(),
                disp_w.as_ptr(),
                SERVICE_ALL_ACCESS,
                SERVICE_WIN32_OWN_PROCESS,
                SERVICE_AUTO_START,
                SERVICE_ERROR_NORMAL,
                bin_w.as_ptr(),
                ptr::null(),
                ptr::null_mut(),
                ptr::null(),
                ptr::null(), // LocalSystem
                ptr::null(),
            );
            if !svc.is_null() {
                break;
            }
            last_err = GetLastError();
            if last_err == 1072 && attempt < 24 {
                thread::sleep(Duration::from_millis(200));
                continue;
            }
            break;
        }
        if svc.is_null() {
            CloseServiceHandle(scm);
            return Err(format!("CreateServiceW 失败（错误码 {last_err}）"));
        }

        let mut desc_w = to_wide(SERVICE_DESC);
        let desc = SERVICE_DESCRIPTIONW {
            lpDescription: desc_w.as_mut_ptr(),
        };
        ChangeServiceConfig2W(svc, SERVICE_CONFIG_DESCRIPTION, &desc as *const _ as _);

        let start_ok = StartServiceW(svc, 0, ptr::null());
        let start_err = GetLastError();
        CloseServiceHandle(svc);
        CloseServiceHandle(scm);
        if start_ok == 0 {
            return Err(format!("服务已注册但启动失败（错误码 {start_err}）"));
        }
    }
    Ok(())
}

pub fn uninstall_elevated(exe_path: &Path, data_dir: &Path) -> Result<(), String> {
    if is_elevated() {
        return run_uninstall_worker(data_dir);
    }
    let args = format!(
        "service uninstall-worker --data-dir \"{}\"",
        quote_arg_inner(&data_dir.to_string_lossy())
    );
    run_elevated_and_wait(exe_path, &args)
}

pub fn run_uninstall_worker(data_dir: &Path) -> Result<(), String> {
    if !is_elevated() {
        return Err("需要管理员权限才能卸载 Windows 服务".to_string());
    }
    unsafe {
        let scm = OpenSCManagerW(ptr::null(), ptr::null(), SC_MANAGER_ALL_ACCESS);
        if scm.is_null() {
            let err = GetLastError();
            return Err(format!("无法打开 Windows 服务管理器（错误码 {err}）"));
        }
        let name_w = to_wide(SERVICE_NAME);
        let svc = OpenServiceW(scm, name_w.as_ptr(), SERVICE_ALL_ACCESS);
        if svc.is_null() {
            let err = GetLastError();
            CloseServiceHandle(scm);
            // ERROR_SERVICE_DOES_NOT_EXIST = 1060
            if err != 1060 {
                return Err(format!("打开服务失败（错误码 {err}）"));
            }
        } else {
            stop_and_wait(svc);
            let del_ok = DeleteService(svc);
            let del_err = GetLastError();
            CloseServiceHandle(svc);
            CloseServiceHandle(scm);
            // ERROR_SERVICE_MARKED_FOR_DELETE = 1072 is effectively deleted once handles close.
            if del_ok == 0 && del_err != 1072 {
                return Err(format!("删除服务失败（错误码 {del_err}）"));
            }
        }
    }
    let _ = fs::remove_file(data_dir.join(SERVICE_ACCOUNTS_FILE));
    let _ = fs::remove_file(data_dir.join(SERVICE_OWNER_SID_FILE));
    Ok(())
}

/// Escapes trailing backslashes so wrapping a Windows path in `"..."` never escapes the closing quote.
fn quote_arg_inner(raw: &str) -> String {
    let trimmed = raw.trim_end_matches(['\r', '\n']);
    let bs_count = trimmed.bytes().rev().take_while(|&b| b == b'\\').count();
    if bs_count > 0 {
        format!("{trimmed}{}", "\\".repeat(bs_count))
    } else {
        trimmed.to_string()
    }
}

unsafe fn stop_and_wait(svc: SC_HANDLE) {
    let mut status: SERVICE_STATUS = std::mem::zeroed();
    let _ = ControlService(svc, SERVICE_CONTROL_STOP, &mut status);
    let deadline = Instant::now() + Duration::from_secs(10);
    while Instant::now() < deadline {
        let mut ssp: SERVICE_STATUS_PROCESS = std::mem::zeroed();
        let mut needed = 0u32;
        if QueryServiceStatusEx(
            svc,
            SC_STATUS_PROCESS_INFO,
            &mut ssp as *mut _ as *mut u8,
            std::mem::size_of::<SERVICE_STATUS_PROCESS>() as u32,
            &mut needed,
        ) == 0
            || ssp.dwCurrentState == SERVICE_STOPPED
        {
            break;
        }
        thread::sleep(Duration::from_millis(200));
    }
}

fn create_secure_pipe(path: &str, sddl: &str) -> Result<HANDLE, String> {
    unsafe {
        let sddl_w = to_wide(sddl);
        let mut sd: *mut SECURITY_DESCRIPTOR = ptr::null_mut();
        if ConvertStringSecurityDescriptorToSecurityDescriptorW(
            sddl_w.as_ptr(),
            SDDL_REVISION_1,
            &mut sd as *mut _ as _,
            ptr::null_mut(),
        ) == 0
        {
            return Err("构建命名管道安全描述符失败".to_string());
        }
        let sa = SECURITY_ATTRIBUTES {
            nLength: std::mem::size_of::<SECURITY_ATTRIBUTES>() as u32,
            lpSecurityDescriptor: sd as _,
            bInheritHandle: 0,
        };
        let path_w = to_wide(path);
        let h = CreateNamedPipeW(
            path_w.as_ptr(),
            PIPE_ACCESS_DUPLEX | FILE_FLAG_FIRST_PIPE_INSTANCE,
            PIPE_TYPE_BYTE | PIPE_READMODE_BYTE | PIPE_WAIT | PIPE_REJECT_REMOTE_CLIENTS,
            1,
            64 * 1024,
            64 * 1024,
            5000,
            &sa,
        );
        LocalFree(sd as _);
        if h.is_null() || h == INVALID_HANDLE_VALUE {
            return Err(format!("CreateNamedPipeW 失败（错误码 {}）", GetLastError()));
        }
        Ok(h)
    }
}

fn open_pipe_client(path: &str) -> Result<fs::File, String> {
    let w = to_wide(path);
    unsafe {
        let mut last_err = 0u32;
        for attempt in 0..15 {
            let h = CreateFileW(
                w.as_ptr(),
                GENERIC_READ | GENERIC_WRITE,
                0,
                ptr::null(),
                OPEN_EXISTING,
                FILE_ATTRIBUTE_NORMAL,
                ptr::null_mut(),
            );
            if !h.is_null() && h != INVALID_HANDLE_VALUE {
                return Ok(fs::File::from_raw_handle(h as _));
            }
            last_err = GetLastError();
            // ERROR_PIPE_BUSY = 231
            if last_err == 231 && attempt < 14 {
                thread::sleep(Duration::from_millis(200));
                continue;
            }
            break;
        }
        Err(format!("连接提权命名管道失败（错误码 {last_err}）"))
    }
}

fn run_elevated_and_wait(exe_path: &Path, args: &str) -> Result<(), String> {
    let verb = to_wide("runas");
    let file = to_wide(&exe_path.to_string_lossy());
    let params = to_wide(args);
    let mut sei: SHELLEXECUTEINFOW = unsafe { std::mem::zeroed() };
    sei.cbSize = std::mem::size_of::<SHELLEXECUTEINFOW>() as u32;
    sei.fMask = SEE_MASK_NOCLOSEPROCESS;
    sei.lpVerb = verb.as_ptr();
    sei.lpFile = file.as_ptr();
    sei.lpParameters = params.as_ptr();
    sei.nShow = SW_HIDE;

    unsafe {
        if ShellExecuteExW(&mut sei) == 0 || sei.hProcess.is_null() {
            return Err("未获得管理员权限（UAC 已取消或被拒绝）".to_string());
        }
        WaitForSingleObject(sei.hProcess, INFINITE);
        let mut code = 1u32;
        GetExitCodeProcess(sei.hProcess, &mut code);
        CloseHandle(sei.hProcess);
        if code != 0 {
            return Err(format!("管理员操作失败（退出码 {code}）"));
        }
    }
    Ok(())
}

// ---- SCM Service Dispatcher ----

type ServiceRunner = Box<dyn Fn(PathBuf, Arc<AtomicBool>) + Send + Sync>;

static SVC_DATA_DIR: OnceLock<PathBuf> = OnceLock::new();
static SVC_RUNNER: OnceLock<ServiceRunner> = OnceLock::new();
static SVC_STOP: OnceLock<Arc<AtomicBool>> = OnceLock::new();
static SVC_STOP_CV: OnceLock<Arc<(Mutex<bool>, Condvar)>> = OnceLock::new();
static SVC_STATUS_HANDLE: OnceLock<usize> = OnceLock::new();

pub fn wait_for_stop() {
    if let Some(pair) = SVC_STOP_CV.get() {
        let mut g = pair.0.lock().unwrap();
        while !*g {
            g = pair.1.wait(g).unwrap();
        }
    }
}

pub fn dispatch<F>(data_dir: PathBuf, runner: F) -> Result<(), String>
where
    F: Fn(PathBuf, Arc<AtomicBool>) + Send + Sync + 'static,
{
    let _ = SVC_DATA_DIR.set(data_dir);
    let _ = SVC_RUNNER.set(Box::new(runner));
    let _ = SVC_STOP.set(Arc::new(AtomicBool::new(false)));
    let _ = SVC_STOP_CV.set(Arc::new((Mutex::new(false), Condvar::new())));
    let mut name_w = to_wide(SERVICE_NAME);
    let table = [
        SERVICE_TABLE_ENTRYW {
            lpServiceName: name_w.as_mut_ptr(),
            lpServiceProc: Some(service_main),
        },
        SERVICE_TABLE_ENTRYW {
            lpServiceName: ptr::null_mut(),
            lpServiceProc: None,
        },
    ];
    let ok = unsafe { StartServiceCtrlDispatcherW(table.as_ptr()) };
    if ok == 0 {
        Err(format!("StartServiceCtrlDispatcherW 失败（错误码 {}）", unsafe { GetLastError() }))
    } else {
        Ok(())
    }
}

unsafe extern "system" fn service_ctrl(
    control: u32,
    _event_type: u32,
    _event_data: *mut core::ffi::c_void,
    _context: *mut core::ffi::c_void,
) -> u32 {
    match control {
        SERVICE_CONTROL_STOP | SERVICE_CONTROL_SHUTDOWN => {
            // Report STOP_PENDING before waking service_main so SCM doesn't race with STOPPED.
            report_status(SERVICE_STOP_PENDING, 0, 5000);
            if let Some(stop) = SVC_STOP.get() {
                stop.store(true, Ordering::SeqCst);
            }
            if let Some(pair) = SVC_STOP_CV.get() {
                let mut g = pair.0.lock().unwrap();
                *g = true;
                pair.1.notify_all();
            }
            0
        }
        SERVICE_CONTROL_INTERROGATE => 0,
        _ => 120, // ERROR_CALL_NOT_IMPLEMENTED
    }
}

unsafe extern "system" fn service_main(_argc: u32, _argv: *mut *mut u16) {
    let name_w = to_wide(SERVICE_NAME);
    let h: SERVICE_STATUS_HANDLE =
        RegisterServiceCtrlHandlerExW(name_w.as_ptr(), Some(service_ctrl), ptr::null_mut());
    if h.is_null() {
        return;
    }
    let _ = SVC_STATUS_HANDLE.set(h as usize);
    report_status(SERVICE_START_PENDING, 0, 5000);
    report_status(SERVICE_RUNNING, 0, 0);

    if let (Some(dir), Some(runner), Some(stop)) = (SVC_DATA_DIR.get(), SVC_RUNNER.get(), SVC_STOP.get()) {
        runner(dir.clone(), stop.clone());
    }

    report_status(SERVICE_STOPPED, 0, 0);
}

unsafe fn report_status(state: u32, exit_code: u32, wait_hint: u32) {
    let Some(&raw) = SVC_STATUS_HANDLE.get() else { return };
    let h = raw as SERVICE_STATUS_HANDLE;
    let controls = if state == SERVICE_RUNNING { 0x1 | 0x4 } else { 0 }; // ACCEPT_STOP | ACCEPT_SHUTDOWN only while running
    let st = SERVICE_STATUS {
        dwServiceType: SERVICE_WIN32_OWN_PROCESS,
        dwCurrentState: state,
        dwControlsAccepted: controls,
        dwWin32ExitCode: exit_code,
        dwServiceSpecificExitCode: 0,
        dwCheckPoint: 0,
        dwWaitHint: wait_hint,
    };
    let _ = SetServiceStatus(h, &st);
}
