using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Reflection;
using CampusNet.Core.Models;
using CampusNet.Core.Services;
using Microsoft.Win32;

namespace CampusNet.App.Services;

public sealed record SelfServiceSnapshot(SelfServiceFetchResult Result, string Uid);

public sealed class AppRuntime
{
    public static string Version { get; } = $"{ResolveBaseVersion()}-winui3";
    public static string ShortVersion { get; } = $"v{ResolveBaseVersion()}";

    private static string ResolveBaseVersion()
    {
        var raw = typeof(AppRuntime).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
            .InformationalVersion;
        if (!string.IsNullOrWhiteSpace(raw))
        {
            var plusIdx = raw.IndexOf('+');
            var clean = (plusIdx >= 0 ? raw[..plusIdx] : raw).Trim();
            if (!string.IsNullOrEmpty(clean))
                return clean;
        }
        return "2.2.2";
    }

    public static AppRuntime Current { get; private set; } = null!;

    public string BaseDir { get; }
    public string ExePath { get; }
    public string ConfigPath { get; }
    public string AccountsPath { get; }
    public string LogPath { get; }
    public bool StartInBackground { get; }
    public EventWaitHandle? ShowSettingsSignal { get; }

    public LogService Log { get; }
    public AccountStore Store { get; }
    public NetAddrResolver Resolver { get; }
    public ToastNotificationService Notifier { get; }
    public AutostartService Autostart { get; }
    public LoginEngine Engine { get; }
    public SelfServiceClient SelfService { get; }
    public NetworkTrafficMonitor TrafficMonitor { get; } = new(historyCapacity: 48);
    public CancellationTokenSource DaemonCts { get; } = new();

    private readonly HttpClient _portalStatusHttp = PortalClient.CreateDefaultClient();
    private readonly object _debounceGate = new();
    private Timer? _netEventTimer;
    private string _pendingNetReason = "";
    private bool _eventsHooked;
    private int _bgPortalRefreshRunning;
    private int _stopped;
    private volatile bool _stopping;
    private Action? _releaseSingleInstance;

    public bool IsStopping => _stopping;

    private volatile PortalSessionInfo? _lastPortalSession;
    public PortalSessionInfo? LastPortalSession => _lastPortalSession;
    public event Action<PortalSessionInfo?>? PortalSessionChanged;

    private volatile SelfServiceSnapshot? _selfServiceSnapshot;
    public SelfServiceSnapshot? LastSelfServiceSnapshot => _selfServiceSnapshot;
    public SelfServiceFetchResult? LastSelfServiceResult => _selfServiceSnapshot?.Result;
    public string LastSelfServiceUid => _selfServiceSnapshot?.Uid ?? "";
    public event Action<SelfServiceFetchResult?, string>? SelfServiceChanged;

    public AppRuntime(string baseDir, string exePath, bool startInBackground, EventWaitHandle? showSignal)
    {
        BaseDir = baseDir;
        ExePath = exePath;
        StartInBackground = startInBackground;
        ShowSettingsSignal = showSignal;

        ConfigPath = Path.Combine(baseDir, "config.json");
        AccountsPath = Path.Combine(baseDir, "accounts.txt");
        LogPath = Path.Combine(baseDir, "campusnet.log");

        Log = new LogService(LogPath);
        var (cfg, cfgErr) = AppConfig.Load(ConfigPath);
        if (cfgErr is not null)
            Log.Warn($"读取 config.json 失败，已使用默认配置：{cfgErr.Message}");

        EnsureAccountsFileExists(AccountsPath);
        Store = new AccountStore(AccountsPath);
        Resolver = new NetAddrResolver(cfg.PortalHost, cfg.PortalPort, cfg.WlanUserIP, cfg.WlanUserMAC);
        Notifier = new ToastNotificationService(cfg.NotifyEnabled, Log);
        Autostart = new AutostartService(exePath);
        SelfService = new SelfServiceClient(cfg.SelfServiceUrl);
        Engine = new LoginEngine(cfg, Store, Resolver, Log, Notifier);
        Current = this;
    }

