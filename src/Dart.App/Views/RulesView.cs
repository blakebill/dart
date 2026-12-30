using Dart.App.Helpers;
using Dart.Core.Localization;
using Dart.Core.Models;
using Dart.Core.Parsers;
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
using AD = Dart.App.Dialogs.AppDialogs;
using AP = Microsoft.UI.Xaml.Automation.AutomationProperties;
using HAlign = Microsoft.UI.Xaml.HorizontalAlignment;

namespace Dart.App.Views;

[Bindable]
public sealed partial class RulesView : ShellPageBase {
    private const int InitialLiveRuleWindow = 28, LiveRuleExpandStep = 60, MaxLiveRowPool = 28;

    private SelectorBar _tabBar = null!;
    private SelectorBarItem[] _tabItems = null!;
    private Action<string[]?, string?> _syncTabBar = null!;
    private Action<UIElement, int, bool> _navigateSubTab = null!;
    private string _activeSubTab = "local", _crsTargetValue = "proxy", _liveTargetFilter = "", _lastFilterQuery = "", _cachedRulesDataKey = "";
    private string _cachedPreviewDataKey = "", _previewSubCountKey = "";
    private string? _cachedSubRuleCountSubId;
    private long _cachedSubRuleCountVer;
    private int? _cachedSubRuleCount;
    private int _lastValidSubRuleCount;
    private List<RuleDisplayItem>? _cachedPreviewRules;
    private readonly BackgroundWorkSlot _previewWork = new(), _countWork = new(), _liveWork = new(), _filterWork = new();
    private readonly BadgeSlot _summaryBadge = Align(new BadgeSlot(), HAlign.Left);
    private readonly AppBarButton _addLocalCmd = MakeAppBarBtn(new SymbolIcon(Symbol.Add), "N", id: "RulesAddLocalButton"),
        _routeTestCmd = MakeAppBarBtn(FluentIcon("\uE816", 15), "I", id: "RulesRouteInspectorButton"),
        _refreshCmd = MakeAppBarBtn(new SymbolIcon(Symbol.Refresh), "R", id: "RulesRefreshButton");
    private readonly AppBarSeparator _addLocalSep = new();
    private readonly StackPanel _localPane = new() { Spacing = 6 }, _localList = new() { Spacing = 6 };
    private readonly KeyedCardReconciler<LocalRuleCardSlot> _localReconciler = new();
    private readonly KeyedCardReconciler<RemoteRuleSetCardSlot> _remoteReconciler = new();
    private readonly InfoBar _localInfoBar = MakeInfoBar(open: true);
    private readonly List<LiveRuleRowControl> _activeLiveRows = [];
    private readonly Stack<LiveRuleRowControl> _liveRowPool = new();
    private List<RuleDisplayItem> _filteredScratch = [];
    private readonly HashSet<string> _togglingLocalRuleIds = new(StringComparer.Ordinal);
    private bool _isCompactWidth, _hasAuthoritativeLiveRules;
    private StackPanel? _remotePane, _remoteList, _livePane, _liveListStack;
    private Button? _loadMoreRulesBtn;
    private AutoSuggestBox? _ruleSearch;
    private SearchInputDebouncer? _searchDebouncer;
    private TextBlock? _loadMoreRulesLbl;
    private Border? _liveEmptyHost;
    private List<RuleDisplayItem> _cachedRules = [];
    private IReadOnlyList<RuleDisplayItem> _filteredRules = [];
    private int _cachedRulesVer, _lastFilterVer = -1, _visibleLiveLimit = InitialLiveRuleWindow;
    private byte _liveTargetCatId = 255, _lastFilterCatId = 255;
    private int? _authoritativeTotalRuleCount;

    public override string TabKey => "rules";
    protected override bool UseHostScrollHook => true;
    internal int RealizedLiveRuleRowCountForTest => _activeLiveRows.Count;
    internal int AuthoritativeLiveLoadCountForTest { get; private set; }
    internal UIElement? GetLocalRuleCardForTest(string id) => _localReconciler.TryGetCard(id, out var slot) ? slot.Card : null;
    internal UIElement? GetRemoteRuleSetCardForTest(string id) => _remoteReconciler.TryGetCard(id, out var slot) ? slot.Card : null;
    internal void RefreshStoreRulesForTest() { EnsureBuilt(); RenderStoreRulesSync(Lang, _authoritativeTotalRuleCount, Ctrl.Core.IsRunning); }
    internal void TriggerLiveSubTabSwitchSyncForTest() { EnsureBuilt(); _tabBar.SelectedItem = _tabItems[2]; }
    internal async Task SelectSubTabForTestAsync(string subTab) {
        EnsureBuilt();
        _tabBar.SelectedItem = subTab switch { "remote" => _tabItems[1], "live" => _tabItems[2], _ => _tabItems[0] };
        if (subTab == "live") await RefreshAsync(true);
    }
    public override bool FocusSearchBox() {
        if (!Initialized) return false;
        if (_activeSubTab != "live") ActivateSubTab("live", 2, true, true);
        else if (!_hasAuthoritativeLiveRules || !Eq(_cachedRulesDataKey, ComputeLiveRulesDataKey(Ctrl.Store.GetSettings())))
            _ = RunSafe(() => RefreshAsync(true));
        EnsureLivePaneBuilt(); return _ruleSearch!.Focus(FocusState.Keyboard);
    }
    protected override void OnPageEntered(NavigationEventArgs e, bool wasInit) { if (wasInit) PrepareActiveSubTabSync(true); }
    protected override void OnPageLeft() { CancelAllBackgroundHydration(); _visibleLiveLimit = InitialLiveRuleWindow; ReleaseLiveRowsToPool(); }
    protected override void OnPageUnloaded() => CancelAllBackgroundHydration();
    protected override void OnViewportHeightChanged(double h) { if (_liveEmptyHost != null) _liveEmptyHost.MinHeight = Clamp(h - 180, 96, 360); }
    protected override void OnHostScrolled(ScrollViewer sv) {
        if (_activeSubTab == "live" && _visibleLiveLimit < _filteredRules.Count &&
            sv.ExtentHeight > 0 && sv.VerticalOffset + sv.ViewportHeight >= sv.ExtentHeight - 360) ExpandLiveRulesWindow();
    }
    protected override Task RefreshCoreAsync(CoreRuntimeStatus? s, bool f) => RefreshAsync(f);
    protected override void OnViewReady() { ApplyStaticLabels(Lang); RenderStoreRulesSync(Lang, null, Ctrl.Core.IsRunning); }

