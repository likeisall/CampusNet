using System.Runtime.InteropServices;
using CampusNet.App.Services;
using CampusNet.Core.Models;
using CampusNet.Core.Services;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

namespace CampusNet.App;

public static partial class Program
{
    private const string MutexName = @"Local\CampusNet-AutoLogin";
    private const string ShowEventName = @"Local\CampusNet-ShowSettings";

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AttachConsole(int dwProcessId);

    [STAThread]
    public static int Main(string[] args)
    {
        var flags = new HashSet<string>(args.Select(a => a.Trim().TrimStart('-').ToLowerInvariant()));
        var isCliMode = flags.Contains("diag") || flags.Contains("discover") || flags.Contains("once") || flags.Contains("force")
            || flags.Contains("install") || flags.Contains("uninstall") || flags.Contains("version")
            || flags.Contains("h") || flags.Contains("help");

        if (isCliMode)
        {
            AttachConsole(-1);
            return RunCli(flags);
        }

        var exePath = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "CampusNet.exe");
        var baseDir = Path.GetDirectoryName(exePath) ?? AppContext.BaseDirectory;
        var background = flags.Contains("background");
        var allowMulti = flags.Contains("allow-multi");

        Mutex? singleMutex = null;
        EventWaitHandle? showSignal = null;
        var mutexReleased = 0;

        void ReleaseSingleInstance()
        {
            if (Interlocked.Exchange(ref mutexReleased, 1) != 0)
                return;
            var mutex = Interlocked.Exchange(ref singleMutex, null);
            if (mutex is not null)
            {
                try { mutex.ReleaseMutex(); } catch { }
                try { mutex.Dispose(); } catch { }
            }
        }

        if (!allowMulti)
        {
            try
            {
                singleMutex = new Mutex(true, MutexName, out var createdNew);
                if (!createdNew)
                {
                    if (!background)
                    {
                        try
                        {
                            using var existingSignal = EventWaitHandle.OpenExisting(ShowEventName);
                            existingSignal.Set();
                        }
                        catch { }
                    }
                    try { singleMutex.Dispose(); } catch { }
                    singleMutex = null;
                    return 0;
                }
                showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
            }
            catch (UnauthorizedAccessException)
            {
                try { showSignal?.Dispose(); } catch { }
                ReleaseSingleInstance();
                AttachConsole(-1);
                try { Console.Error.WriteLine("[INFO] 检测到已有 CampusNet 实例正在运行（可能处于更高权限），已退出。"); } catch { }
                return 0;
            }
            catch
            {
                try { showSignal?.Dispose(); } catch { }
                ReleaseSingleInstance();
                throw;
            }
        }

