using System.Net;
using System.Text;
using CampusNet.Core.Services;
using Xunit;

namespace CampusNet.Core.Tests;

public sealed class SelfServiceClientTests
{
    private sealed class MockHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => responder(request);
    }

    private const string LoginPageNoCaptchaHtml = """
        <!DOCTYPE html>
        <html>
        <body>
          <form action="/login/verify" method="post">
            <input type="hidden" name="checkcode" value="chk-987654" />
            <div id="randomDiv" class="form-group hide">
              <input name="code" />
            </div>
          </form>
        </body>
        </html>
        """;

    private const string LoginPageWithCaptchaHtml = """
        <!DOCTYPE html>
        <html>
        <body>
          <form action="/login/verify" method="post">
            <input type="hidden" name="checkcode" value="chk-captcha-001" />
            <div id="randomDiv" class="form-group">
              <input name="code" />
            </div>
          </form>
        </body>
        </html>
        """;

    private const string DashboardStoppedHtml = """
        <!DOCTYPE html>
        <html>
        <body>
          <span class="label label-danger">停机</span>
          <script>
            (function(user) {
              window.user = user || {};
            })({"accessGrant":0,"userName":"20230001","userRealName":"张三","leftMoney":12.35,"useFlag":0,"stopReason":"余额不足停机","leftFlow":10240,"useFlow":256,"serviceDefault":{"defaultName":""},"userGroup":{"userGroupName":"本科生校园网|dn=ou=users,dc=example|","ipMaxCount":2}});
          </script>
        </body>
        </html>
        """;

    private const string OnlineListJson = """
        [
          {
            "sessionId": "sess-1001",
            "loginTime": "2026-12-05 20:15:00",
            "ip": "198.51.100.15",
            "mac": "00005e005301",
            "useTime": 3661,
            "downFlow": 102400,
            "upFlow": 20480,
            "hostName": "DESKTOP-DEMO",
            "terminalType": "#Windows 11"
          }
        ]
        """;

    [Fact]
    public async Task FetchAccountInfoParsesDashboardOnlineListAndReusesSession()
    {
        var loginPostCount = 0;
        string? capturedForm = null;
        string? capturedReferer = null;
        var loggedIn = false;

        using var handler = new MockHandler(async req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (req.Method == HttpMethod.Get && path == "/login/")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(LoginPageNoCaptchaHtml, Encoding.UTF8, "text/html")
                };
            }
            if (req.Method == HttpMethod.Get && path == "/login/randomCode")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent([0x89, 0x50, 0x4E, 0x47])
                };
            }
            if (req.Method == HttpMethod.Post && path == "/login/verify")
            {
                loginPostCount++;
                capturedForm = await req.Content!.ReadAsStringAsync();
                capturedReferer = req.Headers.Referrer?.ToString();
                loggedIn = true;
                var resp = new HttpResponseMessage(HttpStatusCode.Found);
                resp.Headers.Location = new Uri("/dashboard", UriKind.Relative);
                return resp;
            }
            if (req.Method == HttpMethod.Get && path == "/dashboard")
            {
                if (!loggedIn)
                {
                    var redir = new HttpResponseMessage(HttpStatusCode.Found);
                    redir.Headers.Location = new Uri("/login/", UriKind.Relative);
                    return redir;
                }
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(DashboardStoppedHtml, Encoding.UTF8, "text/html")
                };
            }
            if (req.Method == HttpMethod.Get && path == "/dashboard/getOnlineList")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(OnlineListJson, Encoding.UTF8, "application/json")
                };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var client = new SelfServiceClient("http://203.0.113.50/", handler);
        var res = await client.FetchAccountInfoAsync("20230001@unicom", "secret-pass");

        Assert.True(res.Ok);
        Assert.False(res.NeedsCaptcha);
        Assert.NotNull(res.Info);
        Assert.Equal("http://203.0.113.50/login/", capturedReferer);
        Assert.Contains("checkcode=chk-987654", capturedForm);
        Assert.Contains("account=20230001", capturedForm);

        var info = res.Info!;
        Assert.Equal("20230001", info.UserName);
        Assert.Equal("张三", info.RealName);
        Assert.Equal(12.35m, info.LeftMoney);
        Assert.Equal("停机", info.StatusText);
        Assert.True(info.IsStopped);
        Assert.Equal("余额不足停机", info.StopReason);
        Assert.Equal("本科生校园网", info.PackageName);
        Assert.Equal(2, info.MaxDevices);
        Assert.Equal(10240L * 1024L, info.LeftFlowKB);
        Assert.Equal(256L * 1024L, info.UseFlowKB);

        Assert.Single(info.OnlineDevices);
        var dev = info.OnlineDevices[0];
        Assert.Equal("sess-1001", dev.SessionId);
        Assert.Equal("198.51.100.15", dev.Ip);
        Assert.Equal("00-00-5E-00-53-01", dev.Mac);
        Assert.Equal(3661L, dev.UseTimeSeconds);
        Assert.Equal(102400L, dev.DownFlowKB);
        Assert.Equal(20480L, dev.UpFlowKB);
        Assert.Equal("DESKTOP-DEMO", dev.HostName);
        Assert.Equal("Windows 11", dev.TerminalType);

        // 二次请求同账号应复用会话，不再 POST /login/verify
        var res2 = await client.FetchAccountInfoAsync("20230001", "secret-pass");
        Assert.True(res2.Ok);
        Assert.Equal(1, loginPostCount);
    }

    [Fact]
    public async Task FetchAccountInfoReturnsCaptchaWhenRandomDivVisibleAndSubmitsOnRetry()
    {
        var captchaImage = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };
        var getLoginCount = 0;
        string? submittedBody = null;

        using var handler = new MockHandler(async req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (req.Method == HttpMethod.Get && path == "/login/")
            {
                getLoginCount++;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(LoginPageWithCaptchaHtml, Encoding.UTF8, "text/html")
                };
            }
            if (req.Method == HttpMethod.Get && path == "/login/randomCode")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(captchaImage)
                };
            }
            if (req.Method == HttpMethod.Post && path == "/login/verify")
            {
                submittedBody = await req.Content!.ReadAsStringAsync();
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(DashboardStoppedHtml, Encoding.UTF8, "text/html")
                };
            }
            if (req.Method == HttpMethod.Get && path == "/dashboard/getOnlineList")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("[]", Encoding.UTF8, "application/json")
                };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var client = new SelfServiceClient("http://203.0.113.50", handler);

        // 首次未提供验证码 → 返回 NeedsCaptcha=true 及图片字节，不提交登录表单
        var first = await client.FetchAccountInfoAsync("20230001", "pw");
        Assert.False(first.Ok);
        Assert.True(first.NeedsCaptcha);
        Assert.Equal(captchaImage, first.CaptchaImageBytes);
        Assert.Null(submittedBody);

        // 带用户输入的验证码重试 → 复用 pending checkcode 直接 POST
        var second = await client.FetchAccountInfoAsync("20230001", "pw", captchaCode: "AB12");
        Assert.True(second.Ok);
        Assert.Equal(1, getLoginCount);
        Assert.Contains("checkcode=chk-captcha-001", submittedBody);
        Assert.Contains("code=AB12", submittedBody);
    }

    [Fact]
    public async Task KickDeviceParsesSuccessAndFailureJson()
    {
        string? lastQuery = null;
        var nextOk = true;

        using var handler = new MockHandler(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path == "/login/")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(LoginPageNoCaptchaHtml, Encoding.UTF8, "text/html") });
            if (path == "/login/randomCode")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) });
            if (path == "/login/verify")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(MakeDashboardHtml("20230001", 20m, false), Encoding.UTF8, "text/html") });
            if (path == "/dashboard/getOnlineList")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("[]", Encoding.UTF8, "application/json") });
            if (path == "/dashboard/tooffline")
            {
                lastQuery = req.RequestUri.Query;
                var json = nextOk ? """{"success":true}""" : """{"success":false,"msg":"会话不存在"}""";
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(json, Encoding.UTF8, "application/json")
                });
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });

        using var client = new SelfServiceClient("http://203.0.113.50", handler);
        Assert.True((await client.FetchAccountInfoAsync("20230001", "pw")).Ok);

        var okRes = await client.KickDeviceAsync("sess-1001");
        Assert.True(okRes.Ok);
        Assert.Equal("?sessionid=sess-1001", lastQuery);

        nextOk = false;
        var failRes = await client.KickDeviceAsync("sess-9999");
        Assert.False(failRes.Ok);
        Assert.Contains("会话不存在", failRes.Message);
    }

    [Fact]
    public async Task LoginErrorMessageIsExtractedWithoutLeakingPassword()
    {
        const string errorHtml = """
            <!DOCTYPE html>
            <html><body>
              <form action="/login/verify" method="post">
                <input type="hidden" name="checkcode" value="chk-2" />
                <div id="randomDiv" class="form-group hide"></div>
              </form>
              <script>(function(msg){ alert(msg); })('账号或密码错误');</script>
            </body></html>
            """;

        using var handler = new MockHandler(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path == "/login/")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(LoginPageNoCaptchaHtml, Encoding.UTF8, "text/html")
                });
            }
            if (path == "/login/randomCode")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent([1, 2, 3])
                });
            }
            if (path == "/login/verify")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(errorHtml, Encoding.UTF8, "text/html")
                });
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });

        using var client = new SelfServiceClient("http://203.0.113.50", handler);
        var res = await client.FetchAccountInfoAsync("20230001", "SUPER_SECRET_PASSWORD");

        Assert.False(res.Ok);
        Assert.False(res.NeedsCaptcha);
        Assert.Equal("账号或密码错误", res.ErrorMessage);
        Assert.DoesNotContain("SUPER_SECRET_PASSWORD", res.ErrorMessage);
    }

    private static string MakeDashboardHtml(string uid, decimal leftMoney, bool stopped, string stopReason = "")
    {
        var flag = stopped ? 0 : 1;
        var label = stopped ? "<span class=\"label label-danger\">停机</span>" : "<span class=\"label label-success\">正常</span>";
        return $$$"""
            <!DOCTYPE html>
            <html><body>
              {{{label}}}
              <script>
                (function(user) {
                  window.user = user || {};
                })({"accessGrant":0,"userName":"{{{uid}}}","userRealName":"用户{{{uid}}}","leftMoney":{{{leftMoney}}},"useFlag":{{{flag}}},"stopReason":"{{{stopReason}}}","leftFlow":1024,"useFlow":128,"serviceDefault":{"defaultName":"校园套餐"},"userGroup":{"userGroupName":"本科生","ipMaxCount":3}});
              </script>
            </body></html>
            """;
    }

    [Fact]
    public async Task SwitchAccountResetsSessionAndFetchesSecondAccount()
    {
        var activeSessionUid = "";
        var logoutCalled = 0;

        using var handler = new MockHandler(async req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path == "/login/logout")
            {
                logoutCalled++;
                activeSessionUid = "";
                return new HttpResponseMessage(HttpStatusCode.OK);
            }
            if (path == "/login/")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(LoginPageNoCaptchaHtml, Encoding.UTF8, "text/html")
                };
            }
            if (path == "/login/randomCode")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent([1, 2, 3])
                };
            }
            if (path == "/login/verify")
            {
                var form = await req.Content!.ReadAsStringAsync();
                activeSessionUid = form.Contains("account=20230002", StringComparison.Ordinal) ? "20230002" : "20230001";
                var resp = new HttpResponseMessage(HttpStatusCode.Found);
                resp.Headers.Location = new Uri("/dashboard", UriKind.Relative);
                return resp;
            }
            if (path == "/dashboard")
            {
                var html = activeSessionUid == "20230002"
                    ? MakeDashboardHtml("20230002", 88.50m, false)
                    : MakeDashboardHtml("20230001", 12.66m, true, "余额不足，系统停机");
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(html, Encoding.UTF8, "text/html")
                };
            }
            if (path == "/dashboard/getOnlineList")
            {
                var json = activeSessionUid == "20230002" ? OnlineListJson : "[]";
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(json, Encoding.UTF8, "application/json")
                };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var client = new SelfServiceClient("http://203.0.113.50", handler);

        var r1 = await client.FetchAccountInfoAsync("20230001", "p1");
        Assert.True(r1.Ok);
        Assert.Equal("20230001", r1.Info!.UserName);
        Assert.True(r1.Info.IsStopped);
        Assert.Empty(r1.Info.OnlineDevices);

        var r2 = await client.FetchAccountInfoAsync("20230002", "p2");
        Assert.True(r2.Ok);
        Assert.Equal(1, logoutCalled);
        Assert.Equal("20230002", r2.Info!.UserName);
        Assert.Equal(88.50m, r2.Info.LeftMoney);
        Assert.False(r2.Info.IsStopped);
        Assert.Single(r2.Info.OnlineDevices);
    }

    [Fact]
    public async Task MismatchedDashboardUserRetriesAndFailsIfStillWrong()
    {
        var verifyAttempts = 0;
        var alwaysReturnWrong = false;

        using var handler = new MockHandler(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path == "/login/logout")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
            if (path == "/login/")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(LoginPageNoCaptchaHtml, Encoding.UTF8, "text/html") });
            if (path == "/login/randomCode")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) });
            if (path == "/login/verify")
            {
                verifyAttempts++;
                var html = (verifyAttempts == 1 || alwaysReturnWrong)
                    ? MakeDashboardHtml("11111111", 12.66m, true, "停机")
                    : MakeDashboardHtml("20230002", 66.00m, false);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(html, Encoding.UTF8, "text/html") });
            }
            if (path == "/dashboard/getOnlineList")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("[]", Encoding.UTF8, "application/json") });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });

        using var client = new SelfServiceClient("http://203.0.113.50", handler);

        // 首次返回错误账号 → 自动重试后第 2 次拿到正确账号
        var recovered = await client.FetchAccountInfoAsync("20230002", "p2");
        Assert.True(recovered.Ok);
        Assert.Equal(2, verifyAttempts);
        Assert.Equal("20230002", recovered.Info!.UserName);

        // 持续返回错误账号 → 拒绝串显并返回明确错误
        alwaysReturnWrong = true;
        var failed = await client.FetchAccountInfoAsync("22222222", "p3");
        Assert.False(failed.Ok);
        Assert.Null(failed.Info);
        Assert.Contains("不一致", failed.ErrorMessage);
    }

    [Fact]
    public async Task OnlineListSessionExpiredTriggersRelogin()
    {
        var onlineListCalls = 0;

        using var handler = new MockHandler(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path == "/login/")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(LoginPageNoCaptchaHtml, Encoding.UTF8, "text/html") });
            if (path == "/login/randomCode")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) });
            if (path == "/login/verify")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(MakeDashboardHtml("20230002", 50m, false), Encoding.UTF8, "text/html") });
            if (path == "/dashboard/getOnlineList")
            {
                onlineListCalls++;
                if (onlineListCalls == 1)
                {
                    var redir = new HttpResponseMessage(HttpStatusCode.Found);
                    redir.Headers.Location = new Uri("/login/", UriKind.Relative);
                    return Task.FromResult(redir);
                }
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(OnlineListJson, Encoding.UTF8, "application/json") });
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });

        using var client = new SelfServiceClient("http://203.0.113.50", handler);
        var res = await client.FetchAccountInfoAsync("20230002", "pw");

        Assert.True(res.Ok);
        Assert.Equal(2, onlineListCalls);
        Assert.Single(res.Info!.OnlineDevices);
    }

    [Fact]
    public async Task KickDeviceRejectsWhenExpectedUidDoesNotMatchLoggedInSession()
    {
        using var handler = new MockHandler(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path == "/login/")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(LoginPageNoCaptchaHtml, Encoding.UTF8, "text/html") });
            if (path == "/login/randomCode")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) });
            if (path == "/login/verify")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(MakeDashboardHtml("20230001", 12m, true), Encoding.UTF8, "text/html") });
            if (path == "/dashboard/getOnlineList")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("[]", Encoding.UTF8, "application/json") });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });

        using var client = new SelfServiceClient("http://203.0.113.50", handler);
        var fetch = await client.FetchAccountInfoAsync("20230001", "pw");
        Assert.True(fetch.Ok);

        var kick = await client.KickDeviceAsync("sess-1001", expectedUid: "20230002");
        Assert.False(kick.Ok);
        Assert.Contains("切换", kick.Message);
    }

    [Fact]
    public async Task RefreshCaptchaReturnsNewImageAndUpdatesPendingCheckCode()
    {
        var reqIdx = 0;
        string? submittedBody = null;

        using var handler = new MockHandler(async req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path == "/login/")
            {
                reqIdx++;
                var html = LoginPageWithCaptchaHtml.Replace("chk-captcha-001", $"chk-captcha-{reqIdx:000}", StringComparison.Ordinal);
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(html, Encoding.UTF8, "text/html") };
            }
            if (path == "/login/randomCode")
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([(byte)reqIdx, 2, 3]) };
            }
            if (path == "/login/verify")
            {
                submittedBody = await req.Content!.ReadAsStringAsync();
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(MakeDashboardHtml("20230001", 20m, false), Encoding.UTF8, "text/html") };
            }
            if (path == "/dashboard/getOnlineList")
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("[]", Encoding.UTF8, "application/json") };
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var client = new SelfServiceClient("http://203.0.113.50", handler);
        var first = await client.FetchAccountInfoAsync("20230001", "pw");
        Assert.True(first.NeedsCaptcha);
        Assert.Equal([1, 2, 3], first.CaptchaImageBytes);

        var refreshed = await client.RefreshCaptchaAsync("20230001");
        Assert.True(refreshed.NeedsCaptcha);
        Assert.Equal([2, 2, 3], refreshed.CaptchaImageBytes);

        var final = await client.FetchAccountInfoAsync("20230001", "pw", captchaCode: "XY99");
        Assert.True(final.Ok);
        Assert.Contains("checkcode=chk-captcha-002", submittedBody);
        Assert.Contains("code=XY99", submittedBody);
    }

    [Fact]
    public async Task RejectsCrossOriginFormActionAndHttpsDowngrade()
    {
        var attackerHit = false;
        using var handler = new MockHandler(req =>
        {
            if (req.RequestUri!.Host == "attacker.example" ||
                (req.RequestUri.Host == "self.example.edu" && req.RequestUri.Scheme == "http"))
            {
                attackerHit = true;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
            }
            var path = req.RequestUri.AbsolutePath;
            if (path == "/login/")
            {
                var action = req.RequestUri.Scheme == "https"
                    ? "http://self.example.edu:8443/login/verify"
                    : "https://attacker.example/steal";
                var html = $"<form action=\"{action}\" method=\"post\"><input name=\"checkcode\" value=\"c1\"/><div id=\"randomDiv\" class=\"hide\"></div></form>";
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(html, Encoding.UTF8, "text/html") });
            }
            if (path == "/login/randomCode")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2]) });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });

        using var c1 = new SelfServiceClient("http://203.0.113.50", handler);
        var r1 = await c1.FetchAccountInfoAsync("20230001", "SECRET");
        Assert.False(r1.Ok);
        Assert.Contains("跨源", r1.ErrorMessage);

        using var c2 = new SelfServiceClient("https://self.example.edu:8443", handler);
        var r2 = await c2.FetchAccountInfoAsync("20230001", "SECRET");
        Assert.False(r2.Ok);
        Assert.Contains("跨源", r2.ErrorMessage);
        Assert.False(attackerHit);
    }

    [Fact]
    public async Task HandlesSelfSubPathWithoutDuplication()
    {
        var requestedPaths = new List<string>();
        using var handler = new MockHandler(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            requestedPaths.Add(path);
            if (path == "/Self/login/")
            {
                var html = """<form action="/Self/login/verify" method="post"><input name="checkcode" value="c1"/><div id="randomDiv" class="hide"></div></form>""";
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(html, Encoding.UTF8, "text/html") });
            }
            if (path == "/Self/login/randomCode")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1]) });
            if (path == "/Self/login/verify")
            {
                var r = new HttpResponseMessage(HttpStatusCode.Found);
                r.Headers.Location = new Uri("/Self/dashboard", UriKind.Relative);
                return Task.FromResult(r);
            }
            if (path == "/Self/dashboard")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(MakeDashboardHtml("20230001", 30m, false), Encoding.UTF8, "text/html") });
            if (path == "/Self/dashboard/getOnlineList")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("[]", Encoding.UTF8, "application/json") });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });

        using var client = new SelfServiceClient("http://203.0.113.50:8080/Self", handler);
        var res = await client.FetchAccountInfoAsync("20230001", "pw");
        Assert.True(res.Ok);
        Assert.DoesNotContain(requestedPaths, p => p.Contains("/Self/Self", StringComparison.OrdinalIgnoreCase));
        Assert.Contains("/Self/login/verify", requestedPaths);
        Assert.Contains("/Self/dashboard", requestedPaths);
    }

    [Fact]
    public async Task KickDeviceBlocksWhenNotLoggedInOrAfterBaseUrlChange()
    {
        var kickCalled = false;
        using var handler = new MockHandler(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path == "/login/")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(LoginPageNoCaptchaHtml, Encoding.UTF8, "text/html") });
            if (path == "/login/randomCode")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1]) });
            if (path == "/login/verify")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(MakeDashboardHtml("20230001", 10m, false), Encoding.UTF8, "text/html") });
            if (path == "/dashboard/getOnlineList")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("[]", Encoding.UTF8, "application/json") });
            if (path == "/dashboard/tooffline")
            {
                kickCalled = true;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"success":true}""") });
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });

        using var client = new SelfServiceClient("http://203.0.113.50", handler);
        var beforeLogin = await client.KickDeviceAsync("sess-1", expectedUid: "20230001");
        Assert.False(beforeLogin.Ok);
        Assert.False(kickCalled);

        Assert.True((await client.FetchAccountInfoAsync("20230001", "pw")).Ok);
        client.UpdateBaseUrl("http://203.0.113.51");
        var afterSwitchUrl = await client.KickDeviceAsync("sess-1", expectedUid: "20230001");
        Assert.False(afterSwitchUrl.Ok);
        Assert.False(kickCalled);
    }

    [Fact]
    public async Task FetchDoesNotSubmitStaleCaptchaWhenSwitchingAccount()
    {
        var postCount = 0;
        var imgCounter = 0;
        using var handler = new MockHandler(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path == "/login/")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(LoginPageWithCaptchaHtml, Encoding.UTF8, "text/html") });
            if (path == "/login/randomCode")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([(byte)++imgCounter]) });
            if (path == "/login/verify")
            {
                postCount++;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(MakeDashboardHtml("20230002", 10m, false), Encoding.UTF8, "text/html") });
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });

        using var client = new SelfServiceClient("http://203.0.113.50", handler);
        var r1 = await client.FetchAccountInfoAsync("20230001", "p1");
        Assert.True(r1.NeedsCaptcha);
        Assert.Equal([1], r1.CaptchaImageBytes);

        // 切换为 20230002 并误带旧验证码 → 应返回新验证码而非提交旧码
        var r2 = await client.FetchAccountInfoAsync("20230002", "p2", captchaCode: "OLD1");
        Assert.False(r2.Ok);
        Assert.True(r2.NeedsCaptcha);
        Assert.Equal([2], r2.CaptchaImageBytes);
        Assert.Equal(0, postCount);
    }
}
