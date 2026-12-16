using CampusNet.App.Services;
using CampusNet.Core.Models;
using CampusNet.Core.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace CampusNet.App.Pages;

public sealed partial class AccountsPage : Page, IUnsavedChangesAware
{
    private static readonly string[] Carriers = ["校园网", "中国联通", "中国移动", "中国电信"];
    private static readonly Dictionary<string, string> CarrierSuffixes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["校园网"] = "", ["campus"] = "",
        ["中国联通"] = "@unicom", ["联通"] = "@unicom", ["unicom"] = "@unicom",
        ["中国移动"] = "@cmcc", ["移动"] = "@cmcc", ["cmcc"] = "@cmcc",
        ["中国电信"] = "@telecom", ["电信"] = "@telecom", ["telecom"] = "@telecom"
    };

    private sealed class AccountDraft
    {
        public int LineNo { get; set; }
        public string Name { get; set; } = "";
        public string ID { get; set; } = "";
        public string Carrier { get; set; } = "校园网";
        public string Full { get; set; } = "";
        public string SavedPassword { get; set; } = "";
        public string? PreservedCiphertext { get; set; }
        public bool HasUndecryptablePassword { get; set; }
        public string NewPassword { get; set; } = "";

        public string EffectivePassword => !string.IsNullOrEmpty(NewPassword) ? NewPassword : SavedPassword;
        public bool HasPassword => !string.IsNullOrEmpty(EffectivePassword);

        public Account ToAccount()
        {
            var hasNew = !string.IsNullOrEmpty(NewPassword);
            return new Account
            {
                LineNo = LineNo,
                Name = Name,
                ID = ID,
                Carrier = Carrier,
                Full = Full,
                Password = hasNew ? NewPassword : SavedPassword,
                PreservedCiphertext = hasNew ? null : PreservedCiphertext
            };
        }

        public AccountDraft CloneForSnapshot() => new()
        {
            LineNo = LineNo,
            Name = Name,
            ID = ID,
            Carrier = Carrier,
            Full = Full
        };

        public void ClearSecrets()
        {
            SavedPassword = "";
            NewPassword = "";
            PreservedCiphertext = null;
        }
    }

    private readonly AppRuntime _runtime = AppRuntime.Current;
    private readonly List<AccountDraft> _items = [];
    private readonly List<Button> _switchButtons = [];
    private List<AccountDraft> _loadedSnapshot = [];
    private string _lastRenderedActiveUid = "";
    private bool _rendering;

    public bool HasUnsavedChanges => ComputeHasUnsavedChanges();

    public AccountsPage()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        ActualThemeChanged += OnActualThemeChanged;
        _runtime.Engine.StatusChanged += OnRuntimeStatusChanged;
        _runtime.PortalSessionChanged += OnPortalSessionChanged;
        LoadFromDisk(showEmptyHint: true);
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        ActualThemeChanged -= OnActualThemeChanged;
        _runtime.Engine.StatusChanged -= OnRuntimeStatusChanged;
        _runtime.PortalSessionChanged -= OnPortalSessionChanged;
        foreach (var item in _items)
            item.ClearSecrets();
        _switchButtons.Clear();
    }

    private void OnActualThemeChanged(FrameworkElement sender, object args)
    {
        if (!IsLoaded || XamlRoot is null) return;
        var focused = FocusManager.GetFocusedElement(XamlRoot);
        if (focused is TextBox or PasswordBox) return;
        RenderCards();
    }

    private void OnRuntimeStatusChanged(EngineStatus _)
        => DispatcherQueue.TryEnqueue(RenderCardsIfActiveAccountChanged);

    private void OnPortalSessionChanged(PortalSessionInfo? _)
        => DispatcherQueue.TryEnqueue(RenderCardsIfActiveAccountChanged);

    private void RenderCardsIfActiveAccountChanged()
    {
        if (!IsLoaded || HasUnsavedChanges) return;
        var activeUid = _runtime.GetActiveAccountUid();
        if (string.Equals(activeUid, _lastRenderedActiveUid, StringComparison.OrdinalIgnoreCase))
            return;
        RenderCards();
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
            Title = "账号表尚未保存",
            Content = "你修改了账号列表但还没有点击右上角「保存并热生效」，离开此页将放弃这些修改。确定离开吗？",
            PrimaryButtonText = "放弃修改并离开",
            CloseButtonText = "留在当前页",
            DefaultButton = ContentDialogButton.Close
        };
        var leave = await ShowDialogAsync(dlg) == ContentDialogResult.Primary;
        if (leave) _loadedSnapshot = CloneAccounts(_items);
        return leave;
    }

    private void LoadFromDisk(bool showEmptyHint = true)
    {
        _items.Clear();
        var (list, err) = _runtime.Store.Load();
        foreach (var a in list)
        {
            _items.Add(new AccountDraft
            {
                LineNo = a.LineNo,
                Name = a.Name,
                ID = a.ID,
                Carrier = a.Carrier,
                Full = a.Full,
                SavedPassword = a.Password,
                PreservedCiphertext = a.PreservedCiphertext,
                HasUndecryptablePassword = a.HasUndecryptablePassword,
                NewPassword = ""
            });
        }
        _loadedSnapshot = CloneAccounts(_items);
        if (!string.IsNullOrEmpty(err))
        {
            if (_items.Count == 0 && showEmptyHint)
                ShowInfo(InfoBarSeverity.Informational, "提示", "尚未添加账号，请点击右上角「新增账号」。");
            else if (_items.Count > 0 && showEmptyHint)
                ShowInfo(InfoBarSeverity.Warning, "部分账号需关注", err);
        }
        RenderCards();
    }

    private bool ComputeHasUnsavedChanges()
    {
        if (_items.Count != _loadedSnapshot.Count) return true;
        for (var i = 0; i < _items.Count; i++)
        {
            var cur = _items[i];
            var old = _loadedSnapshot[i];
            if (!string.Equals(cur.Name ?? "", old.Name ?? "", StringComparison.Ordinal) ||
                !string.Equals(cur.Carrier ?? "", old.Carrier ?? "", StringComparison.Ordinal) ||
                !string.Equals(cur.ID ?? "", old.ID ?? "", StringComparison.Ordinal) ||
                !string.IsNullOrEmpty(cur.NewPassword))
            {
                return true;
            }
        }
        return false;
    }

    private static List<AccountDraft> CloneAccounts(List<AccountDraft> src)
        => src.Select(a => a.CloneForSnapshot()).ToList();

    private void RenderCards()
    {
        _rendering = true;
        try
        {
            _switchButtons.Clear();
            AccountsListPanel.Children.Clear();
            var isDark = ActualTheme == ElementTheme.Dark;
            var cardBg = new SolidColorBrush(isDark ? Windows.UI.Color.FromArgb(20, 255, 255, 255) : Windows.UI.Color.FromArgb(220, 255, 255, 255));
            var cardStroke = new SolidColorBrush(isDark ? Windows.UI.Color.FromArgb(28, 255, 255, 255) : Windows.UI.Color.FromArgb(22, 15, 23, 42));
            var headerTint = new SolidColorBrush(isDark ? Windows.UI.Color.FromArgb(12, 255, 255, 255) : Windows.UI.Color.FromArgb(10, 15, 23, 42));
            var dividerBrush = new SolidColorBrush(isDark ? Windows.UI.Color.FromArgb(24, 255, 255, 255) : Windows.UI.Color.FromArgb(20, 15, 23, 42));
            var pillBg = new SolidColorBrush(isDark ? Windows.UI.Color.FromArgb(20, 255, 255, 255) : Windows.UI.Color.FromArgb(14, 15, 23, 42));
            var secondaryText = new SolidColorBrush(isDark ? Windows.UI.Color.FromArgb(255, 156, 163, 175) : Windows.UI.Color.FromArgb(255, 100, 116, 139));
            var accentBrush = (Brush)Application.Current.Resources["AppAccentBrush"];
            var accentSoft = (Brush)Application.Current.Resources["AppAccentSoftBrush"];
            var onlineBrush = ResolveThemeBrush("StatusOnlineBrush");
            var onlineSoft = ResolveThemeBrush("StatusOnlineSoftBrush");
            var activeUid = _runtime.GetActiveAccountUid();
            _lastRenderedActiveUid = activeUid;

            if (_items.Count == 0)
            {
                AccountsListPanel.Children.Add(new Border
                {
                    Background = cardBg,
                    BorderBrush = cardStroke,
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(10),
                    Padding = new Thickness(24),
                    Child = new TextBlock
                    {
                        Text = "当前还没有任何账号，点击右上角「新增账号」添加第 1 个主账号。",
                        FontSize = 13,
                        Foreground = secondaryText
                    }
                });
                return;
            }

            for (var i = 0; i < _items.Count; i++)
            {
                var index = i;
                var acct = _items[i];
                var isOnlineAcct = _runtime.IsSameAccount(acct.ToAccount(), activeUid);

                var header = new Grid { Padding = new Thickness(20, 12, 14, 12) };
                header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var headerLeft = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, VerticalAlignment = VerticalAlignment.Center };
                var isPrimary = index == 0;
                var roleBadge = new Border
                {
                    CornerRadius = new CornerRadius(5),
                    Padding = new Thickness(9, 3, 9, 3),
                    Background = isPrimary ? accentSoft : pillBg,
                    Child = new TextBlock
                    {
                        Text = isPrimary ? "#1 主账号" : $"#{index + 1} 备选账号",
                        FontSize = 11.5,
                        FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                        Foreground = isPrimary ? accentBrush : secondaryText
                    }
                };

                var previewText = new TextBlock
                {
                    Text = FormatPreview(acct),
                    FontSize = 11.5,
                    FontWeight = Microsoft.UI.Text.FontWeights.Medium,
                    Foreground = secondaryText,
                    VerticalAlignment = VerticalAlignment.Center
                };
                Typography.SetNumeralAlignment(previewText, FontNumeralAlignment.Tabular);

                var previewPill = new Border
                {
                    CornerRadius = new CornerRadius(5),
                    Padding = new Thickness(8, 3, 8, 3),
                    Background = pillBg,
                    VerticalAlignment = VerticalAlignment.Center,
                    Child = previewText
                };

                headerLeft.Children.Add(roleBadge);
                headerLeft.Children.Add(previewPill);

                if (isOnlineAcct)
                {
                    headerLeft.Children.Add(new Border
                    {
                        CornerRadius = new CornerRadius(5),
                        Padding = new Thickness(8, 3, 8, 3),
                        Background = onlineSoft,
                        VerticalAlignment = VerticalAlignment.Center,
                        Child = new TextBlock
                        {
                            Text = "当前在线",
                            FontSize = 11,
                            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                            Foreground = onlineBrush
                        }
                    });
                }

                header.Children.Add(headerLeft);

                var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
                var subtleBtnBg = new SolidColorBrush(Microsoft.UI.Colors.Transparent);

                if (!HasUnsavedChanges && !isOnlineAcct && !string.IsNullOrWhiteSpace(acct.ID) && acct.HasPassword)
                {
                    var switchBtn = new Button
                    {
                        Content = "切换此号",
                        FontSize = 11.5,
                        Background = accentSoft,
                        Foreground = accentBrush,
                        BorderThickness = new Thickness(0),
                        CornerRadius = new CornerRadius(5),
                        Padding = new Thickness(9, 4, 9, 4),
                        Margin = new Thickness(0, 0, 6, 0)
                    };
                    ToolTipService.SetToolTip(switchBtn, "注销当前会话并切换到此账号登录");
                    var targetAcctName = string.IsNullOrWhiteSpace(acct.Name) ? acct.ID : acct.Name;
                    var expectedFull = !string.IsNullOrWhiteSpace(acct.Full) ? acct.Full : FormatPreview(acct);
                    switchBtn.Click += (_, _) =>
                    {
                        if (HasUnsavedChanges)
                        {
                            ShowInfo(InfoBarSeverity.Warning, "请先保存", "当前账号列表有未保存的修改，请先点击右上角「保存并热生效」后再切换账号。");
                            return;
                        }
                        _runtime.RequestSwitchAccount(index, expectedFull);
                        ShowInfo(InfoBarSeverity.Informational, "正在切换账号", $"已发起切换到「{targetAcctName}（{acct.ID}）」，请稍候...");
                    };
                    _switchButtons.Add(switchBtn);
                    actions.Children.Add(switchBtn);
                }

                var upBtn = new Button
                {
                    Content = new FontIcon { Glyph = "\uE74A", FontSize = 12 },
                    IsEnabled = index > 0,
                    Background = subtleBtnBg,
                    BorderThickness = new Thickness(0),
                    CornerRadius = new CornerRadius(5),
                    Padding = new Thickness(8, 6, 8, 6)
                };
                ToolTipService.SetToolTip(upBtn, "上移优先级");
                upBtn.Click += (_, _) => { Swap(index, index - 1); };

                var downBtn = new Button
                {
                    Content = new FontIcon { Glyph = "\uE74B", FontSize = 12 },
                    IsEnabled = index < _items.Count - 1,
                    Background = subtleBtnBg,
                    BorderThickness = new Thickness(0),
                    CornerRadius = new CornerRadius(5),
                    Padding = new Thickness(8, 6, 8, 6)
                };
                ToolTipService.SetToolTip(downBtn, "下移优先级");
                downBtn.Click += (_, _) => { Swap(index, index + 1); };

                var delBtn = new Button
                {
                    Content = new FontIcon { Glyph = "\uE74D", FontSize = 12 },
                    Background = subtleBtnBg,
                    BorderThickness = new Thickness(0),
                    CornerRadius = new CornerRadius(5),
                    Padding = new Thickness(8, 6, 8, 6)
                };
                ToolTipService.SetToolTip(delBtn, "删除账号");
                delBtn.Click += async (_, _) => await ConfirmDeleteAsync(acct);

                actions.Children.Add(upBtn);
                actions.Children.Add(downBtn);
                actions.Children.Add(delBtn);
                Grid.SetColumn(actions, 1);
                header.Children.Add(actions);

                var headerBar = new Border
                {
                    Background = headerTint,
                    BorderBrush = dividerBrush,
                    BorderThickness = new Thickness(0, 0, 0, 1),
                    CornerRadius = new CornerRadius(9, 9, 0, 0),
                    Child = header
                };

                var fields = new Grid
                {
                    ColumnSpacing = 16,
                    RowSpacing = 14,
                    Padding = new Thickness(20, 16, 20, 20)
                };
                fields.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                fields.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                fields.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                fields.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

                var fieldHeaderTpl = (DataTemplate)Application.Current.Resources["FormHeaderTemplate"];
                var nameBox = new TextBox { Header = "备注名", HeaderTemplate = fieldHeaderTpl, PlaceholderText = $"账号{index + 1}", Text = acct.Name };
                nameBox.TextChanged += (_, _) =>
                {
                    acct.Name = nameBox.Text;
                    MarkDirty();
                };

                var carrierBox = new ComboBox { Header = "运营商", HeaderTemplate = fieldHeaderTpl, HorizontalAlignment = HorizontalAlignment.Stretch };
                foreach (var c in Carriers) carrierBox.Items.Add(c);
                if (!Carriers.Contains(acct.Carrier) && !string.IsNullOrWhiteSpace(acct.Carrier))
                    carrierBox.Items.Add(acct.Carrier);
                carrierBox.SelectedItem = string.IsNullOrWhiteSpace(acct.Carrier) ? "校园网" : acct.Carrier;
                carrierBox.SelectionChanged += (_, _) =>
                {
                    if (carrierBox.SelectedItem is string s)
                    {
                        acct.Carrier = s;
                        previewText.Text = FormatPreview(acct);
                        MarkDirty();
                    }
                };

                var idBox = new TextBox { Header = "学号 / 账号", HeaderTemplate = fieldHeaderTpl, PlaceholderText = "如 20230001", Text = acct.ID };
                idBox.TextChanged += (_, _) =>
                {
                    acct.ID = idBox.Text;
                    previewText.Text = FormatPreview(acct);
                    MarkDirty();
                };

                var pwdBox = new PasswordBox
                {
                    Header = "密码",
                    HeaderTemplate = fieldHeaderTpl,
                    PlaceholderText = acct.HasUndecryptablePassword
                        ? "原密文无法解密（留空保留原密文）"
                        : !string.IsNullOrEmpty(acct.SavedPassword)
                            ? "已加密保存（留空保持不变）"
                            : "输入密码",
                    Password = acct.NewPassword,
                    PasswordRevealMode = PasswordRevealMode.Peek
                };
                pwdBox.PasswordChanged += (_, _) =>
                {
                    acct.NewPassword = pwdBox.Password;
                    MarkDirty();
                };

                Grid.SetRow(nameBox, 0);
                Grid.SetColumn(nameBox, 0);
                Grid.SetRow(carrierBox, 0);
                Grid.SetColumn(carrierBox, 1);
                Grid.SetRow(idBox, 1);
                Grid.SetColumn(idBox, 0);
                Grid.SetRow(pwdBox, 1);
                Grid.SetColumn(pwdBox, 1);
                fields.Children.Add(nameBox);
                fields.Children.Add(carrierBox);
                fields.Children.Add(idBox);
                fields.Children.Add(pwdBox);

                var cardStack = new StackPanel();
                cardStack.Children.Add(headerBar);
                cardStack.Children.Add(fields);

                var card = new Border
                {
                    Background = cardBg,
                    BorderBrush = cardStroke,
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(10),
                    Child = cardStack
                };
                AccountsListPanel.Children.Add(card);
            }
        }
        finally
        {
            _rendering = false;
        }
    }

    private async Task ConfirmDeleteAsync(AccountDraft acct)
    {
        if (!_items.Contains(acct)) return;
        var label = string.IsNullOrWhiteSpace(acct.ID)
            ? acct.Name
            : $"{acct.Name}（{acct.ID}）";

        var dlg = new ContentDialog
        {
            Title = "确认删除此账号？",
            Content = $"确定要从列表移除账号「{label}」吗？（点击右上角保存后才会写入硬盘）",
            PrimaryButtonText = "确认删除",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close
        };
        if (await ShowDialogAsync(dlg) == ContentDialogResult.Primary && IsLoaded)
        {
            if (_items.Remove(acct))
            {
                acct.ClearSecrets();
                RenderCards();
            }
        }
    }

    private void MarkDirty()
    {
        if (_rendering) return;
        var dirty = HasUnsavedChanges;
        foreach (var btn in _switchButtons)
        {
            btn.IsEnabled = !dirty;
            ToolTipService.SetToolTip(btn, dirty
                ? "有未保存的修改，请先点击右上角「保存并热生效」后再切换"
                : "注销当前会话并切换到此账号登录");
        }
    }

    private Brush? ResolveThemeBrush(string key)
    {
        var themeKey = ActualTheme == ElementTheme.Dark ? "Default" : "Light";
        if (Application.Current.Resources.ThemeDictionaries.TryGetValue(themeKey, out var tdObj) &&
            tdObj is ResourceDictionary td &&
            td.TryGetValue(key, out var val) &&
            val is Brush b)
            return b;
        return Application.Current.Resources.TryGetValue(key, out var fb) ? fb as Brush : null;
    }

    private static string FormatPreview(AccountDraft acct)
    {
        var id = (acct.ID ?? "").Trim();
        if (string.IsNullOrEmpty(id)) return "未填写学号";
        var suffix = CarrierSuffixes.TryGetValue(acct.Carrier ?? "", out var s) ? s : "";
        var full = id.Contains('@') ? id : id + suffix;
        return full;
    }

    private void Swap(int a, int b)
    {
        if (a < 0 || b < 0 || a >= _items.Count || b >= _items.Count || a == b) return;
        (_items[a], _items[b]) = (_items[b], _items[a]);
        RenderCards();
    }

    private void AddAccount_Click(object sender, RoutedEventArgs e)
    {
        _items.Add(new AccountDraft
        {
            Name = $"账号{_items.Count + 1}",
            Carrier = "校园网"
        });
        RenderCards();
    }

    private void SaveAccounts_Click(object sender, RoutedEventArgs e)
    {
        var accountsToValidate = _items.Select(a => a.ToAccount()).ToList();
        var validationErrors = AccountStore.ValidateForSave(accountsToValidate);
        if (validationErrors.Count > 0)
        {
            ShowInfo(InfoBarSeverity.Error, "账号格式有误", string.Join("；", validationErrors));
            return;
        }

        var ignoredEmpty = accountsToValidate.Count(a => string.IsNullOrWhiteSpace(a.ID));
        var valid = accountsToValidate.Where(a => !string.IsNullOrWhiteSpace(a.ID)).ToList();
        var encryptedCount = valid.Count(a => !string.IsNullOrEmpty(a.Password));
        var preservedCount = valid.Count(a => a.HasUndecryptablePassword);
        var missingPwdCount = valid.Count(a => string.IsNullOrEmpty(a.Password) && !a.HasUndecryptablePassword);
        try
        {
            _runtime.Store.Save(valid);
            _runtime.Engine.RefreshAccounts();
            _runtime.Engine.ResetCooldown();
            if (Application.Current is App app)
                app.MainWindow?.RefreshTrayAccountsMenu(forceReload: true);

            var logMsg = valid.Count == 0
                ? "已清空账号表（0 个账号），下轮检测立即生效。"
                : encryptedCount > 0
                    ? $"已保存账号表（{valid.Count} 个账号，其中 {encryptedCount} 个密码已通过 DPAPI 加密），下轮检测立即生效。"
                    : $"已保存账号表（{valid.Count} 个账号），下轮检测立即生效。";
            _runtime.Log.Info(logMsg);

            var mainNote = valid.Count == 0
                ? "已清空 accounts.txt 中的账号并清除冷却"
                : encryptedCount > 0
                    ? $"已将 {valid.Count} 个账号写入 accounts.txt（{encryptedCount} 个密码已通过 Windows DPAPI 加密）并清除冷却"
                    : $"已将 {valid.Count} 个账号写入 accounts.txt 并清除冷却";
            var notes = new List<string> { mainNote };
            if (preservedCount > 0) notes.Add($"有 {preservedCount} 个账号保留了无法在本机解密的原密文");
            if (ignoredEmpty > 0) notes.Add($"已跳过 {ignoredEmpty} 条未填学号的空白项");
            if (missingPwdCount > 0) notes.Add($"有 {missingPwdCount} 个账号密码为空，巡检时将自动跳过");
            var severity = (missingPwdCount > 0 || preservedCount > 0) ? InfoBarSeverity.Warning : InfoBarSeverity.Success;
            ShowInfo(severity, "保存成功", string.Join("；", notes) + "。");
            LoadFromDisk(showEmptyHint: false);
        }
        catch (Exception ex)
        {
            ShowInfo(InfoBarSeverity.Error, "保存失败", ex.Message);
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
