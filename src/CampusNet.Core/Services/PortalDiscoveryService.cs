using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CampusNet.Core.Models;

namespace CampusNet.Core.Services;

public sealed record PortalDiscoveryOptions(
    string? PortalHint = null,
    string? ExistingPortalHost = null,
    int ExistingPortalPort = 801,
    string? SelfServiceHint = null,
    string? ExistingSelfServiceUrl = null,
    IReadOnlyList<string>? CaptiveProbeUrls = null);

public sealed record PortalDiscoveryResult(
    bool PortalFound,
    string PortalHost,
    int PortalPort,
    string JsVersion,
    PortalConfigInfo? PortalConfig,
    IReadOnlyList<string> ProtocolWarnings,
    bool SelfServiceFound,
    string SelfServiceUrl,
    string SelfServiceSource,
    bool AlreadyOnline,
    IReadOnlyList<string> Notes);

public sealed partial class PortalDiscoveryService : IDisposable
{
    private const int MaxScrapedSelfServiceCandidates = 15;
    private const int MaxResponseBytes = 2 * 1024 * 1024;
    private const int MaxCaptiveProbeBytes = 256 * 1024;

    static PortalDiscoveryService()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    private static readonly string[] DefaultCaptiveProbes =
    [
        "http://connect.rom.miui.com/generate_204",
        "http://www.msftconnecttest.com/connecttest.txt",
        "http://1.1.1.1/",
        "http://www.baidu.com"
    ];

    private static readonly string[] ExternJsFiles = ["pc.js", "pc_1.js", "pc_3.js"];

    private readonly HttpClient _http;
    private readonly bool _ownsHttp;

    [GeneratedRegex(@"^\s*[A-Za-z_$][\w$]*\s*\((\{.*\})\)\s*;?\s*$", RegexOptions.Singleline)]
    private static partial Regex JsonpRegex();

    [GeneratedRegex(@"<meta[^>]+http-equiv\s*=\s*[""']?refresh[""']?[^>]+content\s*=\s*[""'][^""']*url\s*=\s*([^""'\s>]+)", RegexOptions.IgnoreCase)]
    private static partial Regex MetaRefreshRegex();

    [GeneratedRegex(@"(?:location(?:\.href)?|window\.location|top\.location)\s*=\s*[""']([^""']+)[""']", RegexOptions.IgnoreCase)]
    private static partial Regex JsLocationRegex();

    [GeneratedRegex(@"epHTTPPort\s*=\s*(\d+)", RegexOptions.IgnoreCase)]
    private static partial Regex EpHttpPortRegex();

    [GeneratedRegex(@"jsVersion\s*[:=][^;\r\n]{0,80}?['""](\d+\.\d+(?:\.\d+)*)['""]", RegexOptions.IgnoreCase)]
    private static partial Regex JsVersionRegex();

    [GeneratedRegex(@"src\s*=\s*[""']([^""']*a4[01]\.js[^""']*)[""']", RegexOptions.IgnoreCase)]
    private static partial Regex A41ScriptRegex();

    [GeneratedRegex(@"https?://[A-Za-z0-9.\-:]+(?:/[^\s""'<>\\)]*)?", RegexOptions.IgnoreCase)]
    private static partial Regex HttpUrlRegex();

    public PortalDiscoveryService(HttpClient? http = null)
    {
        if (http is not null)
        {
            _http = http;
            _ownsHttp = false;
        }
        else
        {
            var handler = new SocketsHttpHandler
            {
                UseProxy = false,
                AllowAutoRedirect = false,
                ConnectTimeout = TimeSpan.FromSeconds(2.5)
            };
            _http = new HttpClient(handler)
            {
                Timeout = TimeSpan.FromSeconds(4),
                MaxResponseContentBufferSize = MaxResponseBytes
            };
            _ownsHttp = true;
        }
    }

    public void Dispose()
    {
        if (_ownsHttp)
            _http.Dispose();
    }

