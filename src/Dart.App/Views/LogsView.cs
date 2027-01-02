using System.Text;
using Dart.App.Helpers;
using Dart.Core.Localization;
using Dart.Core.Models;
using Dart.Core.Runtime;
using Dart.Core.Storage;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Navigation;
using Windows.System;
using static System.Math;
using static Dart.App.Helpers.UiKit;
using static Microsoft.UI.Xaml.Visibility;
using DQP = Microsoft.UI.Dispatching.DispatcherQueuePriority;
using HAlign = Microsoft.UI.Xaml.HorizontalAlignment;
using VAlign = Microsoft.UI.Xaml.VerticalAlignment;

namespace Dart.App.Views;

[Bindable]
public sealed partial class LogsView : ShellPageBase {
    private const int InitialWindowSize = 60, WindowExpandStep = 80, MaxActivePoolSize = 120, MaxInactivePoolSize = 80;
    private static readonly (string Key, string Zh, string En)[] CoreLogLevelOptions = [
        ("silent", "内核: 静默", "Core: Silent"), ("error", "内核: 错误", "Core: Error"), ("warn", "内核: 警告", "Core: Warn"),
        ("info", "内核: 信息", "Core: Info"), ("debug", "内核: 调试", "Core: Debug"), ("trace", "内核: 追踪", "Core: Trace")];
    private static readonly (string Key, string? Glyph)[] LevelSpecs =
        [("all", null), ("debug", null), ("info", null), ("warning", null), ("error", null)];
    private static readonly string[] LevelI18nKeys = ["logs.all", "logs.debug", "logs.info", "logs.warn", "logs.error"];

