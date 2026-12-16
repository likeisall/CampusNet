using System.Net.Sockets;
using System.Threading.Channels;
using CampusNet.Core.Models;

namespace CampusNet.Core.Services;

public sealed class LoginEngine : IDisposable
{
    private enum CommandKind
    {
        Check,
        LogoutAndPause,
        SwitchAccount,
        NetworkEvent
    }

    private readonly record struct EngineCommand(
        CommandKind Kind,
        bool Force = false,
        int AccountIndex = -1,
        string Reason = "",
        string? ExpectedFull = null);

    private readonly LogService _log;
    private readonly INotifier _notifier;
    private readonly AccountStore _store;
    private readonly NetAddrResolver _resolver;
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly HttpClient _probeHttp;
    private readonly Channel<EngineCommand> _userCmdChannel = Channel.CreateUnbounded<EngineCommand>(new UnboundedChannelOptions
    {
        SingleReader = true
    });
    private readonly Channel<EngineCommand> _cmdChannel = Channel.CreateBounded<EngineCommand>(new BoundedChannelOptions(16)
    {
        FullMode = BoundedChannelFullMode.DropOldest,
        SingleReader = true
    });
    private readonly CancellationTokenSource _disposeCts = new();
    private int _disposed;

    private readonly object _gate = new();
    private CancellationTokenSource? _cycleCts;
    private int _pendingLogoutCount;
    private AppConfig _cfg;
    private EngineState _state = EngineState.Starting;
    private bool _pauseRequested;
    private int _activeIdx;
    private string _currentName = "";
    private string _currentFull = "";
    private DateTimeOffset _cooldownUntil = DateTimeOffset.MinValue;
    private int _failCount;
    private DateTimeOffset? _lastCheck;
    private string _currentIp = "";
    private List<AttemptRecord> _lastAttempts = [];
    private bool _failureNotified;
    private bool _primaryNotified;
    private int _loadedAccounts;

    public TimeSpan RetryDelay { get; set; } = TimeSpan.FromSeconds(3);
    public TimeSpan SwitchLogoutDelay { get; set; } = TimeSpan.FromMilliseconds(500);
    public event Action<EngineStatus>? StatusChanged;

    public bool IsPaused
    {
        get { lock (_gate) return _state == EngineState.Paused || _pauseRequested; }
    }

    public LoginEngine(AppConfig cfg, AccountStore store, NetAddrResolver resolver, LogService log, INotifier notifier, HttpClient? http = null)
    {
        _cfg = cfg.Clone();
        _cfg.Normalize();
        _store = store;
        _resolver = resolver;
        _log = log;
        _notifier = notifier;
        _http = http ?? PortalClient.CreateDefaultClient();
        _ownsHttp = http is null;
        _probeHttp = ProbeService.CreateDefaultClient();
        RefreshAccounts();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { _disposeCts.Cancel(); } catch { }
        CancelActiveCycle();
        try { _userCmdChannel.Writer.TryComplete(); } catch { }
        try { _cmdChannel.Writer.TryComplete(); } catch { }
        if (_ownsHttp)
        {
            try { _http.Dispose(); } catch { }
        }
        try { _probeHttp.Dispose(); } catch { }
        try { _disposeCts.Dispose(); } catch { }
    }

    public TimeSpan ClientTimeout => _http.Timeout;

    public AppConfig GetConfig()
    {
        lock (_gate) return _cfg.Clone();
    }

    public void Reload(AppConfig cfg)
    {
        var copy = cfg.Clone();
        copy.Normalize();
        lock (_gate)
        {
            _cfg = copy;
            _cooldownUntil = DateTimeOffset.MinValue;
        }
        _resolver.Update(copy.PortalHost, copy.PortalPort, copy.WlanUserIP, copy.WlanUserMAC);
        EmitStatus();
    }

    public void UpdateUiConfig(AppConfig cfg)
    {
        var copy = cfg.Clone();
        copy.Normalize();
        lock (_gate)
        {
            _cfg.UiTheme = copy.UiTheme;
            _cfg.UiSurface = copy.UiSurface;
            _cfg.UiAccent = copy.UiAccent;
            _cfg.WindowX = copy.WindowX;
            _cfg.WindowY = copy.WindowY;
            _cfg.WindowWidth = copy.WindowWidth;
            _cfg.WindowHeight = copy.WindowHeight;
        }
    }

