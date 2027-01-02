using Dart.App.Helpers;
using Dart.Core.Localization;
using Dart.Core.Models;
using Dart.Core.Parsers;
using Dart.Core.Runtime;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Input;
using static System.Math;
using static Dart.App.Helpers.UiKit;
using static Microsoft.UI.Xaml.Visibility;
using AD = Dart.App.Dialogs.AppDialogs;
using HAlign = Microsoft.UI.Xaml.HorizontalAlignment;
using VAlign = Microsoft.UI.Xaml.VerticalAlignment;

namespace Dart.App.Views;

[Bindable]
public sealed partial class ConnectionsView : LivePollingPageBase {
    private static readonly (string Key, string? Glyph)[] ViewModeSpecs = [("live", null), ("closed", null), ("stats", null)];
    private static readonly (string Key, string Zh, string En)[] NetOpts =
        [("", "全部协议", "All Protocols"), ("tcp", "TCP", "TCP"), ("udp", "UDP", "UDP")];
    private static readonly (string Key, string Zh, string En)[] RouteOpts =
        [("", "全部路由", "All Routes"), ("proxy", "代理", "Proxy"), ("direct", "直连", "Direct"), ("reject", "拒绝", "Reject")];
    private static readonly (string Key, string Zh, string En)[] SortOpts = [
        ("time", "最新时间", "Newest"), ("downRate", "下载速率", "Download Speed"), ("upRate", "上传速率", "Upload Speed"),
        ("downTotal", "累计下载", "Total Download"), ("upTotal", "累计上传", "Total Upload"), ("duration", "连接时长", "Duration")];
    private static readonly (string Key, string Zh, string En)[] StatsDimOpts = [
        ("outbound", "按出站节点", "By Outbound"), ("host", "按目标主机", "By Host"),
        ("rule", "按命中规则", "By Rule"), ("process", "按来源进程", "By Process")];
    private static readonly (string Key, string Zh, string En)[] StatsScopeOpts =
        [("all", "全部会话", "All Session"), ("active", "仅活动连接", "Active Only")];