    private SelectorBar _lvlSelectorBar = null!;
    private ComboBox _coreLogLevelCombo = null!;
    private Action<bool, string?> _syncCoreLogLevel = null!;
    private AutoSuggestBox _logSearch = null!;
    private SearchInputDebouncer? _searchDebouncer;
    private ToggleButton _autoScrollBtn = null!;
    private TextBlock _wrapLbl = null!, _copyLbl = null!;
    private TextBlock[] _actionLabels = [];
    private Control[] _actionBtns = [];
    private Grid _toolbar = null!;
    private StackPanel _actionsBar = null!;
    private readonly ScrollViewer _logScroll = new() {
        MinHeight = 180, Height = 480, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        HorizontalScrollMode = ScrollMode.Disabled, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
    };
    private readonly StackPanel _logContentPanel = new() { Spacing = 4, HorizontalAlignment = HAlign.Stretch },
        _logStack = new() { Spacing = 2, HorizontalAlignment = HAlign.Stretch };
    private readonly Button _earlierBtn = new() {
        Height = 28, MinHeight = 28, Padding = new(10, 0, 10, 0), Margin = new(6, 2, 6, 2),
        CornerRadius = new(6), HorizontalAlignment = HAlign.Left, Visibility = Collapsed
    };
    private readonly TextBlock _earlierBtnLbl = Txt(size: 11.5, subtle: true),
        _emptyHint = new() { FontSize = 12.5, Foreground = SubtleTextBrush(), Margin = new(16), Visibility = Collapsed };
    private readonly List<LogRowElement> _activeRows = [];
    private readonly Stack<LogRowElement> _rowPool = new();
    private readonly List<long> _seqScratch = new(InitialWindowSize);
    private readonly List<LogEntry> _filteredScratch = new(256);
    private IReadOnlyList<LogEntry> _filteredEntries = [];
    private string _levelFilter = "all", _lastFilterKey = "", _lastFilterStyleKey = "", _lastRenderKey = "",
        _lastAutoScrolledKey = "", _lastIncFilterKey = "";
    private string? _appliedLabelsLang;
    private long _lastFilteredRawSeq = -1, _lastFilteredFirstSeq = -1;
    private int _navGeneration, _visibleLimit = InitialWindowSize, _hiddenEarlierCount, _labelMode = -1;
    private bool _isStackedToolbar, _wrapLines = true, _pendingAutoScroll, _hasCompletedInitialScroll, _isExpandingEarlier;
    public override string TabKey => "logs";
    public LogsView() => NavigationCacheMode = NavigationCacheMode.Enabled;
    public override bool FocusSearchBox() => Initialized && _logSearch.Focus(FocusState.Keyboard);
    protected override Task RefreshCoreAsync(CoreRuntimeStatus? s, bool f) { if (IsPageActive) Refresh(); return Task.CompletedTask; }
    protected override void OnViewportHeightChanged(double h) => UpdateLogScrollHeight(h);
    protected override void OnViewReady() { ApplyStaticLabels(Lang); ApplyWrapMode(false); }
    protected override void OnPageEntered(NavigationEventArgs e, bool wasInit) {
        var gen = ++_navGeneration; ResetTransientRenderState();
        DispatcherQueue.TryEnqueue(DQP.Normal, () => { if (IsPageActive && Initialized && gen == _navGeneration) Refresh(); });
    }
    protected override void OnPageLeft() {
        _searchDebouncer?.Cancel();
        _navGeneration++; ResetTransientRenderState();
        _lastFilterKey = _lastFilterStyleKey = _lastIncFilterKey = "";
        (_lastFilteredRawSeq, _lastFilteredFirstSeq, _filteredEntries) = (-1, -1, []);
        _filteredScratch.Clear();
        if (!Initialized) return;
        _emptyHint.Visibility = _earlierBtn.Visibility = Collapsed;
        // Preserve off-page pooled rows (1..80) for warm cache re-entry and UiSelfTestRunner assertion
        ReleaseAllLogRows(MaxInactivePoolSize);
    }
    protected override void OnPageUnloaded() => _searchDebouncer?.Cancel();
    private void ResetTransientRenderState() {
        (_visibleLimit, _hiddenEarlierCount) = (InitialWindowSize, 0);
        _pendingAutoScroll = _hasCompletedInitialScroll = _isExpandingEarlier = false;
        _lastRenderKey = _lastAutoScrolledKey = "";
    }
    private void ReleaseAllLogRows(int maxPool = MaxActivePoolSize) {
        _logStack.Children.Clear();
        foreach (var r in _activeRows) { r.ResetForPool(); if (_rowPool.Count < maxPool) _rowPool.Push(r); }
        _activeRows.Clear();
    }
    private void RemoveActiveRowAt(int idx) {
        var row = _activeRows[idx];
        _activeRows.RemoveAt(idx); _logStack.Children.RemoveAt(idx);
        row.ResetForPool(); if (_rowPool.Count < MaxActivePoolSize) _rowPool.Push(row);
    }
    private void UpdateLogScrollHeight(double h) {
        var nextH = Max(180, h - (_isStackedToolbar ? 116.0 : 78.0));
        if (Abs(_logScroll.Height - nextH) > 0.5) _logScroll.Height = nextH;
    }
    protected override void BuildView() {
        (_lvlSelectorBar, _, var syncLvlBar) = CreateSelectorBar(LevelSpecs, _levelFilter,
            (k, _) => { _searchDebouncer?.Cancel(); _levelFilter = k; Refresh(); }, itemPadding: new(9, 4, 9, 4));
        Id(_lvlSelectorBar, "LogsLevelBar");
        _logSearch = Id(CreateSearchBox("搜索关键词..."), "LogsSearchBox");
        (_logSearch.MinWidth, _logSearch.MaxWidth, _logSearch.HorizontalAlignment) = (90, 360, HAlign.Stretch);
        _searchDebouncer = new(DispatcherQueue, () => { if (Initialized && IsPageActive) Refresh(); });
        _logSearch.TextChanged += (s, a) => _searchDebouncer.HandleTextChanged(s, a);
        _logSearch.QuerySubmitted += (_, _) => _searchDebouncer.FlushNow();
        var wrapBtn = MakeCompactIconLabelButton<ToggleButton>("\uE751", "W", out _wrapLbl); wrapBtn.IsChecked = true;
        wrapBtn.Click += (_, _) => { _wrapLines = wrapBtn.IsChecked == true; ApplyWrapMode(); };
        (_autoScrollBtn = MakeCompactIconLabelButton<ToggleButton>("\uE74B", "A", out var autoLbl)).IsChecked = true;
        _autoScrollBtn.Click += (_, _) => { if (_autoScrollBtn.IsChecked == true) _lastAutoScrolledKey = ""; Refresh(); };
        var copyBtn = Id(MakeCompactIconLabelButton<Button>("\uE8C8", "C", out _copyLbl), "LogsCopyButton");
        AddHiddenAccelerator(copyBtn, VirtualKey.C, VirtualKeyModifiers.Control | VirtualKeyModifiers.Shift);
        copyBtn.Click += (_, _) => CopyFilteredLogs();
        var exportBtn = Id(MakeCompactIconLabelButton<Button>("\uE74E", "E", out var exportLbl), "LogsExportButton");
        exportBtn.Click += async (_, _) => await ExportFilteredLogsAsync(exportBtn);
        var openFolderBtn = Id(MakeCompactIconLabelButton<Button>("\uE838", "O", out var folderLbl), "LogsOpenFolderButton");
        openFolderBtn.Click += (_, _) => OpenLogsFolder();
        var clearBtn = Id(MakeCompactIconLabelButton<Button>("\uE74D", "L", out var clearLbl), "LogsClearButton");
        clearBtn.Click += (_, _) => { _searchDebouncer?.Cancel(); Ctrl.Core.ClearLogs(); Refresh(); };
        (_actionLabels, _actionBtns) = (
            [_wrapLbl, autoLbl, _copyLbl, exportLbl, folderLbl, clearLbl],
            [wrapBtn, _autoScrollBtn, copyBtn, exportBtn, openFolderBtn, clearBtn]);
        (_coreLogLevelCombo, _syncCoreLogLevel) = CreateLocalizedComboBox(
            CoreLogLevelOptions, "info", next => _ = OnCoreLogLevelChangedAsync(next), -104);
        _coreLogLevelCombo.FontSize = 12;
        _actionsBar = HStack(6, _coreLogLevelCombo, wrapBtn, _autoScrollBtn, copyBtn, exportBtn, openFolderBtn, clearBtn);
        _toolbar = new() { ColumnSpacing = 8, Children = { _lvlSelectorBar, _logSearch, _actionsBar } };
        OnLoc((lang, en) => {
            syncLvlBar(Array.ConvertAll(LevelI18nKeys, k => I18n.T(k, lang)), _levelFilter);
            _syncCoreLogLevel(en, null); SyncCoreLogLevelSelection(Ctrl.Store.GetSettings().LogLevel);
            SetA11y(_coreLogLevelCombo, en ? "Core log level" : "内核日志级别", en
                ? "Switch live core log output level (no restart; near-zero overhead on warn/silent)"
                : "实时切换内核输出日志级别（无需重启；设为警告/静默几乎零开销）");
            SetSearchPlaceholder(_logSearch, en ? "Search logs..." : "搜索日志...");
            (_wrapLbl.Text, autoLbl.Text, _copyLbl.Text, exportLbl.Text, folderLbl.Text, clearLbl.Text, _emptyHint.Text) =
                (en ? "Wrap" : "换行", I18n.T("logs.autoScroll", lang), en ? "Copy" : "复制",
                 I18n.T("logs.export", lang), I18n.T("logs.openFolder", lang),
                 I18n.T("logs.clear", lang), en ? "No logs yet." : "暂无日志。");
            SetA11y(wrapBtn, en ? "Word wrap" : "自动换行",
                en ? "Toggle word wrap / horizontal scroll (Alt+W)" : "切换自动换行 / 横向滚动 (Alt+W)");
            SetA11y(_autoScrollBtn, autoLbl.Text, $"{autoLbl.Text} (Alt+A)");
            SetA11y(copyBtn, _copyLbl.Text, en ? "Copy filtered logs (Ctrl+Shift+C)" : "复制筛选日志 (Ctrl+Shift+C)");
            SetA11y(exportBtn, exportLbl.Text, en ? "Export filtered logs to file (Alt+E)" : "导出筛选日志到文件 (Alt+E)");
            SetA11y(openFolderBtn, folderLbl.Text, en ? "Open logs & data folder (Alt+O)" : "打开日志与数据目录 (Alt+O)");
            SetA11y(clearBtn, clearLbl.Text, $"{clearLbl.Text} (Alt+L)");
        });
        var earlierIcon = Align(FluentIcon("\uE74A", 11), v: VAlign.Center);
        (earlierIcon.Foreground, _earlierBtn.Content) = (SubtleTextBrush(), HStack(6, earlierIcon, _earlierBtnLbl));
        _earlierBtn.Click += (_, _) => ExpandEarlierLogs();
        AddTo(_logContentPanel, _earlierBtn, _logStack);
        _logContentPanel.SizeChanged += OnLogContentSizeChanged;
        _logScroll.Content = _logContentPanel; _logScroll.ViewChanged += OnLogScrollViewChanged;
        Content = VStack(8, MakePanel(_toolbar, new(8, 4, 8, 4)),
            MakePanel(new Grid { Padding = new(2), Children = { _logScroll, _emptyHint } }, new(6)));
    }
    private void CopyFilteredLogs() {
        if (_filteredEntries.Count == 0) return;
        var sb = new StringBuilder(_filteredEntries.Count * 72);
        for (var i = 0; i < _filteredEntries.Count; i++) {
            if (i > 0) sb.AppendLine();
            var e = _filteredEntries[i];
            sb.Append('[').Append(LogRowElement.FormatTime(e.Timestamp))
              .Append("] [").Append(e.Level.ToUpperInvariant()).Append("] ").Append(e.Line);
        }
        CopyWithToast(sb.ToString(), $"Copied {_filteredEntries.Count} log entries.", $"已复制 {_filteredEntries.Count} 条日志。");
    }
    private async Task ExportFilteredLogsAsync(Button exportBtn) {
        if (_filteredEntries.Count == 0) {
            Toast("No logs to export.", "当前没有可导出的日志。");
            return;
        }
        exportBtn.IsEnabled = false;
        try {
            var snapshot = _filteredEntries.ToArray();
            var path = await PickSaveFileAsync(Shell,
                $"dart-logs-{DateTime.Now:yyyyMMdd-HHmmss}.log", ".log", "Log File");
            if (string.IsNullOrEmpty(path)) return;
            await Task.Run(() => {
                var text = LogWindowPlanner.FormatEntriesForExport(snapshot, Ctrl.Toolbox.RedactForExport);
                FileUtils.WriteTextAtomic(path, text);
            });
            Toast($"Exported {snapshot.Length} log entries to {path}", $"已导出 {snapshot.Length} 条日志到 {path}");
        } catch (Exception ex) {
            Ctrl.RaiseToast(ex.Message, true);
        } finally {
            exportBtn.IsEnabled = true;
        }
    }
    private void OpenLogsFolder() {
        var dir = Ctrl.Store.RootDirectory;
        try {
            Directory.CreateDirectory(dir);
            TryOpenShellTarget(dir);
        } catch (Exception ex) {
            Ctrl.RaiseToast(ex.Message, true);
        }
    }
    private async Task OnCoreLogLevelChangedAsync(string next) {
        var prev = AppConstants.NormalizeLogLevel(Ctrl.Store.GetSettings().LogLevel);
        if (string.IsNullOrWhiteSpace(next) || EqI(next, prev)) return;
        _coreLogLevelCombo.IsEnabled = false;
        try { await Ctrl.SetLogLevelAsync(next); Refresh(); } catch (OperationSupersededException) { SyncCoreLogLevelSelection(Ctrl.Store.GetSettings().LogLevel, true); } catch (Exception ex) { SyncCoreLogLevelSelection(prev, true); Ctrl.RaiseToast(ex.Message, true); } finally { _coreLogLevelCombo.IsEnabled = true; }
    }
    private void ApplyWrapMode(bool rebind = true) {
        _logScroll.HorizontalScrollMode = _wrapLines ? ScrollMode.Disabled : ScrollMode.Auto;
        _logScroll.HorizontalScrollBarVisibility = _wrapLines ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto;
        _logContentPanel.HorizontalAlignment = _logStack.HorizontalAlignment = _wrapLines ? HAlign.Stretch : HAlign.Left;
        if (_wrapLines) _logScroll.ChangeView(0, null, null, disableAnimation: true);
        if (rebind) { _lastRenderKey = _lastAutoScrolledKey = ""; Refresh(); }
    }
    protected override void OnResponsiveWidthChanged(double width, bool force) {
        var stacked = width > 0 && width < 720;
        var labelMode = stacked ? (width >= 480 ? 1 : 0) : (width >= 1140 ? 2 : width >= 920 ? 1 : 0);
        if (!force && labelMode == _labelMode && stacked == _isStackedToolbar) return;
        var layoutChanged = force || stacked != _isStackedToolbar;
        (_labelMode, _isStackedToolbar) = (labelMode, stacked);
        if (layoutChanged) {
            SetCols(_toolbar, stacked ? "Auto,1*" : "Auto,1*,Auto", stacked ? 2 : 0);
            (_toolbar.RowSpacing, _actionsBar.HorizontalAlignment) = (stacked ? 4 : 0, stacked ? HAlign.Left : HAlign.Right);
            _actionsBar.Margin = stacked ? new(0, 0, 0, 6) : new(0);
            SetPos(_lvlSelectorBar, 0, 0); SetPos(_logSearch, 0, 1);
            SetPos(_actionsBar, stacked ? 1 : 0, stacked ? 0 : 2, stacked ? 2 : 1);
        }
        for (var i = 0; i < _actionLabels.Length; i++) {
            var show = labelMode == 2 || (labelMode == 1 && i < 2);
            SetVis(_actionLabels[i], show);
            _actionBtns[i].Padding = new(show ? 9 : 8, 0, show ? 9 : 8, 0);
        }
        (_coreLogLevelCombo.MinWidth, _logSearch.MinWidth, _logSearch.MaxWidth) =
            (labelMode == 2 ? 104 : 96, 90, stacked ? double.PositiveInfinity : 360);
        UpdateLogScrollHeight(LastViewportHeight);
    }
    private void SyncCoreLogLevelSelection(string rawLevel, bool force = false) {
        if (!force && !_coreLogLevelCombo.IsEnabled) return;
        var norm = AppConstants.NormalizeLogLevel(rawLevel);
        _syncCoreLogLevel(IsEn, Array.Exists(CoreLogLevelOptions, o => o.Key == norm) ? norm : "info");
    }
    private void ApplyStaticLabels(string lang) { if (!EqI(_appliedLabelsLang, lang)) { _appliedLabelsLang = lang; ApplyLoc(lang); } }
    private void OnLogContentSizeChanged(object sender, SizeChangedEventArgs e) {
        if (!_pendingAutoScroll || !IsPageActive || !Initialized || _autoScrollBtn.IsChecked != true) return;
        var targetY = _logScroll.ScrollableHeight;
        if (targetY > 0 && Abs(_logScroll.VerticalOffset - targetY) > 1.0)
            _logScroll.ChangeView(_wrapLines ? 0 : null, targetY, null, disableAnimation: true);
    }
    private void OnLogScrollViewChanged(object? sender, ScrollViewerViewChangedEventArgs e) {
        if (!IsPageActive || !Initialized || _isExpandingEarlier || _pendingAutoScroll) return;
        if (_logScroll.VerticalOffset > 64) { _hasCompletedInitialScroll = true; return; }
        if (!e.IsIntermediate && _hasCompletedInitialScroll && _hiddenEarlierCount > 0 &&
            _logScroll.ScrollableHeight > 0 && _logScroll.VerticalOffset <= 64) ExpandEarlierLogs();
    }
    private void ExpandEarlierLogs() {
        if (!IsPageActive || !Initialized || _isExpandingEarlier || _hiddenEarlierCount <= 0) return;
        _isExpandingEarlier = true;
        try {
            double prevExtent = _logScroll.ExtentHeight, prevOffset = _logScroll.VerticalOffset;
            _visibleLimit = Min(_filteredEntries.Count, _visibleLimit + WindowExpandStep);
            Refresh(); _logScroll.UpdateLayout();
            var delta = _logScroll.ExtentHeight - prevExtent;
            if (delta > 0) _logScroll.ChangeView(null, Max(0, prevOffset + delta), null, disableAnimation: true);
        } finally { _isExpandingEarlier = false; }
    }
    private IReadOnlyList<LogEntry> FilterLogsIncremental(List<LogEntry> raw, string filterKey, string q) {
        bool hasLevel = _levelFilter != "all", hasQuery = q.Length > 0;
        if (!hasLevel && !hasQuery) { (_lastIncFilterKey, _lastFilteredRawSeq, _lastFilteredFirstSeq) = ("", -1, -1); return raw; }
        if (raw.Count == 0) {
            _filteredScratch.Clear(); (_lastIncFilterKey, _lastFilteredRawSeq, _lastFilteredFirstSeq) = (filterKey, -1, -1);
            return _filteredScratch;
        }
        long firstRawSeq = raw[0].Sequence, lastRawSeq = raw[^1].Sequence;
        var start = 0;
        if (filterKey == _lastIncFilterKey && _lastFilteredRawSeq >= 0
            && firstRawSeq >= _lastFilteredFirstSeq && lastRawSeq >= _lastFilteredRawSeq) {
            var drop = 0; while (drop < _filteredScratch.Count && _filteredScratch[drop].Sequence < firstRawSeq) drop++;
            if (drop > 0) _filteredScratch.RemoveRange(0, drop);
            start = raw.Count; while (start > 0 && raw[start - 1].Sequence > _lastFilteredRawSeq) start--;
        } else _filteredScratch.Clear();
        for (var i = start; i < raw.Count; i++) {
            var e = raw[i];
            if ((!hasLevel || e.Level == _levelFilter) && (!hasQuery || e.Line.Contains(q, StringComparison.OrdinalIgnoreCase)))
                _filteredScratch.Add(e);
        }
        (_lastIncFilterKey, _lastFilteredFirstSeq, _lastFilteredRawSeq) = (filterKey, firstRawSeq, lastRawSeq);
        return _filteredScratch;
    }
    private void TryAutoScroll(string scrollKey, bool allow) {
        if (!allow || _autoScrollBtn.IsChecked != true || scrollKey == _lastAutoScrolledKey) return;
        (_lastAutoScrolledKey, _pendingAutoScroll, var gen) = (scrollKey, true, _navGeneration);
        DispatcherQueue.TryEnqueue(DQP.Low, () => {
            if (!IsPageActive || !Initialized || gen != _navGeneration) return;
            if (_autoScrollBtn.IsChecked == true && Abs(_logScroll.VerticalOffset - _logScroll.ScrollableHeight) > 1.0)
                _logScroll.ChangeView(_wrapLines ? 0 : null, _logScroll.ScrollableHeight, null, disableAnimation: true);
            (_pendingAutoScroll, _hasCompletedInitialScroll) = (false, true);
        });
    }
    public void Refresh() {
        if (!Initialized) return;
        var (lvl, q) = (Ctrl.Store.GetSettings(), _logSearch.Text.Trim());
        var (lang, en) = (lvl.Language, lvl.Language == "en");
        ApplyStaticLabels(lang); SyncCoreLogLevelSelection(lvl.LogLevel);
        var filterKey = $"{_levelFilter}|{q}";
        if (filterKey != _lastFilterKey)
            (_lastFilterKey, _visibleLimit, _hasCompletedInitialScroll) = (filterKey, InitialWindowSize, false);
        var entries = FilterLogsIncremental(Ctrl.Core.GetRecentLogs(), filterKey, q);
        var slice = LogWindowPlanner.ComputeSlice(entries.Count, _visibleLimit);
        var (winStart, visCount) = (slice.WindowStart, slice.VisibleCount); _hiddenEarlierCount = slice.HiddenEarlierCount;
        long firstSeq = visCount > 0 ? entries[winStart].Sequence : 0L, lastSeq = visCount > 0 ? entries[^1].Sequence : 0L;
        var (themeKey, filterStyleKey) = (ThemeKey, $"{filterKey}|{_wrapLines}|{ThemeKey}");
        var renderKey = $"{entries.Count}|{winStart}|{visCount}|{firstSeq}|{lastSeq}|{filterStyleKey}|{lang}";
        SetVis(_emptyHint, entries.Count == 0); SetVis(_earlierBtn, _hiddenEarlierCount > 0);
        if (_hiddenEarlierCount > 0)
            SetText(_earlierBtnLbl, en ? $"Load earlier logs ({_hiddenEarlierCount} more)" : $"加载更早日志（还有 {_hiddenEarlierCount} 条）");
        var scrollKey = entries.Count > 0 ? $"{lastSeq}|{_levelFilter}|{q}|{_wrapLines}" : "";
        if (renderKey == _lastRenderKey) { TryAutoScroll(scrollKey, entries.Count > 0); return; }
        var sameFilterAndStyle = filterStyleKey == _lastFilterStyleKey;
        (_lastFilterStyleKey, _lastRenderKey, _filteredEntries) = (filterStyleKey, renderKey, entries);
        SyncVisibleRows(entries, winStart, visCount, sameFilterAndStyle, themeKey);
        TryAutoScroll(scrollKey, !_isExpandingEarlier && entries.Count > 0);
    }
    internal readonly record struct LogsDiagnostics(int TotalFilteredCount, int VisibleRowCount, int HiddenEarlierCount,
        int PooledRowCount, bool EarlierBannerVisible, string EarlierBannerText, string WrapLabelText,
        string CopyLabelText, long LastRenderedSequence);
    internal LogsDiagnostics GetDiagnosticsSnapshot() => new(_filteredEntries.Count, _activeRows.Count, _hiddenEarlierCount,
        _rowPool.Count, _earlierBtn.Visibility == Visible, _earlierBtnLbl.Text, _wrapLbl.Text, _copyLbl.Text,
        _activeRows.Count > 0 ? _activeRows[^1].BoundSequence : 0L);
    internal void TriggerExpandEarlierForTest() => ExpandEarlierLogs();
    internal void SetLevelFilterForTest(string level) { _levelFilter = level; Refresh(); }
    internal bool IsToolbarUnclippedForTest(out string diag) {
        _toolbar.UpdateLayout();
        double tbW = _toolbar.ActualWidth, lvlW = _lvlSelectorBar.ActualWidth,
            srchW = _logSearch.ActualWidth, actW = _actionsBar.ActualWidth;
        if (tbW <= 0 || lvlW <= 0 || srchW <= 0 || actW <= 0) {
            diag = $"zero-size tb={tbW:0.#} lvl={lvlW:0.#} srch={srchW:0.#} act={actW:0.#}";
            return false;
        }
        double lvlX = _lvlSelectorBar.TransformToVisual(_toolbar).TransformPoint(new(0, 0)).X,
            srchX = _logSearch.TransformToVisual(_toolbar).TransformPoint(new(0, 0)).X,
            actX = _actionsBar.TransformToVisual(_toolbar).TransformPoint(new(0, 0)).X;
        double lvlR = lvlX + lvlW, srchR = srchX + srchW, actR = actX + actW;
        var minSrch = _isStackedToolbar ? 88.0 : 94.0;
        var ok = lvlX >= -1.0 && lvlR <= srchX + 1.0
            && srchR <= tbW + 1.5 && actR <= tbW + 1.5
            && (_isStackedToolbar || srchR <= actX + 1.0)
            && srchW >= minSrch;
        diag = $"mode={_labelMode} stacked={_isStackedToolbar} tb={tbW:0.#} lvl=[{lvlX:0.#}..{lvlR:0.#}] srch=[{srchX:0.#}..{srchR:0.#}](w={srchW:0.#}) act=[{actX:0.#}..{actR:0.#}]";
        return ok;
    }
    private LogRowElement Rent(LogEntry e, int tk) {
        var r = _rowPool.Count > 0 ? _rowPool.Pop() : new LogRowElement();
        r.BindIfChanged(e, _wrapLines, tk); return r;
    }
    private void AppendRows(IReadOnlyList<LogEntry> es, int ws, int from, int vis, int tk) {
        for (var i = from; i < vis; i++) {
            var r = Rent(es[ws + i], tk);
            _activeRows.Add(r); _logStack.Children.Add(r);
        }
    }
    private void SyncVisibleRows(IReadOnlyList<LogEntry> es, int ws, int vis, bool sameFilterAndStyle, int tk) {
        _seqScratch.Clear();
        for (var i = 0; i < _activeRows.Count; i++) _seqScratch.Add(_activeRows[i].BoundSequence);
        var plan = LogWindowPlanner.PlanSync(_seqScratch, es, ws, vis, sameFilterAndStyle);
        switch (plan.Kind) {
            case LogWindowSyncKind.Clear: ReleaseAllLogRows(); return;
            case LogWindowSyncKind.PrependHead:
                for (var i = 0; i < plan.PrependCount; i++) {
                    var r = Rent(es[ws + i], tk);
                    _activeRows.Insert(i, r); _logStack.Children.Insert(i, r);
                }
                return;
            case LogWindowSyncKind.SlideRingBuffer:
                for (var k = 0; k < plan.RemoveFromHeadCount; k++) RemoveActiveRowAt(0);
                goto case LogWindowSyncKind.AppendTail;
            case LogWindowSyncKind.AppendTail: AppendRows(es, ws, plan.AppendFromOffset, vis, tk); return;
        }
        while (_activeRows.Count > vis) RemoveActiveRowAt(_activeRows.Count - 1);
        for (var i = 0; i < _activeRows.Count; i++) _activeRows[i].BindIfChanged(es[ws + i], _wrapLines, tk);
        AppendRows(es, ws, _activeRows.Count, vis, tk);
    }

