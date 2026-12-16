using CampusNet.App.Services;
using CampusNet.Core.Models;
using CampusNet.Core.Services;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Foundation;
using Windows.Storage.Streams;
using Windows.System;
using Windows.UI;

namespace CampusNet.App.Pages;

public sealed partial class StatusPage : Page
{
    private readonly AppRuntime _runtime = AppRuntime.Current;
    private readonly DispatcherTimer _tickTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly DispatcherTimer _trafficTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly DispatcherTimer _portalTimer = new() { Interval = TimeSpan.FromSeconds(30) };

    private string _probedLocalIp = "";
    private bool _ipProbeStarted;
    private bool _portalFetching;
    private bool _isActive;
    private int _selfServiceReqSeq;
    private int _captchaLoadSeq;
    private int _sampling;
    private CancellationTokenSource? _selfServiceCts;
    private CancellationTokenSource? _diagCts;
    private string? _selectedSelfServiceUid; // null = 自动跟随当前在线账号
    private string _lastRenderedSelfServiceUid = "";
    private EngineState _lastObservedState = EngineState.Starting;
    private bool _isWindowVisible;
    private TrafficSnapshot? _lastTraffic;
    private DiagResult? _lastDiagResult;

    public StatusPage()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        ActualThemeChanged += (_, _) =>
        {
            if (!_isActive) return;
            RenderStatus(_runtime.Engine.GetStatus());
            RenderSparkline(_lastTraffic);
            var ssSnap = _runtime.LastSelfServiceSnapshot;
            RenderSelfService(ssSnap?.Result, ssSnap?.Uid ?? "");
            if (_lastDiagResult is not null && DiagCard.Visibility == Visibility.Visible)
                RenderDiagResult(_lastDiagResult);
        };

