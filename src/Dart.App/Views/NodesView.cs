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
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Navigation;

namespace Dart.App.Views;

public sealed partial class NodesView : Page, IShellPage
{
    private const string NoResultsEn = "No results";
    private const string NoResultsZh = "无匹配节点";

    private DartController _ctrl = null!;
    private MainWindow _shell = null!;
    private bool _initialized;

    // Official SelectorBar + Command Controls
    private readonly SelectorBar _viewModeBar = new();
    private readonly SelectorBarItem _tabNodesItem = new() { Tag = "nodes" };
    private readonly SelectorBarItem _tabGroupsItem = new() { Tag = "groups" };
    private bool _suppressViewMode;

    private readonly Border _countBadgeHost = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly StackPanel _nodeToolsCluster = new() { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
    private AutoSuggestBox _searchBox = null!;
    private readonly DropDownButton _sortDropDown = new() { Height = 32, MinHeight = 32, CornerRadius = new CornerRadius(6), Padding = new Thickness(12, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center, AccessKey = "O" };
    private readonly TextBlock _sortLabel = new() { FontSize = 13, VerticalAlignment = VerticalAlignment.Center };
    private readonly RadioMenuFlyoutItem _sortDefaultItem = new() { GroupName = "NodeSortGroup", Tag = "default", IsChecked = true };
    private readonly RadioMenuFlyoutItem _sortLatencyItem = new() { GroupName = "NodeSortGroup", Tag = "latency" };
    private readonly RadioMenuFlyoutItem _sortNameItem = new() { GroupName = "NodeSortGroup", Tag = "name" };

    private readonly Button _smartRegionsTopBtn = new() { Height = 32, MinHeight = 32, Padding = new Thickness(12, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center, CornerRadius = new CornerRadius(6), AccessKey = "G" };
    private readonly Button _testAllBtn = new() { Height = 32, MinHeight = 32, Padding = new Thickness(12, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center, CornerRadius = new CornerRadius(6), AccessKey = "E" };
    private readonly ProgressRing _testAllRing = new() { Width = 14, Height = 14, IsActive = false, Visibility = Visibility.Collapsed, VerticalAlignment = VerticalAlignment.Center };
    private readonly FontIcon _testAllIcon = UiKit.FluentIcon("\uEC4A", 13);
    private readonly TextBlock _testAllText = new() { FontSize = 13, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
    private readonly Button _refreshGroupsBtn = new() { Height = 32, MinHeight = 32, Padding = new Thickness(12, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed, CornerRadius = new CornerRadius(6), AccessKey = "R" };

    private Grid _topCmdBar = null!;
    private StackPanel _rightActionsHost = null!;

    // Nodes Sub-Pane
    private readonly StackPanel _nodesPane = new() { Spacing = 8 };
    private readonly Grid _strategyGrid = new() { ColumnSpacing = 8, RowSpacing = 8 };
    private readonly List<FrameworkElement> _strategyButtons = [];
    private readonly InfoBar _coreCompatBar = new() { Severity = InfoBarSeverity.Warning, IsClosable = false, Visibility = Visibility.Collapsed };
    private readonly Button _switchToMihomoBtn = new() { CornerRadius = new CornerRadius(6) };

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
    private NodePairElementFactory _pairFactory = null!;

    // Policy Groups Sub-Pane
    private readonly StackPanel _groupsPane = new() { Spacing = 8, Visibility = Visibility.Collapsed };
    private readonly InfoBar _groupsInfoBar = new() { Severity = InfoBarSeverity.Informational, IsClosable = false, IsOpen = true };
    private readonly StackPanel _groupsCardsStack = new() { Spacing = 6 };

    private string _activeRegionFilter = "ALL";
    private string _sortMode = "default";
    private bool _isCompactWidth;
    private bool _isActive;
    private List<ProxyNode> _cachedAllNodes = [];
    private List<ProxyNode> _lastFilteredNodes = [];
    private List<NodePairRow> _currentPairs = [];
    private CoreRuntimeStatus _lastStatus = new();
    private Dictionary<string, SmartNodeQuality> _lastQualities = new(StringComparer.Ordinal);
    private HashSet<string> _lastSmartMembers = new(StringComparer.Ordinal);
    private Dictionary<string, int> _lastFallbackRanks = new(StringComparer.Ordinal);
    private readonly HashSet<string> _expandedPolicyGroups = new(StringComparer.Ordinal);
    private string _lastLang = "zh";
    private string _lastStrategyKey = "";
    private string _lastRegionBarKey = "";
    private string _lastPairsRenderKey = "";
    private string _lastCountBadgeKey = "";
    private int _boundPairsCount = -1;
    private int _refreshSeq;
    private long _lastTestSweepUiAt;

    public string TabKey => "nodes";
    public string ActiveSubTab { get; private set; } = "nodes";

    public NodesView()
    {
        InitializeComponent();
        SizeChanged += OnNodesSizeChanged;
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        _isActive = true;
        EnsureBuilt();
        if (e.Parameter is string subTab && !string.IsNullOrWhiteSpace(subTab))
            SetSubTab(subTab);
        UiKit.ApplyArmedPageEntrance(Content as UIElement);
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        _isActive = false;
        _refreshSeq++;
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
                ActiveSubTab = sub;
                SyncSubTabVisibility();
                try { await RefreshAsync(); }
                catch (Exception ex) { _ctrl.RaiseToast(ex.Message, true); }
            }
        };

        // Official AutoSuggestBox 3-event handling per windows-apps-develop.pdf pp. 3592-3595
        // Pure in-memory filter/sort avoids firing 4 HTTP API requests per keystroke
        _searchBox = UiKit.CreateSearchBox(I18n.T("nodes.searchPlaceholder", initLang), 208);
        _searchBox.TextChanged += (sender, args) =>
        {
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
            if (args.ChosenSuggestion is string chosen && chosen != NoResultsEn && chosen != NoResultsZh)
                sender.Text = chosen;
            sender.IsSuggestionListOpen = false;
            ApplyFilterAndSort();
        };

        _sortDropDown.Content = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            Children = { UiKit.FluentIcon("\uE8CB", 13), _sortLabel }
        };
        var sortFlyout = new MenuFlyout { Placement = FlyoutPlacementMode.BottomEdgeAlignedRight };
        void OnSortPicked(object s, RoutedEventArgs e)
        {
            if (s is RadioMenuFlyoutItem { Tag: string m })
            {
                _sortMode = m;
                UpdateSortLabel(_lastLang == "en");
                ApplyFilterAndSort();
            }
        }
        _sortDefaultItem.Click += OnSortPicked;
        _sortLatencyItem.Click += OnSortPicked;
        _sortNameItem.Click += OnSortPicked;
        sortFlyout.Items.Add(_sortDefaultItem);
        sortFlyout.Items.Add(_sortLatencyItem);
        sortFlyout.Items.Add(_sortNameItem);
        _sortDropDown.Flyout = sortFlyout;

        _smartRegionsTopBtn.Content = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            Children = { UiKit.FluentIcon("\uE816", 13), new TextBlock { FontSize = 12.5 } }
        };
        _smartRegionsTopBtn.Click += async (_, _) =>
        {
            try
            {
                await AppDialogs.ShowSmartRegionsDialogAsync(XamlRoot, _ctrl);
                await RefreshAsync();
            }
            catch (Exception ex) { _ctrl.RaiseToast(ex.Message, true); }
        };

        _testAllBtn.Style = UiKit.TryGetStyle("AccentButtonStyle");
        _testAllBtn.Content = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            Children = { _testAllRing, _testAllIcon, _testAllText }
        };
        _testAllBtn.Click += async (_, _) =>
        {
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
                _testAllRing.IsActive = false;
                _testAllRing.Visibility = Visibility.Collapsed;
                _testAllIcon.Visibility = Visibility.Visible;
                _testAllBtn.IsEnabled = true;
            }
        };

        _nodeToolsCluster.Children.Add(_searchBox);
        _nodeToolsCluster.Children.Add(_sortDropDown);
        _nodeToolsCluster.Children.Add(_smartRegionsTopBtn);
        _nodeToolsCluster.Children.Add(_testAllBtn);

        _refreshGroupsBtn.Click += async (_, _) =>
        {
            try { await RefreshAsync(); }
            catch (Exception ex) { _ctrl.RaiseToast(ex.Message, true); }
        };

        _rightActionsHost = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Children = { _nodeToolsCluster, _refreshGroupsBtn }
        };