    public async Task<PortalDiscoveryResult> DiscoverAsync(
        PortalDiscoveryOptions? options = null,
        CancellationToken ct = default)
    {
        options ??= new PortalDiscoveryOptions();
        var notes = new List<string>();
        var candidateHosts = new List<(string Host, int? HintPort, string Source)>();
        var seenHosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddHost(string? raw, string source)
        {
            var (h, p) = ParseHostAndPort(raw);
            if (string.IsNullOrWhiteSpace(h) || IsIgnoredHost(h)) return;
            if (seenHosts.Add(h))
                candidateHosts.Add((h, p, source));
        }

        // 1. 手动提示优先
        AddHost(options.PortalHint, "手动输入");

        // 2. 强制门户劫持探测（未登录时自动命中任意 Dr.COM 校园网）
        var probes = options.CaptiveProbeUrls is { Count: > 0 } ? options.CaptiveProbeUrls : DefaultCaptiveProbes;
        var anyOnline = false;
        var captiveHit = false;
        foreach (var probeUrl in probes)
        {
            ct.ThrowIfCancellationRequested();
            var (isOnline, redirectUrl) = await ProbeCaptiveUrlAsync(probeUrl, ct).ConfigureAwait(false);
            if (isOnline) anyOnline = true;
            if (!string.IsNullOrEmpty(redirectUrl))
            {
                captiveHit = true;
                var (rh, _) = ParseHostAndPort(redirectUrl);
                if (!string.IsNullOrEmpty(rh) && !IsIgnoredHost(rh))
                {
                    var safeRedirect = Uri.TryCreate(redirectUrl, UriKind.Absolute, out var ru)
                        ? ru.GetLeftPart(UriPartial.Path)
                        : redirectUrl.Split('?', '#')[0];
                    notes.Add($"强制门户探测命中：{safeRedirect}");
                    AddHost(redirectUrl, "强制门户跳转");
                    break;
                }
            }
            if (isOnline && (probeUrl.Contains("generate_204", StringComparison.OrdinalIgnoreCase) ||
                             probeUrl.Contains("connecttest", StringComparison.OrdinalIgnoreCase)))
            {
                break;
            }
        }

        var alreadyOnline = !captiveHit && anyOnline;
        if (alreadyOnline)
            notes.Add("当前网络已可直接访问外网，无法通过强制门户跳转抓取登录页（将改用已有配置或网关探测）。");

        // 3. 已有配置与本机默认网关兜底
        AddHost(options.ExistingPortalHost, "当前配置");
        foreach (var gw in GetDefaultGateways())
            AddHost(gw, "本机默认网关");

        // 4. 逐一验证 Dr.COM ePortal loadConfig
        var portalFound = false;
        var foundHost = "";
        var foundPort = options.ExistingPortalPort > 0 ? options.ExistingPortalPort : 801;
        var foundJsVersion = "4.1.3";
        PortalConfigInfo? foundConfig = null;
        var protocolWarnings = new List<string>();
        var extraSelfServiceCandidates = new List<(string Url, string Source)>();

        foreach (var (host, hintPort, source) in candidateHosts)
        {
            ct.ThrowIfCancellationRequested();
            var probe = await ProbeDrComPortalAsync(host, hintPort, options.ExistingPortalPort, ct).ConfigureAwait(false);
            if (probe is null) continue;

            portalFound = true;
            foundHost = host;
            foundPort = probe.Port;
            foundJsVersion = probe.JsVersion;
            foundConfig = probe.Config;
            protocolWarnings = probe.Warnings;
            extraSelfServiceCandidates.AddRange(probe.ExtractedUrls.Select(u => (u, $"登录页脚本提取（{source}）")));
            notes.Add($"已确认 Dr.COM 登录门户：{foundHost}:{foundPort}（来源：{source}，jsVersion={foundJsVersion}）");
            break;
        }

        if (!portalFound)
            notes.Add("未探测到 Dr.COM ePortal 登录门户；若当前已在线，请先在网页注销后再点探测，或填写已知门户 IP 后重试。");

        // 5. 收集并指纹验证自助服务门户（外置链接 / :8080/Self / DNS 后缀等）
        var selfCandidates = new List<(string Url, string Source)>();
        var seenUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        bool AddSelfCandidate(string? url, string source)
        {
            var normalized = NormalizeCandidateBaseUrl(url);
            if (string.IsNullOrEmpty(normalized) || IsIgnoredUrl(normalized)) return false;
            if (!seenUrls.Add(normalized)) return false;
            selfCandidates.Add((normalized, source));
            return true;
        }

        AddSelfCandidate(options.SelfServiceHint, "手动输入");
        AddSelfCandidate(options.ExistingSelfServiceUrl, "当前配置");

        if (portalFound)
        {
            var hostForUri = foundHost.Contains(':') && !foundHost.StartsWith('[') ? $"[{foundHost}]" : foundHost;
            AddSelfCandidate($"http://{hostForUri}:8080", "门户同主机 :8080");
            AddSelfCandidate($"http://{hostForUri}:8080/Self", "门户同主机 :8080/Self");
            AddSelfCandidate($"http://{hostForUri}:8800", "门户同主机 :8800");
            AddSelfCandidate($"http://{hostForUri}:8081", "门户同主机 :8081");
        }

        var addedScraped = 0;
        foreach (var (u, src) in extraSelfServiceCandidates)
        {
            if (addedScraped >= MaxScrapedSelfServiceCandidates) break;
            if (AddSelfCandidate(u, src)) addedScraped++;
        }

        foreach (var suffix in GetLocalDnsSuffixes())
        {
            AddSelfCandidate($"http://self.{suffix}", $"本机 DNS 后缀 ({suffix})");
            AddSelfCandidate($"http://zizhu.{suffix}", $"本机 DNS 后缀 ({suffix})");
            AddSelfCandidate($"http://service.{suffix}", $"本机 DNS 后缀 ({suffix})");
        }

        var selfFound = false;
        var selfUrl = "";
        var selfSource = "";

        foreach (var (candUrl, src) in selfCandidates)
        {
            ct.ThrowIfCancellationRequested();
            var verified = await TryVerifySelfServiceAsync(candUrl, ct).ConfigureAwait(false);
            if (verified is not null)
            {
                selfFound = true;
                selfUrl = verified;
                selfSource = src;
                notes.Add($"已确认自助服务后台：{selfUrl}（来源：{selfSource}）");
                break;
            }
        }

        if (!selfFound)
            notes.Add("未从登录门户或常见端口探测到自助服务后台（部分学校门户未公开该入口，可粘贴学校自助服务网址后重试或手动填写）。");

        return new PortalDiscoveryResult(
            PortalFound: portalFound,
            PortalHost: foundHost,
            PortalPort: foundPort,
            JsVersion: foundJsVersion,
            PortalConfig: foundConfig,
            ProtocolWarnings: protocolWarnings,
            SelfServiceFound: selfFound,
            SelfServiceUrl: selfUrl,
            SelfServiceSource: selfSource,
            AlreadyOnline: alreadyOnline,
            Notes: notes);
    }