    public void ResetCooldown()
    {
        lock (_gate) _cooldownUntil = DateTimeOffset.MinValue;
        EmitStatus();
    }

    public void RefreshAccounts()
    {
        var (list, _) = _store.Load();
        lock (_gate)
        {
            _loadedAccounts = list.Count;
            if (list.Count == 0)
            {
                _activeIdx = 0;
            }
            else if (!string.IsNullOrEmpty(_currentFull))
            {
                var found = -1;
                for (var i = 0; i < list.Count; i++)
                {
                    if (string.Equals(list[i].Full, _currentFull, StringComparison.OrdinalIgnoreCase))
                    {
                        found = i;
                        break;
                    }
                }
                if (found >= 0)
                {
                    _activeIdx = found;
                    _currentName = list[found].Name;
                }
                else
                {
                    _activeIdx = 0;
                }
            }
            else if (_activeIdx >= list.Count)
            {
                _activeIdx = 0;
            }
        }
        EmitStatus();
    }

    public void Kick(bool force)
    {
        lock (_gate)
        {
            _pauseRequested = false;
            if (_state == EngineState.Paused)
                _state = EngineState.Starting;
            _cooldownUntil = DateTimeOffset.MinValue;
        }
        EmitStatus();
        _userCmdChannel.Writer.TryWrite(new EngineCommand(CommandKind.Check, Force: force));
    }

    public void RequestLogoutAndPause()
    {
        lock (_gate)
        {
            _pauseRequested = true;
            _pendingLogoutCount++;
        }
        CancelActiveCycle();
        if (!_userCmdChannel.Writer.TryWrite(new EngineCommand(CommandKind.LogoutAndPause)))
        {
            lock (_gate) _pendingLogoutCount = Math.Max(0, _pendingLogoutCount - 1);
        }
    }

    public void RequestSwitchAccount(int accountIndex, string? expectedFull = null)
    {
        CancelActiveCycle();
        _userCmdChannel.Writer.TryWrite(new EngineCommand(
            CommandKind.SwitchAccount,
            AccountIndex: accountIndex,
            ExpectedFull: expectedFull));
    }

    public void TriggerNetworkEvent(string reason)
    {
        var tag = string.IsNullOrWhiteSpace(reason) ? "网络变化" : reason.Trim();
        if (IsPaused)
        {
            _log.Info($"收到网络事件（{tag}），当前处于手动下线暂停状态，已忽略。");
            return;
        }
        _log.Info($"检测到网络事件（{tag}），立即触发检测...");
        _resolver.Reset();
        ResetCooldown();
        _cmdChannel.Writer.TryWrite(new EngineCommand(CommandKind.NetworkEvent, Force: false, Reason: tag));
    }

    public EngineStatus GetStatus()
    {
        lock (_gate)
        {
            var cooldownSec = 0;
            if (_state == EngineState.Failed)
            {
                var remain = _cooldownUntil - DateTimeOffset.Now;
                if (remain > TimeSpan.Zero)
                    cooldownSec = (int)Math.Ceiling(remain.TotalSeconds);
            }

            var full = _currentFull;
            if (string.IsNullOrEmpty(full) && _activeIdx > 0 && _state == EngineState.Online)
                full = $"（已切换，账号序号 {_activeIdx + 1}）";

            return new EngineStatus
            {
                State = _state,
                Account = _currentName,
                AccountFull = full,
                IP = _currentIp,
                Portal = string.IsNullOrEmpty(_cfg.PortalHost) ? "" : $"{_cfg.PortalHost}:{_cfg.PortalPort}",
                Interval = _cfg.IntervalSeconds,
                CooldownSec = cooldownSec,
                LastCheck = _lastCheck,
                LastAttempts = _lastAttempts.ToList(),
                Accounts = _loadedAccounts
            };
        }
    }

