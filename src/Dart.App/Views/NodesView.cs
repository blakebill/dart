using Dart.App.Helpers;
using Dart.Core.Converter;
using Dart.Core.Localization;
using Dart.Core.Models;
using Dart.Core.Parsers;
using Dart.Core.Runtime;
using Dart.Core.Smart;
using Dart.Core.Storage;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Navigation;
using Windows.UI;
using static System.Math;
using static Dart.App.Helpers.UiKit;
using static Microsoft.UI.Xaml.Visibility;
using AD = Dart.App.Dialogs.AppDialogs;
using HAlign = Microsoft.UI.Xaml.HorizontalAlignment;
using VAlign = Microsoft.UI.Xaml.VerticalAlignment;

namespace Dart.App.Views;

[Bindable]
public sealed partial class NodesView : ShellPageBase {
    private const string NoResultsEn = "No results", NoResultsZh = "无匹配节点";
    private const int InitialViewportPairCap = 9, PairCapSettleMs = 440;
    private const byte FlagSelected = 1 << 0, FlagCustom = 1 << 1, FlagPinned = 1 << 2, FlagAutoWinner = 1 << 3;
    private const byte FlagSmartWinner = 1 << 4, FlagFbWinner = 1 << 5, FlagSmartExcluded = 1 << 6, FlagHasOverride = 1 << 7;

    private sealed record PrecomputedNodeEntry(ProxyNode Node, string CleanName, string RegionCode, bool IsSupported,
        string? CompatReason, bool IsInfoNode, string ProtoUpper, string MetaStr);
    private readonly record struct NodeRenderState(PrecomputedNodeEntry Entry, int EffectiveDelay, int SortDelayKey,
        bool Tested, byte FbRank, byte Flags, SmartNodeQuality? Quality);

    private static readonly (string Key, string? Glyph)[] SubTabSpecs = [("nodes", "\uE774"), ("groups", "\uE8AB")];
    private static readonly (string Key, string? Glyph)[] PolicyModeSpecs =
        [("source", null), ("proxy", null), ("direct", null), ("reject", null)];
    private static readonly (string Key, string Zh, string En)[] SortOptions = [
        ("default", "默认顺序", "Default Order"), ("score", "Smart 评分最高", "Highest Smart Score"),
        ("latency", "延迟从低到高", "Lowest Latency"), ("name", "按名称排序", "Name A-Z")
    ];
    private static readonly Comparer<NodeRenderState> NameOrderComparer = Comparer<NodeRenderState>.Create(
        static (a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Entry.CleanName, b.Entry.CleanName));