    protected override void BuildView() {
        (_tabBar, _tabItems, _syncTabBar) = CreateSelectorBar([("local", "\uE8A5"), ("remote", "\uE753"), ("live", "\uE721")],
            "local", (k, idx) => ActivateSubTab(k, idx, false, false));
        Id(_tabBar, "RulesSubTabBar");
        AddHiddenAccelerator(_addLocalCmd, VirtualKey.N, VirtualKeyModifiers.Control);
        OnClickSafe(_addLocalCmd, async () => { await AD.ShowLocalRuleDialogAsync(XamlRoot, Ctrl, null); await ReloadAfterMutationAsync(); });
        OnClickSafe(_routeTestCmd, () => AD.ShowRouteInspectorDialogAsync(XamlRoot, Ctrl));
        OnClickSafe(_refreshCmd, () => RefreshAsync(true));
        var (topHeaderGrid, applyHeaderW) = CreateReflowCommandHeader(_tabBar, _summaryBadge,
            CreateCommandBar(_addLocalCmd, _addLocalSep, _routeTestCmd, _refreshCmd), 680);
        OnWidth(applyHeaderW);
        AddTo(_localPane, _localInfoBar, _localList);
        var (subTabFrame, navSubTab) = CreateSubTabFrame(_localPane, 0); _navigateSubTab = navSubTab;
        Content = VStack(8, MakePanel(topHeaderGrid, new(10, 4, 6, 4)), subTabFrame);
    }
    private void PrepareActiveSubTabSync(bool resetLiveWindow) {
        if (_activeSubTab == "remote") EnsureRemotePaneBuilt();
        else if (_activeSubTab == "live") { EnsureLivePaneBuilt(); EnsureLiveRulesSeededSync(); }
        RenderStoreRulesSync(Lang, _authoritativeTotalRuleCount, Ctrl.Core.IsRunning);
        if (_activeSubTab == "live") FilterLiveRules(resetLiveWindow);
    }
    private void ActivateSubTab(string key, int idx, bool suppressAnim, bool forceLiveFetch) {
        _activeSubTab = key;
        if (!LiveRuleLoader.ShouldLoadAuthoritativeLiveRules(key)) {
            _liveWork.Cancel();
            _filterWork.Cancel();
            _searchDebouncer?.Cancel();
            CancelPreviewHydration();
        }
        if (suppressAnim) _syncTabBar(null, key);
        SetVis(key == "local", _addLocalCmd, _addLocalSep);
        PrepareActiveSubTabSync(suppressAnim || _activeLiveRows.Count == 0);
        SubTransitionTick = Environment.TickCount64;
        _navigateSubTab(key switch { "remote" => _remotePane!, "live" => _livePane!, _ => _localPane }, idx, suppressAnim);
        if (LiveRuleLoader.ShouldLoadAuthoritativeLiveRules(key) && !_hasAuthoritativeLiveRules)
            _ = RunSafe(() => RefreshAsync(forceLiveFetch));
    }
    private Task ReloadAfterMutationAsync() {
        CancelAllBackgroundHydration();
        (_cachedPreviewDataKey, _cachedPreviewRules, _cachedSubRuleCount) = ("", null, null);
        SetCachedRules([]);
        (_cachedRulesDataKey, _hasAuthoritativeLiveRules, _authoritativeTotalRuleCount) = ("", false, null);
        return RefreshAsync(true);
    }
    private async Task ConfirmDeleteAndReloadAsync(bool en, string tEn, string tZh, string mEn, string mZh, Func<Task> removeAsync) {
        if (!await ConfirmDeleteAsync(XamlRoot, en, tEn, tZh, mEn, mZh)) return;
        await removeAsync(); await ReloadAfterMutationAsync();
    }
    private LocalRuleRecord? FindLocalRule(string id) => Ctrl.Store.ListLocalRules().FirstOrDefault(x => x.Id == id);
    private CustomRuleSetMetadata? FindRemoteRuleSet(string id) => Ctrl.Store.ListCustomRuleSets().FirstOrDefault(x => x.Id == id);

