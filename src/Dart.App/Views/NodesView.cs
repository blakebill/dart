using Dart.App.Dialogs;
using Dart.App.Helpers;
using Dart.Core.Converter;
using Dart.Core.Localization;
using Dart.Core.Models;
using Dart.Core.Parsers;
using Dart.Core.Runtime;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Navigation;

namespace Dart.App.Views;

public sealed partial class NodesView : Page, IShellPage
{
    private const string NoResultsEn = "No results";
    private const string NoResultsZh = "无匹配节点";

    private sealed record PrecomputedNodeEntry(
        ProxyNode Node,
        string CleanName,
        string RegionCode,
        bool IsSupported,
        string? CompatReason,
        bool IsInfoNode,
        string ProtoUpper,
        string MetaStr);

    private static readonly (string Key, string? Glyph)[] SubTabSpecs =
        [("nodes", "\uE774"), ("groups", "\uE8AB")];
    private static readonly (string Key, string? Glyph)[] PolicyModeSpecs =
        [("source", null), ("proxy", null), ("direct", null), ("reject", null)];

    private DartController _ctrl = null!;
    private MainWindow _shell = null!;
    private bool _initialized;

    // Official SelectorBar + Command Controls
    private SelectorBar _viewModeBar = null!;
    private Action<IReadOnlyList<string>?, string?> _syncViewModeBar = null!;
    private Action<UIElement, int, bool> _navigateSubTab = null!;

    private readonly BadgeSlot _countBadge = new() { HorizontalAlignment = HorizontalAlignment.Left };
    private readonly StackPanel _nodeToolsCluster = new() { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
    private AutoSuggestBox _searchBox = null!;
    private DropDownButton _sortDropDown = null!;
    private Action<bool, string> _syncSortDropDown = null!;

    private Button _smartRegionsTopBtn = null!;
    private TextBlock _smartRegionsLbl = null!;
    private Button _testAllBtn = null!;
    private TextBlock _testAllText = null!;
    private Button _refreshGroupsBtn = null!;
    private TextBlock _refreshGroupsLbl = null!;

    private Action<double> _applyCmdBarWidth = null!;

    private sealed record StrategyCardSlot(
        Button CardBtn,
        TextBlock TitleTxt,
        BadgeSlot ActiveBadge,
        TextBlock DescTxt,
        TextBlock NowTxt,
        BadgeSlot DelayBadge,
        Button? EditBtn,
        FontIcon? EditIcon);

    // Nodes Sub-Pane
    private readonly StackPanel _nodesPane = new() { Spacing = 8 };
    private readonly Grid _strategyGrid = new() { ColumnSpacing = 8, RowSpacing = 8 };
    private FrameworkElement[] _strategyElements = [];
    private StrategyCardSlot[]? _strategySlots;
    private InfoBar? _coreCompatBar;
    private Button? _switchToMihomoBtn;

    private Border _regionBarCard = null!;
    private readonly SelectorBar _regionSelectorBar = new();
    private bool _suppressRegionEvent;

    private readonly Border _emptyStateHost = new() { Visibility = Visibility.Collapsed };
    private ItemsRepeater _nodesRepeater = null!;
    private PooledElementFactory _pairFactory = null!;
    private static readonly (string Key, string Zh, string En)[] SortOptions =
    [
        ("default", "默认顺序", "Default Order"),
        ("latency", "延迟从低到高", "Lowest Latency"),
        ("name", "按名称排序", "Name A-Z")
    ];

    // Policy Groups Sub-Pane
    private readonly StackPanel _groupsPane = new() { Spacing = 8 };
    private InfoBar? _groupsInfoBar;
    private bool _groupsPaneBuilt;
    private readonly StackPanel _groupsCardsStack = new() { Spacing = 6 };
    private NodePairContextMenu? _ctxMenu;

    private const int InitialViewportPairCap = 9;
    private const int PairCapSettleMs = 440;
    private long _enteredTick;
    private bool _hasInitialSyncRender;
    private double _lastAppliedWidth;
    private long _initialEntranceUntilTick;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _expandPairsTimer;
    private bool _scrollHooked;

    private string _activeRegionFilter = "ALL";
    private string _sortMode = "default";
    private bool _isCompactWidth;
    private bool _isActive;
    private List<PrecomputedNodeEntry> _cachedNodeEntries = [];
    private string _cachedEntriesKey = "";
    private string _cachedSmartMembersKey = "";
    private List<PrecomputedNodeEntry> _lastFilteredEntries = [];
    private List<NodePairRow> _currentPairs = [];
    private CoreRuntimeStatus _lastStatus = new();
    private Dictionary<string, SmartNodeQuality> _lastQualities = new(StringComparer.Ordinal);
    private HashSet<string> _lastSmartMembers = new(StringComparer.Ordinal);
    private Dictionary<string, int> _lastFallbackRanks = new(StringComparer.Ordinal);
    private readonly HashSet<string> _expandedPolicyGroups = new(StringComparer.Ordinal);
    private string _lastLang = "zh";
    private string _lastStaticLabelsKey = "";
    private string _lastStrategyKey = "";
    private string _lastRegionBarKey = "";
    private List<NodeRegionSummary> _cachedRegionSummaries = [];
    private string _cachedRegionSummariesKey = "";
    private string _lastPairsRenderKey = "";
    private int _boundPairsCount;
    private int _refreshSeq;
    private long _lastTestSweepUiAt;

    public string TabKey => "nodes";
    public string ActiveSubTab { get; private set; } = "nodes";
    internal bool HasRealizedItemsSourceForTest => _initialized && _nodesRepeater.ItemsSource != null;
    internal int CreatedPairRowCountForTest => _pairFactory?.CreatedCount ?? 0;

    public NodesView()
    {
        InitializeComponent();
        SizeChanged += OnNodesSizeChanged;
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        _isActive = true;
        _enteredTick = Environment.TickCount64;
        var wasInitialized = _initialized;
        EnsureBuilt();
        if (e.Parameter is string subTab && !string.IsNullOrWhiteSpace(subTab))
            SetSubTab(subTab);
        if (wasInitialized)
        {
            ApplyStaticLabels(_ctrl.Store.GetSettings());
            if (ActiveSubTab == "nodes")
                RenderNodesInitialSync();
        }
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        _isActive = false;
        _refreshSeq++;
        CancelInitialPairCap();
        if (_initialized)
            _pairFactory?.TrimPool();
    }

    public void TrimForBackground()
    {
        _refreshSeq++;
        _hasInitialSyncRender = false;
        CancelInitialPairCap();
        _lastPairsRenderKey = "";
        _boundPairsCount = 0;
        _lastFilteredEntries = [];
        _currentPairs = [];
        if (_initialized)
        {
            _nodesRepeater.MinHeight = 0;
            _nodesRepeater.ItemsSource = null;
            _pairFactory?.TrimPool();
        }
    }

    private void CancelInitialPairCap()
    {
        _initialEntranceUntilTick = 0;
        _expandPairsTimer?.Stop();
    }

    public Task RefreshPageAsync(CoreRuntimeStatus? preloadedStatus = null) =>
        RefreshPageAsync(preloadedStatus, forceImmediate: false);

    public Task RefreshPageAsync(CoreRuntimeStatus? preloadedStatus, bool forceImmediate)
    {
        EnsureBuilt();
        return RefreshAsync(preloadedStatus, forceImmediate);
    }

    public bool FocusSearchBox()
    {
        if (!_initialized || ActiveSubTab != "nodes") return false;
        return _searchBox.Focus(FocusState.Keyboard);
    }

    public void OnHostMetricsChanged(double viewportWidth, double viewportHeight, bool forceRelayout = false)
    {
        EnsureBuilt();
        if (viewportWidth > 0)
            ApplyResponsiveLayout(viewportWidth, force: forceRelayout);
        if (viewportHeight > 0)
            _emptyStateHost.MinHeight = Math.Clamp(viewportHeight - 210, 100, 380);
    }

    private void EnsureBuilt()
    {
        if (_initialized) return;
        _ctrl ??= App.CurrentApp.Controller;
        _shell ??= App.CurrentApp.MainShell!;
        _shell.CachedNodesViewRef = new WeakReference<NodesView>(this);
        _initialized = true;

        var initLang = _ctrl.Store.GetSettings().Language;

        (_viewModeBar, _, _syncViewModeBar) = UiKit.CreateSelectorBar(SubTabSpecs, "nodes", (sub, idx) =>
        {
            CancelInitialPairCap();
            ActiveSubTab = sub;
            if (sub == "groups") EnsureGroupsPaneBuilt();
            SyncSubTabToolbar();
            _navigateSubTab(sub == "groups" ? _groupsPane : _nodesPane, idx, false);
            _ = UiKit.RunSafeAsync(_ctrl, () => RefreshAsync(forceImmediate: true));
        });

        // Official AutoSuggestBox 3-event handling per windows-apps-develop.pdf pp. 3592-3595
        // Pure in-memory filter/sort avoids firing 4 HTTP API requests per keystroke
        _searchBox = UiKit.CreateSearchBox(I18n.T("nodes.searchPlaceholder", initLang), 168);
        _searchBox.TextChanged += (sender, args) =>
        {
            CancelInitialPairCap();
            if (args.Reason == AutoSuggestionBoxTextChangeReason.UserInput)
                UpdateSearchSuggestions(sender.Text);
            ApplyFilterAndSort();
        };
        _searchBox.SuggestionChosen += (sender, args) =>
        {
            if (args.SelectedItem is string chosen && chosen != NoResultsEn && chosen != NoResultsZh)
                sender.Text = chosen;
        };
        _searchBox.QuerySubmitted += (sender, args) =>
        {
            CancelInitialPairCap();
            if (args.ChosenSuggestion is string chosen && chosen != NoResultsEn && chosen != NoResultsZh)
                sender.Text = chosen;
            sender.IsSuggestionListOpen = false;
            ApplyFilterAndSort();
        };

        (_sortDropDown, _syncSortDropDown) = UiKit.CreateLocalizedRadioDropDown(
            "NodeSortGroup",
            SortOptions,
            _sortMode,
            m =>
            {
                CancelInitialPairCap();
                _sortMode = m;
                _syncSortDropDown(_lastLang == "en", m);
                ApplyFilterAndSort();
            },
            "\uE8CB",
            "O");

        _smartRegionsTopBtn = UiKit.CreateActionButton("\uE816", "", out _smartRegionsLbl, out _, out _, accessKey: "G");
        _smartRegionsTopBtn.Click += (_, _) => _ = UiKit.RunSafeAsync(_ctrl, async () =>
        {
            await AppDialogs.ShowSmartRegionsDialogAsync(XamlRoot, _ctrl);
            await RefreshAsync(forceImmediate: true);
        });

        _testAllBtn = UiKit.CreateActionButton("\uEC4A", "", out _testAllText, out var testAllRing, out var testAllIcon, withRing: true, accent: true, accessKey: "E");
        _testAllBtn.Padding = new Thickness(12, 0, 12, 0);
        _testAllText.FontSize = 13;
        _testAllText.FontWeight = FontWeights.SemiBold;
        _testAllText.ClearValue(TextBlock.ForegroundProperty);
        _testAllBtn.Click += (_, _) => _ = UiKit.RunSafeAsync(_ctrl, async () =>
        {
            await _ctrl.TestAllNodesDelayAsync((_, _) =>
            {
                var now = Environment.TickCount64;
                var prev = Interlocked.Read(ref _lastTestSweepUiAt);
                if (now - prev < 220) return;
                if (Interlocked.CompareExchange(ref _lastTestSweepUiAt, now, prev) != prev) return;
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (_isActive && ActiveSubTab == "nodes")
                        ApplyFilterAndSort();
                });
            });
            if (_isActive)
                await RefreshAsync(forceImmediate: true);
        }, _testAllBtn, testAllRing, testAllIcon);