    private readonly TextBlock _kpiDownVal = Align(Txt("↓ 0 B/s", 15, semi: true), v: VAlign.Bottom),
        _kpiDownSub = Align(Txt("· 0 B", 11.5, subtle: true, ellipsis: true), v: VAlign.Bottom),
        _kpiUpVal = Align(Txt("↑ 0 B/s", 15, semi: true), v: VAlign.Bottom),
        _kpiUpSub = Align(Txt("· 0 B", 11.5, subtle: true, ellipsis: true), v: VAlign.Bottom);
    private readonly AppBarButton _closeFilteredCmd = MakeAppBarBtn(new SymbolIcon(Symbol.Cancel), vis: false),
        _clearClosedCmd = MakeAppBarBtn(new SymbolIcon(Symbol.Clear), vis: false),
        _closeAllCmd = MakeAppBarBtn(new SymbolIcon(Symbol.Delete), "X", id: "ConnectionsCloseAllButton");
    private readonly AppBarSeparator _closeAllSep = new();
    private readonly MenuFlyout _outboundMenu = new() { Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft };
    private readonly StackPanel _livePane = new();
    private readonly Border _liveEmptyHost = new() { Visibility = Collapsed };
    private Action<string[]?, string?> _syncViewModeBar = null!;
    private Action<UIElement, int, bool> _navigateModePane = null!;
    private Grid _leftFilters = null!;
    private StackPanel _filterDrops = null!, _sortControls = null!, _rightControls = null!;
    private StackPanel? _statsControls, _closedPane, _statsPane;
    private Border? _closedEmptyHost, _statsEmptyHost;
    private ItemsRepeater _liveRepeater = null!;
    private ItemsRepeater? _closedRepeater, _statsRepeater;
    private PooledElementFactory _rowFactory = null!;
    private PooledElementFactory? _closedRowFactory, _statsFactory;
    private ConnectionRowContextMenu _ctxMenu = null!;
    private List<ConnectionItem> _currentLiveFiltered = [], _currentClosedFiltered = [];
    private List<ConnectionGroupStat> _currentStats = [];
    private string _viewMode = "live", _netFilter = "", _routeFilter = "", _outboundFilter = "",
        _sortBy = "time", _statsGroupBy = "outbound", _lastLabelsKey = "", _stoppedRenderKey = "";
    private bool _sortDesc = true, _statsIncludeClosed = true, _hasRenderedSig, _stackedFilters;
    private int _boundLiveCount, _boundClosedCount, _boundStatsCount, _lastFilterSigHash;
    private readonly BackgroundWorkSlot _projectionWork = new();
    private DateTimeOffset _lastRenderUtc = DateTimeOffset.UtcNow;
    private ConnectionSnapshotView? _lastRenderedSnap, _latestSnap;
    public override string TabKey => "conns";
    protected override TimeSpan BasePollInterval => TimeSpan.FromSeconds(1.0);
    protected override bool HasCachedSnapshot => _lastRenderedSnap != null;
    protected override void OnPageLeft() { _projectionWork.Cancel(); base.OnPageLeft(); }
    protected override void OnPageUnloaded() { _projectionWork.Cancel(); base.OnPageUnloaded(); }
    protected override void OnPollingStopped(bool clearCache) {
        _projectionWork.Cancel();
        _stoppedRenderKey = "";
        if (clearCache) Ctrl.Connections.TrimForBackground();
        ClearListsAndPools();
    }
    protected override void ReapplyCachedSnapshot(bool en) {
        if ((_latestSnap ?? _lastRenderedSnap) is { } snap) ScheduleSnapshotProjection(snap);
    }
    protected override void OnResponsiveWidthChanged(double w, bool force) {
        var stacked = w > 0 && w < 580;
        if (force || stacked != _stackedFilters) {
            _stackedFilters = stacked;
            SetCols(_leftFilters, stacked ? "1*" : "Auto,Auto", stacked ? 2 : 0);
            SetPos(SearchBox, 0, 0); SetPos(_filterDrops, stacked ? 1 : 0, stacked ? 0 : 1);
            SearchBox.HorizontalAlignment = stacked ? HAlign.Stretch : HAlign.Left;
        }
        SearchBox.Width = stacked ? double.NaN : w < 820 ? 175 : w < 980 ? 225 : 280;
    }
    private (ItemsRepeater Rep, PooledElementFactory Fac) MakeConnRepeater(Func<List<ConnectionItem>> rows) =>
        CreatePooledRepeater(
            () => new ConnectionRowControl(_ctxMenu.FilterText, _ctxMenu.ShowDetails, _ctxMenu.CloseConn, _ctxMenu.Show),
            (row, idx) => { var l = rows(); if (idx >= 0 && idx < l.Count) row.Bind(l[idx], IsEn, _lastRenderUtc); }, r => r.Clear(), 4, 16);
    private Task CloseAndRefreshAsync(Func<Task> apiCall, Control? btn) => RunSafe(async () => {
        await apiCall(); Ctrl.Connections.Invalidate();
        await RefreshLiveAsync(true);
    }, btn);
    protected override void BuildView() {
        _kpiDownSub.Margin = _kpiUpSub.Margin = new(0, 0, 0, 1);
        InitPollingScaffolding(T("conns.searchPlaceholder"), 220, ReapplyCurrentSnapshot,
            () => _netFilter = _routeFilter = _outboundFilter = "",
            [null!, null!, HTrimRow("Auto,*", 6, _kpiDownVal, _kpiDownSub), HTrimRow("Auto,*", 6, _kpiUpVal, _kpiUpSub)]);
        KpiValues[1].Text = "0 / 0";
        var (viewModeBar, _, syncViewModeBar) = CreateSelectorBar(ViewModeSpecs, "live", (next, _) => {
            if (SuppressFilterEvents || next == _viewMode) return;
            SetViewModeVisual(next, false); ReapplyCurrentSnapshot();
        });
        _syncViewModeBar = syncViewModeBar; Id(viewModeBar, "ConnectionsModeBar");
        Id(PauseCmd, "ConnectionsPauseButton"); Id(SearchBox, "ConnectionsSearchBox");
        _closeFilteredCmd.Click += async (_, _) => {
            var ids = _currentLiveFiltered.Where(static c => !string.IsNullOrEmpty(c.Id)).Select(static c => c.Id).ToList();
            if (ids.Count > 0) await CloseAndRefreshAsync(() => Ctrl.Api.CloseConnectionsManyAsync(ids), _closeFilteredCmd);
        };
        _clearClosedCmd.Click += (_, _) => {
            Ctrl.Connections.ClearClosedHistory();
            if (Ctrl.Connections.LastSnapshot is { } updated) { _latestSnap = updated; ScheduleSnapshotProjection(updated); } else ReapplyCurrentSnapshot();
        };
        _closeAllCmd.Click += async (_, _) => await CloseAndRefreshAsync(() => Ctrl.Api.CloseAllConnectionsAsync(), _closeAllCmd);
        var (modeHeaderGrid, applyModeW) = CreateReflowHeaderBar(viewModeBar,
            CreateCommandBar(PauseCmd, ResetCmd, _closeFilteredCmd, _clearClosedCmd, _closeAllSep, _closeAllCmd), 640, 8, 4);
        OnWidth(applyModeW);
        var (netDrop, syncNet) = CreateLocalizedRadioDropDown("ConnNetGroup", NetOpts, "",
            v => { _netFilter = v; ReapplyCurrentSnapshot(); }, accessKey: "N");
        var (routeDrop, syncRoute) = CreateLocalizedRadioDropDown("ConnRouteGroup", RouteOpts, "",
            v => { _routeFilter = v; ReapplyCurrentSnapshot(); }, accessKey: "O");
        var (sortDrop, syncSort) = CreateLocalizedRadioDropDown("ConnSortGroup", SortOpts, "time",
            v => { _sortBy = v; ReapplyCurrentSnapshot(); });
        var outboundLbl = Txt(size: 12.5, ellipsis: true);
        var outboundDrop = new DropDownButton {
            Height = 32, MinHeight = 32, MaxWidth = 160, CornerRadius = new(6),
            Padding = new(9, 0, 9, 0), VerticalAlignment = VAlign.Center, Content = outboundLbl, Flyout = _outboundMenu
        };
        _outboundMenu.Opening += (_, _) => PopulateOutboundFilterFlyout();
        var sortDirBtn = MakeIconButton("\uE74B", out var sortDirIcon);
        sortDirBtn.Click += (_, _) => { _sortDesc = !_sortDesc; ReapplyCurrentSnapshot(); };
        (_sortControls, _rightControls) = (HStack(6, sortDrop, sortDirBtn), Align(HStack(6), HAlign.Right));
        _rightControls.Children.Add(_sortControls);
        _filterDrops = HStack(6, netDrop, routeDrop, outboundDrop);
        _leftFilters = new() { ColumnSpacing = 6, RowSpacing = 6, Children = { SearchBox, _filterDrops } };
        var (filterGrid, applyFilterW) = CreateReflowHeaderBar(_leftFilters, _rightControls, 700, 8, 8);
        OnWidth(applyFilterW);
        OnLoc((lang, en) => {
            syncNet(en, _netFilter); SetName(netDrop, en ? "Protocol filter" : "网络协议筛选");
            syncRoute(en, _routeFilter); SetName(routeDrop, en ? "Outbound route filter" : "出站路由筛选");
            outboundLbl.Text = _outboundFilter.Length == 0 ? (en ? "All nodes" : "全部节点") : CleanStrategyName(_outboundFilter, lang);
            SetName(outboundDrop, en ? "Outbound node filter" : "出站节点筛选");
            syncSort(en, _sortBy); sortDirIcon.Glyph = _sortDesc ? "\uE74B" : "\uE74A";
            SetA11y(sortDirBtn, _sortDesc ? (en ? "Descending" : "降序排列") : (en ? "Ascending" : "升序排列"));
        });
        void SwitchFromStats() { if (_viewMode == "stats") SetViewModeVisual("live", false); ReapplyCurrentSnapshot(); }
        _ctxMenu = new(
            text => {
                SuppressFilterEvents = true;
                try { SearchBox.Text = text; } finally { SuppressFilterEvents = false; }
                SwitchFromStats();
            },
            ob => { _outboundFilter = ob; SwitchFromStats(); },
            conn => RunSafe(() => AD.ShowConnectionDetailsDialogAsync(XamlRoot, conn, IsEn)),
            (m, v, t) => RunSafe(async () => {
                var s = await Ctrl.AddQuickLocalRuleAsync(m, v, t); Toast($"Rule added: {s}", $"已添加本地规则：{s}");
            }),
            (text, label) => CopyTextWithToast(text, Ctrl, L($"Copied {label}", $"已复制{label}")),
            id => CloseAndRefreshAsync(() => Ctrl.Api.CloseConnectionAsync(id), null));
        (_liveRepeater, _rowFactory) = MakeConnRepeater(() => _currentLiveFiltered);
        AddTo(_livePane, _liveEmptyHost, _liveRepeater);
        var (subTabFrame, navModePane) = CreateSubTabFrame(_livePane, 0); _navigateModePane = navModePane;
        Content = VStack(8, KpiGrid, MakePanel(VStackDivided(4, modeHeaderGrid, filterGrid), new(10, 2, 8, 8)), PollErrorBar, subTabFrame);
    }
    protected override void OnViewportHeightChanged(double height) {
        var minH = _liveEmptyHost.MinHeight = Clamp(height - 210, 96, 360);
        if (_closedEmptyHost != null) _closedEmptyHost.MinHeight = minH; if (_statsEmptyHost != null) _statsEmptyHost.MinHeight = minH;
    }
    private void EnsureClosedUiBuilt() {
        if (_closedPane != null) return;
        _closedEmptyHost = new() { Visibility = Collapsed };
        (_closedRepeater, _closedRowFactory) = MakeConnRepeater(() => _currentClosedFiltered);
        _closedPane = VStack(0, _closedEmptyHost, _closedRepeater);
    }
    private void EnsureStatsUiBuilt() {
        if (_statsPane != null) return;
        var (gDrop, sDim) = CreateLocalizedRadioDropDown("ConnStatsDim", StatsDimOpts, _statsGroupBy,
            v => { _statsGroupBy = v; ReapplyCurrentSnapshot(); });
        var (sDrop, sScope) = CreateLocalizedRadioDropDown("ConnStatsScope", StatsScopeOpts, "all",
            v => { _statsIncludeClosed = v == "all"; ReapplyCurrentSnapshot(); });
        (_statsControls = HStack(6, gDrop, sDrop)).Visibility = Collapsed;
        _rightControls.Children.Add(_statsControls);
        OnLoc((_, en) => {
            sDim(en, _statsGroupBy); sScope(en, _statsIncludeClosed ? "all" : "active");
            SetVis(_statsControls, _viewMode == "stats");
        });
        _statsEmptyHost = new() { Visibility = Collapsed };
        (_statsRepeater, _statsFactory) = CreatePooledRepeater(() => new StatsRowControl(OnStatCardClicked),
            (r, i) => { if (i >= 0 && i < _currentStats.Count) r.Bind(i + 1, _currentStats[i], _statsGroupBy, Lang); }, r => r.Clear(), 6, 16);
        _statsPane = VStack(0, _statsEmptyHost, _statsRepeater);
    }
    private (UIElement Pane, Border EmptyHost, ItemsRepeater Repeater) EnsureActiveModePane() {
        if (_viewMode == "stats") { EnsureStatsUiBuilt(); return (_statsPane!, _statsEmptyHost!, _statsRepeater!); }
        if (_viewMode == "closed") { EnsureClosedUiBuilt(); return (_closedPane!, _closedEmptyHost!, _closedRepeater!); }
        return (_livePane, _liveEmptyHost, _liveRepeater);
    }
    private void SetViewModeVisual(string mode, bool suppressAnim) {
        _viewMode = mode; _syncViewModeBar(null, mode);
        _navigateModePane(EnsureActiveModePane().Pane, mode switch { "closed" => 1, "stats" => 2, _ => 0 }, suppressAnim);
    }
    private void OnStatCardClicked(ConnectionGroupStat stat) {
        SuppressFilterEvents = true;
        try {
            if (_statsGroupBy == "outbound") { if (!string.IsNullOrEmpty(stat.Key) && stat.Key != "-") _outboundFilter = stat.Key; } else if (!string.IsNullOrEmpty(stat.Key)) SearchBox.Text = stat.Key;
        } finally { SuppressFilterEvents = false; }
        SetViewModeVisual(stat.ActiveCount > 0 ? "live" : "closed", false); ReapplyCurrentSnapshot();
    }
    private void PopulateOutboundFilterFlyout() {
        var (lang, en) = (Lang, IsEn); _outboundMenu.Items.Clear();
        void AddItem(string text, string key, bool sel) {
            var it = new RadioMenuFlyoutItem { GroupName = "ConnOutboundGroup", Text = text, IsChecked = sel };
            it.Click += (_, _) => { _outboundFilter = key; ReapplyCurrentSnapshot(); };
            _outboundMenu.Items.Add(it);
        }
        AddItem(en ? "All outbounds" : "全部出站节点", "", _outboundFilter.Length == 0);
        var snap = _lastRenderedSnap ?? Ctrl.Connections.LastSnapshot;
        IEnumerable<ConnectionItem> pool = snap == null ? []
            : (_viewMode == "closed" ? snap.ClosedRows : snap.Rows.Concat(snap.ClosedRows));
        var (outbounds, hasSel) = (ConnectionAnalytics.CollectDistinctOutbounds(pool), _outboundFilter.Length == 0);
        if (outbounds.Count > 0) _outboundMenu.Items.Add(new MenuFlyoutSeparator());
        for (var i = 0; i < Min(32, outbounds.Count); i++) {
            var (name, count) = outbounds[i]; var m = EqI(name, _outboundFilter);
            if (m) hasSel = true; AddItem($"{CleanStrategyName(name, lang)} ({count})", name, m);
        }
        if (!hasSel && _outboundFilter.Length > 0) AddItem($"{CleanStrategyName(_outboundFilter, lang)} (0)", _outboundFilter, true);
    }
    private void ReapplyCurrentSnapshot() {
        SearchDebouncer?.Cancel();
        var (lang, en) = (Lang, IsEn); ApplyStaticLabels(lang);
        if (!Ctrl.Core.IsRunning) { _projectionWork.Cancel(); ApplyStoppedState(en); } else if ((_latestSnap ?? _lastRenderedSnap ?? Ctrl.Connections.LastSnapshot) is { } snap) ScheduleSnapshotProjection(snap);
        else if (HasPollingError) SyncPollingErrorUi(en);
    }
    protected override void ApplyStaticLabels(string lang) {
        int active = _lastRenderedSnap?.TotalConnections ?? 0, closed = _lastRenderedSnap?.ClosedRows.Count ?? 0;
        var paused = PauseCmd.IsChecked == true;
        var key = $"{lang}|{ThemeKey}|{_viewMode}|{_netFilter}|{_routeFilter}|{_outboundFilter}|{_sortBy}|"
                + $"{_sortDesc}|{_statsGroupBy}|{_statsIncludeClosed}|{paused}|{active}|{closed}";
        if (Eq(key, _lastLabelsKey)) return;
        (_lastLabelsKey, var en) = (key, lang == "en");
        _syncViewModeBar([en ? $"Active ({active})" : $"活动连接 ({active})",
            en ? $"Closed ({closed})" : $"已关闭 ({closed})", en ? "Statistics" : "统计排行"], null);
        KpiLabels[0].Text = _viewMode switch {
            "closed" => en ? "Filtered / Closed" : "筛选 / 已关闭",
            "stats" => en ? "Groups / Matched" : "分组数 / 匹配连接",
            _ => en ? "Filtered / Active" : "筛选 / 活动连接"
        };
        (KpiLabels[1].Text, KpiLabels[2].Text, KpiLabels[3].Text) = (en ? "TCP / UDP" : "TCP / UDP 会话",
            en ? "Download Speed / Total" : "实时 / 累计下载", en ? "Upload Speed / Total" : "实时 / 累计上传");
        (_kpiDownVal.Foreground, _kpiUpVal.Foreground) = (BrushOf(AccessibleSuccessColor()), BrushOf(AccessibleAccentColor()));
        SetSearchPlaceholder(SearchBox, I18n.T("conns.searchPlaceholder", lang));
        if (_viewMode == "stats") EnsureStatsUiBuilt();
        SetVis(_sortControls, _viewMode != "stats"); ApplyLoc(lang);
        SyncPauseCommandLabel(en);
        (ResetCmd.Label, _closeFilteredCmd.Label, _clearClosedCmd.Label, _closeAllCmd.Label) = (
            I18n.T("conns.reset", lang), I18n.T("conns.closeMatches", lang),
            en ? "Clear History" : "清空历史", I18n.T("conns.closeAll", lang));
        SetTip(_closeFilteredCmd, en ? "Disconnect only connections matching current filters" : "仅断开当前筛选出的匹配连接（不影响其他连接）");
        SetTip(_closeAllCmd, en ? "Disconnect all active connections (Alt+X)" : "断开当前全部活动连接 (Alt+X)");
    }
    private void ClearListsAndPools(bool trimPool = true) {
        (_currentLiveFiltered, _currentClosedFiltered, _currentStats, _lastRenderedSnap, _latestSnap, _hasRenderedSig) = ([], [], [], null, null, false);
        _boundLiveCount = _boundClosedCount = _boundStatsCount = 0;
        if (!Initialized) return;
        _liveRepeater.ItemsSource = null; if (_closedRepeater != null) _closedRepeater.ItemsSource = null;
        if (_statsRepeater != null) _statsRepeater.ItemsSource = null;
        if (!trimPool) return;
        _rowFactory.TrimPool(); _closedRowFactory?.TrimPool();
        _statsFactory?.TrimPool();
    }
    internal async Task ExerciseSubTabRecyclingForTestAsync(Func<Task> settleAsync) {
        EnsureBuilt();
        static List<ConnectionItem> MockRows(int n, string p, long closedAt) => [.. Enumerable.Range(0, n).Select(i => new ConnectionItem {
            Id = $"{p}-{i}", Start = "2026-12-04T08:00:00Z", Upload = 1024 * (i + 1), Download = 4096 * (i + 1),
            Rule = "DOMAIN-SUFFIX", RulePayload = $"host{i}.example.com", Chains = ["Smart", "🇭🇰 HK 01"], ClosedAtUnixMs = closedAt,
            Metadata = new() { Network = i % 2 == 0 ? "tcp" : "udp", Host = $"host{i}.example.com",
                DestinationPort = "443", ProcessPath = @"C:\Windows\System32\curl.exe" } })];
        var closed = MockRows(10, "closed", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - 5000);
        ConnectionSnapshotView MakeSnap(long seq, int n, long ur, long dr) => new() {
            Sequence = seq, TotalConnections = n,
            Up = 20_480, Down = 81_920, TotalUpRate = ur, TotalDownRate = dr, Rows = MockRows(n, "live", 0), ClosedRows = closed
        };
        var shrunk = MakeSnap(102, 2, 512, 2048);
        ApplySnapshotToUi(MakeSnap(101, 10, 1024, 4096), false); await settleAsync();
        ApplySnapshotToUi(shrunk, false); await settleAsync();
        foreach (var m in (string[])["closed", "stats"]) {
            SetViewModeVisual(m, true); ApplySnapshotToUi(shrunk, false);
            await settleAsync();
        }
        SetViewModeVisual("live", true); ApplyStoppedState(false);
        await settleAsync();
    }
    private static void ShowEmpty(Border host, ItemsRepeater rep, string msg) {
        (rep.MinHeight, rep.Visibility) = (0, Collapsed); SetEmptyHostPanel(host, msg);
    }
    protected override void RenderInitialStateSync(string lang) {
        var en = lang == "en";
        if (!Ctrl.Core.IsRunning) ApplyStoppedState(en);
        else if (Ctrl.Connections.LastSnapshot is { } cached) ApplySnapshotToUi(cached, en);
        else {
            _stoppedRenderKey = "";
            var (_, host, rep) = EnsureActiveModePane();
            ShowEmpty(host, rep, en ? "Loading active connections..." : "正在读取实时活动连接...");
        }
        HasInitialRender = true;
    }
    protected override bool RenderEmptyPollError(bool en, string errorMessage, string retryLabel, Action onRetry) {
        _stoppedRenderKey = "";
        var (_, host, rep) = EnsureActiveModePane();
        (rep.MinHeight, rep.Visibility) = (0, Collapsed);
        host.Child = MakeEmptyActionPanel(
            en ? "Unable to load active connections" : "无法读取活动连接",
            errorMessage, retryLabel, onRetry);
        SetVis(host, true);
        return true;
    }
    protected override void ApplyStoppedState(bool en) {
        _projectionWork.Cancel();
        ClearPollingError(clearLastSuccess: true);
        var stoppedKey = $"{en}|{ThemeKey}|{_viewMode}";
        if (Eq(_stoppedRenderKey, stoppedKey)) return;
        _stoppedRenderKey = stoppedKey;
        SetText(KpiValues[0], "0"); SetText(KpiValues[1], "0 / 0");
        SetText(_kpiDownVal, "↓ 0 B/s"); SetText(_kpiDownSub, "· 0 B");
        SetText(_kpiUpVal, "↑ 0 B/s"); SetText(_kpiUpSub, "· 0 B");
        ClearListsAndPools();
        _closeAllSep.Visibility = _closeAllCmd.Visibility = _closeFilteredCmd.Visibility = _clearClosedCmd.Visibility = Collapsed;
        _closeAllCmd.IsEnabled = false;
        var (_, host, rep) = EnsureActiveModePane();
        ShowEmpty(host, rep, en ? "Core is not running. Start it to inspect active connections." : "内核尚未运行，启动后可实时查看活动网络连接。");
        ApplyStaticLabels(en ? "en" : "zh");
    }
    private ConnectionProjectionRequest CaptureProjectionRequest() => new(
        _viewMode, SearchBox.Text.Trim(), _netFilter, _routeFilter, _outboundFilter,
        _sortBy, _sortDesc, _statsGroupBy, _statsIncludeClosed);
    private static int ComputeSnapshotSigHash(ConnectionSnapshotView snap, bool en, in ConnectionProjectionRequest req) =>
        HashCode.Combine(HashCode.Combine(snap.Sequence, en, ThemeKey, req.ViewMode, req.Query, req.NetFilter),
            req.RouteFilter, req.OutboundFilter, req.SortBy, req.SortDesc, req.StatsGroupBy, req.StatsIncludeClosed);
    private void ScheduleSnapshotProjection(ConnectionSnapshotView snap) => _ = RunSnapshotProjectionSafeAsync(snap);
    private async Task RunSnapshotProjectionSafeAsync(ConnectionSnapshotView snap) {
        try { await ProjectAndApplySnapshotAsync(snap, pollSeq: null); } catch (OperationCanceledException) { } catch { }
    }
    private async Task ProjectAndApplySnapshotAsync(ConnectionSnapshotView snap, int? pollSeq) {
        while (true) {
            if (!Initialized || !IsPageActive) return;
            if (pollSeq is { } ps && ps != RefreshSeq) return;
            var req = CaptureProjectionRequest();
            var en = IsEn;
            var sigHash = ComputeSnapshotSigHash(snap, en, req);
            if (_hasRenderedSig && ReferenceEquals(snap, _lastRenderedSnap) && sigHash == _lastFilterSigHash) {
                _projectionWork.Cancel();
                return;
            }
            var (projSeq, cts) = _projectionWork.Begin();
            var ct = cts.Token;
            var renderUtc = DateTimeOffset.UtcNow;
            ConnectionProjectionResult projected;
            try {
                projected = await Task.Run(() => {
                    ct.ThrowIfCancellationRequested();
                    return ConnectionAnalytics.ProjectSnapshot(snap, req, renderUtc);
                }, ct);
            } catch (OperationCanceledException) {
                return;
            } finally {
                _projectionWork.Complete(cts);
            }
            if (ct.IsCancellationRequested || projSeq != _projectionWork.Seq || !IsPageActive) return;
            if (pollSeq is { } ps2 && ps2 != RefreshSeq) return;
            if (CaptureProjectionRequest() != req) continue;
            ApplySnapshotToUi(snap, IsEn, projected);
            return;
        }
    }
    private void ApplySnapshotToUi(ConnectionSnapshotView snap, bool en, ConnectionProjectionResult? precomputed = null) {
        _stoppedRenderKey = "";
        var req = CaptureProjectionRequest();
        var sigHash = ComputeSnapshotSigHash(snap, en, req);
        if (_hasRenderedSig && ReferenceEquals(snap, _lastRenderedSnap) && sigHash == _lastFilterSigHash) return;
        var renderUtc = precomputed?.RenderUtc ?? DateTimeOffset.UtcNow;
        (_hasRenderedSig, _lastRenderedSnap, _lastFilterSigHash, _lastRenderUtc) = (true, snap, sigHash, renderUtc);
        ApplyStaticLabels(en ? "en" : "zh");
        var hasFilter = req.HasFilter;
        SetVis(ResetCmd, hasFilter); SetVis(_viewMode == "live", _closeAllSep, _closeAllCmd);
        _closeAllCmd.IsEnabled = true; SetVis(_clearClosedCmd, _viewMode == "closed" && snap.ClosedRows.Count > 0);
        SetText(_kpiDownVal, $"↓ {I18n.FormatRate(snap.TotalDownRate)}"); SetText(_kpiDownSub, $"· {I18n.FormatBytes(snap.Down)}");
        SetText(_kpiUpVal, $"↑ {I18n.FormatRate(snap.TotalUpRate)}"); SetText(_kpiUpSub, $"· {I18n.FormatBytes(snap.Up)}");
        var maxH = Max(160.0, LastViewportHeight - 210.0);
        var projected = precomputed ?? ConnectionAnalytics.ProjectSnapshot(snap, req, _lastRenderUtc);
        if (_viewMode == "stats") {
            EnsureStatsUiBuilt(); _closeFilteredCmd.Visibility = Collapsed;
            (_currentStats, var lang) = (projected.Groups, en ? "en" : "zh");
            SetText(KpiValues[0], $"{_currentStats.Count} / {projected.MatchedCount}");
            SetText(KpiValues[1], $"{projected.TcpCount} / {projected.UdpCount}");
            SyncRepeaterWithEmpty(_statsRepeater!, _statsEmptyHost!, _currentStats.Count, ref _boundStatsCount, Min(_currentStats.Count * 54.0, maxH),
                en ? "No connections available to aggregate." : "暂无可供统计汇总的连接记录。", (el, idx) => {
                    if (el is StatsRowControl r && idx < _currentStats.Count) r.Bind(idx + 1, _currentStats[idx], _statsGroupBy, lang);
                });
            return;
        }
        var isClosed = _viewMode == "closed"; if (isClosed) EnsureClosedUiBuilt();
        var sorted = projected.Rows;
        if (isClosed) _currentClosedFiltered = sorted; else _currentLiveFiltered = sorted;
        SetVis(_closeFilteredCmd, !isClosed && hasFilter && sorted.Count > 0);
        SetText(KpiValues[0], $"{sorted.Count} / {(isClosed ? snap.ClosedRows.Count : snap.TotalConnections)}");
        SetText(KpiValues[1], $"{projected.TcpCount} / {projected.UdpCount}");
        ref var boundCount = ref (isClosed ? ref _boundClosedCount : ref _boundLiveCount);
        SyncRepeaterWithEmpty(isClosed ? _closedRepeater! : _liveRepeater, isClosed ? _closedEmptyHost! : _liveEmptyHost,
            sorted.Count, ref boundCount, Min(sorted.Count * 54.0, maxH),
            isClosed ? (en ? "No closed connection history yet." : "暂无已关闭的连接历史记录。")
                     : (en ? "No matching connections." : "未找到匹配当前筛选条件的连接。"),
            (el, idx) => { if (el is ConnectionRowControl r && idx < sorted.Count) r.Bind(sorted[idx], en, _lastRenderUtc); });
    }
    protected override async Task FetchAndApplyLiveAsync(int seq, bool en) {
        var snap = await Ctrl.Connections.GetSnapshotAsync();
        if (seq != RefreshSeq || !IsPageActive) return;
        _latestSnap = snap;
        AdjustPollInterval(snap.TotalConnections > ConnectionSnapshotService.MaxUiConnections ? 2.0 : 1.0);
        await ProjectAndApplySnapshotAsync(snap, pollSeq: seq);
    }