    private void EnsureRemotePaneBuilt() {
        if (_remotePane != null) return;
        TextBox crsName = CreateCompactTextBox(160), crsUrl = CreateCompactTextBox();
        var (crsTarget, syncCrsTarget) = CreateLocalizedComboBox(RuleTargetOptions, _crsTargetValue, v => _crsTargetValue = v, 120);
        var crsAddBtn = MakeBtn(fontSize: 13, accent: true, minWidth: 92, padding: new(14, 0, 14, 0));
        OnClickSafe(crsAddBtn, async () => {
            await Ctrl.AddRemoteRuleSetAsync(crsName.Text, crsUrl.Text, _crsTargetValue);
            crsName.Text = crsUrl.Text = ""; await ReloadAfterMutationAsync();
        }, disableSelf: true);
        var crsForm = new Grid { ColumnSpacing = 8, RowSpacing = 8, Children = { crsName, crsUrl, crsTarget, crsAddBtn } };
        void ApplyLayout(double w) {
            var c = w < 680;
            SetCols(crsForm, c ? "1*,Auto" : "176,1*,Auto,Auto", c ? 2 : 0);
            SetPos(crsName, 0, 0); SetPos(crsUrl, c ? 1 : 0, c ? 0 : 1);
            SetPos(crsTarget, 0, c ? 1 : 2); SetPos(crsAddBtn, c ? 1 : 0, c ? 1 : 3);
        }
        OnWidth(w => { if ((w < 680) is var c && c != _isCompactWidth) { _isCompactWidth = c; ApplyLayout(w); } });
        OnLoc((lang, en) => {
            SetPlaceholder(crsName, I18n.T("subs.namePlaceholder", lang));
            SetPlaceholder(crsUrl, en ? "Remote rule-set URL..." : "远程规则集 URL...");
            SetName(crsTarget, en ? "Target action" : "目标策略");
            syncCrsTarget(en, null); crsAddBtn.Content = I18n.T("subs.addBtn", lang);
        });
        (_remoteList, _isCompactWidth) = (new() { Spacing = 6 }, LastViewportWidth < 680);
        _remotePane = VStack(8, MakePanel(crsForm, new(12, 8, 12, 8), layer: true), _remoteList);
        ApplyLayout(LastViewportWidth); ApplyStaticLabels(Lang);
    }
    private void EnsureLivePaneBuilt() {
        if (_livePane != null) return;
        _ruleSearch = Id(CreateSearchBox("搜索域名、CIDR、规则类型或出站..."), "RulesLiveSearchBox");
        _searchDebouncer = new(DispatcherQueue, () => {
            if (Initialized && IsPageActive && _activeSubTab == "live") FilterLiveRules(true);
        });
        _ruleSearch.TextChanged += (s, a) => _searchDebouncer.HandleTextChanged(s, a);
        _ruleSearch.QuerySubmitted += (_, _) => _searchDebouncer.FlushNow();
        var (liveTargetBar, _, syncLiveBar) = CreateSelectorBar([("", null), ("proxy", null), ("direct", null), ("reject", null)],
            _liveTargetFilter, (key, _) => {
                _searchDebouncer?.Cancel();
                (_liveTargetFilter, _liveTargetCatId) = (key, key switch { "proxy" => 0, "direct" => 1, "reject" => 2, _ => (byte)255 });
                FilterLiveRules(true);
            });
        var (liveToolbar, applyLiveW) = CreateReflowHeaderBar(_ruleSearch, liveTargetBar, 680, 10, 4, wrappedBottomPad: 5);
        OnWidth(applyLiveW);
        OnLoc((_, en) => {
            SetSearchPlaceholder(_ruleSearch, en ? "Search domain, process, or rule..." : "搜索域名、进程名或规则...");
            syncLiveBar([en ? "All" : "全部", en ? "Proxy" : "代理", en ? "Direct" : "直连", en ? "Reject" : "拒绝"], null);
        });
        _liveListStack = new() { Spacing = 4 };
        (_loadMoreRulesBtn = Align(MakeCompactIconLabelButton<Button>("\uE74B", null, out _loadMoreRulesLbl), HAlign.Center))
            .Visibility = Collapsed;
        _loadMoreRulesBtn.Click += (_, _) => ExpandLiveRulesWindow();
        _liveEmptyHost = new() { Visibility = Collapsed, MinHeight = Clamp(LastViewportHeight - 180, 96, 360) };
        _livePane = VStack(8, MakePanel(liveToolbar, new(10, 4, 10, 4)), _liveEmptyHost, _liveListStack, _loadMoreRulesBtn);
        applyLiveW(LastViewportWidth); ApplyStaticLabels(Lang);
    }
    private void ApplyStaticLabels(string lang) {
        var en = lang == "en";
        _syncTabBar([I18n.T("rules.local", lang), I18n.T("rules.remote", lang), I18n.T("rules.activeTitle", lang)], _activeSubTab);
        (_addLocalCmd.Label, _routeTestCmd.Label, _refreshCmd.Label) =
            (en ? "New Rule" : "新建规则", en ? "Route Tester" : "路由测试", en ? "Refresh" : "刷新");
        SetTip(_addLocalCmd, en ? "New Local Rule (Ctrl+N)" : "新建本地分流规则 (Ctrl+N)");
        _localInfoBar.Message = en ? "Custom rules take highest priority for routing specific apps, domains, or IPs."
                                   : "自定义规则具有最高优先级，可为指定应用、域名或 IP 配置分流策略。";
        ApplyLoc(lang);
        SetVis(_activeSubTab == "local", _addLocalCmd, _addLocalSep);
    }