        _topCmdBar = new Grid { ColumnSpacing = 12, RowSpacing = 8 };
        _topCmdBar.Children.Add(_viewModeBar);
        _topCmdBar.Children.Add(_countBadgeHost);
        _topCmdBar.Children.Add(_rightActionsHost);

        _regionSelectorBar.SelectionChanged += (_, _) =>
        {
            if (_suppressRegionEvent) return;
            if (_regionSelectorBar.SelectedItem is SelectorBarItem { Tag: string regCode })
            {
                _activeRegionFilter = regCode;
                ApplyFilterAndSort();
            }
        };
        _regionScroll.Content = _regionSelectorBar;
        _regionBarCard = UiKit.MakePanel(_regionScroll, new Thickness(6, 0, 6, 0), 8);

        _pairFactory = new NodePairElementFactory(_ctrl, async () => await RefreshAsync());
        _nodesRepeater = new ItemsRepeater
        {
            Layout = new StackLayout { Spacing = 6 },
            ItemTemplate = _pairFactory
        };
        _nodesRepeater.ElementPrepared += OnRepeaterElementPrepared;
        _nodesRepeater.ElementClearing += OnRepeaterElementClearing;

        _switchToMihomoBtn.Click += async (_, _) =>
        {
            _switchToMihomoBtn.IsEnabled = false;
            try
            {
                if (_ctrl.Core.ResolveBinaryPathForCore(AppConstants.CoreTypeMihomo) == null)
                {
                    await AppDialogs.ShowCoreManageDialogAsync(XamlRoot, _ctrl);
                }
                else
                {
                    await _ctrl.SwitchCoreTypeAsync(AppConstants.CoreTypeMihomo);
                    var isEnNow = _ctrl.Store.GetSettings().Language == "en";
                    _ctrl.RaiseToast(isEnNow ? "Switched back to Mihomo core." : "已切回 Mihomo 内核。", false);
                }
                if (_isActive)
                    await RefreshAsync();
            }
            catch (OperationSupersededException) { }
            catch (Exception ex) { _ctrl.RaiseToast(ex.Message, true); }
            finally { _switchToMihomoBtn.IsEnabled = true; }
        };
        _coreCompatBar.ActionButton = _switchToMihomoBtn;

        _nodesPane.Children.Add(_strategyGrid);
        _nodesPane.Children.Add(_coreCompatBar);
        _nodesPane.Children.Add(_regionBarCard);
        _nodesPane.Children.Add(_emptyStateHost);
        _nodesPane.Children.Add(_nodesRepeater);

        _groupsPane.Children.Add(_groupsInfoBar);
        _groupsPane.Children.Add(_groupsCardsStack);

        var root = new StackPanel { Spacing = 8 };
        EntranceNavigationTransitionInfo.SetIsTargetElement(root, true);
        root.Children.Add(UiKit.MakePanel(_topCmdBar, new Thickness(10, 4, 10, 4)));
        root.Children.Add(_nodesPane);
        root.Children.Add(_groupsPane);
        Content = root;

        ApplyResponsiveLayout(ActualWidth > 0 ? ActualWidth : 1024, force: true);
        ApplyStaticLabels(_ctrl.Store.GetSettings());
        RenderNodesInitialSync();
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

