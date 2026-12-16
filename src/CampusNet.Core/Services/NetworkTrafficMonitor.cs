using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using CampusNet.Core.Models;

namespace CampusNet.Core.Services;

public sealed partial class NetworkTrafficMonitor
{
    private static readonly string[] VirtualKeywords =
    [
        "virtual", "vmware", "virtualbox", "hyper-v", "vethernet",
        "wsl", "loopback", "teredo", "isatap", "bluetooth",
        "wintun", "utun", "tun-", "tap-",
        "clash", "flclash", "mihomo", "sing-box", "tailscale", "zerotier", "wireguard",
        "docker", "openvpn", "sangfor", "easyconnect", "npcap", "radmin", "hamachi"
    ];

    [GeneratedRegex(@"\btun\d+\b", RegexOptions.IgnoreCase)]
    private static partial Regex TunUnitRegex();

    private readonly object _gate = new();
    private readonly int _capacity;
    private readonly Queue<SpeedPoint> _history;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly Func<string?, (string Id, string Name, long Rx, long Tx)> _counterReader;
    private string _activeAdapterId = "";
    private string _activeAdapterName = "本机网卡";
    private long _lastRx;
    private long _lastTx;
    private DateTimeOffset _lastAt = DateTimeOffset.MinValue;
    private long _sessionRx;
    private long _sessionTx;
    private double _lastDownBps;
    private double _lastUpBps;

    public NetworkTrafficMonitor(
        int historyCapacity = 48,
        Func<DateTimeOffset>? utcNow = null,
        Func<string?, (string Id, string Name, long Rx, long Tx)>? counterReader = null)
    {
        _capacity = Math.Max(10, historyCapacity);
        _history = new Queue<SpeedPoint>(_capacity);
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
        _counterReader = counterReader ?? ReadCounters;
    }

    public TrafficSnapshot Sample(string? preferredIp = null)
    {
        var now = _utcNow();
        var (id, name, rx, tx) = _counterReader(preferredIp);

        lock (_gate)
        {
            if (string.IsNullOrEmpty(id))
            {
                _lastDownBps = 0;
                _lastUpBps = 0;
                PushPoint(0, 0);
                return BuildSnapshotLocked();
            }

            if (_lastAt != DateTimeOffset.MinValue && now < _lastAt)
            {
                return BuildSnapshotLocked();
            }

            var elapsed = (now - _lastAt).TotalSeconds;
            var sameAdapter = string.Equals(_activeAdapterId, id, StringComparison.Ordinal);

            if (_lastAt != DateTimeOffset.MinValue && sameAdapter && elapsed <= 0.1)
            {
                return BuildSnapshotLocked();
            }

            if (_lastAt == DateTimeOffset.MinValue || !sameAdapter)
            {
                _activeAdapterId = id;
                _activeAdapterName = name;
                _lastRx = rx;
                _lastTx = tx;
                _lastAt = now;
                _lastDownBps = 0;
                _lastUpBps = 0;
                if (_history.Count == 0) PushPoint(0, 0);
                return BuildSnapshotLocked();
            }

            var dRx = rx >= _lastRx ? rx - _lastRx : 0;
            var dTx = tx >= _lastTx ? tx - _lastTx : 0;
            _lastRx = rx;
            _lastTx = tx;
            _lastAt = now;
            _activeAdapterName = name;

            _sessionRx += dRx;
            _sessionTx += dTx;

            if (elapsed > 10.0)
            {
                // 窗口最小化到托盘超过 10s 后恢复：保留这段时间累计流量，瞬时速率置 0 避免折线图拉尖
                _lastDownBps = 0;
                _lastUpBps = 0;
                PushPoint(0, 0);
                return BuildSnapshotLocked();
            }

            _lastDownBps = dRx / elapsed;
            _lastUpBps = dTx / elapsed;
            PushPoint(_lastDownBps, _lastUpBps);
            return BuildSnapshotLocked();
        }
    }

    public TrafficSnapshot GetSnapshot()
    {
        lock (_gate) return BuildSnapshotLocked();
    }

    private void PushPoint(double downBps, double upBps)
    {
        if (_history.Count >= _capacity) _history.Dequeue();
        _history.Enqueue(new SpeedPoint(downBps, upBps));
    }

    private TrafficSnapshot BuildSnapshotLocked() =>
        new(_activeAdapterName, _lastDownBps, _lastUpBps, _sessionRx, _sessionTx, _history.ToArray());

    private static (string Id, string Name, long Rx, long Tx) ReadCounters(string? preferredIp)
    {
        try
        {
            var nics = NetworkInterface.GetAllNetworkInterfaces();

            // 1. 优先精确匹配当前校园网本机 IP 对应的网卡（避免虚拟网卡/代理网卡干扰）
            if (!string.IsNullOrWhiteSpace(preferredIp))
            {
                var ipTarget = preferredIp.Trim();
                foreach (var nic in nics)
                {
                    try
                    {
                        if (nic.OperationalStatus != OperationalStatus.Up) continue;
                        foreach (var ua in nic.GetIPProperties().UnicastAddresses)
                        {
                            if (ua.Address.AddressFamily == AddressFamily.InterNetwork &&
                                string.Equals(ua.Address.ToString(), ipTarget, StringComparison.Ordinal))
                            {
                                var st = nic.GetIPStatistics();
                                return (nic.Id, ShortAdapterName(nic.Name), st.BytesReceived, st.BytesSent);
                            }
                        }
                    }
                    catch { }
                }
            }

            // 2. 回落：选取流量最活跃的非虚拟物理无线/有线网卡
            NetworkInterface? best = null;
            long bestTotal = -1;
            long bestRx = 0;
            long bestTx = 0;
            foreach (var nic in nics)
            {
                try
                {
                    if (nic.OperationalStatus != OperationalStatus.Up) continue;
                    if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
                    if (IsVirtualAdapter(nic.Name, nic.Description)) continue;

                    var st = nic.GetIPStatistics();
                    var total = st.BytesReceived + st.BytesSent;
                    if (total > bestTotal)
                    {
                        bestTotal = total;
                        best = nic;
                        bestRx = st.BytesReceived;
                        bestTx = st.BytesSent;
                    }
                }
                catch { }
            }

            if (best is not null)
            {
                return (best.Id, ShortAdapterName(best.Name), bestRx, bestTx);
            }
        }
        catch { }

        return ("", "本机网卡", 0, 0);
    }

    internal static bool IsVirtualAdapter(string name, string description)
    {
        var combined = $"{name} {description}".ToLowerInvariant();
        foreach (var kw in VirtualKeywords)
        {
            if (combined.Contains(kw, StringComparison.Ordinal))
                return true;
        }
        return TunUnitRegex().IsMatch(combined);
    }

    private static string ShortAdapterName(string name)
    {
        var s = (name ?? "").Trim();
        return string.IsNullOrEmpty(s) ? "本机网卡" : s;
    }
}