    private void CancelPreviewHydration() {
        _previewSubCountKey = "";
        _previewWork.Cancel();
    }
    private void CancelAllBackgroundHydration() { _searchDebouncer?.Cancel(); _filterWork.Cancel(); _liveWork.Cancel(); CancelPreviewHydration(); _countWork.Cancel(); }
    private string ComputeLiveRulesDataKey(AppSettings s) =>
        $"{Ctrl.Store.ActiveSubId}|{Ctrl.Store.StoreMutationVersion}|{Ctrl.Core.IsRunning}|{s.UseBuiltinRules}|{s.BlockQuic}|{s.ClashMode}";
    private void SetCachedRules(List<RuleDisplayItem> items) { _cachedRules = items; _cachedRulesVer++; }
    private void EnsureLiveRulesSeededSync() {
        var s = Ctrl.Store.GetSettings();
        var dataKey = ComputeLiveRulesDataKey(s);
        if (_cachedRules.Count > 0 && Eq(_cachedRulesDataKey, dataKey)) return;
        (_cachedRulesDataKey, _hasAuthoritativeLiveRules, _authoritativeTotalRuleCount) = (dataKey, false, null);
        const int cap = 80;
        if (s.ClashMode == "block") {
            CancelPreviewHydration();
            SetCachedRules([ParseRawRuleLine(1, "MATCH,REJECT")]);
            return;
        }
        if (_cachedPreviewRules is { Count: > 0 } cachedPreview && Eq(_cachedPreviewDataKey, dataKey)) {
            SetCachedRules(cachedPreview);
            return;
        }
        var inMemoryPrefix = new List<RuleDisplayItem>(cap);
        void AddRaw(string raw) {
            if (inMemoryPrefix.Count < cap && !string.IsNullOrWhiteSpace(raw))
                inMemoryPrefix.Add(ParseRawRuleLine(inMemoryPrefix.Count + 1, raw));
        }
        foreach (var lan in AppConstants.PrivateLanRules) AddRaw(lan);
        foreach (var line in LocalRulesEngine.BuildRuleLines(Ctrl.Store.ListLocalRules())) {
            if (inMemoryPrefix.Count >= cap) break;
            AddRaw(line);
        }
        if (inMemoryPrefix.Count >= cap) {
            CancelPreviewHydration();
            (_cachedPreviewDataKey, _cachedPreviewRules) = (dataKey, inMemoryPrefix);
            SetCachedRules(inMemoryPrefix);
            return;
        }
        var seed = new List<RuleDisplayItem>(inMemoryPrefix.Count + 1);
        seed.AddRange(inMemoryPrefix);
        seed.Add(ParseRawRuleLine(seed.Count + 1, $"MATCH,{AppConstants.ProxyGroup}"));
        SetCachedRules(seed);
        ScheduleLivePreviewHydration(s, dataKey, Ctrl.Store.ActiveSubId, Ctrl.Store.StoreMutationVersion, inMemoryPrefix);
    }
    private void ScheduleLivePreviewHydration(
        AppSettings s, string dataKey, string? activeSubId, long storeMutationVer, List<RuleDisplayItem> inMemoryPrefix) {
        if (!IsPageActive || _previewWork.IsRunning(dataKey)) return;
        var (seq, cts) = _previewWork.Begin(dataKey);
        _previewSubCountKey = !s.UseBuiltinRules && !string.IsNullOrWhiteSpace(activeSubId)
            ? $"{activeSubId}|{storeMutationVer}" : "";
        var (useBuiltin, blockQuic, geoPath) = (s.UseBuiltinRules, s.BlockQuic, Ctrl.Core.FletchGeoDataPath);
        _ = HydrateLivePreviewAsync(seq, cts, dataKey, activeSubId, storeMutationVer, useBuiltin, blockQuic, geoPath, inMemoryPrefix);
    }
    private async Task HydrateLivePreviewAsync(
        int seq, CancellationTokenSource cts, string dataKey, string? activeSubId, long storeMutationVer,
        bool useBuiltin, bool blockQuic, string geoPath, List<RuleDisplayItem> inMemoryPrefix) {
        var ct = cts.Token;
        try {
            var (hydrated, subRuleCount) = await Task.Run(() => {
                const int cap = 80;
                var list = new List<RuleDisplayItem>(cap);
                list.AddRange(inMemoryPrefix);
                void AddRaw(string raw) {
                    if (list.Count < cap && !string.IsNullOrWhiteSpace(raw))
                        list.Add(ParseRawRuleLine(list.Count + 1, raw));
                }
                var remaining = cap - list.Count;
                if (remaining > 0) {
                    foreach (var line in Ctrl.Store.GetCustomRuleSetPreviewRules(remaining, enabledOnly: true, ct))
                        AddRaw(line);
                }
                int? hydratedSubCount = null;
                if (list.Count < cap) {
                    ct.ThrowIfCancellationRequested();
                    var hasGeo = FileUtils.IsValidFletchGeoFile(geoPath);
                    if (blockQuic && hasGeo) AddRaw("AND,((NETWORK,UDP),(DST-PORT,443),(NOT,((GEOSITE,cn)))),REJECT");
                    if (list.Count < cap) {
                        ct.ThrowIfCancellationRequested();
                        List<string>? subRules = null;
                        if (!useBuiltin && !string.IsNullOrWhiteSpace(activeSubId)) {
                            subRules = Ctrl.Store.GetSubscription(activeSubId)?.ClashRules;
                            hydratedSubCount = subRules?.Count ?? 0;
                        }
                        if (useBuiltin || subRules is not { Count: > 0 }) {
                            if (hasGeo) foreach (var r in (string[])["GEOSITE,category-ads-all,REJECT", "GEOSITE,cn,DIRECT", "GEOIP,CN,DIRECT"]) AddRaw(r);
                            AddRaw($"MATCH,{AppConstants.ProxyGroup}");
                        } else {
                            var finalRule = $"MATCH,{AppConstants.ProxyGroup}";
                            for (var i = 0; i < subRules.Count && list.Count < cap; i++) {
                                var raw = subRules[i];
                                if (string.IsNullOrWhiteSpace(raw)) continue;
                                if (raw.TrimStart().StartsWith("MATCH,", StringComparison.OrdinalIgnoreCase)) finalRule = raw.Trim();
                                else AddRaw(raw);
                            }
                            AddRaw(finalRule);
                        }
                    }
                }
                return (list, hydratedSubCount);
            }, ct);
            if (ct.IsCancellationRequested || seq != _previewWork.Seq || !IsPageActive) return;
            _previewSubCountKey = "";
            if (!string.IsNullOrWhiteSpace(activeSubId)
                && Eq(Ctrl.Store.ActiveSubId, activeSubId) && Ctrl.Store.StoreMutationVersion == storeMutationVer) {
                if (subRuleCount.HasValue)
                    CacheSubRuleCount(activeSubId, storeMutationVer, subRuleCount.Value, refreshBadge: true);
                else if (_authoritativeTotalRuleCount == null)
                    ScheduleSubRuleCountHydration(activeSubId, storeMutationVer);
            }
            if (!Eq(_cachedRulesDataKey, dataKey) || _hasAuthoritativeLiveRules) return;
            (_cachedPreviewDataKey, _cachedPreviewRules) = (dataKey, hydrated);
            SetCachedRules(hydrated);
            if (_activeSubTab == "live") FilterLiveRules(false);
        } catch (OperationCanceledException) {
        } catch {
        } finally {
            if (_previewWork.Complete(cts)) _previewSubCountKey = "";
        }
    }
    private Task<(List<RuleDisplayItem> Items, bool IsLive)> LoadAuthoritativeLiveRulesAsync(CancellationToken ct) {
        AuthoritativeLiveLoadCountForTest++;
        return LiveRuleLoader.LoadAuthoritativeAsync(
            Ctrl.Core.IsRunning, Ctrl.Api.GetLiveRulesAsync, Ctrl.BuildCurrentConfigInternalAsync, ct);
    }
    private void CommitAuthoritativeRules(List<RuleDisplayItem> items, string dataKey, string lang, bool live) {
        CancelPreviewHydration();
        _countWork.Cancel();
        SetCachedRules(items);
        (_cachedRulesDataKey, _hasAuthoritativeLiveRules, _authoritativeTotalRuleCount) = (dataKey, true, items.Count);
        RenderStoreRulesSync(lang, items.Count, live);
    }
    private async Task RefreshAsync(bool forceImmediate = false) {
        if (!Initialized || !IsPageActive) return;
        var seq = ++RefreshSeq;
        _liveWork.Cancel();
        if (!await WaitEntranceSettleAsync(seq, skip: forceImmediate || !IsInEntranceSettle)) return;
        var s = Ctrl.Store.GetSettings();
        string lang = s.Language, dataKey = ComputeLiveRulesDataKey(s);
        ApplyStaticLabels(lang);
        if (LiveRuleLoader.ShouldLoadAuthoritativeLiveRules(_activeSubTab)) {
            var (liveSeq, cts) = _liveWork.Begin(dataKey);
            var ct = cts.Token;
            try {
                var (items, live) = await LoadAuthoritativeLiveRulesAsync(ct);
                if (ct.IsCancellationRequested || liveSeq != _liveWork.Seq || seq != RefreshSeq || !IsPageActive
                    || !LiveRuleLoader.ShouldLoadAuthoritativeLiveRules(_activeSubTab)) return;
                CommitAuthoritativeRules(items, dataKey, lang, live);
                FilterLiveRules(false);
            } catch (OperationCanceledException) {
            } finally {
                _liveWork.Complete(cts);
            }
            return;
        }
        if (!Eq(_cachedRulesDataKey, dataKey))
            (_hasAuthoritativeLiveRules, _authoritativeTotalRuleCount) = (false, null);
        RenderStoreRulesSync(lang, _authoritativeTotalRuleCount, Ctrl.Core.IsRunning);
    }
    private void CacheSubRuleCount(string? subId, long mutVer, int count, bool refreshBadge) {
        (_cachedSubRuleCountSubId, _cachedSubRuleCountVer, _cachedSubRuleCount, _lastValidSubRuleCount) =
            (subId, mutVer, count, count);
        if (refreshBadge && _authoritativeTotalRuleCount == null)
            UpdateSummaryBadge(Lang, Ctrl.Store.LocalRulesCount, Ctrl.Store.CustomRuleSetsCount, count, Ctrl.Core.IsRunning);
    }
    private int ResolveStoreRuleCountSync(int? totalOverride) {
        if (totalOverride.HasValue) return totalOverride.Value;
        var activeSubId = Ctrl.Store.ActiveSubId;
        if (string.IsNullOrWhiteSpace(activeSubId)) return 0;
        var mutVer = Ctrl.Store.StoreMutationVersion;
        if (_cachedSubRuleCount.HasValue && Eq(_cachedSubRuleCountSubId, activeSubId) && _cachedSubRuleCountVer == mutVer)
            return _cachedSubRuleCount.Value;
        if (Ctrl.Store.TryGetCachedSubscriptionRuleCount(activeSubId, out var cachedCount)) {
            CacheSubRuleCount(activeSubId, mutVer, cachedCount, refreshBadge: false);
            return cachedCount;
        }
        ScheduleSubRuleCountHydration(activeSubId, mutVer);
        return Eq(_cachedSubRuleCountSubId, activeSubId) ? _lastValidSubRuleCount : 0;
    }
    private void ScheduleSubRuleCountHydration(string activeSubId, long storeMutationVer) {
        if (!IsPageActive) return;
        var countKey = $"{activeSubId}|{storeMutationVer}";
        if (_countWork.IsRunning(countKey) || (_previewWork.IsActive && Eq(_previewSubCountKey, countKey))) return;
        var (seq, cts) = _countWork.Begin(countKey);
        _ = HydrateSubRuleCountAsync(seq, cts, activeSubId, storeMutationVer);
    }
    private async Task HydrateSubRuleCountAsync(int seq, CancellationTokenSource cts, string activeSubId, long storeMutationVer) {
        var ct = cts.Token;
        try {
            var count = await Task.Run(() => {
                ct.ThrowIfCancellationRequested();
                return Ctrl.Store.GetSubscriptionRuleCount(activeSubId);
            }, ct);
            if (ct.IsCancellationRequested || seq != _countWork.Seq || !IsPageActive) return;
            if (!Eq(Ctrl.Store.ActiveSubId, activeSubId) || Ctrl.Store.StoreMutationVersion != storeMutationVer) return;
            CacheSubRuleCount(activeSubId, storeMutationVer, count, refreshBadge: true);
        } catch (OperationCanceledException) {
        } catch {
        } finally {
            _countWork.Complete(cts);
        }
    }
    private void UpdateSummaryBadge(string lang, int localCount, int remoteCount, int total, bool isLive) {
        var en = lang == "en";
        var unit = isLive && _activeSubTab == "live" ? "live" : "rules";
        _summaryBadge.Set(en ? $"{localCount} local · {remoteCount} sets · {total} {unit}"
                             : $"本地 {localCount} 组 · 远程集 {remoteCount} 个 · {total} 条规则", isLive ? "pass" : "accent");
    }
    private void RenderStoreRulesSync(string lang, int? totalOverride, bool isLive) {
        var en = lang == "en";
        var total = ResolveStoreRuleCountSync(totalOverride);
        UpdateSummaryBadge(lang, Ctrl.Store.LocalRulesCount, Ctrl.Store.CustomRuleSetsCount, total, isLive);
        if (_activeSubTab == "local") {
            var stamp = new RulesListRenderStamp(lang, ThemeKey, Ctrl.Store.StoreEpoch, Ctrl.Store.LocalRulesRevision);
            if (_localReconciler.ShouldSkip(stamp, _localList.Children.Count)) return;
            var localRules = Ctrl.Store.ListLocalRules();
            _localReconciler.Reconcile(
                localRules,
                stamp,
                static r => r.Id,
                RuleCardRenderHelper.ComputeLocalRuleCardFingerprint,
                lr => BuildLocalRuleCard(lr, lang, en),
                static (slot, lr) => slot.Update(lr),
                (idx, slot) => _localList.Children.Insert(idx, slot.Card),
                idx => _localList.Children.RemoveAt(idx),
                (fromIdx, toIdx) => _localList.Children.Move((uint)fromIdx, (uint)toIdx),
                () => _localList.Children.Clear(),
                () => _localList.Children.Add(MakeEmptyPanel(
                    en ? "No custom rules yet. Click New Rule above to create one."
                       : "暂无自定义规则，点击右上角「新建规则」即可创建。")),
                () => _localList.Children.Count);
        } else if (_activeSubTab == "remote") {
            EnsureRemotePaneBuilt();
            var stamp = new RulesListRenderStamp(lang, ThemeKey, Ctrl.Store.StoreEpoch, Ctrl.Store.CustomRuleSetsVersion);
            if (_remoteReconciler.ShouldSkip(stamp, _remoteList!.Children.Count)) return;
            var remoteSets = Ctrl.Store.ListCustomRuleSets();
            _remoteReconciler.Reconcile(
                remoteSets,
                stamp,
                static r => r.Id,
                RuleCardRenderHelper.ComputeRemoteRuleSetCardFingerprint,
                crs => BuildRemoteRuleSetCard(crs, lang, en),
                static (slot, crs) => slot.Update(crs),
                (idx, slot) => _remoteList.Children.Insert(idx, slot.Card),
                idx => _remoteList.Children.RemoveAt(idx),
                (fromIdx, toIdx) => _remoteList.Children.Move((uint)fromIdx, (uint)toIdx),
                () => _remoteList.Children.Clear(),
                () => _remoteList.Children.Add(MakeEmptyPanel(
                    en ? "No remote rule-sets yet. Enter a rule-set URL above to add one."
                       : "暂无远程规则集，请在上方输入规则集链接并添加。")),
                () => _remoteList.Children.Count);
        }
    }

