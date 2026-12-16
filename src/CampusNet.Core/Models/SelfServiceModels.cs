namespace CampusNet.Core.Models;

public sealed record SelfServiceDevice(
    string SessionId,
    string LoginTime,
    string Ip,
    string Mac,
    long UseTimeSeconds,
    long DownFlowKB,
    long UpFlowKB,
    string HostName,
    string TerminalType);

public sealed record SelfServiceAccountInfo(
    string UserName,
    string RealName,
    decimal LeftMoney,
    string StatusText,
    bool IsStopped,
    string StopReason,
    string PackageName,
    int MaxDevices,
    long LeftFlowKB,
    long UseFlowKB,
    IReadOnlyList<SelfServiceDevice> OnlineDevices,
    DateTimeOffset FetchedAt);

public sealed record SelfServiceFetchResult(
    bool Ok,
    bool NeedsCaptcha,
    byte[]? CaptchaImageBytes,
    string ErrorMessage,
    SelfServiceAccountInfo? Info);

public sealed record SelfServiceKickResult(
    bool Ok,
    string Message);
