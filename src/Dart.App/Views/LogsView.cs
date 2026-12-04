using Dart.App.Helpers;
using Dart.Core.Localization;
using Dart.Core.Models;
using Dart.Core.Runtime;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Navigation;
using Windows.System;
using DispatcherQueuePriority = Microsoft.UI.Dispatching.DispatcherQueuePriority;

namespace Dart.App.Views;

public sealed partial class LogsView : Page, IShellPage
{
    private const int InitialWindowSize = 60;
    private const int WindowExpandStep = 80;
    private const int MaxActivePoolSize = 120;
    private const int MaxInactivePoolSize = 80;

    private static readonly (string Key, string Zh, string En)[] CoreLogLevelOptions =
    [
        ("silent", "内核: 静默", "Core: Silent"),
        ("error", "内核: 错误", "Core: Error"),
        ("warn", "内核: 警告", "Core: Warn"),
        ("info", "内核: 信息", "Core: Info"),
        ("debug", "内核: 调试", "Core: Debug"),
        ("trace", "内核: 追踪", "Core: Trace")
    ];

    private static readonly (string Key, string? Glyph)[] LevelFilterSpecs =
        [("all", null), ("debug", null), ("info", null), ("warning", null), ("error", null)];
    private static readonly string[] LevelI18nKeys =
        ["logs.all", "logs.debug", "logs.info", "logs.warn", "logs.error"];

    private DartController _ctrl = null!;
    private bool _initialized;
    private string _levelFilter = "all";
    private bool _isCompactWidth;
    private bool _isStackedToolbar;

    private SelectorBar _lvlSelectorBar = null!;
    private Action<IReadOnlyList<string>?, string?> _syncLvlBar = null!;
    private ComboBox _coreLogLevelCombo = null!;
    private Action<bool, string?> _syncCoreLogLevel = null!;
    private AutoSuggestBox _logSearch = null!;
    private ToggleButton _wrapBtn = null!;
    private TextBlock _wrapLbl = null!;
    private ToggleButton _autoScrollBtn = null!;
    private TextBlock _autoScrollLbl = null!;
    private Button _copyBtn = null!;
    private TextBlock _copyLbl = null!;
    private Button _clearBtn = null!;
    private TextBlock _clearLbl = null!;
    private Grid _toolbar = null!;
    private StackPanel _actionsBar = null!;

    private double _viewportHeight = 680;
    private bool _wrapLines = true;

