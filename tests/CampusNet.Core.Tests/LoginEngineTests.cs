using System.Runtime.CompilerServices;
using CampusNet.Core.Models;
using CampusNet.Core.Services;
using Xunit;

namespace CampusNet.Core.Tests;

public sealed class LoginEngineTests
{
    private sealed record NotifyCall(string Accent, string Title, IReadOnlyList<string> Lines);

    private sealed class RecordingNotifier : INotifier
    {
        private readonly object _gate = new();
        private readonly List<NotifyCall> _calls = [];

        public void Notify(string accent, string title, IReadOnlyList<string> lines)
        {
            lock (_gate) _calls.Add(new NotifyCall(accent, title, [.. lines]));
        }

        public int Count(string accent)
        {
            lock (_gate) return _calls.Count(c => c.Accent == accent);
        }

        public bool Has(string accent, string titlePart = "")
        {
            lock (_gate)
            {
                return _calls.Any(c =>
                    c.Accent == accent &&
                    (string.IsNullOrEmpty(titlePart) || c.Title.Contains(titlePart, StringComparison.Ordinal)));
            }
        }
    }

    private sealed class EngineHarness : IDisposable
    {
        public FakePortalServer Portal { get; } = new();
        public FakeInternetServer Internet { get; } = new("127.0.0.1");
        public RecordingNotifier Notifier { get; } = new();
        public LoginEngine Engine { get; }
        public string TempDir { get; }
        public string AccountsPath { get; }
        public string LogPath { get; }

        public EngineHarness(string accountsContent)
        {
            TempDir = Path.Combine(Path.GetTempPath(), "campusnet-test-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(TempDir);
            AccountsPath = Path.Combine(TempDir, "accounts.txt");
            LogPath = Path.Combine(TempDir, "test.log");
            File.WriteAllText(AccountsPath, accountsContent);

            var cfg = AppConfig.CreateDefault();
            cfg.PortalHost = Portal.Host;
            cfg.PortalPort = Portal.Port;
            cfg.ProbeURLs = [Internet.BaseUrl + "/generate204"];
            cfg.IntervalSeconds = 60;
            cfg.LoginRetryCount = 3;
            cfg.PostLoginWaitSec = 3;
            cfg.PostLoginPollSec = 1;
            cfg.WlanUserIP = "198.51.100.9";
            cfg.NotifyEnabled = true;

            var log = new LogService(LogPath);
            var store = new AccountStore(AccountsPath);
            var resolver = new NetAddrResolver(Portal.Host, Portal.Port, cfg.WlanUserIP, "");
            Engine = new LoginEngine(cfg, store, resolver, log, Notifier)
            {
                RetryDelay = TimeSpan.FromMilliseconds(350),
                SwitchLogoutDelay = TimeSpan.Zero
            };
        }

        public async Task CycleInCaptiveAsync(bool force = false)
        {
            if (!force) Internet.SetState("captive");
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await Engine.CycleOnceAsync(force, cts.Token);
        }

        public async Task CycleAsIsAsync()
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await Engine.CycleOnceAsync(false, cts.Token);
        }

        public void Dispose()
        {
            Engine.Dispose();
            Portal.Dispose();
            Internet.Dispose();
            try { Directory.Delete(TempDir, recursive: true); } catch { }
        }
    }

    // 场景 1：主账号硬拒 → 换备选成功，且主账号只被请求 1 次
    [Fact]
    public async Task HardFailSwitchesAndNeverRetriesPrimary()
    {
        using var h = new EngineHarness("11111111|中国联通|p1|主账号\n22222222|中国联通|p2|备选\n");
        h.Portal.SetScript(
            new FakePortalResp("0", "该账号已停机", "1"),
            new FakePortalResp("1"));
        h.Portal.OnLogin(n => { if (n == 2) h.Internet.SetState("online"); });

        await h.CycleInCaptiveAsync();

        Assert.Equal(1, h.Portal.CountFor("11111111@unicom"));
        Assert.Equal(1, h.Portal.CountFor("22222222@unicom"));
        Assert.True(h.Notifier.Has("blue", "已切换账号上网"));
        Assert.Equal(EngineState.Online, h.Engine.GetStatus().State);
    }

