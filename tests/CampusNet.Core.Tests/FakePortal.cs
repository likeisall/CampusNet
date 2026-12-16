using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Web;

namespace CampusNet.Core.Tests;

public sealed record FakePortalResp(string Result, string Msg = "", string RetCode = "");

public sealed record RecordedLoginReq(string Account, string Password, string IP, string MAC);

public sealed class FakePortalServer : IDisposable
{
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly object _gate = new();
    private List<FakePortalResp> _script = [new("1")];
    private int _cursor;
    private readonly List<RecordedLoginReq> _reqs = [];
    private readonly List<string> _logoutPaths = [];
    private Action<int>? _onLogin;
    private Action<int>? _onLogout;
    private int _disposed;

    public string Host => "127.0.0.1";
    public int Port { get; }
    public bool FailPrimaryLogout { get; set; }

    public FakePortalServer()
    {
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _ = Task.Run(AcceptLoopAsync);
    }

    public void SetScript(params FakePortalResp[] resps)
    {
        lock (_gate)
        {
            _script = resps.Length > 0 ? [.. resps] : [new("1")];
            _cursor = 0;
        }
    }

    public void OnLogin(Action<int> callback)
    {
        lock (_gate) _onLogin = callback;
    }

    public void OnLogout(Action<int> callback)
    {
        lock (_gate) _onLogout = callback;
    }

    public int LogoutCount
    {
        get { lock (_gate) return _logoutPaths.Count; }
    }

    public IReadOnlyList<string> LogoutPaths
    {
        get { lock (_gate) return [.. _logoutPaths]; }
    }

    public IReadOnlyList<RecordedLoginReq> Reqs
    {
        get { lock (_gate) return [.. _reqs]; }
    }

    public int CountFor(string account)
    {
        lock (_gate) return _reqs.Count(r => r.Account == account);
    }