        try
        {
            WinRT.ComWrappersSupport.InitializeComWrappers();
            var runtime = new AppRuntime(baseDir, exePath, background, showSignal);
            runtime.SetSingleInstanceRelease(ReleaseSingleInstance);
            Application.Start(p =>
            {
                var syncCtx = new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread());
                SynchronizationContext.SetSynchronizationContext(syncCtx);
                _ = new App();
            });
            return 0;
        }
        finally
        {
            try { AppRuntime.Current?.StopDaemon(); } catch { }
            ReleaseSingleInstance();
            try { showSignal?.Dispose(); } catch { }
        }
    }

    private static int RunCli(HashSet<string> flags)
    {
        var exePath = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "CampusNet.exe");
        var baseDir = Path.GetDirectoryName(exePath) ?? AppContext.BaseDirectory;

        if (flags.Contains("version"))
        {
            Console.WriteLine($"CampusNet v{AppRuntime.Version}");
            return 0;
        }

        if (flags.Contains("h") || flags.Contains("help"))
        {
            Console.WriteLine("用法: CampusNet.exe [-background | -diag | -discover | -once | -force | -install | -uninstall | -version | -allow-multi | -h | -help]");
            return 0;
        }

        var autostart = new AutostartService(exePath);
        if (flags.Contains("install"))
        {
            var (ok, err) = autostart.SetEnabled(true);
            Console.WriteLine(ok ? "[OK] 已启用开机自启。" : $"[ERROR] 启用自启失败：{err}");
            return ok ? 0 : 1;
        }
        if (flags.Contains("uninstall"))
        {
            var (installed, err) = autostart.SetEnabled(false);
            Console.WriteLine(!installed ? "[OK] 已关闭开机自启。" : $"[ERROR] 关闭自启失败：{err}");
            return !installed ? 0 : 1;
        }

        var log = new LogService(Path.Combine(baseDir, "campusnet.log"));
        log.SetConsole(true);
        var (cfg, cfgErr) = AppConfig.Load(Path.Combine(baseDir, "config.json"));
        if (cfgErr is not null)
            Console.WriteLine($"[WARN] 读取 config.json 失败：{cfgErr.Message}");

        var store = new AccountStore(Path.Combine(baseDir, "accounts.txt"));
        var resolver = new NetAddrResolver(cfg.PortalHost, cfg.PortalPort, cfg.WlanUserIP, cfg.WlanUserMAC);
        using var engine = new LoginEngine(cfg, store, resolver, log, new ConsoleNotifier());

        var timeout = (flags.Contains("once") || flags.Contains("force"))
            ? TimeSpan.FromSeconds(180)
            : TimeSpan.FromSeconds(60);
        using var cliCts = new CancellationTokenSource(timeout);
        ConsoleCancelEventHandler cancelHandler = (_, e) =>
        {
            e.Cancel = true;
            try { cliCts.Cancel(); } catch { }
        };
        Console.CancelKeyPress += cancelHandler;

        try
        {
            if (flags.Contains("discover"))
            {
                using var discovery = new PortalDiscoveryService();
                var res = discovery.DiscoverAsync(new PortalDiscoveryOptions(
                    ExistingPortalHost: cfg.PortalHost,
                    ExistingPortalPort: cfg.PortalPort,
                    ExistingSelfServiceUrl: cfg.SelfServiceUrl,
                    CaptiveProbeUrls: cfg.ProbeURLs), cliCts.Token).GetAwaiter().GetResult();

                Console.WriteLine("=== 校园网门户自动探测（只读） ===");
                Console.WriteLine($"  登录门户: {(res.PortalFound ? $"{res.PortalHost}:{res.PortalPort} (jsVersion={res.JsVersion})" : "未发现")}");
                if (res.PortalFound)
                {
                    Console.WriteLine(res.ProtocolWarnings.Count == 0
                        ? "  协议参数: [OK] login_method=1, en_md5=0, account_prefix=0"
                        : "  协议告警: " + string.Join("；", res.ProtocolWarnings));
                }
                Console.WriteLine($"  自助服务: {(res.SelfServiceFound ? $"{res.SelfServiceUrl} ({res.SelfServiceSource})" : "未发现")}");
                foreach (var note in res.Notes)
                    Console.WriteLine($"  · {note}");
                return res.PortalFound ? 0 : 1;
            }

            if (flags.Contains("diag"))
            {
                var res = engine.RunDiagAsync(cliCts.Token).GetAwaiter().GetResult();
                Console.WriteLine("=== 校园网诊断（只读，不发登录请求） ===");
                foreach (var p in res.ProbeResults)
                    Console.WriteLine($"  {(p.Online ? "[OK]" : "[--]")} {p.Url} -> {p.Reason}");
                Console.WriteLine($"  门户可达 ({cfg.PortalHost}:{cfg.PortalPort}): {(res.PortalOK ? "是" : "否")}");
                Console.WriteLine($"  已配置账号数: {res.Accounts}");
                if (res.SelfCheck.Count == 0)
                    Console.WriteLine("  门户参数自检: [OK] 全部兼容 (login_method=1, en_md5=0, account_prefix=0)");
                else
                    foreach (var issue in res.SelfCheck) Console.WriteLine($"  [WARN] {issue}");
                return 0;
            }

            if (flags.Contains("once") || flags.Contains("force"))
            {
                var force = flags.Contains("force");
                engine.CycleOnceAsync(force, cliCts.Token).GetAwaiter().GetResult();
                var st = engine.GetStatus();
                Console.WriteLine($"结果: {st.StateText} | 账号: {st.AccountText} | IP: {st.IP}");
                return st.State == EngineState.Online ? 0 : 1;
            }

            return 0;
        }
        catch (OperationCanceledException)
        {
            Console.WriteLine("[WARN] 操作已取消或超时。");
            return 130;
        }
        finally
        {
            Console.CancelKeyPress -= cancelHandler;
        }
    }

    private sealed class ConsoleNotifier : INotifier
    {
        public void Notify(string accent, string title, IReadOnlyList<string> lines)
        {
            Console.WriteLine($"[NOTIFY:{accent}] {title} — {string.Join(" | ", lines)}");
        }
    }
}
