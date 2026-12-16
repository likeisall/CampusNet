using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace CampusNet.Core.Services;

public sealed class NetAddrResolver
{
    private readonly object _gate = new();
    private string _portalHost;
    private int _portalPort;
    private string _manualIp;
    private string _manualMac;
    private string _cachedIp = "";
    private string _cachedMac = "";
    private long _generation;

    public string PortalHost { get { lock (_gate) return _portalHost; } }
    public int PortalPort { get { lock (_gate) return _portalPort; } }

    public NetAddrResolver(string host, int port, string manualIp, string manualMac)
    {
        _portalHost = host ?? "";
        _portalPort = port;
        _manualIp = manualIp ?? "";
        _manualMac = manualMac ?? "";
    }

    public void Update(string host, int port, string manualIp, string manualMac)
    {
        lock (_gate)
        {
            _portalHost = host ?? "";
            _portalPort = port;
            _manualIp = manualIp ?? "";
            _manualMac = manualMac ?? "";
            _cachedIp = "";
            _cachedMac = "";
            _generation++;
        }
    }

    public void Reset()
    {
        lock (_gate)
        {
            _cachedIp = "";
            _cachedMac = "";
            _generation++;
        }
    }

    public async Task<(string IP, string MAC)> ResolveAsync(CancellationToken ct)
    {
        string manualIp;
        string manualMac;
        string cachedIp;
        string cachedMac;
        string host;
        int port;
        long gen;
        lock (_gate)
        {
            manualIp = _manualIp;
            manualMac = _manualMac;
            cachedIp = _cachedIp;
            cachedMac = _cachedMac;
            host = _portalHost;
            port = _portalPort;
            gen = _generation;
        }

        if (!string.IsNullOrWhiteSpace(manualIp))
        {
            var ip = manualIp.Trim();
            var mac = NormalizeMac(manualMac);
            if (string.IsNullOrEmpty(mac)) mac = MacForIp(ip);
            return (ip, mac);
        }

        if (!string.IsNullOrEmpty(cachedIp) && IpStillLocal(cachedIp))
        {
            return (cachedIp, cachedMac);
        }

        var (resolvedIp, resolvedMac) = await ProbeAsync(host, port, ct).ConfigureAwait(false);
        lock (_gate)
        {
            if (gen == _generation && string.IsNullOrWhiteSpace(_manualIp))
            {
                _cachedIp = resolvedIp;
                _cachedMac = resolvedMac;
            }
        }
        return (resolvedIp, resolvedMac);
    }

    private static async Task<(string IP, string MAC)> ProbeAsync(string host, int port, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(host))
        {
            var candidates = GetCandidateIPv4s();
            if (candidates.Count > 0)
            {
                using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                probeCts.CancelAfter(TimeSpan.FromMilliseconds(1800));
                var pending = new List<Task<string?>>(candidates.Count);
                foreach (var ip in candidates)
                {
                    var localIp = ip;
                    pending.Add(TryBindDialIpAsync(host, port, localIp, probeCts.Token));
                }

                string? winnerIp = null;
                while (pending.Count > 0)
                {
                    var done = await Task.WhenAny(pending).ConfigureAwait(false);
                    pending.Remove(done);
                    if (done.IsCompletedSuccessfully && !string.IsNullOrEmpty(done.Result))
                    {
                        winnerIp = done.Result;
                        await probeCts.CancelAsync().ConfigureAwait(false);
                        break;
                    }
                    ct.ThrowIfCancellationRequested();
                }

                foreach (var rest in pending)
                {
                    _ = rest.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                }

                if (!string.IsNullOrEmpty(winnerIp))
                    return (winnerIp, MacForIp(winnerIp));
            }
        }

        ct.ThrowIfCancellationRequested();
        var fallback = TryRouteSourceIp(host, port);
        if (!string.IsNullOrEmpty(fallback) && fallback != "0.0.0.0")
        {
            return (fallback, MacForIp(fallback));
        }

        throw new InvalidOperationException("未能探测到用于登录的本机地址（wlan_user_ip）");
    }

    private static async Task<string?> TryBindDialIpAsync(string host, int port, string localIp, CancellationToken ct)
    {
        return await BindDialAsync(host, port, localIp, ct).ConfigureAwait(false) ? localIp : null;
    }

    private static async Task<bool> BindDialAsync(string host, int port, string localIp, CancellationToken ct)
    {
        try
        {
            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            socket.Bind(new IPEndPoint(IPAddress.Parse(localIp), 0));
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromMilliseconds(1500));
            await socket.ConnectAsync(host, port, cts.Token).ConfigureAwait(false);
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

    private static List<string> GetCandidateIPv4s()
    {
        var head = new List<string>();
        var tail = new List<string>();
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                try
                {
                    if (nic.OperationalStatus != OperationalStatus.Up) continue;
                    if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
                    if (NetworkTrafficMonitor.IsVirtualAdapter(nic.Name, nic.Description)) continue;
                    foreach (var ua in nic.GetIPProperties().UnicastAddresses)
                    {
                        if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                        var ip = ua.Address.ToString();
                        if (ip.StartsWith("127.", StringComparison.Ordinal) || ip.StartsWith("169.254.", StringComparison.Ordinal)) continue;
                        if (ip.StartsWith("192.168.137.", StringComparison.Ordinal)) tail.Add(ip);
                        else head.Add(ip);
                    }
                }
                catch { }
            }
        }
        catch { }
        head.AddRange(tail);
        return head;
    }

    private static string TryRouteSourceIp(string host, int port)
    {
        var targets = new List<(string Host, int Port)>(3);
        if (!string.IsNullOrWhiteSpace(host))
            targets.Add((host.Trim('[', ']'), port > 0 ? port : 80));
        targets.Add(("10.255.255.255", 1));
        targets.Add(("8.8.8.8", 53));

        foreach (var (target, targetPort) in targets)
        {
            try
            {
                using var udp = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                udp.Connect(target, targetPort);
                if (udp.LocalEndPoint is IPEndPoint ep) return ep.Address.ToString();
            }
            catch { }
        }
        return "";
    }

    private static string MacForIp(string ip)
    {
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                try
                {
                    if (nic.OperationalStatus != OperationalStatus.Up) continue;
                    foreach (var ua in nic.GetIPProperties().UnicastAddresses)
                    {
                        if (ua.Address.AddressFamily == AddressFamily.InterNetwork && ua.Address.ToString() == ip)
                        {
                            var mac = NormalizeMac(nic.GetPhysicalAddress().ToString());
                            return string.IsNullOrEmpty(mac) ? "000000000000" : mac;
                        }
                    }
                }
                catch { }
            }
        }
        catch { }
        return "000000000000";
    }

    private static bool IpStillLocal(string ip)
    {
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                try
                {
                    if (nic.OperationalStatus != OperationalStatus.Up) continue;
                    foreach (var ua in nic.GetIPProperties().UnicastAddresses)
                    {
                        if (ua.Address.AddressFamily == AddressFamily.InterNetwork && ua.Address.ToString() == ip)
                            return true;
                    }
                }
                catch { }
            }
            return false;
        }
        catch
        {
            return true;
        }
    }

    public static string NormalizeMac(string? s)
    {
        return (s ?? "").Trim().Replace("-", "").Replace(":", "").ToLowerInvariant();
    }
}