    public async Task RunAsync(CancellationToken ct)
    {
        if (Volatile.Read(ref _disposed) != 0 || ct.IsCancellationRequested)
            return;

        CancellationTokenSource linkedCts;
        try
        {
            linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _disposeCts.Token);
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        using (linkedCts)
        {
            var runCt = linkedCts.Token;
            try
            {
                await RunInterruptibleAsync(c => CycleOnceAsync(false, c), runCt).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (runCt.IsCancellationRequested)
            {
                return;
            }

            while (!runCt.IsCancellationRequested && Volatile.Read(ref _disposed) == 0)
            {
                while (!runCt.IsCancellationRequested && TryReadNextCommand(out var pendingCmd))
                {
                    try
                    {
                        await HandleCommandAsync(pendingCmd, runCt).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (runCt.IsCancellationRequested)
                    {
                        return;
                    }
                }
                if (runCt.IsCancellationRequested || Volatile.Read(ref _disposed) != 0) break;

                var interval = Math.Clamp(GetConfig().IntervalSeconds, 10, 86400);
                using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(runCt);
                var delayTask = Task.Delay(TimeSpan.FromSeconds(interval), delayCts.Token);
                var userWait = _userCmdChannel.Reader.WaitToReadAsync(delayCts.Token).AsTask();
                var bgWait = _cmdChannel.Reader.WaitToReadAsync(delayCts.Token).AsTask();
                var winner = await Task.WhenAny(delayTask, userWait, bgWait).ConfigureAwait(false);
                await delayCts.CancelAsync().ConfigureAwait(false);

                if (userWait.IsFaulted) _ = userWait.Exception;
                if (bgWait.IsFaulted) _ = bgWait.Exception;

                if (runCt.IsCancellationRequested || Volatile.Read(ref _disposed) != 0) break;

                var userReady = userWait.IsCompletedSuccessfully && userWait.Result;
                var bgReady = bgWait.IsCompletedSuccessfully && bgWait.Result;
                if (userReady || bgReady)
                    continue;

                if (winner == delayTask && delayTask.IsCompletedSuccessfully)
                {
                    try
                    {
                        await RunInterruptibleAsync(c => CycleOnceAsync(false, c), runCt).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (runCt.IsCancellationRequested)
                    {
                        return;
                    }
                }
                else
                {
                    break;
                }
            }
        }
    }

    private bool TryReadNextCommand(out EngineCommand cmd)
        => _userCmdChannel.Reader.TryRead(out cmd) || _cmdChannel.Reader.TryRead(out cmd);

    private void CancelActiveCycle()
    {
        CancellationTokenSource? cts;
        lock (_gate) cts = _cycleCts;
        try { cts?.Cancel(); } catch (ObjectDisposedException) { }
    }

    private async Task RunInterruptibleAsync(Func<CancellationToken, Task> action, CancellationToken runCt)
    {
        using var cycleCts = CancellationTokenSource.CreateLinkedTokenSource(runCt);
        lock (_gate) _cycleCts = cycleCts;
        try
        {
            await action(cycleCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!runCt.IsCancellationRequested && cycleCts.IsCancellationRequested)
        {
            // 当前周期被手动下线或切号命令主动打断，交回主循环立即处理
        }
        finally
        {
            lock (_gate)
            {
                if (ReferenceEquals(_cycleCts, cycleCts))
                    _cycleCts = null;
            }
        }
    }

    private async Task HandleCommandAsync(EngineCommand cmd, CancellationToken ct)
    {
        switch (cmd.Kind)
        {
            case CommandKind.Check:
                lock (_gate)
                {
                    _pauseRequested = false;
                    if (_state == EngineState.Paused)
                        _state = EngineState.Starting;
                }
                if (cmd.Force) _resolver.Reset();
                await RunInterruptibleAsync(c => CycleOnceAsync(cmd.Force, c), ct).ConfigureAwait(false);
                break;

            case CommandKind.LogoutAndPause:
                try
                {
                    await LogoutAndPauseAsync(ct).ConfigureAwait(false);
                }
                finally
                {
                    lock (_gate) _pendingLogoutCount = Math.Max(0, _pendingLogoutCount - 1);
                }
                break;

            case CommandKind.SwitchAccount:
                await RunInterruptibleAsync(c => SwitchAccountAsync(cmd.AccountIndex, cmd.ExpectedFull, c), ct).ConfigureAwait(false);
                break;

            case CommandKind.NetworkEvent:
                if (IsPaused)
                {
                    _log.Info($"忽略网络事件（{cmd.Reason}）：当前已暂停守护。");
                    return;
                }
                await RunInterruptibleAsync(c => CycleOnceAsync(false, c), ct).ConfigureAwait(false);
                break;
        }
    }

    public async Task LogoutAndPauseAsync(CancellationToken ct)
    {
        var cfg = GetConfig();
        lock (_gate) _pauseRequested = true;

        string ip, mac = "";
        lock (_gate) ip = _currentIp;
        try
        {
            using var resolveCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            resolveCts.CancelAfter(TimeSpan.FromSeconds(3));
            (ip, mac) = await _resolver.ResolveAsync(resolveCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // 兜底使用 _currentIp / 空串
        }

        if (!string.IsNullOrWhiteSpace(cfg.PortalHost))
        {
            var portal = new PortalClient(cfg, _http);
            try
            {
                var res = await portal.LogoutAsync(ip, mac, ct).ConfigureAwait(false);
                if (res.Ok)
                    _log.Ok($"已手动下线（ip={ip}），暂停自动守护。");
                else
                    _log.Warn($"注销返回非成功（msg={res.Msg}），已暂停自动守护。");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _log.Warn($"注销请求异常（仍将暂停自动守护）：{ex.Message}");
            }
        }
        else
        {
            _log.Info("门户地址未配置，已直接进入手动下线暂停状态。");
        }

        lock (_gate)
        {
            _pauseRequested = true;
            _state = EngineState.Paused;
            _currentName = "";
            _currentFull = "";
            _lastAttempts = [];
            _cooldownUntil = DateTimeOffset.MinValue;
            _lastCheck = DateTimeOffset.Now;
        }
        EmitStatus();
    }

    public Task SwitchAccountAsync(int accountIndex, CancellationToken ct)
        => SwitchAccountAsync(accountIndex, null, ct);

    public async Task SwitchAccountAsync(int accountIndex, string? expectedFull, CancellationToken ct)
    {
        var cfg = GetConfig();
        if (string.IsNullOrWhiteSpace(cfg.PortalHost))
        {
            SetNotOnCampus(true);
            return;
        }

        var (accts, loadErr) = _store.Load();
        lock (_gate) _loadedAccounts = accts.Count;
        if (!string.IsNullOrEmpty(loadErr))
            _log.Warn($"读取账号表：{loadErr}");

        var resolvedIndex = accountIndex;
        if (!string.IsNullOrEmpty(expectedFull))
        {
            var matchesCurrent = resolvedIndex >= 0 && resolvedIndex < accts.Count &&
                string.Equals(accts[resolvedIndex].Full, expectedFull, StringComparison.OrdinalIgnoreCase);
            if (!matchesCurrent)
            {
                resolvedIndex = -1;
                for (var i = 0; i < accts.Count; i++)
                {
                    if (string.Equals(accts[i].Full, expectedFull, StringComparison.OrdinalIgnoreCase))
                    {
                        resolvedIndex = i;
                        break;
                    }
                }
                if (resolvedIndex < 0)
                {
                    _log.Warn($"切换账号已取消：未找到目标账号 {expectedFull}（账号表可能已变更）。");
                    EmitStatus();
                    return;
                }
            }
        }

        if (resolvedIndex < 0 || resolvedIndex >= accts.Count)
        {
            var msg = $"目标账号索引无效（index={accountIndex}，共 {accts.Count} 个账号）";
            _log.Error($"切换账号失败：{msg}");
            lock (_gate)
            {
                _lastAttempts = [new AttemptRecord("", "", msg)];
                _lastCheck = DateTimeOffset.Now;
            }
            EmitStatus();
            return;
        }

        var target = accts[resolvedIndex];
        if (string.IsNullOrEmpty(target.Password))
        {
            var msg = target.HasUndecryptablePassword ? "密码无法在本机解密，请先重新输入" : "密码未填写";
            _log.Error($"[{target.Name}] {msg}（accounts.txt 第 {target.LineNo} 行），无法切换。");
            lock (_gate)
            {
                _lastAttempts = [new AttemptRecord(target.Name, target.Full, msg)];
                _lastCheck = DateTimeOffset.Now;
            }
            EmitStatus();
            return;
        }

        lock (_gate)
        {
            _pauseRequested = false;
            _cooldownUntil = DateTimeOffset.MinValue;
            _lastCheck = DateTimeOffset.Now;
            _state = EngineState.Reconnecting;
        }
        EmitStatus();

        using var portal = new PortalClient(cfg, _http);
        using var prober = new ProbeService(cfg.ProbeURLs, cfg.PortalHost, _probeHttp);

        var loggedOutOld = false;
        if (await PortalReachableAsync(cfg, ct).ConfigureAwait(false))
        {
            string ip, mac = "";
            lock (_gate) ip = _currentIp;
            try
            {
                using var resolveCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                resolveCts.CancelAfter(TimeSpan.FromSeconds(3));
                (ip, mac) = await _resolver.ResolveAsync(resolveCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch { }

            try
            {
                var logoutRes = await portal.LogoutAsync(ip, mac, ct).ConfigureAwait(false);
                loggedOutOld = logoutRes.Ok;
                _log.Info($"切号前注销旧会话：ok={logoutRes.Ok} msg={logoutRes.Msg}");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _log.Warn($"切号前注销旧会话异常（继续切换）：{ex.Message}");
            }
        }

        await DelaySafeAsync(SwitchLogoutDelay, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        _resolver.Reset();

        (bool ok, string reason, bool portalLost) result;
        try
        {
            result = await TryAccountAsync(cfg, prober, portal, target, ct, allowAlreadyOnline: false).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            if (loggedOutOld)
            {
                lock (_gate)
                {
                    _currentName = "";
                    _currentFull = "";
                }
            }
            throw;
        }

        var (ok, reason, portalLost) = result;
        if (ok)
        {
            lock (_gate)
            {
                _activeIdx = resolvedIndex;
                _currentName = target.Name;
                _currentFull = target.Full;
                _lastCheck = DateTimeOffset.Now;
            }
            SafeNotify("blue", "校园网 · 已手动切换账号",
            [
                $"当前账号：{target.Label}",
                "生效范围：后续自动守护将优先使用该账号",
                $"时间：{DateTime.Now:yyyy-MM-dd HH:mm:ss}"
            ]);
            _log.Ok($"已手动切换账号并登录成功：现在使用『{target.Name}』{target.Full}");
            SetOnline();
            return;
        }

        if (portalLost)
        {
            _log.Warn($"手动切换账号『{target.Name}』期间门户失联。");
            SetNotOnCampus(false);
            return;
        }

        _log.Error($"手动切换账号『{target.Name}』失败：{reason}");
        lock (_gate)
        {
            if (loggedOutOld)
            {
                _currentName = "";
                _currentFull = "";
            }
            _lastAttempts = [new AttemptRecord(target.Name, target.Full, reason)];
            _state = EngineState.Failed;
            _cooldownUntil = DateTimeOffset.MinValue;
            _lastCheck = DateTimeOffset.Now;
        }
        SafeNotify("red", "校园网 · 切换账号失败",
        [
            $"目标账号：{target.Label}",
            $"失败原因：{reason}",
            $"时间：{DateTime.Now:yyyy-MM-dd HH:mm:ss}"
        ]);
        EmitStatus();
    }

    public async Task CycleOnceAsync(bool force, CancellationToken ct)
    {
        if (!force && IsPaused)
            return;

        if (force)
        {
            lock (_gate)
            {
                _pauseRequested = false;
                if (_state == EngineState.Paused)
                    _state = EngineState.Starting;
            }
        }

        var cfg = GetConfig();
        lock (_gate) _lastCheck = DateTimeOffset.Now;
        EmitStatus();

        if (!force)
        {
            var prober = new ProbeService(cfg.ProbeURLs, cfg.PortalHost, _probeHttp);
            var (online, reason) = await prober.ProbeAsync(ct).ConfigureAwait(false);
            if (online)
            {
                SetOnline();
                return;
            }
            _log.Info($"探测离线：{reason}");

            if (!await PortalReachableAsync(cfg, ct).ConfigureAwait(false))
            {
                SetNotOnCampus(string.IsNullOrEmpty(cfg.PortalHost));
                return;
            }

            bool inCooldown;
            lock (_gate) inCooldown = DateTimeOffset.Now < _cooldownUntil;
            if (inCooldown)
            {
                _log.Info("全账号失败冷却期内，本轮跳过登录尝试");
                SetState(EngineState.Failed);
                return;
            }
        }

        await LoginCycleAsync(cfg, ct).ConfigureAwait(false);
    }

    public static async Task<bool> PortalReachableAsync(AppConfig cfg, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(cfg.PortalHost)) return false;
        try
        {
            using var tcp = new TcpClient();
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(3));
            await tcp.ConnectAsync(cfg.PortalHost.Trim('[', ']'), cfg.PortalPort, cts.Token).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return false;
        }
    }

    public async Task<DiagResult> RunDiagAsync(CancellationToken ct)
    {
        var cfg = GetConfig();
        var prober = new ProbeService(cfg.ProbeURLs, cfg.PortalHost, _probeHttp);
        var probes = await prober.ProbeDetailAsync(ct).ConfigureAwait(false);
        var portalOk = await PortalReachableAsync(cfg, ct).ConfigureAwait(false);
        var selfCheck = string.IsNullOrEmpty(cfg.PortalHost)
            ? new List<string> { "尚未配置门户地址" }
            : await new PortalClient(cfg, _http).SelfCheckAsync(ct).ConfigureAwait(false);
        var (accts, _) = _store.Load();
        lock (_gate) _loadedAccounts = accts.Count;
        EmitStatus();

        return new DiagResult
        {
            ProbeResults = probes,
            PortalOK = portalOk,
            SelfCheck = selfCheck,
            Accounts = accts.Count
        };
    }

    private async Task LoginCycleAsync(AppConfig cfg, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(cfg.PortalHost))
        {
            SetNotOnCampus(true);
            return;
        }

        SetState(EngineState.Reconnecting);

        var (accts, loadErr) = _store.Load();
        lock (_gate) _loadedAccounts = accts.Count;
        if (!string.IsNullOrEmpty(loadErr))
            _log.Warn($"读取账号表：{loadErr}");

        if (accts.Count == 0)
        {
            _log.Error("没有任何可用账号，无法登录。");
            SetState(EngineState.Failed);
            return;
        }

        int startIdx;
        lock (_gate)
        {
            if (_activeIdx >= accts.Count) _activeIdx = 0;
            startIdx = _activeIdx;
        }

        var prober = new ProbeService(cfg.ProbeURLs, cfg.PortalHost, _probeHttp);
        var portal = new PortalClient(cfg, _http);
        var attempted = new List<AttemptRecord>();

        for (var i = startIdx; i < accts.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            if (IsPaused) return;

            var a = accts[i];
            if (i > startIdx && attempted.Count > 0)
            {
                var prev = attempted[^1];
                _log.Warn($"→ 换用账号『{a.Name}』：上一个账号 {prev.Full} 不可用（{prev.Reason}）");
            }

            if (string.IsNullOrEmpty(a.Password))
            {
                _log.Error($"[{a.Name}] 密码是空的（accounts.txt 第 {a.LineNo} 行），跳过该账号。");
                attempted.Add(new AttemptRecord(a.Name, a.Full, "密码未填写"));
                continue;
            }

            var (ok, reason, portalLost) = await TryAccountAsync(cfg, prober, portal, a, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (IsPaused) return;
            if (ok)
            {
                OnLoginSuccess(i, startIdx, a, attempted);
                return;
            }

            attempted.Add(new AttemptRecord(a.Name, a.Full, reason));

            bool shouldYellow;
            lock (_gate)
            {
                shouldYellow = i == 0 && accts.Count > 1 && !_primaryNotified;
                if (shouldYellow) _primaryNotified = true;
            }
            if (shouldYellow)
            {
                var next = accts[1];
                SafeNotify("yellow", "校园网 · 主账号登录失败",
                [
                    $"账号：{a.Label}",
                    $"失败原因：{reason}",
                    $"后续动作：改用下一个账号「{next.Name}」",
                    $"时间：{DateTime.Now:yyyy-MM-dd HH:mm:ss}"
                ]);
                _log.Warn($"主账号『{a.Name}』登录失败已单独提醒（原因：{reason}）");
            }

            if (portalLost)
            {
                _log.Warn("门户在重试期间失联，本轮止损（剩余账号不再尝试）。");
                SetNotOnCampus(false);
                return;
            }
        }

        OnAllFailed(attempted);
    }

    private async Task<(bool Ok, string Reason, bool PortalLost)> TryAccountAsync(
        AppConfig cfg, ProbeService prober, PortalClient portal, Account a, CancellationToken ct, bool allowAlreadyOnline = true)
    {
        var reason = "";
        for (var attempt = 1; attempt <= cfg.LoginRetryCount; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            if (IsPaused) return (false, "已手动下线", false);

            if (attempt > 1)
                _log.Info($"[{a.Name}] —— 第 {attempt} 轮尝试 ——");

            string ip, mac;
            try
            {
                (ip, mac) = await _resolver.ResolveAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                reason = ex.Message;
                _log.Warn($"[{a.Name}] {reason}");
                if (!await PortalReachableAsync(cfg, ct).ConfigureAwait(false))
                    return (false, reason, true);
                await DelaySafeAsync(RetryDelay, ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                continue;
            }

            lock (_gate) _currentIp = ip;
            _log.Info($"提交登录(GET JSONP)：[{a.Name}] 账号={a.Full} 运营商={a.Carrier} 密码=(已填写) wlan_user_ip={ip}");

            PortalResult res;
            try
            {
                res = await portal.LoginAsync(a, ip, mac, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                reason = ex.Message;
                _log.Warn($"[{a.Name}] 登录请求异常：{reason}");
                if (!await PortalReachableAsync(cfg, ct).ConfigureAwait(false))
                    return (false, reason, true);
                await DelaySafeAsync(RetryDelay, ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                continue;
            }

            if (res.Ok)
            {
                _log.Info($"登录接口报成功（ret_code={res.RetCode}），等待 AC 放行...");
                if (await WaitOnlineAsync(cfg, prober, ct).ConfigureAwait(false))
                    return (true, "", false);
                ct.ThrowIfCancellationRequested();
                if (IsPaused) return (false, "已手动下线", false);
                reason = $"接口报成功，但 {cfg.PostLoginWaitSec} 秒内 AC 未放行";
                _log.Warn($"[{a.Name}] {reason}");
                if (attempt < cfg.LoginRetryCount)
                {
                    await DelaySafeAsync(RetryDelay, ct).ConfigureAwait(false);
                    ct.ThrowIfCancellationRequested();
                }
                continue;
            }

            _log.Warn($"[{a.Name}] 登录失败：result=0 msg={res.Msg} ret_code={res.RetCode}");
            var kind = portal.Classify(res);
            if (kind == FailureKind.AlreadyOnline)
            {
                if (!allowAlreadyOnline)
                {
                    _log.Warn("旧会话尚未完全退出（ret_code=2），重试注销并等待后重登...");
                    reason = "旧账号会话尚未完全下线，请稍后重试";
                    try { await portal.LogoutAsync(ip, mac, ct).ConfigureAwait(false); }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                    catch { }
                    if (attempt < cfg.LoginRetryCount)
                    {
                        var waitDelay = SwitchLogoutDelay > RetryDelay ? SwitchLogoutDelay : RetryDelay;
                        await DelaySafeAsync(waitDelay, ct).ConfigureAwait(false);
                        ct.ThrowIfCancellationRequested();
                    }
                    continue;
                }

                var (online, _) = await prober.ProbeAsync(ct).ConfigureAwait(false);
                if (online)
                {
                    _log.Ok("服务端报本机地址已在线，且外网实测已通 —— 视为已登录。");
                    return (true, "", false);
                }
                _log.Warn("服务端报本机地址已在线，但外网实测仍不通。");
                reason = "本机地址已在线但外网不通";
                if (attempt < cfg.LoginRetryCount)
                {
                    await DelaySafeAsync(RetryDelay, ct).ConfigureAwait(false);
                    ct.ThrowIfCancellationRequested();
                }
            }
            else if (kind == FailureKind.Hard)
            {
                _log.Warn($"  ↑ 命中硬拒绝（ret_code={res.RetCode}），判定该账号不可用，不再重试它。");
                return (false, res.Msg, false);
            }
            else
            {
                reason = res.Msg;
                if (!await PortalReachableAsync(cfg, ct).ConfigureAwait(false))
                    return (false, reason, true);
                if (attempt < cfg.LoginRetryCount)
                {
                    await DelaySafeAsync(RetryDelay, ct).ConfigureAwait(false);
                    ct.ThrowIfCancellationRequested();
                }
            }
        }
        return (false, string.IsNullOrEmpty(reason) ? "未知原因" : reason, false);
    }

    private async Task<bool> WaitOnlineAsync(AppConfig cfg, ProbeService prober, CancellationToken ct)
    {
        var deadline = DateTimeOffset.Now.AddSeconds(cfg.PostLoginWaitSec);
        while (!ct.IsCancellationRequested)
        {
            await DelaySafeAsync(TimeSpan.FromSeconds(cfg.PostLoginPollSec), ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (IsPaused) return false;
            var (online, _) = await prober.ProbeAsync(ct).ConfigureAwait(false);
            if (online)
            {
                _log.Ok("AC 已放行，复验通过。");
                return true;
            }
            if (DateTimeOffset.Now > deadline) return false;
        }
        return false;
    }

    private void OnLoginSuccess(int index, int startIdx, Account a, List<AttemptRecord> attempted)
    {
        bool switched;
        lock (_gate)
        {
            _activeIdx = index;
            _currentName = a.Name;
            _currentFull = a.Full;
            switched = index > startIdx;
        }

        var nowStr = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
        if (switched)
        {
            var firstReason = attempted.Count > 0 ? attempted[0].Reason : "未知原因";
            SafeNotify("blue", "校园网 · 已切换账号上网",
            [
                $"失败原因：{firstReason}",
                $"改用账号：{a.Label}",
                "生效范围：本次开机期间一直使用该账号",
                $"时间：{nowStr}"
            ]);
            _log.Ok($"已换号并登录成功：现在使用『{a.Name}』{a.Full}");
        }
        else
        {
            SafeNotify("green", "校园网 · 已自动登录",
            [
                $"账号：{a.Label}",
                "状态：网络已恢复，掉线后会自动重登",
                $"时间：{nowStr}"
            ]);
            _log.Ok($"登录成功并已放行，当前使用『{a.Name}』{a.Full}");
        }
        SetOnline();
    }

    private void OnAllFailed(List<AttemptRecord> attempted)
    {
        TimeSpan cool;
        int failCount;
        bool shouldNotify;
        lock (_gate)
        {
            _failCount++;
            failCount = _failCount;
            var minutes = Math.Min(1 << Math.Min(_failCount - 1, 4), 10);
            cool = TimeSpan.FromMinutes(minutes);
            _cooldownUntil = DateTimeOffset.Now.Add(cool);
            _lastAttempts = [.. attempted];
            shouldNotify = !_failureNotified;
            _failureNotified = true;
            _state = EngineState.Failed;
        }

        _log.Error($"所有可用账号都没能登录成功（第 {failCount} 次全败，{cool.TotalMinutes:0} 分钟后重试）。");

        var lines = new List<string> { $"已尝试 {attempted.Count} 个账号：" };
        foreach (var t in attempted)
            lines.Add($"· {t.Name}（{t.Full}）—— {t.Reason}");
        lines.Add("建议：给主账号充值后重启本程序即可自动切回；或在设置里核对账号表");
        lines.Add($"时间：{DateTime.Now:yyyy-MM-dd HH:mm:ss}");

        if (shouldNotify)
            SafeNotify("red", "校园网 · 所有账号都登不上", lines);
        else
            _log.Info("（本段离线期内已发过失败通知，不再重复弹）");

        EmitStatus();
    }

    private void SetOnline()
    {
        bool wasOnline;
        lock (_gate)
        {
            wasOnline = _state == EngineState.Online;
            if (_pendingLogoutCount == 0)
                _pauseRequested = false;
            _state = EngineState.Online;
            _failCount = 0;
            _cooldownUntil = DateTimeOffset.MinValue;
            _failureNotified = false;
            _primaryNotified = false;
            _lastAttempts = [];
        }
        if (!wasOnline) _log.Ok("网络已恢复。");
        EmitStatus();
    }

    private void SetNotOnCampus(bool hostEmpty)
    {
        bool changed;
        lock (_gate)
        {
            changed = _state != EngineState.NotOnCampus;
            _state = EngineState.NotOnCampus;
            if (changed)
            {
                _currentName = "";
                _currentFull = "";
            }
        }
        if (changed)
        {
            if (hostEmpty) _log.Warn("尚未配置门户地址，暂不尝试登录。");
            else _log.Info("校园网门户不可达（Wi-Fi 未连接或不在校园网），暂不尝试登录。");
        }
        EmitStatus();
    }

    private void SetState(EngineState state)
    {
        lock (_gate) _state = state;
        EmitStatus();
    }

    private void SafeNotify(string accent, string title, IReadOnlyList<string> lines)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        try { _notifier.Notify(accent, title, lines); } catch { }
    }

    private void EmitStatus()
    {
        var handler = StatusChanged;
        if (handler is null) return;
        var status = GetStatus();
        foreach (Action<EngineStatus> sub in handler.GetInvocationList())
        {
            try { sub(status); } catch { }
        }
    }

    private static async Task DelaySafeAsync(TimeSpan delay, CancellationToken ct)
    {
        if (delay <= TimeSpan.Zero) return;
        try { await Task.Delay(delay, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { }
    }
}
