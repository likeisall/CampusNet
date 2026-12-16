using CampusNet.App.Helpers;
using CampusNet.App.Pages;
using CampusNet.App.Services;
using CampusNet.Core.Models;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.UI.ViewManagement;

namespace CampusNet.App;

public sealed partial class MainWindow : Window
{
    private readonly AppRuntime _runtime;
    private readonly UISettings _uiSettings = new();
    private readonly string _iconDir;
    private bool _allowClose;
    private bool _trayInitialized;
    private bool _trayInitCompleted;
    private bool _trayAvailable;
    private bool _exiting;
    private bool _revertingNav;
    private bool _navigating;
    private bool _dialogOpen;
    private bool _pendingLogoutConfirm;
    private string _currentNavTag = "status";
    private string _currentTrayIconFile = "";
    private string _lastTrayMenuActiveUid = "";
    private long _lastTrayAccountsTick;

    private MenuFlyoutItem? _trayStatusItem;
    private MenuFlyoutItem? _trayCheckItem;
    private MenuFlyoutSubItem? _traySwitchSubItem;
    private MenuFlyoutItem? _trayLogoutItem;
    private MenuFlyoutItem? _traySelfServiceItem;
    private ToggleMenuFlyoutItem? _trayAutostartItem;

    public MainWindow(AppRuntime runtime)
    {
        _runtime = runtime;
        _iconDir = Path.Combine(AppContext.BaseDirectory, "Assets", "icons");
        InitializeComponent();
        VersionBadgeText.Text = AppRuntime.ShortVersion;

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);

        var initialCfg = _runtime.Engine.GetConfig();
        // 首帧展示前就应用主题与 DWM 深浅标题栏，杜绝闪白壳或变色
        ApplyAppearance(initialCfg);

        var appWindow = WindowHelper.GetAppWindow(this);
        var appIconPath = Path.Combine(_iconDir, "app.ico");
        if (File.Exists(appIconPath))
        {
            appWindow.SetIcon(appIconPath);
            TitleBarIcon.Source = new BitmapImage(new Uri(appIconPath));
        }
        WindowHelper.ApplyInitialBounds(this, initialCfg, 960, 720);

        appWindow.Closing += OnAppWindowClosing;

        TrayIcon.LeftClickCommand = new RelayCommand(ShowFromTray);
        TrayIcon.DoubleClickCommand = new RelayCommand(ShowFromTray);

        StartShowSignalWatcher();

        _runtime.Engine.StatusChanged += OnEngineStatusChanged;
        _runtime.PortalSessionChanged += OnPortalSessionChanged;
        _runtime.Notifier.NotificationClicked += OnNotificationClicked;
        _uiSettings.ColorValuesChanged += OnSystemColorValuesChanged;

        UpdateStatusVisuals(_runtime.Engine.GetStatus());
        RefreshSelfServiceMenuLabel();
        ContentFrame.Navigate(typeof(StatusPage), null, new SuppressNavigationTransitionInfo());