    // 场景 2：换号后再掉线 → 不回头撞主账号
    [Fact]
    public async Task AfterSwitchDoesNotGoBackToPrimary()
    {
        using var h = new EngineHarness("11111111|中国联通|p1|主账号\n22222222|中国联通|p2|备选\n");
        h.Portal.SetScript(
            new FakePortalResp("0", "该账号已停机", "1"),
            new FakePortalResp("1"),
            new FakePortalResp("1"));
        h.Portal.OnLogin(n => { if (n >= 2) h.Internet.SetState("online"); });

        await h.CycleInCaptiveAsync();
        await h.CycleInCaptiveAsync();

        Assert.Equal(1, h.Portal.CountFor("11111111@unicom"));
        Assert.True(h.Notifier.Has("green", "已自动登录"));
    }

    // 场景 3：全部失败 → 一段离线期内红通知只弹一条；恢复后再掉线允许再报
    [Fact]
    public async Task AllFailRedNotifiedOncePerOfflinePeriod()
    {
        using var h = new EngineHarness("11111111|校园网|p1|主\n22222222|校园网|p2|备\n");
        h.Portal.SetScript(new FakePortalResp("0", "密码错误", "1"));

        await h.CycleInCaptiveAsync();
        await h.CycleInCaptiveAsync();
        Assert.Equal(1, h.Notifier.Count("red"));

        h.Internet.SetState("online");
        await h.CycleAsIsAsync();
        await h.CycleInCaptiveAsync();
        Assert.Equal(2, h.Notifier.Count("red"));
    }

    // 场景 4：单账号登不上 → 只弹红色不弹黄色
    [Fact]
    public async Task SingleAccountNoYellow()
    {
        using var h = new EngineHarness("11111111|校园网|p1|主\n");
        h.Portal.SetScript(new FakePortalResp("0", "密码错误", "1"));

        await h.CycleInCaptiveAsync();

        Assert.Equal(0, h.Notifier.Count("yellow"));
        Assert.Equal(1, h.Notifier.Count("red"));
    }

    // 场景 5：临时故障 → 不换号，重试同一账号直至成功
    [Fact]
    public async Task SoftFailureRetriesSameAccount()
    {
        using var h = new EngineHarness("11111111|校园网|p1|主\n22222222|校园网|p2|备\n");
        h.Portal.SetScript(
            new FakePortalResp("0", "系统忙！", "3"),
            new FakePortalResp("0", "系统忙！", "3"),
            new FakePortalResp("1"));
        h.Portal.OnLogin(n => { if (n == 3) h.Internet.SetState("online"); });

        await h.CycleInCaptiveAsync();

        Assert.Equal(3, h.Portal.CountFor("11111111"));
        Assert.Equal(0, h.Portal.CountFor("22222222"));
        Assert.Equal(0, h.Notifier.Count("yellow"));
        Assert.Equal(0, h.Notifier.Count("blue"));
        Assert.True(h.Notifier.Has("green", "已自动登录"));
    }

    // 场景 6：密码为空 → 本地拦截不发请求，换下一个账号
    [Fact]
    public async Task EmptyPasswordSkippedLocally()
    {
        using var h = new EngineHarness("11111111|校园网||主\n22222222|校园网|p2|备\n");
        h.Portal.SetScript(new FakePortalResp("1"));
        h.Portal.OnLogin(_ => h.Internet.SetState("online"));

        await h.CycleInCaptiveAsync();

        Assert.Equal(0, h.Portal.CountFor("11111111"));
        Assert.Equal(1, h.Portal.CountFor("22222222"));
    }

