using System.Net;
using System.Text;
using CampusNet.Core.Services;
using Xunit;

namespace CampusNet.Core.Tests;

public sealed class PortalDiscoveryTests
{
    private sealed class MockHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(responder(request));
    }

    [Fact]
    public async Task DiscoversPortalFromCaptive302AndSelfServiceFromExternPcJs()
    {
        using var handler = new MockHandler(req =>
        {
            var url = req.RequestUri!.ToString();
            var host = req.RequestUri.Host;
            var port = req.RequestUri.Port;
            var path = req.RequestUri.AbsolutePath;

            if (host == "connect.rom.miui.com")
            {
                var r = new HttpResponseMessage(HttpStatusCode.Found);
                r.Headers.Location = new Uri("http://198.51.100.10/eportal/index.jsp?wlanuserip=198.51.100.55");
                return r;
            }
            if (host == "198.51.100.10" && port == 80 && path == "/")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""<html><head><script src="a41.js?v=1"></script></head></html>""", Encoding.UTF8, "text/html")
                };
            }
            if (host == "198.51.100.10" && port == 80 && path == "/a41.js")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""var epHTTPPort=801; var jsVersion='4.2.1';""", Encoding.UTF8, "application/javascript")
                };
            }
            if (host == "198.51.100.10" && port == 801 && path == "/eportal/portal/page/loadConfig")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""jsonpReturn({"code":1,"data":{"program_index":"ProgA","page_index":"Page1","login_method":"1","en_md5":"0","account_prefix":"0"}})""", Encoding.UTF8, "application/javascript")
                };
            }
            if (host == "198.51.100.10" && port == 801 && path == "/eportal/extern/ProgA/Page1/pc.js")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""var s='<a href="http://198.51.100.20:8080/Self/login/">自助服务</a>';""", Encoding.UTF8, "application/javascript")
                };
            }
            if (host == "198.51.100.20" && port == 8080 && path == "/Self/login/")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""<form action="/login/verify"><input type="hidden" name="checkcode" value="123" /><div id="randomDiv"></div></form>""", Encoding.UTF8, "text/html")
                };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(handler);
        using var svc = new PortalDiscoveryService(http);
        var res = await svc.DiscoverAsync(new PortalDiscoveryOptions(
            CaptiveProbeUrls: ["http://connect.rom.miui.com/generate_204"]));

        Assert.True(res.PortalFound);
        Assert.Equal("198.51.100.10", res.PortalHost);
        Assert.Equal(801, res.PortalPort);
        Assert.Equal("4.2.1", res.JsVersion);
        Assert.Empty(res.ProtocolWarnings);
        Assert.True(res.SelfServiceFound);
        Assert.Equal("http://198.51.100.20:8080/Self", res.SelfServiceUrl);
        Assert.DoesNotContain(res.Notes, n => n.Contains("wlanuserip=198.51.100.55", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DiscoversPortalFromHtmlMetaRefreshHijack()
    {
        using var handler = new MockHandler(req =>
        {
            var host = req.RequestUri!.Host;
            var port = req.RequestUri.Port;
            var path = req.RequestUri.AbsolutePath;

            if (host == "1.1.1.1")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""<html><head><meta http-equiv="refresh" content="0;url=http://203.0.113.2/index.htm"></head></html>""", Encoding.UTF8, "text/html")
                };
            }
            if (host == "203.0.113.2" && port == 801 && path == "/eportal/portal/page/loadConfig")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"login_method":1,"en_md5":0,"account_prefix":0}""", Encoding.UTF8, "application/json")
                };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(handler);
        using var svc = new PortalDiscoveryService(http);
        var res = await svc.DiscoverAsync(new PortalDiscoveryOptions(
            CaptiveProbeUrls: ["http://1.1.1.1/"]));

        Assert.True(res.PortalFound);
        Assert.Equal("203.0.113.2", res.PortalHost);
        Assert.Equal(801, res.PortalPort);
    }

    [Fact]
    public async Task DetectsProtocolWarningsWhenMd5OrPrefixRequired()
    {
        using var handler = new MockHandler(req =>
        {
            if (req.RequestUri!.AbsolutePath == "/eportal/portal/page/loadConfig")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""jsonpReturn({"data":{"login_method":0,"en_md5":1,"account_prefix":1}})""", Encoding.UTF8, "application/json")
                };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(handler);
        var svc = new PortalDiscoveryService(http);
        var res = await svc.DiscoverAsync(new PortalDiscoveryOptions(
            PortalHint: "http://198.51.100.40:801/eportal",
            CaptiveProbeUrls: []));

        Assert.True(res.PortalFound);
        Assert.Equal("198.51.100.40", res.PortalHost);
        Assert.Equal(3, res.ProtocolWarnings.Count);
        Assert.Contains(res.ProtocolWarnings, w => w.Contains("en_md5=1"));
        Assert.Contains(res.ProtocolWarnings, w => w.Contains("account_prefix=1"));
    }

    [Fact]
    public async Task ReportsAlreadyOnlineAndVerifiesExistingSelfService()
    {
        using var handler = new MockHandler(req =>
        {
            var host = req.RequestUri!.Host;
            var port = req.RequestUri.Port;
            var path = req.RequestUri.AbsolutePath;

            if (host == "connect.rom.miui.com")
                return new HttpResponseMessage(HttpStatusCode.NoContent);

            if (host == "198.51.100.50" && port == 801 && path == "/eportal/portal/page/loadConfig")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""jsonpReturn({"data":{"login_method":1,"en_md5":0,"account_prefix":0}})""", Encoding.UTF8, "application/json")
                };
            }

            // 同主机 :8080 返回非自助服务首页，不应被误判
            if (host == "198.51.100.50" && port == 8080)
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("<html><body>Welcome to Apache</body></html>", Encoding.UTF8, "text/html")
                };
            }

            if (host == "203.0.113.50" && path == "/login/")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""<form action="/login/verify"><input type="hidden" name="checkcode" value="abc"/></form>""", Encoding.UTF8, "text/html")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(handler);
        var svc = new PortalDiscoveryService(http);
        var res = await svc.DiscoverAsync(new PortalDiscoveryOptions(
            ExistingPortalHost: "198.51.100.50",
            ExistingPortalPort: 801,
            ExistingSelfServiceUrl: "http://203.0.113.50/dashboard",
            CaptiveProbeUrls: ["http://connect.rom.miui.com/generate_204"]));

        Assert.True(res.AlreadyOnline);
        Assert.True(res.PortalFound);
        Assert.Equal("198.51.100.50", res.PortalHost);
        Assert.True(res.SelfServiceFound);
        Assert.Equal("http://203.0.113.50", res.SelfServiceUrl);
    }

    [Fact]
    public async Task IgnoresSameHostHttpsUpgradeWhenOnline()
    {
        var cloudflareLoadConfigQueried = false;
        using var handler = new MockHandler(req =>
        {
            var host = req.RequestUri!.Host;
            var path = req.RequestUri.AbsolutePath;

            if (host == "1.1.1.1" && path == "/")
            {
                var r = new HttpResponseMessage(HttpStatusCode.MovedPermanently);
                r.Headers.Location = new Uri("https://1.1.1.1/");
                return r;
            }
            if (host == "1.1.1.1" && path == "/eportal/portal/page/loadConfig")
            {
                cloudflareLoadConfigQueried = true;
            }
            if (host == "connect.rom.miui.com")
            {
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(handler);
        using var svc = new PortalDiscoveryService(http);
        var res = await svc.DiscoverAsync(new PortalDiscoveryOptions(
            CaptiveProbeUrls: ["http://1.1.1.1/", "http://connect.rom.miui.com/generate_204"]));

        Assert.True(res.AlreadyOnline);
        Assert.False(res.PortalFound);
        Assert.False(cloudflareLoadConfigQueried);
    }

    [Theory]
    [InlineData("127.0.0.1", true)]
    [InlineData("127.0.0.2", true)]
    [InlineData("::1", true)]
    [InlineData("[::1]", true)]
    [InlineData("::ffff:127.0.0.1", true)]
    [InlineData("169.254.169.254", true)]
    [InlineData("fe80::1", true)]
    [InlineData("0.0.0.0", true)]
    [InlineData("::", true)]
    [InlineData("localhost", true)]
    [InlineData("sub.localhost", true)]
    [InlineData("localhost.", true)]
    [InlineData("w3.org", true)]
    [InlineData("www.w3.org", true)]
    [InlineData("198.51.100.10", false)]
    [InlineData("203.0.113.50", false)]
    [InlineData("portal.example.edu", false)]
    public void IsIgnoredHostFiltersLoopbackLinkLocalAndUnspecified(string host, bool expected)
    {
        Assert.Equal(expected, PortalDiscoveryService.IsIgnoredHost(host));
    }

    [Fact]
    public async Task BlocksCrossHostA41JsAndValidatesConnectTestBody()
    {
        var evilFetched = false;
        using var handler = new MockHandler(req =>
        {
            var host = req.RequestUri!.Host;
            var path = req.RequestUri.AbsolutePath;
            if (host == "evil.example")
            {
                evilFetched = true;
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("var epHTTPPort=9999;") };
            }
            if (host == "www.msftconnecttest.com")
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("Not Connect Test") };
            }
            if (host == "198.51.100.30" && path == "/")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""<script src="http://evil.example/a41.js"></script>""", Encoding.UTF8, "text/html")
                };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(handler);
        using var svc = new PortalDiscoveryService(http);
        var res = await svc.DiscoverAsync(new PortalDiscoveryOptions(
            PortalHint: "198.51.100.30",
            CaptiveProbeUrls: ["http://www.msftconnecttest.com/connecttest.txt"]));

        Assert.False(evilFetched);
        Assert.False(res.AlreadyOnline);
    }
}