    private SelectorBar _viewModeBar = null!;
    private Action<string[]?, string?> _syncViewModeBar = null!;
    private Action<UIElement, int, bool> _navigateSubTab = null!;
    private Action<CoreRuntimeStatus, List<string>, string, bool, bool>? _updateStrategies;
    private readonly BadgeSlot _countBadge = Align(new BadgeSlot(), HAlign.Left);
    private Grid _nodeToolsCluster = null!;
    private AutoSuggestBox _searchBox = null!;
    private Button _refreshGroupsBtn = null!, _testAllBtn = null!;
    private Border _regionBarCard = null!, _topCmdCard = null!;
    private InfoBar? _coreCompatBar, _groupsInfoBar;
    private ItemsRepeater _nodesRepeater = null!;
    private PooledElementFactory _pairFactory = null!;
    private NodePairContextMenu? _ctxMenu;
    private FrameworkElement[] _strategyElements = [];
    private readonly StackPanel _nodesPane = new() { Spacing = 8 }, _groupsPane = new() { Spacing = 8 },
        _groupsCardsStack = new() { Spacing = 6 };
    private readonly Grid _strategyGrid = new() { ColumnSpacing = 8, RowSpacing = 8 };
    private readonly SelectorBar _regionSelectorBar = new();
    private readonly Border _emptyStateHost = new() { Visibility = Collapsed };
    private readonly List<(Action<PolicyGroupViewItem> Sync, Action<bool> Compact)> _groupCardSlots = [];
    private readonly HashSet<string> _expandedPolicyGroups = new(StringComparer.Ordinal);
    private List<PrecomputedNodeEntry> _cachedNodeEntries = [];
    private List<NodeRegionSummary> _cachedRegionSummaries = [];
    private NodeRenderState[] _filteredStates = [];
    private long[] _sortKeys = [];
    private int _filteredCount, _boundPairsCount, _lastPairsRenderHash, _lastGroupsStructHash, _policyGroupsRebuildCount, _toolsTier = -1;
    private bool _suppressRegionEvent, _isCompactWidth, _hasInitialSyncRender, _hasPairsRenderHash, _pendingSuggestUpdate;
    private long _initialEntranceUntilTick, _lastTestSweepUiAt;
    private DispatcherQueueTimer? _expandPairsTimer;
    private SearchInputDebouncer? _searchDebouncer;
    private CoreRuntimeStatus _lastStatus = new();
    private HashSet<string> _lastSmartMembers = new(StringComparer.Ordinal);
    private Dictionary<string, int> _lastFallbackRanks = new(StringComparer.Ordinal);
    private string _activeRegionFilter = "ALL", _sortMode = "default", _lastLang = "zh", _cachedEntriesKey = "",
        _cachedSmartMembersKey = "", _lastStaticLabelsKey = "", _lastStrategyKey = "", _lastRegionBarKey = "",
        _cachedRegionSummariesKey = "";
    public override string TabKey => "nodes";
    protected override bool UseHostScrollHook => true;
    public string ActiveSubTab { get; private set; } = "nodes";
    internal bool HasRealizedItemsSourceForTest => Initialized && _nodesRepeater.ItemsSource != null;
    internal int CreatedPairRowCountForTest => _pairFactory?.CreatedCount ?? 0;
    internal int RenderedPolicyGroupCardCountForTest => _groupsCardsStack.Children.Count;
    internal int PolicyGroupsRebuildCountForTest => _policyGroupsRebuildCount;
    internal SettingsExpanderCard? GetPolicyGroupCardForTest(int index) =>
        index >= 0 && index < _groupsCardsStack.Children.Count ? _groupsCardsStack.Children[index] as SettingsExpanderCard : null;
    internal void RefreshPolicyGroupsForTest() {
        EnsureBuilt(); EnsureGroupsPaneBuilt();
        RenderPolicyGroupsBody(Ctrl.GetCachedPolicyGroupsView(), Ctrl.Store.CurrentLanguage == "en");
    }
    internal bool IsToolbarUnclippedAtCurrentWidthForTest => _testAllBtn.ActualWidth > 0 && _topCmdCard.ActualWidth > 0
        && _testAllBtn.TransformToVisual(_topCmdCard).TransformPoint(new(_testAllBtn.ActualWidth, 0)).X
           <= _topCmdCard.ActualWidth - _topCmdCard.BorderThickness.Right + 1.5;
    public NodesView() => NavigationCacheMode = NavigationCacheMode.Enabled;
    public void SetSubTab(string subTab) => SwitchSubTab(subTab, true);
    internal void TriggerSearchSuggestionsForTest(string query) { EnsureBuilt(); UpdateSearchSuggestions(query); }
    public override bool FocusSearchBox() => Initialized && ActiveSubTab == "nodes" && _searchBox.Focus(FocusState.Keyboard);
    protected override void OnPageLeft() { CancelSearchDebounce(); CancelInitialPairCap(); if (Initialized) _pairFactory?.TrimPool(); }
    protected override void OnPageUnloaded() { CancelSearchDebounce(); CancelInitialPairCap(); }
    protected override void OnViewportHeightChanged(double h) => _emptyStateHost.MinHeight = Clamp(h - 210, 100, 380);
    protected override Task RefreshCoreAsync(CoreRuntimeStatus? s, bool f) => RefreshAsync(s, f);
    private void CancelSearchDebounce() { _pendingSuggestUpdate = false; _searchDebouncer?.Cancel(); }
    private void CancelInitialPairCap() { _initialEntranceUntilTick = 0; _expandPairsTimer?.Stop(); }
    private void SyncSubTabToolbar() {
        var g = ActiveSubTab == "groups"; SetVis(_nodeToolsCluster, !g);
        SetVis(_refreshGroupsBtn, g);
    }
    protected override void OnHostScrolled(ScrollViewer sv) {
        if (_initialEntranceUntilTick > 0 && ActiveSubTab == "nodes" && sv.VerticalOffset > 8) FlushInitialPairCap();
    }
    internal void SelectSubTabForTest(string subTab) {
        EnsureBuilt();
        foreach (var it in _viewModeBar.Items)
            if (it is SelectorBarItem { Tag: string t } && EqI(t, subTab)) { _viewModeBar.SelectedItem = it; return; }
    }
    protected override void OnPageEntered(NavigationEventArgs e, bool wasInit) {
        if (e.Parameter is string subTab && !string.IsNullOrWhiteSpace(subTab)) SetSubTab(subTab);
        if (!wasInit) return;
        var s = Ctrl.Store.GetSettings(); ApplyStaticLabels(s);
        if (ActiveSubTab == "nodes") RenderNodesInitialSync();
        else { EnsureGroupsPaneBuilt(); RenderPolicyGroupsBody(Ctrl.GetCachedPolicyGroupsView(), s.Language == "en"); }
    }
    public void TrimForBackground() {
        (RefreshSeq, _hasInitialSyncRender, _hasPairsRenderHash) = (RefreshSeq + 1, false, false);
        DetachHostScroll(); CancelSearchDebounce(); CancelInitialPairCap();
        _lastGroupsStructHash = _boundPairsCount = _filteredCount = 0;
        if (!Initialized) return;
        (_nodesRepeater.MinHeight, _nodesRepeater.ItemsSource) = (0, null);
        _pairFactory?.TrimPool();
        _groupsCardsStack.Children.Clear(); _groupCardSlots.Clear();
    }
    protected override void BuildView() {
        Shell.CachedNodesViewRef = new(this);
        (_viewModeBar, _, _syncViewModeBar) = CreateSelectorBar(SubTabSpecs, "nodes",
            (sub, idx) => { SwitchSubTab(sub, false); _ = RunSafe(() => RefreshAsync(forceImmediate: false)); });
        Id(_viewModeBar, "NodesSubTabBar");
        _searchBox = Id(CreateSearchBox(T("nodes.searchPlaceholder"), 168), "NodesSearchBox");
        static void PickSuggest(AutoSuggestBox s, object? item) {
            if (item is string c && c is not (NoResultsEn or NoResultsZh)) s.Text = c;
        }
        _searchDebouncer = new(DispatcherQueue, () => {
            if (!Initialized || !IsPageActive) return;
            if (_pendingSuggestUpdate) {
                _pendingSuggestUpdate = false;
                UpdateSearchSuggestions(_searchBox.Text);
            }
            ApplyFilterAndSort();
        });
        _searchBox.TextChanged += (s, a) => {
            CancelInitialPairCap();
            if (a.Reason == AutoSuggestionBoxTextChangeReason.UserInput) {
                if (string.IsNullOrWhiteSpace(s.Text)) {
                    _pendingSuggestUpdate = false;
                    UpdateSearchSuggestions(s.Text);
                    _searchDebouncer.FlushNow();
                } else {
                    _pendingSuggestUpdate = true;
                    _searchDebouncer.Schedule();
                }
            } else {
                _pendingSuggestUpdate = false;
                _searchDebouncer.FlushNow();
            }
        };
        _searchBox.SuggestionChosen += (s, a) => PickSuggest(s, a.SelectedItem);
        _searchBox.QuerySubmitted += (s, a) => {
            CancelInitialPairCap(); PickSuggest(s, a.ChosenSuggestion);
            s.IsSuggestionListOpen = false;
            _pendingSuggestUpdate = false;
            _searchDebouncer.FlushNow();
        };
        var (sortDrop, syncSort) = CreateLocalizedRadioDropDown("NodeSortGroup", SortOptions, _sortMode, m => {
            CancelSearchDebounce(); CancelInitialPairCap(); _sortMode = m;
            ApplyFilterAndSort();
        }, "\uE8CB", "O");
        Id(sortDrop, "NodesSortDropDown");
        var smartRegionsBtn = CreateActionButton("\uE816", "", out var smartLbl, out _, out _, accessKey: "G");
        OnClickSafe(smartRegionsBtn, async () => {
            await AD.ShowSmartRegionsDialogAsync(XamlRoot, Ctrl); await RefreshAsync(forceImmediate: true);
        });
        _testAllBtn = Id(CreateActionButton("\uEC4A", "", out var testAllLbl, out var testAllRing, out var testAllIcon,
            withRing: true, accent: true, accessKey: "E", bold: true, fontSize: 13, padding: new(12, 0, 12, 0)),
            "NodesTestAllButton");
        OnClickSafe(_testAllBtn, async () => {
            await Ctrl.TestAllNodesDelayAsync((_, _) => {
                var (now, prev) = (Environment.TickCount64, Interlocked.Read(ref _lastTestSweepUiAt));
                if (now - prev < 220 || Interlocked.CompareExchange(ref _lastTestSweepUiAt, now, prev) != prev) return;
                DispatcherQueue.TryEnqueue(() => { if (IsPageActive && ActiveSubTab == "nodes") ApplyFilterAndSort(); });
            });
            if (IsPageActive) await RefreshAsync(forceImmediate: true);
        }, disableSelf: true, ring: testAllRing, hideIcon: testAllIcon);
        _nodeToolsCluster = new() { ColumnSpacing = 6, RowSpacing = 6, Children = { _searchBox, sortDrop, smartRegionsBtn, _testAllBtn } };
        (_refreshGroupsBtn = CreateActionButton(null, "", out var refreshGroupsLbl, out _, out _, accessKey: "R", padding: new(12, 0, 12, 0)))
            .Visibility = Collapsed;
        OnClickSafe(_refreshGroupsBtn, () => RefreshAsync(forceImmediate: true));
        var rightHost = new Grid { Children = { _nodeToolsCluster, _refreshGroupsBtn } };
        var (topCmdBar, applyCmdW) = CreateReflowCommandHeader(_viewModeBar, _countBadge, rightHost, 700, stretchWrappedRight: true);
        OnWidth(applyCmdW);
        OnWidth(w => {
            var tier = w < 540 ? 2 : w < 700 ? 1 : 0;
            if (tier == _toolsTier) return;
            _toolsTier = tier;
            if (tier == 0) {
                SetCols(_nodeToolsCluster, "Auto,Auto,Auto,Auto");
                (_searchBox.Width, _searchBox.MinWidth, _searchBox.MaxWidth, _searchBox.HorizontalAlignment) =
                    (168, 0, double.PositiveInfinity, HAlign.Left);
                (_nodeToolsCluster.HorizontalAlignment, _refreshGroupsBtn.HorizontalAlignment) = (HAlign.Right, HAlign.Right);
                SetPos(_searchBox, 0, 0); SetPos(sortDrop, 0, 1); SetPos(smartRegionsBtn, 0, 2); SetPos(_testAllBtn, 0, 3);
            } else if (tier == 1) {
                SetCols(_nodeToolsCluster, "1*,Auto,Auto,Auto");
                (_searchBox.Width, _searchBox.MinWidth, _searchBox.MaxWidth, _searchBox.HorizontalAlignment) =
                    (double.NaN, 120, 240, HAlign.Stretch);
                (_nodeToolsCluster.HorizontalAlignment, _refreshGroupsBtn.HorizontalAlignment) = (HAlign.Stretch, HAlign.Left);
                SetPos(_searchBox, 0, 0); SetPos(sortDrop, 0, 1); SetPos(smartRegionsBtn, 0, 2); SetPos(_testAllBtn, 0, 3);
            } else {
                SetCols(_nodeToolsCluster, "Auto,Auto,Auto,1*", rows: 2);
                (_searchBox.Width, _searchBox.MinWidth, _searchBox.MaxWidth, _searchBox.HorizontalAlignment) =
                    (double.NaN, 120, double.PositiveInfinity, HAlign.Stretch);
                (_nodeToolsCluster.HorizontalAlignment, _refreshGroupsBtn.HorizontalAlignment) = (HAlign.Stretch, HAlign.Left);
                SetPos(_searchBox, 0, 0, 4); SetPos(sortDrop, 1, 0); SetPos(smartRegionsBtn, 1, 1); SetPos(_testAllBtn, 1, 2);
            }
        });
        OnLoc((lang, en) => {
            var nSmart = Ctrl.Store.GetSettings().SmartRegions.Count;
            syncSort(en, _sortMode); SetA11y(sortDrop, en ? "Sort nodes" : "节点排序", en ? "Sort nodes (Alt+O)" : "节点排序 (Alt+O)");
            smartLbl.Text = nSmart == 0 ? "Smart" : $"Smart ({nSmart})";
            SetA11y(smartRegionsBtn, smartLbl.Text, nSmart == 0
                ? (en ? "Configure Smart region scope (Alt+G)" : "配置 Smart 地区范围 (Alt+G)")
                : (en ? $"Smart region scope ({nSmart} selected) (Alt+G)" : $"Smart 地区范围（已选 {nSmart} 个地区） (Alt+G)"));
            (testAllLbl.Text, refreshGroupsLbl.Text) = (I18n.T("dash.testAll", lang), en ? "Refresh" : "刷新");
            SetTip(_testAllBtn, $"{testAllLbl.Text} (Alt+E)");
        });
        _regionSelectorBar.SelectionChanged += (_, _) => {
            if (_suppressRegionEvent || _regionSelectorBar.SelectedItem is not SelectorBarItem { Tag: string code }) return;
            CancelSearchDebounce(); CancelInitialPairCap(); _activeRegionFilter = code;
            ApplyFilterAndSort();
        };
        _regionBarCard = MakePanel(new ScrollViewer {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden, HorizontalScrollMode = ScrollMode.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollMode = ScrollMode.Disabled, Content = _regionSelectorBar
        }, new(6, 0, 6, 0));
        (_nodesRepeater, _pairFactory) = CreatePooledRepeater(
            () => new NodePairRowControl(Ctrl, () => RefreshAsync(forceImmediate: true),
                (s, t, a) => (_ctxMenu ??= new(Ctrl, () => XamlRoot, () => RefreshAsync(forceImmediate: true))).Show(s, t, a)),
            BindPairRow, r => r.ClearBinding(), 6, 16);
        (_nodesRepeater.HorizontalCacheLength, _nodesRepeater.VerticalCacheLength) = (0, 0.5);
        AddTo(_nodesPane, _strategyGrid, _regionBarCard, _emptyStateHost, _nodesRepeater);
        var (subTabFrame, navSubTab) = CreateSubTabFrame(_nodesPane, 0); _navigateSubTab = navSubTab;
        _topCmdCard = MakePanel(topCmdBar, new(10, 4, 10, 4));
        Content = VStack(8, _topCmdCard, subTabFrame);
    }
    protected override void OnViewReady() {
        if (AreAnimationsEnabled()) _initialEntranceUntilTick = Environment.TickCount64 + PairCapSettleMs;
        ApplyStaticLabels(Ctrl.Store.GetSettings()); RenderNodesInitialSync();
    }
    private void BindPairRow(NodePairRowControl row, int pairIdx) {
        int step = _isCompactWidth ? 1 : 2, left = pairIdx * step;
        if ((uint)left >= (uint)_filteredCount) return;
        var hasR = step == 2 && left + 1 < _filteredCount;
        row.Bind(in _filteredStates[left], hasR, in _filteredStates[hasR ? left + 1 : left], _isCompactWidth, _lastLang);
    }
    private void FlushInitialPairCap() {
        _expandPairsTimer?.Stop();
        if (_initialEntranceUntilTick == 0) return;
        _initialEntranceUntilTick = 0;
        if (Initialized && IsPageActive && ActiveSubTab == "nodes" && _filteredCount > 0) RebuildNodePairs();
    }
    private void EnsureGroupsPaneBuilt() {
        if (_groupsInfoBar == null) AddTo(_groupsPane, _groupsInfoBar = MakeInfoBar(open: true), _groupsCardsStack);
    }
    private void RenderNodesInitialSync() {
        try {
            var (s, c) = (Ctrl.Store.GetSettings(), Ctrl.LastRuntimeStatus);
            _lastLang = s.Language;
            var st = c != null && c.Running == Ctrl.Core.IsRunning ? c : new CoreRuntimeStatus {
                Running = Ctrl.Core.IsRunning, ClashMode = s.ClashMode, Selected = Ctrl.Store.SelectedNode,
                ActiveProfileId = Ctrl.GetEffectiveActiveProfileId()
            };
            RenderNodesBody(st, Ctrl.GetCachedDisplayNodes(), s); _hasInitialSyncRender = true;
        } catch { }
    }
    private void ApplyStaticLabels(AppSettings s) {
        var key = $"{s.Language}|{ActiveSubTab}|{_sortMode}|{s.SmartRegions.Count}";
        if (Eq(key, _lastStaticLabelsKey)) return;
        (_lastStaticLabelsKey, var lang) = (key, s.Language); var en = lang == "en";
        _syncViewModeBar([en ? "Outbound Nodes" : "出站节点", en ? "Policy Groups" : "策略组分流"], ActiveSubTab);
        SyncSubTabToolbar(); SetSearchPlaceholder(_searchBox, I18n.T("nodes.searchPlaceholder", lang));
        ApplyLoc(lang);
    }
    private void UpdateSearchSuggestions(string rawQuery) {
        var q = rawQuery.Trim();
        if (q.Length == 0 || _cachedNodeEntries.Count == 0) { _searchBox.ItemsSource = null; return; }
        var (matches, seen) = (new List<string>(8), new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        for (var i = 0; i < _cachedNodeEntries.Count && matches.Count < 8; i++)
            if (_cachedNodeEntries[i].CleanName is var c && c.Contains(q, StringComparison.OrdinalIgnoreCase) && seen.Add(c)) matches.Add(c);
        _searchBox.ItemsSource = AotItemsVector.FromStrings(matches.Count == 0 ? new[] { IsEn ? NoResultsEn : NoResultsZh } : matches);
    }
    protected override void OnResponsiveWidthChanged(double width, bool force) {
        var compact = width < 680;
        if (!force && compact == _isCompactWidth) return;
        _isCompactWidth = compact;
        if (_strategyElements.Length > 0) ReflowGrid(_strategyGrid, compact, [1.0, 1.0, 1.0], _strategyElements);
        foreach (var slot in _groupCardSlots) slot.Compact(compact);
        if (_filteredCount > 0) RebuildNodePairs();
    }
    private void RebuildNodePairs() {
        var totalPairs = _isCompactWidth ? _filteredCount : (_filteredCount + 1) / 2;
        var isCapped = _initialEntranceUntilTick > 0 && Environment.TickCount64 < _initialEntranceUntilTick
            && totalPairs > InitialViewportPairCap;
        var hc = new HashCode();
        hc.Add(HashCode.Combine(_lastLang, ThemeKey, _isCompactWidth, isCapped, _cachedEntriesKey, _filteredCount));
        for (var i = 0; i < _filteredCount; i++) {
            ref readonly var s = ref _filteredStates[i];
            hc.Add(HashCode.Combine(s.Entry.Node.Name, s.EffectiveDelay, s.Tested, s.FbRank, s.Flags,
                s.Quality?.Level, s.Quality?.Score));
        }
        var renderHash = hc.ToHashCode();
        if (_hasPairsRenderHash && renderHash == _lastPairsRenderHash && _filteredCount > 0 && _nodesRepeater.ItemsSource != null) return;
        (_hasPairsRenderHash, _lastPairsRenderHash) = (true, renderHash);
        if (totalPairs == 0) { (_nodesRepeater.MinHeight, _boundPairsCount, _nodesRepeater.ItemsSource) = (0, 0, null); return; }
        _nodesRepeater.MinHeight = isCapped ? Max(0, totalPairs * 62.0 - 6.0) : 0;
        SyncRepeater(_nodesRepeater, isCapped ? InitialViewportPairCap : totalPairs, ref _boundPairsCount,
            (el, idx) => { if (el is NodePairRowControl row) BindPairRow(row, idx); });
        if (!isCapped) return;
        if (_expandPairsTimer == null) {
            _expandPairsTimer = DispatcherQueue.CreateTimer();
            (_expandPairsTimer.IsRepeating, _expandPairsTimer.Interval) = (false, TimeSpan.FromMilliseconds(480));
            _expandPairsTimer.Tick += (_, _) => FlushInitialPairCap();
        }
        if (!_expandPairsTimer.IsRunning) _expandPairsTimer.Start();
    }
    private void SwitchSubTab(string subTab, bool suppressAnim) {
        CancelSearchDebounce(); CancelInitialPairCap();
        ActiveSubTab = EqI(subTab, "groups") ? "groups" : "nodes";
        if (!Initialized) return;
        if (ActiveSubTab == "groups") { EnsureGroupsPaneBuilt(); RenderPolicyGroupsBody(Ctrl.GetCachedPolicyGroupsView(), IsEn); } else if (!_hasInitialSyncRender) RenderNodesInitialSync();
        if (suppressAnim) _syncViewModeBar(null, ActiveSubTab);
        SyncSubTabToolbar();
        if (!suppressAnim) SubTransitionTick = Environment.TickCount64;
        _navigateSubTab(ActiveSubTab == "groups" ? _groupsPane : _nodesPane, ActiveSubTab == "groups" ? 1 : 0, suppressAnim);
    }
    private async Task RefreshAsync(CoreRuntimeStatus? preloadedStatus = null, bool forceImmediate = false) {
        if (!Initialized || !IsPageActive) return;
        var seq = ++RefreshSeq;
        var hasSync = ActiveSubTab == "groups" ? _groupsCardsStack.Children.Count > 0 : _hasInitialSyncRender;
        var defer = !forceImmediate && hasSync && IsInEntranceSettle;
        if (!await WaitEntranceSettleAsync(seq, skip: !defer)) return;
        if (defer) preloadedStatus = null;
        SyncWidthIfChanged();
        var s = Ctrl.Store.GetSettings();
        _lastLang = s.Language; ApplyStaticLabels(s);
        if (ActiveSubTab == "groups") {
            EnsureGroupsPaneBuilt(); var groups = await Ctrl.GetPolicyGroupsViewAsync();
            if (seq == RefreshSeq && IsPageActive && ActiveSubTab == "groups") RenderPolicyGroupsBody(groups, s.Language == "en");
            return;
        }
        var st = preloadedStatus ?? await Ctrl.GetRuntimeStatusAsync(queryAllGroups: true);
        var smartTask = st.Running ? FetchSmartInspectSafeAsync() : Task.CompletedTask;
        var allNodes = await Ctrl.GetAllDisplayNodesAsync();
        await smartTask;
        if (seq != RefreshSeq || !IsPageActive) return;
        if (_initialEntranceUntilTick > 0 && Environment.TickCount64 >= _initialEntranceUntilTick) CancelInitialPairCap();
        RenderNodesBody(st, allNodes, s); _hasInitialSyncRender = true;
    }
    private async Task FetchSmartInspectSafeAsync() {
        try { await Ctrl.GetSmartInspectAsync(32); } catch { }
    }
    private void EnsurePrecomputedEntries(IReadOnlyList<ProxyNode> allNodes, SubscriptionMetadata? sub, AppSettings settings) {
        string first = allNodes.Count > 0 ? allNodes[0].Name : "", last = allNodes.Count > 0 ? allNodes[^1].Name : "";
        var dpHash = new HashCode();
        var hasDialerProxy = false;
        foreach (var n in allNodes) {
            if (!hasDialerProxy && ProxyProtocolCatalog.HasDialerProxy(n)) hasDialerProxy = true;
            if (EqI(n.Type, "halo")) {
                var hu = ProxyProtocolCatalog.ExtractHaloUdpRelayMode(n);
                dpHash.Add(HashCode.Combine(n.Name, n.DialerProxy, n.Network, n.Flow, n.Udp, hu));
            } else if (n.DialerProxy != null) dpHash.Add(HashCode.Combine(n.Name, n.DialerProxy));
        }
        var key = $"{sub?.Id}|{sub?.UpdatedAt}|{Ctrl.Store.CustomNodesVersion}|{settings.UseBuiltinRules}|"
            + $"{string.Join(',', settings.SmartRegions ?? [])}|{allNodes.Count}|{first}|{last}|{dpHash.ToHashCode()}";
        if (key == _cachedEntriesKey && _cachedNodeEntries.Count == allNodes.Count) return;
        _cachedEntriesKey = key;
        HashSet<string> invalidChained = hasDialerProxy
            ? CoreConfigBuilder.FindInvalidChainedNodeNames(allNodes,
                settings.UseBuiltinRules ? null : Ctrl.Store.GetSubscriptionPolicyGroups(Ctrl.Store.ActiveSubId),
                (sub?.ProviderCount ?? 0) > 0, settings.SmartRegions, settings.UseBuiltinRules)
            : [];
        var (entries, parts) = (new List<PrecomputedNodeEntry>(allNodes.Count), new List<string>(6));
        foreach (var n in allNodes) {
            var supported = ProxyProtocolCatalog.IsNodeSupported(n, out var compatReason); parts.Clear();
            if (supported && invalidChained.Contains(n.Name)) (supported, compatReason) = (false, "dialer-proxy-invalid");
            if (ProxyProtocolCatalog.ExtractDialerProxy(n) is { } dp) parts.Add($"🔗 {StripLeadingFlagRunes(dp)}");
            if (EqI(n.Type, "halo")) foreach (var tag in CoreConfigBuilder.GetHaloFeatureTags(n)) parts.Add(tag);
            else {
                if (!string.IsNullOrEmpty(n.Network)) parts.Add(n.Network.ToUpperInvariant());
                if (n.Tls == true) parts.Add(n.Reality != null ? "Reality" : "TLS");
            }
            if (!string.IsNullOrEmpty(n.CustomNodeId)) parts.Add($"{n.Server}:{n.Port}");
            else if (!string.IsNullOrEmpty(n.ProviderName)) parts.Add(n.ProviderName);
            entries.Add(new(n, StripLeadingFlagRunes(n.Name), NodeRegionDetector.DetectRegion(n), supported, compatReason,
                PolicyGroupNormalizer.IsInfoPseudoNodeName(n.Name), n.Type.ToUpperInvariant(),
                parts.Count > 0 ? string.Join(" · ", parts) : ""));
        }
        _cachedNodeEntries = entries;
    }
    private void RenderNodesBody(CoreRuntimeStatus st, IReadOnlyList<ProxyNode> allNodes, AppSettings settings) {
        var (lang, en) = (settings.Language, settings.Language == "en");
        var sub = Ctrl.Store.GetSubscriptionMetadata(Ctrl.Store.ActiveSubId); var provCount = sub?.ProviderCount ?? 0;
        EnsurePrecomputedEntries(allNodes, sub, settings);
        var (incompat, reasons) = (0, (HashSet<string>?)null);
        foreach (var e in _cachedNodeEntries) {
            if (e.IsSupported) continue;
            incompat++; if (!string.IsNullOrEmpty(e.CompatReason)) (reasons ??= new(StringComparer.Ordinal)).Add(e.CompatReason);
        }
        if (incompat > 0) {
            if (_coreCompatBar == null) _nodesPane.Children.Insert(1, _coreCompatBar = MakeInfoBar(InfoBarSeverity.Warning));
            var summary = CoreConfigBuilder.FormatCompatibilityReasonSummary((IEnumerable<string>?)reasons ?? [], en);
            (_coreCompatBar.Title, _coreCompatBar.Message, _coreCompatBar.IsOpen, _coreCompatBar.Visibility) = (
                en ? "Protocol Compatibility Notice" : "协议兼容性提示",
                en ? $"Skipped {incompat} unsupported node(s) ({summary}) automatically."
                   : $"当前订阅中有 {incompat} 个暂不支持的节点（{summary}），下发配置与 Smart 选路时已自动跳过。", true, Visible);
        } else if (_coreCompatBar != null) (_coreCompatBar.IsOpen, _coreCompatBar.Visibility) = (false, Collapsed);
        _countBadge.Set(provCount > 0
            ? (en ? $"{allNodes.Count} nodes · {provCount} providers" : $"{allNodes.Count} 节点 · {provCount} 代理集")
            : incompat > 0 ? (en ? $"{allNodes.Count - incompat} / {allNodes.Count} nodes"
                : $"可用 {allNodes.Count - incompat} / {allNodes.Count} 节点")
            : (en ? $"{allNodes.Count} nodes" : $"{allNodes.Count} 节点"), "accent");
        var customFb = CoreConfigBuilder.ResolveCustomFallbackNames(sub?.FallbackNodes, allNodes);
        _lastFallbackRanks = new(customFb.Count, StringComparer.Ordinal);
        for (var i = 0; i < customFb.Count; i++) _lastFallbackRanks[customFb[i]] = i + 1;
        RenderStrategyCards(st, customFb, allNodes.Count > 0, settings.SmartMode, lang, en);
        if (allNodes.Count == 0) {
            (_filteredCount, _boundPairsCount, _hasPairsRenderHash, _lastRegionBarKey) = (0, 0, false, "");
            (_regionBarCard.Visibility, _nodesRepeater.Visibility, _nodesRepeater.ItemsSource) = (Collapsed, Collapsed, null);
            _emptyStateHost.Child = MakeEmptyActionPanel(en ? "No nodes available" : "暂无可用节点",
                en ? "Add local nodes or import a remote subscription in Profiles." : "可前往「配置与订阅」添加本地节点或导入远程订阅。",
                I18n.T("profile.manage", lang), () => Shell.NavigateToTab("subs"));
            _emptyStateHost.Visibility = Visible;
            return;
        }
        var regSumKey = $"{_cachedEntriesKey}|{lang}";
        if (!Eq(regSumKey, _cachedRegionSummariesKey)) {
            _cachedRegionSummariesKey = regSumKey;
            var counts = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var e in _cachedNodeEntries) counts[e.RegionCode] = counts.GetValueOrDefault(e.RegionCode) + 1;
            _cachedRegionSummaries = [.. counts.Select(kv => new NodeRegionSummary {
                Code = kv.Key, Label = NodeRegionDetector.GetRegionLabel(kv.Key, lang), Count = kv.Value
            }).OrderBy(static r => r.Code == NodeRegionDetector.OtherRegion ? 1 : 0).ThenByDescending(static r => r.Count)
              .ThenBy(static r => r.Code, StringComparer.Ordinal)];
        }
        var regions = _cachedRegionSummaries;
        if (_activeRegionFilter != "ALL" && regions.All(r => r.Code != _activeRegionFilter)) _activeRegionFilter = "ALL";
        var regKey = $"{lang}|{allNodes.Count}|{_activeRegionFilter}|{string.Join(';', regions.Select(static r => $"{r.Code}:{r.Count}"))}";
        if (regKey != _lastRegionBarKey || _regionSelectorBar.Items.Count == 0) {
            (_lastRegionBarKey, _suppressRegionEvent) = (regKey, true);
            try {
                _regionSelectorBar.Items.Clear();
                var sel = new SelectorBarItem { Text = en ? $"All ({allNodes.Count})" : $"全部 ({allNodes.Count})", Tag = "ALL", FontSize = 14 };
                _regionSelectorBar.Items.Add(sel);
                foreach (var reg in regions) {
                    var rItem = new SelectorBarItem { Text = $"{reg.Label} ({reg.Count})", Tag = reg.Code, FontSize = 14 };
                    if (_activeRegionFilter == reg.Code) sel = rItem; _regionSelectorBar.Items.Add(rItem);
                }
                _regionSelectorBar.SelectedItem = sel;
            } finally { _suppressRegionEvent = false; }
        }
        SetVis(_regionBarCard, regions.Count > 1); (_lastStatus, _lastLang) = (st, lang);
        var smartRegions = NodeRegionDetector.NormalizeSmartRegions(settings.SmartRegions);
        var smartKey = smartRegions.Count == 0 ? _cachedEntriesKey : $"{_cachedEntriesKey}|{string.Join(',', smartRegions)}";
        if (smartKey != _cachedSmartMembersKey) {
            _cachedSmartMembersKey = smartKey;
            var allowed = new HashSet<string>(smartRegions, StringComparer.Ordinal);
            var nextSmart = new HashSet<string>(_cachedNodeEntries
                .Where(e => !ProxyProtocolCatalog.HasDialerProxy(e.Node) && (allowed.Count == 0 || allowed.Contains(e.RegionCode)))
                .Select(static e => e.Node.Name), StringComparer.Ordinal);
            if (nextSmart.Count == 0)
                foreach (var e in _cachedNodeEntries) if (!ProxyProtocolCatalog.HasDialerProxy(e.Node)) nextSmart.Add(e.Node.Name);
            _lastSmartMembers = nextSmart;
        }
        ApplyFilterAndSort();
    }
    private void RenderStrategyCards(CoreRuntimeStatus st, List<string> customFb, bool hasNodes,
        string smartMode, string lang, bool en) {
        int? DelayOf(string? n) => n != null ? Ctrl.GetEffectiveNodeDelay(n) : null;
        var smart = st.Running ? Ctrl.PeekSmartInspect() : null;
        var smartLastSeq = SmartSelectionEngine.GetLatestDecision(smart?.Decisions)?.Sequence ?? 0L;
        var key = $"{lang}|{ThemeKey}|{hasNodes}|{st.Running}|{st.Selected}|{st.AutoNow}:{DelayOf(st.AutoNow)}|"
                + $"{st.SmartNow}:{DelayOf(st.SmartNow)}|{st.FallbackNow}:{DelayOf(st.FallbackNow)}|{string.Join(',', customFb)}|"
                + $"{smartMode}|{smart?.Mode}|{smart?.Preferred}|{smart?.Buckets.Count ?? 0}|{smartLastSeq}";
        if (_updateStrategies != null && key == _lastStrategyKey) return;
        _lastStrategyKey = key;
        if (_updateStrategies == null) {
            _strategyGrid.Children.Clear(); _strategyElements = new FrameworkElement[3];
            (string Key, string Title, string Glyph, Color Accent)[] defs = [
                (AppConstants.AutoGroup, "Auto", "\uEC4A", StatusGreen),
                (AppConstants.SmartGroup, "Smart", "\uE945", AccentBlue),
                (AppConstants.FallbackGroup, "Fallback", "\uEA18", StatusYellow)];
            Action<CoreRuntimeStatus, List<string>, string, bool, bool>? updaters = null;
            for (var i = 0; i < 3; i++) {
                var (d, idx) = (defs[i], i);
                TextBlock titleTxt = Txt(d.Title, 14, bold: true), descTxt = Txt(size: 12, subtle: true, ellipsis: true),
                          nowTxt = Txt(size: 12, ellipsis: true);
                BadgeSlot activeBadge = new() { Visibility = Collapsed }, delayBadge = new() { Visibility = Collapsed };
                BadgeSlot? modeBadge = idx == 1 ? new() : null;
                FrameworkElement titleSlot = modeBadge != null ? HTrimRow("Auto,*", 6, titleTxt, modeBadge) : titleTxt;
                var hdr = Cols("Auto,1*,Auto", 8, MakeIconChip(d.Glyph, d.Accent, 28, 13, 6), titleSlot, activeBadge);
                if (idx == 2) hdr.Margin = new(0, 0, 30, 0);
                var btn = new Button {
                    HorizontalAlignment = HAlign.Stretch, HorizontalContentAlignment = HAlign.Stretch,
                    VerticalContentAlignment = VAlign.Stretch, Padding = new(12, 8, 12, 8), CornerRadius = new(8),
                    BorderThickness = new(1), Content = VStack(4, hdr, descTxt, Cols("1*,Auto", 6, nowTxt, delayBadge))
                };
                SetName(btn, d.Title);
                OnClickSafe(btn, async () => { await Ctrl.SelectNodeAsync(d.Key); await RefreshAsync(forceImmediate: true); });
                (Button? editBtn, FontIcon? editIcon, FrameworkElement slotEl) = (null, null, btn);
                if (idx == 2) {
                    editBtn = Align(MakeIconButton("\uE70F", out editIcon, 12, 28, true), HAlign.Right, VAlign.Top);
                    (editIcon.Foreground, editBtn.Margin) = (SubtleTextBrush(), new(0, 8, 8, 0));
                    OnClickSafe(editBtn, async () => {
                        if (await AD.ShowFallbackConfigDialogAsync(XamlRoot, Ctrl, Lang)) await RefreshAsync(forceImmediate: true);
                    });
                    slotEl = new Grid { Children = { btn, editBtn } };
                }
                _strategyElements[i] = slotEl; _strategyGrid.Children.Add(slotEl);
                updaters += (curSt, fb, cfgSmartMode, anyNodes, isEn) => {
                    var curSmart = curSt.Running ? Ctrl.PeekSmartInspect() : null;
                    if (modeBadge != null) {
                        var effMode = !string.IsNullOrEmpty(curSmart?.Mode) ? curSmart.Mode : cfgSmartMode;
                        modeBadge.Set(SmartSelectionEngine.FormatModeLabel(effMode, isEn), "neutral");
                    }
                    var smartDesc = SmartSelectionEngine.FormatStrategyCardSubtitle(isEn);
                    var smartNow = SmartSelectionEngine.ResolveEffectiveSmartNow(
                        curSt.SmartNow, curSmart, Ctrl.PeekNodeQualities());
                    var (desc, now) = idx switch {
                        0 => (isEn ? "Periodic concurrent probing for lowest-latency routing" : "周期性并发探测，动态优选最低时延", curSt.AutoNow),
                        1 => (smartDesc, smartNow),
                        _ => (fb.Count > 0 ? (isEn ? $"{fb.Count}-tier failover · Primary: {StripLeadingFlagRunes(fb[0])}"
                            : $"已编排 {fb.Count} 级主备 · 首选：{StripLeadingFlagRunes(fb[0])}")
                            : (isEn ? "Priority primary-backup guard with instant failover" : "主备优先级守卫，故障秒级无缝接管"), curSt.FallbackNow)
                    };
                    var (sel, ms) = (curSt.Selected == d.Key, DelayOf(now));
                    (titleTxt.Foreground, nowTxt.Foreground, descTxt.Foreground) = (PrimaryTextBrush(), PrimaryTextBrush(), SubtleTextBrush());
                    SetText(descTxt, desc);
                    SetText(nowTxt, $"{(isEn ? "Current: " : "当前：")}{(now != null ? StripLeadingFlagRunes(now) : "-")}");
                    if (sel) activeBadge.Set(isEn ? "Active" : "使用中", "active");
                    activeBadge.SetVisible(sel); delayBadge.SetDelay(ms);
                    SetStyle(btn, sel ? TryGetStyle("SelectedCardButtonStyle") : null);
                    btn.BorderThickness = new(sel ? (IsHighContrast ? 2 : 1.5) : 1);
                    AutomationProperties.SetHelpText(btn, desc);
                    if (idx == 1)
                        SetToolTipIfChanged(btn, curSmart != null ? SmartSelectionEngine.FormatDashboardSmartSummary(curSmart, isEn) : null);
                    if (editBtn == null) return;
                    editBtn.IsEnabled = anyNodes; if (editIcon != null) editIcon.Foreground = SubtleTextBrush();
                    SetA11y(editBtn, isEn ? "Configure primary & backup order" : "配置主备节点顺序");
                };
            }
            _updateStrategies = updaters; ReflowGrid(_strategyGrid, _isCompactWidth, [1.0, 1.0, 1.0], _strategyElements);
        }
        _updateStrategies!(st, customFb, smartMode, hasNodes, en);
    }
    private void ApplyFilterAndSort() {
        if (!Initialized || _cachedNodeEntries.Count == 0) return;
        var (en, query) = (_lastLang == "en", _searchBox.Text.Trim());
        if (query is NoResultsEn or NoResultsZh) query = "";
        if (_filteredStates.Length < _cachedNodeEntries.Count) _filteredStates = new NodeRenderState[_cachedNodeEntries.Count];
        var (qualities, st) = (Ctrl.PeekNodeQualities(), _lastStatus);
        var effSmartNow = SmartSelectionEngine.ResolveEffectiveSmartNow(st.SmartNow, Ctrl.PeekSmartInspect(), qualities);
        bool filterRegion = _activeRegionFilter != "ALL", hasQuery = query.Length > 0;
        bool isSmartSel = st.Selected == AppConstants.SmartGroup, isFbSel = st.Selected == AppConstants.FallbackGroup;
        var (baseFlags, overrideName, count) = (st.NodeOverride != null ? FlagHasOverride : (byte)0, st.NodeOverride?.Name, 0);
        foreach (var e in _cachedNodeEntries) {
            if (filterRegion && e.RegionCode != _activeRegionFilter) continue;
            if (hasQuery && !e.Node.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
                && !e.ProtoUpper.Contains(query, StringComparison.OrdinalIgnoreCase)) continue;
            var name = e.Node.Name; SmartNodeQuality? qInfo = null;
            qualities?.TryGetValue(name, out qInfo); var (delay, tested) = (0, false);
            if (e.IsSupported) {
                if (Ctrl.Api.TryGetSessionDelay(name, out var sd)) (tested, delay) = (true, sd is > 0 ? sd.Value : 0);
                else if ((Ctrl.Api.GetCachedDelay(name) ?? qInfo?.DisplayDelay) is > 0 and int cd) delay = cd;
            }
            var fbRank = e.IsSupported && _lastFallbackRanks.TryGetValue(name, out var r) ? (byte)Min(r, 255) : (byte)0;
            var flags = baseFlags;
            if (e.IsSupported && st.Selected == name) flags |= FlagSelected; if (!string.IsNullOrEmpty(e.Node.CustomNodeId)) flags |= FlagCustom;
            if (overrideName == name) flags |= FlagPinned; if (st.AutoNow == name) flags |= FlagAutoWinner;
            if (effSmartNow == name) flags |= FlagSmartWinner; if (fbRank == 0 && isFbSel && st.FallbackNow == name) flags |= FlagFbWinner;
            if (isSmartSel && !ProxyProtocolCatalog.HasDialerProxy(e.Node) && !_lastSmartMembers.Contains(name)) flags |= FlagSmartExcluded;
            _filteredStates[count++] = new(e, delay, delay > 0 ? delay : int.MaxValue, tested, fbRank, flags, qInfo);
        }
        if (_sortMode == "score" && count > 1) {
            if (_sortKeys.Length < count) _sortKeys = new long[count];
            for (var i = 0; i < count; i++) {
                var sc = _filteredStates[i].Quality?.Score;
                long scoreKey = sc.HasValue ? 1000 - Clamp(sc.Value, 0, 1000) : 1001;
                _sortKeys[i] = (scoreKey << 51) | ((long)_filteredStates[i].SortDelayKey << 20) | (uint)i;
            }
            Array.Sort(_sortKeys, _filteredStates, 0, count);
        } else if (_sortMode == "latency" && count > 1) {
            if (_sortKeys.Length < count) _sortKeys = new long[count];
            for (var i = 0; i < count; i++) _sortKeys[i] = ((long)_filteredStates[i].SortDelayKey << 20) | (uint)i;
            Array.Sort(_sortKeys, _filteredStates, 0, count);
        } else if (_sortMode == "name" && count > 1) Array.Sort(_filteredStates, 0, count, NameOrderComparer);
        _filteredCount = count; SetVis(_emptyStateHost, count == 0);
        if (count == 0) _emptyStateHost.Child = MakeEmptyPanel(en ? "No nodes match the current filter." : "没有匹配当前筛选条件的节点。", true);
        SetVis(_nodesRepeater, count > 0); RebuildNodePairs();
    }
    private void RenderPolicyGroupsBody(IReadOnlyList<PolicyGroupViewItem> groups, bool en) {
        EnsureGroupsPaneBuilt();
        var (localTakeover, selNode) = (Ctrl.IsLocalNodeTakeoverActive(), Ctrl.Store.SelectedNode);
        _groupsInfoBar!.Message = localTakeover
            ? (en ? $"Local node '{selNode}' is active: all non-Direct/Reject proxy traffic is routed through it."
                  : $"当前已选本地节点「{selNode}」：所有非直连/非拦截代理流量已统一走该节点。")
            : (en ? "Policy groups apply in Rule mode only. Expand a group to switch its outbound."
                  : "以下策略组仅在「规则」模式下生效，展开即可切换出站节点。");
        _countBadge.Set(en ? $"{groups.Count} groups" : $"{groups.Count} 个策略组", groups.Count > 0 ? "teal" : "neutral");
        var structHash = PolicyGroupRenderHelper.ComputeStructuralHash(groups, en, ThemeKey);
        if (structHash == _lastGroupsStructHash && _groupCardSlots.Count == groups.Count
            && (groups.Count > 0 || _groupsCardsStack.Children.Count > 0)) {
            for (var i = 0; i < groups.Count; i++) _groupCardSlots[i].Sync(groups[i]);
            return;
        }
        _lastGroupsStructHash = structHash;
        _policyGroupsRebuildCount++;
        _groupsCardsStack.Children.Clear(); _groupCardSlots.Clear();
        if (groups.Count == 0) {
            _groupsCardsStack.Children.Add(MakeEmptyPanel(en ? "No policy groups in this profile, or built-in rules are enabled."
                                                             : "当前配置未包含自定义策略组，或已启用内置分流规则。"));
            return;
        }
        var lang = en ? "en" : "zh";
        string[] modeLabels = en ? ["Outbound", "Proxy", "Direct", "Reject"] : ["指定出站", "强制代理", "强制直连", "阻断拒绝"];
        foreach (var g in groups) AddPolicyGroupCard(g, lang, en, modeLabels);
    }
    private void AddPolicyGroupCard(PolicyGroupViewItem g, string lang, bool en, string[] modeLabels) {
        string typeUp = g.Type.ToUpperInvariant(), curOvr = g.OverrideMode, curVal = g.CurrentOutbound;
        string FmtChoice(string raw) => raw switch { "direct" => "DIRECT", "reject" => "REJECT", _ => CleanStrategyName(raw, lang) };
        string FmtSummary(string ovr, string ob) => ovr switch {
            "proxy" => en ? "Proxy" : "强制代理",
            "direct" => en ? "Direct" : "强制直连",
            "reject" => en ? "Reject" : "阻断拒绝",
            _ => CleanStrategyName(ob, lang)
        };
        Action<string[]?, string?>? syncRef = null;
        var (modeSel, _, syncMode) = CreateSelectorBar(PolicyModeSpecs, g.OverrideMode, (targetMode, idx) => {
            if (targetMode == curOvr) return;
            var prev = curOvr; curOvr = targetMode;
            _ = RunSafe(async () => {
                try { await Ctrl.SetPolicyGroupOverrideAsync(g.Name, targetMode); await RefreshAsync(forceImmediate: true); } catch {
                    curOvr = prev; syncRef?.Invoke(modeLabels, prev);
                    throw;
                }
            });
        }, fontSize: 13, itemPadding: new(9, 4, 9, 4));
        syncRef = syncMode; syncMode(modeLabels, g.OverrideMode);
        var hasExpandableBody = g.Selectable && g.Choices.Count > 0;
        var canExp = PolicyGroupRenderHelper.CanExpand(g);
        RadioButtons? radios = null; TextBlock? subRef = null;
        var (suppress, radioSeq) = (false, 0);
        void SelectRadioFor(string target) {
            if (radios == null) return;
            suppress = true;
            try {
                var idx = -1;
                for (var i = 0; i < g.Choices.Count; i++) if (EqI(g.Choices[i], target)) { idx = i; break; }
                radios.SelectedIndex = idx;
            } finally { suppress = false; }
        }
        Action<StackPanel>? populateBody = null;
        if (hasExpandableBody) {
            populateBody = body => {
                radios = new() { MaxColumns = _isCompactWidth ? 1 : 3, Header = en ? "Select Outbound Node / Group" : "选择出站节点或子策略组" };
                for (var i = 0; i < g.Choices.Count; i++)
                    radios.Items.Add(new RadioButton { Content = FmtChoice(g.Choices[i]), Tag = g.Choices[i] });
                SelectRadioFor(curVal);
                radios.SelectionChanged += (_, _) => {
                    if (suppress || radios.SelectedItem is not RadioButton { Tag: string p } || EqI(p, curVal)) return;
                    var (prevVal, seq) = (curVal, ++radioSeq); curVal = p;
                    if (subRef != null) subRef.Text = $"{typeUp} · {FmtChoice(p)}";
                    _ = RunSafe(async () => {
                        try { await Ctrl.SetPolicyGroupOutboundAsync(g.Name, p); } catch (OperationSupersededException) { throw; } catch {
                            if (seq == radioSeq) {
                                curVal = prevVal;
                                if (subRef != null) subRef.Text = $"{typeUp} · {FmtChoice(prevVal)}";
                                SelectRadioFor(prevVal);
                            }
                            throw;
                        }
                    });
                };
                body.Children.Add(radios);
            };
        }
        var card = new SettingsExpanderCard("\uE8AB", StripLeadingFlagRunes(g.Name), $"{typeUp} · {FmtSummary(curOvr, curVal)}",
            modeSel, null, out _, out var subText, canExp && _expandedPolicyGroups.Contains(g.Name), canExp,
            populateOnExpand: populateBody, headerPadding: new(16, 10, 14, 10),
            onExpandedChanged: exp => { if (exp) _expandedPolicyGroups.Add(g.Name); else _expandedPolicyGroups.Remove(g.Name); },
            policyStyle: true);
        subRef = subText; _groupsCardsStack.Children.Add(card);
        _groupCardSlots.Add((next => {
            var nextOvr = next.OverrideMode;
            var nextVal = next.CurrentOutbound;
            if (modeSel.SelectedItem is not SelectorBarItem { Tag: string selTag } || selTag != nextOvr)
                syncMode(null, nextOvr);
            curOvr = nextOvr;
            var nextCanExp = PolicyGroupRenderHelper.CanExpand(next);
            card.CanExpand = nextCanExp;
            SetText(subText, $"{typeUp} · {FmtSummary(nextOvr, nextVal)}");
            card.IsExpanded = nextCanExp && _expandedPolicyGroups.Contains(g.Name);
            if (!EqI(nextVal, curVal)) {
                curVal = nextVal;
                SelectRadioFor(nextVal);
            }
        }, compact => { if (radios != null) radios.MaxColumns = compact ? 1 : 3; }
        ));
    }