        _tickTimer.Tick += (_, _) =>
        {
            if (!_isActive || !_isWindowVisible)
            {
                _tickTimer.Stop();
                return;
            }
            RenderStatus(_runtime.Engine.GetStatus());
        };
        _trafficTimer.Tick += (_, _) =>
        {
            if (!_isActive || !_isWindowVisible)
            {
                _trafficTimer.Stop();
                return;
            }
            SampleAndRenderTraffic();
            UpdateLiveSessionDuration();
        };
        _portalTimer.Tick += (_, _) =>
        {
            if (!_isActive || !_isWindowVisible)
            {
                _portalTimer.Stop();
                return;
            }
            _ = RefreshPortalFlowAsync();
        };
    }

    private static Task<ContentDialogResult?> ShowDialogAsync(ContentDialog dlg)
        => Application.Current is App { MainWindow: not null } app
            ? app.MainWindow.TryShowDialogAsync(dlg)
            : Task.FromResult<ContentDialogResult?>(null);

    private CancellationTokenSource CreateLinkedTimeoutCts(TimeSpan timeout)
    {
        CancellationTokenSource cts;
        try
        {
            cts = CancellationTokenSource.CreateLinkedTokenSource(_runtime.DaemonCts.Token);
        }
        catch (ObjectDisposedException)
        {
            cts = new CancellationTokenSource();
            cts.Cancel();
            return cts;
        }
        cts.CancelAfter(timeout);
        return cts;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _isActive = true;
        _runtime.Engine.StatusChanged += OnStatusChanged;
        _runtime.PortalSessionChanged += OnPortalSessionChanged;
        _runtime.SelfServiceChanged += OnSelfServiceChanged;
        if (Application.Current is App app && app.MainWindow is not null)
        {
            _isWindowVisible = app.MainWindow.Visible;
            app.MainWindow.VisibilityChanged += OnWindowVisibilityChanged;
        }
        else
        {
            _isWindowVisible = true;
        }

        var st = _runtime.Engine.GetStatus();
        _lastObservedState = st.State;
        RenderStatus(st);
        RenderPortalSession(_runtime.LastPortalSession);
        var ssSnap = _runtime.LastSelfServiceSnapshot;
        RenderSelfService(ssSnap?.Result, ssSnap?.Uid ?? "");
        ToolTipService.SetToolTip(OpenSelfServiceBrowserBtn, $"用浏览器打开完整自助服务后台（{_runtime.GetSelfServiceDisplayHost()}）");

        if (string.IsNullOrEmpty(st.IP) && !_ipProbeStarted)
        {
            _ipProbeStarted = true;
            _ = ProbeLocalIpPassiveAsync();
        }

        if (_isWindowVisible)
        {
            SampleAndRenderTraffic();
            _trafficTimer.Start();
            _portalTimer.Start();
            _ = InitialSyncAsync();
        }
    }

    private async Task InitialSyncAsync()
    {
        if (!_isActive) return;
        var seqBefore = Volatile.Read(ref _selfServiceReqSeq);
        await RefreshPortalFlowAsync();
        if (!_isActive) return;
        if (Volatile.Read(ref _selfServiceReqSeq) == seqBefore)
        {
            await RefreshSelfServiceAsync();
        }
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _isActive = false;
        Interlocked.Increment(ref _selfServiceReqSeq);
        Interlocked.Increment(ref _captchaLoadSeq);
        _runtime.Engine.StatusChanged -= OnStatusChanged;
        _runtime.PortalSessionChanged -= OnPortalSessionChanged;
        _runtime.SelfServiceChanged -= OnSelfServiceChanged;
        if (Application.Current is App app && app.MainWindow is not null)
            app.MainWindow.VisibilityChanged -= OnWindowVisibilityChanged;
        _tickTimer.Stop();
        _trafficTimer.Stop();
        _portalTimer.Stop();
        try { _selfServiceCts?.Cancel(); _selfServiceCts?.Dispose(); _selfServiceCts = null; } catch { }
        try { _diagCts?.Cancel(); _diagCts?.Dispose(); _diagCts = null; } catch { }
    }

    private void OnWindowVisibilityChanged(object sender, WindowVisibilityChangedEventArgs args)
    {
        if (!_isActive) return;
        _isWindowVisible = args.Visible;
        if (args.Visible)
        {
            RenderStatus(_runtime.Engine.GetStatus());
            SampleAndRenderTraffic();
            if (!_trafficTimer.IsEnabled) _trafficTimer.Start();
            if (!_portalTimer.IsEnabled) _portalTimer.Start();
            var lastInfo = _runtime.LastSelfServiceResult?.Info;
            if (CaptchaPanel.Visibility != Visibility.Visible &&
                (lastInfo is null || (DateTimeOffset.Now - lastInfo.FetchedAt) > TimeSpan.FromMinutes(5)))
            {
                _ = InitialSyncAsync();
            }
            else
            {
                _ = RefreshPortalFlowAsync();
            }
        }
        else
        {
            _tickTimer.Stop();
            _trafficTimer.Stop();
            _portalTimer.Stop();
        }
    }

    private void OnStatusChanged(EngineStatus st)
    {
        if (!_isActive) return;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!_isActive) return;
            var prevState = _lastObservedState;
            _lastObservedState = st.State;
            RenderStatus(st);
            if (!_isWindowVisible) return;

            if (st.State == EngineState.Online && prevState != EngineState.Online)
            {
                if (CaptchaPanel.Visibility == Visibility.Visible)
                    _ = RefreshPortalFlowAsync();
                else
                    _ = InitialSyncAsync();
            }
            else if (st.State == EngineState.Paused && prevState != EngineState.Paused)
            {
                _ = RefreshPortalFlowAsync();
            }
        });
    }

    private void OnPortalSessionChanged(PortalSessionInfo? info)
    {
        if (!_isActive) return;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!_isActive) return;
            RenderPortalSession(info);
            RenderStatus(_runtime.Engine.GetStatus());

            if (_isWindowVisible &&
                CaptchaPanel.Visibility != Visibility.Visible &&
                _selectedSelfServiceUid is null &&
                info is { Online: true } &&
                !string.IsNullOrEmpty(info.Uid))
            {
                var portalBare = SelfServiceClient.CleanUid(info.Uid);
                var lastBare = SelfServiceClient.CleanUid(_runtime.LastSelfServiceUid);
                if (!string.IsNullOrEmpty(portalBare) &&
                    !string.Equals(portalBare, lastBare, StringComparison.OrdinalIgnoreCase))
                {
                    _ = RefreshSelfServiceAsync();
                }
            }
        });
    }

    private void OnSelfServiceChanged(SelfServiceFetchResult? res, string uid)
    {
        if (!_isActive) return;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!_isActive) return;
            var expectedAcct = _runtime.ResolveAccountForSelfService(_selectedSelfServiceUid);
            if (expectedAcct is not null &&
                !string.IsNullOrEmpty(uid) &&
                !string.Equals(SelfServiceClient.CleanUid(expectedAcct.ID), SelfServiceClient.CleanUid(uid), StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
            RenderSelfService(res, uid);
        });
    }

    private async Task ProbeLocalIpPassiveAsync()
    {
        try
        {
            using var cts = CreateLinkedTimeoutCts(TimeSpan.FromMilliseconds(2500));
            var (ip, _) = await _runtime.Resolver.ResolveAsync(cts.Token).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(ip))
            {
                _probedLocalIp = ip;
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (!_isActive) return;
                    RenderStatus(_runtime.Engine.GetStatus());
                });
            }
        }
        catch { }
    }

    private async Task RefreshPortalFlowAsync()
    {
        if (!_isActive || _portalFetching) return;
        _portalFetching = true;
        try
        {
            using var cts = CreateLinkedTimeoutCts(TimeSpan.FromSeconds(4));
            var info = await _runtime.RefreshPortalSessionAsync(cts.Token).ConfigureAwait(false);
            DispatcherQueue.TryEnqueue(() =>
            {
                if (!_isActive) return;
                RenderPortalSession(info);
                RenderStatus(_runtime.Engine.GetStatus());
            });
        }
        finally
        {
            _portalFetching = false;
        }
    }

    private async Task RefreshSelfServiceAsync(string? captchaCode = null)
    {
        if (!_isActive) return;
        var reqSeq = Interlocked.Increment(ref _selfServiceReqSeq);
        try { _selfServiceCts?.Cancel(); _selfServiceCts?.Dispose(); } catch { }
        var cts = CreateLinkedTimeoutCts(TimeSpan.FromSeconds(12));
        _selfServiceCts = cts;

        var targetUid = _selectedSelfServiceUid;
        var targetAcct = _runtime.ResolveAccountForSelfService(targetUid);
        var targetBareUid = targetAcct is null ? "" : SelfServiceClient.CleanUid(targetAcct.ID);

        DispatcherQueue.TryEnqueue(() =>
        {
            if (!_isActive || reqSeq != Volatile.Read(ref _selfServiceReqSeq)) return;
            SelfServiceBusyRing.IsActive = true;
            SelfServiceBusyRing.Visibility = Visibility.Visible;
            if (targetAcct is not null)
            {
                var prefix = string.IsNullOrEmpty(_selectedSelfServiceUid) ? "当前：" : "查看：";
                SelfServiceViewingText.Text = $"{prefix}{targetAcct.Name}（{targetAcct.ID}）";
            }

            if (!string.Equals(_lastRenderedSelfServiceUid, targetBareUid, StringComparison.OrdinalIgnoreCase))
            {
                ResetSelfServiceDisplayForAccountSwitch(targetAcct);
            }
            SelfServiceSyncText.Text = "同步中...";
        });

        try
        {
            // AppRuntime.RefreshSelfServiceAsync 在所有返回路径均通过 SelfServiceChanged 事件广播结果，避免重复渲染
            _ = await _runtime.RefreshSelfServiceAsync(targetUid, captchaCode, cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            if (!_isActive || _runtime.IsStopping || reqSeq != Volatile.Read(ref _selfServiceReqSeq)) return;
            var timeoutErr = new SelfServiceFetchResult(false, false, null, "连接自助服务系统超时，请点击刷新重试", null);
            DispatcherQueue.TryEnqueue(() =>
            {
                if (!_isActive || reqSeq != Volatile.Read(ref _selfServiceReqSeq)) return;
                RenderSelfService(timeoutErr, targetAcct?.ID ?? _runtime.LastSelfServiceUid);
            });
        }
        catch (Exception ex)
        {
            if (!_isActive || reqSeq != Volatile.Read(ref _selfServiceReqSeq)) return;
            var err = new SelfServiceFetchResult(false, false, null, $"读取自助服务失败：{ex.Message}", null);
            DispatcherQueue.TryEnqueue(() =>
            {
                if (!_isActive || reqSeq != Volatile.Read(ref _selfServiceReqSeq)) return;
                RenderSelfService(err, targetAcct?.ID ?? _runtime.LastSelfServiceUid);
            });
        }
        finally
        {
            if (reqSeq == Volatile.Read(ref _selfServiceReqSeq))
            {
                var queued = DispatcherQueue.TryEnqueue(() =>
                {
                    if (ReferenceEquals(_selfServiceCts, cts))
                        _selfServiceCts = null;
                    try { cts.Dispose(); } catch { }
                    if (!_isActive) return;
                    SelfServiceBusyRing.IsActive = false;
                    SelfServiceBusyRing.Visibility = Visibility.Collapsed;
                });
                if (!queued)
                {
                    try { cts.Dispose(); } catch { }
                }
            }
            else
            {
                try { cts.Dispose(); } catch { }
            }
        }
    }

    private async Task RefreshCaptchaImageAsync()
    {
        if (!_isActive) return;
        var reqSeq = Interlocked.Increment(ref _selfServiceReqSeq);
        try { _selfServiceCts?.Cancel(); _selfServiceCts?.Dispose(); } catch { }
        var cts = CreateLinkedTimeoutCts(TimeSpan.FromSeconds(10));
        _selfServiceCts = cts;
        var targetUid = _selectedSelfServiceUid;

        DispatcherQueue.TryEnqueue(() =>
        {
            if (!_isActive || reqSeq != Volatile.Read(ref _selfServiceReqSeq)) return;
            SelfServiceBusyRing.IsActive = true;
            SelfServiceBusyRing.Visibility = Visibility.Visible;
            SelfServiceSyncText.Text = "刷新验证码...";
        });

        try
        {
            _ = await _runtime.RefreshSelfServiceCaptchaAsync(targetUid, cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // 取消或被新请求替换时静默忽略，避免展示 "The operation was canceled."
        }
        catch (Exception ex)
        {
            if (!_isActive || reqSeq != Volatile.Read(ref _selfServiceReqSeq)) return;
            var err = new SelfServiceFetchResult(false, false, null, $"刷新验证码失败：{ex.Message}", null);
            DispatcherQueue.TryEnqueue(() =>
            {
                if (!_isActive || reqSeq != Volatile.Read(ref _selfServiceReqSeq)) return;
                RenderSelfService(err, _runtime.LastSelfServiceUid);
            });
        }
        finally
        {
            if (reqSeq == Volatile.Read(ref _selfServiceReqSeq))
            {
                var queued = DispatcherQueue.TryEnqueue(() =>
                {
                    if (ReferenceEquals(_selfServiceCts, cts))
                        _selfServiceCts = null;
                    try { cts.Dispose(); } catch { }
                    if (!_isActive) return;
                    SelfServiceBusyRing.IsActive = false;
                    SelfServiceBusyRing.Visibility = Visibility.Collapsed;
                });
                if (!queued)
                {
                    try { cts.Dispose(); } catch { }
                }
            }
            else
            {
                try { cts.Dispose(); } catch { }
            }
        }
    }

    private void ResetSelfServiceDisplayForAccountSwitch(Account? targetAcct)
    {
        var isDark = ActualTheme == ElementTheme.Dark;
        var primaryText = new SolidColorBrush(isDark ? Color.FromArgb(255, 241, 245, 249) : Color.FromArgb(255, 15, 23, 42));
        var secondaryText = new SolidColorBrush(isDark ? Color.FromArgb(255, 156, 163, 175) : Color.FromArgb(255, 100, 116, 139));

        SelfServiceBalanceText.Text = "--";
        SelfServiceBalanceText.Foreground = primaryText;
        SelfServiceStatusText.Text = "同步中";
        SelfServiceStatusText.Foreground = secondaryText;
        if (GetThemeBrush("SubtlePillBrush") is Brush pillBrush)
            SelfServiceStatusBadge.Background = pillBrush;
        SelfServiceStopReasonText.Text = targetAcct is null
            ? "正在读取自助服务信息..."
            : $"正在同步 {targetAcct.Name}（{targetAcct.ID}）的余额与在线设备...";
        SelfServicePackageText.Text = "--";
        SelfServiceLimitText.Text = "在线设备 --";
        SelfServiceLimitText.Foreground = secondaryText;
        SelfServiceErrorText.Visibility = Visibility.Collapsed;
        CaptchaPanel.Visibility = Visibility.Collapsed;
        CaptchaCodeBox.Text = "";
        OnlineDevicesPanel.Children.Clear();
        OnlineDevicesPanel.Children.Add(MakeHintText("正在获取在线设备列表..."));
    }

    private void RenderSelfService(SelfServiceFetchResult? res, string queriedUid)
    {
        var viewedAcct = _runtime.ResolveAccountForSelfService(_selectedSelfServiceUid ?? queriedUid);
        if (viewedAcct is not null)
        {
            var prefix = string.IsNullOrEmpty(_selectedSelfServiceUid) ? "当前：" : "查看：";
            SelfServiceViewingText.Text = $"{prefix}{viewedAcct.Name}（{viewedAcct.ID}）";
            _lastRenderedSelfServiceUid = SelfServiceClient.CleanUid(viewedAcct.ID);
        }
        else
        {
            SelfServiceViewingText.Text = "未配置账号";
            _lastRenderedSelfServiceUid = "";
        }

        if (res is null)
        {
            OnlineDevicesPanel.Children.Clear();
            OnlineDevicesPanel.Children.Add(MakeHintText($"正在连接校园网自助服务（{_runtime.GetSelfServiceDisplayHost()}）..."));
            return;
        }

        if (res.NeedsCaptcha)
        {
            CaptchaPanel.Visibility = Visibility.Visible;
            if (!string.IsNullOrWhiteSpace(res.ErrorMessage) &&
                !string.Equals(res.ErrorMessage, "需要输入验证码", StringComparison.Ordinal) &&
                !string.Equals(res.ErrorMessage, "请输入新验证码", StringComparison.Ordinal))
            {
                SelfServiceErrorText.Text = res.ErrorMessage;
                SelfServiceErrorText.Visibility = Visibility.Visible;
            }
            else
            {
                SelfServiceErrorText.Visibility = Visibility.Collapsed;
            }
            SelfServiceSyncText.Text = "需验证码";
            if (res.CaptchaImageBytes is { Length: > 0 })
                _ = LoadCaptchaImageAsync(res.CaptchaImageBytes);
            return;
        }

        CaptchaPanel.Visibility = Visibility.Collapsed;
        CaptchaCodeBox.Text = "";

        if (!res.Ok || res.Info is null)
        {
            SelfServiceErrorText.Text = string.IsNullOrWhiteSpace(res.ErrorMessage)
                ? "暂无法读取自助服务信息（请确认已连接校园网）"
                : res.ErrorMessage;
            SelfServiceErrorText.Visibility = Visibility.Visible;
            SelfServiceSyncText.Text = "同步失败";
            if (string.Equals(SelfServiceStatusText.Text, "同步中", StringComparison.Ordinal))
            {
                SelfServiceStatusText.Text = "读取失败";
                if (GetThemeBrush("StatusFailedBrush") is Brush failStatusBrush)
                    SelfServiceStatusText.Foreground = failStatusBrush;
                SelfServiceStopReasonText.Text = "请检查网络或配置后点击右上角重试";
            }
            if (OnlineDevicesPanel.Children.Count == 0 ||
                (OnlineDevicesPanel.Children.Count == 1 &&
                 OnlineDevicesPanel.Children[0] is TextBlock hintTb &&
                 hintTb.Text.Contains("正在", StringComparison.Ordinal)))
            {
                OnlineDevicesPanel.Children.Clear();
                OnlineDevicesPanel.Children.Add(MakeHintText("暂无在线设备数据。"));
            }
            return;
        }

        SelfServiceErrorText.Visibility = Visibility.Collapsed;
        var info = res.Info;
        SelfServiceSyncText.Text = $"{info.FetchedAt.LocalDateTime:HH:mm} 同步";
        SelfServiceBalanceText.Text = info.LeftMoney.ToString("0.00");

        var isDark = ActualTheme == ElementTheme.Dark;
        var identity = string.IsNullOrWhiteSpace(info.RealName)
            ? $"学号 {info.UserName}"
            : $"{info.RealName}（{info.UserName}）";
        if (info.IsStopped)
        {
            SelfServiceBalanceText.Foreground = GetThemeBrush("StatusFailedBrush");
            SelfServiceStatusText.Text = string.IsNullOrWhiteSpace(info.StatusText) ? "停机" : info.StatusText;
            SelfServiceStatusText.Foreground = GetThemeBrush("StatusFailedBrush");
            SelfServiceStatusBadge.Background = GetThemeBrush("StatusFailedSoftBrush");
            var reason = string.IsNullOrWhiteSpace(info.StopReason) ? "账号当前已停机，请充值或到后台处理" : info.StopReason;
            SelfServiceStopReasonText.Text = $"{identity} · {reason}";
        }
        else
        {
            SelfServiceBalanceText.Foreground = new SolidColorBrush(isDark
                ? Color.FromArgb(255, 241, 245, 249)
                : Color.FromArgb(255, 15, 23, 42));
            SelfServiceStatusText.Text = string.IsNullOrWhiteSpace(info.StatusText) ? "正常" : info.StatusText;
            SelfServiceStatusText.Foreground = GetThemeBrush("StatusOnlineBrush");
            SelfServiceStatusBadge.Background = GetThemeBrush("StatusOnlineSoftBrush");
            SelfServiceStopReasonText.Text = $"{identity} · 账号正常";
        }

        SelfServicePackageText.Text = string.IsNullOrWhiteSpace(info.PackageName) ? "标准校园网套餐" : info.PackageName;
        var atDeviceLimit = info.MaxDevices > 0 && info.OnlineDevices.Count >= info.MaxDevices;
        var limitStr = info.MaxDevices > 0
            ? (atDeviceLimit ? $"已达上限 {info.MaxDevices} 台" : $"最多 {info.MaxDevices} 台")
            : "不限台数";
        SelfServiceLimitText.Text = $"当前在线 {info.OnlineDevices.Count} 台 · {limitStr}";
        SelfServiceLimitText.Foreground = atDeviceLimit
            ? GetThemeBrush("StatusIdleBrush")
            : new SolidColorBrush(isDark ? Color.FromArgb(255, 156, 163, 175) : Color.FromArgb(255, 100, 116, 139));

        var ownerUid = !string.IsNullOrEmpty(viewedAcct?.ID)
            ? viewedAcct!.ID
            : !string.IsNullOrEmpty(info.UserName) ? info.UserName : queriedUid;
        RenderOnlineDevices(info.OnlineDevices, ownerUid);
    }

    private async Task LoadCaptchaImageAsync(byte[] bytes)
    {
        var seq = Interlocked.Increment(ref _captchaLoadSeq);
        try
        {
            using var stream = new InMemoryRandomAccessStream();
            using (var writer = new DataWriter(stream.GetOutputStreamAt(0)))
            {
                writer.WriteBytes(bytes);
                await writer.StoreAsync();
                writer.DetachStream();
            }
            if (!_isActive || seq != Volatile.Read(ref _captchaLoadSeq)) return;
            stream.Seek(0);
            var bmp = new BitmapImage();
            await bmp.SetSourceAsync(stream);
            if (!_isActive || seq != Volatile.Read(ref _captchaLoadSeq)) return;
            CaptchaImage.Source = bmp;
        }
        catch { }
    }

    private void RenderOnlineDevices(IReadOnlyList<SelfServiceDevice> devices, string ownerUid)
    {
        OnlineDevicesPanel.Children.Clear();
        if (devices.Count == 0)
        {
            OnlineDevicesPanel.Children.Add(MakeHintText("当前该账号没有在线设备。"));
            return;
        }

        var localIp = GetCurrentLocalIp();
        var isDark = ActualTheme == ElementTheme.Dark;
        var rowBg = new SolidColorBrush(isDark ? Color.FromArgb(14, 255, 255, 255) : Color.FromArgb(12, 15, 23, 42));
        var secondary = new SolidColorBrush(isDark ? Color.FromArgb(255, 156, 163, 175) : Color.FromArgb(255, 100, 116, 139));
        var accentBrush = (Brush)Application.Current.Resources["AppAccentBrush"];
        var accentSoft = (Brush)Application.Current.Resources["AppAccentSoftBrush"];
        var failBrush = GetThemeBrush("StatusFailedBrush");

        foreach (var dev in devices)
        {
            var isThisPc = !string.IsNullOrEmpty(localIp) &&
                           string.Equals(dev.Ip, localIp, StringComparison.OrdinalIgnoreCase);

            var rowGrid = new Grid { ColumnSpacing = 12 };
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var glyph = dev.TerminalType.Contains("Mobile", StringComparison.OrdinalIgnoreCase) ||
                        dev.TerminalType.Contains("Phone", StringComparison.OrdinalIgnoreCase) ||
                        dev.TerminalType.Contains("Android", StringComparison.OrdinalIgnoreCase) ||
                        dev.TerminalType.Contains("iPhone", StringComparison.OrdinalIgnoreCase)
                ? "\uE8EA"
                : "\uE7F8";

            var iconBox = new Border
            {
                Width = 32,
                Height = 32,
                CornerRadius = new CornerRadius(7),
                Background = isThisPc ? accentSoft : rowBg,
                VerticalAlignment = VerticalAlignment.Center,
                Child = new FontIcon
                {
                    Glyph = glyph,
                    FontSize = 14,
                    Foreground = isThisPc ? accentBrush : secondary
                }
            };
            rowGrid.Children.Add(iconBox);

            var titleLine = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
            var devName = !string.IsNullOrWhiteSpace(dev.HostName)
                ? dev.HostName
                : !string.IsNullOrWhiteSpace(dev.TerminalType) ? dev.TerminalType : "在线终端";
            var titleText = new TextBlock
            {
                Text = $"{devName} · {dev.Ip}",
                FontSize = 13,
                FontWeight = FontWeights.Medium,
                VerticalAlignment = VerticalAlignment.Center
            };
            Typography.SetNumeralAlignment(titleText, FontNumeralAlignment.Tabular);
            titleLine.Children.Add(titleText);

            if (isThisPc)
            {
                titleLine.Children.Add(new Border
                {
                    CornerRadius = new CornerRadius(4),
                    Padding = new Thickness(6, 1, 6, 1),
                    Background = accentSoft,
                    VerticalAlignment = VerticalAlignment.Center,
                    Child = new TextBlock
                    {
                        Text = "本机",
                        FontSize = 10.5,
                        FontWeight = FontWeights.SemiBold,
                        Foreground = accentBrush
                    }
                });
            }

            var totalKB = Math.Max(0, dev.DownFlowKB) + Math.Max(0, dev.UpFlowKB);
            var (flowVal, flowUnit) = TrafficFormatter.FormatFlowFromKB(totalKB);
            var durText = TrafficFormatter.FormatDurationSeconds(dev.UseTimeSeconds);
            var subParts = new List<string>();
            if (!string.IsNullOrWhiteSpace(dev.LoginTime)) subParts.Add($"上线 {dev.LoginTime}");
            if (!string.IsNullOrWhiteSpace(dev.Mac)) subParts.Add(dev.Mac);
            subParts.Add($"在线 {durText}");
            subParts.Add($"已用 {flowVal} {flowUnit}");

            var subText = new TextBlock
            {
                Text = string.Join(" · ", subParts),
                FontSize = 11.5,
                Foreground = secondary,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            Typography.SetNumeralAlignment(subText, FontNumeralAlignment.Tabular);

            var infoStack = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
            infoStack.Children.Add(titleLine);
            infoStack.Children.Add(subText);
            Grid.SetColumn(infoStack, 1);
            rowGrid.Children.Add(infoStack);

            var capturedDev = dev;
            var capturedIsThisPc = isThisPc;
            var capturedOwnerUid = ownerUid;
            var kickBtn = new Button
            {
                Content = "踢下线",
                FontSize = 12,
                Padding = new Thickness(11, 5, 11, 5),
                CornerRadius = new CornerRadius(6),
                Foreground = failBrush,
                VerticalAlignment = VerticalAlignment.Center
            };
            kickBtn.Click += async (_, _) => await ConfirmAndKickDeviceAsync(capturedDev, capturedIsThisPc, capturedOwnerUid, kickBtn);
            Grid.SetColumn(kickBtn, 2);
            rowGrid.Children.Add(kickBtn);

            OnlineDevicesPanel.Children.Add(new Border
            {
                Background = rowBg,
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(12, 9, 12, 9),
                Child = rowGrid
            });
        }
    }

    private async Task ConfirmAndKickDeviceAsync(SelfServiceDevice dev, bool isThisPc, string ownerUid, Button btn)
    {
        if (!_isActive) return;
        var warning = isThisPc
            ? $"设备 {dev.Ip}（{dev.Mac}）正是当前这台电脑！踢下线后将立即断开网络，且守护会在下次巡检时自动重连；如需保持断网请使用顶部「注销下线」。确定要踢掉吗？"
            : $"确定将设备 {dev.Ip}（{dev.Mac}）强制踢下线吗？";

        var dlg = new ContentDialog
        {
            Title = "确认将设备踢下线？",
            Content = warning,
            PrimaryButtonText = "确认踢下线",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close
        };
        if (await ShowDialogAsync(dlg) != ContentDialogResult.Primary || !_isActive) return;

        btn.IsEnabled = false;
        btn.Content = "处理中...";
        try
        {
            using var cts = CreateLinkedTimeoutCts(TimeSpan.FromSeconds(8));
            var targetUid = string.IsNullOrWhiteSpace(ownerUid) ? _selectedSelfServiceUid : ownerUid;
            var res = await _runtime.KickSelfServiceDeviceAsync(dev.SessionId, targetUid, cts.Token);
            if (!_isActive) return;
            if (!res.Ok)
            {
                SelfServiceErrorText.Text = $"踢设备下线失败：{res.Message}";
                SelfServiceErrorText.Visibility = Visibility.Visible;
            }
        }
        catch (OperationCanceledException)
        {
            if (!_isActive) return;
            SelfServiceErrorText.Text = "踢设备下线请求超时，请稍后刷新查看状态。";
            SelfServiceErrorText.Visibility = Visibility.Visible;
        }
        catch (Exception ex)
        {
            if (!_isActive) return;
            SelfServiceErrorText.Text = $"踢设备下线异常：{ex.Message}";
            SelfServiceErrorText.Visibility = Visibility.Visible;
        }
        finally
        {
            if (_isActive && btn.IsLoaded)
            {
                btn.IsEnabled = true;
                btn.Content = "踢下线";
            }
        }
    }

    private TextBlock MakeHintText(string text)
    {
        var isDark = ActualTheme == ElementTheme.Dark;
        return new TextBlock
        {
            Text = text,
            FontSize = 12.5,
            Foreground = new SolidColorBrush(isDark ? Color.FromArgb(255, 156, 163, 175) : Color.FromArgb(255, 100, 116, 139)),
            Margin = new Thickness(2, 4, 2, 4)
        };
    }

    private string GetCurrentLocalIp()
    {
        var st = _runtime.Engine.GetStatus();
        if (!string.IsNullOrEmpty(st.IP)) return st.IP;
        if (!string.IsNullOrEmpty(_runtime.LastPortalSession?.IPv4)) return _runtime.LastPortalSession!.IPv4;
        return _probedLocalIp;
    }

    private void RenderPortalSession(PortalSessionInfo? info)
    {
        if (info is null || !info.Online)
        {
            FlowValueText.Text = "--";
            FlowUnitText.Text = "GB";
            PortalTimeText.Text = "未连接校园网";
            PortalSessionTimeText.Text = "--";
            PortalSyncText.Text = info is null ? "未同步" : "离线";
            return;
        }

        var (val, unit) = TrafficFormatter.FormatFlowFromKB(info.UsedFlowKB);
        FlowValueText.Text = val;
        FlowUnitText.Text = unit;
        PortalTimeText.Text = TrafficFormatter.FormatDurationMinutes(info.UsedTimeMinutes);
        UpdateLiveSessionDuration();
        PortalSyncText.Text = $"{info.FetchedAt.LocalDateTime:HH:mm} 同步";
    }

    private void UpdateLiveSessionDuration()
    {
        var ps = _runtime.LastPortalSession;
        if (ps is null || !ps.Online) return;
        var elapsedSec = (long)Math.Max(0, (DateTimeOffset.Now - ps.FetchedAt).TotalSeconds);
        PortalSessionTimeText.Text = TrafficFormatter.FormatDurationSeconds(ps.SessionDurationSec + elapsedSec);
    }

    private void SampleAndRenderTraffic()
    {
        if (!_isActive || Interlocked.CompareExchange(ref _sampling, 1, 0) != 0)
            return;

        var preferredIp = GetCurrentLocalIp();
        _ = Task.Run(() =>
        {
            try
            {
                if (_runtime.IsStopping) return;
                var snap = _runtime.TrafficMonitor.Sample(preferredIp);
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (!_isActive) return;
                    ApplyTrafficSnapshot(snap);
                });
            }
            catch { }
            finally
            {
                Interlocked.Exchange(ref _sampling, 0);
            }
        });
    }

    private void ApplyTrafficSnapshot(TrafficSnapshot snap)
    {
        _lastTraffic = snap;

        var (downVal, downUnit) = TrafficFormatter.FormatSpeed(snap.DownloadBps);
        DownSpeedValueText.Text = downVal;
        DownSpeedUnitText.Text = downUnit;

        var (upVal, upUnit) = TrafficFormatter.FormatSpeed(snap.UploadBps);
        UpSpeedValueText.Text = upVal;
        UpSpeedUnitText.Text = upUnit;

        var sessionTotal = snap.SessionDownloadBytes + snap.SessionUploadBytes;
        AdapterMetaText.Text = $"{snap.AdapterName} · 本次 {TrafficFormatter.FormatBytes(sessionTotal)}";

        RenderSparkline(snap);
    }

    private void SparklineCanvas_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        RenderSparkline(_lastTraffic);
    }

    private void RenderSparkline(TrafficSnapshot? snap)
    {
        var width = SparklineCanvas.ActualWidth;
        var height = SparklineCanvas.ActualHeight;
        if (snap is null || width < 20 || height < 12) return;

        var history = snap.History;
        if (history.Count == 0) return;

        double maxPeak = 0;
        for (var i = 0; i < history.Count; i++)
        {
            if (history[i].DownloadBps > maxPeak) maxPeak = history[i].DownloadBps;
            if (history[i].UploadBps > maxPeak) maxPeak = history[i].UploadBps;
        }
        PeakSpeedText.Text = $"峰值 {TrafficFormatter.FormatSpeedCompact(maxPeak)}";

        var scaleMax = Math.Max(maxPeak * 1.18, 64 * 1024);
        const double topPad = 5.0;
        const double bottomPad = 3.0;
        var usableH = Math.Max(4.0, height - topPad - bottomPad);
        var baselineY = height - bottomPad;

        const int slots = 48;
        var count = history.Count;
        var startSlot = Math.Max(0, slots - count);

        var downPoints = new PointCollection();
        var upPoints = new PointCollection();
        var areaPoints = new PointCollection();

        double firstX = 0, lastX = 0, lastDownY = baselineY;
        for (var i = 0; i < count; i++)
        {
            var slot = startSlot + i;
            var x = slots > 1 ? slot * width / (slots - 1) : width;
            var downY = baselineY - Math.Clamp(history[i].DownloadBps / scaleMax, 0.0, 1.0) * usableH;
            var upY = baselineY - Math.Clamp(history[i].UploadBps / scaleMax, 0.0, 1.0) * usableH;

            if (i == 0) firstX = x;
            lastX = x;
            lastDownY = downY;

            downPoints.Add(new Point(x, downY));
            upPoints.Add(new Point(x, upY));
            areaPoints.Add(new Point(x, downY));
        }

        if (count == 1)
        {
            var leftX = Math.Max(0, lastX - width / (slots - 1));
            firstX = leftX;
            downPoints.Insert(0, new Point(leftX, lastDownY));
            upPoints.Insert(0, new Point(leftX, baselineY));
            areaPoints.Insert(0, new Point(leftX, lastDownY));
        }

        areaPoints.Add(new Point(lastX, baselineY));
        areaPoints.Add(new Point(firstX, baselineY));

        DownSpeedLine.Points = downPoints;
        UpSpeedLine.Points = upPoints;
        DownAreaPolygon.Points = areaPoints;
        DownAreaPolygon.Fill = BuildAreaGradient();

        Canvas.SetLeft(DownTipHalo, lastX - 5);
        Canvas.SetTop(DownTipHalo, lastDownY - 5);
        DownTipHalo.Visibility = Visibility.Visible;

        Canvas.SetLeft(DownTipDot, lastX - 2.5);
        Canvas.SetTop(DownTipDot, lastDownY - 2.5);
        DownTipDot.Visibility = Visibility.Visible;
    }

    private Brush BuildAreaGradient()
    {
        var baseColor = ActualTheme == ElementTheme.Dark
            ? Color.FromArgb(255, 74, 222, 128)
            : Color.FromArgb(255, 21, 128, 61);
        if (GetThemeBrush("StatusOnlineBrush") is SolidColorBrush sb)
            baseColor = sb.Color;

        var grad = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(0, 1)
        };
        grad.GradientStops.Add(new GradientStop { Color = Color.FromArgb(52, baseColor.R, baseColor.G, baseColor.B), Offset = 0.0 });
        grad.GradientStops.Add(new GradientStop { Color = Color.FromArgb(14, baseColor.R, baseColor.G, baseColor.B), Offset = 0.65 });
        grad.GradientStops.Add(new GradientStop { Color = Color.FromArgb(0, baseColor.R, baseColor.G, baseColor.B), Offset = 1.0 });
        return grad;
    }

    private Brush? GetThemeBrush(string key)
    {
        var themeKey = ActualTheme == ElementTheme.Dark ? "Default" : "Light";
        if (Application.Current.Resources.ThemeDictionaries.TryGetValue(themeKey, out var tdObj) &&
            tdObj is ResourceDictionary td &&
            td.TryGetValue(key, out var val) &&
            val is Brush themedBrush)
        {
            return themedBrush;
        }
        return Application.Current.Resources.TryGetValue(key, out var fallback) ? fallback as Brush : null;
    }

    private void RenderStatus(EngineStatus st)
    {
        StateTitleText.Text = st.State switch
        {
            EngineState.Online => "校园网在线",
            EngineState.Reconnecting => "正在重连校园网",
            EngineState.NotOnCampus => "未连接校园网",
            EngineState.Failed => "账号登录失败",
            EngineState.Paused => "已手动下线",
            _ => "正在启动守护"
        };

        var (fgKey, bgKey, glowKey, glyph) = st.State switch
        {
            EngineState.Online => ("StatusOnlineBrush", "StatusOnlineSoftBrush", "StatusOnlineGlowBrush", "\uE73E"),
            EngineState.Reconnecting => ("StatusReconnectingBrush", "StatusReconnectingSoftBrush", "StatusReconnectingGlowBrush", "\uE895"),
            EngineState.Failed => ("StatusFailedBrush", "StatusFailedSoftBrush", "StatusFailedGlowBrush", "\uEA39"),
            EngineState.Paused => ("StatusIdleBrush", "StatusIdleSoftBrush", "StatusIdleGlowBrush", "\uF3B1"),
            _ => ("StatusIdleBrush", "StatusIdleSoftBrush", "StatusIdleGlowBrush", "\uE7BA")
        };

        StateIcon.Glyph = glyph;
        if (GetThemeBrush(fgKey) is Brush fgBrush)
        {
            StateIcon.Foreground = fgBrush;
            PulsePillDot.Fill = fgBrush;
        }
        if (GetThemeBrush(bgKey) is Brush bgBrush)
            StateBadgeBg.Background = bgBrush;
        if (GetThemeBrush(glowKey) is Brush glowBrush)
            StateBadgeOuter.Background = glowBrush;

        var isReconnecting = st.State == EngineState.Reconnecting;
        BusyRing.IsActive = isReconnecting;
        BusyRing.Visibility = isReconnecting ? Visibility.Visible : Visibility.Collapsed;

        CheckNowText.Text = st.State == EngineState.Paused ? "恢复守护并登录" : "立即检测并登录";
        LogoutButton.IsEnabled = st.State != EngineState.Paused && !isReconnecting;

        PulsePillText.Text = st.State switch
        {
            EngineState.Online => $"每 {st.Interval}s 自动巡检",
            EngineState.Reconnecting => "认证中",
            EngineState.Failed when st.CooldownSec > 0 => $"冷却 {st.CooldownSec}s",
            EngineState.Failed => "需要处理",
            EngineState.Paused => "守护已暂停",
            EngineState.NotOnCampus => "等待接入校园网",
            _ => "守护初始化"
        };

        var portalSession = _runtime.LastPortalSession;
        var hasPortalUid = portalSession is { Online: true } && !string.IsNullOrEmpty(portalSession.Uid);

        var parts = new List<string>();
        if (st.LastCheck.HasValue)
            parts.Add($"上次检测 {st.LastCheck.Value.LocalDateTime:HH:mm:ss}");
        if (st.State == EngineState.Paused)
            parts.Add("已主动注销，不会自动重登；点击「恢复守护并登录」或切换账号即可恢复");
        else if (st.State == EngineState.Online && string.IsNullOrEmpty(st.Account))
            parts.Add("既有在线会话守护中，掉线或唤醒后将自动接管");
        else if (st.State == EngineState.Online)
            parts.Add("联网秒登与断线重连守护运行中");
        if (st.CooldownSec > 0)
        {
            parts.Add($"冷却倒计时 {st.CooldownSec} 秒");
            if (_isActive && _isWindowVisible && !_tickTimer.IsEnabled)
                _tickTimer.Start();
            else if ((!_isActive || !_isWindowVisible) && _tickTimer.IsEnabled)
                _tickTimer.Stop();
        }
        else if (_tickTimer.IsEnabled)
        {
            _tickTimer.Stop();
        }
        StateSubtitleText.Text = parts.Count > 0 ? string.Join(" · ", parts) : "等待首次网络检测...";

        var isDark = ActualTheme == ElementTheme.Dark;
        var primaryBrush = new SolidColorBrush(isDark ? Color.FromArgb(255, 241, 245, 249) : Color.FromArgb(255, 15, 23, 42));
        var secondaryBrush = new SolidColorBrush(isDark ? Color.FromArgb(255, 156, 163, 175) : Color.FromArgb(255, 100, 116, 139));
        if (st.State == EngineState.Online && hasPortalUid)
        {
            var (display, _) = _runtime.ResolveAccountByUid(portalSession!.Uid);
            AccountValueText.Text = display;
            AccountValueText.Foreground = primaryBrush;
        }
        else if (!string.IsNullOrEmpty(st.Account))
        {
            AccountValueText.Text = st.AccountText;
            AccountValueText.Foreground = primaryBrush;
        }
        else if (st.State == EngineState.Online)
        {
            AccountValueText.Text = "既有会话（免重登）";
            AccountValueText.Foreground = secondaryBrush;
        }
        else if (st.State == EngineState.Paused)
        {
            AccountValueText.Text = "已手动下线";
            AccountValueText.Foreground = secondaryBrush;
        }
        else
        {
            AccountValueText.Text = st.State == EngineState.Starting ? "等待检测" : "未登录";
            AccountValueText.Foreground = secondaryBrush;
        }

        var localIp = GetCurrentLocalIp();
        IpValueText.Text = string.IsNullOrEmpty(localIp) ? "自动探测" : localIp;
        PortalValueText.Text = string.IsNullOrEmpty(st.Portal) ? "未配置（请先到常规设置填写）" : st.Portal;
        MetaValueText.Text = $"{st.Accounts} 个账号 · 每 {st.Interval} 秒巡检 + 联网秒登";

        if (st.LastAttempts.Count > 0)
        {
            AttemptsInfoBar.Message = string.Join("\n", st.LastAttempts.Select(a => $"· {a.Name}（{a.Full}）：{a.Reason}"));
            AttemptsInfoBar.IsOpen = true;
        }
        else
        {
            AttemptsInfoBar.IsOpen = false;
        }
    }

    private void SwitchAccountFlyout_Opening(object sender, object e)
    {
        SwitchAccountFlyout.Items.Clear();
        var (accts, _) = _runtime.Store.Load();
        if (accts.Count == 0)
        {
            SwitchAccountFlyout.Items.Add(new MenuFlyoutItem { Text = "尚未配置任何账号", IsEnabled = false });
            return;
        }

        var activeUid = _runtime.GetActiveAccountUid();
        for (var i = 0; i < accts.Count; i++)
        {
            var index = i;
            var a = accts[i];
            var isCurrent = _runtime.IsSameAccount(a, activeUid);
            var role = index == 0 ? "主账号" : $"备选{index}";
            var item = new MenuFlyoutItem
            {
                Text = isCurrent ? $"✓ {a.Name}（{a.ID} · 当前）" : $"{a.Name}（{a.ID} · {role}）",
                Icon = new FontIcon { Glyph = isCurrent ? "\uE73E" : "\uE8AB" }
            };
            var expectedFull = a.Full;
            item.Click += (_, _) => _runtime.RequestSwitchAccount(index, expectedFull);
            SwitchAccountFlyout.Items.Add(item);
        }
    }

    private void SelfServiceAccountFlyout_Opening(object sender, object e)
    {
        SelfServiceAccountFlyout.Items.Clear();
        var autoItem = new MenuFlyoutItem
        {
            Text = string.IsNullOrEmpty(_selectedSelfServiceUid) ? "✓ 自动跟随当前在线账号" : "自动跟随当前在线账号"
        };
        autoItem.Click += (_, _) =>
        {
            _selectedSelfServiceUid = null;
            _ = RefreshSelfServiceAsync();
        };
        SelfServiceAccountFlyout.Items.Add(autoItem);
        SelfServiceAccountFlyout.Items.Add(new MenuFlyoutSeparator());

        var (accts, _) = _runtime.Store.Load();
        for (var i = 0; i < accts.Count; i++)
        {
            var a = accts[i];
            var role = i == 0 ? "主账号" : $"备选{i}";
            var selected = string.Equals(_selectedSelfServiceUid, a.ID, StringComparison.OrdinalIgnoreCase);
            var item = new MenuFlyoutItem
            {
                Text = selected ? $"✓ {a.Name}（{a.ID} · {role}）" : $"{a.Name}（{a.ID} · {role}）"
            };
            var capturedId = a.ID;
            item.Click += (_, _) =>
            {
                _selectedSelfServiceUid = capturedId;
                _ = RefreshSelfServiceAsync();
            };
            SelfServiceAccountFlyout.Items.Add(item);
        }
    }

    private void CheckNow_Click(object sender, RoutedEventArgs e)
    {
        _runtime.Engine.Kick(false);
        _ = RefreshPortalFlowAsync();
    }

    private void ForceLogin_Click(object sender, RoutedEventArgs e) => _runtime.Engine.Kick(true);

    private void Logout_Click(object sender, RoutedEventArgs e)
    {
        if (Application.Current is App app && app.MainWindow is not null)
            _ = app.MainWindow.ConfirmAndLogoutAsync();
        else
            _runtime.Engine.RequestLogoutAndPause();
    }

    private void CloseDiag_Click(object sender, RoutedEventArgs e) => DiagCard.Visibility = Visibility.Collapsed;
    private void RefreshFlow_Click(object sender, RoutedEventArgs e) => _ = RefreshPortalFlowAsync();
    private void RefreshSelfService_Click(object sender, RoutedEventArgs e) => _ = RefreshSelfServiceAsync();
    private void OpenSelfServiceBrowser_Click(object sender, RoutedEventArgs e) => _runtime.OpenSelfServiceInBrowser();

    private void RefreshCaptcha_Click(object sender, RoutedEventArgs e) => _ = RefreshCaptchaImageAsync();

    private void CaptchaCodeBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter)
        {
            e.Handled = true;
            SubmitCaptcha_Click(sender, e);
        }
    }

    private void SubmitCaptcha_Click(object sender, RoutedEventArgs e)
    {
        var code = CaptchaCodeBox.Text.Trim();
        if (string.IsNullOrEmpty(code)) return;
        _ = RefreshSelfServiceAsync(code);
    }

    private async void RunDiag_Click(object sender, RoutedEventArgs e)
    {
        if (!_isActive) return;
        try { _diagCts?.Cancel(); _diagCts?.Dispose(); } catch { }
        var cts = CreateLinkedTimeoutCts(TimeSpan.FromSeconds(15));
        _diagCts = cts;

        DiagButton.IsEnabled = false;
        DiagCard.Visibility = Visibility.Visible;
        DiagItemsPanel.Children.Clear();
        DiagItemsPanel.Children.Add(MakeHintText("正在探测网络与认证门户（只读，不发送登录请求）..."));

        try
        {
            var res = await _runtime.Engine.RunDiagAsync(cts.Token);
            if (!_isActive || !ReferenceEquals(_diagCts, cts)) return;
            _lastDiagResult = res;
            RenderDiagResult(res);
        }
        catch (OperationCanceledException)
        {
            if (!_isActive || _runtime.IsStopping || !ReferenceEquals(_diagCts, cts)) return;
            _lastDiagResult = null;
            DiagItemsPanel.Children.Clear();
            AddDiagRow(false, "诊断超时", "只读诊断超时，请稍后重试");
        }
        catch (Exception ex)
        {
            if (!_isActive || !ReferenceEquals(_diagCts, cts)) return;
            _lastDiagResult = null;
            DiagItemsPanel.Children.Clear();
            AddDiagRow(false, "诊断异常", ex.Message);
        }
        finally
        {
            if (ReferenceEquals(_diagCts, cts))
                _diagCts = null;
            cts.Dispose();
            if (_isActive)
                DiagButton.IsEnabled = true;
        }
    }

    private void RenderDiagResult(DiagResult res)
    {
        DiagItemsPanel.Children.Clear();
        foreach (var p in res.ProbeResults)
        {
            AddDiagRow(p.Online, $"外网探测 {p.Url}", p.Reason);
        }
        AddDiagRow(res.PortalOK, "认证门户 TCP 连通性", res.PortalOK ? "门户可达" : "门户不可达（不在校园网或地址未配）");
        AddDiagRow(res.Accounts > 0, "已加载账号数", $"{res.Accounts} 个可用账号");
        if (res.SelfCheck.Count == 0)
        {
            AddDiagRow(true, "门户协议自检 (loadConfig)", "login_method=1, en_md5=0, account_prefix=0 全部兼容");
        }
        else
        {
            foreach (var issue in res.SelfCheck)
                AddDiagRow(false, "门户协议自检告警", issue);
        }
    }

    private void AddDiagRow(bool ok, string label, string detail)
    {
        var row = new Grid { ColumnSpacing = 12 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var fgKey = ok ? "StatusOnlineBrush" : "StatusFailedBrush";
        var bgKey = ok ? "StatusOnlineSoftBrush" : "StatusFailedSoftBrush";
        var badge = new Border
        {
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(9, 2, 9, 2),
            VerticalAlignment = VerticalAlignment.Center,
            Background = GetThemeBrush(bgKey),
            Child = new TextBlock
            {
                Text = ok ? "正常" : "异常",
                FontSize = 11.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = GetThemeBrush(fgKey)
            }
        };

        var text = new TextBlock
        {
            Text = $"{label}：{detail}",
            FontSize = 13,
            LineHeight = 20,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center
        };
        Typography.SetNumeralAlignment(text, FontNumeralAlignment.Tabular);
        Grid.SetColumn(text, 1);
        row.Children.Add(badge);
        row.Children.Add(text);
        DiagItemsPanel.Children.Add(row);
    }
}