    // 场景 7：运行中改 accounts.txt → 下一轮热重载生效
    [Fact]
    public async Task HotReloadBetweenCycles()
    {
        using var h = new EngineHarness("11111111|校园网|p1|主\n22222222|校园网||备\n");
        var hard = new FakePortalResp("0", "密码错误", "1");
        h.Portal.SetScript(hard);

        await h.CycleInCaptiveAsync();

        h.Internet.SetState("online");
        await h.CycleAsIsAsync();

        File.WriteAllText(h.AccountsPath, "11111111|校园网|p1|主\n22222222|校园网|newpass2|备\n");
        h.Portal.SetScript(hard, new FakePortalResp("1"));
        h.Portal.OnLogin(n => { if (n == 3) h.Internet.SetState("online"); });

        await h.CycleInCaptiveAsync();

        Assert.Contains(h.Portal.Reqs, r => r.Account == "22222222" && r.Password == "newpass2");
        Assert.True(h.Notifier.Has("blue", "已切换账号上网"));
    }

    // 场景 8：「校园网」运营商 → 提交无后缀裸学号
    [Fact]
    public async Task CampusCarrierSubmitsBareId()
    {
        using var h = new EngineHarness("20230001|校园网|pwd|主\n");
        h.Portal.SetScript(new FakePortalResp("1"));
        h.Portal.OnLogin(_ => h.Internet.SetState("online"));

        await h.CycleInCaptiveAsync();

        var reqs = h.Portal.Reqs;
        Assert.Single(reqs);
        Assert.Equal("20230001", reqs[0].Account);
    }

    // 场景 9：软重试期间门户失联 → 立刻止损，不尝试备选账号
    [Fact]
    public async Task PortalDeathMidRetryAbortsCycle()
    {
        using var h = new EngineHarness("11111111|校园网|p1|主\n22222222|校园网|p2|备\n");
        h.Portal.SetScript(new FakePortalResp("0", "系统忙！", "3"));
        h.Portal.OnLogin(n =>
        {
            if (n == 1)
            {
                _ = Task.Run(async () =>
                {
                    await Task.Delay(80);
                    h.Portal.Close();
                });
            }
        });

        await h.CycleInCaptiveAsync();

        Assert.True(h.Portal.Reqs.Count <= 2);
        Assert.Equal(0, h.Portal.CountFor("22222222"));
        Assert.Equal(EngineState.NotOnCampus, h.Engine.GetStatus().State);
    }

    // 场景 10：黄色主账号失败提醒只弹一次/段
    [Fact]
    public async Task YellowPrimaryAlertOncePerPeriod()
    {
        using var h = new EngineHarness("11111111|校园网|p1|主\n22222222|校园网|p2|备\n");
        h.Portal.SetScript(new FakePortalResp("0", "该账号已停机", "1"));

        await h.CycleInCaptiveAsync();
        await h.CycleInCaptiveAsync();

        Assert.Equal(1, h.Notifier.Count("yellow"));
        Assert.True(h.Notifier.Has("yellow", "主账号登录失败"));
    }

    // 场景 11：ret_code=2 本机已在线且外网已通 → 视为成功
    [Fact]
    public async Task AlreadyOnlineWithWorkingInternetSucceeds()
    {
        using var h = new EngineHarness("11111111|校园网|p1|主\n");
        h.Portal.SetScript(new FakePortalResp("0", "本机已在线", "2"));
        h.Portal.OnLogin(_ => h.Internet.SetState("online"));

        await h.CycleInCaptiveAsync();

        Assert.Equal(EngineState.Online, h.Engine.GetStatus().State);
        Assert.True(h.Notifier.Has("green", "已自动登录"));
    }

    // 场景 12：引擎共享 HTTP 客户端自带正超时
    [Fact]
    public void EngineClientHasPositiveTimeout()
    {
        using var h = new EngineHarness("11111111|校园网|p1|主\n");
        Assert.True(h.Engine.ClientTimeout > TimeSpan.Zero);
    }

