namespace CampusNet.Core.Models;

public enum EngineState
{
    Starting,
    Online,
    Reconnecting,
    NotOnCampus,
    Failed,
    Paused
}

public static class EngineStateExtensions
{
    public static string ToKey(this EngineState s) => s switch
    {
        EngineState.Online => "online",
        EngineState.Reconnecting => "reconnecting",
        EngineState.NotOnCampus => "nocampus",
        EngineState.Failed => "failed",
        EngineState.Paused => "paused",
        _ => "starting"
    };

    public static string ToDisplayText(this EngineState s) => s switch
    {
        EngineState.Online => "在线",
        EngineState.Reconnecting => "正在重连",
        EngineState.NotOnCampus => "不在校园网",
        EngineState.Failed => "全部账号失败（冷却中）",
        EngineState.Paused => "已手动下线",
        _ => "启动中"
    };
}

public sealed record AttemptRecord(string Name, string Full, string Reason);

public sealed class EngineStatus
{
    public EngineState State { get; init; }
    public string StateKey => State.ToKey();
    public string StateText => State == EngineState.Failed && CooldownSec <= 0
        ? "登录失败"
        : State.ToDisplayText();
    public string Account { get; init; } = "";
    public string AccountFull { get; init; } = "";
    public string IP { get; init; } = "";
    public string Portal { get; init; } = "";
    public int Interval { get; init; }
    public int CooldownSec { get; init; }
    public DateTimeOffset? LastCheck { get; init; }
    public IReadOnlyList<AttemptRecord> LastAttempts { get; init; } = [];
    public int Accounts { get; init; }

    public string AccountText
    {
        get
        {
            if (string.IsNullOrEmpty(Account))
                return string.IsNullOrEmpty(AccountFull) ? "未登录" : AccountFull;
            return string.IsNullOrEmpty(AccountFull) ? Account : $"{Account}（{AccountFull}）";
        }
    }
}

public sealed record ProbeResult(string Url, bool Online, string Reason);

public sealed class DiagResult
{
    public List<ProbeResult> ProbeResults { get; init; } = [];
    public bool PortalOK { get; set; }
    public List<string> SelfCheck { get; init; } = [];
    public int Accounts { get; set; }
}

public interface INotifier
{
    void Notify(string accent, string title, IReadOnlyList<string> lines);
}