    private sealed class NodePairContextMenu {
        private readonly DartController _ctrl;
        private readonly Func<XamlRoot?> _getXamlRoot;
        private readonly Func<Task> _refresh;
        private readonly MenuFlyout _menu;
        private readonly MenuFlyoutItem[] _it;
        private readonly FontIcon _fbToggleIcon = FluentIcon("\uE710", 14);
        private NodeCardSlot? _slot;
        public NodePairContextMenu(DartController ctrl, Func<XamlRoot?> getXamlRoot, Func<Task> refresh) {
            (_ctrl, _getXamlRoot, _refresh) = (ctrl, getXamlRoot, refresh);
            void RunSlot(Func<NodeCardSlot, Task> fn) { if (_slot is { HasState: true } s) _ = RunSafeAsync(_ctrl, () => fn(s)); }
            _it = [
                MakeMenuItem("", "\uEC4A", () => RunSlot(s => s.TestSingleNodeAsync(s.State.Entry.Node.Name))),
                MakeMenuItem("", "\uE718",
                    () => RunSlot(async s => { await _ctrl.SetNodeOverrideAsync(s.State.Entry.Node.Name); await _refresh(); })),
                MakeMenuItem("", "\uE77A",
                    () => _ = RunSafeAsync(_ctrl, async () => { await _ctrl.ClearNodeOverrideAsync(); await _refresh(); })),
                MakeMenuItem("", "\uEA18", () => RunFb(n => _ctrl.SetFallbackPrimaryNodeAsync(n),
                    "Set {0} as Fallback Primary (#1)", "已将 {0} 设为 Fallback 主力 (#1)", " 并立即生效。")),
                MakeMenuItem("", null, () => {
                    if (_slot is not { HasState: true } s) return;
                    if (s.State.FbRank > 0)
                        RunFb(n => _ctrl.RemoveFallbackNodeAsync(n), "Removed {0} from Fallback", "已将 {0} 移出 Fallback 列表");
                    else
                        RunFb(n => _ctrl.AddFallbackBackupNodeAsync(n), "Added {0} to Fallback backups", "已将 {0} 加入 Fallback 备用");
                }),
                MakeMenuItem("", "\uE71B", () => { if (_slot is { HasState: true } s) TryCopyNodeShareLink(s.State.Entry.Node, _ctrl); }),
                MakeMenuItem("", "\uED14", () => RunSlot(s => AD.ShowNodeQrCodeDialogAsync(_getXamlRoot(), _ctrl, s.State.Entry.Node)))];
            _it[4].Icon = _fbToggleIcon;
            _menu = MakeFlyout(FlyoutPlacementMode.Bottom, _it[0], new MenuFlyoutSeparator(),
                _it[1], _it[2], new MenuFlyoutSeparator(), _it[3], _it[4], new MenuFlyoutSeparator(), _it[5], _it[6]);
        }
        private void RunFb(Func<ProxyNode, Task<bool>> action, string enFmt, string zhFmt, string zhLive = "并立即生效。") {
            if (_slot is not { HasState: true } s) return;
            var (target, en) = (s.State.Entry.Node, s.BoundLang == "en");
            _ = RunSafeAsync(_ctrl, async () => {
                var (live, clean) = (await action(target), StripLeadingFlagRunes(target.Name));
                _ctrl.RaiseToast(en ? string.Format(enFmt, clean) + (live ? " and applied." : ".")
                    : string.Format(zhFmt, clean) + (live ? zhLive : "。"), false);
                await _refresh();
            });
        }
        public void Show(NodeCardSlot slot, FrameworkElement target, ContextRequestedEventArgs args) {
            if (!slot.HasState) return;
            (_slot, var st, var lang) = (slot, slot.State, slot.BoundLang);
            var en = lang == "en";
            bool sup = st.Entry.IsSupported, isChained = ProxyProtocolCatalog.HasDialerProxy(st.Entry.Node), inFb = st.FbRank > 0;
            bool canFb = sup && !st.Entry.IsInfoNode
                && !Eq(ProxyProtocolCatalog.ExtractDialerProxy(st.Entry.Node) is { } dp
                    ? ProxyProtocolCatalog.NormalizeDialerTargetToken(dp) : null, AppConstants.FallbackGroup);
            (_it[0].Text, _it[0].IsEnabled) = (I18n.T("nodes.test", lang), sup && !slot.IsPinging);
            (_it[1].Text, _it[1].IsEnabled) = (I18n.T("nodes.forcePin", lang), sup && !isChained);
            _it[2].Text = I18n.T("nodes.clearPin", lang); SetVis(_it[2], (st.Flags & FlagHasOverride) != 0);
            (_it[3].Text, _it[3].IsEnabled) =
                (en ? "Set as Fallback Primary (#1)" : "设为 Fallback 主力 (#1)", canFb && (!inFb || st.FbRank != 1));
            _it[4].Text = inFb ? (en ? "Remove from Fallback" : "移出 Fallback 列表") : (en ? "Add to Fallback Backups" : "加入 Fallback 备用");
            (_fbToggleIcon.Glyph, _it[4].IsEnabled) = (inFb ? "\uE74D" : "\uE710", canFb);
            var canShare = ShareLinkParser.TryBuildShareLink(st.Entry.Node, out _);
            (_it[5].Text, _it[5].IsEnabled) = (en ? "Copy Share Link" : "复制分享链接", canShare);
            (_it[6].Text, _it[6].IsEnabled) = (en ? "Show QR Code" : "显示二维码", canShare);
            ShowContextFlyoutAt(_menu, target, args);
        }
    }