    private sealed class ConnectionRowContextMenu {
        public readonly Action<string> FilterText;
        public readonly Func<ConnectionItem, Task> ShowDetails;
        public readonly Func<string, Task> CloseConn;
        private readonly MenuFlyout _flyout;
        private readonly (MenuFlyoutItem Item, Func<bool, string> Lbl, Func<bool> Vis)[] _entries;
        private readonly MenuFlyoutItem[] _hostRules = new MenuFlyoutItem[3], _procRules = new MenuFlyoutItem[3];
        private readonly MenuFlyoutSubItem _ruleSub = new();
        private readonly MenuFlyoutSeparator _ruleProcSep = new(), _closeSep = new();
        private ConnectionItem? _conn;
        private bool _en, _canClose;
        private string _host = "", _ep = "", _out = "", _co = "", _proc = "", _mType = "", _mVal = "";
        public ConnectionRowContextMenu(Action<string> onFilter, Action<string> onOut, Func<ConnectionItem, Task> onDetails,
            Func<string, string, string, Task> onRule, Action<string, string> onCopy, Func<string, Task> onClose) {
            (FilterText, ShowDetails, CloseConn) = (onFilter, onDetails, onClose);
            static (MenuFlyoutItem, Func<bool, string>, Func<bool>) E(Func<bool, string> l, Action a, Func<bool>? v = null) =>
                (MakeMenuItem("", null, a), l, v ?? (static () => true));
            _entries = [
                E(en => en ? "Connection Details" : "查看连接详情", () => { if (_conn is { } c) _ = onDetails(c); }),
                E(en => en ? "Copy Host / IP" : "复制域名 / IP", () => onCopy(_host, _en ? "host" : "域名/IP")),
                E(en => en ? "Copy Endpoint (Host:Port)" : "复制目标端点与端口", () => onCopy(_ep, _en ? "endpoint" : "目标端点")),
                E(en => en ? "Copy Matched Rule" : "复制命中规则", () => { if (_conn != null) onCopy(_conn.Rule, _en ? "rule" : "规则"); }),
                E(en => en ? "Copy Process Path" : "复制进程路径",
                    () => { if (_conn != null) onCopy(_conn.Metadata.ProcessPath, _en ? "process path" : "进程路径"); },
                    () => !string.IsNullOrEmpty(_conn?.Metadata.ProcessPath)),
                E(en => en ? "Filter by This Host" : "仅看此主机连接", () => { if (_host.Length > 0) onFilter(_host); }),
                E(en => en ? $"Filter by Outbound ({_co})" : $"仅看此出站 ({_co})",
                    () => { if (_out.Length > 0) onOut(_out); }, () => _out.Length > 0 && _out != "-"),
                E(en => en ? $"Filter by Process ({_proc})" : $"仅看此进程 ({_proc})",
                    () => { if (_proc.Length > 0) onFilter(_proc); }, () => _proc.Length > 0),
                E(en => en ? "Close Connection" : "断开此连接",
                    () => { if (_conn is { ClosedAtUnixMs: 0, Id.Length: > 0 } c) _ = onClose(c.Id); }, () => _canClose)];
            string[] targets = ["proxy", "direct", "reject"];
            for (var i = 0; i < 3; i++) {
                var t = targets[i];
                _hostRules[i] = MakeMenuItem("", null, () => { if (_mVal.Length > 0) _ = onRule(_mType, _mVal, t); });
                _procRules[i] = MakeMenuItem("", null, () => { if (_proc.Length > 0) _ = onRule("process_name", _proc, t); });
                _ruleSub.Items.Add(_hostRules[i]);
            }
            _ruleSub.Items.Add(_ruleProcSep);
            foreach (var p in _procRules) _ruleSub.Items.Add(p);
            var it = Array.ConvertAll(_entries, static x => x.Item);
            _flyout = MakeFlyout(FlyoutPlacementMode.Bottom, it[0], new MenuFlyoutSeparator(), it[1], it[2], it[3], it[4],
                new MenuFlyoutSeparator(), it[5], it[6], it[7], new MenuFlyoutSeparator(), _ruleSub, _closeSep, it[8]);
        }
        public void Show(ConnectionRowControl row, FrameworkElement target, ContextRequestedEventArgs args) {
            if (row.BoundConn is not { } conn) return;
            (_conn, _en) = (conn, row.BoundIsEn); var en = _en;
            (_host, _out, _proc) = (ConnectionAnalytics.GetHostOrIp(conn),
                ConnectionAnalytics.GetPrimaryOutbound(conn), ConnectionAnalytics.GetProcessName(conn));
            (_ep, _co, _canClose) = (string.IsNullOrEmpty(conn.Metadata.DestinationPort) ? _host : $"{_host}:{conn.Metadata.DestinationPort}",
                CleanStrategyName(_out, en ? "en" : "zh"), conn.ClosedAtUnixMs == 0 && !string.IsNullOrEmpty(conn.Id));
            foreach (var (item, lbl, vis) in _entries) { item.Text = lbl(en); SetVis(item, vis()); }
            (_ruleSub.Text, var kind) = (en ? "Add Local Routing Rule" : "添加本地分流规则", "");
            if (LocalRulesEngine.IsDomainHost(conn.Metadata.Host, out var dom))
                (_mType, _mVal, kind) = ("domain_suffix", dom, en ? "Domain" : "域名后缀");
            else if (LocalRulesEngine.TryNormalizeIp(conn.Metadata.DestinationIp, out var ip) && ip != null)
                (_mType, _mVal, kind) = ("ip_cidr", ip.ToString(), en ? "IP-CIDR" : "目标 IP");
            else _mType = _mVal = "";
            string[] tLbl = en ? ["Proxy", "Direct", "Reject"] : ["代理", "直连", "拒绝"];
            bool hasHost = _mVal.Length > 0, hasProc = _proc.Length > 0;
            for (var i = 0; i < 3; i++) {
                _hostRules[i].Text = hasHost ? $"{kind} → {tLbl[i]} ({_mVal})" : ""; SetVis(_hostRules[i], hasHost);
                _procRules[i].Text = hasProc ? $"{(en ? "Process" : "进程规则")} → {tLbl[i]} ({_proc})" : ""; SetVis(_procRules[i], hasProc);
            }
            SetVis(_ruleProcSep, hasHost && hasProc); SetVis(_ruleSub, hasHost || hasProc);
            SetVis(_closeSep, _canClose); ShowContextFlyoutAt(_flyout, target, args);
        }
    }

