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

    private DartController _ctrl = null!;
    private MainWindow _shell = null!;
    private bool _initialized;

    // Official SelectorBar + Command Controls
    private readonly SelectorBar _viewModeBar = new();
    private readonly SelectorBarItem _tabNodesItem = new() { Tag = "nodes" };
    private readonly SelectorBarItem _tabGroupsItem = new() { Tag = "groups" };
    private bool _suppressViewMode;
    private Action<UIElement, int, bool> _navigateSubTab = null!;

    private readonly BadgeSlot _countBadge = new() { HorizontalAlignment = HorizontalAlignment.Left };
    private readonly StackPanel _nodeToolsCluster = new() { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
    private AutoSuggestBox _searchBox = null!;
    private DropDownButton _sortDropDown = null!;
    private Action<bool, string> _syncSortDropDown = null!;

    private readonly Button _smartRegionsTopBtn = new() { Height = 32, MinHeight = 32, Padding = new Thickness(10, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center, CornerRadius = new CornerRadius(6), AccessKey = "G" };
    private readonly Button _testAllBtn = new() { Height = 32, MinHeight = 32, Padding = new Thickness(12, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center, CornerRadius = new CornerRadius(6), AccessKey = "E" };
    private ProgressRing? _testAllRing;
    private StackPanel _testAllContent = null!;
    private readonly FontIcon _testAllIcon = UiKit.FluentIcon("\uEC4A", 13);
    private readonly TextBlock _testAllText = new() { FontSize = 13, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
    private readonly Button _refreshGroupsBtn = new() { Height = 32, MinHeight = 32, Padding = new Thickness(12, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed, CornerRadius = new CornerRadius(6), AccessKey = "R" };

    private Action<double> _applyCmdBarWidth = null!;
    private StackPanel _rightActionsHost = null!;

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
    private readonly List<FrameworkElement> _strategyButtons = [];
    private StrategyCardSlot[]? _strategySlots;
    private InfoBar? _coreCompatBar;
    private Button? _switchToMihomoBtn;

    private Border _regionBarCard = null!;
    private readonly ScrollViewer _regionScroll = new()
    {
        HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
        HorizontalScrollMode = ScrollMode.Auto,
        VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
        VerticalScrollMode = ScrollMode.Disabled
    };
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
        var wasInitialized = _initialized;
        EnsureBuilt();
        if (e.Parameter is string subTab && !string.IsNullOrWhiteSpace(subTab))
            SetSubTab(subTab);
        if (wasInitialized && ActiveSubTab == "nodes")
            RenderNodesInitialSync();
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        _isActive = false;
        _refreshSeq++;
        _initialEntranceUntilTick = 0;
        _expandPairsTimer?.Stop();
        if (_initialized)
            _pairFactory?.TrimPool();
    }

    public void TrimForBackground()
    {
        _refreshSeq++;
        _initialEntranceUntilTick = 0;
        _expandPairsTimer?.Stop();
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

    public Task RefreshPageAsync(CoreRuntimeStatus? preloadedStatus = null)
    {
        EnsureBuilt();
        return RefreshAsync(preloadedStatus);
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

        _tabNodesItem.FontSize = 14;
        _tabGroupsItem.FontSize = 14;
        _tabNodesItem.Icon = UiKit.FluentIcon("\uE774", 16);
        _tabGroupsItem.Icon = UiKit.FluentIcon("\uE8AB", 16);
        _viewModeBar.Items.Add(_tabNodesItem);
        _viewModeBar.Items.Add(_tabGroupsItem);
        _viewModeBar.SelectedItem = _tabNodesItem;
        _viewModeBar.SelectionChanged += async (_, _) =>
        {
            if (_suppressViewMode) return;
            if (_viewModeBar.SelectedItem is SelectorBarItem { Tag: string sub })
            {
                var idx = _viewModeBar.Items.IndexOf(_viewModeBar.SelectedItem);
                _initialEntranceUntilTick = 0;
                _expandPairsTimer?.Stop();
                ActiveSubTab = sub;
                if (sub == "groups") EnsureGroupsPaneBuilt();
                SyncSubTabToolbar();
                _navigateSubTab(sub == "groups" ? _groupsPane : _nodesPane, idx, false);
                try { await RefreshAsync(); }
                catch (Exception ex) { _ctrl.RaiseToast(ex.Message, true); }
            }
        };

        // Official AutoSuggestBox 3-event handling per windows-apps-develop.pdf pp. 3592-3595
        // Pure in-memory filter/sort avoids firing 4 HTTP API requests per keystroke
        _searchBox = UiKit.CreateSearchBox(I18n.T("nodes.searchPlaceholder", initLang), 168);
        _searchBox.TextChanged += (sender, args) =>
        {
            _initialEntranceUntilTick = 0;
            _expandPairsTimer?.Stop();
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
            _initialEntranceUntilTick = 0;
            _expandPairsTimer?.Stop();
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
                _initialEntranceUntilTick = 0;
                _expandPairsTimer?.Stop();
                _sortMode = m;
                _syncSortDropDown(_lastLang == "en", m);
                ApplyFilterAndSort();
            },
            "\uE8CB",
            "O");

        _smartRegionsTopBtn.Content = UiKit.HStack(6, UiKit.FluentIcon("\uE816", 13), UiKit.Txt("", 12.5));
        _smartRegionsTopBtn.Click += (_, _) => _ = UiKit.RunSafeAsync(_ctrl, async () =>
        {
            await AppDialogs.ShowSmartRegionsDialogAsync(XamlRoot, _ctrl);
            await RefreshAsync();
        });

        _testAllBtn.Style = UiKit.TryGetStyle("AccentButtonStyle");
        _testAllContent = UiKit.HStack(6, _testAllIcon, _testAllText);
        _testAllBtn.Content = _testAllContent;
        _testAllBtn.Click += async (_, _) =>
        {
            if (_testAllRing == null)
            {
                _testAllRing = new ProgressRing { Width = 14, Height = 14, IsActive = false, Visibility = Visibility.Collapsed, VerticalAlignment = VerticalAlignment.Center };
                _testAllContent.Children.Insert(0, _testAllRing);
            }
            _testAllBtn.IsEnabled = false;
            _testAllIcon.Visibility = Visibility.Collapsed;
            _testAllRing.Visibility = Visibility.Visible;
            _testAllRing.IsActive = true;
            try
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
                    await RefreshAsync();
            }
            catch (OperationSupersededException) { }
            catch (Exception ex) { _ctrl.RaiseToast(ex.Message, true); }
            finally
            {
                if (_testAllRing != null)
                {
                    _testAllRing.IsActive = false;
                    _testAllRing.Visibility = Visibility.Collapsed;
                }
                _testAllIcon.Visibility = Visibility.Visible;
                _testAllBtn.IsEnabled = true;
            }
        };

        _nodeToolsCluster.Children.Add(_searchBox);
        _nodeToolsCluster.Children.Add(_sortDropDown);
        _nodeToolsCluster.Children.Add(_smartRegionsTopBtn);
        _nodeToolsCluster.Children.Add(_testAllBtn);

        _refreshGroupsBtn.Click += (_, _) => _ = UiKit.RunSafeAsync(_ctrl, () => RefreshAsync());

        _rightActionsHost = UiKit.HStack(6, _nodeToolsCluster, _refreshGroupsBtn);
        var (topCmdBar, applyCmdBarWidth) = UiKit.CreateReflowCommandHeader(_viewModeBar, _countBadge, _rightActionsHost, 700);
        _applyCmdBarWidth = applyCmdBarWidth;

        _regionSelectorBar.SelectionChanged += (_, _) =>
        {
            if (_suppressRegionEvent) return;
            if (_regionSelectorBar.SelectedItem is SelectorBarItem { Tag: string regCode })
            {
                _initialEntranceUntilTick = 0;
                _expandPairsTimer?.Stop();
                _activeRegionFilter = regCode;
                ApplyFilterAndSort();
            }
        };
        _regionScroll.Content = _regionSelectorBar;
        _regionBarCard = UiKit.MakePanel(_regionScroll, new Thickness(6, 0, 6, 0), 8);

        _pairFactory = new PooledElementFactory(
            () => new NodePairRowControl(
                _ctrl,
                () => RefreshAsync(),
                (slot, target, args) => (_ctxMenu ??= new NodePairContextMenu(_ctrl, () => RefreshAsync())).Show(slot, target, args)),
            el => ((NodePairRowControl)el).ClearBinding(),
            maxPool: 16);
        _nodesRepeater = new ItemsRepeater
        {
            Layout = new StackLayout { Spacing = 6 },
            ItemTemplate = _pairFactory,
            HorizontalCacheLength = 0,
            VerticalCacheLength = 0.5
        };
        _nodesRepeater.ElementPrepared += OnRepeaterElementPrepared;
        _nodesRepeater.ElementClearing += OnRepeaterElementClearing;

        _nodesPane.Children.Add(_strategyGrid);
        _nodesPane.Children.Add(_regionBarCard);
        _nodesPane.Children.Add(_emptyStateHost);
        _nodesPane.Children.Add(_nodesRepeater);

        var (subTabFrame, navSubTab) = UiKit.CreateSubTabFrame(_nodesPane, 0);
        _navigateSubTab = navSubTab;

        var root = new StackPanel { Spacing = 8 };
        root.Children.Add(UiKit.MakePanel(topCmdBar, new Thickness(10, 4, 10, 4)));
        root.Children.Add(subTabFrame);
        Content = root;

        if (!_scrollHooked)
        {
            _scrollHooked = true;
            _shell.HostScrollViewer.ViewChanged += OnHostScrollViewChanged;
        }
        if (UiKit.AreAnimationsEnabled())
            _initialEntranceUntilTick = Environment.TickCount64 + 280;

        ApplyResponsiveLayout(ActualWidth > 0 ? ActualWidth : _shell.CurrentContentViewportWidth, force: true);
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
            _expandPairsTimer.Interval = TimeSpan.FromMilliseconds(280);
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
                await RefreshAsync();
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
        _suppressViewMode = true;
        _tabNodesItem.Text = isEn ? "Outbound Nodes" : "出站节点";
        _tabGroupsItem.Text = isEn ? "Policy Groups" : "策略组分流";
        _viewModeBar.SelectedItem = ActiveSubTab == "groups" ? _tabGroupsItem : _tabNodesItem;
        _suppressViewMode = false;
        SyncSubTabToolbar();

        _syncSortDropDown(isEn, _sortMode);
        UiKit.SetA11y(_sortDropDown, isEn ? "Sort nodes" : "节点排序", isEn ? "Sort nodes (Alt+O)" : "节点排序 (Alt+O)");

        if (_smartRegionsTopBtn.Content is StackPanel sp && sp.Children[1] is TextBlock regLbl)
        {
            regLbl.Text = settings.SmartRegions.Count == 0
                ? "Smart"
                : $"Smart ({settings.SmartRegions.Count})";
            var smartTip = settings.SmartRegions.Count == 0
                ? (isEn ? "Configure Smart region scope (Alt+G)" : "配置 Smart 地区范围 (Alt+G)")
                : (isEn ? $"Smart region scope ({settings.SmartRegions.Count} selected) (Alt+G)" : $"Smart 地区范围（已选 {settings.SmartRegions.Count} 个地区） (Alt+G)");
            UiKit.SetA11y(_smartRegionsTopBtn, regLbl.Text, smartTip);
        }

        var searchPh = I18n.T("nodes.searchPlaceholder", lang);
        _searchBox.PlaceholderText = searchPh;
        UiKit.SetA11y(_searchBox, searchPh, $"{searchPh} (Ctrl+F)");

        _testAllText.Text = I18n.T("dash.testAll", lang);
        ToolTipService.SetToolTip(_testAllBtn, $"{_testAllText.Text} (Alt+E)");
        _refreshGroupsBtn.Content = isEn ? "Refresh" : "刷新";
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
        ApplyResponsiveLayout(e.NewSize.Width, force: false);
    }

    private void ApplyResponsiveLayout(double width, bool force)
    {
        _applyCmdBarWidth(width);
        var compact = width < 680;
        if (!force && compact == _isCompactWidth) return;
        _isCompactWidth = compact;

        ReflowStrategyGrid();
        if (_lastFilteredEntries.Count > 0)
            RebuildNodePairs();
    }

    private void ReflowStrategyGrid()
    {
        _strategyGrid.ColumnDefinitions.Clear();
        _strategyGrid.RowDefinitions.Clear();
        if (_isCompactWidth)
        {
            for (var i = 0; i < _strategyButtons.Count; i++)
            {
                _strategyGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                Grid.SetColumn(_strategyButtons[i], 0);
                Grid.SetRow(_strategyButtons[i], i);
            }
        }
        else
        {
            for (var i = 0; i < 3; i++)
                _strategyGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            for (var i = 0; i < _strategyButtons.Count; i++)
            {
                Grid.SetColumn(_strategyButtons[i], i);
                Grid.SetRow(_strategyButtons[i], 0);
            }
        }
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

        var pairs = new List<NodePairRow>(totalPairCount);
        if (_isCompactWidth)
        {
            for (var i = 0; i < _lastFilteredEntries.Count; i++)
                pairs.Add(new NodePairRow(_lastFilteredEntries[i], null, SingleColumn: true));
        }
        else
        {
            for (var i = 0; i < _lastFilteredEntries.Count; i += 2)
                pairs.Add(new NodePairRow(_lastFilteredEntries[i], i + 1 < _lastFilteredEntries.Count ? _lastFilteredEntries[i + 1] : null, SingleColumn: false));
        }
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
            _nodesRepeater.MinHeight = isCapped ? pairs.Count * 58.0 : 0;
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
        _initialEntranceUntilTick = 0;
        _expandPairsTimer?.Stop();
        ActiveSubTab = string.Equals(subTab, "groups", StringComparison.OrdinalIgnoreCase) ? "groups" : "nodes";
        if (!_initialized) return;
        if (ActiveSubTab == "groups") EnsureGroupsPaneBuilt();
        _suppressViewMode = true;
        _viewModeBar.SelectedItem = ActiveSubTab == "groups" ? _tabGroupsItem : _tabNodesItem;
        _suppressViewMode = false;
        SyncSubTabToolbar();
        _navigateSubTab(ActiveSubTab == "groups" ? _groupsPane : _nodesPane, ActiveSubTab == "groups" ? 1 : 0, true);
    }

    private void SyncSubTabToolbar()
    {
        var isGroups = ActiveSubTab == "groups";
        _nodeToolsCluster.Visibility = isGroups ? Visibility.Collapsed : Visibility.Visible;
        _refreshGroupsBtn.Visibility = isGroups ? Visibility.Visible : Visibility.Collapsed;
    }

    public async Task RefreshAsync(CoreRuntimeStatus? preloadedStatus = null)
    {
        if (!_initialized || !_isActive) return;
        var seq = ++_refreshSeq;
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
        RenderNodesBody(st, allNodes, settings);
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
                _strategyButtons.Clear();
                _strategySlots = new StrategyCardSlot[strategies.Length];
                for (var i = 0; i < strategies.Length; i++)
                {
                    var item = strategies[i];
                    var isFallbackCard = item.RawKey == AppConstants.FallbackGroup;

                    var headerRow = new Grid
                    {
                        ColumnSpacing = 8,
                        Margin = isFallbackCard ? new Thickness(0, 0, 30, 0) : new Thickness(0)
                    };
                    headerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                    headerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    headerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                    var chip = UiKit.MakeIconChip(item.Glyph, item.Accent, 28, 13, 6);
                    var titleTxt = new TextBlock
                    {
                        Text = item.Title,
                        FontWeight = FontWeights.Bold,
                        FontSize = 14,
                        Foreground = UiKit.PrimaryTextBrush(),
                        VerticalAlignment = VerticalAlignment.Center
                    };
                    var activeBadge = new BadgeSlot { Visibility = Visibility.Collapsed };
                    Grid.SetColumn(chip, 0);
                    Grid.SetColumn(titleTxt, 1);
                    Grid.SetColumn(activeBadge, 2);
                    headerRow.Children.Add(chip);
                    headerRow.Children.Add(titleTxt);
                    headerRow.Children.Add(activeBadge);

                    var descTxt = new TextBlock
                    {
                        FontSize = 12,
                        Foreground = UiKit.SubtleTextBrush(),
                        TextTrimming = TextTrimming.CharacterEllipsis
                    };

                    var nowRow = new Grid { ColumnSpacing = 6 };
                    nowRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    nowRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                    var nowTxt = new TextBlock
                    {
                        FontSize = 12,
                        Foreground = UiKit.PrimaryTextBrush(),
                        TextTrimming = TextTrimming.CharacterEllipsis,
                        VerticalAlignment = VerticalAlignment.Center
                    };
                    var delayBadge = new BadgeSlot { Visibility = Visibility.Collapsed };
                    Grid.SetColumn(nowTxt, 0);
                    Grid.SetColumn(delayBadge, 1);
                    nowRow.Children.Add(nowTxt);
                    nowRow.Children.Add(delayBadge);

                    var stack = new StackPanel { Spacing = 4, Children = { headerRow, descTxt, nowRow } };
                    var stratBtn = new Button
                    {
                        HorizontalAlignment = HorizontalAlignment.Stretch,
                        HorizontalContentAlignment = HorizontalAlignment.Stretch,
                        VerticalContentAlignment = VerticalAlignment.Stretch,
                        Padding = new Thickness(12, 8, 12, 8),
                        CornerRadius = new CornerRadius(8),
                        BorderThickness = new Thickness(1),
                        Content = stack
                    };
                    AutomationProperties.SetName(stratBtn, item.Title);
                    var targetGroup = item.RawKey;
                    stratBtn.Click += async (_, _) =>
                    {
                        try { await _ctrl.SelectNodeAsync(targetGroup); await RefreshAsync(); }
                        catch (OperationSupersededException) { }
                        catch (Exception ex) { _ctrl.RaiseToast(ex.Message, true); }
                    };

                    Button? editBtn = null;
                    FontIcon? editIcon = null;
                    FrameworkElement slotElement = stratBtn;
                    if (isFallbackCard)
                    {
                        editIcon = UiKit.FluentIcon("\uE70F", 12);
                        editIcon.Foreground = UiKit.SubtleTextBrush();
                        editBtn = new Button
                        {
                            Content = editIcon,
                            Width = 28,
                            Height = 28,
                            Padding = new Thickness(0),
                            CornerRadius = new CornerRadius(6),
                            BorderThickness = new Thickness(0),
                            Background = UiKit.BrushOf(Microsoft.UI.Colors.Transparent),
                            HorizontalAlignment = HorizontalAlignment.Right,
                            VerticalAlignment = VerticalAlignment.Top,
                            Margin = new Thickness(0, 8, 8, 0)
                        };
                        editBtn.Click += async (_, _) =>
                        {
                            try
                            {
                                var changed = await AppDialogs.ShowFallbackConfigDialogAsync(XamlRoot, _ctrl, _ctrl.Store.CurrentLanguage);
                                if (changed) await RefreshAsync();
                            }
                            catch (OperationSupersededException) { }
                            catch (Exception ex) { _ctrl.RaiseToast(ex.Message, true); }
                        };

                        var hostGrid = new Grid();
                        hostGrid.Children.Add(stratBtn);
                        hostGrid.Children.Add(editBtn);
                        slotElement = hostGrid;
                    }

                    _strategySlots[i] = new StrategyCardSlot(stratBtn, titleTxt, activeBadge, descTxt, nowTxt, delayBadge, editBtn, editIcon);
                    _strategyButtons.Add(slotElement);
                    _strategyGrid.Children.Add(slotElement);
                }
                ReflowStrategyGrid();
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
            var emptyStack = new StackPanel
            {
                Spacing = 12,
                Padding = new Thickness(24),
                HorizontalAlignment = HorizontalAlignment.Center,
                Children =
                {
                    new TextBlock { Text = isEn ? "No nodes available" : "暂无可用节点", FontSize = 14, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center, Foreground = UiKit.PrimaryTextBrush() },
                    new TextBlock { Text = isEn ? "Add local nodes or import a remote subscription in Node Management." : "可前往「节点管理」添加本地节点或导入远程订阅。", FontSize = 12, HorizontalAlignment = HorizontalAlignment.Center, Foreground = UiKit.SubtleTextBrush() },
                    emptyBtn
                }
            };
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

        var modes = new (string Key, string Label)[]
        {
            ("source", isEn ? "Outbound" : "指定出站"),
            ("proxy", isEn ? "Proxy" : "强制代理"),
            ("direct", isEn ? "Direct" : "强制直连"),
            ("reject", isEn ? "Reject" : "阻断拒绝")
        };

        foreach (var g in groups)
        {
            var modeSelector = new SelectorBar();
            SelectorBarItem? initialSelected = null;
            foreach (var (mKey, mLbl) in modes)
            {
                var sItem = new SelectorBarItem { Text = mLbl, Tag = mKey, FontSize = 14 };
                if (g.OverrideMode == mKey) initialSelected = sItem;
                modeSelector.Items.Add(sItem);
            }
            if (initialSelected != null) modeSelector.SelectedItem = initialSelected;

            var groupName = g.Name;
            var currentOverride = g.OverrideMode;
            modeSelector.SelectionChanged += async (_, _) =>
            {
                if (modeSelector.SelectedItem is SelectorBarItem { Tag: string targetMode } && targetMode != currentOverride)
                {
                    currentOverride = targetMode;
                    try
                    {
                        await _ctrl.SetPolicyGroupOverrideAsync(groupName, targetMode);
                        await RefreshAsync();
                    }
                    catch (OperationSupersededException) { }
                    catch (Exception ex) { _ctrl.RaiseToast(ex.Message, true); }
                }
            };

            var cleanGroupName = UiKit.StripLeadingFlagRunes(g.Name);
            var curSummary = g.OverrideMode switch
            {
                "proxy" => isEn ? "Proxy" : "强制代理",
                "direct" => isEn ? "Direct" : "强制直连",
                "reject" => isEn ? "Reject" : "阻断拒绝",
                _ => UiKit.CleanStrategyName(g.CurrentOutbound, isEn ? "en" : "zh")
            };

            var canExpand = g.Selectable && g.OverrideMode == "source" && g.Choices.Count > 0;
            var isExpanded = canExpand && _expandedPolicyGroups.Contains(groupName);

            var titleText = new TextBlock
            {
                Text = cleanGroupName,
                FontSize = 14,
                FontWeight = FontWeights.SemiBold,
                Foreground = UiKit.PrimaryTextBrush(),
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            var subText = new TextBlock
            {
                Text = $"{g.Type.ToUpperInvariant()} · {curSummary}",
                FontSize = 12,
                Foreground = UiKit.SubtleTextBrush(),
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            var icon = UiKit.FluentIcon("\uE8AB", 15);
            icon.Foreground = UiKit.SubtleTextBrush();
            icon.VerticalAlignment = VerticalAlignment.Center;
            var leftInfo = new Grid { ColumnSpacing = 12 };
            leftInfo.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            leftInfo.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var textStack = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center, Children = { titleText, subText } };
            Grid.SetColumn(icon, 0);
            Grid.SetColumn(textStack, 1);
            leftInfo.Children.Add(icon);
            leftInfo.Children.Add(textStack);

            // IMPORTANT: Never place SelectorBar inside an Expander.Header ToggleButton — WinUI 3 Expander's
            // header ToggleButton steals pointer clicks and prevents switching back from "Outbound" to other modes.
            var headerGrid = new Grid { ColumnSpacing = 10, MinHeight = 36 };
            headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 140 });
            headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(30) });

            modeSelector.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(modeSelector, 1);
            headerGrid.Children.Add(modeSelector);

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
                    var display = ch switch
                    {
                        "direct" => "DIRECT",
                        "reject" => "REJECT",
                        _ => UiKit.CleanStrategyName(ch, isEn ? "en" : "zh")
                    };
                    radios.Items.Add(new RadioButton { Content = display, Tag = ch });
                    if (string.Equals(ch, g.CurrentOutbound, StringComparison.OrdinalIgnoreCase))
                        selectedIdx = i;
                }

                var suppressRadio = true;
                if (selectedIdx >= 0)
                    radios.SelectedIndex = selectedIdx;
                suppressRadio = false;

                var currentValue = g.CurrentOutbound;
                var groupTypeUpper = g.Type.ToUpperInvariant();
                radios.SelectionChanged += async (_, _) =>
                {
                    if (suppressRadio) return;
                    if (radios.SelectedItem is RadioButton { Tag: string picked } &&
                        !string.Equals(picked, currentValue, StringComparison.OrdinalIgnoreCase))
                    {
                        currentValue = picked;
                        var nextLabel = picked switch
                        {
                            "direct" => "DIRECT",
                            "reject" => "REJECT",
                            _ => UiKit.CleanStrategyName(picked, isEn ? "en" : "zh")
                        };
                        subText.Text = $"{groupTypeUpper} · {nextLabel}";
                        try { await _ctrl.SetPolicyGroupOutboundAsync(groupName, picked); }
                        catch (OperationSupersededException) { }
                        catch (Exception ex) { _ctrl.RaiseToast(ex.Message, true); }
                    }
                };

                var bodyPanel = new StackPanel
                {
                    Spacing = 10,
                    Margin = new Thickness(0, 10, 0, 2),
                    Visibility = isExpanded ? Visibility.Visible : Visibility.Collapsed,
                    Children =
                    {
                        new Border { Height = 1, Background = UiKit.DividerBrush() },
                        radios
                    }
                };

                var chevronIcon = UiKit.FluentIcon(isExpanded ? "\uE70E" : "\uE70D", 12);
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

                var chevronBtn = new Button
                {
                    Content = chevronIcon,
                    Width = 30,
                    Height = 30,
                    Padding = new Thickness(0),
                    CornerRadius = new CornerRadius(6),
                    BorderThickness = new Thickness(0),
                    Background = UiKit.BrushOf(Microsoft.UI.Colors.Transparent),
                    VerticalAlignment = VerticalAlignment.Center
                };
                ToolTipService.SetToolTip(chevronBtn, isEn ? "Expand / collapse outbound list" : "展开或收起出站列表");
                chevronBtn.Click += (_, _) => ToggleExpand();
                Grid.SetColumn(chevronBtn, 2);
                headerGrid.Children.Add(chevronBtn);

                var cardStack = new StackPanel { Children = { headerGrid, bodyPanel } };
                _groupsCardsStack.Children.Add(UiKit.MakePanel(cardStack, new Thickness(16, 10, 14, 10), 8));
            }
            else
            {
                Grid.SetColumn(leftInfo, 0);
                headerGrid.Children.Add(leftInfo);
                _groupsCardsStack.Children.Add(UiKit.MakePanel(headerGrid, new Thickness(16, 10, 14, 10), 8));
            }
        }
    }

    private void OnRepeaterElementPrepared(ItemsRepeater sender, ItemsRepeaterElementPreparedEventArgs args)
    {
        if (args.Element is NodePairRowControl row && args.Index >= 0 && args.Index < _currentPairs.Count)
            row.Bind(_currentPairs[args.Index], _lastStatus, _lastQualities, _lastSmartMembers, _lastFallbackRanks, _lastLang);
    }

    private static void OnRepeaterElementClearing(ItemsRepeater sender, ItemsRepeaterElementClearingEventArgs args)
    {
        if (args.Element is NodePairRowControl row)
            row.ClearBinding();
    }

    private sealed record NodePairRow(PrecomputedNodeEntry Left, PrecomputedNodeEntry? Right, bool SingleColumn);

    private sealed class NodePairContextMenu
    {
        private readonly DartController _ctrl;
        private readonly Func<Task> _refreshCallback;

        // Single shared MenuFlyout across all node cards instead of per-card flyout instances
        private readonly MenuFlyout _ctxMenu = new();
        private readonly MenuFlyoutItem _ctxTestItem = new() { Icon = UiKit.FluentIcon("\uEC4A", 14) };
        private readonly MenuFlyoutItem _ctxPinItem = new() { Icon = UiKit.FluentIcon("\uE718", 14) };
        private readonly MenuFlyoutItem _ctxClearItem = new() { Icon = UiKit.FluentIcon("\uE77A", 14) };
        private readonly MenuFlyoutItem _ctxFbPrimaryItem = new() { Icon = UiKit.FluentIcon("\uEA18", 14) };
        private readonly FontIcon _ctxFbToggleIcon = UiKit.FluentIcon("\uE710", 14);
        private readonly MenuFlyoutItem _ctxFbToggleItem;

        private NodeCardSlot? _ctxSnapSlot;
        private ProxyNode? _ctxSnapNode;
        private string _ctxSnapNodeName = "";
        private string _ctxSnapLang = "zh";
        private bool _ctxSnapInFallback;

        public NodePairContextMenu(DartController ctrl, Func<Task> refreshCallback)
        {
            _ctrl = ctrl;
            _refreshCallback = refreshCallback;
            _ctxFbToggleItem = new MenuFlyoutItem { Icon = _ctxFbToggleIcon };

            _ctxTestItem.Click += (_, _) =>
            {
                var slot = _ctxSnapSlot;
                var targetName = _ctxSnapNodeName;
                if (slot != null && !string.IsNullOrEmpty(targetName))
                    _ = UiKit.RunSafeAsync(_ctrl, () => slot.TriggerTestAsync(targetName));
            };
            _ctxPinItem.Click += (_, _) =>
            {
                var target = _ctxSnapNodeName;
                if (!string.IsNullOrEmpty(target))
                    _ = UiKit.RunSafeAsync(_ctrl, async () => { await _ctrl.SetNodeOverrideAsync(target); await _refreshCallback(); });
            };
            _ctxClearItem.Click += (_, _) =>
                _ = UiKit.RunSafeAsync(_ctrl, async () => { await _ctrl.ClearNodeOverrideAsync(); await _refreshCallback(); });
            _ctxFbPrimaryItem.Click += (_, _) =>
            {
                var target = _ctxSnapNode;
                if (target == null) return;
                _ = UiKit.RunSafeAsync(_ctrl, async () =>
                {
                    var isEn = _ctxSnapLang == "en";
                    var appliedLive = await _ctrl.SetFallbackPrimaryNodeAsync(target);
                    var clean = UiKit.StripLeadingFlagRunes(target.Name);
                    _ctrl.RaiseToast(
                        appliedLive
                            ? (isEn ? $"Set {clean} as Fallback Primary (#1) and applied." : $"已将 {clean} 设为 Fallback 主力 (#1) 并立即生效。")
                            : (isEn ? $"Set {clean} as Fallback Primary (#1)." : $"已将 {clean} 设为 Fallback 主力 (#1)。"),
                        false);
                    await _refreshCallback();
                });
            };
            _ctxFbToggleItem.Click += (_, _) =>
            {
                var target = _ctxSnapNode;
                if (target == null) return;
                _ = UiKit.RunSafeAsync(_ctrl, async () =>
                {
                    var isEn = _ctxSnapLang == "en";
                    var clean = UiKit.StripLeadingFlagRunes(target.Name);
                    if (_ctxSnapInFallback)
                    {
                        var appliedLive = await _ctrl.RemoveFallbackNodeAsync(target);
                        _ctrl.RaiseToast(
                            appliedLive
                                ? (isEn ? $"Removed {clean} from Fallback and applied." : $"已将 {clean} 移出 Fallback 列表并立即生效。")
                                : (isEn ? $"Removed {clean} from Fallback." : $"已将 {clean} 移出 Fallback 列表。"),
                            false);
                    }
                    else
                    {
                        var appliedLive = await _ctrl.AddFallbackBackupNodeAsync(target);
                        _ctrl.RaiseToast(
                            appliedLive
                                ? (isEn ? $"Added {clean} to Fallback backups and applied." : $"已将 {clean} 加入 Fallback 备用并立即生效。")
                                : (isEn ? $"Added {clean} to Fallback backups." : $"已将 {clean} 加入 Fallback 备用。"),
                            false);
                    }
                    await _refreshCallback();
                });
            };

            _ctxMenu.Items.Add(_ctxTestItem);
            _ctxMenu.Items.Add(new MenuFlyoutSeparator());
            _ctxMenu.Items.Add(_ctxPinItem);
            _ctxMenu.Items.Add(_ctxClearItem);
            _ctxMenu.Items.Add(new MenuFlyoutSeparator());
            _ctxMenu.Items.Add(_ctxFbPrimaryItem);
            _ctxMenu.Items.Add(_ctxFbToggleItem);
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

            if (args.TryGetPosition(target, out var pt))
                _ctxMenu.ShowAt(target, pt);
            else
                _ctxMenu.ShowAt(target);
            args.Handled = true;
        }
    }

    private sealed partial class NodePairRowControl : Grid
    {
        private readonly NodeCardSlot _leftSlot;
        private readonly NodeCardSlot _rightSlot;
        private readonly ColumnDefinition _rightColDef = new() { Width = new GridLength(1, GridUnitType.Star) };

        public NodePairRowControl(
            DartController ctrl,
            Func<Task> refreshCallback,
            Action<NodeCardSlot, FrameworkElement, ContextRequestedEventArgs> onContextRequested)
        {
            ColumnSpacing = 8;
            ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            ColumnDefinitions.Add(_rightColDef);

            _leftSlot = new NodeCardSlot(ctrl, refreshCallback, onContextRequested);
            _rightSlot = new NodeCardSlot(ctrl, refreshCallback, onContextRequested);
            SetColumn(_leftSlot.Container, 0);
            SetColumn(_rightSlot.Container, 1);
            Children.Add(_leftSlot.Container);
            Children.Add(_rightSlot.Container);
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
        private StackPanel? _pingStack;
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
        private readonly TextBlock _metaText = new()
        {
            FontSize = 11.5,
            Foreground = UiKit.SubtleTextBrush(),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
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

            var topRow = new Grid { ColumnSpacing = 6 };
            topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetColumn(_regionBadge, 0);
            Grid.SetColumn(_nameText, 1);
            Grid.SetColumn(_winnerBadgesRow, 2);
            topRow.Children.Add(_regionBadge);
            topRow.Children.Add(_nameText);
            topRow.Children.Add(_winnerBadgesRow);

            var botRow = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                Children = { _protoBadge, _metaText, _qualityBadge }
            };

            _selectBtn.Content = new StackPanel { Spacing = 3, Children = { topRow, botRow } };
            _selectBtn.PointerEntered += (_, _) =>
            {
                if (!string.Equals(_appliedSelectTip, _selectTip, StringComparison.Ordinal))
                {
                    _appliedSelectTip = _selectTip;
                    ToolTipService.SetToolTip(_selectBtn, string.IsNullOrEmpty(_selectTip) ? null : _selectTip);
                }
            };
            _selectBtn.Click += async (_, _) =>
            {
                var nodeName = _boundNodeName;
                if (string.IsNullOrEmpty(nodeName)) return;
                try { await _ctrl.SelectNodeAsync(nodeName); await _refreshCallback(); }
                catch (OperationSupersededException) { }
                catch (Exception ex) { _ctrl.RaiseToast(ex.Message, true); }
            };

            _pingBtn.Content = _pingText;
            _pingBtn.PointerEntered += (_, _) =>
            {
                if (!string.Equals(_appliedPingTip, _pingTip, StringComparison.Ordinal))
                {
                    _appliedPingTip = _pingTip;
                    ToolTipService.SetToolTip(_pingBtn, string.IsNullOrEmpty(_pingTip) ? null : _pingTip);
                }
            };
            _pingBtn.Click += async (_, _) =>
            {
                try { await TestSingleNodeAsync(_boundNodeName); }
                catch (Exception ex) { _ctrl.RaiseToast(ex.Message, true); }
            };

            Container = new Grid();
            Container.ContextRequested += (_, e) => onContextRequested(this, Container, e);
            Container.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            Container.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetColumn(_selectBtn, 0);
            Grid.SetColumn(_pingBtn, 1);
            Container.Children.Add(_selectBtn);
            Container.Children.Add(_pingBtn);
        }

        private ProgressRing EnsurePingRing()
        {
            if (_pingRing != null) return _pingRing;
            _pingRing = new ProgressRing { Width = 12, Height = 12, IsActive = false, Visibility = Visibility.Collapsed };
            _pingBtn.Content = null;
            _pingStack = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 4,
                HorizontalAlignment = HorizontalAlignment.Center,
                Children = { _pingRing, _pingText }
            };
            _pingBtn.Content = _pingStack;
            return _pingRing;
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
                    if (_pingRing != null)
                    {
                        _pingRing.IsActive = false;
                        _pingRing.Visibility = Visibility.Collapsed;
                    }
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
                if (_pingRing != null)
                {
                    _pingRing.IsActive = false;
                    _pingRing.Visibility = Visibility.Collapsed;
                }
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
            if (_pingRing != null)
            {
                _pingRing.IsActive = false;
                _pingRing.Visibility = Visibility.Collapsed;
            }
            Container.Opacity = 1.0;
            _selectBtn.IsEnabled = true;
            _pingBtn.IsEnabled = true;
        }
    }
}
