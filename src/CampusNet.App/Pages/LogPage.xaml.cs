using System.Diagnostics;
using CampusNet.App.Services;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.ApplicationModel.DataTransfer;

namespace CampusNet.App.Pages;

public sealed partial class LogPage : Page
{
    private const int MaxDisplayLines = 400;
    private readonly AppRuntime _runtime = AppRuntime.Current;
    private readonly LinkedList<string> _lines = new();
    private readonly object _pendingGate = new();
    private readonly Queue<string> _pendingLines = new();
    private DispatcherQueueTimer? _flushTimer;
    private CancellationTokenSource? _copyResetCts;
    private volatile bool _isActive;
    private bool _flushScheduled;
    private string _keyword = "";
    private string _levelFilter = "all";

    public LogPage()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        LogPathText.Text = _runtime.LogPath;
        _lines.Clear();
        lock (_pendingGate)
        {
            _pendingLines.Clear();
            _flushScheduled = false;
        }

        _flushTimer ??= DispatcherQueue.CreateTimer();
        _flushTimer.Interval = TimeSpan.FromMilliseconds(80);
        _flushTimer.IsRepeating = false;
        _flushTimer.Tick -= OnFlushTimerTick;
        _flushTimer.Tick += OnFlushTimerTick;

        _isActive = true;
        // 先订阅再读取 Tail，避免窗口期漏行；随后对尾部重叠前缀去重
        _runtime.Log.LineLogged += OnLineLogged;

        var tail = _runtime.Log.Tail(MaxDisplayLines);
        foreach (var line in tail)
            _lines.AddLast(line);

        List<string>? early = null;
        lock (_pendingGate)
        {
            if (_pendingLines.Count > 0)
            {
                early = _pendingLines.ToList();
                _pendingLines.Clear();
                _flushScheduled = false;
            }
        }
        if (early is { Count: > 0 })
        {
            var overlap = Math.Min(tail.Count, early.Count);
            while (overlap > 0)
            {
                var match = true;
                for (var i = 0; i < overlap; i++)
                {
                    if (!string.Equals(tail[tail.Count - overlap + i], early[i], StringComparison.Ordinal))
                    {
                        match = false;
                        break;
                    }
                }
                if (match) break;
                overlap--;
            }
            for (var i = overlap; i < early.Count; i++)
            {
                _lines.AddLast(early[i]);
                while (_lines.Count > MaxDisplayLines)
                    _lines.RemoveFirst();
            }
        }