    public void Close()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _cts.Cancel();
        try { _listener.Stop(); } catch { }
    }

    public void Dispose() => Close();

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient? client = null;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false);
                _ = Task.Run(() => HandleClientAsync(client));
            }
            catch
            {
                client?.Dispose();
                break;
            }
        }
    }

    private async Task HandleClientAsync(TcpClient client)
    {
        using (client)
        {
            try
            {
                using var stream = client.GetStream();
                var reqLine = await ReadRequestLineAsync(stream, _cts.Token).ConfigureAwait(false);
                if (string.IsNullOrEmpty(reqLine)) return;

                var parts = reqLine.Split(' ');
                var target = parts.Length >= 2 ? parts[1] : "/";
                var qIdx = target.IndexOf('?');
                var path = qIdx >= 0 ? target[..qIdx] : target;
                var queryStr = qIdx >= 0 ? target[(qIdx + 1)..] : "";
                var query = HttpUtility.ParseQueryString(queryStr);

                string body;
                if (path.Contains("chkstatus", StringComparison.OrdinalIgnoreCase))
                {
                    body = """  dr1002({"result":1,"time":2925,"flow":73960083,"v4ip":"198.51.100.15","v6ip":"2001:db8::1","uid":"20230002","actt":6697})  """;
                }
                else if (path.Contains("loadConfig", StringComparison.OrdinalIgnoreCase))
                {
                    body = """jsonpReturn({"result":1,"data":{"login_method":1,"en_md5":0,"account_prefix":0}})""";
                }
                else if (path.Contains("/eportal/portal/logout", StringComparison.OrdinalIgnoreCase))
                {
                    int logoutCount;
                    Action<int>? logoutHook;
                    lock (_gate)
                    {
                        _logoutPaths.Add(path);
                        logoutCount = _logoutPaths.Count;
                        logoutHook = _onLogout;
                    }
                    if (FailPrimaryLogout)
                    {
                        await WriteHttpResponseAsync(stream, "500 Internal Server Error", "text/plain", "logout failed").ConfigureAwait(false);
                        return;
                    }
                    logoutHook?.Invoke(logoutCount);
                    var cb = query["callback"];
                    if (string.IsNullOrEmpty(cb)) cb = "dr1003";
                    body = $"{cb}({{\"result\":1,\"msg\":\"注销成功\",\"ret_code\":\"\"}})";
                }
                else if (path.Contains("/drcom/logout", StringComparison.OrdinalIgnoreCase))
                {
                    int logoutCount;
                    Action<int>? logoutHook;
                    lock (_gate)
                    {
                        _logoutPaths.Add(path);
                        logoutCount = _logoutPaths.Count;
                        logoutHook = _onLogout;
                    }
                    logoutHook?.Invoke(logoutCount);
                    var cb = query["callback"];
                    if (string.IsNullOrEmpty(cb)) cb = "dr1004";
                    body = $"{cb}({{\"result\":1,\"msg\":\"drcom logout ok\"}})";
                }
                else
                {
                    var cb = query["callback"];
                    if (string.IsNullOrEmpty(cb)) cb = "jsonpReturn";
                    var rec = new RecordedLoginReq(
                        query["user_account"] ?? "",
                        query["user_password"] ?? "",
                        query["wlan_user_ip"] ?? "",
                        query["wlan_user_mac"] ?? "");

                    FakePortalResp resp;
                    int count;
                    Action<int>? hook;
                    lock (_gate)
                    {
                        _reqs.Add(rec);
                        count = _reqs.Count;
                        var idx = Math.Min(_cursor, _script.Count - 1);
                        resp = _script[idx];
                        _cursor++;
                        hook = _onLogin;
                    }
                    hook?.Invoke(count);

                    var payload = JsonSerializer.Serialize(new
                    {
                        result = resp.Result,
                        msg = resp.Msg,
                        ret_code = resp.RetCode
                    });
                    body = $"{cb}({payload})";
                }

                await WriteHttpResponseAsync(stream, "200 OK", "application/javascript; charset=utf-8", body).ConfigureAwait(false);
            }
            catch { }
        }
    }

    internal static async Task<string> ReadRequestLineAsync(NetworkStream stream, CancellationToken ct)
    {
        var buf = new byte[4096];
        var sb = new StringBuilder();
        while (sb.Length < 16384)
        {
            var n = await stream.ReadAsync(buf.AsMemory(0, buf.Length), ct).ConfigureAwait(false);
            if (n <= 0) break;
            sb.Append(Encoding.ASCII.GetString(buf, 0, n));
            if (sb.ToString().Contains("\r\n\r\n", StringComparison.Ordinal)) break;
        }
        var text = sb.ToString();
        var crlf = text.IndexOf("\r\n", StringComparison.Ordinal);
        return crlf > 0 ? text[..crlf] : text;
    }

    internal static async Task WriteHttpResponseAsync(
        NetworkStream stream, string status, string contentType, string body, string? location = null)
    {
        var bodyBytes = Encoding.UTF8.GetBytes(body);
        var sb = new StringBuilder();
        sb.Append($"HTTP/1.1 {status}\r\n");
        if (!string.IsNullOrEmpty(location))
            sb.Append($"Location: {location}\r\n");
        if (!string.IsNullOrEmpty(contentType))
            sb.Append($"Content-Type: {contentType}\r\n");
        sb.Append($"Content-Length: {bodyBytes.Length}\r\n");
        sb.Append("Connection: close\r\n\r\n");
        var headerBytes = Encoding.ASCII.GetBytes(sb.ToString());
        await stream.WriteAsync(headerBytes).ConfigureAwait(false);
        if (bodyBytes.Length > 0)
            await stream.WriteAsync(bodyBytes).ConfigureAwait(false);
        await stream.FlushAsync().ConfigureAwait(false);
    }
}

public sealed class FakeInternetServer : IDisposable
{
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly string _portalRedirectHost;
    private volatile string _state = "captive";

    public string BaseUrl { get; }

    public FakeInternetServer(string portalRedirectHost = "127.0.0.1")
    {
        _portalRedirectHost = portalRedirectHost;
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        var port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        BaseUrl = $"http://127.0.0.1:{port}";
        _ = Task.Run(AcceptLoopAsync);
    }

    public void SetState(string state) => _state = state;

    public void Dispose()
    {
        _cts.Cancel();
        try { _listener.Stop(); } catch { }
    }

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient? client = null;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false);
                _ = Task.Run(() => HandleClientAsync(client));
            }
            catch
            {
                client?.Dispose();
                break;
            }
        }
    }

    private async Task HandleClientAsync(TcpClient client)
    {
        using (client)
        {
            try
            {
                using var stream = client.GetStream();
                await FakePortalServer.ReadRequestLineAsync(stream, _cts.Token).ConfigureAwait(false);
                var st = _state;
                if (st == "online")
                {
                    await FakePortalServer.WriteHttpResponseAsync(stream, "204 No Content", "", "").ConfigureAwait(false);
                }
                else if (st == "hijack200")
                {
                    await FakePortalServer.WriteHttpResponseAsync(
                        stream, "200 OK", "text/html; charset=utf-8",
                        "<html><title>Dr.COM 校园网认证</title><body>eportal</body></html>").ConfigureAwait(false);
                }
                else
                {
                    await FakePortalServer.WriteHttpResponseAsync(
                        stream, "302 Found", "text/plain", "",
                        $"http://{_portalRedirectHost}/eportal/index.jsp").ConfigureAwait(false);
                }
            }
            catch { }
        }
    }
}
