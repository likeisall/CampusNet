import ctypes
import ctypes.wintypes as wt
import os
import subprocess
import sys
import time

class PROCESS_MEMORY_COUNTERS_EX(ctypes.Structure):
    _fields_ = [
        ("cb", wt.DWORD),
        ("PageFaultCount", wt.DWORD),
        ("PeakWorkingSetSize", ctypes.c_size_t),
        ("WorkingSetSize", ctypes.c_size_t),
        ("QuotaPeakPagedPoolUsage", ctypes.c_size_t),
        ("QuotaPagedPoolUsage", ctypes.c_size_t),
        ("QuotaPeakNonPagedPoolUsage", ctypes.c_size_t),
        ("QuotaNonPagedPoolUsage", ctypes.c_size_t),
        ("PagefileUsage", ctypes.c_size_t),
        ("PeakPagefileUsage", ctypes.c_size_t),
        ("PrivateUsage", ctypes.c_size_t),
    ]

psapi = ctypes.WinDLL("psapi.dll")
kernel32 = ctypes.WinDLL("kernel32.dll")
PROCESS_QUERY_LIMITED_INFORMATION = 0x1000
PROCESS_VM_READ = 0x0010

def sample(pid):
    h = kernel32.OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION | PROCESS_VM_READ, False, pid)
    if not h:
        h = kernel32.OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, False, pid)
    if not h:
        return None
    try:
        pmc = PROCESS_MEMORY_COUNTERS_EX()
        pmc.cb = ctypes.sizeof(pmc)
        ok = psapi.GetProcessMemoryInfo(h, ctypes.byref(pmc), pmc.cb)
        ct = wt.FILETIME()
        et = wt.FILETIME()
        kt = wt.FILETIME()
        ut = wt.FILETIME()
        kernel32.GetProcessTimes(h, ctypes.byref(ct), ctypes.byref(et), ctypes.byref(kt), ctypes.byref(ut))
        k_ms = ((kt.dwHighDateTime << 32) | kt.dwLowDateTime) / 10000.0
        u_ms = ((ut.dwHighDateTime << 32) | ut.dwLowDateTime) / 10000.0
        if not ok:
            return None
        return pmc.PrivateUsage / (1024 * 1024), pmc.WorkingSetSize / (1024 * 1024), k_ms + u_ms
    finally:
        kernel32.CloseHandle(h)

def main():
    if len(sys.argv) < 3:
        print("Usage: bench.py <exe> <cwd> [args...]", file=sys.stderr)
        sys.exit(2)
    exe = sys.argv[1]
    cwd = sys.argv[2]
    args = sys.argv[3:]
    env = os.environ.copy()
    p = subprocess.Popen(
        [exe] + args,
        cwd=cwd,
        env=env,
        stdin=subprocess.DEVNULL,
        stdout=subprocess.DEVNULL,
        stderr=subprocess.DEVNULL,
        creationflags=0x00000008,  # DETACHED_PROCESS
    )
    print(f"Started PID={p.pid}: {exe} {' '.join(args)}", flush=True)
    for t in (2, 5, 10):
        time.sleep(t if t == 2 else (3 if t == 5 else 5))
        rc = p.poll()
        if rc is not None:
            print(f"  @{t}s: EXITED rc={rc}", flush=True)
            return
        st = sample(p.pid)
        if st:
            print(f"  @{t}s: Private={st[0]:.2f} MB  WS={st[1]:.2f} MB  CPU={st[2]:.1f} ms", flush=True)
        else:
            print(f"  @{t}s: sample failed", flush=True)
    p.terminate()
    try:
        p.wait(timeout=3)
    except subprocess.TimeoutExpired:
        p.kill()

if __name__ == "__main__":
    main()