    // 场景 13：Reload 同步更新 Resolver 并清除冷却
    [Fact]
    public async Task ReloadUpdatesResolverAndClearsCooldown()
    {
        using var h = new EngineHarness("11111111|校园网|p1|主\n");
        h.Portal.SetScript(new FakePortalResp("0", "密码错误", "1"));
        await h.CycleInCaptiveAsync();

        var failedSt = h.Engine.GetStatus();
        Assert.Equal(EngineState.Failed, failedSt.State);
        Assert.True(failedSt.CooldownSec > 0);

        var nextCfg = h.Engine.GetConfig();
        nextCfg.WlanUserIP = "198.51.100.77";
        nextCfg.WlanUserMAC = "aa:bb:cc:dd:ee:ff";
        h.Portal.SetScript(new FakePortalResp("1"));
        h.Portal.OnLogin(_ => h.Internet.SetState("online"));

        h.Engine.Reload(nextCfg);
        await h.CycleInCaptiveAsync();

        Assert.Equal(EngineState.Online, h.Engine.GetStatus().State);
        Assert.Equal("198.51.100.77", h.Portal.Reqs[^1].IP);
        Assert.Equal("aabbccddeeff", h.Portal.Reqs[^1].MAC);
    }

    // 场景 14：冷却期内 Kick(false) 清除冷却并允许立即重测
    [Fact]
    public async Task KickClearsCooldown()
    {
        using var h = new EngineHarness("11111111|校园网|p1|主\n");
        h.Portal.SetScript(new FakePortalResp("0", "密码错误", "1"));
        await h.CycleInCaptiveAsync();
        Assert.True(h.Engine.GetStatus().CooldownSec > 0);

        h.Portal.SetScript(new FakePortalResp("1"));
        h.Portal.OnLogin(_ => h.Internet.SetState("online"));
        h.Engine.Kick(false);
        await h.CycleInCaptiveAsync();

        Assert.Equal(EngineState.Online, h.Engine.GetStatus().State);
    }

    // 场景 15：空门户地址直接判 NotOnCampus，不拨号
    [Fact]
    public async Task EmptyPortalHostDoesNotDial()
    {
        using var h = new EngineHarness("11111111|校园网|p1|主\n");
        Assert.Equal(1, h.Engine.GetStatus().Accounts);

        var emptyCfg = h.Engine.GetConfig();
        emptyCfg.PortalHost = "";
        h.Engine.Reload(emptyCfg);

        await h.CycleInCaptiveAsync();

        Assert.Equal(EngineState.NotOnCampus, h.Engine.GetStatus().State);
        Assert.Empty(h.Portal.Reqs);
    }

    // 图标资产完整性检查
    [Fact]
    public void IconAssetsExist()
    {
        var iconDir = ResolveIconsDir();
        var expected = new List<string> { "app.ico", "green.png", "blue.png", "yellow.png", "red.png" };
        foreach (var st in new[] { "online", "reconnecting", "failed", "idle" })
        {
            foreach (var th in new[] { "dark", "light" })
                expected.Add($"tray-{st}-{th}.ico");
        }
        foreach (var name in expected)
        {
            var full = Path.Combine(iconDir, name);
            Assert.True(File.Exists(full) && new FileInfo(full).Length > 0, $"缺少或空的图标资产：{full}");
        }
    }