    public void StartDaemon()
    {
        Log.Info($"校园网自动登录 WinUI 3 版启动（v{Version}），配置目录：{BaseDir}");
        Notifier.Register();
        HookSystemEvents();
        Engine.StatusChanged += OnEngineStatusForBackgroundSync;

        _ = Task.Run(async () =>
        {
            try
            {
                await Engine.RunAsync(DaemonCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                Log.Error($"守护循环异常终止：{ex.Message}");
            }
        });
    }

    public void SetSingleInstanceRelease(Action releaseAction)
        => _releaseSingleInstance = releaseAction;

    public void ReleaseSingleInstance()
    {
        var action = Interlocked.Exchange(ref _releaseSingleInstance, null);
        if (action is not null)
        {
            try { action(); } catch { }
        }
    }

    public void RequestSwitchAccount(int index, string? expectedFull = null)
        => Engine.RequestSwitchAccount(index, expectedFull);

    public void StopDaemon()
    {
        if (Interlocked.Exchange(ref _stopped, 1) != 0)
            return;

        _stopping = true;
        try { DaemonCts.Cancel(); } catch { }

        Engine.StatusChanged -= OnEngineStatusForBackgroundSync;
        UnhookSystemEvents();
        try { Notifier.Unregister(); } catch { }
        try { Engine.Dispose(); } catch { }
        try { _portalStatusHttp.Dispose(); } catch { }
        _ = Task.Run(() => { try { SelfService.Dispose(); } catch { } });
        Log.Info("校园网自动登录已退出。");
    }

    private void HookSystemEvents()
    {
        if (_eventsHooked) return;
        _eventsHooked = true;
        try
        {
            NetworkChange.NetworkAddressChanged += OnNetworkAddressChanged;
            NetworkChange.NetworkAvailabilityChanged += OnNetworkAvailabilityChanged;
            SystemEvents.PowerModeChanged += OnPowerModeChanged;
        }
        catch (Exception ex)
        {
            Log.Warn($"注册网络与休眠唤醒监听失败（将回退为定时巡检）：{ex.Message}");
        }
    }

    private void UnhookSystemEvents()
    {
        if (_eventsHooked)
        {
            _eventsHooked = false;
            try { NetworkChange.NetworkAddressChanged -= OnNetworkAddressChanged; } catch { }
            try { NetworkChange.NetworkAvailabilityChanged -= OnNetworkAvailabilityChanged; } catch { }
            try { SystemEvents.PowerModeChanged -= OnPowerModeChanged; } catch { }
        }
        lock (_debounceGate)
        {
            _netEventTimer?.Dispose();
            _netEventTimer = null;
        }
    }

    private void OnNetworkAddressChanged(object? sender, EventArgs e)
    {
        ScheduleNetworkEvent("检测到网卡或 IP 变更", 1800);
    }

    private void OnNetworkAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs e)
    {
        if (e.IsAvailable)
            ScheduleNetworkEvent("检测到网络已接入", 1600);
    }

