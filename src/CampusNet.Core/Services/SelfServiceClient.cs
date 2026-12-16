using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CampusNet.Core.Models;

namespace CampusNet.Core.Services;

public sealed partial class SelfServiceClient : IDisposable
{
    static SelfServiceClient()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _urlLock = new();
    private readonly HttpMessageHandler? _customHandler;
    private readonly CancellationTokenSource _disposeCts = new();

    private sealed class AccountMismatchException(string expectedUid, string actualUid)
        : Exception($"自助服务返回账号（{actualUid}）与目标账号（{expectedUid}）不一致")
    {
        public string ExpectedUid { get; } = expectedUid;
        public string ActualUid { get; } = actualUid;
    }

    private sealed class SessionExpiredException() : Exception("自助服务会话已过期");

    private string _baseUrl;
    private bool _sessionDirty;
    private HttpClient? _http;
    private int _disposed;

    private string? _loggedInUid;
    private bool _hasPendingCaptchaLogin;
    private string? _pendingUid;
    private string? _pendingCheckCode;
    private string? _pendingVerifyAction;

    [GeneratedRegex(@"name\s*=\s*[""']checkcode[""'][^>]*value\s*=\s*[""']([^""']+)[""']", RegexOptions.IgnoreCase)]
    private static partial Regex CheckCodeRegex1();

    [GeneratedRegex(@"value\s*=\s*[""']([^""']+)[""'][^>]*name\s*=\s*[""']checkcode[""']", RegexOptions.IgnoreCase)]
    private static partial Regex CheckCodeRegex2();

    [GeneratedRegex(@"<form[^>]*action\s*=\s*[""']([^""']+)[""']", RegexOptions.IgnoreCase)]
    private static partial Regex FormActionRegex();