        _nodeToolsCluster.Children.Add(_searchBox);
        _nodeToolsCluster.Children.Add(_sortDropDown);
        _nodeToolsCluster.Children.Add(_smartRegionsTopBtn);
        _nodeToolsCluster.Children.Add(_testAllBtn);

        _refreshGroupsBtn = UiKit.CreateActionButton(null, "", out _refreshGroupsLbl, out _, out _, accessKey: "R");
        _refreshGroupsBtn.Padding = new Thickness(12, 0, 12, 0);
        _refreshGroupsBtn.Visibility = Visibility.Collapsed;
        _refreshGroupsBtn.Click += (_, _) => _ = UiKit.RunSafeAsync(_ctrl, () => RefreshAsync(forceImmediate: true));

        var rightActions = UiKit.HStack(6, _nodeToolsCluster, _refreshGroupsBtn);
        var (topCmdBar, applyCmdBarWidth) = UiKit.CreateReflowCommandHeader(_viewModeBar, _countBadge, rightActions, 700);
        _applyCmdBarWidth = applyCmdBarWidth;

        _regionSelectorBar.SelectionChanged += (_, _) =>
        {
            if (_suppressRegionEvent) return;
            if (_regionSelectorBar.SelectedItem is SelectorBarItem { Tag: string regCode })
            {
                CancelInitialPairCap();
                _activeRegionFilter = regCode;
                ApplyFilterAndSort();
            }
        };
        var regionScroll = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
            HorizontalScrollMode = ScrollMode.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollMode = ScrollMode.Disabled,
            Content = _regionSelectorBar
        };
        _regionBarCard = UiKit.MakePanel(regionScroll, new Thickness(6, 0, 6, 0), 8);

        (_nodesRepeater, _pairFactory) = UiKit.CreatePooledRepeater<NodePairRowControl>(
            () => new NodePairRowControl(
                _ctrl,
                () => RefreshAsync(forceImmediate: true),
                (slot, target, args) => (_ctxMenu ??= new NodePairContextMenu(_ctrl, () => RefreshAsync(forceImmediate: true))).Show(slot, target, args)),
            (row, idx) =>
            {
                if (idx >= 0 && idx < _currentPairs.Count)
                    row.Bind(_currentPairs[idx], _lastStatus, _lastQualities, _lastSmartMembers, _lastFallbackRanks, _lastLang);
            },
            row => row.ClearBinding(),
            spacing: 6,
            maxPool: 16);
        _nodesRepeater.HorizontalCacheLength = 0;
        _nodesRepeater.VerticalCacheLength = 0.5;

        _nodesPane.Children.Add(_strategyGrid);
        _nodesPane.Children.Add(_regionBarCard);
        _nodesPane.Children.Add(_emptyStateHost);
        _nodesPane.Children.Add(_nodesRepeater);

        var (subTabFrame, navSubTab) = UiKit.CreateSubTabFrame(_nodesPane, 0);
        _navigateSubTab = navSubTab;

        Content = UiKit.VStack(8, UiKit.MakePanel(topCmdBar, new Thickness(10, 4, 10, 4)), subTabFrame);

        if (!_scrollHooked)
        {
            _scrollHooked = true;
            _shell.HostScrollViewer.ViewChanged += OnHostScrollViewChanged;
        }
        if (UiKit.AreAnimationsEnabled())
            _initialEntranceUntilTick = Environment.TickCount64 + PairCapSettleMs;

        var (initW, initH) = _shell.CurrentContentViewportMetrics;
        _emptyStateHost.MinHeight = Math.Clamp(initH - 210, 100, 380);
        ApplyResponsiveLayout(ActualWidth > 0 ? ActualWidth : initW, force: true);
        ApplyStaticLabels(_ctrl.Store.GetSettings());
        RenderNodesInitialSync();
    }

    private void OnHostScrollViewChanged(object? sender, ScrollViewerViewChangedEventArgs e)
    {
        if (_initialEntranceUntilTick > 0 && _isActive && ActiveSubTab == "nodes" && _shell.HostScrollViewer.VerticalOffset > 8)
            FlushInitialPairCap();
    }

    private void ScheduleInitialPairCapRelease()
    {
        if (_expandPairsTimer == null)
        {
            _expandPairsTimer = DispatcherQueue.CreateTimer();
            _expandPairsTimer.IsRepeating = false;
            _expandPairsTimer.Interval = TimeSpan.FromMilliseconds(480);
            _expandPairsTimer.Tick += (_, _) => FlushInitialPairCap();
        }
        if (!_expandPairsTimer.IsRunning)
            _expandPairsTimer.Start();
    }

    private void FlushInitialPairCap()
    {
        _expandPairsTimer?.Stop();
        if (_initialEntranceUntilTick == 0) return;
        _initialEntranceUntilTick = 0;
        if (_initialized && _isActive && ActiveSubTab == "nodes" && _lastFilteredEntries.Count > 0)
            RebuildNodePairs();
    }

    private InfoBar EnsureCoreCompatBar()
    {
        if (_coreCompatBar != null) return _coreCompatBar;
        _switchToMihomoBtn = new Button { CornerRadius = new CornerRadius(6) };
        _switchToMihomoBtn.Click += (_, _) => _ = UiKit.RunSafeAsync(_ctrl, async () =>
        {
            if (_ctrl.Core.ResolveBinaryPathForCore(AppConstants.CoreTypeMihomo) == null)
                await AppDialogs.ShowCoreManageDialogAsync(XamlRoot, _ctrl);
            else
            {
                await _ctrl.SwitchCoreTypeAsync(AppConstants.CoreTypeMihomo);
                var isEnNow = _ctrl.Store.CurrentLanguage == "en";
                _ctrl.RaiseToast(isEnNow ? "Switched back to Mihomo core." : "已切回 Mihomo 内核。", false);
            }
            if (_isActive)
                await RefreshAsync(forceImmediate: true);
        }, _switchToMihomoBtn);
        _coreCompatBar = new InfoBar
        {
            Severity = InfoBarSeverity.Warning,
            IsClosable = false,
            Visibility = Visibility.Collapsed,
            ActionButton = _switchToMihomoBtn
        };
        _nodesPane.Children.Insert(1, _coreCompatBar);
        return _coreCompatBar;
    }

    private void EnsureGroupsPaneBuilt()
    {
        if (_groupsPaneBuilt) return;
        _groupsPaneBuilt = true;
        _groupsInfoBar = new InfoBar { Severity = InfoBarSeverity.Informational, IsClosable = false, IsOpen = true };
        _groupsPane.Children.Add(_groupsInfoBar);
        _groupsPane.Children.Add(_groupsCardsStack);
    }

    /// <summary>
    /// Synchronously populates the Nodes pane from cached subscription data during Frame 0
    /// so the very first EntranceNavigationTransitionInfo slide-up animation plays on real cards
    /// instead of an empty page.
    /// </summary>
    private void RenderNodesInitialSync()
    {
        try
        {
            var settings = _ctrl.Store.GetSettings();
            var lang = settings.Language;
            _lastLang = lang;

            var initialNodes = _ctrl.GetCachedDisplayNodes();
            var cachedSt = _ctrl.LastRuntimeStatus;
            var initialStatus = cachedSt != null && cachedSt.Running == _ctrl.Core.IsRunning
                ? cachedSt
                : new CoreRuntimeStatus
                {
                    Running = _ctrl.Core.IsRunning,
                    CoreType = AppConstants.NormalizeCoreType(settings.CoreType),
                    ClashMode = settings.ClashMode,
                    Selected = _ctrl.Store.SelectedNode,
                    ActiveProfileId = _ctrl.GetEffectiveActiveProfileId()
                };
            RenderNodesBody(initialStatus, initialNodes, settings);
            _hasInitialSyncRender = true;
        }
        catch
        {
            // RefreshAsync will populate shortly if synchronous cache read fails
        }
    }

    private void ApplyStaticLabels(AppSettings settings)
    {
        var labelsKey = $"{settings.Language}|{ActiveSubTab}|{_sortMode}|{settings.SmartRegions.Count}";
        if (string.Equals(labelsKey, _lastStaticLabelsKey, StringComparison.Ordinal))
            return;
        _lastStaticLabelsKey = labelsKey;

        var lang = settings.Language;
        var isEn = lang == "en";
        _syncViewModeBar([isEn ? "Outbound Nodes" : "出站节点", isEn ? "Policy Groups" : "策略组分流"], ActiveSubTab);
        SyncSubTabToolbar();

        _syncSortDropDown(isEn, _sortMode);
        UiKit.SetA11y(_sortDropDown, isEn ? "Sort nodes" : "节点排序", isEn ? "Sort nodes (Alt+O)" : "节点排序 (Alt+O)");

        _smartRegionsLbl.Text = settings.SmartRegions.Count == 0
            ? "Smart"
            : $"Smart ({settings.SmartRegions.Count})";
        var smartTip = settings.SmartRegions.Count == 0
            ? (isEn ? "Configure Smart region scope (Alt+G)" : "配置 Smart 地区范围 (Alt+G)")
            : (isEn ? $"Smart region scope ({settings.SmartRegions.Count} selected) (Alt+G)" : $"Smart 地区范围（已选 {settings.SmartRegions.Count} 个地区） (Alt+G)");
        UiKit.SetA11y(_smartRegionsTopBtn, _smartRegionsLbl.Text, smartTip);

        UiKit.SetSearchPlaceholder(_searchBox, I18n.T("nodes.searchPlaceholder", lang));

        _testAllText.Text = I18n.T("dash.testAll", lang);
        ToolTipService.SetToolTip(_testAllBtn, $"{_testAllText.Text} (Alt+E)");
        _refreshGroupsLbl.Text = isEn ? "Refresh" : "刷新";
    }

    private void UpdateSearchSuggestions(string rawQuery)
    {
        var q = rawQuery.Trim();
        if (string.IsNullOrEmpty(q) || _cachedNodeEntries.Count == 0)
        {
            _searchBox.ItemsSource = null;
            return;
        }

        var matches = new List<string>(8);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < _cachedNodeEntries.Count && matches.Count < 8; i++)
        {
            var clean = _cachedNodeEntries[i].CleanName;
            if (clean.Contains(q, StringComparison.OrdinalIgnoreCase) && seen.Add(clean))
                matches.Add(clean);
        }

        if (matches.Count == 0)
            _searchBox.ItemsSource = AotItemsVector.FromStrings([_ctrl.Store.CurrentLanguage == "en" ? NoResultsEn : NoResultsZh]);
        else
            _searchBox.ItemsSource = AotItemsVector.FromStrings(matches);
    }

    internal void TriggerSearchSuggestionsForTest(string query)
    {
        EnsureBuilt();
        UpdateSearchSuggestions(query);
    }

    private void OnNodesSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!_initialized) return;
        if (_lastAppliedWidth > 0 &&
            Environment.TickCount64 - _enteredTick < UiKit.EntranceSettleWindowMs &&
            Math.Abs(e.NewSize.Width - _lastAppliedWidth) <= 20)
        {
            return;
        }
        ApplyResponsiveLayout(e.NewSize.Width, force: false);
    }

    private void ApplyResponsiveLayout(double width, bool force)
    {
        if (width > 0) _lastAppliedWidth = width;
        _applyCmdBarWidth(width);
        var compact = width < 680;
        if (!force && compact == _isCompactWidth) return;
        _isCompactWidth = compact;

        if (_strategyElements.Length > 0)
            UiKit.ReflowGrid(_strategyGrid, _isCompactWidth, [1.0, 1.0, 1.0], _strategyElements);
        if (_lastFilteredEntries.Count > 0)
            RebuildNodePairs();
    }

    private void RebuildNodePairs()
    {
        var totalPairCount = _isCompactWidth ? _lastFilteredEntries.Count : (_lastFilteredEntries.Count + 1) / 2;
        var isCapped = _initialEntranceUntilTick > 0 &&
                       Environment.TickCount64 < _initialEntranceUntilTick &&
                       totalPairCount > InitialViewportPairCap;
        var themeKey = $"{UiKit.IsDarkTheme}|{UiKit.IsHighContrast}";
        var sb = new System.Text.StringBuilder(256);
        sb.Append(_lastLang).Append('|').Append(themeKey).Append('|').Append(_isCompactWidth).Append('|')
          .Append(isCapped).Append('|')
          .Append(_lastStatus.CoreType).Append('|')
          .Append(_lastStatus.Selected).Append('|').Append(_lastStatus.AutoNow).Append('|')
          .Append(_lastStatus.SmartNow).Append('|').Append(_lastStatus.FallbackNow).Append('|')
          .Append(_lastStatus.NodeOverride?.Name).Append('|')
          .Append(_lastSmartMembers.Count).Append('|')
          .Append(_lastFallbackRanks.Count).Append('|');
        for (var i = 0; i < _lastFilteredEntries.Count; i++)
        {
            var e = _lastFilteredEntries[i];
            var name = e.Node.Name;
            var delay = _ctrl.Api.GetCachedDelay(name);
            _lastQualities.TryGetValue(name, out var q);
            _lastFallbackRanks.TryGetValue(name, out var fbRank);
            sb.Append(name).Append(':').Append(e.ProtoUpper).Append(':').Append(delay).Append(':')
              .Append(q?.DisplayDelay).Append(':').Append(q?.Level).Append(':')
              .Append(_lastSmartMembers.Contains(name)).Append(':').Append(fbRank).Append(';');
        }
        var pairsKey = sb.ToString();
        if (pairsKey == _lastPairsRenderKey && _currentPairs.Count > 0 && _nodesRepeater.ItemsSource != null)
            return;
        _lastPairsRenderKey = pairsKey;

        var step = _isCompactWidth ? 1 : 2;
        var pairs = new List<NodePairRow>(totalPairCount);
        for (var i = 0; i < _lastFilteredEntries.Count; i += step)
            pairs.Add(new NodePairRow(
                _lastFilteredEntries[i],
                step == 2 && i + 1 < _lastFilteredEntries.Count ? _lastFilteredEntries[i + 1] : null,
                SingleColumn: _isCompactWidth));
        _currentPairs = pairs;
        if (pairs.Count == 0)
        {
            _nodesRepeater.MinHeight = 0;
            _boundPairsCount = 0;
            _nodesRepeater.ItemsSource = null;
        }
        else
        {
            var targetCount = isCapped ? InitialViewportPairCap : pairs.Count;
            _nodesRepeater.MinHeight = isCapped ? Math.Max(0, pairs.Count * 62.0 - 6.0) : 0;
            UiKit.SyncRepeater(_nodesRepeater, targetCount, ref _boundPairsCount, (el, idx) =>
            {
                if (el is NodePairRowControl row && idx < _currentPairs.Count)
                    row.Bind(_currentPairs[idx], _lastStatus, _lastQualities, _lastSmartMembers, _lastFallbackRanks, _lastLang);
            });
            if (isCapped)
                ScheduleInitialPairCapRelease();
        }
    }

    public void SetSubTab(string subTab)
    {
        CancelInitialPairCap();
        ActiveSubTab = string.Equals(subTab, "groups", StringComparison.OrdinalIgnoreCase) ? "groups" : "nodes";
        if (!_initialized) return;
        if (ActiveSubTab == "groups") EnsureGroupsPaneBuilt();
        _syncViewModeBar(null, ActiveSubTab);
        SyncSubTabToolbar();
        _navigateSubTab(ActiveSubTab == "groups" ? _groupsPane : _nodesPane, ActiveSubTab == "groups" ? 1 : 0, true);
    }

    private void SyncSubTabToolbar()
    {
        var isGroups = ActiveSubTab == "groups";
        _nodeToolsCluster.Visibility = isGroups ? Visibility.Collapsed : Visibility.Visible;
        _refreshGroupsBtn.Visibility = isGroups ? Visibility.Visible : Visibility.Collapsed;
    }

    private async Task RefreshAsync(CoreRuntimeStatus? preloadedStatus = null, bool forceImmediate = false)
    {
        if (!_initialized || !_isActive) return;
        var seq = ++_refreshSeq;
        var hasSync = ActiveSubTab == "groups" ? _groupsCardsStack.Children.Count > 0 : _hasInitialSyncRender;
        var shouldDefer = !forceImmediate && hasSync && !App.CurrentApp.IsUiSelfTestMode &&
                          UiKit.AreAnimationsEnabled() &&
                          Environment.TickCount64 - _enteredTick < UiKit.EntranceSettleWindowMs;
        if (!await UiKit.WaitEntranceSettleAsync(_enteredTick, !shouldDefer, () => seq == _refreshSeq && _isActive))
            return;
        if (shouldDefer) preloadedStatus = null;
        if (ActualWidth > 0 && Math.Abs(ActualWidth - _lastAppliedWidth) > 0.5)
            ApplyResponsiveLayout(ActualWidth, force: false);

        var settings = _ctrl.Store.GetSettings();
        var lang = settings.Language;
        var isEn = lang == "en";
        _lastLang = lang;

        ApplyStaticLabels(settings);

        if (ActiveSubTab == "groups")
        {
            await RefreshPolicyGroupsPaneAsync(seq, isEn);
            return;
        }

        var st = preloadedStatus ?? await _ctrl.GetRuntimeStatusAsync(queryAllGroups: true);
        var allNodes = await _ctrl.GetAllDisplayNodesAsync();
        if (seq != _refreshSeq || !_isActive) return;
        if (_initialEntranceUntilTick > 0 && Environment.TickCount64 >= _initialEntranceUntilTick)
            CancelInitialPairCap();
        RenderNodesBody(st, allNodes, settings);
        _hasInitialSyncRender = true;
    }

    private void EnsurePrecomputedEntries(IReadOnlyList<ProxyNode> allNodes, SubscriptionMetadata? sub, string activeCoreType)
    {
        var first = allNodes.Count > 0 ? allNodes[0].Name : "";
        var last = allNodes.Count > 0 ? allNodes[^1].Name : "";
        var key = $"{sub?.Id}|{sub?.UpdatedAt}|{_ctrl.Store.CustomNodesVersion}|{allNodes.Count}|{activeCoreType}|{first}|{last}";
        if (key == _cachedEntriesKey && _cachedNodeEntries.Count == allNodes.Count)
            return;

        _cachedEntriesKey = key;
        var entries = new List<PrecomputedNodeEntry>(allNodes.Count);
        for (var i = 0; i < allNodes.Count; i++)
        {
            var n = allNodes[i];
            var isSupported = CoreConfigBuilder.IsNodeSupportedByCore(n, activeCoreType, out var compatReason);
            var parts = new List<string>(4);
            if (!string.IsNullOrEmpty(n.Network)) parts.Add(n.Network.ToUpperInvariant());
            if (n.Tls == true) parts.Add(n.Reality != null ? "Reality" : "TLS");
            if (!string.IsNullOrEmpty(n.CustomNodeId)) parts.Add($"{n.Server}:{n.Port}");
            else if (!string.IsNullOrEmpty(n.ProviderName)) parts.Add(n.ProviderName);
            entries.Add(new PrecomputedNodeEntry(
                n,
                UiKit.StripLeadingFlagRunes(n.Name),
                NodeRegionDetector.DetectRegion(n),
                isSupported,
                compatReason,
                PolicyGroupNormalizer.IsInfoPseudoNodeName(n.Name),
                n.Type.ToUpperInvariant(),
                parts.Count > 0 ? string.Join(" · ", parts) : ""));
        }
        _cachedNodeEntries = entries;
    }

    private void RenderNodesBody(CoreRuntimeStatus st, IReadOnlyList<ProxyNode> allNodes, AppSettings settings)
    {
        var lang = settings.Language;
        var isEn = lang == "en";

        var sub = _ctrl.Store.GetSubscriptionMetadata(_ctrl.Store.ActiveSubId);
        var provCount = sub?.ProviderCount ?? 0;
        var activeCoreType = AppConstants.NormalizeCoreType(settings.CoreType);
        EnsurePrecomputedEntries(allNodes, sub, activeCoreType);

        var incompatCount = 0;
        HashSet<string>? incompatReasons = null;
        for (var i = 0; i < _cachedNodeEntries.Count; i++)
        {
            var e = _cachedNodeEntries[i];
            if (!e.IsSupported)
            {
                incompatCount++;
                if (!string.IsNullOrEmpty(e.CompatReason))
                    (incompatReasons ??= new HashSet<string>(StringComparer.Ordinal)).Add(e.CompatReason);
            }
        }
        if (activeCoreType == AppConstants.CoreTypeFletch && incompatCount > 0)
        {
            var bar = EnsureCoreCompatBar();
            var reasonSummary = CoreConfigBuilder.FormatCompatibilityReasonSummary(incompatReasons ?? [], isEn);
            bar.Title = isEn ? "Fletch Compatibility Notice" : "Fletch 内核兼容性提示";
            bar.Message = isEn
                ? $"Skipped {incompatCount} unsupported node(s) ({reasonSummary}) on Fletch. Switch back to Mihomo if you need them."
                : $"当前订阅中有 {incompatCount} 个节点暂不被 Fletch 支持（{reasonSummary}），下发配置与 Smart 选路时已自动跳过。";
            _switchToMihomoBtn!.Content = isEn ? "Switch to Mihomo" : "切回 Mihomo 内核";
            bar.IsOpen = true;
            bar.Visibility = Visibility.Visible;
        }
        else if (_coreCompatBar != null)
        {
            _coreCompatBar.IsOpen = false;
            _coreCompatBar.Visibility = Visibility.Collapsed;
        }

        var countBadgeText = provCount > 0
            ? (isEn ? $"{allNodes.Count} nodes · {provCount} providers" : $"{allNodes.Count} 节点 · {provCount} 代理集")
            : (incompatCount > 0
                ? (isEn ? $"{allNodes.Count - incompatCount} / {allNodes.Count} nodes" : $"可用 {allNodes.Count - incompatCount} / {allNodes.Count} 节点")
                : (isEn ? $"{allNodes.Count} nodes" : $"{allNodes.Count} 节点"));
        _countBadge.Set(countBadgeText, "accent");

        // 3 Genuine Button Strategy Cards (skip rebuilding when unchanged so post-navigation refresh never flickers mid-animation)
        var customFallbackNames = CoreConfigBuilder.ResolveCustomFallbackNames(sub?.FallbackNodes, allNodes, activeCoreType);
        var fallbackRanks = new Dictionary<string, int>(customFallbackNames.Count, StringComparer.Ordinal);
        for (var fi = 0; fi < customFallbackNames.Count; fi++)
            fallbackRanks[customFallbackNames[fi]] = fi + 1;
        _lastFallbackRanks = fallbackRanks;

        var autoDelay = st.AutoNow != null ? _ctrl.Api.GetCachedDelay(st.AutoNow) : null;
        var smartDelay = st.SmartNow != null ? _ctrl.Api.GetCachedDelay(st.SmartNow) : null;
        var fallbackDelay = st.FallbackNow != null ? _ctrl.Api.GetCachedDelay(st.FallbackNow) : null;
        var fbCustomKey = string.Join(',', customFallbackNames);
        var hasNodes = allNodes.Count > 0;
        var strategyKey = $"{lang}|{UiKit.IsDarkTheme}|{UiKit.IsHighContrast}|{hasNodes}|{st.Selected}|{st.AutoNow}:{autoDelay}|{st.SmartNow}:{smartDelay}|{st.FallbackNow}:{fallbackDelay}|{fbCustomKey}";
        if (_strategySlots == null || strategyKey != _lastStrategyKey)
        {
            _lastStrategyKey = strategyKey;
            var fbDescZh = customFallbackNames.Count > 0
                ? $"已编排 {customFallbackNames.Count} 级主备 · 首选：{UiKit.StripLeadingFlagRunes(customFallbackNames[0])}"
                : "主备优先级守卫，故障秒级无缝接管";
            var fbDescEn = customFallbackNames.Count > 0
                ? $"{customFallbackNames.Count}-tier failover · Primary: {UiKit.StripLeadingFlagRunes(customFallbackNames[0])}"
                : "Priority primary-backup guard with instant failover";
            var strategies = new (string RawKey, string Title, string Glyph, Windows.UI.Color Accent, string DescZh, string DescEn, string? Now, int? Delay)[]
            {
                (AppConstants.AutoGroup, "Auto", "\uEC4A", UiKit.StatusGreen, "周期性并发探测，动态优选最低时延", "Periodic concurrent probing for lowest-latency routing", st.AutoNow, autoDelay),
                (AppConstants.SmartGroup, "Smart", "\uE945", UiKit.AccentBlue, "启发式流量学习引擎，毫秒级无感调度", "Heuristic traffic-learning engine with seamless dispatch", st.SmartNow, smartDelay),
                (AppConstants.FallbackGroup, "Fallback", "\uEA18", UiKit.StatusYellow, fbDescZh, fbDescEn, st.FallbackNow, fallbackDelay)
            };

            if (_strategySlots == null)
            {
                _strategyGrid.Children.Clear();
                _strategySlots = new StrategyCardSlot[strategies.Length];
                _strategyElements = new FrameworkElement[strategies.Length];
                for (var i = 0; i < strategies.Length; i++)
                {
                    var item = strategies[i];
                    var isFallbackCard = item.RawKey == AppConstants.FallbackGroup;

                    var titleTxt = UiKit.Txt(item.Title, 14, bold: true);
                    var activeBadge = new BadgeSlot { Visibility = Visibility.Collapsed };
                    var headerRow = UiKit.Cols("Auto,1*,Auto", 8, UiKit.MakeIconChip(item.Glyph, item.Accent, 28, 13, 6), titleTxt, activeBadge);
                    if (isFallbackCard) headerRow.Margin = new Thickness(0, 0, 30, 0);

                    var descTxt = UiKit.Txt(size: 12, subtle: true, ellipsis: true);
                    var nowTxt = UiKit.Txt(size: 12, ellipsis: true);
                    var delayBadge = new BadgeSlot { Visibility = Visibility.Collapsed };
                    var nowRow = UiKit.Cols("1*,Auto", 6, nowTxt, delayBadge);

                    var stratBtn = new Button
                    {
                        HorizontalAlignment = HorizontalAlignment.Stretch,
                        HorizontalContentAlignment = HorizontalAlignment.Stretch,
                        VerticalContentAlignment = VerticalAlignment.Stretch,
                        Padding = new Thickness(12, 8, 12, 8),
                        CornerRadius = new CornerRadius(8),
                        BorderThickness = new Thickness(1),
                        Content = UiKit.VStack(4, headerRow, descTxt, nowRow)
                    };
                    AutomationProperties.SetName(stratBtn, item.Title);
                    var targetGroup = item.RawKey;
                    stratBtn.Click += (_, _) => _ = UiKit.RunSafeAsync(_ctrl, async () => { await _ctrl.SelectNodeAsync(targetGroup); await RefreshAsync(forceImmediate: true); });

                    Button? editBtn = null;
                    FontIcon? editIcon = null;
                    FrameworkElement slotElement = stratBtn;
                    if (isFallbackCard)
                    {
                        editBtn = UiKit.MakeIconButton("\uE70F", out var ebIcon, iconSize: 12, boxSize: 28, transparent: true);
                        editIcon = ebIcon;
                        ebIcon.Foreground = UiKit.SubtleTextBrush();
                        editBtn.HorizontalAlignment = HorizontalAlignment.Right;
                        editBtn.VerticalAlignment = VerticalAlignment.Top;
                        editBtn.Margin = new Thickness(0, 8, 8, 0);
                        editBtn.Click += (_, _) => _ = UiKit.RunSafeAsync(_ctrl, async () =>
                        {
                            if (await AppDialogs.ShowFallbackConfigDialogAsync(XamlRoot, _ctrl, _ctrl.Store.CurrentLanguage))
                                await RefreshAsync(forceImmediate: true);
                        });
                        slotElement = new Grid { Children = { stratBtn, editBtn } };
                    }

                    _strategySlots[i] = new StrategyCardSlot(stratBtn, titleTxt, activeBadge, descTxt, nowTxt, delayBadge, editBtn, editIcon);
                    _strategyElements[i] = slotElement;
                    _strategyGrid.Children.Add(slotElement);
                }
                UiKit.ReflowGrid(_strategyGrid, _isCompactWidth, [1.0, 1.0, 1.0], _strategyElements);
            }

            var selectedCardStyle = UiKit.TryGetStyle("SelectedCardButtonStyle");
            for (var i = 0; i < strategies.Length; i++)
            {
                var item = strategies[i];
                var slot = _strategySlots[i];
                var selected = st.Selected == item.RawKey;
                var desc = isEn ? item.DescEn : item.DescZh;
                var cleanNow = item.Now != null ? UiKit.StripLeadingFlagRunes(item.Now) : "-";

                slot.TitleTxt.Foreground = UiKit.PrimaryTextBrush();
                slot.DescTxt.Text = desc;
                slot.DescTxt.Foreground = UiKit.SubtleTextBrush();
                slot.NowTxt.Text = $"{(isEn ? "Current: " : "当前：")}{cleanNow}";
                slot.NowTxt.Foreground = UiKit.PrimaryTextBrush();

                if (selected)
                {
                    slot.ActiveBadge.Set(isEn ? "Active" : "使用中", "active");
                    slot.ActiveBadge.SetVisible(true);
                }
                else
                {
                    slot.ActiveBadge.SetVisible(false);
                }

                if (item.Delay.HasValue)
                {
                    slot.DelayBadge.Set($"{item.Delay.Value} ms", item.Delay.Value < 200 ? "pass" : item.Delay.Value < 500 ? "warn" : "fail");
                    slot.DelayBadge.SetVisible(true);
                }
                else
                {
                    slot.DelayBadge.SetVisible(false);
                }

                var targetStyle = selected ? selectedCardStyle : null;
                if (!ReferenceEquals(slot.CardBtn.Style, targetStyle))
                    slot.CardBtn.Style = targetStyle;
                slot.CardBtn.BorderThickness = new Thickness(selected ? 1.5 : 1);
                AutomationProperties.SetHelpText(slot.CardBtn, desc);

                if (slot.EditBtn != null)
                {
                    slot.EditBtn.IsEnabled = hasNodes;
                    if (slot.EditIcon != null) slot.EditIcon.Foreground = UiKit.SubtleTextBrush();
                    var editTip = isEn ? "Configure primary & backup order" : "配置主备节点顺序";
                    ToolTipService.SetToolTip(slot.EditBtn, editTip);
                    AutomationProperties.SetName(slot.EditBtn, editTip);
                }
            }
        }

        // Empty State
        if (allNodes.Count == 0)
        {
            _lastFilteredEntries = [];
            _lastPairsRenderKey = "";
            _lastRegionBarKey = "";
            _boundPairsCount = 0;
            _regionBarCard.Visibility = Visibility.Collapsed;
            _nodesRepeater.ItemsSource = null;
            _nodesRepeater.Visibility = Visibility.Collapsed;
            var emptyBtn = new Button
            {
                Content = isEn ? "Open Node Management" : "前往节点管理",
                Style = UiKit.TryGetStyle("AccentButtonStyle"),
                MinWidth = 120,
                HorizontalAlignment = HorizontalAlignment.Center,
                CornerRadius = new CornerRadius(6)
            };
            emptyBtn.Click += (_, _) => _shell.NavigateToTab("subs");
            var emptyTitle = UiKit.Txt(isEn ? "No nodes available" : "暂无可用节点", 14, semi: true);
            emptyTitle.HorizontalAlignment = HorizontalAlignment.Center;
            var emptySub = UiKit.Txt(isEn ? "Add local nodes or import a remote subscription in Node Management." : "可前往「节点管理」添加本地节点或导入远程订阅。", 12, subtle: true);
            emptySub.HorizontalAlignment = HorizontalAlignment.Center;
            var emptyStack = UiKit.VStack(12, emptyTitle, emptySub, emptyBtn);
            emptyStack.Padding = new Thickness(24);
            emptyStack.HorizontalAlignment = HorizontalAlignment.Center;
            _emptyStateHost.Child = UiKit.MakePanel(emptyStack);
            _emptyStateHost.Visibility = Visibility.Visible;
            return;
        }

        // Official SelectorBar for Region Filtering
        var regSumKey = $"{_cachedEntriesKey}|{lang}";
        if (!string.Equals(regSumKey, _cachedRegionSummariesKey, StringComparison.Ordinal))
        {
            _cachedRegionSummariesKey = regSumKey;
            _cachedRegionSummaries = NodeRegionDetector.SummarizeRegions(allNodes, lang);
        }
        var regionSummaries = _cachedRegionSummaries;
        if (_activeRegionFilter != "ALL" && regionSummaries.All(r => r.Code != _activeRegionFilter))
            _activeRegionFilter = "ALL";

        var regionKey = $"{lang}|{allNodes.Count}|{_activeRegionFilter}|" +
                        string.Join(';', regionSummaries.Select(r => $"{r.Code}:{r.Label}:{r.Count}"));
        if (regionKey != _lastRegionBarKey || _regionSelectorBar.Items.Count == 0)
        {
            _lastRegionBarKey = regionKey;
            _suppressRegionEvent = true;
            _regionSelectorBar.Items.Clear();
            var allItem = new SelectorBarItem
            {
                Text = isEn ? $"All ({allNodes.Count})" : $"全部 ({allNodes.Count})",
                Tag = "ALL",
                FontSize = 14
            };
            _regionSelectorBar.Items.Add(allItem);
            SelectorBarItem selectedRegionItem = allItem;

            foreach (var reg in regionSummaries)
            {
                var rItem = new SelectorBarItem
                {
                    Text = $"{reg.Label} ({reg.Count})",
                    Tag = reg.Code,
                    FontSize = 14
                };
                if (_activeRegionFilter == reg.Code)
                    selectedRegionItem = rItem;
                _regionSelectorBar.Items.Add(rItem);
            }
            _regionSelectorBar.SelectedItem = selectedRegionItem;
            _suppressRegionEvent = false;
        }
        _regionBarCard.Visibility = regionSummaries.Count > 1 ? Visibility.Visible : Visibility.Collapsed;

        _lastStatus = st;
        _lastLang = lang;
        var smartRegions = Dart.Core.Storage.AppStore.NormalizeSmartRegions(settings.SmartRegions);
        var smartKey = smartRegions.Count == 0
            ? _cachedEntriesKey
            : $"{_cachedEntriesKey}|{string.Join(',', smartRegions)}";
        if (smartKey != _cachedSmartMembersKey)
        {
            _cachedSmartMembersKey = smartKey;
            var nextSmart = new HashSet<string>(StringComparer.Ordinal);
            if (smartRegions.Count > 0)
            {
                var allowed = new HashSet<string>(smartRegions, StringComparer.Ordinal);
                for (var i = 0; i < _cachedNodeEntries.Count; i++)
                    if (allowed.Contains(_cachedNodeEntries[i].RegionCode))
                        nextSmart.Add(_cachedNodeEntries[i].Node.Name);
            }
            if (nextSmart.Count == 0)
            {
                for (var i = 0; i < _cachedNodeEntries.Count; i++)
                    nextSmart.Add(_cachedNodeEntries[i].Node.Name);
            }
            _lastSmartMembers = nextSmart;
        }

        ApplyFilterAndSort();
    }

    private void ApplyFilterAndSort()
    {
        if (!_initialized || _cachedNodeEntries.Count == 0) return;
        var isEn = _lastLang == "en";

        var query = _searchBox.Text.Trim();
        if (query == NoResultsEn || query == NoResultsZh)
            query = "";

        var filtered = new List<PrecomputedNodeEntry>(_cachedNodeEntries.Count);
        var filterRegion = _activeRegionFilter != "ALL";
        var hasQuery = !string.IsNullOrEmpty(query);
        for (var i = 0; i < _cachedNodeEntries.Count; i++)
        {
            var e = _cachedNodeEntries[i];
            if (filterRegion && e.RegionCode != _activeRegionFilter) continue;
            if (hasQuery &&
                !e.Node.Name.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                !e.ProtoUpper.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            filtered.Add(e);
        }

        _lastQualities = _ctrl.PeekNodeQualities() ?? new Dictionary<string, SmartNodeQuality>(StringComparer.Ordinal);
        if (_sortMode == "latency")
        {
            filtered.Sort((a, b) =>
            {
                var da = _ctrl.Api.GetCachedDelay(a.Node.Name) ?? (_lastQualities.TryGetValue(a.Node.Name, out var qa) ? qa.DisplayDelay : null);
                var db = _ctrl.Api.GetCachedDelay(b.Node.Name) ?? (_lastQualities.TryGetValue(b.Node.Name, out var qb) ? qb.DisplayDelay : null);
                return (da is > 0 ? da.Value : int.MaxValue).CompareTo(db is > 0 ? db.Value : int.MaxValue);
            });
        }
        else if (_sortMode == "name")
        {
            filtered.Sort(static (a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.CleanName, b.CleanName));
        }

        _lastFilteredEntries = filtered;
        _emptyStateHost.Visibility = filtered.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (filtered.Count == 0)
            _emptyStateHost.Child = UiKit.MakeEmptyPanel(isEn ? "No nodes match the current filter." : "没有匹配当前筛选条件的节点。", center: true);

        _nodesRepeater.Visibility = filtered.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        RebuildNodePairs();
    }

    private async Task RefreshPolicyGroupsPaneAsync(int seq, bool isEn)
    {
        EnsureGroupsPaneBuilt();
        _groupsInfoBar!.Message = isEn
            ? "Policy groups apply in Rule mode only. Expand a group to switch its outbound."
            : "以下策略组仅在「规则」模式下生效，展开即可切换出站节点。";

        var groups = await _ctrl.GetPolicyGroupsViewAsync();
        if (seq != _refreshSeq || !_isActive) return;

        _countBadge.Set(isEn ? $"{groups.Count} groups" : $"{groups.Count} 个策略组", groups.Count > 0 ? "teal" : "neutral");

        _groupsCardsStack.Children.Clear();
        if (groups.Count == 0)
        {
            _groupsCardsStack.Children.Add(UiKit.MakeEmptyPanel(isEn ? "No policy groups in this profile, or built-in rules are enabled." : "当前配置未包含自定义策略组，或已启用内置分流规则。"));
            return;
        }

        var lang = isEn ? "en" : "zh";
        string[] modeLabels = isEn
            ? ["Outbound", "Proxy", "Direct", "Reject"]
            : ["指定出站", "强制代理", "强制直连", "阻断拒绝"];
        string FormatChoiceLabel(string raw) => raw switch
        {
            "direct" => "DIRECT",
            "reject" => "REJECT",
            _ => UiKit.CleanStrategyName(raw, lang)
        };

        foreach (var g in groups)
        {
            var groupName = g.Name;
            var currentOverride = g.OverrideMode;
            var (modeSelector, _, syncModeSelector) = UiKit.CreateSelectorBar(PolicyModeSpecs, g.OverrideMode, (targetMode, idx) =>
            {
                _ = idx;
                if (targetMode == currentOverride) return;
                currentOverride = targetMode;
                _ = UiKit.RunSafeAsync(_ctrl, async () =>
                {
                    await _ctrl.SetPolicyGroupOverrideAsync(groupName, targetMode);
                    await RefreshAsync(forceImmediate: true);
                });
            });
            syncModeSelector(modeLabels, g.OverrideMode);

            var cleanGroupName = UiKit.StripLeadingFlagRunes(g.Name);
            var curSummary = g.OverrideMode switch
            {
                "proxy" => isEn ? "Proxy" : "强制代理",
                "direct" => isEn ? "Direct" : "强制直连",
                "reject" => isEn ? "Reject" : "阻断拒绝",
                _ => UiKit.CleanStrategyName(g.CurrentOutbound, lang)
            };

            var canExpand = g.Selectable && g.OverrideMode == "source" && g.Choices.Count > 0;
            var isExpanded = canExpand && _expandedPolicyGroups.Contains(groupName);

            var titleText = UiKit.Txt(cleanGroupName, 14, semi: true, ellipsis: true);
            var subText = UiKit.Txt($"{g.Type.ToUpperInvariant()} · {curSummary}", 12, subtle: true, ellipsis: true);
            var icon = UiKit.FluentIcon("\uE8AB", 15);
            icon.Foreground = UiKit.SubtleTextBrush();
            icon.VerticalAlignment = VerticalAlignment.Center;
            var textStack = UiKit.VStack(2, titleText, subText);
            textStack.VerticalAlignment = VerticalAlignment.Center;
            var leftInfo = UiKit.Cols("Auto,1*", 12, icon, textStack);

            // IMPORTANT: Never place SelectorBar inside an Expander.Header ToggleButton — WinUI 3 Expander's
            // header ToggleButton steals pointer clicks and prevents switching back from "Outbound" to other modes.
            var headerGrid = UiKit.Cols("1*,Auto,30", 10, null, modeSelector, null);
            headerGrid.MinHeight = 36;
            headerGrid.ColumnDefinitions[0].MinWidth = 140;

            if (canExpand)
            {
                var radios = new RadioButtons
                {
                    MaxColumns = _isCompactWidth ? 1 : 3,
                    Header = isEn ? "Select Outbound Node / Group" : "选择出站节点或子策略组"
                };
                var selectedIdx = -1;
                for (var i = 0; i < g.Choices.Count; i++)
                {
                    var ch = g.Choices[i];
                    radios.Items.Add(new RadioButton { Content = FormatChoiceLabel(ch), Tag = ch });
                    if (string.Equals(ch, g.CurrentOutbound, StringComparison.OrdinalIgnoreCase))
                        selectedIdx = i;
                }

                var suppressRadio = true;
                if (selectedIdx >= 0)
                    radios.SelectedIndex = selectedIdx;
                suppressRadio = false;

                var currentValue = g.CurrentOutbound;
                var groupTypeUpper = g.Type.ToUpperInvariant();
                radios.SelectionChanged += (_, _) =>
                {
                    if (suppressRadio) return;
                    if (radios.SelectedItem is RadioButton { Tag: string picked } &&
                        !string.Equals(picked, currentValue, StringComparison.OrdinalIgnoreCase))
                    {
                        currentValue = picked;
                        subText.Text = $"{groupTypeUpper} · {FormatChoiceLabel(picked)}";
                        _ = UiKit.RunSafeAsync(_ctrl, () => _ctrl.SetPolicyGroupOutboundAsync(groupName, picked));
                    }
                };

                var bodyPanel = UiKit.VStack(10, new Border { Height = 1, Background = UiKit.DividerBrush() }, radios);
                bodyPanel.Margin = new Thickness(0, 10, 0, 2);
                bodyPanel.Visibility = isExpanded ? Visibility.Visible : Visibility.Collapsed;

                var chevronBtn = UiKit.MakeIconButton(isExpanded ? "\uE70E" : "\uE70D", out var chevronIcon, iconSize: 12, boxSize: 30, transparent: true);
                chevronIcon.Foreground = UiKit.SubtleTextBrush();

                void ToggleExpand()
                {
                    isExpanded = !isExpanded;
                    if (isExpanded) _expandedPolicyGroups.Add(groupName);
                    else _expandedPolicyGroups.Remove(groupName);
                    bodyPanel.Visibility = isExpanded ? Visibility.Visible : Visibility.Collapsed;
                    chevronIcon.Glyph = isExpanded ? "\uE70E" : "\uE70D";
                }

                var leftToggleBtn = new Button
                {
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Stretch,
                    VerticalAlignment = VerticalAlignment.Center,
                    Padding = new Thickness(0, 2, 4, 2),
                    BorderThickness = new Thickness(0),
                    Background = UiKit.BrushOf(Microsoft.UI.Colors.Transparent),
                    Content = leftInfo
                };
                leftToggleBtn.Click += (_, _) => ToggleExpand();
                Grid.SetColumn(leftToggleBtn, 0);
                headerGrid.Children.Add(leftToggleBtn);

                ToolTipService.SetToolTip(chevronBtn, isEn ? "Expand / collapse outbound list" : "展开或收起出站列表");
                chevronBtn.Click += (_, _) => ToggleExpand();
                Grid.SetColumn(chevronBtn, 2);
                headerGrid.Children.Add(chevronBtn);

                _groupsCardsStack.Children.Add(UiKit.MakePanel(UiKit.VStack(0, headerGrid, bodyPanel), new Thickness(16, 10, 14, 10), 8));
            }
            else
            {
                Grid.SetColumn(leftInfo, 0);
                headerGrid.Children.Add(leftInfo);
                _groupsCardsStack.Children.Add(UiKit.MakePanel(headerGrid, new Thickness(16, 10, 14, 10), 8));
            }
        }
    }

    private sealed record NodePairRow(PrecomputedNodeEntry Left, PrecomputedNodeEntry? Right, bool SingleColumn);

    private sealed class NodePairContextMenu
    {
        private readonly DartController _ctrl;
        private readonly Func<Task> _refreshCallback;

        // Single shared MenuFlyout across all node cards instead of per-card flyout instances
        private readonly MenuFlyout _ctxMenu = new();
        private readonly MenuFlyoutItem _ctxTestItem, _ctxPinItem, _ctxClearItem, _ctxFbPrimaryItem, _ctxFbToggleItem;
        private readonly FontIcon _ctxFbToggleIcon = UiKit.FluentIcon("\uE710", 14);

        private NodeCardSlot? _ctxSnapSlot;
        private ProxyNode? _ctxSnapNode;
        private string _ctxSnapNodeName = "";
        private string _ctxSnapLang = "zh";
        private bool _ctxSnapInFallback;

        public NodePairContextMenu(DartController ctrl, Func<Task> refreshCallback)
        {
            _ctrl = ctrl;
            _refreshCallback = refreshCallback;

            _ctxTestItem = UiKit.MakeBoundMenuItem("\uEC4A", () =>
            {
                var slot = _ctxSnapSlot;
                var targetName = _ctxSnapNodeName;
                if (slot != null && !string.IsNullOrEmpty(targetName))
                    _ = UiKit.RunSafeAsync(_ctrl, () => slot.TriggerTestAsync(targetName));
            });
            _ctxPinItem = UiKit.MakeBoundMenuItem("\uE718", () =>
            {
                var target = _ctxSnapNodeName;
                if (!string.IsNullOrEmpty(target))
                    _ = UiKit.RunSafeAsync(_ctrl, async () => { await _ctrl.SetNodeOverrideAsync(target); await _refreshCallback(); });
            });
            _ctxClearItem = UiKit.MakeBoundMenuItem("\uE77A", () =>
                _ = UiKit.RunSafeAsync(_ctrl, async () => { await _ctrl.ClearNodeOverrideAsync(); await _refreshCallback(); }));
            _ctxFbPrimaryItem = UiKit.MakeBoundMenuItem("\uEA18", () => RunFallbackAction(
                n => _ctrl.SetFallbackPrimaryNodeAsync(n),
                "Set {0} as Fallback Primary (#1)", "已将 {0} 设为 Fallback 主力 (#1)", " 并立即生效。"));
            _ctxFbToggleItem = UiKit.MakeBoundMenuItem(null, () =>
            {
                if (_ctxSnapInFallback)
                    RunFallbackAction(n => _ctrl.RemoveFallbackNodeAsync(n), "Removed {0} from Fallback", "已将 {0} 移出 Fallback 列表");
                else
                    RunFallbackAction(n => _ctrl.AddFallbackBackupNodeAsync(n), "Added {0} to Fallback backups", "已将 {0} 加入 Fallback 备用");
            });
            _ctxFbToggleItem.Icon = _ctxFbToggleIcon;

            foreach (var item in new MenuFlyoutItemBase[]
            {
                _ctxTestItem, new MenuFlyoutSeparator(),
                _ctxPinItem, _ctxClearItem, new MenuFlyoutSeparator(),
                _ctxFbPrimaryItem, _ctxFbToggleItem
            })
            {
                _ctxMenu.Items.Add(item);
            }
        }

        private void RunFallbackAction(Func<ProxyNode, Task<bool>> action, string enFmt, string zhFmt, string zhLiveSuffix = "并立即生效。")
        {
            var target = _ctxSnapNode;
            if (target == null) return;
            var isEn = _ctxSnapLang == "en";
            _ = UiKit.RunSafeAsync(_ctrl, async () =>
            {
                var appliedLive = await action(target);
                var clean = UiKit.StripLeadingFlagRunes(target.Name);
                var msg = isEn
                    ? string.Format(enFmt, clean) + (appliedLive ? " and applied." : ".")
                    : string.Format(zhFmt, clean) + (appliedLive ? zhLiveSuffix : "。");
                _ctrl.RaiseToast(msg, false);
                await _refreshCallback();
            });
        }

        public void Show(NodeCardSlot slot, FrameworkElement target, ContextRequestedEventArgs args)
        {
            if (slot.BoundNode == null || string.IsNullOrEmpty(slot.BoundNodeName)) return;

            var lang = slot.BoundLang;
            var isEn = lang == "en";
            var isSupported = slot.BoundIsSupported;
            var hasFbRank = slot.BoundInFallback;
            var fbRank = slot.BoundFbRank;
            var canConfigureFallback = isSupported && !slot.BoundIsInfoNode;

            _ctxSnapSlot = slot;
            _ctxSnapNode = slot.BoundNode;
            _ctxSnapNodeName = slot.BoundNodeName;
            _ctxSnapLang = lang;
            _ctxSnapInFallback = hasFbRank;

            _ctxTestItem.Text = I18n.T("nodes.test", lang);
            _ctxTestItem.IsEnabled = isSupported && !slot.IsPinging;
            _ctxPinItem.Text = I18n.T("nodes.forcePin", lang);
            _ctxPinItem.IsEnabled = isSupported;
            _ctxClearItem.Text = I18n.T("nodes.clearPin", lang);
            _ctxClearItem.Visibility = slot.BoundHasNodeOverride ? Visibility.Visible : Visibility.Collapsed;
            _ctxFbPrimaryItem.Text = isEn ? "Set as Fallback Primary (#1)" : "设为 Fallback 主力 (#1)";
            _ctxFbPrimaryItem.IsEnabled = canConfigureFallback && (!hasFbRank || fbRank != 1);
            _ctxFbToggleItem.Text = hasFbRank
                ? (isEn ? "Remove from Fallback" : "移出 Fallback 列表")
                : (isEn ? "Add to Fallback Backups" : "加入 Fallback 备用");
            _ctxFbToggleIcon.Glyph = hasFbRank ? "\uE74D" : "\uE710";
            _ctxFbToggleItem.IsEnabled = canConfigureFallback;

            UiKit.ShowContextFlyoutAt(_ctxMenu, target, args);
        }
    }

    private sealed partial class NodePairRowControl : Grid
    {
        private readonly NodeCardSlot _leftSlot;
        private readonly NodeCardSlot _rightSlot;
        private readonly ColumnDefinition _rightColDef;

        public NodePairRowControl(
            DartController ctrl,
            Func<Task> refreshCallback,
            Action<NodeCardSlot, FrameworkElement, ContextRequestedEventArgs> onContextRequested)
        {
            _leftSlot = new NodeCardSlot(ctrl, refreshCallback, onContextRequested);
            _rightSlot = new NodeCardSlot(ctrl, refreshCallback, onContextRequested);
            UiKit.InitCols(this, "1*,1*", 8, _leftSlot.Container, _rightSlot.Container);
            _rightColDef = ColumnDefinitions[1];
        }

        public void Bind(
            NodePairRow pair,
            CoreRuntimeStatus st,
            Dictionary<string, SmartNodeQuality> qualities,
            HashSet<string> smartMembers,
            Dictionary<string, int> fallbackRanks,
            string lang)
        {
            _rightColDef.Width = pair.SingleColumn
                ? new GridLength(0)
                : new GridLength(1, GridUnitType.Star);
            ColumnSpacing = pair.SingleColumn ? 0 : 8;

            _leftSlot.Bind(pair.Left, st, qualities, smartMembers, fallbackRanks, lang);
            if (!pair.SingleColumn && pair.Right != null)
            {
                _rightSlot.Container.Visibility = Visibility.Visible;
                _rightSlot.Bind(pair.Right, st, qualities, smartMembers, fallbackRanks, lang);
            }
            else
            {
                _rightSlot.Clear();
                _rightSlot.Container.Visibility = Visibility.Collapsed;
            }
        }

        public void ClearBinding()
        {
            _leftSlot.Clear();
            _rightSlot.Clear();
        }
    }

    private sealed class NodeCardSlot
    {
        private readonly DartController _ctrl;
        private readonly Func<Task> _refreshCallback;

        private readonly Button _selectBtn = new()
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(10, 6, 8, 6),
            CornerRadius = new CornerRadius(6, 0, 0, 6),
            BorderThickness = new Thickness(1, 1, 0, 1)
        };

        private readonly Button _pingBtn = new()
        {
            MinWidth = 60,
            VerticalAlignment = VerticalAlignment.Stretch,
            Padding = new Thickness(8, 0, 8, 0),
            CornerRadius = new CornerRadius(0, 6, 6, 0)
        };
        private ProgressRing? _pingRing;
        private readonly TextBlock _pingText = new()
        {
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };

        private readonly BadgeSlot _regionBadge = new();
        private readonly TextBlock _nameText = new()
        {
            FontWeight = FontWeights.SemiBold,
            FontSize = 13,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        };
        private readonly StackPanel _winnerBadgesRow = new() { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        private readonly List<BadgeSlot> _winnerSlots = [];
        private readonly BadgeSlot _protoBadge = new();
        private readonly TextBlock _metaText = UiKit.Txt(size: 11.5, subtle: true, ellipsis: true);
        private readonly BadgeSlot _qualityBadge = new() { Visibility = Visibility.Collapsed };

        private ProxyNode? _boundNode;
        private string _boundNodeName = "";
        private string _boundLang = "zh";
        private bool _boundInFallback;
        private bool _boundIsSupported = true;
        private bool _boundIsInfoNode;
        private int _boundFbRank;
        private bool _boundHasNodeOverride;
        private int _pingSeq;
        private bool _isSelectedStyled;
        private string _lastWinnerBadgesKey = "";
        private string _selectTip = "";
        private string _appliedSelectTip = "";
        private string _pingTip = "";
        private string _appliedPingTip = "";
        private string _appliedSelectA11y = "";
        private string _appliedPingA11y = "";

        internal ProxyNode? BoundNode => _boundNode;
        internal string BoundNodeName => _boundNodeName;
        internal string BoundLang => _boundLang;
        internal bool BoundInFallback => _boundInFallback;
        internal bool BoundIsSupported => _boundIsSupported;
        internal bool BoundIsInfoNode => _boundIsInfoNode;
        internal int BoundFbRank => _boundFbRank;
        internal bool BoundHasNodeOverride => _boundHasNodeOverride;
        internal bool IsPinging => _pingRing?.IsActive == true;

        public Grid Container { get; }

        public NodeCardSlot(
            DartController ctrl,
            Func<Task> refreshCallback,
            Action<NodeCardSlot, FrameworkElement, ContextRequestedEventArgs> onContextRequested)
        {
            _ctrl = ctrl;
            _refreshCallback = refreshCallback;

            var topRow = UiKit.Cols("Auto,1*,Auto", 6, _regionBadge, _nameText, _winnerBadgesRow);
            var botRow = UiKit.HStack(6, _protoBadge, _metaText, _qualityBadge);

            _selectBtn.Content = UiKit.VStack(3, topRow, botRow);
            _selectBtn.PointerEntered += (_, _) => ApplyLazyTip(_selectBtn, _selectTip, ref _appliedSelectTip);
            _selectBtn.Click += (_, _) =>
            {
                var nodeName = _boundNodeName;
                if (!string.IsNullOrEmpty(nodeName))
                    _ = UiKit.RunSafeAsync(_ctrl, async () => { await _ctrl.SelectNodeAsync(nodeName); await _refreshCallback(); });
            };

            _pingBtn.Content = _pingText;
            _pingBtn.PointerEntered += (_, _) => ApplyLazyTip(_pingBtn, _pingTip, ref _appliedPingTip);
            _pingBtn.Click += (_, _) => _ = UiKit.RunSafeAsync(_ctrl, () => TestSingleNodeAsync(_boundNodeName));

            Container = UiKit.Cols("1*,Auto", 0, _selectBtn, _pingBtn);
            Container.ContextRequested += (_, e) => onContextRequested(this, Container, e);
        }

        private static void ApplyLazyTip(FrameworkElement target, string desired, ref string applied)
        {
            if (string.Equals(applied, desired, StringComparison.Ordinal)) return;
            applied = desired;
            ToolTipService.SetToolTip(target, string.IsNullOrEmpty(desired) ? null : desired);
        }

        private ProgressRing EnsurePingRing()
        {
            if (_pingRing != null) return _pingRing;
            _pingRing = new ProgressRing { Width = 12, Height = 12, IsActive = false, Visibility = Visibility.Collapsed };
            _pingBtn.Content = null;
            var stack = UiKit.HStack(4, _pingRing, _pingText);
            stack.HorizontalAlignment = HorizontalAlignment.Center;
            _pingBtn.Content = stack;
            return _pingRing;
        }

        private void StopPingRing()
        {
            if (_pingRing == null) return;
            _pingRing.IsActive = false;
            _pingRing.Visibility = Visibility.Collapsed;
        }

        private void SetWinnerSlot(ref int count, string text, string status = "neutral")
        {
            BadgeSlot slot;
            if (count < _winnerSlots.Count)
            {
                slot = _winnerSlots[count];
            }
            else
            {
                slot = new BadgeSlot();
                _winnerSlots.Add(slot);
                _winnerBadgesRow.Children.Add(slot);
            }
            slot.Set(text, status);
            slot.SetVisible(true);
            count++;
        }

        internal Task TriggerTestAsync(string nodeName) => TestSingleNodeAsync(nodeName);

        private async Task TestSingleNodeAsync(string nodeName)
        {
            if (string.IsNullOrEmpty(nodeName)) return;
            var isEn = _boundLang == "en";
            if (!_ctrl.Core.IsRunning)
            {
                _ctrl.RaiseToast(isEn ? "Start the core before testing latency." : "请先启动内核后再执行延迟测试。", true);
                return;
            }
            var seq = ++_pingSeq;
            var matchesSlot = _boundNodeName == nodeName;
            if (matchesSlot)
            {
                var ring = EnsurePingRing();
                _pingBtn.IsEnabled = false;
                ring.Visibility = Visibility.Visible;
                ring.IsActive = true;
            }
            try
            {
                var (p, s) = await _ctrl.Api.TestNodeDelayDualAsync(nodeName, _ctrl.Store.GetSettings().TestUrl, force: true);
                _ctrl.Smart.RecordSweep([new Dart.Core.Smart.SmartProbeSample(nodeName, p, s, IsFresh: true)]);
                if (seq == _pingSeq && _boundNodeName == nodeName)
                    ApplyDelayVisuals(p ?? s);
            }
            finally
            {
                if (seq == _pingSeq)
                {
                    StopPingRing();
                    _pingBtn.IsEnabled = _boundIsSupported;
                }
            }
        }

        private void ApplyDelayVisuals(int? delay)
        {
            if (delay.HasValue)
            {
                _pingText.Text = $"{delay.Value} ms";
                _pingText.Foreground = UiKit.BrushOf(UiKit.DelayColor(delay));
            }
            else
            {
                _pingText.Text = I18n.T("nodes.test", _boundLang);
                _pingText.Foreground = UiKit.SubtleTextBrush();
            }
        }

        public void Bind(
            PrecomputedNodeEntry entry,
            CoreRuntimeStatus st,
            Dictionary<string, SmartNodeQuality> qualities,
            HashSet<string> smartMembers,
            Dictionary<string, int> fallbackRanks,
            string lang)
        {
            var node = entry.Node;
            if (!string.Equals(_boundNodeName, node.Name, StringComparison.Ordinal))
            {
                _pingSeq++;
                StopPingRing();
                _pingBtn.IsEnabled = true;
            }
            _boundNode = node;
            _boundNodeName = node.Name;
            _boundLang = lang;
            var isEn = lang == "en";
            var isSupported = entry.IsSupported;
            var compatReason = entry.CompatReason;
            var isInfoNode = entry.IsInfoNode;
            var fbRank = 0;
            var hasFbRank = isSupported && fallbackRanks.TryGetValue(node.Name, out fbRank);
            _boundInFallback = hasFbRank;
            _boundIsSupported = isSupported;
            _boundIsInfoNode = isInfoNode;
            _boundFbRank = fbRank;
            _boundHasNodeOverride = st.NodeOverride != null;
            var isSelected = isSupported && st.Selected == node.Name;
            var themeKey = $"{UiKit.IsDarkTheme}|{UiKit.IsHighContrast}";

            if (isSelected != _isSelectedStyled)
            {
                _isSelectedStyled = isSelected;
                if (isSelected) _selectBtn.Style = UiKit.TryGetStyle("SelectedCardButtonStyle");
                else _selectBtn.ClearValue(FrameworkElement.StyleProperty);
            }
            var cleanTitle = entry.CleanName;
            if (!string.Equals(_nameText.Text, cleanTitle, StringComparison.Ordinal))
                _nameText.Text = cleanTitle;
            if (!string.Equals(_appliedSelectA11y, cleanTitle, StringComparison.Ordinal))
            {
                _appliedSelectA11y = cleanTitle;
                AutomationProperties.SetName(_selectBtn, cleanTitle);
            }

            _regionBadge.Set(entry.RegionCode == "ZZ" ? "NET" : entry.RegionCode, isSelected ? "accent" : "neutral");

            var isCustom = !string.IsNullOrEmpty(node.CustomNodeId);
            var isPinned = st.NodeOverride?.Name == node.Name;
            var isAutoWinner = st.AutoNow == node.Name;
            var isSmartWinner = st.SmartNow == node.Name;
            var isFbWinner = !hasFbRank && st.Selected == AppConstants.FallbackGroup && st.FallbackNow == node.Name;
            var isSmartExcluded = st.Selected == AppConstants.SmartGroup && !smartMembers.Contains(node.Name);
            var winnerKey = $"{isCustom}|{isSupported}|{compatReason}|{isEn}|{isPinned}|{isAutoWinner}|{isSmartWinner}|{hasFbRank}:{fbRank}|{isFbWinner}|{isSmartExcluded}|{themeKey}";
            if (!string.Equals(_lastWinnerBadgesKey, winnerKey, StringComparison.Ordinal))
            {
                _lastWinnerBadgesKey = winnerKey;
                var badgeCount = 0;
                if (isCustom)
                    SetWinnerSlot(ref badgeCount, isEn ? "Local" : "本地", "indigo");
                if (!isSupported)
                {
                    SetWinnerSlot(ref badgeCount, isEn ? "Mihomo Only" : "仅 Mihomo", "warn");
                }
                else
                {
                    if (isPinned) SetWinnerSlot(ref badgeCount, "Pin", "accent");
                    if (isAutoWinner) SetWinnerSlot(ref badgeCount, "Auto", "pass");
                    if (isSmartWinner) SetWinnerSlot(ref badgeCount, "Smart", "teal");
                    if (hasFbRank)
                        SetWinnerSlot(
                            ref badgeCount,
                            fbRank == 1 ? (isEn ? "FB #1" : "主力 #1") : (isEn ? $"FB #{fbRank}" : $"备用 #{fbRank}"),
                            fbRank == 1 ? "warn" : "neutral");
                    else if (isFbWinner)
                        SetWinnerSlot(ref badgeCount, "Fallback", "warn");
                    if (isSmartExcluded)
                        SetWinnerSlot(ref badgeCount, isEn ? "Excluded" : "范围外");
                }
                for (var i = badgeCount; i < _winnerSlots.Count; i++)
                    _winnerSlots[i].SetVisible(false);
            }

            if (!isSupported)
            {
                var reasonLabel = CoreConfigBuilder.FormatCompatibilityReason(compatReason, isEn);
                var tip = isEn
                    ? $"Skipped on Fletch ({reasonLabel}) — switch to Mihomo to use"
                    : $"Fletch 暂不支持（{reasonLabel}），切回 Mihomo 后可用";
                _selectTip = tip;
                _pingTip = tip;
            }
            else
            {
                _selectTip = cleanTitle;
            }

            Container.Opacity = isSupported ? 1.0 : 0.62;
            _selectBtn.IsEnabled = isSupported;
            if (_pingRing?.IsActive != true)
                _pingBtn.IsEnabled = isSupported;

            _protoBadge.Set(entry.ProtoUpper, "indigo");
            if (!string.Equals(_metaText.Text, entry.MetaStr, StringComparison.Ordinal))
                _metaText.Text = entry.MetaStr;

            qualities.TryGetValue(node.Name, out var qInfo);
            if (isSupported && qInfo != null && qInfo.Level != "unknown")
            {
                _qualityBadge.Set(I18n.T("quality." + qInfo.Level, lang), qInfo.Level);
                _qualityBadge.SetVisible(true);
            }
            else
            {
                _qualityBadge.SetVisible(false);
            }

            if (isSupported)
            {
                var delay = _ctrl.Api.GetCachedDelay(node.Name) ?? qInfo?.DisplayDelay;
                ApplyDelayVisuals(delay);
                var pingActionLabel = $"{I18n.T("nodes.test", lang)} {cleanTitle}";
                if (!string.Equals(_appliedPingA11y, pingActionLabel, StringComparison.Ordinal))
                {
                    _appliedPingA11y = pingActionLabel;
                    AutomationProperties.SetName(_pingBtn, pingActionLabel);
                }
                _pingTip = pingActionLabel;
            }
            else
            {
                _pingText.Text = isEn ? "Skipped" : "已跳过";
                _pingText.Foreground = UiKit.SubtleTextBrush();
                if (!string.Equals(_appliedPingA11y, cleanTitle, StringComparison.Ordinal))
                {
                    _appliedPingA11y = cleanTitle;
                    AutomationProperties.SetName(_pingBtn, cleanTitle);
                }
            }
        }

        public void Clear()
        {
            _pingSeq++;
            _boundNode = null;
            _boundNodeName = "";
            _boundInFallback = false;
            _boundIsSupported = true;
            _boundIsInfoNode = false;
            _boundFbRank = 0;
            _boundHasNodeOverride = false;
            StopPingRing();
            Container.Opacity = 1.0;
            _selectBtn.IsEnabled = true;
            _pingBtn.IsEnabled = true;
        }
    }
}