    private static string ResolveIconsDir([CallerFilePath] string callerFile = "")
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "src", "CampusNet.App", "Assets", "icons");
            if (Directory.Exists(candidate)) return candidate;
            dir = dir.Parent;
        }
        var testDir = Path.GetDirectoryName(callerFile);
        var repoRoot = string.IsNullOrEmpty(testDir)
            ? AppContext.BaseDirectory
            : Path.GetFullPath(Path.Combine(testDir, "..", ".."));
        return Path.Combine(repoRoot, "src", "CampusNet.App", "Assets", "icons");
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (predicate()) return;
            await Task.Delay(25);
        }
        Assert.True(predicate(), $"条件在 {timeout.TotalSeconds:0.#} 秒内未满足");
    }

    // 场景 16：RequestLogoutAndPause 进入 Paused，CycleOnceAsync(false) 跳过不重登，Kick(false) 恢复
    [Fact]
    public async Task RequestLogoutAndPauseSkipsPollingUntilKick()
    {
        using var h = new EngineHarness("11111111|校园网|p1|主账号\n");
        h.Portal.SetScript(new FakePortalResp("1"));
        h.Portal.OnLogin(_ => h.Internet.SetState("online"));
        h.Portal.OnLogout(_ => h.Internet.SetState("captive"));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var runTask = h.Engine.RunAsync(cts.Token);

        await WaitUntilAsync(() => h.Engine.GetStatus().State == EngineState.Online, TimeSpan.FromSeconds(5));
        Assert.Equal(1, h.Portal.CountFor("11111111"));

        h.Engine.RequestLogoutAndPause();
        await WaitUntilAsync(() => h.Engine.GetStatus().State == EngineState.Paused, TimeSpan.FromSeconds(5));

        Assert.True(h.Engine.IsPaused);
        Assert.Equal("已手动下线", h.Engine.GetStatus().StateText);
        Assert.Equal("", h.Engine.GetStatus().Account);
        Assert.True(h.Portal.LogoutCount >= 1);

        // Paused 状态下周期检查直接跳过，不触发重登
        await h.CycleAsIsAsync();
        Assert.Equal(EngineState.Paused, h.Engine.GetStatus().State);
        Assert.Equal(1, h.Portal.CountFor("11111111"));

        // Kick(false) 退出暂停态并立即重登
        h.Engine.Kick(false);
        await WaitUntilAsync(() => h.Engine.GetStatus().State == EngineState.Online && h.Portal.CountFor("11111111") == 2, TimeSpan.FromSeconds(5));
        Assert.False(h.Engine.IsPaused);

        cts.Cancel();
        try { await runTask; } catch (OperationCanceledException) { }
    }

    // 场景 17：RequestSwitchAccount(1) 先注销再登录账号 #2，并记住 activeIdx
    [Fact]
    public async Task RequestSwitchAccountLogsOutAndSwitchesAndRemembersActiveIndex()
    {
        using var h = new EngineHarness("11111111|校园网|p1|主账号\n22222222|校园网|p2|备选账号\n");
        h.Portal.SetScript(new FakePortalResp("1"));
        h.Portal.OnLogin(_ => h.Internet.SetState("online"));
        h.Portal.OnLogout(_ => h.Internet.SetState("captive"));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var runTask = h.Engine.RunAsync(cts.Token);

        await WaitUntilAsync(() => h.Engine.GetStatus().State == EngineState.Online, TimeSpan.FromSeconds(5));
        Assert.Equal("主账号", h.Engine.GetStatus().Account);
        Assert.Equal(1, h.Portal.CountFor("11111111"));

        h.Engine.RequestSwitchAccount(1);
        await WaitUntilAsync(
            () => h.Engine.GetStatus().State == EngineState.Online && h.Engine.GetStatus().Account == "备选账号",
            TimeSpan.FromSeconds(5));

        Assert.True(h.Portal.LogoutCount >= 1);
        Assert.Equal(1, h.Portal.CountFor("22222222"));
        Assert.True(h.Notifier.Has("blue", "已手动切换账号"));

        // 停止后台循环后再次模拟掉线，应记住 activeIdx=1 直接使用备选账号，不再请求主账号
        cts.Cancel();
        try { await runTask; } catch (OperationCanceledException) { }

        await h.CycleInCaptiveAsync();
        Assert.Equal(1, h.Portal.CountFor("11111111"));
        Assert.Equal(2, h.Portal.CountFor("22222222"));
    }

    // 场景 18：RequestSwitchAccount 目标账号失败时进入 Failed，不偷偷切去其他账号
    [Fact]
    public async Task RequestSwitchAccountFailureDoesNotFallbackToOtherAccount()
    {
        using var h = new EngineHarness("11111111|校园网|p1|主账号\n22222222|校园网|p2|备选账号\n");
        h.Portal.SetScript(new FakePortalResp("0", "密码错误", "1"));
        h.Internet.SetState("captive");

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await h.Engine.SwitchAccountAsync(1, cts.Token);

        var st = h.Engine.GetStatus();
        Assert.Equal(EngineState.Failed, st.State);
        Assert.Equal(0, h.Portal.CountFor("11111111"));
        Assert.Equal(1, h.Portal.CountFor("22222222"));
        Assert.Single(st.LastAttempts);
        Assert.Equal("备选账号", st.LastAttempts[0].Name);
    }

    // 场景 19：TriggerNetworkEvent 在正常态触发秒登，在 Paused 态被忽略
    [Fact]
    public async Task TriggerNetworkEventTriggersLoginWhenActiveAndIgnoresWhenPaused()
    {
        using var h = new EngineHarness("11111111|校园网|p1|主账号\n");
        h.Portal.SetScript(new FakePortalResp("1"));
        h.Portal.OnLogin(_ => h.Internet.SetState("online"));
        h.Portal.OnLogout(_ => h.Internet.SetState("captive"));
        h.Internet.SetState("online");

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var runTask = h.Engine.RunAsync(cts.Token);

        await WaitUntilAsync(() => h.Engine.GetStatus().State == EngineState.Online, TimeSpan.FromSeconds(5));
        Assert.Equal(0, h.Portal.CountFor("11111111"));

        // 模拟突然掉线 + 网络变化事件 → 立即秒登（不等 60s 周期）
        h.Internet.SetState("captive");
        h.Engine.TriggerNetworkEvent("Wi-Fi 已连接");
        await WaitUntilAsync(() => h.Portal.CountFor("11111111") == 1 && h.Engine.GetStatus().State == EngineState.Online, TimeSpan.FromSeconds(5));

        // 暂停后再触发网络事件 → 忽略不登录
        h.Engine.RequestLogoutAndPause();
        await WaitUntilAsync(() => h.Engine.GetStatus().State == EngineState.Paused, TimeSpan.FromSeconds(5));

        h.Engine.TriggerNetworkEvent("系统从休眠恢复");
        await Task.Delay(250);
        Assert.Equal(EngineState.Paused, h.Engine.GetStatus().State);
        Assert.Equal(1, h.Portal.CountFor("11111111"));

        cts.Cancel();
        try { await runTask; } catch (OperationCanceledException) { }
    }

    // 场景 20：UpdateUiConfig 不清空冷却、不重置解析缓存
    [Fact]
    public async Task UpdateUiConfigPreservesCooldownAndResolver()
    {
        using var h = new EngineHarness("11111111|校园网|p1|主\n");
        h.Portal.SetScript(new FakePortalResp("0", "密码错误", "1"));
        await h.CycleInCaptiveAsync();

        var before = h.Engine.GetStatus();
        Assert.Equal(EngineState.Failed, before.State);
        Assert.True(before.CooldownSec > 0);

        var next = h.Engine.GetConfig();
        next.UiTheme = "dark";
        next.UiSurface = "mica";
        next.WindowWidth = 1040;
        next.WindowHeight = 760;
        h.Engine.UpdateUiConfig(next);

        var after = h.Engine.GetStatus();
        Assert.Equal(EngineState.Failed, after.State);
        Assert.True(after.CooldownSec > 0);
        Assert.Equal("dark", h.Engine.GetConfig().UiTheme);
        Assert.Equal(1040, h.Engine.GetConfig().WindowWidth);
    }

    // 场景 21：RefreshAccounts 在账号重排后自动同步 activeIdx 与当前账号名
    [Fact]
    public async Task RefreshAccountsReconcilesActiveIndexAfterReorder()
    {
        using var h = new EngineHarness("11111111|校园网|p1|主账号\n22222222|校园网|p2|备选账号\n");
        h.Portal.SetScript(
            new FakePortalResp("0", "已停机", "1"),
            new FakePortalResp("1"),
            new FakePortalResp("1"));
        h.Portal.OnLogin(n => { if (n >= 2) h.Internet.SetState("online"); });

        await h.CycleInCaptiveAsync();
        Assert.Equal("备选账号", h.Engine.GetStatus().Account);

        // 将备选账号上移为第 1 个账号并改备注名
        File.WriteAllText(h.AccountsPath, "22222222|校园网|p2|新主号\n11111111|校园网|p1|旧主号\n");
        h.Engine.RefreshAccounts();

        Assert.Equal("新主号", h.Engine.GetStatus().Account);

        // 掉线重登时应直接用 index=0（22222222）而不会误用旧主号
        await h.CycleInCaptiveAsync();
        Assert.Equal(2, h.Portal.CountFor("22222222"));
        Assert.Equal(1, h.Portal.CountFor("11111111"));
    }

    // 场景 22：手动切号时门户返回 ret_code=2（旧会话未退净）不误判为成功
    [Fact]
    public async Task SwitchAccountDoesNotTreatStaleAlreadyOnlineAsSuccess()
    {
        using var h = new EngineHarness("11111111|校园网|p1|主账号\n22222222|校园网|p2|备选账号\n");
        h.Portal.SetScript(new FakePortalResp("0", "本机已在线", "2"));
        h.Internet.SetState("online");

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await h.Engine.SwitchAccountAsync(1, cts.Token);

        var st = h.Engine.GetStatus();
        Assert.Equal(EngineState.Failed, st.State);
        Assert.True(h.Portal.LogoutCount >= 2);
        Assert.Equal(3, h.Portal.CountFor("22222222"));
        Assert.Contains("尚未完全下线", st.LastAttempts[0].Reason);
    }

    // 场景 23：未取消外部 ct 时直接 Dispose()，RunAsync 应干净退出不空转
    [Fact]
    public async Task DisposeExitsRunAsyncCleanlyWithoutCancelingExternalToken()
    {
        using var h = new EngineHarness("11111111|校园网|p1|主账号\n");
        h.Internet.SetState("online");

        var runTask = h.Engine.RunAsync(CancellationToken.None);
        await WaitUntilAsync(() => h.Engine.GetStatus().State == EngineState.Online, TimeSpan.FromSeconds(5));

        h.Engine.Dispose();
        var completed = await Task.WhenAny(runTask, Task.Delay(TimeSpan.FromSeconds(3)));
        Assert.Same(runTask, completed);
        await runTask;
    }

    // 场景 24：切号支持 expectedFull 防索引漂移，失败后清空旧账号且不显示冷却中，日志不输出密码长度
    [Fact]
    public async Task SwitchAccountUsesExpectedFullClearsOldOnFailureAndOmitsPasswordLength()
    {
        using var h = new EngineHarness("11111111|校园网|supersecret|主账号\n22222222|校园网|p2|备选账号\n");
        h.Portal.SetScript(new FakePortalResp("1"));
        h.Portal.OnLogin(_ => h.Internet.SetState("online"));
        h.Portal.OnLogout(_ => h.Internet.SetState("captive"));

        await h.CycleInCaptiveAsync();
        Assert.Equal("主账号", h.Engine.GetStatus().Account);
        var logText = File.ReadAllText(h.LogPath);
        Assert.DoesNotContain("密码长度", logText);
        Assert.DoesNotContain("supersecret", logText);

        // 重排文件后，按旧 index=1 + expectedFull="22222222" 仍能命中索引 0 的 22222222
        File.WriteAllText(h.AccountsPath, "22222222|校园网|p2|备选账号\n11111111|校园网|supersecret|主账号\n");
        h.Portal.SetScript(new FakePortalResp("0", "密码错误", "1"));
        await h.Engine.SwitchAccountAsync(1, "22222222", CancellationToken.None);

        var st = h.Engine.GetStatus();
        Assert.Equal(EngineState.Failed, st.State);
        Assert.Equal(0, st.CooldownSec);
        Assert.DoesNotContain("冷却中", st.StateText);
        Assert.Equal("", st.Account);
        Assert.Equal("", st.AccountFull);
        Assert.Equal(1, h.Portal.CountFor("22222222"));

        // 不存在的 expectedFull 不触发切号
        await h.Engine.SwitchAccountAsync(0, "99999999", CancellationToken.None);
        Assert.Equal(1, h.Portal.CountFor("22222222"));
    }
}