            var activeSub = _ctrl.Store.GetSubscription(_ctrl.Store.ActiveSubId);
            var initialNodes = activeSub?.Nodes.ToList() ?? [];
            var initialStatus = new CoreRuntimeStatus
            {
                Running = _ctrl.Core.IsRunning,
                CoreType = AppConstants.NormalizeCoreType(settings.CoreType),
                ClashMode = settings.ClashMode,
                Selected = _ctrl.Store.SelectedNode,
                ActiveProfileId = activeSub?.Id,
                ActiveProfileName = activeSub?.Name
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
        var lang = settings.Language;
        var isEn = lang == "en";
        _suppressViewMode = true;
        _tabNodesItem.Text = isEn ? "Outbound Nodes" : "出站节点";
        _tabGroupsItem.Text = isEn ? "Policy Groups" : "策略组分流";
        _viewModeBar.SelectedItem = ActiveSubTab == "groups" ? _tabGroupsItem : _tabNodesItem;
        _suppressViewMode = false;
        SyncSubTabVisibility();

        _sortDefaultItem.Text = isEn ? "Default Order" : "默认顺序";
        _sortLatencyItem.Text = isEn ? "Lowest Latency" : "延迟从低到高";
        _sortNameItem.Text = isEn ? "Name A-Z" : "按名称排序";
        UpdateSortLabel(isEn);
        AutomationProperties.SetName(_sortDropDown, isEn ? "Sort nodes" : "节点排序");
        ToolTipService.SetToolTip(_sortDropDown, isEn ? "Sort nodes (Alt+O)" : "节点排序 (Alt+O)");

        if (_smartRegionsTopBtn.Content is StackPanel sp && sp.Children[1] is TextBlock regLbl)
        {
            regLbl.Text = settings.SmartRegions.Count == 0
                ? (isEn ? "Smart Scope" : "Smart 范围")
                : (isEn ? $"Smart ({settings.SmartRegions.Count})" : $"Smart ({settings.SmartRegions.Count} 地区)");
            AutomationProperties.SetName(_smartRegionsTopBtn, regLbl.Text);
            ToolTipService.SetToolTip(_smartRegionsTopBtn, $"{regLbl.Text} (Alt+G)");
        }

        var searchPh = I18n.T("nodes.searchPlaceholder", lang);
        _searchBox.PlaceholderText = searchPh;
        AutomationProperties.SetName(_searchBox, searchPh);
        ToolTipService.SetToolTip(_searchBox, $"{searchPh} (Ctrl+F)");

        _testAllText.Text = I18n.T("dash.testAll", lang);
        ToolTipService.SetToolTip(_testAllBtn, $"{_testAllText.Text} (Alt+E)");
        _refreshGroupsBtn.Content = isEn ? "Refresh" : "刷新";
    }