    private sealed partial class NodePairRowControl : Grid {
        private readonly NodeCardSlot _leftSlot, _rightSlot;
        private readonly ColumnDefinition _rightColDef;
        public NodePairRowControl(DartController ctrl, Func<Task> refresh,
            Action<NodeCardSlot, FrameworkElement, ContextRequestedEventArgs> onCtx) {
            (_leftSlot, _rightSlot) = (new(ctrl, refresh, onCtx), new(ctrl, refresh, onCtx));
            InitCols(this, "1*,1*", 8, _leftSlot.Container, _rightSlot.Container);
            _rightColDef = ColumnDefinitions[1];
        }
        public void Bind(in NodeRenderState left, bool hasRight, in NodeRenderState right, bool singleCol, string lang) {
            (_rightColDef.Width, ColumnSpacing) = (singleCol ? new(0) : Star(), singleCol ? 0 : 8);
            _leftSlot.Bind(in left, lang);
            if (!singleCol && hasRight) { _rightSlot.Container.Visibility = Visible; _rightSlot.Bind(in right, lang); } else { _rightSlot.Clear(); _rightSlot.Container.Visibility = Collapsed; }
        }
        public void ClearBinding() { _leftSlot.Clear(); _rightSlot.Clear(); }
    }

    private sealed class NodeCardSlot {
        private readonly DartController _ctrl;
        private readonly Button _selectBtn = new() {
            HorizontalAlignment = HAlign.Stretch, HorizontalContentAlignment = HAlign.Stretch,
            Padding = new(10, 6, 8, 6), CornerRadius = new(6, 0, 0, 6), BorderThickness = new(1, 1, 0, 1)
        };
        private readonly Button _pingBtn = new() {
            MinWidth = 60, VerticalAlignment = VAlign.Stretch,
            Padding = new(8, 0, 8, 0), CornerRadius = new(0, 6, 6, 0)
        };
        private ProgressRing? _pingRing;
        private readonly TextBlock _pingText = Align(Txt(size: 11.5, semi: true), HAlign.Center, VAlign.Center),
            _nameText = Txt(size: 13, semi: true, ellipsis: true), _metaText = Txt(size: 11.5, subtle: true, ellipsis: true);
        private readonly BadgeSlot _regionBadge = new(), _protoBadge = new(), _qualityBadge = new() { Visibility = Collapsed };
        private readonly StackPanel _winnerBadgesRow = HStack(4);
        private readonly List<BadgeSlot> _winnerSlots = [];
        private NodeRenderState _state;
        private bool _hasState;
        private string _boundLang = "zh", _selectTip = "", _pingTip = "", _appliedSelectA11y = "", _appliedPingA11y = "";
        private int _pingSeq, _lastWinnerMask = -1;
        internal bool HasState => _hasState;
        internal NodeRenderState State => _state;
        internal string BoundLang => _boundLang;
        internal bool IsPinging => _pingRing?.IsActive == true;
        public Grid Container { get; }
        public NodeCardSlot(DartController ctrl, Func<Task> refresh,
            Action<NodeCardSlot, FrameworkElement, ContextRequestedEventArgs> onCtx) {
            _ctrl = ctrl;
            _metaText.Margin = _qualityBadge.Margin = new(6, 0, 0, 0);
            _selectBtn.Content = VStack(3, Cols("Auto,1*,Auto", 6, _regionBadge, _nameText, _winnerBadgesRow),
                HTrimRow("Auto,*,Auto", 0, _protoBadge, _metaText, _qualityBadge));
            _selectBtn.PointerEntered += (_, _) => SetToolTipIfChanged(_selectBtn, _selectTip.Length == 0 ? null : _selectTip);
            _selectBtn.Click += (_, _) => {
                if (_hasState) _ = RunSafeAsync(_ctrl, async () => { await _ctrl.SelectNodeAsync(_state.Entry.Node.Name); await refresh(); });
            };
            _pingBtn.Content = _pingText;
            _pingBtn.PointerEntered += (_, _) => SetToolTipIfChanged(_pingBtn, _pingTip.Length == 0 ? null : _pingTip);
            _pingBtn.Click += (_, _) => { if (_hasState) _ = RunSafeAsync(_ctrl, () => TestSingleNodeAsync(_state.Entry.Node.Name)); };
            Container = Cols("1*,Auto", 0, _selectBtn, _pingBtn);
            Container.ContextRequested += (_, e) => onCtx(this, Container, e);
        }
        private void StopPingRing() { if (_pingRing != null) SetRingActive(_pingRing, false); }
        private void SetAllTips(string tip) {
            var v = (_selectTip = _pingTip = tip).Length == 0 ? null : tip;
            SetToolTipIfChanged(Container, v); SetToolTipIfChanged(_selectBtn, v);
            SetToolTipIfChanged(_pingBtn, v);
        }
        private void SetWinnerSlot(ref int count, string text, string status = "neutral") {
            var slot = count < _winnerSlots.Count ? _winnerSlots[count] : new BadgeSlot();
            if (count == _winnerSlots.Count) { _winnerSlots.Add(slot); _winnerBadgesRow.Children.Add(slot); }
            slot.Set(text, status);
            slot.SetVisible(true); count++;
        }
        internal async Task TestSingleNodeAsync(string nodeName) {
            if (nodeName.Length == 0) return;
            if (!_ctrl.Core.IsRunning) {
                _ctrl.RaiseToast(_boundLang == "en" ? "Start the core before testing latency." : "请先启动内核后再执行延迟测试。", true);
                return;
            }
            var seq = ++_pingSeq;
            if (_hasState && _state.Entry.Node.Name == nodeName) {
                _pingBtn.IsEnabled = false;
                if (_pingRing == null) {
                    (_pingRing, _pingBtn.Content) = (MakeProgressRing(12), null);
                    _pingBtn.Content = Align(HStack(4, _pingRing, _pingText), HAlign.Center);
                }
                SetRingActive(_pingRing, true);
            }
            try {
                var (p, s) = await _ctrl.Api.TestNodeDelayDualAsync(nodeName, _ctrl.Store.GetSettings().TestUrl, force: true);
                _ = RefreshSmartTelemetrySafeAsync(_ctrl);
                if (seq == _pingSeq && _hasState && _state.Entry.Node.Name == nodeName)
                    ApplyDelayVisuals((p ?? s) is > 0 ? (p ?? s)!.Value : 0, true);
            } finally {
                if (seq == _pingSeq) { StopPingRing(); _pingBtn.IsEnabled = !_hasState || _state.Entry.IsSupported; }
            }
        }
        private static async Task RefreshSmartTelemetrySafeAsync(DartController ctrl) {
            try { await ctrl.GetSmartInspectAsync(32, forceRefresh: true); } catch { }
        }
        private void ApplyDelayVisuals(int delay, bool tested) {
            var txt = delay > 0 ? $"{delay} ms" : tested ? (_boundLang == "en" ? "Timeout" : "超时") : I18n.T("nodes.test", _boundLang);
            SetText(_pingText, txt);
            _pingText.Foreground = delay > 0 || tested ? BrushOf(DelayColor(delay > 0 ? delay : null)) : SubtleTextBrush();
        }
        public void Bind(in NodeRenderState state, string lang) {
            var entry = state.Entry;
            if (!_hasState || !Eq(_state.Entry.Node.Name, entry.Node.Name)) {
                (_pingSeq, _pingBtn.IsEnabled) = (_pingSeq + 1, true); StopPingRing();
            }
            (_state, _hasState, _boundLang) = (state, true, lang);
            bool en = lang == "en", sup = entry.IsSupported, sel = (state.Flags & FlagSelected) != 0;
            var (flags, title) = (state.Flags, entry.CleanName);
            SetStyle(_selectBtn, sel ? TryGetStyle("SelectedCardButtonStyle") : null);
            SetText(_nameText, title); SetA11yNameCached(_selectBtn, title, ref _appliedSelectA11y);
            _regionBadge.Set(entry.RegionCode == "ZZ" ? "NET" : entry.RegionCode, sel ? "accent" : "neutral");
            var mask = (flags & 0x7E) | (state.FbRank << 8) | (sup ? 1 << 16 : 0) | (en ? 1 << 17 : 0) | (ThemeKey << 18);
            if (mask != _lastWinnerMask) {
                (_lastWinnerMask, var n) = (mask, 0);
                if ((flags & FlagCustom) != 0) SetWinnerSlot(ref n, en ? "Local" : "本地", "indigo");
                if (!sup) SetWinnerSlot(ref n, en ? "Unsupported" : "暂不支持", "warn");
                else {
                    if ((flags & FlagPinned) != 0) SetWinnerSlot(ref n, "Pin", "accent");
                    if ((flags & FlagAutoWinner) != 0) SetWinnerSlot(ref n, "Auto", "pass");
                    if ((flags & FlagSmartWinner) != 0) SetWinnerSlot(ref n, "Smart", "teal");
                    if (state.FbRank > 0)
                        SetWinnerSlot(ref n, state.FbRank == 1 ? (en ? "FB #1" : "主力 #1")
                            : (en ? $"FB #{state.FbRank}" : $"备用 #{state.FbRank}"), state.FbRank == 1 ? "warn" : "neutral");
                    else if ((flags & FlagFbWinner) != 0) SetWinnerSlot(ref n, "Fallback", "warn");
                    if ((flags & FlagSmartExcluded) != 0) SetWinnerSlot(ref n, en ? "Excluded" : "范围外");
                }
                for (var i = n; i < _winnerSlots.Count; i++) _winnerSlots[i].SetVisible(false);
            }
            if (!sup) {
                var reason = CoreConfigBuilder.FormatCompatibilityReason(entry.CompatReason, en);
                SetAllTips(en ? $"Unsupported ({reason}) — skipped automatically" : $"暂不支持（{reason}），已自动跳过");
            } else { _selectTip = title; SetToolTipIfChanged(Container, null); }
            (Container.Opacity, _selectBtn.IsEnabled) = (sup ? 1.0 : 0.62, sup);
            if (_pingRing?.IsActive != true) _pingBtn.IsEnabled = sup;
            _protoBadge.Set(entry.ProtoUpper, "indigo"); SetText(_metaText, entry.MetaStr);
            var showQ = sup && state.Quality is { Level: not ("unknown" or "") };
            if (showQ) {
                var q = state.Quality!;
                _qualityBadge.Set(SmartSelectionEngine.FormatQualityBadgeText(q, en), q.Level);
                var qTip = SmartSelectionEngine.FormatQualityTooltip(q, en);
                SetToolTipIfChanged(_qualityBadge, string.IsNullOrEmpty(qTip) ? null : qTip);
            } else {
                SetToolTipIfChanged(_qualityBadge, null);
            }
            _qualityBadge.SetVisible(showQ);
            if (sup) {
                ApplyDelayVisuals(state.EffectiveDelay, state.Tested);
                SetA11yNameCached(_pingBtn, _pingTip = $"{I18n.T("nodes.test", lang)} {title}", ref _appliedPingA11y);
            } else {
                SetText(_pingText, en ? "Skipped" : "已跳过");
                _pingText.Foreground = SubtleTextBrush(); SetA11yNameCached(_pingBtn, title, ref _appliedPingA11y);
            }
        }
        public void Clear() {
            (_pingSeq, _hasState, _state, Container.Opacity, _selectBtn.IsEnabled, _pingBtn.IsEnabled) =
                (_pingSeq + 1, false, default, 1.0, true, true);
            StopPingRing(); SetAllTips("");
        }
    }
}
