using CampusNet.App.Services;
using CampusNet.Core.Models;
using CampusNet.Core.Services;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace CampusNet.App.Pages;

public sealed partial class SettingsPage : Page, IUnsavedChangesAware
{
    private static readonly (string Key, string Label)[] ThemeModes =
    [
        ("system", "跟随系统"),
        ("light", "浅色"),
        ("dark", "深色")
    ];

    private readonly AppRuntime _runtime = AppRuntime.Current;
    private CancellationTokenSource? _discoverCts;
    private AppConfig? _loadedCfg;
    private bool _loading;

    public bool HasUnsavedChanges => ComputeHasUnsavedChanges();

    public SettingsPage()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        ActualThemeChanged += OnActualThemeChanged;
        LoadFields();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        ActualThemeChanged -= OnActualThemeChanged;
        try { _discoverCts?.Cancel(); _discoverCts?.Dispose(); _discoverCts = null; } catch { }
    }

    private void OnActualThemeChanged(FrameworkElement sender, object args)
    {
        if (!IsLoaded) return;
        var cfg = _runtime.Engine.GetConfig();
        RenderAppearancePickers(cfg.UiTheme, cfg.UiSurface, cfg.UiAccent);
    }

    private static Task<ContentDialogResult?> ShowDialogAsync(ContentDialog dlg)
        => Application.Current is App { MainWindow: not null } app
            ? app.MainWindow.TryShowDialogAsync(dlg)
            : Task.FromResult<ContentDialogResult?>(null);

    public async Task<bool> ConfirmLeaveAsync()
    {
        if (!HasUnsavedChanges) return true;
        var dlg = new ContentDialog
        {
            Title = "设置尚未保存",
            Content = "你修改了网络或策略设置但还没有点击右上角「保存配置并热生效」，离开此页将放弃这些修改。确定离开吗？",
            PrimaryButtonText = "放弃修改并离开",
            CloseButtonText = "留在当前页",
            DefaultButton = ContentDialogButton.Close
        };
        var leave = await ShowDialogAsync(dlg) == ContentDialogResult.Primary;
        if (leave) _loadedCfg = null;
        return leave;
    }

    private void LoadFields()
    {
        _loading = true;
        try
        {
            var cfg = _runtime.Engine.GetConfig();
            PortalHostBox.Text = cfg.PortalHost;
            PortalPortBox.Value = cfg.PortalPort;
            ManualIpBox.Text = cfg.WlanUserIP;
            ManualMacBox.Text = cfg.WlanUserMAC;
            SelfServiceUrlBox.Text = cfg.SelfServiceUrl;
            IntervalBox.Value = cfg.IntervalSeconds;
            RetryBox.Value = cfg.LoginRetryCount;
            PostWaitBox.Value = cfg.PostLoginWaitSec;
            PostPollBox.Value = cfg.PostLoginPollSec;
            JsVersionBox.Text = cfg.JsVersion;
            ProbeUrlsBox.Text = string.Join(Environment.NewLine, cfg.ProbeURLs);
            HardFailPatternsBox.Text = string.Join("，", cfg.HardFailPatterns);
            NotifyToggle.IsOn = cfg.NotifyEnabled;
            AutostartToggle.IsOn = _runtime.Autostart.IsInstalled();
            VersionFooterText.Text = $"CampusNet v{AppRuntime.Version} · 配置目录：{_runtime.BaseDir}";

            RenderAppearancePickers(cfg.UiTheme, cfg.UiSurface, cfg.UiAccent);
            _loadedCfg = cfg.Clone();
        }
        finally
        {
            _loading = false;
        }
    }

    private bool ComputeHasUnsavedChanges()
    {
        if (_loadedCfg is null) return false;

        var host = (PortalHostBox.Text ?? "").Trim();
        var port = double.IsNaN(PortalPortBox.Value) ? 801 : (int)Math.Round(PortalPortBox.Value);
        var manualIp = (ManualIpBox.Text ?? "").Trim();
        var manualMac = (ManualMacBox.Text ?? "").Trim();
        var selfUrl = (SelfServiceUrlBox.Text ?? "").Trim();
        var interval = double.IsNaN(IntervalBox.Value) ? 60 : (int)Math.Round(IntervalBox.Value);
        var retry = double.IsNaN(RetryBox.Value) ? 3 : (int)Math.Round(RetryBox.Value);
        var postWait = double.IsNaN(PostWaitBox.Value) ? 45 : (int)Math.Round(PostWaitBox.Value);
        var postPoll = double.IsNaN(PostPollBox.Value) ? 5 : (int)Math.Round(PostPollBox.Value);
        var jsVer = (JsVersionBox.Text ?? "").Trim();
        var probeUrls = ParseListEntries(ProbeUrlsBox.Text, ['\r', '\n']);
        var loadedProbeUrls = ParseListEntries(string.Join(Environment.NewLine, _loadedCfg.ProbeURLs), ['\r', '\n']);
        var hardFails = ParseListEntries(HardFailPatternsBox.Text, ['\r', '\n', ',', '，']);
        var loadedHardFails = ParseListEntries(string.Join("，", _loadedCfg.HardFailPatterns), ['\r', '\n', ',', '，']);

        return !string.Equals(host, _loadedCfg.PortalHost, StringComparison.Ordinal) ||
               port != _loadedCfg.PortalPort ||
               !string.Equals(manualIp, _loadedCfg.WlanUserIP, StringComparison.Ordinal) ||
               !string.Equals(manualMac, _loadedCfg.WlanUserMAC, StringComparison.Ordinal) ||
               !string.Equals(selfUrl, _loadedCfg.SelfServiceUrl, StringComparison.Ordinal) ||
               interval != _loadedCfg.IntervalSeconds ||
               retry != _loadedCfg.LoginRetryCount ||
               postWait != _loadedCfg.PostLoginWaitSec ||
               postPoll != _loadedCfg.PostLoginPollSec ||
               !string.Equals(jsVer, _loadedCfg.JsVersion, StringComparison.Ordinal) ||
               NotifyToggle.IsOn != _loadedCfg.NotifyEnabled ||
               !probeUrls.SequenceEqual(loadedProbeUrls, StringComparer.Ordinal) ||
               !hardFails.SequenceEqual(loadedHardFails, StringComparer.Ordinal);
    }

    private void Field_Changed(object sender, TextChangedEventArgs e) { }
    private void NumberField_Changed(NumberBox sender, NumberBoxValueChangedEventArgs args) { }
    private void NotifyToggle_Toggled(object sender, RoutedEventArgs e) { }

    private void RenderAppearancePickers(string activeTheme, string activeSurface, string activeAccent)
    {
        var isDark = ThemeManager.ResolveIsDark(activeTheme);
        var accentBrush = (Brush)Application.Current.Resources["AppAccentBrush"];
        var accentSoft = (Brush)Application.Current.Resources["AppAccentSoftBrush"];
        var cardStroke = new SolidColorBrush(isDark
            ? Windows.UI.Color.FromArgb(36, 255, 255, 255)
            : Windows.UI.Color.FromArgb(24, 15, 23, 42));
        var primaryText = new SolidColorBrush(isDark
            ? Windows.UI.Color.FromArgb(255, 241, 245, 249)
            : Windows.UI.Color.FromArgb(255, 15, 23, 42));
        var secondaryText = new SolidColorBrush(isDark
            ? Windows.UI.Color.FromArgb(255, 156, 163, 175)
            : Windows.UI.Color.FromArgb(255, 100, 116, 139));

        // 1. 明暗模式分段按钮
        ThemeModePanel.Children.Clear();
        foreach (var (key, label) in ThemeModes)
        {
            var selected = string.Equals(activeTheme, key, StringComparison.OrdinalIgnoreCase);
            var btn = new Button
            {
                Content = label,
                FontSize = 12.5,
                FontWeight = selected ? FontWeights.SemiBold : FontWeights.Normal,
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(12, 6, 12, 6),
                Background = selected ? accentSoft : new SolidColorBrush(Colors.Transparent),
                BorderBrush = selected ? accentBrush : cardStroke,
                BorderThickness = new Thickness(1),
                Foreground = selected ? accentBrush : primaryText
            };
            btn.Click += (_, _) => UpdateAppearance(theme: key);
            ThemeModePanel.Children.Add(btn);
        }

        // 2. 界面底色色卡
        SurfaceSwatchesPanel.Children.Clear();
        foreach (var preset in ThemeManager.Surfaces)
        {
            var selected = string.Equals(activeSurface, preset.Key, StringComparison.OrdinalIgnoreCase);
            var swatchColor = isDark ? preset.SwatchDark : preset.SwatchLight;

            var previewGrid = new Grid { Width = 78, Height = 32 };
            var swatchBox = new Border
            {
                CornerRadius = new CornerRadius(6),
                Background = new SolidColorBrush(swatchColor),
                BorderBrush = cardStroke,
                BorderThickness = new Thickness(1)
            };
            previewGrid.Children.Add(swatchBox);

            if (preset.IsMica)
            {
                previewGrid.Children.Add(new FontIcon
                {
                    Glyph = "\uE734",
                    FontSize = 12,
                    Foreground = secondaryText,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                });
            }

            if (selected)
            {
                previewGrid.Children.Add(new Border
                {
                    Width = 16,
                    Height = 16,
                    CornerRadius = new CornerRadius(8),
                    Background = accentBrush,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    VerticalAlignment = VerticalAlignment.Top,
                    Margin = new Thickness(0, 4, 4, 0),
                    Child = new FontIcon
                    {
                        Glyph = "\uE73E",
                        FontSize = 9,
                        Foreground = new SolidColorBrush(Colors.White)
                    }
                });
            }

            var content = new StackPanel { Spacing = 6, HorizontalAlignment = HorizontalAlignment.Center };
            content.Children.Add(previewGrid);
            content.Children.Add(new TextBlock
            {
                Text = preset.Label,
                FontSize = 11.5,
                FontWeight = selected ? FontWeights.SemiBold : FontWeights.Normal,
                Foreground = selected ? primaryText : secondaryText,
                HorizontalAlignment = HorizontalAlignment.Center
            });

            var cardBtn = new Button
            {
                Content = content,
                Padding = new Thickness(6, 6, 6, 7),
                CornerRadius = new CornerRadius(9),
                Background = selected ? accentSoft : new SolidColorBrush(Colors.Transparent),
                BorderBrush = selected ? accentBrush : cardStroke,
                BorderThickness = new Thickness(selected ? 1.5 : 1)
            };
            var capturedKey = preset.Key;
            cardBtn.Click += (_, _) => UpdateAppearance(surface: capturedKey);
            SurfaceSwatchesPanel.Children.Add(cardBtn);
        }

        // 3. 按钮主色调圆点
        AccentSwatchesPanel.Children.Clear();
        foreach (var preset in ThemeManager.Accents)
        {
            var selected = string.Equals(activeAccent, preset.Key, StringComparison.OrdinalIgnoreCase);
            var dotColor = ThemeManager.ResolveAccentColor(preset, isDark);

            var dot = new Border
            {
                Width = 22,
                Height = 22,
                CornerRadius = new CornerRadius(11),
                Background = new SolidColorBrush(dotColor),
                HorizontalAlignment = HorizontalAlignment.Center,
                Child = selected
                    ? new FontIcon { Glyph = "\uE73E", FontSize = 11, Foreground = new SolidColorBrush(Colors.White) }
                    : null
            };

            var stack = new StackPanel { Spacing = 5, HorizontalAlignment = HorizontalAlignment.Center };
            stack.Children.Add(dot);
            stack.Children.Add(new TextBlock
            {
                Text = preset.Label,
                FontSize = 11.5,
                FontWeight = selected ? FontWeights.SemiBold : FontWeights.Normal,
                Foreground = selected ? primaryText : secondaryText,
                HorizontalAlignment = HorizontalAlignment.Center
            });

            var btn = new Button
            {
                Content = stack,
                MinWidth = 68,
                Padding = new Thickness(8, 8, 8, 7),
                CornerRadius = new CornerRadius(9),
                Background = selected ? accentSoft : new SolidColorBrush(Colors.Transparent),
                BorderBrush = selected ? accentBrush : cardStroke,
                BorderThickness = new Thickness(selected ? 1.5 : 1)
            };
            var capturedKey = preset.Key;
            btn.Click += (_, _) => UpdateAppearance(accent: capturedKey);
            AccentSwatchesPanel.Children.Add(btn);
        }
    }

    private void UpdateAppearance(string? theme = null, string? surface = null, string? accent = null)
    {
        var cfg = _runtime.Engine.GetConfig();
        if (theme is not null) cfg.UiTheme = theme;
        if (surface is not null) cfg.UiSurface = surface;
        if (accent is not null) cfg.UiAccent = accent;
        cfg.Normalize();

        try
        {
            cfg.Save(_runtime.ConfigPath);
            _runtime.Engine.UpdateUiConfig(cfg);
            if (Application.Current is App app)
                app.MainWindow?.ApplyAppearance(cfg);
            RenderAppearancePickers(cfg.UiTheme, cfg.UiSurface, cfg.UiAccent);
        }
        catch (Exception ex)
        {
            ShowInfo(InfoBarSeverity.Error, "切换外观失败", ex.Message);
        }
    }

    private async void DiscoverPortal_Click(object sender, RoutedEventArgs e)
    {
        try { _discoverCts?.Cancel(); _discoverCts?.Dispose(); } catch { }
        CancellationTokenSource cts;
        try
        {
            cts = CancellationTokenSource.CreateLinkedTokenSource(_runtime.DaemonCts.Token);
            cts.CancelAfter(TimeSpan.FromSeconds(18));
        }
        catch (ObjectDisposedException)
        {
            return;
        }
        _discoverCts = cts;

        DiscoverPortalButton.IsEnabled = false;
        DiscoverIcon.Visibility = Visibility.Collapsed;
        DiscoverRing.IsActive = true;
        DiscoverRing.Visibility = Visibility.Visible;
        DiscoverButtonText.Text = "探测中...";

        try
        {
            var cfg = _runtime.Engine.GetConfig();
            using var discovery = new PortalDiscoveryService();
            var res = await discovery.DiscoverAsync(new PortalDiscoveryOptions(
                PortalHint: PortalHostBox.Text,
                ExistingPortalHost: cfg.PortalHost,
                ExistingPortalPort: double.IsNaN(PortalPortBox.Value) ? cfg.PortalPort : (int)Math.Round(PortalPortBox.Value),
                SelfServiceHint: SelfServiceUrlBox.Text,
                ExistingSelfServiceUrl: cfg.SelfServiceUrl,
                CaptiveProbeUrls: cfg.ProbeURLs), cts.Token);

            if (!IsLoaded || !ReferenceEquals(_discoverCts, cts)) return;

            var updatedParts = new List<string>();
            if (res.PortalFound)
            {
                PortalHostBox.Text = res.PortalHost;
                PortalPortBox.Value = res.PortalPort;
                if (!string.IsNullOrWhiteSpace(res.JsVersion))
                    JsVersionBox.Text = res.JsVersion;
                updatedParts.Add($"登录门户 {res.PortalHost}:{res.PortalPort}（jsVersion={res.JsVersion}）");
            }
            if (res.SelfServiceFound)
            {
                SelfServiceUrlBox.Text = res.SelfServiceUrl;
                updatedParts.Add($"自助服务 {res.SelfServiceUrl}");
            }

            if (updatedParts.Count > 0)
            {
                var msg = "已自动填入：" + string.Join("；", updatedParts) + "。请确认后点击右上角「保存配置并热生效」。";
                if (res.ProtocolWarnings.Count > 0)
                    msg += "\n协议提示：" + string.Join("；", res.ProtocolWarnings);
                if (!res.SelfServiceFound)
                    msg += "\n自助服务未自动命中，可手动粘贴学校自助服务网址后再次点击探测。";
                ShowInfo(res.ProtocolWarnings.Count > 0 ? InfoBarSeverity.Warning : InfoBarSeverity.Success, "门户探测完成", msg);
            }
            else
            {
                var detail = res.AlreadyOnline
                    ? "当前已在线（未触发门户劫持跳转），建议先在网页注销后再探测，或填写已知门户 IP 后再点一次。"
                    : string.Join(" ", res.Notes);
                ShowInfo(InfoBarSeverity.Warning, "未探测到校园网门户", detail);
            }
        }
        catch (OperationCanceledException)
        {
            if (IsLoaded && !_runtime.IsStopping && ReferenceEquals(_discoverCts, cts))
                ShowInfo(InfoBarSeverity.Warning, "探测超时", "自动探测超时，请确认已连接校园网后重试。");
        }
        catch (Exception ex)
        {
            if (IsLoaded)
                ShowInfo(InfoBarSeverity.Error, "探测异常", ex.Message);
        }
        finally
        {
            if (ReferenceEquals(_discoverCts, cts))
                _discoverCts = null;
            cts.Dispose();

            if (IsLoaded)
            {
                DiscoverRing.IsActive = false;
                DiscoverRing.Visibility = Visibility.Collapsed;
                DiscoverIcon.Visibility = Visibility.Visible;
                DiscoverButtonText.Text = "自动探测门户";
                DiscoverPortalButton.IsEnabled = true;
            }
        }
    }

    private void SaveSettings_Click(object sender, RoutedEventArgs e)
    {
        var cfg = _runtime.Engine.GetConfig();
        cfg.PortalHost = PortalHostBox.Text;
        cfg.PortalPort = double.IsNaN(PortalPortBox.Value) ? 801 : (int)Math.Round(PortalPortBox.Value);
        cfg.WlanUserIP = ManualIpBox.Text;
        cfg.WlanUserMAC = ManualMacBox.Text;
        cfg.SelfServiceUrl = SelfServiceUrlBox.Text;
        cfg.IntervalSeconds = double.IsNaN(IntervalBox.Value) ? 60 : (int)Math.Round(IntervalBox.Value);
        cfg.LoginRetryCount = double.IsNaN(RetryBox.Value) ? 3 : (int)Math.Round(RetryBox.Value);
        cfg.PostLoginWaitSec = double.IsNaN(PostWaitBox.Value) ? 45 : (int)Math.Round(PostWaitBox.Value);
        cfg.PostLoginPollSec = double.IsNaN(PostPollBox.Value) ? 5 : (int)Math.Round(PostPollBox.Value);
        cfg.JsVersion = JsVersionBox.Text;
        cfg.ProbeURLs = ParseListEntries(ProbeUrlsBox.Text, ['\r', '\n']);
        cfg.HardFailPatterns = ParseListEntries(HardFailPatternsBox.Text, ['\r', '\n', ',', '，']);
        cfg.NotifyEnabled = NotifyToggle.IsOn;
        cfg.Normalize();

        try
        {
            cfg.Save(_runtime.ConfigPath);
            _runtime.Engine.Reload(cfg);
            _runtime.SelfService.UpdateBaseUrl(cfg.SelfServiceUrl);
            _runtime.Notifier.SetEnabled(cfg.NotifyEnabled);
            if (Application.Current is App app)
                app.MainWindow?.RefreshSelfServiceMenuLabel();
            LoadFields();
            _runtime.Log.Info($"已保存配置并热生效（门户 {cfg.PortalHost}:{cfg.PortalPort}，周期 {cfg.IntervalSeconds}s）。");
            ShowInfo(InfoBarSeverity.Success, "配置已保存", "新配置已写入 config.json 并实时生效。");
        }
        catch (Exception ex)
        {
            ShowInfo(InfoBarSeverity.Error, "保存失败", ex.Message);
        }
    }

    private void AutostartToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        var want = AutostartToggle.IsOn;
        var (installed, err) = _runtime.Autostart.SetEnabled(want);

        _loading = true;
        AutostartToggle.IsOn = installed;
        _loading = false;

        if (Application.Current is App app)
            app.MainWindow?.SyncAutostartMenu();

        if (!string.IsNullOrEmpty(err))
        {
            ShowInfo(InfoBarSeverity.Error, "开机自启设置失败", err);
            _runtime.Log.Warn($"开机自启设置失败：{err}");
        }
        else
        {
            ShowInfo(InfoBarSeverity.Success, installed ? "已开启开机自启" : "已关闭开机自启",
                installed ? "程序将在下次登录 Windows 时自动后台运行。" : "已从当前用户启动项移除。");
        }
    }

    private void TestNotify_Click(object sender, RoutedEventArgs e)
    {
        var ok = _runtime.Notifier.TryNotify("green", "校园网 · 测试通知",
        [
            "WinUI 3 原生 AppNotification 通知工作正常。",
            $"时间：{DateTime.Now:yyyy-MM-dd HH:mm:ss}"
        ], force: true);
        if (ok)
        {
            ShowInfo(InfoBarSeverity.Informational, "已发送测试通知", "如未看到弹窗，请检查 Windows 系统通知与专注助手设置。");
        }
        else
        {
            ShowInfo(InfoBarSeverity.Warning, "发送测试通知失败", "Windows AppNotification 注册或发送失败，请查看运行日志了解详情。");
        }
    }

    private static List<string> ParseListEntries(string? raw, char[] separators)
    {
        if (string.IsNullOrWhiteSpace(raw)) return [];
        return raw.Split(separators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Distinct(StringComparer.Ordinal)
            .ToList();
    }

    private async void ExitApp_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new ContentDialog
        {
            Title = "退出校园网自动登录？",
            Content = "退出后将停止后台断网自动重连守护，确定要完全退出吗？",
            PrimaryButtonText = "退出程序",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close
        };
        if (await ShowDialogAsync(dlg) == ContentDialogResult.Primary && Application.Current is App app)
        {
            app.MainWindow?.ExitApplication();
        }
    }

    private void ShowInfo(InfoBarSeverity severity, string title, string message)
    {
        FeedbackBar.Severity = severity;
        FeedbackBar.Title = title;
        FeedbackBar.Message = message;
        FeedbackBar.IsOpen = true;
    }
}