    private CancellationTokenSource CreateRequestTimeoutCts(CancellationToken ct)
    {
        var timeout = _http.Timeout != Timeout.InfiniteTimeSpan && _http.Timeout > TimeSpan.Zero
            ? _http.Timeout
            : TimeSpan.FromSeconds(4);
        var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linked.CancelAfter(timeout);
        return linked;
    }

    private async Task<(bool IsOnline, string? RedirectUrl)> ProbeCaptiveUrlAsync(string probeUrl, CancellationToken ct)
    {
        using var linkedCts = CreateRequestTimeoutCts(ct);
        var reqCt = linkedCts.Token;
        try
        {
            using var resp = await _http.GetAsync(probeUrl, HttpCompletionOption.ResponseHeadersRead, reqCt).ConfigureAwait(false);
            if (resp.StatusCode == HttpStatusCode.NoContent)
                return (true, null);

            if (resp.Headers.Location is not null && Uri.TryCreate(probeUrl, UriKind.Absolute, out var origUri))
            {
                var locUri = resp.Headers.Location.IsAbsoluteUri
                    ? resp.Headers.Location
                    : Uri.TryCreate(origUri, resp.Headers.Location, out var rel) ? rel : null;
                if (locUri is null)
                    return (false, null);
                // 忽略同主机 HTTP→HTTPS 升级跳转（如 1.1.1.1 -> https://1.1.1.1/），避免误判为门户劫持
                if (string.Equals(origUri.Host, locUri.Host, StringComparison.OrdinalIgnoreCase) &&
                    origUri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase) &&
                    locUri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase))
                {
                    return (true, null);
                }
                return (false, locUri.ToString());
            }