    private sealed partial class ConnectionRowControl : Grid {
        private readonly BadgeSlot _routeBadge = new(), _netBadge = new(), _closedBadge = new() { Visibility = Collapsed };
        private readonly HyperlinkButton _hostBtn = new() { Padding = new(0), FontSize = 13, FontWeight = FontWeights.SemiBold };
        private readonly TextBlock _hostText = new() {
            FontSize = 13, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis
        },
            _durationText = Txt(size: 11, subtle: true, mono: true),
            _ruleText = Txt(size: 11.5, subtle: true, ellipsis: true),
            _chainText = Align(Txt(size: 12, ellipsis: true), HAlign.Right),
            _trafficText = Align(Txt(size: 11, subtle: true, mono: true, ellipsis: true), HAlign.Right);
        private readonly Button _actionBtn;
        private readonly FontIcon _actionIcon = FluentIcon("\uE711", 10);
        private ConnectionItem? _boundConn;
        private string _boundHost = "";
        private (string Id, bool Closed, bool En, int Theme) _boundKey = ("", false, false, -1);
        private long _lastDurSec = -1;
        private (long D, long U, long Dr, long Ur, long C) _lastTraffic = (-1, -1, -1, -1, -1);
        internal ConnectionItem? BoundConn => _boundConn;
        internal bool BoundIsEn => _boundKey.En;
        public ConnectionRowControl(Action<string> onFilter, Func<ConnectionItem, Task> onDetails, Func<string, Task> onClose,
            Action<ConnectionRowControl, FrameworkElement, ContextRequestedEventArgs> onCtx) {
            StyleCardPanel(this, new(10, 6, 10, 6), 6);
            _hostBtn.Content = _hostText;
            _hostBtn.Click += (_, _) => { if (_boundHost.Length > 0) onFilter(_boundHost); };
            _actionBtn = new() { Content = _actionIcon, Padding = new(8, 6, 8, 6), CornerRadius = new(6), VerticalAlignment = VAlign.Center };
            _actionBtn.Click += async (_, _) => {
                if (_boundKey.Closed) { if (_boundConn is { } c) await onDetails(c); return; }
                if (_boundKey.Id.Length == 0) return;
                _actionBtn.IsEnabled = false;
                try { await onClose(_boundKey.Id); } finally { _actionBtn.IsEnabled = true; }
            };
            InitCols(this, "1.35*,1*,Auto", 12,
                VStack(2, HTrimRow("Auto,*,Auto", 6, HStack(6, _routeBadge, _netBadge, _closedBadge), _hostBtn, _durationText), _ruleText),
                Align(VCenter(2, _chainText, _trafficText), HAlign.Right), _actionBtn);
            ContextRequested += (_, args) => onCtx(this, this, args);
        }
        public void Bind(ConnectionItem conn, bool en, DateTimeOffset nowUtc) {
            var isClosed = conn.ClosedAtUnixMs > 0; var key = (conn.Id, isClosed, en, ThemeKey);
            var staticChanged = _boundKey != key; (_boundConn, _boundKey) = (conn, key);
            if (staticChanged) {
                (_lastDurSec, _lastTraffic, _boundHost) = (-1, (-1, -1, -1, -1, -1), ConnectionAnalytics.GetHostOrIp(conn));
                var lang = en ? "en" : "zh";
                var (rLbl, rTone) = ConnectionAnalytics.ClassifyRoute(conn) switch {
                    "direct" => ("DIRECT", "pass"),
                    "reject" => ("REJECT", "fail"),
                    _ => ("PROXY", "accent")
                };
                _routeBadge.Set(rLbl, rTone); var net = conn.Metadata.Network.ToUpperInvariant();
                _netBadge.Set(net, Eq(net, "UDP") ? "warn" : "indigo");
                if (isClosed) _closedBadge.Set(en ? "CLOSED" : "已关闭", "neutral"); _closedBadge.SetVisible(isClosed);
                var ep = string.IsNullOrEmpty(conn.Metadata.DestinationPort) ? _boundHost : $"{_boundHost}:{conn.Metadata.DestinationPort}";
                SetText(_hostText, ep); _actionIcon.Glyph = isClosed ? "\uE946" : "\uE711";
                SetA11y(_actionBtn, isClosed
                    ? (en ? $"Inspect connection {ep}" : $"查看连接详情 {ep}") : (en ? $"Close connection {ep}" : $"断开连接 {ep}"));
                var rule = !string.IsNullOrEmpty(conn.RulePayload) && !conn.Rule.Contains(conn.RulePayload, StringComparison.OrdinalIgnoreCase)
                    ? $"{conn.Rule} ({conn.RulePayload})" : conn.Rule;
                var ip = !string.IsNullOrEmpty(conn.Metadata.Host) && !string.IsNullOrEmpty(conn.Metadata.DestinationIp)
                    && !EqI(conn.Metadata.Host, conn.Metadata.DestinationIp) ? conn.Metadata.DestinationIp : "";
                var joined = string.Join(" · ", new[] { ConnectionAnalytics.GetProcessName(conn), rule, ip }.Where(static s => s.Length > 0));
                SetText(_ruleText, joined.Length > 0 ? joined : "-");
                SetText(_chainText, conn.Chains.Count == 0 ? "-"
                    : string.Join(" → ", conn.Chains.AsEnumerable().Reverse().Select(c => CleanStrategyName(c, lang))));
            }
            var durSec = ConnectionAnalytics.GetDurationSeconds(conn, nowUtc);
            if (durSec != _lastDurSec) { _lastDurSec = durSec; SetText(_durationText, ConnectionAnalytics.FormatDuration(durSec)); }
            var cur = (conn.Download, conn.Upload, conn.DownloadRate, conn.UploadRate, conn.ClosedAtUnixMs);
            if (cur == _lastTraffic) return;
            _lastTraffic = cur;
            string dStr = I18n.FormatBytes(conn.Download), uStr = I18n.FormatBytes(conn.Upload);
            var closedAt = isClosed ? DateTimeOffset.FromUnixTimeMilliseconds(conn.ClosedAtUnixMs).ToLocalTime().ToString("HH:mm:ss") : "";
            var downPart = conn.DownloadRate > 0 ? $"↓ {I18n.FormatRate(conn.DownloadRate)} ({dStr})" : $"↓ {dStr}";
            var upPart = conn.UploadRate > 0 ? $"↑ {I18n.FormatRate(conn.UploadRate)} ({uStr})" : $"↑ {uStr}";
            SetText(_trafficText, isClosed ? $"{closedAt} · ↓ {dStr} · ↑ {uStr}"
                : conn.DownloadRate > 0 || conn.UploadRate > 0 ? $"{downPart} · {upPart}" : $"↓ {dStr} · ↑ {uStr}");
        }
        public void Clear() {
            (_boundConn, _boundHost, _boundKey) = (null, "", ("", false, false, -1));
            (_lastDurSec, _lastTraffic, _actionBtn.IsEnabled) = (-1, (-1, -1, -1, -1, -1), true);
        }
    }

