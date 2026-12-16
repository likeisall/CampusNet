using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CampusNet.Core.Models;

public sealed class AppConfig
{
    [JsonPropertyName("portal_host")]
    public string PortalHost { get; set; } = "";

    [JsonPropertyName("portal_port")]
    public int PortalPort { get; set; } = 801;

    [JsonPropertyName("wlan_user_ip")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public string WlanUserIP { get; set; } = "";

    [JsonPropertyName("wlan_user_mac")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public string WlanUserMAC { get; set; } = "";

    [JsonPropertyName("probe_urls")]
    public List<string> ProbeURLs { get; set; } = [];

    [JsonPropertyName("interval_seconds")]
    public int IntervalSeconds { get; set; } = 60;

    [JsonPropertyName("login_retry_count")]
    public int LoginRetryCount { get; set; } = 3;

    [JsonPropertyName("post_login_wait_sec")]
    public int PostLoginWaitSec { get; set; } = 45;

    [JsonPropertyName("post_login_poll_sec")]
    public int PostLoginPollSec { get; set; } = 5;

    [JsonPropertyName("hard_fail_patterns")]
    public List<string> HardFailPatterns { get; set; } = [];

    [JsonPropertyName("notify_enabled")]
    public bool NotifyEnabled { get; set; } = true;

    [JsonPropertyName("js_version")]
    public string JsVersion { get; set; } = "4.1.3";

    [JsonPropertyName("ui_theme")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public string UiTheme { get; set; } = "system";

    [JsonPropertyName("ui_surface")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public string UiSurface { get; set; } = "clean";

    [JsonPropertyName("ui_accent")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public string UiAccent { get; set; } = "classic-blue";

    [JsonPropertyName("self_service_url")]
    public string SelfServiceUrl { get; set; } = "";

    [JsonPropertyName("window_x")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? WindowX { get; set; }

    [JsonPropertyName("window_y")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? WindowY { get; set; }

    [JsonPropertyName("window_width")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? WindowWidth { get; set; }

    [JsonPropertyName("window_height")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? WindowHeight { get; set; }

    private static readonly UTF8Encoding Utf8NoBom = new(false);

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static AppConfig CreateDefault() => new()
    {
        PortalHost = "",
        PortalPort = 801,
        ProbeURLs =
        [
            "http://connect.rom.miui.com/generate_204",
            "http://www.baidu.com"
        ],
        IntervalSeconds = 60,
        LoginRetryCount = 3,
        PostLoginWaitSec = 45,
        PostLoginPollSec = 5,
        HardFailPatterns =
        [
            "停机", "欠费", "余额不足", "缴费",
            "已过期", "过期", "到期",
            "时长耗尽", "时长已用完", "时长不足",
            "流量耗尽", "流量已用完", "流量不足",
            "密码错误", "密码不正确", "密码有误", "认证失败",
            "账号不存在", "用户不存在", "未注册", "未开通",
            "已锁定", "被锁定", "已停用", "已禁用", "已销户"
        ],
        NotifyEnabled = true,
        JsVersion = "4.1.3",
        UiTheme = "system",
        UiSurface = "clean",
        UiAccent = "classic-blue",
        SelfServiceUrl = ""
    };

    public AppConfig Clone() => new()
    {
        PortalHost = PortalHost,
        PortalPort = PortalPort,
        WlanUserIP = WlanUserIP,
        WlanUserMAC = WlanUserMAC,
        ProbeURLs = ProbeURLs is null ? [] : [.. ProbeURLs],
        IntervalSeconds = IntervalSeconds,
        LoginRetryCount = LoginRetryCount,
        PostLoginWaitSec = PostLoginWaitSec,
        PostLoginPollSec = PostLoginPollSec,
        HardFailPatterns = HardFailPatterns is null ? [] : [.. HardFailPatterns],
        NotifyEnabled = NotifyEnabled,
        JsVersion = JsVersion,
        UiTheme = UiTheme,
        UiSurface = UiSurface,
        UiAccent = UiAccent,
        SelfServiceUrl = SelfServiceUrl,
        WindowX = WindowX,
        WindowY = WindowY,
        WindowWidth = WindowWidth,
        WindowHeight = WindowHeight
    };

    public void Normalize()
    {
        PortalHost = SanitizeHost(PortalHost);
        if (PortalPort is <= 0 or > 65535) PortalPort = 801;
        if (IntervalSeconds < 10) IntervalSeconds = 60;
        else if (IntervalSeconds > 86400) IntervalSeconds = 86400;
        if (LoginRetryCount < 1) LoginRetryCount = 3;
        else if (LoginRetryCount > 20) LoginRetryCount = 20;
        if (PostLoginWaitSec < 5) PostLoginWaitSec = 45;
        else if (PostLoginWaitSec > 600) PostLoginWaitSec = 600;
        if (PostLoginPollSec < 1) PostLoginPollSec = 5;
        if (PostLoginPollSec > PostLoginWaitSec) PostLoginPollSec = PostLoginWaitSec;
        if (string.IsNullOrWhiteSpace(JsVersion)) JsVersion = "4.1.3";
        ProbeURLs = ProbeURLs?.Where(u => !string.IsNullOrWhiteSpace(u)).Select(u => u.Trim()).ToList() ?? [];
        if (ProbeURLs.Count == 0) ProbeURLs = CreateDefault().ProbeURLs;
        HardFailPatterns = HardFailPatterns?.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p.Trim()).ToList() ?? [];
        if (HardFailPatterns.Count == 0) HardFailPatterns = CreateDefault().HardFailPatterns;
        WlanUserIP = (WlanUserIP ?? "").Trim();
        WlanUserMAC = (WlanUserMAC ?? "").Trim();
        UiTheme = NormalizeChoice(UiTheme, ["system", "light", "dark"], "system");
        UiSurface = NormalizeChoice(UiSurface, ["clean", "mist-blue", "warm-paper", "mint", "lavender", "mica"], "clean");
        UiAccent = NormalizeChoice(UiAccent, ["classic-blue", "apple-blue", "emerald", "indigo", "coral", "slate", "system"], "classic-blue");
        SelfServiceUrl = NormalizeSelfServiceUrl(SelfServiceUrl);

        if (WindowX.HasValue && (WindowX.Value < -16000 || WindowX.Value > 16000))
            WindowX = null;
        if (WindowY.HasValue && (WindowY.Value < -16000 || WindowY.Value > 16000))
            WindowY = null;
        if (WindowWidth.HasValue)
            WindowWidth = WindowWidth.Value <= 0 ? null : Math.Clamp(WindowWidth.Value, 720, 7680);
        if (WindowHeight.HasValue)
            WindowHeight = WindowHeight.Value <= 0 ? null : Math.Clamp(WindowHeight.Value, 520, 4320);
    }

    public static string NormalizeSelfServiceUrl(string? url)
    {
        var s = (url ?? "").Trim();
        if (string.IsNullOrWhiteSpace(s))
            return "";
        var qf = s.IndexOfAny(['?', '#']);
        if (qf >= 0) s = s[..qf].Trim();
        if (string.IsNullOrWhiteSpace(s))
            return "";
        if (!s.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !s.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            if (s.Contains("://", StringComparison.Ordinal) ||
                s.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase) ||
                s.StartsWith("data:", StringComparison.OrdinalIgnoreCase) ||
                s.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
            {
                return "";
            }
            s = "http://" + s;
        }
        if (!Uri.TryCreate(s, UriKind.Absolute, out var uri))
            return "";
        if (!uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
            !uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return "";
        }
        if (string.IsNullOrWhiteSpace(uri.Host))
            return "";
        return uri.GetLeftPart(UriPartial.Path).TrimEnd('/');
    }

    private static string NormalizeChoice(string? val, string[] allowed, string fallback)
    {
        var v = (val ?? "").Trim().ToLowerInvariant();
        return allowed.Contains(v) ? v : fallback;
    }

    public static string SanitizeHost(string? host)
    {
        var h = (host ?? "").Trim();
        if (h.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) h = h[7..];
        else if (h.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) h = h[8..];

        var stop = h.IndexOfAny(['/', '?', '#']);
        if (stop >= 0) h = h[..stop];

        var at = h.LastIndexOf('@');
        if (at >= 0) h = h[(at + 1)..];

        if (h.Any(char.IsWhiteSpace))
            h = new string(h.Where(c => !char.IsWhiteSpace(c)).ToArray());
        if (string.IsNullOrEmpty(h)) return "";

        if (h.StartsWith('['))
        {
            var close = h.IndexOf(']');
            return close > 0 ? h[..(close + 1)] : h;
        }

        if (h.Count(c => c == ':') >= 2 &&
            IPAddress.TryParse(h, out var ip) &&
            ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            return h;
        }

        var colon = h.LastIndexOf(':');
        if (colon >= 0)
        {
            var tail = h[(colon + 1)..];
            if (tail.Length > 0 && tail.All(char.IsAsciiDigit))
            {
                h = h[..colon];
            }
        }
        return h.Trim();
    }

    public static (AppConfig Config, Exception? Error) Load(string path)
    {
        var def = CreateDefault();
        if (!File.Exists(path))
        {
            try { def.Save(path); } catch { }
            return (def, null);
        }
        try
        {
            var raw = File.ReadAllText(path);
            var patch = JsonSerializer.Deserialize<ConfigPatch>(raw);
            patch?.Apply(def);
            def.Normalize();
            return (def, null);
        }
        catch (Exception ex)
        {
            return (CreateDefault(), ex);
        }
    }

    public void Save(string path)
    {
        Normalize();
        var json = JsonSerializer.Serialize(this, JsonOpts);
        AtomicWriteText(path, json, Utf8NoBom);
    }

    internal static void AtomicWriteText(string path, string content, Encoding encoding, Action<string>? beforeMove = null)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var tmpPath = path + "." + Path.GetRandomFileName() + ".tmp";
        try
        {
            File.WriteAllText(tmpPath, content, encoding);
            beforeMove?.Invoke(tmpPath);
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    File.Move(tmpPath, path, overwrite: true);
                    break;
                }
                catch (IOException) when (attempt < 2)
                {
                    Thread.Sleep(30);
                }
                catch (UnauthorizedAccessException) when (attempt < 2)
                {
                    Thread.Sleep(30);
                }
            }
        }
        finally
        {
            try
            {
                if (File.Exists(tmpPath)) File.Delete(tmpPath);
            }
            catch { }
        }
    }
}

public sealed class ConfigPatch
{
    [JsonPropertyName("portal_host")] public string? PortalHost { get; set; }
    [JsonPropertyName("portal_port")] public int? PortalPort { get; set; }
    [JsonPropertyName("wlan_user_ip")] public string? WlanUserIP { get; set; }
    [JsonPropertyName("wlan_user_mac")] public string? WlanUserMAC { get; set; }
    [JsonPropertyName("probe_urls")] public List<string>? ProbeURLs { get; set; }
    [JsonPropertyName("interval_seconds")] public int? IntervalSeconds { get; set; }
    [JsonPropertyName("login_retry_count")] public int? LoginRetryCount { get; set; }
    [JsonPropertyName("post_login_wait_sec")] public int? PostLoginWaitSec { get; set; }
    [JsonPropertyName("post_login_poll_sec")] public int? PostLoginPollSec { get; set; }
    [JsonPropertyName("hard_fail_patterns")] public List<string>? HardFailPatterns { get; set; }
    [JsonPropertyName("notify_enabled")] public bool? NotifyEnabled { get; set; }
    [JsonPropertyName("js_version")] public string? JsVersion { get; set; }
    [JsonPropertyName("ui_theme")] public string? UiTheme { get; set; }
    [JsonPropertyName("ui_surface")] public string? UiSurface { get; set; }
    [JsonPropertyName("ui_accent")] public string? UiAccent { get; set; }
    [JsonPropertyName("self_service_url")] public string? SelfServiceUrl { get; set; }
    [JsonPropertyName("window_x")] public int? WindowX { get; set; }
    [JsonPropertyName("window_y")] public int? WindowY { get; set; }
    [JsonPropertyName("window_width")] public int? WindowWidth { get; set; }
    [JsonPropertyName("window_height")] public int? WindowHeight { get; set; }

    public void Apply(AppConfig c)
    {
        if (PortalHost is not null) c.PortalHost = PortalHost;
        if (PortalPort.HasValue) c.PortalPort = PortalPort.Value;
        if (WlanUserIP is not null) c.WlanUserIP = WlanUserIP;
        if (WlanUserMAC is not null) c.WlanUserMAC = WlanUserMAC;
        if (ProbeURLs is not null) c.ProbeURLs = [.. ProbeURLs];
        if (IntervalSeconds.HasValue) c.IntervalSeconds = IntervalSeconds.Value;
        if (LoginRetryCount.HasValue) c.LoginRetryCount = LoginRetryCount.Value;
        if (PostLoginWaitSec.HasValue) c.PostLoginWaitSec = PostLoginWaitSec.Value;
        if (PostLoginPollSec.HasValue) c.PostLoginPollSec = PostLoginPollSec.Value;
        if (HardFailPatterns is not null) c.HardFailPatterns = [.. HardFailPatterns];
        if (NotifyEnabled.HasValue) c.NotifyEnabled = NotifyEnabled.Value;
        if (JsVersion is not null) c.JsVersion = JsVersion;
        if (UiTheme is not null) c.UiTheme = UiTheme;
        if (UiSurface is not null) c.UiSurface = UiSurface;
        if (UiAccent is not null) c.UiAccent = UiAccent;
        if (SelfServiceUrl is not null) c.SelfServiceUrl = SelfServiceUrl;
        if (WindowX.HasValue) c.WindowX = WindowX.Value;
        if (WindowY.HasValue) c.WindowY = WindowY.Value;
        if (WindowWidth.HasValue) c.WindowWidth = WindowWidth.Value;
        if (WindowHeight.HasValue) c.WindowHeight = WindowHeight.Value;
    }
}