    private void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Resume)
            ScheduleNetworkEvent("检测到系统从休眠唤醒", 2500);
    }

    private void ScheduleNetworkEvent(string reason, int delayMs)
    {
        if (_stopping || DaemonCts.IsCancellationRequested) return;
        try { if (Engine.IsPaused) return; } catch { return; }

        lock (_debounceGate)
        {
            if (_stopping || DaemonCts.IsCancellationRequested) return;
            _pendingNetReason = reason;
            if (_netEventTimer is null)
            {
                _netEventTimer = new Timer(_ =>
                {
                    if (_stopping || DaemonCts.IsCancellationRequested) return;
                    string captured;
                    lock (_debounceGate)
                    {
                        if (_stopping) return;
                        captured = _pendingNetReason;
                    }
                    if (!_stopping && !DaemonCts.IsCancellationRequested && !string.IsNullOrEmpty(captured))
                    {
                        try { Engine.TriggerNetworkEvent(captured); } catch { }
                    }
                }, null, delayMs, Timeout.Infinite);
            }
            else
            {
                try { _netEventTimer.Change(delayMs, Timeout.Infinite); } catch (ObjectDisposedException) { }
            }
        }
    }

    private void OnEngineStatusForBackgroundSync(EngineStatus st)
    {
        if (_stopping || DaemonCts.IsCancellationRequested) return;
        if (st.State is EngineState.Paused or EngineState.NotOnCampus)
        {
            if (_lastPortalSession is not null)
            {
                _lastPortalSession = null;
                PortalSessionChanged?.Invoke(null);
            }
            return;
        }

        if (st.State != EngineState.Online) return;

        // 后台静默启动/在线时也自动拉一次门户状态，让托盘悬停和侧栏立即拿到真实在线账号名
        var needSync = _lastPortalSession is null
            || !_lastPortalSession.Online
            || (DateTimeOffset.Now - _lastPortalSession.FetchedAt) > TimeSpan.FromSeconds(25);
        if (!needSync) return;

        if (Interlocked.CompareExchange(ref _bgPortalRefreshRunning, 1, 0) != 0)
            return;

        _ = Task.Run(async () =>
        {
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(DaemonCts.Token);
                cts.CancelAfter(TimeSpan.FromSeconds(4));
                await RefreshPortalSessionAsync(cts.Token).ConfigureAwait(false);
            }
            catch { }
            finally
            {
                Interlocked.Exchange(ref _bgPortalRefreshRunning, 0);
            }
        });
    }

    public async Task<PortalSessionInfo?> RefreshPortalSessionAsync(CancellationToken ct = default)
    {
        try
        {
            var cfg = Engine.GetConfig();
            var client = new PortalClient(cfg, _portalStatusHttp);
            var info = await client.GetSessionStatusAsync(ct).ConfigureAwait(false);
            _lastPortalSession = info;
            PortalSessionChanged?.Invoke(info);
            return info;
        }
        catch
        {
            if (_stopping) return _lastPortalSession;
            try
            {
                if (Engine.GetStatus().State != EngineState.Online && _lastPortalSession is not null)
                {
                    _lastPortalSession = null;
                    PortalSessionChanged?.Invoke(null);
                }
            }
            catch { }
            return _lastPortalSession;
        }
    }

    public string GetSelfServiceDisplayHost()
    {
        var raw = AppConfig.NormalizeSelfServiceUrl(Engine.GetConfig().SelfServiceUrl);
        if (Uri.TryCreate(raw, UriKind.Absolute, out var uri))
        {
            return uri.IsDefaultPort ? uri.Host : $"{uri.Host}:{uri.Port}";
        }
        return "未配置";
    }

    public Account? ResolveAccountForSelfService(string? preferredUid = null)
    {
        var (list, _) = Store.Load();
        if (list.Count == 0) return null;

        var candidate = (preferredUid ?? "").Trim();
        if (string.IsNullOrEmpty(candidate))
        {
            var st = Engine.GetStatus();
            if (st.State == EngineState.Online && _lastPortalSession is { Online: true } && !string.IsNullOrEmpty(_lastPortalSession.Uid))
                candidate = _lastPortalSession.Uid;
            else if (!string.IsNullOrEmpty(st.AccountFull))
                candidate = st.AccountFull;
        }

        if (!string.IsNullOrEmpty(candidate))
        {
            var bare = candidate.Contains('@') ? candidate[..candidate.IndexOf('@')] : candidate;
            foreach (var a in list)
            {
                if (string.Equals(a.Full, candidate, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(a.ID, candidate, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(a.ID, bare, StringComparison.OrdinalIgnoreCase))
                {
                    return a;
                }
            }
        }

        return list[0];
    }

    private void PublishSelfService(SelfServiceFetchResult result, string uid)
    {
        _selfServiceSnapshot = new SelfServiceSnapshot(result, uid);
        if (!_stopping)
            SelfServiceChanged?.Invoke(result, uid);
    }

    public async Task<SelfServiceFetchResult> RefreshSelfServiceAsync(
        string? preferredUid = null,
        string? captchaCode = null,
        CancellationToken ct = default)
    {
        var acct = ResolveAccountForSelfService(preferredUid);
        if (acct is null)
        {
            var empty = new SelfServiceFetchResult(false, false, null, "尚未配置账号，请先在账号列表中添加。", null);
            PublishSelfService(empty, "");
            return empty;
        }

        if (string.IsNullOrEmpty(acct.Password))
        {
            var msg = acct.HasUndecryptablePassword
                ? $"账号「{acct.Name}」的原密码密文无法在本机解密，请先到账号列表重新输入密码。"
                : $"账号「{acct.Name}」未填写密码，无法查询自助服务。";
            var noPwd = new SelfServiceFetchResult(false, false, null, msg, null);
            PublishSelfService(noPwd, acct.ID);
            return noPwd;
        }

        var cfg = Engine.GetConfig();
        if (string.IsNullOrWhiteSpace(cfg.SelfServiceUrl))
        {
            var unconfigured = new SelfServiceFetchResult(false, false, null, "尚未配置自助服务地址，请先在常规设置填写或点击「自动探测门户」。", null);
            PublishSelfService(unconfigured, acct.ID);
            return unconfigured;
        }
        SelfService.UpdateBaseUrl(cfg.SelfServiceUrl);

        var bareUid = acct.ID.Contains('@') ? acct.ID[..acct.ID.IndexOf('@')] : acct.ID.Trim();
        var result = await SelfService.FetchAccountInfoAsync(bareUid, acct.Password, captchaCode, ct).ConfigureAwait(false);
        PublishSelfService(result, acct.ID);
        return result;
    }

    public async Task<SelfServiceFetchResult> RefreshSelfServiceCaptchaAsync(
        string? preferredUid = null,
        CancellationToken ct = default)
    {
        var acct = ResolveAccountForSelfService(preferredUid);
        if (acct is null)
        {
            var empty = new SelfServiceFetchResult(false, false, null, "尚未配置账号，请先在账号列表中添加。", null);
            PublishSelfService(empty, "");
            return empty;
        }

        var cfg = Engine.GetConfig();
        if (string.IsNullOrWhiteSpace(cfg.SelfServiceUrl))
        {
            var unconfigured = new SelfServiceFetchResult(false, false, null, "尚未配置自助服务地址，请先在常规设置填写或点击「自动探测门户」。", null);
            PublishSelfService(unconfigured, acct.ID);
            return unconfigured;
        }
        SelfService.UpdateBaseUrl(cfg.SelfServiceUrl);
        var bareUid = acct.ID.Contains('@') ? acct.ID[..acct.ID.IndexOf('@')] : acct.ID.Trim();
        var result = await SelfService.RefreshCaptchaAsync(bareUid, ct).ConfigureAwait(false);
        PublishSelfService(result, acct.ID);
        return result;
    }

    public async Task<SelfServiceKickResult> KickSelfServiceDeviceAsync(
        string sessionId,
        string? preferredUid = null,
        CancellationToken ct = default)
    {
        var acct = ResolveAccountForSelfService(preferredUid);
        var expectedBareUid = acct is null
            ? null
            : (acct.ID.Contains('@') ? acct.ID[..acct.ID.IndexOf('@')] : acct.ID.Trim());
        var res = await SelfService.KickDeviceAsync(sessionId, expectedBareUid, ct).ConfigureAwait(false);
        if (res.Ok)
        {
            Log.Info($"已从自助服务将设备下线（sessionId={sessionId}）。");
            try
            {
                await RefreshSelfServiceAsync(preferredUid, null, ct).ConfigureAwait(false);
                await RefreshPortalSessionAsync(ct).ConfigureAwait(false);
            }
            catch { }
        }
        else
        {
            Log.Warn($"自助服务踢设备下线失败：{res.Message}");
        }
        return res;
    }

    public void OpenSelfServiceInBrowser()
    {
        try
        {
            var url = AppConfig.NormalizeSelfServiceUrl(Engine.GetConfig().SelfServiceUrl);
            if (string.IsNullOrWhiteSpace(url))
            {
                Log.Warn("尚未配置自助服务地址，无法在浏览器中打开。");
                return;
            }
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
                (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
                 !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) ||
                string.IsNullOrEmpty(uri.Host))
            {
                Log.Warn("自助服务地址格式无效（仅允许 http/https 链接），已取消打开。");
                return;
            }
            Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Log.Warn($"打开自助服务网页失败：{ex.Message}");
        }
    }

    public (string FullDisplay, string ShortName) ResolveAccountByUid(string? uid)
    {
        var clean = (uid ?? "").Trim();
        if (string.IsNullOrEmpty(clean)) return ("", "");

        var bareUid = clean.Contains('@') ? clean[..clean.IndexOf('@')] : clean;
        var (list, _) = Store.Load();
        foreach (var a in list)
        {
            if (string.Equals(a.Full, clean, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(a.ID, clean, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(a.ID, bareUid, StringComparison.OrdinalIgnoreCase))
            {
                var name = string.IsNullOrWhiteSpace(a.Name) ? a.ID : a.Name;
                return ($"{name}（{clean}）", name);
            }
        }
        return (clean, clean);
    }

    public string GetActiveAccountUid()
    {
        var st = Engine.GetStatus();
        if (st.State == EngineState.Online && _lastPortalSession is { Online: true } && !string.IsNullOrEmpty(_lastPortalSession.Uid))
            return _lastPortalSession.Uid;
        if (!string.IsNullOrEmpty(st.AccountFull))
            return st.AccountFull;
        return "";
    }

    public bool IsSameAccount(Account a, string? uidOrFull)
    {
        var clean = (uidOrFull ?? "").Trim();
        if (string.IsNullOrEmpty(clean)) return false;
        var bare = clean.Contains('@') ? clean[..clean.IndexOf('@')] : clean;
        return string.Equals(a.Full, clean, StringComparison.OrdinalIgnoreCase) ||
               string.Equals(a.ID, clean, StringComparison.OrdinalIgnoreCase) ||
               string.Equals(a.ID, bare, StringComparison.OrdinalIgnoreCase);
    }

    private static void EnsureAccountsFileExists(string path)
    {
        if (File.Exists(path)) return;
        try
        {
            const string sample =
                "\uFEFF# ============================================\r\n" +
                "#  校园网自动登录 —— 账号密码表\r\n" +
                "#  一行一个账号：学号|运营商|密码|名字(可选)（各字段不能含 | 或换行符）\r\n" +
                "#  运营商：校园网 / 中国联通 / 中国移动 / 中国电信\r\n" +
                "#  密码支持当前 Windows 账户 DPAPI 加密存储（dpapi: 前缀）；手工填入明文后下次读取将自动加密\r\n" +
                "#  第 1 行是主账号，后面是备选；# 开头为注释\r\n" +
                "# ============================================\r\n";
            File.WriteAllText(path, sample, new System.Text.UTF8Encoding(false));
        }
        catch { }
    }
}