    private static string FormatLocalRuleDesc(LocalRuleRecord lr) {
        var isText = lr.Mode == "text";
        var count = isText ? lr.Rules.Count : lr.Values.Count;
        var preview = isText
            ? string.Join(" · ", lr.Rules.Take(RuleCardRenderHelper.LocalTextPreviewLimit))
            : string.Join(" · ", lr.Values.Take(RuleCardRenderHelper.LocalValuePreviewLimit));
        return $"{(isText ? "RAW" : lr.MatchType.ToUpperInvariant())} → {lr.Target.ToUpperInvariant()} ({count})  ·  {preview}";
    }
    private static string FormatRemoteRuleSetDesc(CustomRuleSetMetadata crs, bool en) =>
        !string.IsNullOrEmpty(crs.Error) ? $"⚠ {crs.Error}"
            : $"{crs.Target.ToUpperInvariant()} · {(en ? $"{crs.Count} rules" : $"{crs.Count} 条规则")} · {crs.Url}";

    private static SplitButton MakeRuleSplit(string label, string name, MenuFlyout menu,
        Func<Control, ProgressRing?, Task> onClick, bool withRing = false) {
        var ring = withRing ? MakeProgressRing(14) : null;
        object content = ring != null ? HStack(6, ring, Txt(label, 13)) : label;
        var b = new SplitButton { Content = content, Flyout = menu };
        SetName(b, $"{label} {name}"); b.Click += async (_, _) => await onClick(b, ring);
        return b;
    }
    private LocalRuleCardSlot BuildLocalRuleCard(LocalRuleRecord lr, string lang, bool en) {
        var ruleId = lr.Id;
        var editLabel = I18n.T("subs.edit", lang);
        var sw = CreateGuardedToggle(lr.Enabled, en ? $"Enable {lr.Name}" : $"启用 {lr.Name}", _togglingLocalRuleIds, ruleId,
            () => FindLocalRule(ruleId)?.Enabled, async want => {
                if (FindLocalRule(ruleId) is not { } cur) { await ReloadAfterMutationAsync(); return; }
                if (cur.Enabled == want) return;
                cur.Enabled = want;
                await Ctrl.SaveLocalRuleAsync(cur); await ReloadAfterMutationAsync();
            }, Ctrl, out var setToggleOn);
        var menu = MakeFlyout(FlyoutPlacementMode.BottomEdgeAlignedRight, MakeAsyncMenuItem(I18n.T("subs.delete", lang), "\uE74D", Ctrl,
            async () => {
                if (FindLocalRule(ruleId) is not { } cur) { await ReloadAfterMutationAsync(); return; }
                var curCount = cur.Mode == "text" ? cur.Rules.Count : cur.Values.Count;
                await ConfirmDeleteAndReloadAsync(en, "Delete Custom Rule", "删除自定义规则",
                    $"Delete custom rule '{cur.Name}' ({curCount} entries)?",
                    $"确定要删除自定义规则「{cur.Name}」（共 {curCount} 条）吗？", () => Ctrl.RemoveLocalRuleAsync(ruleId));
            }, danger: true));
        var splitEdit = MakeRuleSplit(editLabel, lr.Name, menu, (b, _) => RunSafe(async () => {
            if (FindLocalRule(ruleId) is not { } cur) { await ReloadAfterMutationAsync(); return; }
            await AD.ShowLocalRuleDialogAsync(XamlRoot, Ctrl, cur); await ReloadAfterMutationAsync();
        }, b));
        var desc = FormatLocalRuleDesc(lr);
        var card = MakeSettingsCard(lr.MatchType == "process_name" ? "\uECAA" : "\uE8A5", lr.Name, desc,
            HStack(12, sw, splitEdit), out var iconBlock, out var titleBlock, out var descBlock);
        return new(card, iconBlock, titleBlock, descBlock, sw, setToggleOn, splitEdit, editLabel, en);
    }
    private RemoteRuleSetCardSlot BuildRemoteRuleSetCard(CustomRuleSetMetadata crs, string lang, bool en) {
        var crsId = crs.Id;
        var syncLabel = en ? "Sync" : "更新";
        var menu = MakeFlyout(FlyoutPlacementMode.BottomEdgeAlignedRight,
            MakeAsyncMenuItem(I18n.T("subs.edit", lang), "\uE70F", Ctrl, async () => {
                if (FindRemoteRuleSet(crsId) is not { } cur) { await ReloadAfterMutationAsync(); return; }
                await AD.ShowRemoteRuleDialogAsync(XamlRoot, Ctrl, cur); await ReloadAfterMutationAsync();
            }), new MenuFlyoutSeparator(),
            MakeAsyncMenuItem(I18n.T("subs.delete", lang), "\uE74D", Ctrl, async () => {
                if (FindRemoteRuleSet(crsId) is not { } cur) { await ReloadAfterMutationAsync(); return; }
                await ConfirmDeleteAndReloadAsync(en, "Delete Remote Rule-Set", "删除远程规则集",
                    $"Delete remote rule-set '{cur.Name}'?", $"确定要删除远程规则集「{cur.Name}」吗？",
                    () => Ctrl.RemoveRemoteRuleSetAsync(crsId));
            }, danger: true));
        var splitSync = MakeRuleSplit(syncLabel, crs.Name, menu, (b, ring) => RunSafe(async () => {
            await Ctrl.RefreshRemoteRuleSetAsync(crsId); await ReloadAfterMutationAsync();
        }, b, ring), withRing: true);
        var desc = FormatRemoteRuleSetDesc(crs, en);
        var disabledBadge = MakeBadge(en ? "Disabled" : "已停用");
        SetVis(disabledBadge, !crs.Enabled);
        var card = MakeSettingsCard("\uE753", crs.Name, desc, HStack(8, disabledBadge, splitSync), out var titleBlock, out var descBlock);
        card.Opacity = crs.Enabled ? 1.0 : 0.65;
        return new(card, titleBlock, descBlock, disabledBadge, splitSync, syncLabel, en);
    }