    private readonly ScrollViewer _logScroll = new()
    {
        MinHeight = 180,
        Height = 480,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        HorizontalScrollMode = ScrollMode.Disabled,
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
    };
    // Tail-windowed StackPanel of lightweight pooled LogRowElement (Grid) instances.
    // Avoids both the WinUI 3 ItemsRepeater + StackLayout variable-height bottom-scroll oscillation bug
    // and the multi-hundred-millisecond UI-thread stall of instantiating 400 UserControls synchronously on open.
    private readonly StackPanel _logContentPanel = new() { Spacing = 4, HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly Button _earlierBtn = new()
    {
        Height = 28,
        MinHeight = 28,
        Padding = new Thickness(10, 0, 10, 0),
        Margin = new Thickness(6, 2, 6, 2),
        CornerRadius = new CornerRadius(6),
        HorizontalAlignment = HorizontalAlignment.Left,
        Visibility = Visibility.Collapsed
    };
    private readonly TextBlock _earlierBtnLbl = UiKit.Txt(size: 11.5, subtle: true);
    private readonly StackPanel _logStack = new() { Spacing = 2, HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly List<LogRowElement> _activeRows = [];
    private readonly Stack<LogRowElement> _rowPool = new();
    private readonly TextBlock _emptyHint = new() { FontSize = 12.5, Foreground = UiKit.SubtleTextBrush(), Margin = new Thickness(16), Visibility = Visibility.Collapsed };

    private List<LogEntry> _filteredEntries = [];
    private bool _isActive;
    private int _navGeneration;
    private int _visibleLimit = InitialWindowSize;
    private int _hiddenEarlierCount;
    private bool _pendingAutoScroll;
    private bool _hasCompletedInitialScroll;
    private bool _isExpandingEarlier;
    private string? _appliedLabelsLang;
    private string _lastFilterKey = "";
    private string _lastFilterStyleKey = "";
    private string _lastRenderKey = "";
    private string _lastAutoScrolledKey = "";

    public string TabKey => "logs";

    public LogsView()
    {
        InitializeComponent();
        SizeChanged += (_, e) => { if (_initialized) ApplyResponsiveLayout(e.NewSize.Width, force: false); };
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        _isActive = true;
        var gen = ++_navGeneration;
        ResetTransientRenderState();
        EnsureBuilt();

        // Defer log population to the UI tick right after MainWindow.OnContentFrameNavigated's
        // NotifyActivePageViewport() so page navigation & slide-up entrance commit immediately
        // and the first layout pass uses the final viewport height.
        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Normal, () =>
        {
            if (_isActive && _initialized && gen == _navGeneration)
                Refresh();
        });
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        _isActive = false;
        _navGeneration++;
        ResetTransientRenderState();
        _lastFilterKey = _lastFilterStyleKey = "";
        _filteredEntries = [];
        if (_initialized)
        {
            _emptyHint.Visibility = Visibility.Collapsed;
            _earlierBtn.Visibility = Visibility.Collapsed;
            ReleaseAllLogRows(MaxInactivePoolSize);
        }
    }

    private void ResetTransientRenderState()
    {
        _visibleLimit = InitialWindowSize;
        _hiddenEarlierCount = 0;
        _pendingAutoScroll = false;
        _hasCompletedInitialScroll = false;
        _isExpandingEarlier = false;
        _lastRenderKey = "";
        _lastAutoScrolledKey = "";
    }

    private void ReleaseAllLogRows(int maxPoolSize = MaxActivePoolSize)
    {
        _logStack.Children.Clear();
        foreach (var row in _activeRows)
            ReturnRowToPool(row, maxPoolSize);
        _activeRows.Clear();
    }

    private void ReturnRowToPool(LogRowElement row, int maxPoolSize = MaxActivePoolSize)
    {
        row.ResetForPool();
        if (_rowPool.Count < maxPoolSize)
            _rowPool.Push(row);
    }

    public void OnHostMetricsChanged(double viewportWidth, double viewportHeight, bool forceRelayout = false)
    {
        EnsureBuilt();
        if (viewportWidth > 0) ApplyResponsiveLayout(viewportWidth, force: forceRelayout);
        if (viewportHeight > 0) UpdateLogScrollHeight(viewportHeight);
    }

    private void UpdateLogScrollHeight(double viewportHeight)
    {
        _viewportHeight = viewportHeight;
        var nextHeight = Math.Max(180, viewportHeight - (_isStackedToolbar ? 116.0 : 78.0));
        if (Math.Abs(_logScroll.Height - nextHeight) > 0.5)
            _logScroll.Height = nextHeight;
    }

    public Task RefreshPageAsync(CoreRuntimeStatus? preloadedStatus = null)
    {
        EnsureBuilt();
        if (_isActive) Refresh();
        return Task.CompletedTask;
    }

    public bool FocusSearchBox() => _initialized && _logSearch.Focus(FocusState.Keyboard);

    private void EnsureBuilt()
    {
        if (_initialized) return;
        _ctrl ??= App.CurrentApp.Controller;
        _initialized = true;

        (_lvlSelectorBar, _, _syncLvlBar) = UiKit.CreateSelectorBar(
            LevelFilterSpecs, _levelFilter, (key, _) => { _levelFilter = key; Refresh(); },
            itemPadding: new Thickness(9, 4, 9, 4));

        _logSearch = UiKit.CreateSearchBox("搜索关键词...");
        _logSearch.MinWidth = 110;
        _logSearch.MaxWidth = 360;
        _logSearch.HorizontalAlignment = HorizontalAlignment.Stretch;
        _logSearch.TextChanged += (_, _) => Refresh();
        _logSearch.QuerySubmitted += (_, _) => Refresh();

        _wrapBtn = UiKit.MakeCompactIconLabelButton<ToggleButton>("\uE751", "W", out _wrapLbl);
        _wrapBtn.IsChecked = true;
        _wrapBtn.Click += (_, _) => { _wrapLines = _wrapBtn.IsChecked == true; ApplyWrapMode(); };

        _autoScrollBtn = UiKit.MakeCompactIconLabelButton<ToggleButton>("\uE74B", "A", out _autoScrollLbl);
        _autoScrollBtn.IsChecked = true;
        _autoScrollBtn.Click += (_, _) =>
        {
            if (_autoScrollBtn.IsChecked == true) _lastAutoScrolledKey = "";
            Refresh();
        };

        _copyBtn = UiKit.MakeCompactIconLabelButton<Button>("\uE8C8", "C", out _copyLbl);
        _copyBtn.KeyboardAcceleratorPlacementMode = KeyboardAcceleratorPlacementMode.Hidden;
        _copyBtn.KeyboardAccelerators.Add(new KeyboardAccelerator
        {
            Key = VirtualKey.C,
            Modifiers = VirtualKeyModifiers.Control | VirtualKeyModifiers.Shift
        });
        _copyBtn.Click += (_, _) =>
        {
            if (_filteredEntries.Count == 0) return;
            var text = string.Join(Environment.NewLine, _filteredEntries.Select(static e => $"[{e.Timestamp:HH:mm:ss}] [{e.Level.ToUpperInvariant()}] {e.Line}"));
            UiKit.CopyTextWithToast(text, _ctrl, $"Copied {_filteredEntries.Count} log entries.", $"已复制 {_filteredEntries.Count} 条日志。");
        };

        _clearBtn = UiKit.MakeCompactIconLabelButton<Button>("\uE74D", "L", out _clearLbl);
        _clearBtn.Click += (_, _) => { _ctrl.Core.ClearLogs(); Refresh(); };

        (_coreLogLevelCombo, _syncCoreLogLevel) = UiKit.CreateLocalizedComboBox(
            CoreLogLevelOptions, "info", next => _ = OnCoreLogLevelChangedAsync(next), width: -104);
        _coreLogLevelCombo.FontSize = 12;

        _actionsBar = UiKit.HStack(6, _coreLogLevelCombo, _wrapBtn, _autoScrollBtn, _copyBtn, _clearBtn);
        _toolbar = new Grid { ColumnSpacing = 8, Children = { _lvlSelectorBar, _logSearch, _actionsBar } };

        var earlierIcon = UiKit.FluentIcon("\uE74A", 11);
        earlierIcon.Foreground = UiKit.SubtleTextBrush();
        earlierIcon.VerticalAlignment = VerticalAlignment.Center;
        _earlierBtn.Content = UiKit.HStack(6, earlierIcon, _earlierBtnLbl);
        _earlierBtn.Click += (_, _) => ExpandEarlierLogs();

        _logContentPanel.Children.Add(_earlierBtn);
        _logContentPanel.Children.Add(_logStack);
        _logContentPanel.SizeChanged += OnLogContentSizeChanged;

        _logScroll.Content = _logContentPanel;
        _logScroll.ViewChanged += OnLogScrollViewChanged;

        var logHost = new Grid { Padding = new Thickness(2), Children = { _logScroll, _emptyHint } };
        Content = UiKit.VStack(8,
            UiKit.MakePanel(_toolbar, new Thickness(8, 4, 8, 4)),
            UiKit.MakePanel(logHost, new Thickness(6)));

        ApplyResponsiveLayout(ActualWidth > 0 ? ActualWidth : 1024, force: true);
        ApplyStaticLabels(_ctrl.Store.GetSettings().Language);
        ApplyWrapMode(rebind: false);
    }

    private async Task OnCoreLogLevelChangedAsync(string next)
    {
        var prev = AppConstants.NormalizeLogLevel(_ctrl.Store.GetSettings().LogLevel);
        if (string.IsNullOrWhiteSpace(next) || string.Equals(next, prev, StringComparison.OrdinalIgnoreCase))
            return;

        _coreLogLevelCombo.IsEnabled = false;
        try
        {
            await _ctrl.SetLogLevelAsync(next);
            Refresh();
        }
        catch (OperationSupersededException)
        {
            SyncCoreLogLevelSelection(_ctrl.Store.GetSettings().LogLevel, force: true);
        }
        catch (Exception ex)
        {
            SyncCoreLogLevelSelection(prev, force: true);
            _ctrl.RaiseToast(ex.Message, true);
        }
        finally
        {
            _coreLogLevelCombo.IsEnabled = true;
        }
    }

    private void ApplyWrapMode(bool rebind = true)
    {
        _logScroll.HorizontalScrollMode = _wrapLines ? ScrollMode.Disabled : ScrollMode.Auto;
        _logScroll.HorizontalScrollBarVisibility = _wrapLines ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto;
        _logContentPanel.HorizontalAlignment = _logStack.HorizontalAlignment = _wrapLines ? HorizontalAlignment.Stretch : HorizontalAlignment.Left;
        if (_wrapLines)
            _logScroll.ChangeView(0, null, null, disableAnimation: true);

        if (rebind)
        {
            _lastRenderKey = "";
            _lastAutoScrolledKey = "";
            Refresh();
        }
    }

    private void ApplyResponsiveLayout(double width, bool force)
    {
        // Stay on a single row at all desktop widths (>= 640px); stack toolbar cleanly to 2 rows in narrow Snap zones
        var compact = width < 820;
        var stacked = width > 0 && width < 640;
        if (!force && compact == _isCompactWidth && stacked == _isStackedToolbar) return;

        var layoutChanged = force || stacked != _isStackedToolbar;
        _isCompactWidth = compact;
        _isStackedToolbar = stacked;

        if (layoutChanged)
        {
            _toolbar.ColumnDefinitions.Clear();
            _toolbar.RowDefinitions.Clear();
            _toolbar.RowSpacing = stacked ? 6 : 0;
            _toolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            _toolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            if (stacked)
            {
                _toolbar.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                _toolbar.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            }
            else
            {
                _toolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            }

            Grid.SetRow(_lvlSelectorBar, 0); Grid.SetColumn(_lvlSelectorBar, 0); Grid.SetColumnSpan(_lvlSelectorBar, 1);
            Grid.SetRow(_logSearch, 0); Grid.SetColumn(_logSearch, 1); Grid.SetColumnSpan(_logSearch, 1);
            Grid.SetRow(_actionsBar, stacked ? 1 : 0);
            Grid.SetColumn(_actionsBar, stacked ? 0 : 2);
            Grid.SetColumnSpan(_actionsBar, stacked ? 2 : 1);
            _actionsBar.HorizontalAlignment = stacked ? HorizontalAlignment.Left : HorizontalAlignment.Right;
        }

        var lblVis = compact ? Visibility.Collapsed : Visibility.Visible;
        _wrapLbl.Visibility = _autoScrollLbl.Visibility = _copyLbl.Visibility = _clearLbl.Visibility = lblVis;

        var btnPad = compact ? new Thickness(8, 0, 8, 0) : new Thickness(9, 0, 9, 0);
        _wrapBtn.Padding = _autoScrollBtn.Padding = _copyBtn.Padding = _clearBtn.Padding = btnPad;
        _coreLogLevelCombo.MinWidth = compact ? 96 : 104;
        _logSearch.MinWidth = stacked ? 90 : (compact ? 100 : 110);
        _logSearch.MaxWidth = stacked ? double.PositiveInfinity : (compact ? 220 : 360);

        UpdateLogScrollHeight(_viewportHeight);
    }

    private void SyncCoreLogLevelSelection(string rawLevel, bool force = false)
    {
        if (!force && !_coreLogLevelCombo.IsEnabled) return;
        var normalized = AppConstants.NormalizeLogLevel(rawLevel);
        var key = Array.Exists(CoreLogLevelOptions, o => o.Key == normalized) ? normalized : "info";
        _syncCoreLogLevel(_ctrl.Store.GetSettings().Language == "en", key);
    }

    private void ApplyStaticLabels(string lang)
    {
        if (string.Equals(_appliedLabelsLang, lang, StringComparison.OrdinalIgnoreCase))
            return;
        _appliedLabelsLang = lang;

        var isEn = lang == "en";
        var lvlLabels = new string[LevelI18nKeys.Length];
        for (var i = 0; i < LevelI18nKeys.Length; i++)
            lvlLabels[i] = I18n.T(LevelI18nKeys[i], lang);
        _syncLvlBar(lvlLabels, _levelFilter);

        _syncCoreLogLevel(isEn, null);
        SyncCoreLogLevelSelection(_ctrl.Store.GetSettings().LogLevel);
        UiKit.SetA11y(
            _coreLogLevelCombo,
            isEn ? "Core log level" : "内核日志级别",
            isEn
                ? "Switch live core log output level (no restart; near-zero overhead on warn/silent)"
                : "实时切换内核输出日志级别（无需重启；设为警告/静默几乎零开销）");

        UiKit.SetSearchPlaceholder(_logSearch, isEn ? "Search logs..." : "搜索日志...");

        _wrapLbl.Text = isEn ? "Wrap" : "换行";
        UiKit.SetA11y(_wrapBtn, isEn ? "Word wrap" : "自动换行", isEn ? "Toggle word wrap / horizontal scroll (Alt+W)" : "切换自动换行 / 横向滚动 (Alt+W)");

        _autoScrollLbl.Text = I18n.T("logs.autoScroll", lang);
        UiKit.SetA11y(_autoScrollBtn, _autoScrollLbl.Text, $"{_autoScrollLbl.Text} (Alt+A)");
        _copyLbl.Text = isEn ? "Copy" : "复制";
        UiKit.SetA11y(_copyBtn, _copyLbl.Text, isEn ? "Copy filtered logs (Ctrl+Shift+C)" : "复制筛选日志 (Ctrl+Shift+C)");
        _clearLbl.Text = I18n.T("logs.clear", lang);
        UiKit.SetA11y(_clearBtn, _clearLbl.Text, $"{_clearLbl.Text} (Alt+L)");
        _emptyHint.Text = isEn ? "No logs yet." : "暂无日志。";
    }

    private void OnLogContentSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!_pendingAutoScroll || !_isActive || !_initialized || _autoScrollBtn.IsChecked != true)
            return;
        var targetY = _logScroll.ScrollableHeight;
        if (targetY > 0 && Math.Abs(_logScroll.VerticalOffset - targetY) > 1.0)
            _logScroll.ChangeView(_wrapLines ? 0 : null, targetY, null, disableAnimation: true);
    }

    private void OnLogScrollViewChanged(object? sender, ScrollViewerViewChangedEventArgs e)
    {
        if (!_isActive || !_initialized || _isExpandingEarlier || _pendingAutoScroll)
            return;
        if (_logScroll.VerticalOffset > 64)
        {
            _hasCompletedInitialScroll = true;
            return;
        }
        if (!e.IsIntermediate && _hasCompletedInitialScroll && _hiddenEarlierCount > 0 &&
            _logScroll.ScrollableHeight > 0 && _logScroll.VerticalOffset <= 64)
        {
            ExpandEarlierLogs();
        }
    }

    private void ExpandEarlierLogs()
    {
        if (!_isActive || !_initialized || _isExpandingEarlier || _hiddenEarlierCount <= 0)
            return;

        _isExpandingEarlier = true;
        try
        {
            var prevExtent = _logScroll.ExtentHeight;
            var prevOffset = _logScroll.VerticalOffset;
            _visibleLimit = Math.Min(_filteredEntries.Count, _visibleLimit + WindowExpandStep);
            Refresh();
            _logScroll.UpdateLayout();
            var delta = _logScroll.ExtentHeight - prevExtent;
            if (delta > 0)
                _logScroll.ChangeView(null, Math.Max(0, prevOffset + delta), null, disableAnimation: true);
        }
        finally
        {
            _isExpandingEarlier = false;
        }
    }

    public void Refresh()
    {
        if (!_initialized) return;
        var settings = _ctrl.Store.GetSettings();
        var lang = settings.Language;
        var isEn = lang == "en";
        ApplyStaticLabels(lang);
        SyncCoreLogLevelSelection(settings.LogLevel);

        var rawEntries = _ctrl.Core.GetRecentLogs();
        var q = _logSearch.Text.Trim();
        var hasLevel = _levelFilter != "all";
        var hasQuery = !string.IsNullOrEmpty(q);
        List<LogEntry> entries;
        if (!hasLevel && !hasQuery)
        {
            entries = rawEntries;
        }
        else
        {
            entries = new List<LogEntry>(rawEntries.Count);
            for (var i = 0; i < rawEntries.Count; i++)
            {
                var e = rawEntries[i];
                if (hasLevel && e.Level != _levelFilter) continue;
                if (hasQuery && !e.Line.Contains(q, StringComparison.OrdinalIgnoreCase)) continue;
                entries.Add(e);
            }
        }

        var filterKey = $"{_levelFilter}|{q}";
        if (filterKey != _lastFilterKey)
        {
            _lastFilterKey = filterKey;
            _visibleLimit = InitialWindowSize;
            _hasCompletedInitialScroll = false;
        }

        var slice = LogWindowPlanner.ComputeSlice(entries.Count, _visibleLimit);
        var windowStart = slice.WindowStart;
        var visibleCount = slice.VisibleCount;
        _hiddenEarlierCount = slice.HiddenEarlierCount;

        var firstSeq = visibleCount > 0 ? entries[windowStart].Sequence : 0L;
        var lastSeq = visibleCount > 0 ? entries[^1].Sequence : 0L;
        var themeKey = (UiKit.IsDarkTheme ? 1 : 0) | (UiKit.IsHighContrast ? 2 : 0);
        var filterStyleKey = $"{filterKey}|{_wrapLines}|{themeKey}";
        var renderKey = $"{entries.Count}|{windowStart}|{visibleCount}|{firstSeq}|{lastSeq}|{filterStyleKey}|{lang}";

        _emptyHint.Visibility = entries.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (_hiddenEarlierCount > 0)
        {
            var earlierText = isEn
                ? $"Load earlier logs ({_hiddenEarlierCount} more)"
                : $"加载更早日志（还有 {_hiddenEarlierCount} 条）";
            if (_earlierBtnLbl.Text != earlierText)
                _earlierBtnLbl.Text = earlierText;
            _earlierBtn.Visibility = Visibility.Visible;
        }
        else
        {
            _earlierBtn.Visibility = Visibility.Collapsed;
        }

        var scrollKey = entries.Count > 0 ? $"{lastSeq}|{_levelFilter}|{q}|{_wrapLines}" : "";
        if (renderKey == _lastRenderKey)
        {
            if (_autoScrollBtn.IsChecked == true && entries.Count > 0 && scrollKey != _lastAutoScrolledKey)
            {
                _lastAutoScrolledKey = scrollKey;
                RequestScrollToBottom();
            }
            return;
        }

        var sameFilterAndStyle = filterStyleKey == _lastFilterStyleKey;
        _lastFilterStyleKey = filterStyleKey;
        _lastRenderKey = renderKey;
        _filteredEntries = entries;

        SyncVisibleRows(entries, windowStart, visibleCount, sameFilterAndStyle, themeKey);

        if (!_isExpandingEarlier && _autoScrollBtn.IsChecked == true && entries.Count > 0 && scrollKey != _lastAutoScrolledKey)
        {
            _lastAutoScrolledKey = scrollKey;
            RequestScrollToBottom();
        }
    }

    internal readonly record struct LogsDiagnostics(
        int TotalFilteredCount,
        int VisibleRowCount,
        int HiddenEarlierCount,
        int PooledRowCount,
        bool EarlierBannerVisible,
        string EarlierBannerText,
        string WrapLabelText,
        string CopyLabelText,
        long LastRenderedSequence);

    internal LogsDiagnostics GetDiagnosticsSnapshot() => new(
        _filteredEntries.Count,
        _activeRows.Count,
        _hiddenEarlierCount,
        _rowPool.Count,
        _earlierBtn.Visibility == Visibility.Visible,
        _earlierBtnLbl.Text,
        _wrapLbl.Text,
        _copyLbl.Text,
        _activeRows.Count > 0 ? _activeRows[^1].BoundSequence : 0L);

    internal void TriggerExpandEarlierForTest() => ExpandEarlierLogs();

    internal void SetLevelFilterForTest(string level)
    {
        _levelFilter = level;
        Refresh();
    }

    private LogRowElement RentRow() =>
        _rowPool.Count > 0 ? _rowPool.Pop() : new LogRowElement();

    private void SyncVisibleRows(List<LogEntry> entries, int windowStart, int visibleCount, bool sameFilterAndStyle, int themeKey)
    {
        var currentSequences = new long[_activeRows.Count];
        for (var i = 0; i < _activeRows.Count; i++)
            currentSequences[i] = _activeRows[i].BoundSequence;

        var plan = LogWindowPlanner.PlanSync(currentSequences, entries, windowStart, visibleCount, sameFilterAndStyle);
        switch (plan.Kind)
        {
            case LogWindowSyncKind.Clear:
                ReleaseAllLogRows();
                return;

            case LogWindowSyncKind.AppendTail:
                for (var i = plan.AppendFromOffset; i < visibleCount; i++)
                {
                    var row = RentRow();
                    row.BindIfChanged(entries[windowStart + i], _wrapLines, themeKey);
                    _activeRows.Add(row);
                    _logStack.Children.Add(row);
                }
                return;

            case LogWindowSyncKind.PrependHead:
                for (var i = 0; i < plan.PrependCount; i++)
                {
                    var row = RentRow();
                    row.BindIfChanged(entries[windowStart + i], _wrapLines, themeKey);
                    _activeRows.Insert(i, row);
                    _logStack.Children.Insert(i, row);
                }
                return;

            case LogWindowSyncKind.SlideRingBuffer:
                for (var k = 0; k < plan.RemoveFromHeadCount; k++)
                {
                    var evicted = _activeRows[0];
                    _activeRows.RemoveAt(0);
                    _logStack.Children.RemoveAt(0);
                    ReturnRowToPool(evicted);
                }
                for (var i = plan.AppendFromOffset; i < visibleCount; i++)
                {
                    var row = RentRow();
                    row.BindIfChanged(entries[windowStart + i], _wrapLines, themeKey);
                    _activeRows.Add(row);
                    _logStack.Children.Add(row);
                }
                return;
        }

        // General path: resize pooled rows to visibleCount and bind changed entries
        while (_activeRows.Count > visibleCount)
        {
            var lastIdx = _activeRows.Count - 1;
            var row = _activeRows[lastIdx];
            _activeRows.RemoveAt(lastIdx);
            _logStack.Children.RemoveAt(lastIdx);
            ReturnRowToPool(row);
        }

        while (_activeRows.Count < visibleCount)
        {
            var row = RentRow();
            _activeRows.Add(row);
            _logStack.Children.Add(row);
        }

        for (var i = 0; i < visibleCount; i++)
            _activeRows[i].BindIfChanged(entries[windowStart + i], _wrapLines, themeKey);
    }

    private void RequestScrollToBottom()
    {
        _pendingAutoScroll = true;
        var gen = _navGeneration;
        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            if (!_isActive || !_initialized || gen != _navGeneration) return;
            if (_autoScrollBtn.IsChecked == true)
            {
                var targetY = _logScroll.ScrollableHeight;
                if (Math.Abs(_logScroll.VerticalOffset - targetY) > 1.0)
                    _logScroll.ChangeView(_wrapLines ? 0 : null, targetY, null, disableAnimation: true);
            }
            _pendingAutoScroll = false;
            _hasCompletedInitialScroll = true;
        });
    }

    private sealed partial class LogRowElement : Grid
    {
        private readonly TextBlock _timeText = new()
        {
            Width = 64,
            FontSize = 11.5,
            FontFamily = UiKit.MonoFontFamily,
            Foreground = UiKit.SubtleTextBrush(),
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 2, 0, 0)
        };
        private readonly TextBlock _lvlBadgeText = new()
        {
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        private readonly Border _lvlBadge = new()
        {
            MinWidth = 44,
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(6, 1.5, 6, 1.5),
            VerticalAlignment = VerticalAlignment.Top,
            HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(0, 1, 0, 0)
        };
        private readonly TextBlock _msgText = new()
        {
            FontSize = 12,
            FontFamily = UiKit.MonoFontFamily,
            Foreground = UiKit.PrimaryTextBrush(),
            TextWrapping = TextWrapping.Wrap,
            TextTrimming = TextTrimming.None,
            VerticalAlignment = VerticalAlignment.Top,
            IsTextSelectionEnabled = false
        };
        private bool _appliedWrap = true;
        private long _boundSeq = -1;
        private string? _boundLevel;
        private int _boundThemeKey = -1;

        public long BoundSequence => _boundSeq;

        public LogRowElement()
        {
            Padding = new Thickness(6, 3, 6, 3);
            Background = UiKit.BrushOf(Microsoft.UI.Colors.Transparent);
            _lvlBadge.Child = _lvlBadgeText;
            UiKit.InitCols(this, "Auto,Auto,1*", 8, _timeText, _lvlBadge, _msgText);

            // Defer DirectWrite text-selection & UIA TextPattern setup until the user actually interacts with a row.
            PointerEntered += OnEnableSelection;
            PointerPressed += OnEnableSelection;
        }

        private void OnEnableSelection(object sender, PointerRoutedEventArgs e)
        {
            if (!_msgText.IsTextSelectionEnabled)
                _msgText.IsTextSelectionEnabled = true;
        }

        public void ResetForPool()
        {
            _boundSeq = -1;
            if (_msgText.IsTextSelectionEnabled)
                _msgText.IsTextSelectionEnabled = false;
        }

        public void BindIfChanged(LogEntry e, bool wrapLines, int themeKey)
        {
            if (_boundSeq == e.Sequence && _appliedWrap == wrapLines && _boundThemeKey == themeKey)
                return;

            var styleChanged = _boundThemeKey != themeKey || !string.Equals(_boundLevel, e.Level, StringComparison.Ordinal);
            _boundSeq = e.Sequence;
            _boundThemeKey = themeKey;
            _boundLevel = e.Level;

            if (_appliedWrap != wrapLines)
            {
                _appliedWrap = wrapLines;
                ColumnDefinitions[2].Width = wrapLines ? new GridLength(1, GridUnitType.Star) : GridLength.Auto;
                _msgText.TextWrapping = wrapLines ? TextWrapping.Wrap : TextWrapping.NoWrap;
            }

            _timeText.Text = e.Timestamp.ToString("HH:mm:ss");
            _msgText.Text = e.Line;

            if (styleChanged)
            {
                _timeText.Foreground = UiKit.SubtleTextBrush();
                var (tag, status) = e.Level switch
                {
                    "error" => ("ERR", "fail"),
                    "warning" => ("WRN", "warn"),
                    "debug" => ("DBG", "neutral"),
                    _ => ("INF", "accent")
                };
                UiKit.ApplyBadgeStyle(_lvlBadge, _lvlBadgeText, tag, status);
                _msgText.Foreground = e.Level == "error" ? UiKit.BrushOf(UiKit.AccessibleDangerColor()) : UiKit.PrimaryTextBrush();
            }
        }
    }
}
