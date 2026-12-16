namespace CampusNet.Core.Models;

public sealed record PortalSessionInfo(
    bool Online,
    string Uid,
    long UsedFlowKB,
    long UsedTimeMinutes,
    long SessionDurationSec,
    string IPv4,
    string IPv6,
    DateTimeOffset FetchedAt)
{
    public double UsedFlowMB => UsedFlowKB / 1024.0;
    public double UsedFlowGB => UsedFlowKB / (1024.0 * 1024.0);
}

public readonly record struct SpeedPoint(double DownloadBps, double UploadBps);

public sealed record TrafficSnapshot(
    string AdapterName,
    double DownloadBps,
    double UploadBps,
    long SessionDownloadBytes,
    long SessionUploadBytes,
    IReadOnlyList<SpeedPoint> History);
