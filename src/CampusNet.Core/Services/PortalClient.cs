using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CampusNet.Core.Models;

namespace CampusNet.Core.Services;

public enum FailureKind
{
    Soft,
    Hard,
    AlreadyOnline
}

public sealed record PortalResult(bool Ok, string Msg, string RetCode);

public sealed record PortalConfigInfo(int LoginMethod, int EnMD5, int AccountPrefix);

public sealed partial class PortalClient : IDisposable
{
    static PortalClient()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    private readonly AppConfig _cfg;
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly int _statusPort;

    [GeneratedRegex(@"^\s*[A-Za-z_$][\w$]*\s*\((\{.*\})\)\s*;?\s*$", RegexOptions.Singleline)]
    private static partial Regex JsonpRegex();

    [GeneratedRegex(@"(?i)\b((?:user_)?password)=[^&\s""'<>]*")]
    private static partial Regex PasswordParamRegex();

    public PortalClient(AppConfig cfg, HttpClient? http = null, int statusPort = 80)
    {
        _cfg = cfg;
        _http = http ?? CreateDefaultClient();
        _ownsHttp = http is null;
        _statusPort = statusPort > 0 ? statusPort : 80;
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
            UseProxy = false,
            AllowAutoRedirect = false,
            ConnectTimeout = TimeSpan.FromSeconds(5)
        };
        return new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(15),
            MaxResponseContentBufferSize = 2 * 1024 * 1024
        };
    }

    private string FormattedHost =>
        _cfg.PortalHost.Contains(':') && !_cfg.PortalHost.StartsWith('[')
            ? $"[{_cfg.PortalHost}]"
            : _cfg.PortalHost;

    private string LoginBaseUrl => $"http://{FormattedHost}:{_cfg.PortalPort}/eportal/portal/login";
    private string LogoutBaseUrl => $"http://{FormattedHost}:{_cfg.PortalPort}/eportal/portal/logout";

    public FailureKind Classify(PortalResult res)
    {
        if (res.Ok) return FailureKind.Soft;
        switch (res.RetCode)
        {
            case "1":
            case "4":
                return FailureKind.Hard;
            case "2":
                return FailureKind.AlreadyOnline;
            case "3":
                return FailureKind.Soft;
        }
        foreach (var pat in _cfg.HardFailPatterns)
        {
            if (!string.IsNullOrEmpty(pat) && res.Msg.Contains(pat, StringComparison.Ordinal))
                return FailureKind.Hard;
        }
        return FailureKind.Soft;
    }

    public async Task<PortalResult> LoginAsync(Account acct, string ip, string mac, CancellationToken ct)
    {
        var v = (1000000000 + Random.Shared.Next(1147483647)).ToString();
        var query = string.Join("&", new[]
        {
            $"callback=jsonpReturn",
            $"login_method=1",
            $"user_account={Uri.EscapeDataString(acct.Full)}",
            $"user_password={Uri.EscapeDataString(acct.Password)}",
            $"wlan_user_ip={Uri.EscapeDataString(ip)}",
            $"wlan_user_ipv6=",
            $"wlan_user_mac={Uri.EscapeDataString(mac)}",
            $"wlan_ac_ip=",
            $"wlan_ac_name=",
            $"jsVersion={Uri.EscapeDataString(_cfg.JsVersion)}",
            $"terminal_type=1",
            $"lang=zh-cn",
            $"v={v}"
        });

        using var resp = await _http.GetAsync($"{LoginBaseUrl}?{query}", ct).ConfigureAwait(false);
        if (resp.StatusCode != HttpStatusCode.OK)
            throw new HttpRequestException($"门户返回 HTTP {(int)resp.StatusCode}");
        var body = await ReadResponseTextAsync(resp.Content, ct).ConfigureAwait(false);

        return ParsePortalResponse(body);
    }

    public async Task<PortalResult> LogoutAsync(string ip, string mac, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(_cfg.PortalHost))
            return new PortalResult(false, "门户地址未配置", "");

        var v = (1000000000 + Random.Shared.Next(1147483647)).ToString();
        var query = string.Join("&", new[]
        {
            $"callback=dr1003",
            $"login_method=1",
            $"user_account=drcom",
            $"user_password=123",
            $"ac_logout=0",
            $"register_mode=1",
            $"wlan_user_ip={Uri.EscapeDataString(ip ?? "")}",
            $"wlan_user_ipv6=",
            $"wlan_vlan_id=0",
            $"wlan_user_mac={Uri.EscapeDataString(mac ?? "")}",
            $"wlan_ac_ip=",
            $"wlan_ac_name=",
            $"jsVersion={Uri.EscapeDataString(_cfg.JsVersion)}",
            $"v={v}"
        });

        try
        {
            using var resp = await _http.GetAsync($"{LogoutBaseUrl}?{query}", ct).ConfigureAwait(false);
            if (resp.StatusCode == HttpStatusCode.OK)
            {
                var body = await ReadResponseTextAsync(resp.Content, ct).ConfigureAwait(false);
                return ParsePortalResponse(body);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // 主路径异常，转入兜底注销接口
        }

        var hostPart = _statusPort == 80 ? FormattedHost : $"{FormattedHost}:{_statusPort}";
        var fallbackUrl = $"http://{hostPart}/drcom/logout?callback=dr1004";
        using var fallbackResp = await _http.GetAsync(fallbackUrl, ct).ConfigureAwait(false);
        if (fallbackResp.StatusCode != HttpStatusCode.OK)
            throw new HttpRequestException($"注销接口返回 HTTP {(int)fallbackResp.StatusCode}");
        var fallbackBody = await ReadResponseTextAsync(fallbackResp.Content, ct).ConfigureAwait(false);

        return ParsePortalResponse(fallbackBody);
    }

    private static PortalResult ParsePortalResponse(string body)
    {
        var jsonText = UnwrapJsonp(body);
        using var doc = ParseJsonOrThrow(jsonText, body);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("门户响应根节点不是 JSON 对象");
        var resultStr = LooseString(root, "result").Trim();
        var msg = LooseString(root, "msg");
        var retCode = LooseString(root, "ret_code");
        var ok = resultStr == "1" || resultStr.Equals("ok", StringComparison.OrdinalIgnoreCase);
        return new PortalResult(ok, msg, retCode);
    }

    public async Task<PortalConfigInfo> LoadConfigAsync(CancellationToken ct)
    {
        var url = $"http://{FormattedHost}:{_cfg.PortalPort}/eportal/portal/page/loadConfig?program_index=&wlan_vlan_id=0";
        using var resp = await _http.GetAsync(url, ct).ConfigureAwait(false);
        if (resp.StatusCode != HttpStatusCode.OK)
            throw new HttpRequestException($"loadConfig 返回 HTTP {(int)resp.StatusCode}");
        var body = await ReadResponseTextAsync(resp.Content, ct).ConfigureAwait(false);
        var jsonText = UnwrapJsonp(body);
        using var doc = ParseJsonOrThrow(jsonText, body);
        var obj = doc.RootElement;
        if (obj.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("loadConfig 响应根节点不是 JSON 对象");
        if (obj.TryGetProperty("data", out var dataProp) && dataProp.ValueKind == JsonValueKind.Object)
            obj = dataProp;

        return new PortalConfigInfo(
            LooseInt(obj, "login_method"),
            LooseInt(obj, "en_md5"),
            LooseInt(obj, "account_prefix"));
    }

    public async Task<List<string>> SelfCheckAsync(CancellationToken ct)
    {
        PortalConfigInfo pc;
        try
        {
            pc = await LoadConfigAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return [$"loadConfig 不可达: {ex.Message}"];
        }

        var issues = new List<string>();
        if (pc.LoginMethod != 1)
            issues.Add($"login_method={pc.LoginMethod}（本客户端按 1 实现，需要照门户前端改造登录参数）");
        if (pc.EnMD5 != 0)
            issues.Add($"en_md5={pc.EnMD5}（密码需 MD5 加密，当前未实现）");
        if (pc.AccountPrefix != 0)
            issues.Add($"account_prefix={pc.AccountPrefix}（账号需加 ,0, 前缀，当前未实现）");
        return issues;
    }

    public async Task<PortalSessionInfo?> GetSessionStatusAsync(CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(_cfg.PortalHost)) return null;
        var hostPart = _statusPort == 80 ? FormattedHost : $"{FormattedHost}:{_statusPort}";
        var url = $"http://{hostPart}/drcom/chkstatus?callback=dr1002";

        using var resp = await _http.GetAsync(url, ct).ConfigureAwait(false);
        if (resp.StatusCode != HttpStatusCode.OK) return null;

        var body = await ReadResponseTextAsync(resp.Content, ct).ConfigureAwait(false);
        var jsonText = UnwrapJsonp(body);
        using var doc = ParseJsonOrThrow(jsonText, body);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return null;

        var resultStr = LooseString(root, "result").Trim();
        var online = resultStr == "1" || resultStr.Equals("ok", StringComparison.OrdinalIgnoreCase);
        return new PortalSessionInfo(
            Online: online,
            Uid: LooseString(root, "uid").Trim(),
            UsedFlowKB: LooseLong(root, "flow"),
            UsedTimeMinutes: LooseLong(root, "time"),
            SessionDurationSec: LooseLong(root, "actt"),
            IPv4: LooseString(root, "v4ip").Trim(),
            IPv6: LooseString(root, "v6ip").Trim(),
            FetchedAt: DateTimeOffset.Now);
    }

    private static string UnwrapJsonp(string body)
    {
        var m = JsonpRegex().Match(body);
        return m.Success ? m.Groups[1].Value : body;
    }

    private static async Task<string> ReadResponseTextAsync(HttpContent content, CancellationToken ct)
    {
        var bytes = await content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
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

    private static JsonDocument ParseJsonOrThrow(string jsonText, string rawBody)
    {
        try
        {
            return JsonDocument.Parse(jsonText);
        }
        catch (JsonException)
        {
            var snippet = rawBody.Length > 300 ? rawBody[..300] : rawBody;
            snippet = PasswordParamRegex().Replace(snippet, "$1=***");
            throw new InvalidDataException($"响应不是 JSONP/JSON（原文前 300 字符: {snippet}）");
        }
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
        return long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : 0;
    }
}