    private sealed partial class StatsRowControl : Button {
        private readonly BadgeSlot _rankBadge = new(), _countBadge = new();
        private readonly TextBlock _titleText = Txt(size: 13, semi: true, ellipsis: true), _speedText = Txt(size: 11.5, mono: true),
            _bytesText = Txt(size: 11.5, mono: true), _pctText = Txt(size: 11.5, subtle: true, mono: true);
        private readonly Grid _shareTrack;
        private readonly ColumnDefinition _shareFillCol, _shareEmptyCol;
        private readonly Border _shareFill;
        private ConnectionGroupStat? _boundStat;
        public StatsRowControl(Action<ConnectionGroupStat> onDrillDown) {
            (HorizontalAlignment, HorizontalContentAlignment, Padding, CornerRadius) =
                (HAlign.Stretch, HAlign.Stretch, new(12, 8, 12, 8), new(8));
            Click += (_, _) => { if (_boundStat is { } s) onDrillDown(s); };
            (_pctText.MinWidth, _pctText.TextAlignment) = (44, TextAlignment.Right);
            (_shareTrack, _shareFillCol, _shareEmptyCol, _shareFill) = CreateProportionalTrack(BrushOf(AccessibleAccentColor()), 4, 2);
            _shareTrack.HorizontalAlignment = HAlign.Stretch;
            Content = VStack(6, Cols("*,Auto", 12, Cols("Auto,*,Auto", 8, _rankBadge, _titleText, _countBadge),
                Align(HStack(10, _speedText, _bytesText, _pctText), HAlign.Right)), _shareTrack);
        }
        public void Bind(int rank, ConnectionGroupStat stat, string groupBy, string lang) {
            (_boundStat, var en) = (stat, lang == "en");
            _rankBadge.Set($"#{rank}", rank <= 3 ? "accent" : "neutral");
            var label = string.IsNullOrWhiteSpace(stat.DisplayName) ? groupBy switch {
                "process" => en ? "(Unknown Process)" : "(未知进程)",
                "rule" => en ? "(Unmatched)" : "(无规则)",
                _ => en ? "(Unknown)" : "(未知)"
            } : (groupBy == "outbound" ? CleanStrategyName(stat.DisplayName, lang) : stat.DisplayName);
            SetText(_titleText, label);
            var countLbl = stat.ActiveCount > 0 && stat.ActiveCount < stat.ConnectionCount
                ? (en ? $"{stat.ActiveCount} live / {stat.ConnectionCount}" : $"{stat.ActiveCount} 活动 / 共 {stat.ConnectionCount}")
                : (en ? $"{stat.ConnectionCount} conns" : $"{stat.ConnectionCount} 条连接");
            _countBadge.Set(countLbl, stat.ActiveCount > 0 ? "teal" : "neutral");
            var hasRate = stat.DownloadRate > 0 || stat.UploadRate > 0; SetVis(_speedText, hasRate);
            if (hasRate) {
                SetText(_speedText, $"↓ {I18n.FormatRate(stat.DownloadRate)} · ↑ {I18n.FormatRate(stat.UploadRate)}");
                _speedText.Foreground = BrushOf(AccessibleSuccessColor());
            }
            var bytesStr = $"↓ {I18n.FormatBytes(stat.Download)} · ↑ {I18n.FormatBytes(stat.Upload)}";
            var ratio = Clamp(stat.TrafficShare, 0.0, 1.0);
            SetText(_bytesText, bytesStr); SetText(_pctText, $"{ratio * 100.0:0.0}%");
            (_shareTrack.Background, _shareFill.Background) = (DividerBrush(), BrushOf(AccessibleAccentColor()));
            SetVis(_shareFill, ratio > 0.0005); SetProportionalTrack(_shareFillCol, _shareEmptyCol, ratio);
            SetTip(this, en ? $"Click to filter connections for {label}" : $"点击下钻查看「{label}」的连接明细");
            SetName(this, $"{label}, {countLbl}, {bytesStr}");
        }
        public void Clear() => _boundStat = null;
    }
}