    private sealed class LocalRuleCardSlot(
        Border card, FontIcon icon, TextBlock titleBlock, TextBlock descBlock,
        ToggleSwitch toggle, Action<bool> setToggleOn, SplitButton splitEdit, string editLabel, bool en) {
        public Border Card { get; } = card;
        public void Update(LocalRuleRecord lr) {
            var glyph = lr.MatchType == "process_name" ? "\uECAA" : "\uE8A5";
            if (!Eq(icon.Glyph, glyph)) icon.Glyph = glyph;
            var desc = FormatLocalRuleDesc(lr);
            SetText(titleBlock, lr.Name);
            SetText(descBlock, desc);
            SetVis(descBlock, !string.IsNullOrEmpty(desc));
            SetA11y(toggle, en ? $"Enable {lr.Name}" : $"启用 {lr.Name}");
            AP.SetHelpText(toggle, desc);
            SetName(splitEdit, $"{editLabel} {lr.Name}");
            if (toggle.IsOn != lr.Enabled) setToggleOn(lr.Enabled);
        }
    }

    private sealed class RemoteRuleSetCardSlot(
        Border card, TextBlock titleBlock, TextBlock descBlock,
        FrameworkElement disabledBadge, SplitButton splitSync, string syncLabel, bool en) {
        public Border Card { get; } = card;
        public void Update(CustomRuleSetMetadata crs) {
            var desc = FormatRemoteRuleSetDesc(crs, en);
            SetText(titleBlock, crs.Name);
            SetText(descBlock, desc);
            SetVis(descBlock, !string.IsNullOrEmpty(desc));
            SetVis(disabledBadge, !crs.Enabled);
            Card.Opacity = crs.Enabled ? 1.0 : 0.65;
            SetName(splitSync, $"{syncLabel} {crs.Name}");
            AP.SetHelpText(splitSync, desc);
        }
    }

