using System.Net;
using System.Text;
using CampusNet.Core.Models;

namespace CampusNet.Core.Services;

public sealed class ProbeService : IDisposable
{
    private static readonly string[] HijackMarkers = ["dr.com", "eportal", "acsetting", "注销页", "信息页"];

    static ProbeService()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    private readonly IReadOnlyList<string> _urls;
    private readonly string _portalHost;
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;

    public ProbeService(IReadOnlyList<string> urls, string portalHost, HttpClient? http = null)
    {
        _urls = urls;
        _portalHost = portalHost ?? "";
        _http = http ?? CreateDefaultClient();
        _ownsHttp = http is null;
    }

    public void Dispose()
    {
        if (_ownsHttp)
            _http.Dispose();
    }

    public static HttpClient CreateDefaultClient()
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            ConnectTimeout = TimeSpan.FromSeconds(5)
        };
        return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(6) };
    }

    public async Task<(bool Online, string Reason)> ProbeAsync(CancellationToken ct)
    {
        var last = new ProbeResult("", false, "未配置探测地址");
        foreach (var url in _urls)
        {
            ct.ThrowIfCancellationRequested();
            var r = await ProbeOneAsync(url, ct).ConfigureAwait(false);
            if (r.Online) return (true, r.Reason);
            last = r;
        }
        return (false, last.Reason);
    }

    public async Task<List<ProbeResult>> ProbeDetailAsync(CancellationToken ct)
    {
        var list = new List<ProbeResult>(_urls.Count);
        foreach (var url in _urls)
        {
            ct.ThrowIfCancellationRequested();
            list.Add(await ProbeOneAsync(url, ct).ConfigureAwait(false));
        }
        return list;
    }

    public async Task<ProbeResult> ProbeOneAsync(string url, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var timeout = _http.Timeout != Timeout.InfiniteTimeSpan && _http.Timeout > TimeSpan.Zero
            ? _http.Timeout
            : TimeSpan.FromSeconds(6);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linkedCts.CancelAfter(timeout);
        var reqCt = linkedCts.Token;

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, reqCt).ConfigureAwait(false);
            if (resp.StatusCode == HttpStatusCode.NoContent)
                return new ProbeResult(url, true, "HTTP 204（标准在线应答）");

            if (resp.Headers.Location is not null)
            {
                var statusCode = (int)resp.StatusCode;
                if (Uri.TryCreate(url, UriKind.Absolute, out var origUri))
                {
                    var locUri = resp.Headers.Location.IsAbsoluteUri
                        ? resp.Headers.Location
                        : Uri.TryCreate(origUri, resp.Headers.Location, out var rel) ? rel : null;
                    if (locUri is not null)
                    {
                        var isPortalHost = !string.IsNullOrEmpty(_portalHost) &&
                            locUri.Host.Equals(_portalHost, StringComparison.OrdinalIgnoreCase);
                        if (!isPortalHost &&
                            statusCode is 301 or 302 or 307 or 308 &&
                            string.Equals(origUri.Host, locUri.Host, StringComparison.OrdinalIgnoreCase) &&
                            origUri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
                            locUri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
                        {
                            return new ProbeResult(url, true, $"HTTP {statusCode} 同主机 HTTPS 升级（在线）");
                        }

                        var safeLoc = locUri.GetLeftPart(UriPartial.Path);
                        if (!string.IsNullOrEmpty(_portalHost) && safeLoc.Contains(_portalHost, StringComparison.OrdinalIgnoreCase))
                            return new ProbeResult(url, false, "被 302 重定向到认证门户");
                        return new ProbeResult(url, false, $"HTTP {statusCode} 重定向到 {safeLoc}");
                    }
                }

                var rawLoc = resp.Headers.Location.OriginalString.Split('?', '#')[0];
                if (!string.IsNullOrEmpty(_portalHost) && rawLoc.Contains(_portalHost, StringComparison.OrdinalIgnoreCase))
                    return new ProbeResult(url, false, "被 302 重定向到认证门户");
                return new ProbeResult(url, false, $"HTTP {statusCode} 重定向到 {rawLoc}");
            }

            if (resp.StatusCode == HttpStatusCode.OK)
            {
                await using var stream = await resp.Content.ReadAsStreamAsync(reqCt).ConfigureAwait(false);
                var buf = new byte[4096];
                var totalRead = 0;
                while (totalRead < buf.Length)
                {
                    var n = await stream.ReadAsync(buf.AsMemory(totalRead, buf.Length - totalRead), reqCt).ConfigureAwait(false);
                    if (n <= 0) break;
                    totalRead += n;
                }

                var text = Encoding.UTF8.GetString(buf, 0, totalRead).ToLowerInvariant();
                if (ContainsHijackMarker(text))
                    return new ProbeResult(url, false, "HTTP 200 但内容实为门户页（HTTP 劫持）");

                if (text.Contains('\uFFFD'))
                {
                    var gbkText = Encoding.GetEncoding("GBK").GetString(buf, 0, totalRead).ToLowerInvariant();
                    if (ContainsHijackMarker(gbkText))
                        return new ProbeResult(url, false, "HTTP 200 但内容实为门户页（HTTP 劫持）");
                }

                return new ProbeResult(url, true, "HTTP 200（正常响应）");
            }

            return new ProbeResult(url, false, $"HTTP {(int)resp.StatusCode}");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return new ProbeResult(url, false, "请求超时");
        }
        catch (UriFormatException ex)
        {
            return new ProbeResult(url, false, "构造请求失败: " + ex.Message);
        }
        catch (ArgumentException ex)
        {
            return new ProbeResult(url, false, "构造请求失败: " + ex.Message);
        }
        catch (Exception ex)
        {
            return new ProbeResult(url, false, "请求异常: " + ex.Message);
        }
    }

    private static bool ContainsHijackMarker(string lowerText)
    {
        foreach (var marker in HijackMarkers)
        {
            if (lowerText.Contains(marker, StringComparison.Ordinal))
                return true;
        }
        return false;
    }
}