    private void UpdateSearchSuggestions(string rawQuery)
    {
        var q = rawQuery.Trim();
        if (string.IsNullOrEmpty(q) || _cachedAllNodes.Count == 0)
        {
            _searchBox.ItemsSource = null;
            return;
        }

        var matches = _cachedAllNodes
            .Select(n => UiKit.StripLeadingFlagRunes(n.Name))
            .Where(name => name.Contains(q, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(8)
            .ToList();

        if (matches.Count == 0)
        {
            // Per PDF p. 3592: Show single-line "No results" item when no suggestions match
            var isEn = _ctrl.Store.GetSettings().Language == "en";
            _searchBox.ItemsSource = AotItemsVector.FromStrings([isEn ? NoResultsEn : NoResultsZh]);
        }
        else
        {
            _searchBox.ItemsSource = AotItemsVector.FromStrings(matches);
        }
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
        var compact = width < 840;
        if (!force && compact == _isCompactWidth) return;
        _isCompactWidth = compact;

        _topCmdBar.ColumnDefinitions.Clear();
        _topCmdBar.RowDefinitions.Clear();
        if (compact)
        {
            _topCmdBar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            _topCmdBar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            _topCmdBar.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            _topCmdBar.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Grid.SetColumn(_viewModeBar, 0); Grid.SetRow(_viewModeBar, 0);
            Grid.SetColumn(_countBadgeHost, 1); Grid.SetRow(_countBadgeHost, 0);
            Grid.SetColumn(_rightActionsHost, 0); Grid.SetRow(_rightActionsHost, 1);
            Grid.SetColumnSpan(_rightActionsHost, 2);
        }
        else
        {
            _topCmdBar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            _topCmdBar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            _topCmdBar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetColumn(_viewModeBar, 0); Grid.SetRow(_viewModeBar, 0);
            Grid.SetColumn(_countBadgeHost, 1); Grid.SetRow(_countBadgeHost, 0);
            Grid.SetColumn(_rightActionsHost, 2); Grid.SetRow(_rightActionsHost, 0);
            Grid.SetColumnSpan(_rightActionsHost, 1);
        }

        ReflowStrategyGrid();
        if (_lastFilteredNodes.Count > 0)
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
        var themeKey = $"{UiKit.IsDarkTheme}|{UiKit.IsHighContrast}";
        var sb = new System.Text.StringBuilder(256);
        sb.Append(_lastLang).Append('|').Append(themeKey).Append('|').Append(_isCompactWidth).Append('|')
          .Append(_lastStatus.CoreType).Append('|')
          .Append(_lastStatus.Selected).Append('|').Append(_lastStatus.AutoNow).Append('|')
          .Append(_lastStatus.SmartNow).Append('|').Append(_lastStatus.FallbackNow).Append('|')
          .Append(_lastStatus.NodeOverride?.Name).Append('|')
          .Append(_lastSmartMembers.Count).Append('|')
          .Append(_lastFallbackRanks.Count).Append('|');
        foreach (var n in _lastFilteredNodes)
        {
            var delay = _ctrl.Api.GetCachedDelay(n.Name);
            _lastQualities.TryGetValue(n.Name, out var q);
            _lastFallbackRanks.TryGetValue(n.Name, out var fbRank);
            sb.Append(n.Name).Append(':').Append(n.Type).Append(':').Append(delay).Append(':')
              .Append(q?.DisplayDelay).Append(':').Append(q?.Level).Append(':')
              .Append(_lastSmartMembers.Contains(n.Name)).Append(':').Append(fbRank).Append(';');
        }
        var pairsKey = sb.ToString();
        if (pairsKey == _lastPairsRenderKey && _currentPairs.Count > 0 && _nodesRepeater.ItemsSource != null)
            return;
        _lastPairsRenderKey = pairsKey;

        var pairs = new List<NodePairRow>(_isCompactWidth ? _lastFilteredNodes.Count : (_lastFilteredNodes.Count + 1) / 2);
        if (_isCompactWidth)
        {
            foreach (var n in _lastFilteredNodes)
                pairs.Add(new NodePairRow(n, null, SingleColumn: true));
        }
        else
        {
            for (var i = 0; i < _lastFilteredNodes.Count; i += 2)
                pairs.Add(new NodePairRow(_lastFilteredNodes[i], i + 1 < _lastFilteredNodes.Count ? _lastFilteredNodes[i + 1] : null, SingleColumn: false));
        }
        _currentPairs = pairs;
        if (pairs.Count == 0)
        {
            _boundPairsCount = -1;
            _nodesRepeater.ItemsSource = null;
        }
        else if (_boundPairsCount == pairs.Count && _nodesRepeater.ItemsSource != null)
        {
            for (var i = 0; i < pairs.Count; i++)
            {
                if (_nodesRepeater.TryGetElement(i) is NodePairRowControl row)
                    row.Bind(pairs[i], _lastStatus, _lastQualities, _lastSmartMembers, _lastFallbackRanks, _lastLang);
            }
        }
        else
        {
            _boundPairsCount = pairs.Count;
            _nodesRepeater.ItemsSource = AotItemsVector.FromCount(pairs.Count);
        }
    }

    public void SetSubTab(string subTab)
    {
        ActiveSubTab = string.Equals(subTab, "groups", StringComparison.OrdinalIgnoreCase) ? "groups" : "nodes";
        if (!_initialized) return;
        _suppressViewMode = true;
        _viewModeBar.SelectedItem = ActiveSubTab == "groups" ? _tabGroupsItem : _tabNodesItem;
        _suppressViewMode = false;
        SyncSubTabVisibility();
    }

    private void SyncSubTabVisibility()
    {
        var isGroups = ActiveSubTab == "groups";
        _nodesPane.Visibility = isGroups ? Visibility.Collapsed : Visibility.Visible;
        _nodeToolsCluster.Visibility = isGroups ? Visibility.Collapsed : Visibility.Visible;
        _groupsPane.Visibility = isGroups ? Visibility.Visible : Visibility.Collapsed;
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
        RenderNodesBody(st, allNodes.ToList(), settings);
    }

    private void RenderNodesBody(CoreRuntimeStatus st, List<ProxyNode> allNodes, AppSettings settings)
    {
        var lang = settings.Language;
        var isEn = lang == "en";
        _cachedAllNodes = allNodes;

        var sub = _ctrl.Store.GetSubscriptionMetadata(_ctrl.Store.ActiveSubId);
        var provCount = sub?.ProviderCount ?? 0;
        var activeCoreType = AppConstants.NormalizeCoreType(settings.CoreType);
        var (incompatCount, incompatReasons) = CoreConfigBuilder.InspectCoreCompatibility(allNodes, activeCoreType);
        if (activeCoreType == AppConstants.CoreTypeFletch && incompatCount > 0)
        {
            var reasonSummary = CoreConfigBuilder.FormatCompatibilityReasonSummary(incompatReasons, isEn);
            _coreCompatBar.Title = isEn ? "Fletch Compatibility Notice" : "Fletch 内核兼容性提示";
            _coreCompatBar.Message = isEn
                ? $"Skipped {incompatCount} unsupported node(s) ({reasonSummary}) on Fletch. Switch back to Mihomo if you need them."
                : $"当前订阅中有 {incompatCount} 个节点暂不被 Fletch 支持（{reasonSummary}），下发配置与 Smart 选路时已自动跳过。";
            _switchToMihomoBtn.Content = isEn ? "Switch to Mihomo" : "切回 Mihomo 内核";
            _coreCompatBar.IsOpen = true;
            _coreCompatBar.Visibility = Visibility.Visible;
        }
        else
        {
            _coreCompatBar.IsOpen = false;
            _coreCompatBar.Visibility = Visibility.Collapsed;
        }

        var countBadgeText = provCount > 0
            ? (isEn ? $"{allNodes.Count} nodes · {provCount} providers" : $"{allNodes.Count} 节点 · {provCount} 代理集")
            : (incompatCount > 0
                ? (isEn ? $"{allNodes.Count - incompatCount} / {allNodes.Count} nodes" : $"可用 {allNodes.Count - incompatCount} / {allNodes.Count} 节点")
                : (isEn ? $"{allNodes.Count} nodes" : $"{allNodes.Count} 节点"));
        var countKey = $"{countBadgeText}|accent|{UiKit.IsDarkTheme}|{UiKit.IsHighContrast}";
        if (!string.Equals(_lastCountBadgeKey, countKey, StringComparison.Ordinal))
        {
            _lastCountBadgeKey = countKey;
            _countBadgeHost.Child = UiKit.MakeBadge(countBadgeText, "accent");
        }
        _countBadgeHost.HorizontalAlignment = HorizontalAlignment.Left;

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
        var strategyKey = $"{lang}|{UiKit.IsDarkTheme}|{UiKit.IsHighContrast}|{st.Selected}|{st.AutoNow}:{autoDelay}|{st.SmartNow}:{smartDelay}|{st.FallbackNow}:{fallbackDelay}|{fbCustomKey}";
        if (strategyKey != _lastStrategyKey || _strategyGrid.Children.Count != 3)
        {
            _lastStrategyKey = strategyKey;
            _strategyGrid.Children.Clear();
            _strategyButtons.Clear();
            var fbDescZh = customFallbackNames.Count > 0
                ? $"已定制 {customFallbackNames.Count} 个主备 · 主力：{UiKit.StripLeadingFlagRunes(customFallbackNames[0])}"
                : "主节点不可用时自动切换至备用节点";
            var fbDescEn = customFallbackNames.Count > 0
                ? $"{customFallbackNames.Count} custom · Primary: {UiKit.StripLeadingFlagRunes(customFallbackNames[0])}"
                : "Automatically fail over when current node is unavailable";
            var strategies = new (string RawKey, string Title, string Glyph, Windows.UI.Color Accent, string DescZh, string DescEn, string? Now)[]
            {
                (AppConstants.AutoGroup, "Auto", "\uEC4A", UiKit.StatusGreen, "自动测速并选择延迟最低的节点", "Automatically select the lowest-latency node", st.AutoNow),
                (AppConstants.SmartGroup, "Smart", "\uE945", UiKit.AccentBlue, "综合延迟与稳定性智能选择节点", "Intelligently select nodes by latency and stability", st.SmartNow),
                (AppConstants.FallbackGroup, "Fallback", "\uEA18", UiKit.StatusYellow, fbDescZh, fbDescEn, st.FallbackNow)
            };

            for (var i = 0; i < strategies.Length; i++)
            {
                var item = strategies[i];
                var selected = st.Selected == item.RawKey;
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
                Grid.SetColumn(chip, 0);
                Grid.SetColumn(titleTxt, 1);
                headerRow.Children.Add(chip);
                headerRow.Children.Add(titleTxt);

                if (selected)
                {
                    var act = UiKit.MakeBadge(isEn ? "Active" : "使用中", "active");
                    Grid.SetColumn(act, 2);
                    headerRow.Children.Add(act);
                }

                var descTxt = new TextBlock
                {
                    Text = isEn ? item.DescEn : item.DescZh,
                    FontSize = 12,
                    Foreground = UiKit.SubtleTextBrush(),
                    TextTrimming = TextTrimming.CharacterEllipsis
                };

                var cleanNow = item.Now != null ? UiKit.StripLeadingFlagRunes(item.Now) : "-";
                var nowDelay = item.Now != null ? _ctrl.Api.GetCachedDelay(item.Now) : null;
                var nowRow = new Grid { ColumnSpacing = 6 };
                nowRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                nowRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                var nowTxt = new TextBlock
                {
                    Text = $"{(isEn ? "Current: " : "当前：")}{cleanNow}",
                    FontSize = 12,
                    Foreground = UiKit.PrimaryTextBrush(),
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    VerticalAlignment = VerticalAlignment.Center
                };
                Grid.SetColumn(nowTxt, 0);
                nowRow.Children.Add(nowTxt);
                if (nowDelay.HasValue)
                {
                    var dBadge = UiKit.MakeBadge($"{nowDelay.Value} ms", nowDelay.Value < 200 ? "pass" : nowDelay.Value < 500 ? "warn" : "fail");
                    Grid.SetColumn(dBadge, 1);
                    nowRow.Children.Add(dBadge);
                }

                var stack = new StackPanel { Spacing = 4, Children = { headerRow, descTxt, nowRow } };
                var stratBtn = new Button
                {
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Stretch,
                    VerticalContentAlignment = VerticalAlignment.Stretch,
                    Padding = new Thickness(12, 8, 12, 8),
                    CornerRadius = new CornerRadius(8),
                    BorderThickness = new Thickness(selected ? 1.5 : 1),
                    Content = stack
                };
                if (selected)
                {
                    stratBtn.Style = UiKit.TryGetStyle("SelectedCardButtonStyle");
                }
                AutomationProperties.SetName(stratBtn, item.Title);
                AutomationProperties.SetHelpText(stratBtn, isEn ? item.DescEn : item.DescZh);
                var targetGroup = item.RawKey;
                stratBtn.Click += async (_, _) =>
                {
                    try { await _ctrl.SelectNodeAsync(targetGroup); await RefreshAsync(); }
                    catch (OperationSupersededException) { }
                    catch (Exception ex) { _ctrl.RaiseToast(ex.Message, true); }
                };

                FrameworkElement slotElement = stratBtn;
                if (isFallbackCard)
                {
                    var editIcon = UiKit.FluentIcon("\uE70F", 12);
                    editIcon.Foreground = UiKit.SubtleTextBrush();
                    var editBtn = new Button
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
                        Margin = new Thickness(0, 8, 8, 0),
                        IsEnabled = allNodes.Count > 0
                    };
                    var editTip = isEn ? "Configure primary & backup order" : "配置主备节点顺序";
                    ToolTipService.SetToolTip(editBtn, editTip);
                    AutomationProperties.SetName(editBtn, editTip);
                    editBtn.Click += async (_, _) =>
                    {
                        try
                        {
                            var changed = await AppDialogs.ShowFallbackConfigDialogAsync(XamlRoot, _ctrl, lang);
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

                _strategyButtons.Add(slotElement);
                _strategyGrid.Children.Add(slotElement);
            }
            ReflowStrategyGrid();
        }

        // Empty State
        if (allNodes.Count == 0)
        {
            _lastFilteredNodes = [];
            _lastPairsRenderKey = "";
            _lastRegionBarKey = "";
            _boundPairsCount = -1;
            _regionBarCard.Visibility = Visibility.Collapsed;
            _nodesRepeater.ItemsSource = null;
            _nodesRepeater.Visibility = Visibility.Collapsed;
            var emptyBtn = new Button
            {
                Content = isEn ? "Add Subscription Profile" : "前往配置订阅",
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
                    new TextBlock { Text = isEn ? "Import a subscription URL or local file in Profiles first." : "请先前往「配置订阅」导入订阅链接或配置文件。", FontSize = 12, HorizontalAlignment = HorizontalAlignment.Center, Foreground = UiKit.SubtleTextBrush() },
                    emptyBtn
                }
            };
            _emptyStateHost.Child = UiKit.MakePanel(emptyStack);
            _emptyStateHost.Visibility = Visibility.Visible;
            return;
        }

        // Official SelectorBar for Region Filtering
        var regionSummaries = NodeRegionDetector.SummarizeRegions(allNodes, lang);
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
        _lastSmartMembers = NodeRegionDetector.FilterSmartRegionMembers(
            allNodes,
            allNodes.Select(n => n.Name).ToList(),
            settings.SmartRegions).ToHashSet(StringComparer.Ordinal);

        ApplyFilterAndSort();
    }

    private void UpdateSortLabel(bool isEn)
    {
        _sortLabel.Text = _sortMode switch
        {
            "latency" => _sortLatencyItem.Text,
            "name" => _sortNameItem.Text,
            _ => isEn ? "Sort" : "排序"
        };
    }

    private void ApplyFilterAndSort()
    {
        if (!_initialized || _cachedAllNodes.Count == 0) return;
        var isEn = _lastLang == "en";

        var query = _searchBox.Text.Trim();
        if (query == NoResultsEn || query == NoResultsZh)
            query = "";

        IEnumerable<ProxyNode> filteredEnum = _cachedAllNodes;
        if (_activeRegionFilter != "ALL")
            filteredEnum = filteredEnum.Where(n => NodeRegionDetector.DetectRegion(n) == _activeRegionFilter);
        if (!string.IsNullOrEmpty(query))
            filteredEnum = filteredEnum.Where(n => n.Name.Contains(query, StringComparison.OrdinalIgnoreCase) || n.Type.Contains(query, StringComparison.OrdinalIgnoreCase));

        _lastQualities = _ctrl.Smart.GetNodeQualities();
        filteredEnum = _sortMode switch
        {
            "latency" => filteredEnum.OrderBy(n =>
            {
                var d = _ctrl.Api.GetCachedDelay(n.Name) ?? (_lastQualities.TryGetValue(n.Name, out var q) ? q.DisplayDelay : null);
                return d is > 0 ? d.Value : int.MaxValue;
            }),
            "name" => filteredEnum.OrderBy(n => UiKit.StripLeadingFlagRunes(n.Name), StringComparer.OrdinalIgnoreCase),
            _ => filteredEnum
        };

        var filtered = filteredEnum.ToList();
        _lastFilteredNodes = filtered;
        _emptyStateHost.Visibility = filtered.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (filtered.Count == 0)
        {
            _emptyStateHost.Child = UiKit.MakePanel(new TextBlock
            {
                Text = isEn ? "No nodes match the current filter." : "没有匹配当前筛选条件的节点。",
                Foreground = UiKit.SubtleTextBrush(),
                HorizontalAlignment = HorizontalAlignment.Center
            });
        }

        _nodesRepeater.Visibility = filtered.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        RebuildNodePairs();
    }

    private async Task RefreshPolicyGroupsPaneAsync(int seq, bool isEn)
    {
        _groupsInfoBar.Message = isEn
            ? "Policy groups apply in Rule mode only. Expand a group to switch its outbound."
            : "以下策略组仅在「规则」模式下生效，展开即可切换出站节点。";

        var groups = await _ctrl.GetPolicyGroupsViewAsync();
        if (seq != _refreshSeq || !_isActive) return;

        var groupsBadgeText = isEn ? $"{groups.Count} groups" : $"{groups.Count} 个策略组";
        var groupsBadgeTone = groups.Count > 0 ? "teal" : "neutral";
        var groupsCountKey = $"{groupsBadgeText}|{groupsBadgeTone}|{UiKit.IsDarkTheme}|{UiKit.IsHighContrast}";
        if (!string.Equals(_lastCountBadgeKey, groupsCountKey, StringComparison.Ordinal))
        {
            _lastCountBadgeKey = groupsCountKey;
            _countBadgeHost.Child = UiKit.MakeBadge(groupsBadgeText, groupsBadgeTone);
        }
        _countBadgeHost.HorizontalAlignment = HorizontalAlignment.Left;

        _groupsCardsStack.Children.Clear();
        if (groups.Count == 0)
        {
            _groupsCardsStack.Children.Add(UiKit.MakePanel(new TextBlock
            {
                Text = isEn ? "No policy groups in this profile, or built-in rules are enabled." : "当前配置未包含自定义策略组，或已启用内置分流规则。",
                Foreground = UiKit.SubtleTextBrush(),
                FontSize = 12.5
            }));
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

    private sealed record NodePairRow(ProxyNode Left, ProxyNode? Right, bool SingleColumn);

    private sealed partial class NodePairElementFactory : IElementFactory
    {
        private readonly DartController _ctrl;
        private readonly Func<Task> _refreshCallback;
        private readonly Stack<NodePairRowControl> _pool = new();

        // Single shared MenuFlyout across all node cards instead of 48 per-card flyout instances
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

        public NodePairElementFactory(DartController ctrl, Func<Task> refreshCallback)
        {
            _ctrl = ctrl;
            _refreshCallback = refreshCallback;

            _ctxFbToggleItem = new MenuFlyoutItem { Icon = _ctxFbToggleIcon };

            _ctxTestItem.Click += async (_, _) =>
            {
                var slot = _ctxSnapSlot;
                var targetName = _ctxSnapNodeName;
                if (slot == null || string.IsNullOrEmpty(targetName)) return;
                try { await slot.TriggerTestAsync(targetName); }
                catch (Exception ex) { _ctrl.RaiseToast(ex.Message, true); }
            };

            _ctxPinItem.Click += async (_, _) =>
            {
                var target = _ctxSnapNodeName;
                if (string.IsNullOrEmpty(target)) return;
                try { await _ctrl.SetNodeOverrideAsync(target); await _refreshCallback(); }
                catch (OperationSupersededException) { }
                catch (Exception ex) { _ctrl.RaiseToast(ex.Message, true); }
            };

            _ctxClearItem.Click += async (_, _) =>
            {
                try { await _ctrl.ClearNodeOverrideAsync(); await _refreshCallback(); }
                catch (OperationSupersededException) { }
                catch (Exception ex) { _ctrl.RaiseToast(ex.Message, true); }
            };

            _ctxFbPrimaryItem.Click += async (_, _) =>
            {
                var target = _ctxSnapNode;
                if (target == null) return;
                try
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
                }
                catch (OperationSupersededException) { }
                catch (Exception ex) { _ctrl.RaiseToast(ex.Message, true); }
            };

            _ctxFbToggleItem.Click += async (_, _) =>
            {
                var target = _ctxSnapNode;
                if (target == null) return;
                try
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
                }
                catch (OperationSupersededException) { }
                catch (Exception ex) { _ctrl.RaiseToast(ex.Message, true); }
            };

            _ctxMenu.Items.Add(_ctxTestItem);
            _ctxMenu.Items.Add(new MenuFlyoutSeparator());
            _ctxMenu.Items.Add(_ctxPinItem);
            _ctxMenu.Items.Add(_ctxClearItem);
            _ctxMenu.Items.Add(new MenuFlyoutSeparator());
            _ctxMenu.Items.Add(_ctxFbPrimaryItem);
            _ctxMenu.Items.Add(_ctxFbToggleItem);
        }

        public UIElement GetElement(ElementFactoryGetArgs args) =>
            _pool.Count > 0 ? _pool.Pop() : new NodePairRowControl(_ctrl, _refreshCallback, ShowContextMenu);

        public void RecycleElement(ElementFactoryRecycleArgs args)
        {
            if (args.Element is NodePairRowControl row)
            {
                row.ClearBinding();
                if (_pool.Count < 14)
                    _pool.Push(row);
            }
        }

        private void ShowContextMenu(NodeCardSlot slot, FrameworkElement target, ContextRequestedEventArgs args)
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
        private readonly ProgressRing _pingRing = new() { Width = 12, Height = 12, IsActive = false, Visibility = Visibility.Collapsed };
        private readonly TextBlock _pingText = new() { FontSize = 11.5, FontWeight = FontWeights.SemiBold };

        private readonly Border _regionBadgeHost = new() { VerticalAlignment = VerticalAlignment.Center };
        private readonly TextBlock _nameText = new()
        {
            FontWeight = FontWeights.SemiBold,
            FontSize = 13,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        };
        private readonly StackPanel _winnerBadgesRow = new() { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        private readonly Border _protoBadgeHost = new() { VerticalAlignment = VerticalAlignment.Center };
        private readonly TextBlock _metaText = new()
        {
            FontSize = 11.5,
            Foreground = UiKit.SubtleTextBrush(),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        private readonly Border _qualityBadgeHost = new() { Visibility = Visibility.Collapsed, VerticalAlignment = VerticalAlignment.Center };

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
        private string _lastRegionBadgeKey = "";
        private string _lastWinnerBadgesKey = "";
        private string _lastProtoBadgeKey = "";
        private string _lastQualityBadgeKey = "";

        internal ProxyNode? BoundNode => _boundNode;
        internal string BoundNodeName => _boundNodeName;
        internal string BoundLang => _boundLang;
        internal bool BoundInFallback => _boundInFallback;
        internal bool BoundIsSupported => _boundIsSupported;
        internal bool BoundIsInfoNode => _boundIsInfoNode;
        internal int BoundFbRank => _boundFbRank;
        internal bool BoundHasNodeOverride => _boundHasNodeOverride;
        internal bool IsPinging => _pingRing.IsActive;

        public Grid Container { get; }

        public NodeCardSlot(
            DartController ctrl,
            Func<Task> refreshCallback,
            Action<NodeCardSlot, FrameworkElement, ContextRequestedEventArgs> onContextRequested)
        {
            _ctrl = ctrl;
            _refreshCallback = refreshCallback;

            var topRow = new Grid { ColumnSpacing = 6 };
            topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var namePanel = new Grid { ColumnSpacing = 6 };
            namePanel.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            namePanel.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            Grid.SetColumn(_regionBadgeHost, 0);
            Grid.SetColumn(_nameText, 1);
            namePanel.Children.Add(_regionBadgeHost);
            namePanel.Children.Add(_nameText);
            Grid.SetColumn(namePanel, 0);
            Grid.SetColumn(_winnerBadgesRow, 1);
            topRow.Children.Add(namePanel);
            topRow.Children.Add(_winnerBadgesRow);

            var botRow = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                Children = { _protoBadgeHost, _metaText, _qualityBadgeHost }
            };

            _selectBtn.Content = new StackPanel { Spacing = 3, Children = { topRow, botRow } };
            _selectBtn.Click += async (_, _) =>
            {
                var nodeName = _boundNodeName;
                if (string.IsNullOrEmpty(nodeName)) return;
                try { await _ctrl.SelectNodeAsync(nodeName); await _refreshCallback(); }
                catch (OperationSupersededException) { }
                catch (Exception ex) { _ctrl.RaiseToast(ex.Message, true); }
            };

            _pingBtn.Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 4,
                HorizontalAlignment = HorizontalAlignment.Center,
                Children = { _pingRing, _pingText }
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
                _pingBtn.IsEnabled = false;
                _pingRing.Visibility = Visibility.Visible;
                _pingRing.IsActive = true;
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
                    _pingRing.IsActive = false;
                    _pingRing.Visibility = Visibility.Collapsed;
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
            ProxyNode node,
            CoreRuntimeStatus st,
            Dictionary<string, SmartNodeQuality> qualities,
            HashSet<string> smartMembers,
            Dictionary<string, int> fallbackRanks,
            string lang)
        {
            if (!string.Equals(_boundNodeName, node.Name, StringComparison.Ordinal))
            {
                _pingSeq++;
                _pingRing.IsActive = false;
                _pingRing.Visibility = Visibility.Collapsed;
                _pingBtn.IsEnabled = true;
            }
            _boundNode = node;
            _boundNodeName = node.Name;
            _boundLang = lang;
            var isEn = lang == "en";
            var isSupported = CoreConfigBuilder.IsNodeSupportedByCore(node, st.CoreType, out var compatReason);
            var isInfoNode = PolicyGroupNormalizer.IsInfoPseudoNodeName(node.Name);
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
                if (isSelected)
                {
                    _selectBtn.Style = UiKit.TryGetStyle("SelectedCardButtonStyle");
                }
                else
                {
                    _selectBtn.ClearValue(FrameworkElement.StyleProperty);
                }
            }
            var cleanTitle = UiKit.StripLeadingFlagRunes(node.Name);
            if (!string.Equals(_nameText.Text, cleanTitle, StringComparison.Ordinal))
                _nameText.Text = cleanTitle;
            AutomationProperties.SetName(_selectBtn, cleanTitle);

            var regCode = NodeRegionDetector.DetectRegion(node);
            var regLabel = regCode == "ZZ" ? "NET" : regCode;
            var regTone = isSelected ? "accent" : "neutral";
            var regBadgeKey = $"{regLabel}|{regTone}|{themeKey}";
            if (!string.Equals(_lastRegionBadgeKey, regBadgeKey, StringComparison.Ordinal))
            {
                _lastRegionBadgeKey = regBadgeKey;
                _regionBadgeHost.Child = UiKit.MakeBadge(regLabel, regTone);
            }

            var isPinned = st.NodeOverride?.Name == node.Name;
            var isAutoWinner = st.AutoNow == node.Name;
            var isSmartWinner = st.SmartNow == node.Name;
            var isFbWinner = !hasFbRank && st.Selected == AppConstants.FallbackGroup && st.FallbackNow == node.Name;
            var isSmartExcluded = st.Selected == AppConstants.SmartGroup && !smartMembers.Contains(node.Name);
            var winnerKey = $"{isSupported}|{compatReason}|{isEn}|{isPinned}|{isAutoWinner}|{isSmartWinner}|{hasFbRank}:{fbRank}|{isFbWinner}|{isSmartExcluded}|{themeKey}";
            if (!string.Equals(_lastWinnerBadgesKey, winnerKey, StringComparison.Ordinal))
            {
                _lastWinnerBadgesKey = winnerKey;
                _winnerBadgesRow.Children.Clear();
                if (!isSupported)
                {
                    _winnerBadgesRow.Children.Add(UiKit.MakeBadge(isEn ? "Mihomo Only" : "仅 Mihomo", "warn"));
                }
                else
                {
                    if (isPinned)
                        _winnerBadgesRow.Children.Add(UiKit.MakeBadge("Pin", "accent"));
                    if (isAutoWinner)
                        _winnerBadgesRow.Children.Add(UiKit.MakeBadge("Auto", "pass"));
                    if (isSmartWinner)
                        _winnerBadgesRow.Children.Add(UiKit.MakeBadge("Smart", "teal"));
                    if (hasFbRank)
                        _winnerBadgesRow.Children.Add(UiKit.MakeBadge(
                            fbRank == 1 ? (isEn ? "FB #1" : "主力 #1") : (isEn ? $"FB #{fbRank}" : $"备用 #{fbRank}"),
                            fbRank == 1 ? "warn" : "neutral"));
                    else if (isFbWinner)
                        _winnerBadgesRow.Children.Add(UiKit.MakeBadge("Fallback", "warn"));
                    if (isSmartExcluded)
                        _winnerBadgesRow.Children.Add(UiKit.MakeBadge(isEn ? "Excluded" : "范围外"));
                }
            }

            if (!isSupported)
            {
                var reasonLabel = CoreConfigBuilder.FormatCompatibilityReason(compatReason, isEn);
                var tip = isEn
                    ? $"Skipped on Fletch ({reasonLabel}) — switch to Mihomo to use"
                    : $"Fletch 暂不支持（{reasonLabel}），切回 Mihomo 后可用";
                ToolTipService.SetToolTip(_selectBtn, tip);
                ToolTipService.SetToolTip(_pingBtn, tip);
            }
            else
            {
                ToolTipService.SetToolTip(_selectBtn, cleanTitle);
            }

            Container.Opacity = isSupported ? 1.0 : 0.62;
            _selectBtn.IsEnabled = isSupported;
            if (!_pingRing.IsActive)
                _pingBtn.IsEnabled = isSupported;

            var protoUpper = node.Type.ToUpperInvariant();
            var protoKey = $"{protoUpper}|{themeKey}";
            if (!string.Equals(_lastProtoBadgeKey, protoKey, StringComparison.Ordinal))
            {
                _lastProtoBadgeKey = protoKey;
                _protoBadgeHost.Child = UiKit.MakeBadge(protoUpper, "indigo");
            }

            var metaStr = string.Join(" · ", new[]
            {
                node.Network?.ToUpperInvariant(),
                node.Tls == true ? (node.Reality != null ? "Reality" : "TLS") : null,
                !string.IsNullOrEmpty(node.ProviderName) ? node.ProviderName : null
            }.Where(s => !string.IsNullOrEmpty(s)));
            if (!string.Equals(_metaText.Text, metaStr, StringComparison.Ordinal))
                _metaText.Text = metaStr;

            qualities.TryGetValue(node.Name, out var qInfo);
            if (isSupported && qInfo != null && qInfo.Level != "unknown")
            {
                var qualKey = $"{qInfo.Level}|{lang}|{themeKey}";
                if (!string.Equals(_lastQualityBadgeKey, qualKey, StringComparison.Ordinal))
                {
                    _lastQualityBadgeKey = qualKey;
                    _qualityBadgeHost.Child = UiKit.MakeBadge(I18n.T("quality." + qInfo.Level, lang), qInfo.Level);
                }
                _qualityBadgeHost.Visibility = Visibility.Visible;
            }
            else
            {
                _qualityBadgeHost.Visibility = Visibility.Collapsed;
            }

            if (isSupported)
            {
                var delay = _ctrl.Api.GetCachedDelay(node.Name) ?? qInfo?.DisplayDelay;
                ApplyDelayVisuals(delay);
                var pingActionLabel = $"{I18n.T("nodes.test", lang)} {cleanTitle}";
                AutomationProperties.SetName(_pingBtn, pingActionLabel);
                ToolTipService.SetToolTip(_pingBtn, pingActionLabel);
            }
            else
            {
                _pingText.Text = isEn ? "Skipped" : "已跳过";
                _pingText.Foreground = UiKit.SubtleTextBrush();
                AutomationProperties.SetName(_pingBtn, cleanTitle);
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
            _lastRegionBadgeKey = "";
            _lastWinnerBadgesKey = "";
            _lastProtoBadgeKey = "";
            _lastQualityBadgeKey = "";
            _pingRing.IsActive = false;
            _pingRing.Visibility = Visibility.Collapsed;
            Container.Opacity = 1.0;
            _selectBtn.IsEnabled = true;
            _pingBtn.IsEnabled = true;
        }
    }
}