    private static RuleDisplayItem ParseRawRuleLine(int idx, string raw) => LiveRuleLoader.ParseRawRuleLine(idx, raw);
    private static bool MatchesQuery(RuleDisplayItem r, string q) => LiveRuleFilter.MatchesQuery(r, q);
    private void FilterLiveRules(bool resetWindow = false) {
        EnsureLivePaneBuilt();
        _filterWork.Cancel();
        var (q, catId, rules, rulesVer) = (_ruleSearch!.Text.Trim(), _liveTargetCatId, _cachedRules, _cachedRulesVer);
        bool hasCat = catId != 255, hasQ = q.Length > 0;
        if (!hasCat && !hasQ) {
            if (resetWindow) _visibleLiveLimit = InitialLiveRuleWindow;
            _filteredRules = rules;
            (_lastFilterVer, _lastFilterCatId, _lastFilterQuery) = (rulesVer, catId, q);
            RenderLiveRulesWindow();
            return;
        }
        var isPrefixNarrowing = rulesVer == _lastFilterVer && catId == _lastFilterCatId && hasQ
            && _lastFilterQuery.Length > 0 && q.StartsWith(_lastFilterQuery, StringComparison.OrdinalIgnoreCase);
        if (isPrefixNarrowing) {
            if (resetWindow) _visibleLiveLimit = InitialLiveRuleWindow;
            var w = 0;
            for (var i = 0; i < _filteredScratch.Count; i++)
                if (MatchesQuery(_filteredScratch[i], q)) _filteredScratch[w++] = _filteredScratch[i];
            if (w < _filteredScratch.Count) _filteredScratch.RemoveRange(w, _filteredScratch.Count - w);
            _filteredRules = _filteredScratch;
            (_lastFilterVer, _lastFilterCatId, _lastFilterQuery) = (rulesVer, catId, q);
            RenderLiveRulesWindow();
            return;
        }
        if (LiveRuleFilter.ShouldOffloadFullScan(rules.Count, isPrefixNarrowing: false)) {
            var (filterSeq, cts) = _filterWork.Begin($"{rulesVer}|{catId}|{q}");
            _ = FilterLiveRulesAsync(filterSeq, cts, rules, rulesVer, catId, q, resetWindow);
            return;
        }
        if (resetWindow) _visibleLiveLimit = InitialLiveRuleWindow;
        _filteredScratch.Clear();
        foreach (var r in rules) if ((!hasCat || r.CategoryId == catId) && (!hasQ || MatchesQuery(r, q))) _filteredScratch.Add(r);
        _filteredRules = _filteredScratch;
        (_lastFilterVer, _lastFilterCatId, _lastFilterQuery) = (rulesVer, catId, q);
        RenderLiveRulesWindow();
    }
    private async Task FilterLiveRulesAsync(
        int filterSeq, CancellationTokenSource cts, List<RuleDisplayItem> rules, int rulesVer,
        byte catId, string q, bool resetWindow) {
        var ct = cts.Token;
        try {
            var results = await Task.Run(() => LiveRuleFilter.FilterRules(rules, catId, q, ct), ct);
            if (ct.IsCancellationRequested || filterSeq != _filterWork.Seq || !IsPageActive
                || _activeSubTab != "live" || rulesVer != _cachedRulesVer) return;
            if (resetWindow) _visibleLiveLimit = InitialLiveRuleWindow;
            _filteredScratch = results;
            _filteredRules = results;
            (_lastFilterVer, _lastFilterCatId, _lastFilterQuery) = (rulesVer, catId, q);
            RenderLiveRulesWindow();
        } catch (OperationCanceledException) {
        } catch {
        } finally {
            _filterWork.Complete(cts);
        }
    }
    private void ExpandLiveRulesWindow() {
        if (_livePane == null || _visibleLiveLimit >= _filteredRules.Count) return;
        _visibleLiveLimit = Min(_filteredRules.Count, _visibleLiveLimit + LiveRuleExpandStep);
        RenderLiveRulesWindow();
    }
    private void ReleaseLiveRowsToPool() {
        _liveListStack?.Children.Clear();
        foreach (var row in _activeLiveRows) { row.ResetForPool(); if (_liveRowPool.Count < MaxLiveRowPool) _liveRowPool.Push(row); }
        _activeLiveRows.Clear();
        if (_loadMoreRulesBtn != null) _loadMoreRulesBtn.Visibility = Collapsed;
    }
    private void RenderLiveRulesWindow() {
        if (_livePane == null || _liveListStack == null || _liveEmptyHost == null
            || _loadMoreRulesBtn == null || _loadMoreRulesLbl == null) return;
        var (lang, en) = (Lang, IsEn);
        if (_filteredRules.Count == 0) {
            ReleaseLiveRowsToPool();
            (_liveListStack.Visibility, _liveEmptyHost.Child, _liveEmptyHost.Visibility) =
                (Collapsed, MakeEmptyPanel(en ? "No matching rules found." : "未找到匹配当前筛选条件的规则。"), Visible);
            return;
        }
        (_liveEmptyHost.Visibility, _liveListStack.Visibility) = (Collapsed, Visible);
        int target = Min(_filteredRules.Count, _visibleLiveLimit), shared = Min(target, _activeLiveRows.Count);
        for (var i = 0; i < shared; i++) _activeLiveRows[i].Bind(_filteredRules[i], lang);
        for (var i = _activeLiveRows.Count; i < target; i++) {
            var row = _liveRowPool.Count > 0 ? _liveRowPool.Pop() : new LiveRuleRowControl();
            row.Bind(_filteredRules[i], lang);
            _activeLiveRows.Add(row); _liveListStack.Children.Add(row);
        }
        while (_activeLiveRows.Count > target) {
            var last = _activeLiveRows.Count - 1; var row = _activeLiveRows[last];
            _activeLiveRows.RemoveAt(last); _liveListStack.Children.RemoveAt(last);
            row.ResetForPool(); if (_liveRowPool.Count < MaxLiveRowPool) _liveRowPool.Push(row);
        }
        if (target < _filteredRules.Count)
            SetText(_loadMoreRulesLbl, en ? $"Show more rules ({target} / {_filteredRules.Count})"
                                          : $"显示更多规则（已显示 {target} / {_filteredRules.Count} 条）");
        SetVis(_loadMoreRulesBtn, target < _filteredRules.Count);
    }

