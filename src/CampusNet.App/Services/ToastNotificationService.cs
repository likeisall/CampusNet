using CampusNet.Core.Models;
using CampusNet.Core.Services;
using Microsoft.Windows.AppNotifications;
using Microsoft.Windows.AppNotifications.Builder;

namespace CampusNet.App.Services;

public sealed class ToastNotificationService : INotifier, IDisposable
{
    private static readonly HashSet<string> AllowedAccents = new(StringComparer.OrdinalIgnoreCase)
    {
        "green", "blue", "yellow", "red"
    };

    private readonly LogService _log;
    private readonly string _iconDir;
    private readonly object _regGate = new();
    private volatile bool _enabled;
    private volatile bool _disposed;
    private bool _registered;
    private bool _eventHooked;
    public event Action? NotificationClicked;

    public ToastNotificationService(bool enabled, LogService log)
    {
        _enabled = enabled;
        _log = log;
        _iconDir = Path.Combine(AppContext.BaseDirectory, "Assets", "icons");
    }

    private void OnNotificationInvoked(AppNotificationManager sender, AppNotificationActivatedEventArgs args)
    {
        if (!_disposed)
            NotificationClicked?.Invoke();
    }

    public void Register()
    {
        lock (_regGate)
        {
            if (_disposed || _registered) return;
            try
            {
                if (!_eventHooked)
                {
                    AppNotificationManager.Default.NotificationInvoked += OnNotificationInvoked;
                    _eventHooked = true;
                }
                AppNotificationManager.Default.Register();
                _registered = true;
            }
            catch (Exception ex)
            {
                _log.Warn($"注册 Windows AppNotification 失败（将仅写日志）：{ex.Message}");
            }
        }
    }

    public void Unregister()
    {
        lock (_regGate)
        {
            _disposed = true;
            if (_eventHooked)
            {
                try { AppNotificationManager.Default.NotificationInvoked -= OnNotificationInvoked; } catch { }
                _eventHooked = false;
            }
            if (!_registered) return;
            try
            {
                AppNotificationManager.Default.Unregister();
            }
            catch (Exception ex)
            {
                _log.Warn($"反注册 Windows AppNotification 失败：{ex.Message}");
            }
            finally
            {
                _registered = false;
            }
        }
    }

    public void Dispose() => Unregister();

    public void SetEnabled(bool enabled) => _enabled = enabled;

    public bool TryNotify(string accent, string title, IReadOnlyList<string> lines, bool force = false)
    {
        if (_disposed || (!force && !_enabled)) return false;
        try
        {
            lock (_regGate)
            {
                if (_disposed) return false;
                if (!_registered)
                {
                    Register();
                    if (!_registered) return false;
                }
            }

            var builder = new AppNotificationBuilder().AddText(title);
            var bodyLines = lines.Where(l => !string.IsNullOrWhiteSpace(l)).ToList();
            if (bodyLines.Count == 1)
            {
                builder.AddText(bodyLines[0]);
            }
            else if (bodyLines.Count >= 2)
            {
                builder.AddText(bodyLines[0]);
                builder.AddText(string.Join("\n", bodyLines.Skip(1).Take(3)));
            }

            var safeAccent = string.IsNullOrWhiteSpace(accent) ? "" : accent.Trim().ToLowerInvariant();
            if (AllowedAccents.Contains(safeAccent))
            {
                var iconFile = Path.Combine(_iconDir, $"{safeAccent}.png");
                if (File.Exists(iconFile))
                {
                    builder.SetAppLogoOverride(new Uri(iconFile), AppNotificationImageCrop.Circle);
                }
            }

            if (_disposed) return false;
            var notification = builder.BuildNotification();
            AppNotificationManager.Default.Show(notification);
            return true;
        }
        catch (Exception ex)
        {
            _log.Warn($"发送系统通知失败：{ex.Message}");
            return false;
        }
    }

    public void Notify(string accent, string title, IReadOnlyList<string> lines)
        => _ = TryNotify(accent, title, lines, force: false);
}