            if (resp.StatusCode == HttpStatusCode.OK)
            {
                var body = await ReadLimitedStringAsync(resp.Content, MaxCaptiveProbeBytes, reqCt).ConfigureAwait(false);
                var extracted = ExtractHtmlRedirect(body);
                if (!string.IsNullOrEmpty(extracted))
                    return (false, extracted);
                if (probeUrl.Contains("connecttest.txt", StringComparison.OrdinalIgnoreCase))
                    return (string.Equals(body.Trim(), "Microsoft Connect Test", StringComparison.Ordinal), null);
                return (true, null);
            }

            return (false, null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return (false, null);
        }
    }

    private sealed record PortalProbeHit(
        int Port,
        string JsVersion,
        PortalConfigInfo Config,
        List<string> Warnings,
        List<string> ExtractedUrls);

    private async Task<PortalProbeHit?> ProbeDrComPortalAsync(
        string host,
        int? hintPort,
        int existingPort,
        CancellationToken ct)
    {
        int? a41Port = null;
        var jsVersion = "4.1.3";
        var extractedUrls = new List<string>();

        // 先尝试从门户首页 + a41.js 提取 epHTTPPort 与 jsVersion
        var rootHtml = await TryGetStringAsync($"http://{host}/", ct).ConfigureAwait(false);
        if (!string.IsNullOrEmpty(rootHtml))
        {
            CollectUrls(rootHtml, extractedUrls);
            var a41Match = A41ScriptRegex().Match(rootHtml);
            var a41Path = a41Match.Success ? a41Match.Groups[1].Value : "/a41.js";
            var a41Url = ResolveSameHostScriptUrl($"http://{host}", host, a41Path);
            var a41Text = a41Url is null ? null : await TryGetStringAsync(a41Url, ct).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(a41Text))
            {
                var pm = EpHttpPortRegex().Match(a41Text);
                if (pm.Success && int.TryParse(pm.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedPort) && parsedPort is > 0 and <= 65535)
                    a41Port = parsedPort;

                var jm = JsVersionRegex().Match(a41Text);
                if (jm.Success)
                    jsVersion = jm.Groups[1].Value;

                CollectUrls(a41Text, extractedUrls);
            }
        }

        var candidatePorts = new List<int>();
        void AddPort(int? p)
        {
            if (p is > 0 and <= 65535 && !candidatePorts.Contains(p.Value))
                candidatePorts.Add(p.Value);
        }

        AddPort(hintPort);
        AddPort(a41Port);
        AddPort(existingPort);
        AddPort(801);
        AddPort(80);
        AddPort(8080);
        AddPort(802);

        foreach (var port in candidatePorts)
        {
            var loadCfgUrl = $"http://{host}:{port}/eportal/portal/page/loadConfig?program_index=&wlan_vlan_id=0";
            var body = await TryGetStringAsync(loadCfgUrl, ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(body)) continue;

            var jsonText = UnwrapJsonp(body);
            try
            {
                using var doc = JsonDocument.Parse(jsonText);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) continue;

                var obj = root;
                if (root.TryGetProperty("data", out var dataProp) && dataProp.ValueKind == JsonValueKind.Object)
                    obj = dataProp;

                var hasDrComFields = obj.TryGetProperty("login_method", out _) ||
                                     obj.TryGetProperty("program_index", out _) ||
                                     obj.TryGetProperty("page_index", out _);
                if (!hasDrComFields) continue;

                var info = new PortalConfigInfo(
                    LooseInt(obj, "login_method"),
                    LooseInt(obj, "en_md5"),
                    LooseInt(obj, "account_prefix"));

                var warnings = new List<string>();
                if (info.LoginMethod != 1)
                    warnings.Add($"login_method={info.LoginMethod}（本客户端按 1 实现，登录参数可能不兼容）");
                if (info.EnMD5 != 0)
                    warnings.Add($"en_md5={info.EnMD5}（门户要求密码 MD5 加密，当前未实现）");
                if (info.AccountPrefix != 0)
                    warnings.Add($"account_prefix={info.AccountPrefix}（门户要求账号加 ,0, 前缀，当前未实现）");

                foreach (var propName in new[] { "redirect_url", "redirect_link", "reback_link" })
                {
                    var u = LooseString(obj, propName).Trim();
                    if (!string.IsNullOrEmpty(u))
                        extractedUrls.Add(u.Replace("\\/", "/"));
                }

                var progIdx = LooseString(obj, "program_index").Trim();
                var pageIdx = LooseString(obj, "page_index").Trim();
                if (!string.IsNullOrEmpty(progIdx) && !string.IsNullOrEmpty(pageIdx))
                {
                    foreach (var jsName in ExternJsFiles)
                    {
                        var extUrl = $"http://{host}:{port}/eportal/extern/{Uri.EscapeDataString(progIdx)}/{Uri.EscapeDataString(pageIdx)}/{jsName}";
                        var extText = await TryGetStringAsync(extUrl, ct).ConfigureAwait(false);
                        if (!string.IsNullOrEmpty(extText))
                            CollectUrls(extText, extractedUrls);
                    }
                }

                return new PortalProbeHit(port, jsVersion, info, warnings, extractedUrls);
            }
            catch (JsonException)
            {
                // 非 JSON 响应继续尝试下一个端口
            }
        }

        return null;
    }

    private async Task<string?> TryVerifySelfServiceAsync(string candidateBaseUrl, CancellationToken ct)
    {
        var bases = new List<string> { candidateBaseUrl.TrimEnd('/') };
        if (!candidateBaseUrl.EndsWith("/Self", StringComparison.OrdinalIgnoreCase))
            bases.Add(candidateBaseUrl.TrimEnd('/') + "/Self");

        foreach (var b in bases)
        {
            var loginUrl = $"{b}/login/";
            using var linkedCts = CreateRequestTimeoutCts(ct);
            var reqCt = linkedCts.Token;
            try
            {
                using var resp = await _http.GetAsync(loginUrl, HttpCompletionOption.ResponseHeadersRead, reqCt).ConfigureAwait(false);
                if (resp.StatusCode != HttpStatusCode.OK) continue;
                var html = await ReadLimitedStringAsync(resp.Content, MaxResponseBytes, reqCt).ConfigureAwait(false);
                if (LooksLikeSelfServiceLoginPage(html))
                    return b;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // 不可达或超时继续下一个候选
            }
        }

        return null;
    }

    private async Task<string?> TryGetStringAsync(string url, CancellationToken ct)
    {
        using var linkedCts = CreateRequestTimeoutCts(ct);
        var reqCt = linkedCts.Token;
        try
        {
            using var resp = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, reqCt).ConfigureAwait(false);
            if (resp.StatusCode != HttpStatusCode.OK) return null;
            return await ReadLimitedStringAsync(resp.Content, MaxResponseBytes, reqCt).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    private static async Task<string> ReadLimitedStringAsync(HttpContent content, int maxBytes, CancellationToken ct)
    {
        await using var stream = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var ms = new MemoryStream();
        var buf = new byte[Math.Min(8192, maxBytes)];
        var remaining = maxBytes;
        while (remaining > 0)
        {
            var n = await stream.ReadAsync(buf.AsMemory(0, Math.Min(buf.Length, remaining)), ct).ConfigureAwait(false);
            if (n <= 0) break;
            ms.Write(buf, 0, n);
            remaining -= n;
        }
        var bytes = ms.ToArray();
        if (bytes.Length == 0) return "";
        var charset = content.Headers.ContentType?.CharSet?.Trim().Trim('"');
        if (!string.IsNullOrEmpty(charset))
        {
            try { return Encoding.GetEncoding(charset).GetString(bytes); }
            catch { }
        }
        var utf8 = Encoding.UTF8.GetString(bytes);
        if (utf8.Contains('\uFFFD'))
        {
            try { return Encoding.GetEncoding("GBK").GetString(bytes); }
            catch { }
        }
        return utf8;
    }

    private static bool LooksLikeSelfServiceLoginPage(string html)
    {
        if (string.IsNullOrWhiteSpace(html)) return false;
        var hasCheckCode = html.Contains("checkcode", StringComparison.OrdinalIgnoreCase);
        var hasVerifyOrRandom = html.Contains("/login/verify", StringComparison.OrdinalIgnoreCase) ||
                                html.Contains("randomCode", StringComparison.OrdinalIgnoreCase) ||
                                html.Contains("randomDiv", StringComparison.OrdinalIgnoreCase);
        return hasCheckCode && hasVerifyOrRandom;
    }

    internal static (string Host, int? Port) ParseHostAndPort(string? raw)
    {
        var s = (raw ?? "").Trim();
        if (string.IsNullOrEmpty(s)) return ("", null);

        if (!s.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !s.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            s = "http://" + s;
        }

        if (Uri.TryCreate(s, UriKind.Absolute, out var uri) && !string.IsNullOrWhiteSpace(uri.Host))
        {
            int? explicitPort = uri.IsDefaultPort ? null : uri.Port;
            return (uri.Host, explicitPort);
        }

        var sanitized = AppConfig.SanitizeHost(raw);
        return (sanitized, null);
    }

    internal static string NormalizeCandidateBaseUrl(string? raw)
    {
        var s = (raw ?? "").Trim().Replace("\\/", "/");
        if (string.IsNullOrWhiteSpace(s)) return "";
        if (!s.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !s.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            if (s.Contains("://", StringComparison.Ordinal)) return "";
            s = "http://" + s;
        }

        if (!Uri.TryCreate(s, UriKind.Absolute, out var uri) || string.IsNullOrWhiteSpace(uri.Host))
            return "";
        if (!uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
            !uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            return "";

        var path = uri.AbsolutePath.TrimEnd('/');
        foreach (var suffix in new[] { "/login/verify", "/login", "/dashboard" })
        {
            if (path.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                path = path[..^suffix.Length];
                break;
            }
        }

        var portPart = uri.IsDefaultPort ? "" : $":{uri.Port}";
        return $"{uri.Scheme}://{uri.Host}{portPart}{path}";
    }

    private static string? ExtractHtmlRedirect(string html)
    {
        if (string.IsNullOrEmpty(html)) return null;
        var m1 = MetaRefreshRegex().Match(html);
        if (m1.Success) return m1.Groups[1].Value.Trim();
        var m2 = JsLocationRegex().Match(html);
        if (m2.Success) return m2.Groups[1].Value.Trim();
        return null;
    }

    private static void CollectUrls(string text, List<string> target)
    {
        var normalized = text.Replace("\\/", "/");
        foreach (Match m in HttpUrlRegex().Matches(normalized))
        {
            if (!string.IsNullOrWhiteSpace(m.Value))
                target.Add(m.Value);
        }
    }

    private static string? ResolveSameHostScriptUrl(string baseUrl, string expectedHost, string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        if (!Uri.TryCreate(baseUrl.TrimEnd('/') + "/", UriKind.Absolute, out var baseUri))
            return null;

        var trimmed = path.Trim();
        Uri? resolved;
        if (trimmed.StartsWith("//", StringComparison.Ordinal))
        {
            if (!Uri.TryCreate($"{baseUri.Scheme}:{trimmed}", UriKind.Absolute, out resolved))
                return null;
        }
        else if (trimmed.Contains("://", StringComparison.Ordinal))
        {
            if (!Uri.TryCreate(trimmed, UriKind.Absolute, out resolved))
                return null;
        }
        else if (!Uri.TryCreate(baseUri, trimmed, out resolved))
        {
            return null;
        }

        if (!resolved.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
            !resolved.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            return null;
        if (baseUri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
            resolved.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase))
            return null;
        if (!string.Equals(resolved.Host.Trim('[', ']'), expectedHost.Trim('[', ']'), StringComparison.OrdinalIgnoreCase))
            return null;
        if (IsIgnoredHost(resolved.Host))
            return null;
        return resolved.ToString();
    }

    public static bool IsIgnoredHost(string host)
    {
        var h = (host ?? "").Trim();
        if (string.IsNullOrEmpty(h)) return true;
        if (h.StartsWith('[') && h.EndsWith(']') && h.Length > 2)
            h = h[1..^1];
        var trimmedDot = h.TrimEnd('.');
        if (string.IsNullOrEmpty(trimmedDot)) return true;

        if (trimmedDot.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
            trimmedDot.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase) ||
            trimmedDot.Equals("www.w3.org", StringComparison.OrdinalIgnoreCase) ||
            trimmedDot.Equals("w3.org", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (IPAddress.TryParse(trimmedDot, out var ip))
        {
            if (ip.IsIPv4MappedToIPv6)
                ip = ip.MapToIPv4();

            if (IPAddress.IsLoopback(ip) ||
                ip.Equals(IPAddress.Any) ||
                ip.Equals(IPAddress.IPv6Any) ||
                ip.Equals(IPAddress.IPv6Loopback) ||
                ip.Equals(IPAddress.IPv6None) ||
                ip.IsIPv6LinkLocal)
            {
                return true;
            }

            if (ip.AddressFamily == AddressFamily.InterNetwork)
            {
                var bytes = ip.GetAddressBytes();
                if (bytes[0] == 127 || bytes[0] == 0) return true;
                if (bytes[0] == 169 && bytes[1] == 254) return true;
            }
            else if (ip.AddressFamily == AddressFamily.InterNetworkV6)
            {
                var bytes = ip.GetAddressBytes();
                if (bytes[0] == 0xFE && (bytes[1] & 0xC0) == 0x80) return true;
            }
        }

        return false;
    }

    private static bool IsIgnoredUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return true;
        return IsIgnoredHost(uri.Host);
    }

    private static IEnumerable<string> GetDefaultGateways()
    {
        var list = new List<string>();
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                try
                {
                    if (nic.OperationalStatus != OperationalStatus.Up) continue;
                    if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
                    foreach (var gw in nic.GetIPProperties().GatewayAddresses)
                    {
                        if (gw.Address.AddressFamily == AddressFamily.InterNetwork)
                        {
                            var ip = gw.Address.ToString();
                            if (ip != "0.0.0.0" && !list.Contains(ip))
                                list.Add(ip);
                        }
                    }
                }
                catch { }
            }
        }
        catch { }
        return list;
    }

    private static IEnumerable<string> GetLocalDnsSuffixes()
    {
        var list = new List<string>();
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                try
                {
                    if (nic.OperationalStatus != OperationalStatus.Up) continue;
                    var suffix = nic.GetIPProperties().DnsSuffix?.Trim().Trim('.');
                    if (!string.IsNullOrEmpty(suffix) && suffix.Contains('.') && !list.Contains(suffix, StringComparer.OrdinalIgnoreCase))
                        list.Add(suffix);
                }
                catch { }
            }
        }
        catch { }
        return list;
    }

    private static string UnwrapJsonp(string body)
    {
        var m = JsonpRegex().Match(body);
        return m.Success ? m.Groups[1].Value : body;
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
}
