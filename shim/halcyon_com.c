// Halcyon.com — tiny Windows CUI shim beside Halcyon.exe (similar to magpie.com).
// Windows PATHEXT prioritizes .COM over .EXE, so typing `Halcyon status --json`
// in cmd/PowerShell runs synchronously with inherited stdio & pipes, while
// double-clicking Halcyon.exe (or launching `-background`/`ui`/`panel`) keeps
// zero console flash.
#ifndef UNICODE
#define UNICODE
#endif
#ifndef _UNICODE
#define _UNICODE
#endif
#define WIN32_LEAN_AND_MEAN
#include <windows.h>

static int is_space(wchar_t c) {
    return c == L' ' || c == L'\t';
}

static const wchar_t* skip_argv0(const wchar_t* cmd) {
    if (!cmd) return L"";
    while (is_space(*cmd)) cmd++;
    if (*cmd == L'"') {
        cmd++;
        while (*cmd && *cmd != L'"') cmd++;
        if (*cmd == L'"') cmd++;
    } else {
        while (*cmd && !is_space(*cmd)) cmd++;
    }
    while (is_space(*cmd)) cmd++;
    return cmd;
}

static int ieq(const wchar_t* a, const wchar_t* b) {
    return CompareStringOrdinal(a, -1, b, -1, TRUE) == CSTR_EQUAL;
}

static int should_detach(int argc, wchar_t** argv) {
    if (argc <= 1) return 1;
    const wchar_t* a1 = argv[1];
    if (ieq(a1, L"-background") || ieq(a1, L"--background") || ieq(a1, L"ui") || ieq(a1, L"panel") || ieq(a1, L"tray")) {
        return 1;
    }
    if (ieq(a1, L"daemon")) {
        for (int i = 2; i < argc; i++) {
            if (ieq(argv[i], L"--headless") || ieq(argv[i], L"--foreground") || ieq(argv[i], L"-h") || ieq(argv[i], L"--help")) {
                return 0;
            }
        }
        return 1;
    }
    return 0;
}

static BOOL WINAPI ignore_ctrl(DWORD ctrl_type) {
    (void)ctrl_type;
    return TRUE;
}

int wmain(int argc, wchar_t** argv) {
    wchar_t self[32768];
    DWORD n = GetModuleFileNameW(NULL, self, 32768);
    if (n == 0 || n >= 32760) return 1;

    // Replace trailing .com (or filename) with Halcyon.exe in same directory.
    wchar_t* slash = NULL;
    for (DWORD i = 0; i < n; i++) {
        if (self[i] == L'\\' || self[i] == L'/') slash = &self[i];
    }
    const wchar_t* target_name = L"Halcyon.exe";
    wchar_t exe[32768];
    if (slash) {
        size_t dir_len = (size_t)(slash - self + 1);
        for (size_t i = 0; i < dir_len; i++) exe[i] = self[i];
        size_t j = 0;
        while (target_name[j] && dir_len + j < 32767) {
            exe[dir_len + j] = target_name[j];
            j++;
        }
        exe[dir_len + j] = L'\0';
    } else {
        lstrcpynW(exe, target_name, 32768);
    }

    const wchar_t* rest = skip_argv0(GetCommandLineW());
    size_t exe_len = (size_t)lstrlenW(exe);
    size_t rest_len = (size_t)lstrlenW(rest);
    size_t buf_len = exe_len + rest_len + 8;
    if (buf_len > 32768) {
        const char* err_utf8 = "Halcyon.com: command line exceeds 32767 characters\r\n";
        DWORD written = 0;
        WriteFile(GetStdHandle(STD_ERROR_HANDLE), err_utf8, (DWORD)lstrlenA(err_utf8), &written, NULL);
        return 127;
    }
    wchar_t* cmdline = (wchar_t*)HeapAlloc(GetProcessHeap(), 0, buf_len * sizeof(wchar_t));
    if (!cmdline) return 1;

    size_t p = 0;
    cmdline[p++] = L'"';
    for (size_t i = 0; i < exe_len; i++) cmdline[p++] = exe[i];
    cmdline[p++] = L'"';
    if (rest_len > 0) {
        cmdline[p++] = L' ';
        for (size_t i = 0; i < rest_len; i++) cmdline[p++] = rest[i];
    }
    cmdline[p] = L'\0';

    int detach = should_detach(argc, argv);
    STARTUPINFOW si;
    ZeroMemory(&si, sizeof(si));
    si.cb = sizeof(si);
    PROCESS_INFORMATION pi;
    ZeroMemory(&pi, sizeof(pi));

    DWORD flags = CREATE_UNICODE_ENVIRONMENT;
    BOOL inherit = FALSE;
    if (!detach) {
        si.dwFlags = STARTF_USESTDHANDLES;
        si.hStdInput = GetStdHandle(STD_INPUT_HANDLE);
        si.hStdOutput = GetStdHandle(STD_OUTPUT_HANDLE);
        si.hStdError = GetStdHandle(STD_ERROR_HANDLE);
        inherit = TRUE;
        SetConsoleCtrlHandler(ignore_ctrl, TRUE);
    }

    BOOL ok = CreateProcessW(exe, cmdline, NULL, NULL, inherit, flags, NULL, NULL, &si, &pi);
    HeapFree(GetProcessHeap(), 0, cmdline);
    if (!ok) {
        const wchar_t* msg = L"Halcyon.com: failed to launch Halcyon.exe\r\n";
        const char* msg_utf8 = "Halcyon.com: failed to launch Halcyon.exe\r\n";
        HANDLE h_err = GetStdHandle(STD_ERROR_HANDLE);
        DWORD written = 0;
        if (!WriteConsoleW(h_err, msg, (DWORD)lstrlenW(msg), &written, NULL)) {
            WriteFile(h_err, msg_utf8, (DWORD)lstrlenA(msg_utf8), &written, NULL);
        }
        return 127;
    }

    DWORD exit_code = 0;
    if (!detach) {
        WaitForSingleObject(pi.hProcess, INFINITE);
        GetExitCodeProcess(pi.hProcess, &exit_code);
    }
    CloseHandle(pi.hThread);
    CloseHandle(pi.hProcess);
    return (int)exit_code;
}