    private sealed partial class LiveRuleRowControl : Grid {
        private readonly TextBlock _idxText = Txt(size: 11, subtle: true, mono: true),
            _payloadText = Txt(size: 12.5, mono: true, ellipsis: true);
        private readonly BadgeSlot _typeBadge = new() { MinWidth = 120, HorizontalAlignment = HAlign.Left }, _targetBadge = new();
        public LiveRuleRowControl() {
            StyleCardPanel(this, new(10, 6, 10, 6), 6); _idxText.Width = 48;
            InitCols(this, "Auto,Auto,1*,Auto", 12, _idxText, _typeBadge, _payloadText, _targetBadge);
            PointerEntered += EnableSel; PointerPressed += EnableSel;
        }
        private void EnableSel(object s, PointerRoutedEventArgs e) => _payloadText.IsTextSelectionEnabled = true;
        public void ResetForPool() { if (_payloadText.IsTextSelectionEnabled) _payloadText.IsTextSelectionEnabled = false; }
        public void Bind(RuleDisplayItem item, string lang) {
            SetText(_idxText, $"#{item.Index}"); _typeBadge.Set(item.TypeUpper, "indigo");
            SetText(_payloadText, string.IsNullOrEmpty(item.Payload) ? "*" : item.Payload);
            _targetBadge.Set(CleanStrategyName(item.Target, lang), item.CategoryId switch { 1 => "pass", 2 => "fail", _ => "accent" });
        }
    }
}