        // 把托盘菜单与图标初始化挪到首帧绘制之后，主窗口秒开零白屏阻塞
        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, InitializeTrayDeferred);
    }

    public void ApplyAppearance(AppConfig cfg)
    {
        ThemeManager.Apply(this, RootGrid, cfg);
    }

    private void InitializeTrayDeferred()
    {
        if (_trayInitialized || _allowClose || _exiting) return;
        _trayInitialized = true;

        try
        {
            BuildTrayMenu();
            try
            {
                TrayIcon.ForceCreate(enablesEfficiencyMode: false);
                _trayAvailable = true;
                _runtime.Log.Ok("托盘图标就绪。");
            }
            catch (Exception ex)
            {
                _trayAvailable = false;
                _runtime.Log.Warn($"初始化托盘图标失败：{ex.Message}");
            }

            SyncAutostartMenu();
            RefreshTrayAccountsMenu(forceReload: true);
            UpdateStatusVisuals(_runtime.Engine.GetStatus());
        }
        catch (Exception ex)
        {
            _trayAvailable = false;
            _runtime.Log.Warn($"构建托盘菜单失败：{ex.Message}");
        }
        finally
        {
            _trayInitCompleted = true;
        }

        if (!_trayAvailable && _runtime.StartInBackground && !_exiting)
        {
            _runtime.Log.Warn("后台启动时托盘不可用，已自动显示主窗口。");
            ShowFromTray();
        }
    }

    private void BuildTrayMenu()
    {
        var menu = new MenuFlyout();
        _trayStatusItem = new MenuFlyoutItem { Text = "状态：启动中", IsEnabled = false };
        menu.Items.Add(_trayStatusItem);
        menu.Items.Add(new MenuFlyoutSeparator());

        _trayCheckItem = new MenuFlyoutItem { Text = "立即检测并登录", Icon = new FontIcon { Glyph = "\uE72C" } };
        _trayCheckItem.Click += TrayCheckNow_Click;
        menu.Items.Add(_trayCheckItem);

        var forceItem = new MenuFlyoutItem { Text = "强制重新登录", Icon = new FontIcon { Glyph = "\uE777" } };
        forceItem.Click += TrayForceLogin_Click;
        menu.Items.Add(forceItem);

        _traySwitchSubItem = new MenuFlyoutSubItem { Text = "切换账号", Icon = new FontIcon { Glyph = "\uE8AB" } };
        menu.Items.Add(_traySwitchSubItem);

        _trayLogoutItem = new MenuFlyoutItem { Text = "注销下线（暂停自动重登）", Icon = new FontIcon { Glyph = "\uF3B1" } };
        _trayLogoutItem.Click += TrayLogout_Click;
        menu.Items.Add(_trayLogoutItem);
        menu.Items.Add(new MenuFlyoutSeparator());

        _traySelfServiceItem = new MenuFlyoutItem { Text = $"打开自助服务 ({_runtime.GetSelfServiceDisplayHost()})", Icon = new FontIcon { Glyph = "\uE774" } };
        _traySelfServiceItem.Click += (_, _) => _runtime.OpenSelfServiceInBrowser();
        menu.Items.Add(_traySelfServiceItem);

        var openItem = new MenuFlyoutItem { Text = "打开主窗口", Icon = new FontIcon { Glyph = "\uE8A7" } };
        openItem.Click += TrayOpenWindow_Click;
        menu.Items.Add(openItem);

        _trayAutostartItem = new ToggleMenuFlyoutItem { Text = "开机自启" };
        _trayAutostartItem.Click += TrayAutostart_Click;
        menu.Items.Add(_trayAutostartItem);
        menu.Items.Add(new MenuFlyoutSeparator());

        var exitItem = new MenuFlyoutItem { Text = "退出程序", Icon = new FontIcon { Glyph = "\uE7E8" } };
        exitItem.Click += TrayExit_Click;
        menu.Items.Add(exitItem);

        try
        {
            TrayIcon.ContextMenuMode = H.NotifyIcon.ContextMenuMode.SecondWindow;
            TrayIcon.ContextFlyout = menu;
        }
        catch (Exception ex)
        {
            var reason = ex.Message.Replace("\r", " ").Replace("\n", " ").Trim();
            _runtime.Log.Warn($"Fluent 二级窗口托盘菜单初始化受限，已自动回退为 PopupMenu：{reason}");
            TrayIcon.ContextMenuMode = H.NotifyIcon.ContextMenuMode.PopupMenu;
            TrayIcon.ContextFlyout = menu;
        }
    }

    public void RefreshTrayAccountsMenu(bool forceReload = true)
    {
        if (_traySwitchSubItem is null || _exiting) return;

        var activeUid = _runtime.GetActiveAccountUid();
        var nowTick = Environment.TickCount64;
        if (!forceReload &&
            string.Equals(activeUid, _lastTrayMenuActiveUid, StringComparison.OrdinalIgnoreCase) &&
            (nowTick - _lastTrayAccountsTick) < 3000)
        {
            return;
        }
        _lastTrayMenuActiveUid = activeUid;
        _lastTrayAccountsTick = nowTick;

        _traySwitchSubItem.Items.Clear();

        var (accts, _) = _runtime.Store.Load();
        if (accts.Count == 0)
        {
            _traySwitchSubItem.Items.Add(new MenuFlyoutItem { Text = "尚未配置账号", IsEnabled = false });
            return;
        }

        for (var i = 0; i < accts.Count; i++)
        {
            var index = i;
            var a = accts[i];
            var expectedFull = a.Full;
            var isCurrent = _runtime.IsSameAccount(a, activeUid);
            var role = index == 0 ? "主账号" : $"备选{index}";
            var label = isCurrent ? $"✓ {a.Name}（{a.ID} · 当前）" : $"{a.Name}（{a.ID} · {role}）";
            var item = new MenuFlyoutItem { Text = label };
            item.Click += (_, _) => _runtime.RequestSwitchAccount(index, expectedFull);
            _traySwitchSubItem.Items.Add(item);
        }
    }

    public async Task<ContentDialogResult?> TryShowDialogAsync(ContentDialog dialog)
    {
        if (_exiting || _dialogOpen || RootGrid.XamlRoot is null)
            return null;

        _dialogOpen = true;
        try
        {
            dialog.XamlRoot = RootGrid.XamlRoot;
            return await dialog.ShowAsync();
        }
        catch (Exception ex)
        {
            _runtime.Log.Warn($"打开弹窗失败：{ex.Message}");
            return null;
        }
        finally
        {
            _dialogOpen = false;
        }
    }

    public async Task ConfirmAndLogoutAsync()
    {
        if (_exiting) return;
        if (RootGrid.XamlRoot is null)
        {
            if (!_pendingLogoutConfirm)
            {
                _pendingLogoutConfirm = true;
                RootGrid.Loaded += OnRootGridLoadedForLogout;
            }
            return;
        }

        var dlg = new ContentDialog
        {
            Title = "确认注销校园网并暂停守护？",
            Content = "注销后当前设备将立即断开校园网，并暂停后台自动重登；需要上网时点击「恢复守护并登录」或切换账号即可恢复。",
            PrimaryButtonText = "确认注销",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close
        };
        if (await TryShowDialogAsync(dlg) == ContentDialogResult.Primary && !_exiting)
        {
            _runtime.Engine.RequestLogoutAndPause();
        }
    }

    private void OnRootGridLoadedForLogout(object sender, RoutedEventArgs e)
    {
        RootGrid.Loaded -= OnRootGridLoadedForLogout;
        _pendingLogoutConfirm = false;
        if (!_exiting)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (!_exiting) _ = ConfirmAndLogoutAsync();
            });
        }
    }

    private void PersistWindowBounds()
    {
        try
        {
            var cfg = _runtime.Engine.GetConfig();
            if (WindowHelper.TryCaptureBounds(this, cfg))
            {
                cfg.Save(_runtime.ConfigPath);
                _runtime.Engine.UpdateUiConfig(cfg);
            }
        }
        catch { }
    }

    private void StartShowSignalWatcher()
    {
        var signal = _runtime.ShowSettingsSignal;
        if (signal is null) return;

        _ = Task.Run(() =>
        {
            try
            {
                var handles = new WaitHandle[] { signal, _runtime.DaemonCts.Token.WaitHandle };
                while (!_runtime.IsStopping && !_runtime.DaemonCts.IsCancellationRequested)
                {
                    int idx;
                    try
                    {
                        idx = WaitHandle.WaitAny(handles);
                    }
                    catch (ObjectDisposedException)
                    {
                        break;
                    }
                    catch (AbandonedMutexException)
                    {
                        break;
                    }

                    if (idx == 0)
                    {
                        DispatcherQueue.TryEnqueue(() =>
                        {
                            if (!_exiting) ShowFromTray();
                        });
                    }
                    else
                    {
                        break;
                    }
                }
            }
            catch (ObjectDisposedException) { }
        });
    }

    public void ShowInitial()
    {
        WindowHelper.ShowInitial(this);
    }

    public void ShowFromTray()
    {
        if (_exiting) return;
        SyncAutostartMenu();
        RefreshTrayAccountsMenu(forceReload: true);
        ApplyAppearance(_runtime.Engine.GetConfig());
        WindowHelper.ShowAndFocus(this);
    }

    public void HideToTray()
    {
        PersistWindowBounds();
        WindowHelper.GetAppWindow(this).Hide();
    }

    public void ExitApplication(bool fromClosing = false)
    {
        if (_exiting) return;
        _exiting = true;
        _allowClose = true;

        // 立即释放单实例互斥体，避免 800ms 退出看门狗窗口内再次启动被静默吞掉
        _runtime.ReleaseSingleInstance();

        PersistWindowBounds();
        RootGrid.Loaded -= OnRootGridLoadedForLogout;
        _runtime.Engine.StatusChanged -= OnEngineStatusChanged;
        _runtime.PortalSessionChanged -= OnPortalSessionChanged;
        _runtime.Notifier.NotificationClicked -= OnNotificationClicked;
        _uiSettings.ColorValuesChanged -= OnSystemColorValuesChanged;

        try { TrayIcon.Dispose(); } catch { }
        _runtime.StopDaemon();
        if (!fromClosing)
        {
            try { Close(); } catch { }
        }
        try { Application.Current.Exit(); } catch { }

        // 兜底：若 WinUI/WinRT COM 清理卡住，800ms 后强制结束进程
        _ = Task.Run(async () =>
        {
            await Task.Delay(800).ConfigureAwait(false);
            Environment.Exit(0);
        });
    }

    private void OnAppWindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (_allowClose) return;

        if (!_trayInitCompleted)
        {
            args.Cancel = true;
            InitializeTrayDeferred();
            if (_trayAvailable)
            {
                HideToTray();
            }
            else
            {
                ExitApplication(fromClosing: false);
            }
            return;
        }

        if (_trayAvailable)
        {
            args.Cancel = true;
            HideToTray();
        }
        else
        {
            ExitApplication(fromClosing: true);
        }
    }

    private void OnNotificationClicked()
    {
        if (_exiting) return;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!_exiting) ShowFromTray();
        });
    }

    private void OnSystemColorValuesChanged(UISettings sender, object args)
    {
        if (_exiting) return;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_exiting) return;
            ApplyAppearance(_runtime.Engine.GetConfig());
            UpdateStatusVisuals(_runtime.Engine.GetStatus());
        });
    }

    private void OnEngineStatusChanged(EngineStatus st)
    {
        if (_exiting) return;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!_exiting) UpdateStatusVisuals(st);
        });
    }

    private void OnPortalSessionChanged(PortalSessionInfo? _)
    {
        if (_exiting) return;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!_exiting) UpdateStatusVisuals(_runtime.Engine.GetStatus());
        });
    }

    private void UpdateStatusVisuals(EngineStatus st)
    {
        if (_exiting) return;
        SidebarStatusText.Text = st.State switch
        {
            EngineState.Online => "校园网在线",
            EngineState.Paused => "已手动下线",
            _ => st.StateText
        };
        var (dotKey, glowKey) = st.State switch
        {
            EngineState.Online => ("StatusOnlineBrush", "StatusOnlineSoftBrush"),
            EngineState.Reconnecting => ("StatusReconnectingBrush", "StatusReconnectingSoftBrush"),
            EngineState.Failed => ("StatusFailedBrush", "StatusFailedSoftBrush"),
            _ => ("StatusIdleBrush", "StatusIdleSoftBrush")
        };
        var themeKey = RootGrid.ActualTheme == ElementTheme.Dark ? "Default" : "Light";
        if (ResolveThemeBrush(themeKey, dotKey) is Brush brush)
            SidebarStatusDot.Fill = brush;
        if (ResolveThemeBrush(themeKey, glowKey) is Brush glow)
            SidebarStatusGlow.Fill = glow;

        var activeAccount = "";
        if (st.State == EngineState.Online)
        {
            var ps = _runtime.LastPortalSession;
            if (ps is { Online: true } && !string.IsNullOrEmpty(ps.Uid))
                activeAccount = _runtime.ResolveAccountByUid(ps.Uid).ShortName;
        }
        if (string.IsNullOrEmpty(activeAccount))
            activeAccount = st.Account;

        FooterSubText.Text = st.State == EngineState.Paused
            ? "已暂停自动重登 · 点击恢复"
            : !string.IsNullOrEmpty(activeAccount)
                ? $"账号：{activeAccount} · 托盘守护"
                : st.State == EngineState.Online
                    ? "既有会话 · 托盘守护中"
                    : "关闭将最小化到托盘";
        ToolTipService.SetToolTip(FooterStatusCard, st.State == EngineState.Paused ? "点击恢复守护并立即登录" : null);

        var summary = string.IsNullOrEmpty(activeAccount)
            ? $"状态：{st.StateText}"
            : $"状态：{st.StateText}（{activeAccount}）";
        if (_trayStatusItem is not null)
            _trayStatusItem.Text = summary;
        if (_trayCheckItem is not null)
            _trayCheckItem.Text = st.State == EngineState.Paused ? "恢复守护并登录" : "立即检测并登录";
        if (_trayLogoutItem is not null)
            _trayLogoutItem.IsEnabled = st.State != EngineState.Paused;

        if (!_trayInitialized || !_trayAvailable) return;
        try
        {
            TrayIcon.ToolTipText = $"校园网自动登录 · {st.StateText}" +
                (string.IsNullOrEmpty(activeAccount) ? "" : $"\n当前账号：{activeAccount}");
        }
        catch { }

        RefreshTrayAccountsMenu(forceReload: false);

        var iconState = st.State switch
        {
            EngineState.Online => "online",
            EngineState.Reconnecting => "reconnecting",
            EngineState.Failed => "failed",
            _ => "idle"
        };
        var themeSuffix = WindowHelper.IsSystemLightTheme() ? "light" : "dark";
        var iconPath = Path.Combine(_iconDir, $"tray-{iconState}-{themeSuffix}.ico");
        if (!File.Exists(iconPath))
            iconPath = Path.Combine(_iconDir, "app.ico");

        if (!string.Equals(_currentTrayIconFile, iconPath, StringComparison.OrdinalIgnoreCase) && File.Exists(iconPath))
        {
            _currentTrayIconFile = iconPath;
            try
            {
                TrayIcon.IconSource = new BitmapImage(new Uri(iconPath));
            }
            catch (Exception ex)
            {
                _runtime.Log.Warn($"更新托盘图标失败：{ex.Message}");
            }
        }
    }

    public void SyncAutostartMenu()
    {
        if (_trayAutostartItem is not null)
            _trayAutostartItem.IsChecked = _runtime.Autostart.IsInstalled();
    }

    public void RefreshSelfServiceMenuLabel()
    {
        var host = _runtime.GetSelfServiceDisplayHost();
        if (_traySelfServiceItem is not null)
            _traySelfServiceItem.Text = host == "未配置" ? "打开自助服务后台" : $"打开自助服务 ({host})";
        var tip = host == "未配置" ? "使用默认浏览器打开校园网自助服务后台" : $"使用默认浏览器打开校园网自助服务后台（{host}）";
        ToolTipService.SetToolTip(SidebarSelfServiceBtn, tip);
    }

    private static Brush? ResolveThemeBrush(string themeKey, string key)
    {
        if (Application.Current.Resources.ThemeDictionaries.TryGetValue(themeKey, out var tdObj) &&
            tdObj is ResourceDictionary td &&
            td.TryGetValue(key, out var val) &&
            val is Brush b)
            return b;
        return Application.Current.Resources.TryGetValue(key, out var fb) ? fb as Brush : null;
    }

    private async void NavView_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (_revertingNav || _navigating || _exiting) return;
        if (args.SelectedItemContainer?.Tag is not string tag) return;
        if (string.Equals(tag, _currentNavTag, StringComparison.Ordinal)) return;

        _navigating = true;
        try
        {
            if (ContentFrame.Content is IUnsavedChangesAware dirtyPage && dirtyPage.HasUnsavedChanges)
            {
                var canLeave = await dirtyPage.ConfirmLeaveAsync();
                if (!canLeave || _exiting)
                {
                    SelectNavItemByTag(_currentNavTag);
                    return;
                }
            }

            _currentNavTag = tag;
            var target = tag switch
            {
                "accounts" => typeof(AccountsPage),
                "settings" => typeof(SettingsPage),
                "log" => typeof(LogPage),
                _ => typeof(StatusPage)
            };
            if (ContentFrame.CurrentSourcePageType != target)
                ContentFrame.Navigate(target, null, new EntranceNavigationTransitionInfo());
        }
        finally
        {
            _navigating = false;
        }
    }

    private void SelectNavItemByTag(string tag)
    {
        _revertingNav = true;
        try
        {
            NavView.SelectedItem = tag switch
            {
                "accounts" => NavAccountsItem,
                "settings" => NavSettingsItem,
                "log" => NavLogItem,
                _ => NavStatusItem
            };
        }
        finally
        {
            _revertingNav = false;
        }
    }

    private void FooterStatusCard_Tapped(object sender, TappedRoutedEventArgs e)
    {
        if (_exiting) return;
        if (_runtime.Engine.GetStatus().State == EngineState.Paused)
            _runtime.Engine.Kick(false);
    }

    private void OpenSelfService_Click(object sender, RoutedEventArgs e) => _runtime.OpenSelfServiceInBrowser();
    private void TrayCheckNow_Click(object sender, RoutedEventArgs e) => _runtime.Engine.Kick(false);
    private void TrayForceLogin_Click(object sender, RoutedEventArgs e) => _runtime.Engine.Kick(true);
    private void TrayOpenWindow_Click(object sender, RoutedEventArgs e) => ShowFromTray();
    private void TrayExit_Click(object sender, RoutedEventArgs e) => DispatcherQueue.TryEnqueue(() => ExitApplication());

    private void TrayLogout_Click(object sender, RoutedEventArgs e)
    {
        if (_exiting) return;
        ShowFromTray();
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!_exiting) _ = ConfirmAndLogoutAsync();
        });
    }

    private void TrayAutostart_Click(object sender, RoutedEventArgs e)
    {
        if (_trayAutostartItem is null) return;
        var target = _trayAutostartItem.IsChecked;
        var (installed, err) = _runtime.Autostart.SetEnabled(target);
        _trayAutostartItem.IsChecked = installed;
        if (!string.IsNullOrEmpty(err))
            _runtime.Log.Warn($"切换开机自启失败：{err}");
        else
            _runtime.Log.Info(installed ? "已开启开机自启。" : "已关闭开机自启。");
    }
}