    [GeneratedRegex(@"<[^>]*\bid\s*=\s*[""']randomDiv[""'][^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex RandomDivTagRegex();

    [GeneratedRegex(@"\bclass\s*=\s*[""']([^""']*)[""']", RegexOptions.IgnoreCase)]
    private static partial Regex ClassAttrRegex();

    [GeneratedRegex(@"\bstyle\s*=\s*[""']([^""']*)[""']", RegexOptions.IgnoreCase)]
    private static partial Regex StyleAttrRegex();

    [GeneratedRegex(@"display\s*:\s*none", RegexOptions.IgnoreCase)]
    private static partial Regex DisplayNoneRegex();

    [GeneratedRegex(@"\}\)\s*\(\s*(['""])([^'""{}]{1,200})\1\s*\)\s*;")]
    private static partial Regex LoginAlertRegex();

    [GeneratedRegex(@"window\.user\s*=\s*user\s*\|\|\s*\{\}\s*;\s*\}\)\s*\(\s*", RegexOptions.Singleline)]
    private static partial Regex WindowUserAnchorRegex();

    [GeneratedRegex(@"\(\s*(?=\{\s*""accessGrant"")", RegexOptions.Singleline)]
    private static partial Regex AccessGrantAnchorRegex();

    [GeneratedRegex(@"<span\s+class\s*=\s*[""'][^""']*\blabel\s+label-[^""']+[""'][^>]*>([^<]+)</span>", RegexOptions.IgnoreCase)]
    private static partial Regex StatusLabelRegex();

    [GeneratedRegex(@"\|dn=.*$", RegexOptions.IgnoreCase)]
    private static partial Regex GroupDnSuffixRegex();

    public SelfServiceClient(string baseUrl = "", HttpMessageHandler? customHandler = null)
    {
        _baseUrl = AppConfig.NormalizeSelfServiceUrl(baseUrl);
        _customHandler = customHandler;
        _http = CreateHttpClient(customHandler);
    }

    public string BaseUrl
    {
        get { lock (_urlLock) return _baseUrl; }
    }

    public void UpdateBaseUrl(string baseUrl)
    {
        var normalized = AppConfig.NormalizeSelfServiceUrl(baseUrl);
        lock (_urlLock)
        {
            if (string.Equals(_baseUrl, normalized, StringComparison.OrdinalIgnoreCase))
                return;
            _baseUrl = normalized;
            _sessionDirty = true;
        }
    }

    public async Task<SelfServiceFetchResult> FetchAccountInfoAsync(
        string uid,
        string password,
        string? captchaCode = null,
        CancellationToken ct = default)
    {
        using var linkedCts = CreateLinkedDisposeCts(ct);
        var opCt = linkedCts.Token;

        var cleanUid = CleanUid(uid);
        if (string.IsNullOrWhiteSpace(cleanUid))
            return new SelfServiceFetchResult(false, false, null, "账号不能为空", null);

        await _gate.WaitAsync(opCt).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            var baseUrl = SyncBaseUrlAndResetIfNeeded();
            if (string.IsNullOrWhiteSpace(baseUrl))
                return new SelfServiceFetchResult(false, false, null, "尚未配置自助服务地址，请先在常规设置填写或点击「自动探测门户」", null);

            for (var attempt = 0; attempt < 2; attempt++)
            {
                try
                {
                    return await FetchAccountInfoCoreAsync(baseUrl, cleanUid, password, captchaCode, opCt).ConfigureAwait(false);
                }
                catch (AccountMismatchException ex) when (attempt == 0 && string.IsNullOrWhiteSpace(captchaCode))
                {
                    await TryLogoutCustomHandlerAsync(baseUrl, opCt).ConfigureAwait(false);
                    ResetHttpSession();
                    _ = ex;
                }
                catch (AccountMismatchException ex)
                {
                    ResetHttpSession();
                    return new SelfServiceFetchResult(
                        false, false, null,
                        $"自助服务返回账号（{ex.ActualUid}）与目标账号（{ex.ExpectedUid}）不一致，请稍后重试",
                        null);
                }
                catch (SessionExpiredException) when (attempt == 0 && string.IsNullOrWhiteSpace(captchaCode))
                {
                    ResetHttpSession();
                }
                catch (SessionExpiredException)
                {
                    ResetHttpSession();
                    return new SelfServiceFetchResult(false, false, null, "自助服务会话已过期，请刷新重试", null);
                }
            }

            return new SelfServiceFetchResult(false, false, null, "获取账户信息失败，请重试", null);
        }
        catch (OperationCanceledException) when (opCt.IsCancellationRequested)
        {
            throw;
        }
        catch (ObjectDisposedException)
        {
            throw;
        }
        catch (TaskCanceledException)
        {
            return new SelfServiceFetchResult(false, false, null, "连接自助服务系统超时", null);
        }
        catch (HttpRequestException ex)
        {
            return new SelfServiceFetchResult(false, false, null, $"无法连接自助服务系统：{ex.Message}", null);
        }
        catch (Exception ex)
        {
            return new SelfServiceFetchResult(false, false, null, $"获取账户信息失败：{ex.Message}", null);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<SelfServiceFetchResult> FetchAccountInfoCoreAsync(
        string baseUrl,
        string cleanUid,
        string password,
        string? captchaCode,
        CancellationToken ct)
    {
        // 1. 若切换了目标账号，强制清理旧会话与 Cookie，彻底避免串显上一个账号数据
        if (_loggedInUid is not null && !string.Equals(_loggedInUid, cleanUid, StringComparison.OrdinalIgnoreCase))
        {
            await TryLogoutCustomHandlerAsync(baseUrl, ct).ConfigureAwait(false);
            ResetHttpSession();
        }

        // 2. 优先尝试复用同账号已有会话
        if (string.Equals(_loggedInUid, cleanUid, StringComparison.OrdinalIgnoreCase) &&
            string.IsNullOrWhiteSpace(captchaCode))
        {
            var reusedHtml = await TryFetchDashboardWithExistingSessionAsync(baseUrl, ct).ConfigureAwait(false);
            if (reusedHtml is not null)
            {
                var reusedInfo = await ParseDashboardAndOnlineListAsync(baseUrl, cleanUid, reusedHtml, ct).ConfigureAwait(false);
                return new SelfServiceFetchResult(true, false, null, "", reusedInfo);
            }
            ResetHttpSession();
        }

        if (string.IsNullOrEmpty(password))
            return new SelfServiceFetchResult(false, false, null, "密码不能为空", null);

        // 3. 登录流程：准备 checkcode / verifyAction，检查图形验证码
        string checkcode;
        string verifyAction;
        string submitCaptchaCode;

        var reusePendingCaptcha =
            _hasPendingCaptchaLogin &&
            string.Equals(_pendingUid, cleanUid, StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(captchaCode) &&
            !string.IsNullOrEmpty(_pendingCheckCode);

        if (reusePendingCaptcha)
        {
            checkcode = _pendingCheckCode!;
            verifyAction = string.IsNullOrWhiteSpace(_pendingVerifyAction) ? "/login/verify" : _pendingVerifyAction!;
            submitCaptchaCode = (captchaCode ?? "").Trim();
        }
        else
        {
            if (_customHandler is null)
                ResetHttpSession();
            else
                ResetPendingCaptcha();

            var (loginStatus, loginPageHtml) = await FetchLoginPageWithSessionResetAsync(baseUrl, ct).ConfigureAwait(false);
            if ((int)loginStatus < 200 || (int)loginStatus >= 300)
            {
                return new SelfServiceFetchResult(
                    false, false, null,
                    $"无法访问自助服务登录页（HTTP {(int)loginStatus}）",
                    null);
            }

            checkcode = ExtractCheckCode(loginPageHtml);
            verifyAction = ExtractFormAction(loginPageHtml);
            var needsCaptcha = IsCaptchaVisible(loginPageHtml);

            // 按浏览器行为请求一次 randomCode 以初始化 session 验证码
            var captchaBytes = await FetchRandomCodeBytesAsync(baseUrl, ct).ConfigureAwait(false);

            if (needsCaptcha)
            {
                _hasPendingCaptchaLogin = true;
                _pendingUid = cleanUid;
                _pendingCheckCode = checkcode;
                _pendingVerifyAction = verifyAction;
                var msg = string.IsNullOrWhiteSpace(captchaCode) ? "需要输入验证码" : "验证码已更新，请重新输入";
                return new SelfServiceFetchResult(false, true, captchaBytes, msg, null);
            }
            submitCaptchaCode = "";
        }

        // 4. 提交登录表单
        var verifyUrl = ResolveUrl(baseUrl, verifyAction);
        using var postReq = new HttpRequestMessage(HttpMethod.Post, verifyUrl);
        postReq.Headers.TryAddWithoutValidation("Referer", $"{baseUrl}/login/");
        postReq.Content = new FormUrlEncodedContent(new[]
        {
            new KeyValuePair<string, string>("foo", ""),
            new KeyValuePair<string, string>("bar", ""),
            new KeyValuePair<string, string>("checkcode", checkcode),
            new KeyValuePair<string, string>("account", cleanUid),
            new KeyValuePair<string, string>("password", password),
            new KeyValuePair<string, string>("code", submitCaptchaCode)
        });

        ResetPendingCaptcha();
        using var postResp = await GetHttpOrThrow().SendAsync(postReq, ct).ConfigureAwait(false);

        string? dashboardHtml = null;
        string? loginFailHtml = null;

        if (IsRedirect(postResp.StatusCode))
        {
            var location = postResp.Headers.Location?.ToString() ?? "";
            if (location.Contains("dashboard", StringComparison.OrdinalIgnoreCase))
            {
                dashboardHtml = await GetWithSingleRedirectAsync(baseUrl, ResolveUrl(baseUrl, location), ct).ConfigureAwait(false);
            }
            else
            {
                var target = string.IsNullOrWhiteSpace(location) ? $"{baseUrl}/login/" : ResolveUrl(baseUrl, location);
                loginFailHtml = await GetWithSingleRedirectAsync(baseUrl, target, ct).ConfigureAwait(false);
            }
        }
        else if (postResp.StatusCode == HttpStatusCode.OK)
        {
            var body = await postResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (LooksLikeDashboard(body))
                dashboardHtml = body;
            else
                loginFailHtml = body;
        }
        else
        {
            return new SelfServiceFetchResult(
                false, false, null,
                $"自助服务登录请求失败（HTTP {(int)postResp.StatusCode}）",
                null);
        }

        if (dashboardHtml is null || !LooksLikeDashboard(dashboardHtml))
        {
            var failHtml = loginFailHtml ?? dashboardHtml ?? "";
            var errMsg = ExtractLoginError(failHtml);

            if (IsCaptchaVisible(failHtml))
            {
                var freshCheckCode = ExtractCheckCode(failHtml);
                var freshAction = ExtractFormAction(failHtml);
                var captchaBytes = await FetchRandomCodeBytesAsync(baseUrl, ct).ConfigureAwait(false);

                _hasPendingCaptchaLogin = true;
                _pendingUid = cleanUid;
                _pendingCheckCode = string.IsNullOrEmpty(freshCheckCode) ? checkcode : freshCheckCode;
                _pendingVerifyAction = freshAction;

                return new SelfServiceFetchResult(
                    false, true, captchaBytes,
                    string.IsNullOrEmpty(errMsg) ? "需要输入验证码" : errMsg,
                    null);
            }

            return new SelfServiceFetchResult(
                false, false, null,
                string.IsNullOrEmpty(errMsg) ? "自助服务登录失败，请检查账号或密码" : errMsg,
                null);
        }

        // 5. 解析仪表盘 + 在线设备列表（含账号一致性校验，不一致将抛出 AccountMismatchException）
        var info = await ParseDashboardAndOnlineListAsync(baseUrl, cleanUid, dashboardHtml, ct).ConfigureAwait(false);
        _loggedInUid = cleanUid;
        return new SelfServiceFetchResult(true, false, null, "", info);
    }

    public async Task<SelfServiceFetchResult> RefreshCaptchaAsync(string uid, CancellationToken ct = default)
    {
        using var linkedCts = CreateLinkedDisposeCts(ct);
        var opCt = linkedCts.Token;

        var cleanUid = CleanUid(uid);
        if (string.IsNullOrWhiteSpace(cleanUid))
            return new SelfServiceFetchResult(false, false, null, "账号不能为空", null);

        await _gate.WaitAsync(opCt).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            var baseUrl = SyncBaseUrlAndResetIfNeeded();
            if (string.IsNullOrWhiteSpace(baseUrl))
                return new SelfServiceFetchResult(false, false, null, "尚未配置自助服务地址，请先在常规设置填写或点击「自动探测门户」", null);
            if (_customHandler is null)
                ResetHttpSession();
            else
                ResetPendingCaptcha();

            var (loginStatus, loginPageHtml) = await FetchLoginPageWithSessionResetAsync(baseUrl, opCt).ConfigureAwait(false);
            if ((int)loginStatus < 200 || (int)loginStatus >= 300)
            {
                return new SelfServiceFetchResult(
                    false, false, null,
                    $"刷新验证码失败（HTTP {(int)loginStatus}）",
                    null);
            }

            var checkcode = ExtractCheckCode(loginPageHtml);
            var verifyAction = ExtractFormAction(loginPageHtml);
            var captchaBytes = await FetchRandomCodeBytesAsync(baseUrl, opCt).ConfigureAwait(false);

            _hasPendingCaptchaLogin = true;
            _pendingUid = cleanUid;
            _pendingCheckCode = checkcode;
            _pendingVerifyAction = verifyAction;
            return new SelfServiceFetchResult(false, true, captchaBytes, "请输入新验证码", null);
        }
        catch (OperationCanceledException) when (opCt.IsCancellationRequested)
        {
            throw;
        }
        catch (ObjectDisposedException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new SelfServiceFetchResult(false, false, null, $"刷新验证码失败：{ex.Message}", null);
        }
        finally
        {
            _gate.Release();
        }
    }

    public Task<SelfServiceKickResult> KickDeviceAsync(string sessionId, CancellationToken ct = default)
        => KickDeviceAsync(sessionId, null, ct);

    public async Task<SelfServiceKickResult> KickDeviceAsync(string sessionId, string? expectedUid, CancellationToken ct = default)
    {
        using var linkedCts = CreateLinkedDisposeCts(ct);
        var opCt = linkedCts.Token;

        if (string.IsNullOrWhiteSpace(sessionId))
            return new SelfServiceKickResult(false, "会话 ID 不能为空");

        await _gate.WaitAsync(opCt).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            var baseUrl = SyncBaseUrlAndResetIfNeeded();
            if (string.IsNullOrWhiteSpace(baseUrl))
                return new SelfServiceKickResult(false, "尚未配置自助服务地址，请先在常规设置填写或点击「自动探测门户」");

            if (string.IsNullOrEmpty(_loggedInUid))
                return new SelfServiceKickResult(false, "自助服务尚未登录，请先刷新账户信息");

            if (!string.IsNullOrWhiteSpace(expectedUid))
            {
                var cleanExpected = CleanUid(expectedUid);
                if (!string.Equals(_loggedInUid, cleanExpected, StringComparison.OrdinalIgnoreCase))
                    return new SelfServiceKickResult(false, "自助服务会话已切换至其他账号，请先刷新后再执行下线");
            }

            var url = $"{baseUrl}/dashboard/tooffline?sessionid={Uri.EscapeDataString(sessionId.Trim())}";
            using var resp = await GetHttpOrThrow().GetAsync(url, opCt).ConfigureAwait(false);

            if (IsRedirect(resp.StatusCode))
            {
                _loggedInUid = null;
                return new SelfServiceKickResult(false, "自助服务会话已过期，请先刷新账户信息");
            }

            if (resp.StatusCode != HttpStatusCode.OK)
                return new SelfServiceKickResult(false, $"强制下线请求失败（HTTP {(int)resp.StatusCode}）");

            var body = await resp.Content.ReadAsStringAsync(opCt).ConfigureAwait(false);
            if (ContainsLoginVerifyForm(body))
            {
                _loggedInUid = null;
                return new SelfServiceKickResult(false, "自助服务会话已过期，请先刷新账户信息");
            }
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return new SelfServiceKickResult(false, "强制下线响应格式异常");
            var ok = LooseBool(root, "success");
            var msg = LooseString(root, "msg");
            if (string.IsNullOrEmpty(msg)) msg = LooseString(root, "message");

            if (ok)
                return new SelfServiceKickResult(true, string.IsNullOrEmpty(msg) ? "已强制下线该设备" : msg);

            return new SelfServiceKickResult(false, string.IsNullOrEmpty(msg) ? "强制下线失败" : msg);
        }
        catch (OperationCanceledException) when (opCt.IsCancellationRequested)
        {
            throw;
        }
        catch (ObjectDisposedException)
        {
            throw;
        }
        catch (TaskCanceledException)
        {
            return new SelfServiceKickResult(false, "强制下线请求超时");
        }
        catch (HttpRequestException ex)
        {
            return new SelfServiceKickResult(false, $"无法连接自助服务系统：{ex.Message}");
        }
        catch (Exception ex)
        {
            return new SelfServiceKickResult(false, $"强制下线失败：{ex.Message}");
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { _disposeCts.Cancel(); } catch { }
        var oldHttp = Interlocked.Exchange(ref _http, null);
        try { oldHttp?.Dispose(); } catch { }
        try { _disposeCts.Dispose(); } catch { }
    }

    private CancellationTokenSource CreateLinkedDisposeCts(CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        try
        {
            return CancellationTokenSource.CreateLinkedTokenSource(ct, _disposeCts.Token);
        }
        catch (ObjectDisposedException)
        {
            throw new ObjectDisposedException(nameof(SelfServiceClient));
        }
    }

    private HttpClient GetHttpOrThrow()
        => Volatile.Read(ref _http) ?? throw new ObjectDisposedException(nameof(SelfServiceClient));

    private static HttpClient CreateHttpClient(HttpMessageHandler? customHandler)
    {
        if (customHandler is not null)
        {
            return new HttpClient(customHandler, disposeHandler: false)
            {
                Timeout = TimeSpan.FromSeconds(15),
                MaxResponseContentBufferSize = 4 * 1024 * 1024
            };
        }

        var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false,
            CookieContainer = new CookieContainer(),
            UseCookies = true,
            ConnectTimeout = TimeSpan.FromSeconds(5)
        };
        return new HttpClient(handler, disposeHandler: true)
        {
            Timeout = TimeSpan.FromSeconds(15),
            MaxResponseContentBufferSize = 4 * 1024 * 1024
        };
    }

    private string SyncBaseUrlAndResetIfNeeded()
    {
        string currentUrl;
        bool dirty;
        lock (_urlLock)
        {
            currentUrl = _baseUrl;
            dirty = _sessionDirty;
            _sessionDirty = false;
        }

        if (dirty)
        {
            ResetHttpSession();
        }

        return currentUrl;
    }

    private void ResetHttpSession()
    {
        _loggedInUid = null;
        ResetPendingCaptcha();
        if (_customHandler is null)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            var nextHttp = CreateHttpClient(null);
            if (Volatile.Read(ref _disposed) != 0)
            {
                nextHttp.Dispose();
                throw new ObjectDisposedException(nameof(SelfServiceClient));
            }
            var oldHttp = Interlocked.Exchange(ref _http, nextHttp);
            try { oldHttp?.Dispose(); } catch { }
        }
    }

    private async Task TryLogoutCustomHandlerAsync(string baseUrl, CancellationToken ct)
    {
        if (_customHandler is null) return;
        try
        {
            using var resp = await GetHttpOrThrow().GetAsync($"{baseUrl}/login/logout", ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // 测试或服务端不支持 /login/logout 时忽略，继续重登
        }
    }

    private async Task<(HttpStatusCode Status, string Html)> FetchLoginPageWithSessionResetAsync(string baseUrl, CancellationToken ct)
    {
        using var resp = await GetHttpOrThrow().GetAsync($"{baseUrl}/login/", ct).ConfigureAwait(false);
        if (IsRedirect(resp.StatusCode))
        {
            ResetHttpSession();
            using var retryResp = await GetHttpOrThrow().GetAsync($"{baseUrl}/login/", ct).ConfigureAwait(false);
            var retryHtml = await retryResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            return (retryResp.StatusCode, retryHtml);
        }

        var html = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        return (resp.StatusCode, html);
    }

    private void ResetPendingCaptcha()
    {
        _hasPendingCaptchaLogin = false;
        _pendingUid = null;
        _pendingCheckCode = null;
        _pendingVerifyAction = null;
    }

    private async Task<string?> TryFetchDashboardWithExistingSessionAsync(string baseUrl, CancellationToken ct)
    {
        using var resp = await GetHttpOrThrow().GetAsync($"{baseUrl}/dashboard", ct).ConfigureAwait(false);
        if (IsRedirect(resp.StatusCode))
        {
            var loc = resp.Headers.Location?.ToString() ?? "";
            if (loc.Contains("/login", StringComparison.OrdinalIgnoreCase))
                return null;
            if (!string.IsNullOrWhiteSpace(loc))
            {
                var html = await GetWithSingleRedirectAsync(baseUrl, ResolveUrl(baseUrl, loc), ct).ConfigureAwait(false);
                return LooksLikeDashboard(html) ? html : null;
            }
            return null;
        }

        if (resp.StatusCode != HttpStatusCode.OK)
            return null;

        var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (ContainsLoginVerifyForm(body))
            return null;

        return LooksLikeDashboard(body) ? body : null;
    }

    private async Task<string> GetWithSingleRedirectAsync(string baseUrl, string url, CancellationToken ct)
    {
        using var resp = await GetHttpOrThrow().GetAsync(url, ct).ConfigureAwait(false);
        if (IsRedirect(resp.StatusCode))
        {
            var loc = resp.Headers.Location?.ToString();
            if (!string.IsNullOrWhiteSpace(loc))
            {
                var nextUrl = ResolveUrl(baseUrl, loc);
                using var resp2 = await GetHttpOrThrow().GetAsync(nextUrl, ct).ConfigureAwait(false);
                return await resp2.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            }
        }
        return await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
    }

    private async Task<byte[]?> FetchRandomCodeBytesAsync(string baseUrl, CancellationToken ct)
    {
        var t = Random.Shared.NextDouble().ToString("0.################", CultureInfo.InvariantCulture);
        using var resp = await GetHttpOrThrow().GetAsync($"{baseUrl}/login/randomCode?t={t}", ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode) return null;
        return await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
    }

    private async Task<SelfServiceAccountInfo> ParseDashboardAndOnlineListAsync(
        string baseUrl, string cleanUid, string dashboardHtml, CancellationToken ct)
    {
        var userJson = ExtractWindowUserJson(dashboardHtml);
        if (string.IsNullOrWhiteSpace(userJson))
            throw new InvalidDataException("未能从自助服务页面解析到用户信息（window.user）");

        using var doc = JsonDocument.Parse(userJson);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("自助服务用户信息格式异常");

        var rawUserName = LooseString(root, "userName").Trim();
        if (!string.IsNullOrEmpty(rawUserName) &&
            !string.Equals(CleanUid(rawUserName), cleanUid, StringComparison.OrdinalIgnoreCase))
        {
            throw new AccountMismatchException(cleanUid, rawUserName);
        }

        var userName = string.IsNullOrEmpty(rawUserName) ? cleanUid : rawUserName;
        var realName = LooseString(root, "userRealName").Trim();
        var leftMoney = LooseDecimal(root, "leftMoney");
        var useFlag = root.TryGetProperty("useFlag", out _) ? LooseInt(root, "useFlag") : 1;
        var stopReason = LooseString(root, "stopReason").Trim();

        // Dr.COM Self-Service 的 leftFlow / useFlow 单位为 MB，此处按 KB 统一存储（1 MB = 1024 KB）
        var leftFlowMB = LooseDecimal(root, "leftFlow");
        var useFlowMB = LooseDecimal(root, "useFlow");
        var leftFlowKB = SafeMultiplyToLong(leftFlowMB, 1024m);
        var useFlowKB = SafeMultiplyToLong(useFlowMB, 1024m);

        var packageName = ExtractPackageName(root);
        var maxDevices = 0;
        if (root.TryGetProperty("userGroup", out var ug) && ug.ValueKind == JsonValueKind.Object)
            maxDevices = LooseInt(ug, "ipMaxCount");

        var statusText = "";
        var labelMatch = StatusLabelRegex().Match(dashboardHtml);
        if (labelMatch.Success)
            statusText = labelMatch.Groups[1].Value.Trim();

        if (string.IsNullOrEmpty(statusText))
            statusText = (useFlag == 0 && !string.IsNullOrEmpty(stopReason)) ? "停机" : "正常";

        var isStopped = statusText.Contains('停') || (!string.IsNullOrEmpty(stopReason) && useFlag == 0);

        var devices = await FetchOnlineDevicesAsync(baseUrl, ct).ConfigureAwait(false);

        return new SelfServiceAccountInfo(
            UserName: userName,
            RealName: realName,
            LeftMoney: leftMoney,
            StatusText: statusText,
            IsStopped: isStopped,
            StopReason: stopReason,
            PackageName: packageName,
            MaxDevices: maxDevices,
            LeftFlowKB: leftFlowKB,
            UseFlowKB: useFlowKB,
            OnlineDevices: devices,
            FetchedAt: DateTimeOffset.Now);
    }

    private async Task<List<SelfServiceDevice>> FetchOnlineDevicesAsync(string baseUrl, CancellationToken ct)
    {
        var list = new List<SelfServiceDevice>();
        using var resp = await GetHttpOrThrow().GetAsync($"{baseUrl}/dashboard/getOnlineList", ct).ConfigureAwait(false);
        if (IsRedirect(resp.StatusCode))
        {
            _loggedInUid = null;
            throw new SessionExpiredException();
        }
        if (resp.StatusCode != HttpStatusCode.OK)
            return list;

        var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (ContainsLoginVerifyForm(body))
        {
            _loggedInUid = null;
            throw new SessionExpiredException();
        }
        if (string.IsNullOrWhiteSpace(body))
            return list;

        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
                return list;

            foreach (var item in doc.RootElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                var terminal = LooseString(item, "terminalType").Trim().TrimStart('#').Trim();
                list.Add(new SelfServiceDevice(
                    SessionId: LooseString(item, "sessionId").Trim(),
                    LoginTime: LooseString(item, "loginTime").Trim(),
                    Ip: LooseString(item, "ip").Trim(),
                    Mac: FormatMac(LooseString(item, "mac")),
                    UseTimeSeconds: LooseLong(item, "useTime"),
                    DownFlowKB: LooseLong(item, "downFlow"),
                    UpFlowKB: LooseLong(item, "upFlow"),
                    HostName: LooseString(item, "hostName").Trim(),
                    TerminalType: terminal));
            }
        }
        catch (JsonException)
        {
            // 在线列表返回非 JSON 时降级为空列表，不影响账户基本信息展示
        }

        return list;
    }

    public static string CleanUid(string? uid)
    {
        var s = (uid ?? "").Trim();
        var at = s.IndexOf('@');
        if (at > 0) s = s[..at];
        return s.Trim();
    }

    internal static string FormatMac(string? mac)
    {
        var raw = (mac ?? "").Trim();
        if (string.IsNullOrEmpty(raw)) return "";

        var hex = raw.Replace("-", "").Replace(":", "").Replace(".", "").Replace(" ", "");
        if (hex.Length == 12 && hex.All(char.IsAsciiHexDigit))
        {
            hex = hex.ToUpperInvariant();
            return $"{hex[0..2]}-{hex[2..4]}-{hex[4..6]}-{hex[6..8]}-{hex[8..10]}-{hex[10..12]}";
        }
        return raw;
    }

    internal static bool IsCaptchaVisible(string html)
    {
        var tagMatch = RandomDivTagRegex().Match(html);
        if (!tagMatch.Success) return false;
        var tag = tagMatch.Value;

        var classMatch = ClassAttrRegex().Match(tag);
        if (classMatch.Success)
        {
            var classes = classMatch.Groups[1].Value.Split(
                (char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (classes.Any(c =>
                c.Equals("hide", StringComparison.OrdinalIgnoreCase) ||
                c.Equals("hidden", StringComparison.OrdinalIgnoreCase) ||
                c.Equals("d-none", StringComparison.OrdinalIgnoreCase)))
            {
                return false;
            }
        }

        var styleMatch = StyleAttrRegex().Match(tag);
        if (styleMatch.Success && DisplayNoneRegex().IsMatch(styleMatch.Groups[1].Value))
            return false;

        return true;
    }

    internal static string ExtractCheckCode(string html)
    {
        var m = CheckCodeRegex1().Match(html);
        if (m.Success) return m.Groups[1].Value.Trim();
        m = CheckCodeRegex2().Match(html);
        return m.Success ? m.Groups[1].Value.Trim() : "";
    }

    internal static string ExtractFormAction(string html)
    {
        var m = FormActionRegex().Match(html);
        var val = m.Success ? m.Groups[1].Value.Trim() : "";
        return string.IsNullOrEmpty(val) ? "/login/verify" : val;
    }

    internal static string ExtractLoginError(string html)
    {
        var matches = LoginAlertRegex().Matches(html);
        for (var i = matches.Count - 1; i >= 0; i--)
        {
            var candidate = matches[i].Groups[2].Value.Trim();
            if (string.IsNullOrEmpty(candidate)) continue;
            if (candidate.Equals("window", StringComparison.OrdinalIgnoreCase) ||
                candidate.Equals("document", StringComparison.OrdinalIgnoreCase) ||
                candidate.Equals("jQuery", StringComparison.OrdinalIgnoreCase) ||
                candidate.Equals("undefined", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            return candidate;
        }
        return "";
    }

    internal static string? ExtractWindowUserJson(string html)
    {
        var m1 = WindowUserAnchorRegex().Match(html);
        if (m1.Success)
        {
            var obj = ExtractBalancedJsonObject(html, m1.Index + m1.Length);
            if (obj is not null) return obj;
        }

        var m2 = AccessGrantAnchorRegex().Match(html);
        if (m2.Success)
        {
            var obj = ExtractBalancedJsonObject(html, m2.Index + m2.Length);
            if (obj is not null) return obj;
        }

        return null;
    }

    private static string? ExtractBalancedJsonObject(string text, int startIdx)
    {
        while (startIdx < text.Length && char.IsWhiteSpace(text[startIdx]))
            startIdx++;
        if (startIdx >= text.Length || text[startIdx] != '{')
            return null;

        var depth = 0;
        var inString = false;
        var escaped = false;

        for (var i = startIdx; i < text.Length; i++)
        {
            var ch = text[i];
            if (inString)
            {
                if (escaped)
                {
                    escaped = false;
                }
                else if (ch == '\\')
                {
                    escaped = true;
                }
                else if (ch == '"')
                {
                    inString = false;
                }
                continue;
            }

            if (ch == '"')
            {
                inString = true;
            }
            else if (ch == '{')
            {
                depth++;
            }
            else if (ch == '}')
            {
                depth--;
                if (depth == 0)
                    return text[startIdx..(i + 1)];
            }
        }

        return null;
    }

    private static string ExtractPackageName(JsonElement root)
    {
        if (root.TryGetProperty("serviceDefault", out var sd) && sd.ValueKind == JsonValueKind.Object)
        {
            var defaultName = LooseString(sd, "defaultName").Trim();
            if (!string.IsNullOrEmpty(defaultName))
                return defaultName;
        }

        if (root.TryGetProperty("userGroup", out var ug) && ug.ValueKind == JsonValueKind.Object)
        {
            var groupName = LooseString(ug, "userGroupName").Trim();
            if (!string.IsNullOrEmpty(groupName))
            {
                groupName = GroupDnSuffixRegex().Replace(groupName, "").Trim().TrimEnd('|').Trim();
                if (!string.IsNullOrEmpty(groupName))
                    return groupName;
            }
        }

        return "";
    }

    private static bool LooksLikeDashboard(string html)
    {
        return !string.IsNullOrEmpty(html) &&
               (html.Contains("window.user", StringComparison.Ordinal) ||
                html.Contains("\"accessGrant\"", StringComparison.Ordinal));
    }

    private static bool IsRedirect(HttpStatusCode status)
    {
        return status is HttpStatusCode.MovedPermanently
            or HttpStatusCode.Found
            or HttpStatusCode.SeeOther
            or HttpStatusCode.TemporaryRedirect
            or HttpStatusCode.PermanentRedirect;
    }

    private static bool ContainsLoginVerifyForm(string body)
        => !string.IsNullOrEmpty(body) &&
           (body.Contains("/login/verify\"", StringComparison.OrdinalIgnoreCase) ||
            body.Contains("/login/verify'", StringComparison.OrdinalIgnoreCase));

    private static string ResolveUrl(string baseUrl, string relativeOrAbsolute)
    {
        if (!Uri.TryCreate(baseUrl.TrimEnd('/') + "/", UriKind.Absolute, out var baseUri))
            throw new InvalidOperationException("自助服务基础地址无效");

        var target = (relativeOrAbsolute ?? "").Trim();
        if (string.IsNullOrEmpty(target))
            return baseUri.GetLeftPart(UriPartial.Path);

        Uri? resolved;
        if (target.StartsWith("//", StringComparison.Ordinal))
        {
            if (!Uri.TryCreate($"{baseUri.Scheme}:{target}", UriKind.Absolute, out resolved))
                throw new InvalidOperationException("自助服务跳转目标跨源或协议降级，已拒绝");
        }
        else if (target.Contains("://", StringComparison.Ordinal) ||
                 target.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase) ||
                 target.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            if (!Uri.TryCreate(target, UriKind.Absolute, out resolved))
                throw new InvalidOperationException("自助服务跳转目标跨源或协议降级，已拒绝");
        }
        else if (target.StartsWith('/'))
        {
            var basePath = baseUri.AbsolutePath.TrimEnd('/');
            if (!string.IsNullOrEmpty(basePath) &&
                (target.Equals(basePath, StringComparison.OrdinalIgnoreCase) ||
                 target.StartsWith(basePath + "/", StringComparison.OrdinalIgnoreCase) ||
                 target.StartsWith(basePath + "?", StringComparison.OrdinalIgnoreCase) ||
                 target.StartsWith(basePath + "#", StringComparison.OrdinalIgnoreCase)))
            {
                var authority = new Uri(baseUri.GetLeftPart(UriPartial.Authority));
                if (!Uri.TryCreate(authority, target, out resolved))
                    throw new InvalidOperationException("自助服务跳转目标跨源或协议降级，已拒绝");
            }
            else if (!Uri.TryCreate(baseUrl.TrimEnd('/') + target, UriKind.Absolute, out resolved))
            {
                throw new InvalidOperationException("自助服务跳转目标跨源或协议降级，已拒绝");
            }
        }
        else if (!Uri.TryCreate(baseUri, target, out resolved))
        {
            throw new InvalidOperationException("自助服务跳转目标跨源或协议降级，已拒绝");
        }

        var validScheme = resolved.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
                          resolved.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
        var sameHost = string.Equals(resolved.Host, baseUri.Host, StringComparison.OrdinalIgnoreCase);
        var samePort = resolved.Port == baseUri.Port;
        var downgraded = baseUri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
                         resolved.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase);

        if (!validScheme || !sameHost || !samePort || downgraded)
            throw new InvalidOperationException("自助服务跳转目标跨源或协议降级，已拒绝");

        return resolved.ToString();
    }

    private static string LooseString(JsonElement obj, string prop)
    {
        if (!obj.TryGetProperty(prop, out var el)) return "";
        return el.ValueKind switch
        {
            JsonValueKind.String => el.GetString() ?? "",
            JsonValueKind.Number => el.GetRawText(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => ""
        };
    }

    private static int LooseInt(JsonElement obj, string prop)
    {
        var s = LooseString(obj, prop).Trim();
        return int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : 0;
    }

    private static long LooseLong(JsonElement obj, string prop)
    {
        var s = LooseString(obj, prop).Trim();
        if (long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v))
            return v;
        if (decimal.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out var d))
            return ClampDecimalToLong(d);
        return 0;
    }

    private static long ClampDecimalToLong(decimal value)
    {
        var rounded = Math.Round(value, MidpointRounding.ToEven);
        if (rounded >= long.MaxValue) return long.MaxValue;
        if (rounded <= long.MinValue) return long.MinValue;
        return (long)rounded;
    }

    private static long SafeMultiplyToLong(decimal value, decimal factor)
    {
        try
        {
            return ClampDecimalToLong(value * factor);
        }
        catch (OverflowException)
        {
            return value >= 0 ? long.MaxValue : long.MinValue;
        }
    }

    private static decimal LooseDecimal(JsonElement obj, string prop)
    {
        var s = LooseString(obj, prop).Trim();
        return decimal.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out var v) ? v : 0m;
    }

    private static bool LooseBool(JsonElement obj, string prop)
    {
        if (!obj.TryGetProperty(prop, out var el)) return false;
        return el.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Number => el.GetRawText().Trim() == "1",
            JsonValueKind.String => el.GetString()?.Trim() is string s &&
                (string.Equals(s, "true", StringComparison.OrdinalIgnoreCase) || s == "1"),
            _ => false
        };
    }
}