    private sealed partial class LogRowElement : Grid {
        private static int _cachedSecOfDay = -1;
        private static string _cachedTimeStr = "";
        private readonly TextBlock _timeText = Align(Txt(size: 11.5, subtle: true, mono: true), v: VAlign.Top),
            _msgText = Align(Txt(size: 12, mono: true, wrap: true), v: VAlign.Top);
        private readonly BadgeSlot _lvlBadge = new(centerLabel: true) {
            MinWidth = 44, VerticalAlignment = VAlign.Top, HorizontalAlignment = HAlign.Left, Margin = new(0, 1, 0, 0)
        };
        private bool _appliedWrap = true;
        private long _boundSeq = -1;
        private string? _boundLevel;
        private int _boundThemeKey = -1;
        public long BoundSequence => _boundSeq;
        public static string FormatTime(DateTimeOffset ts) {
            var sec = ts.Hour * 3600 + ts.Minute * 60 + ts.Second;
            if (sec == _cachedSecOfDay) return _cachedTimeStr;
            _cachedSecOfDay = sec; return _cachedTimeStr = ts.ToString("HH:mm:ss");
        }
        public LogRowElement() {
            (Padding, Background, _timeText.Width, _timeText.Margin) = (new(6, 3, 6, 3), TransparentBrush, 64, new(0, 2, 0, 0));
            InitCols(this, "Auto,Auto,1*", 8, _timeText, _lvlBadge, _msgText);
            PointerEntered += OnEnableSel; PointerPressed += OnEnableSel;
        }
        private void OnEnableSel(object s, PointerRoutedEventArgs e) => _msgText.IsTextSelectionEnabled = true;
        public void ResetForPool() { _boundSeq = -1; _msgText.IsTextSelectionEnabled = false; }
        public void BindIfChanged(LogEntry e, bool wrapLines, int themeKey) {
            if (_boundSeq == e.Sequence && _appliedWrap == wrapLines && _boundThemeKey == themeKey) return;
            var styleChanged = _boundThemeKey != themeKey || !Eq(_boundLevel, e.Level);
            (_boundSeq, _boundThemeKey, _boundLevel) = (e.Sequence, themeKey, e.Level);
            if (_appliedWrap != wrapLines)
                (_appliedWrap, ColumnDefinitions[2].Width, _msgText.TextWrapping) =
                    (wrapLines, wrapLines ? Star() : GridLength.Auto, wrapLines ? TextWrapping.Wrap : TextWrapping.NoWrap);
            (_timeText.Text, _msgText.Text) = (FormatTime(e.Timestamp), e.Line);
            if (!styleChanged) return;
            _timeText.Foreground = SubtleTextBrush();
            var (tag, status) = e.Level switch {
                "error" => ("ERR", "fail"),
                "warning" => ("WRN", "warn"),
                "debug" => ("DBG", "neutral"),
                _ => ("INF", "accent")
            };
            _lvlBadge.Set(tag, status);
            _msgText.Foreground = e.Level == "error" ? BrushOf(AccessibleDangerColor()) : PrimaryTextBrush();
        }
    }
}
