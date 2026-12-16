using System.Globalization;

namespace CampusNet.Core.Services;

public static class TrafficFormatter
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public static (string Value, string Unit) FormatFlowFromKB(long flowKB)
    {
        if (flowKB < 0) flowKB = 0;
        const double kbPerMB = 1024.0;
        const double kbPerGB = 1024.0 * 1024.0;
        const double kbPerTB = 1024.0 * 1024.0 * 1024.0;

        if (flowKB >= kbPerTB)
            return ((flowKB / kbPerTB).ToString("0.00", Inv), "TB");
        if (flowKB >= kbPerGB)
        {
            var gb = flowKB / kbPerGB;
            return (gb.ToString(gb >= 100 ? "0.0" : "0.00", Inv), "GB");
        }
        if (flowKB >= kbPerMB)
        {
            var mb = flowKB / kbPerMB;
            return (mb.ToString(mb >= 100 ? "0.0" : "0.00", Inv), "MB");
        }
        return (flowKB.ToString(Inv), "KB");
    }

    public static (string Value, string Unit) FormatSpeed(double bytesPerSec)
    {
        if (bytesPerSec <= 0 || double.IsNaN(bytesPerSec) || double.IsInfinity(bytesPerSec))
            return ("0", "KB/s");

        const double kb = 1024.0;
        const double mb = 1024.0 * 1024.0;
        const double gb = 1024.0 * 1024.0 * 1024.0;

        if (bytesPerSec >= gb)
            return ((bytesPerSec / gb).ToString("0.00", Inv), "GB/s");
        if (bytesPerSec >= mb)
        {
            var v = bytesPerSec / mb;
            return (v.ToString(v >= 100 ? "0" : v >= 10 ? "0.0" : "0.00", Inv), "MB/s");
        }
        if (bytesPerSec >= kb)
        {
            var v = bytesPerSec / kb;
            return (v.ToString(v >= 10 ? "0" : "0.0", Inv), "KB/s");
        }
        return (bytesPerSec.ToString("0", Inv), "B/s");
    }

    public static string FormatSpeedCompact(double bytesPerSec)
    {
        var (v, u) = FormatSpeed(bytesPerSec);
        return $"{v} {u}";
    }

    public static string FormatBytes(long bytes)
    {
        if (bytes <= 0) return "0 MB";
        const double mb = 1024.0 * 1024.0;
        const double gb = 1024.0 * 1024.0 * 1024.0;
        if (bytes >= gb) return $"{(bytes / gb).ToString("0.00", Inv)} GB";
        if (bytes >= mb) return $"{(bytes / mb).ToString("0.0", Inv)} MB";
        return $"{(bytes / 1024.0).ToString("0", Inv)} KB";
    }

    public static string FormatDurationMinutes(long totalMinutes)
    {
        if (totalMinutes <= 0) return "0 分钟";
        var hours = totalMinutes / 60;
        var mins = totalMinutes % 60;
        if (hours > 0) return mins > 0 ? $"{hours} 小时 {mins} 分" : $"{hours} 小时";
        return $"{mins} 分钟";
    }

    public static string FormatDurationSeconds(long totalSeconds)
    {
        if (totalSeconds <= 0) return "刚连接";
        var hours = totalSeconds / 3600;
        var mins = (totalSeconds % 3600) / 60;
        var secs = totalSeconds % 60;
        if (hours > 0) return mins > 0 ? $"{hours} 小时 {mins} 分" : $"{hours} 小时";
        if (mins > 0) return $"{mins} 分 {secs:00} 秒";
        return $"{secs} 秒";
    }
}