        RefreshText(forceScrollToBottom: true);
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _isActive = false;
        _runtime.Log.LineLogged -= OnLineLogged;
        if (_flushTimer is not null)
        {
            _flushTimer.Stop();
            _flushTimer.Tick -= OnFlushTimerTick;
        }
        lock (_pendingGate)
        {
            _pendingLines.Clear();
            _flushScheduled = false;
        }
        try { _copyResetCts?.Cancel(); _copyResetCts?.Dispose(); _copyResetCts = null; } catch { }
    }

    private void OnLineLogged(string line)
    {
        if (!_isActive) return;
        bool needSchedule;
        lock (_pendingGate)
        {
            if (!_isActive) return;
            if (_pendingLines.Count >= MaxDisplayLines)
                _pendingLines.Dequeue();
            _pendingLines.Enqueue(line);
            needSchedule = !_flushScheduled;
            _flushScheduled = true;
        }

        if (needSchedule)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (!_isActive || !IsLoaded || _flushTimer is null) return;
                if (!_flushTimer.IsRunning)
                    _flushTimer.Start();
            });
        }
    }

    private void OnFlushTimerTick(DispatcherQueueTimer sender, object args)
    {
        List<string>? batch = null;
        lock (_pendingGate)
        {
            _flushScheduled = false;
            if (_pendingLines.Count > 0)
            {
                batch = new List<string>(_pendingLines.Count);
                while (_pendingLines.Count > 0)
                    batch.Add(_pendingLines.Dequeue());
            }
        }
        if (!_isActive || !IsLoaded || batch is null) return;

        foreach (var line in batch)
        {
            _lines.AddLast(line);
            while (_lines.Count > MaxDisplayLines)
                _lines.RemoveFirst();
        }
        RefreshText(forceScrollToBottom: false);
    }

    private void RefreshText(bool forceScrollToBottom)
    {
        if (!_isActive || LogScroller is null || LogTextBlock is null || LogCountText is null)
            return;

        var wasAtBottom = forceScrollToBottom ||
                          LogScroller.ScrollableHeight <= 0 ||
                          (LogScroller.ScrollableHeight - LogScroller.VerticalOffset) <= 36;

        var hasFilter = !string.IsNullOrEmpty(_keyword) || _levelFilter != "all";
        IEnumerable<string> filtered = _lines;
        if (hasFilter)
        {
            filtered = _lines.Where(MatchesFilter);
        }
        var shown = filtered.ToList();

        LogTextBlock.Text = string.Join(Environment.NewLine, shown);
        LogCountText.Text = hasFilter ? $"命中 {shown.Count} / 共 {_lines.Count} 行" : $"{_lines.Count} 行";
        if (wasAtBottom)
        {
            LogScroller.UpdateLayout();
            LogScroller.ChangeView(null, LogScroller.ScrollableHeight, null, disableAnimation: true);
        }
    }

    private bool MatchesFilter(string line)
    {
        if (_levelFilter == "ok" && !line.Contains("[OK", StringComparison.Ordinal))
            return false;
        if (_levelFilter == "warn_err" &&
            !line.Contains("[WARN", StringComparison.Ordinal) &&
            !line.Contains("[ERROR", StringComparison.Ordinal))
        {
            return false;
        }
        if (!string.IsNullOrEmpty(_keyword) && !line.Contains(_keyword, StringComparison.OrdinalIgnoreCase))
            return false;
        return true;
    }

    private void FilterBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        _keyword = (FilterBox?.Text ?? "").Trim();
        if (!IsLoaded) return;
        RefreshText(forceScrollToBottom: true);
    }

    private void LevelFilterBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (LevelFilterBox?.SelectedItem is ComboBoxItem item && item.Tag is string tag)
        {
            _levelFilter = tag;
            if (!IsLoaded) return;
            RefreshText(forceScrollToBottom: true);
        }
    }

    private void ClearView_Click(object sender, RoutedEventArgs e)
    {
        _lines.Clear();
        RefreshText(forceScrollToBottom: true);
    }

    private async void CopyLog_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var pkg = new DataPackage();
            pkg.SetText(LogTextBlock.Text);
            Clipboard.SetContent(pkg);
        }
        catch (Exception ex)
        {
            _runtime.Log.Warn($"复制日志到剪贴板失败：{ex.Message}");
            return;
        }

        try { _copyResetCts?.Cancel(); _copyResetCts?.Dispose(); } catch { }
        var cts = new CancellationTokenSource();
        _copyResetCts = cts;

        CopyLogIcon.Glyph = "\uE73E";
        CopyLogText.Text = "已复制";
        try
        {
            await Task.Delay(1500, cts.Token);
            if (_isActive && IsLoaded && ReferenceEquals(_copyResetCts, cts))
            {
                CopyLogIcon.Glyph = "\uE8C8";
                CopyLogText.Text = "复制日志";
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            if (ReferenceEquals(_copyResetCts, cts))
                _copyResetCts = null;
            cts.Dispose();
        }
    }

    private void OpenLogFile_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (File.Exists(_runtime.LogPath))
                Process.Start(new ProcessStartInfo(_runtime.LogPath) { UseShellExecute = true });
        }
        catch { }
    }

    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo(_runtime.BaseDir) { UseShellExecute = true });
        }
        catch { }
    }
}
