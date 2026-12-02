using Dart.App.Dialogs;
using Dart.App.Helpers;
using Dart.Core.Localization;
using Dart.Core.Models;
using Dart.Core.Runtime;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Navigation;
using Windows.ApplicationModel.DataTransfer;

namespace Dart.App.Views;

public sealed partial class ConnectionsView : Page, IShellPage
{
    private DartController _ctrl = null!;
    private DispatcherQueueTimer? _pollTimer;
    private bool _initialized;

    // 4-KPI Summary Strip
    private readonly TextBlock _kpiActiveLbl = new() { FontSize = 11.5, Foreground = UiKit.SubtleTextBrush() };
    private readonly TextBlock _kpiActiveVal = new() { Text = "0", FontSize = 16, FontWeight = FontWeights.SemiBold, Foreground = UiKit.PrimaryTextBrush() };
    private readonly TextBlock _kpiProtoLbl = new() { FontSize = 11.5, Foreground = UiKit.SubtleTextBrush() };
    private readonly TextBlock _kpiProtoVal = new() { Text = "0 / 0", FontSize = 16, FontWeight = FontWeights.SemiBold, Foreground = UiKit.PrimaryTextBrush() };
    private readonly TextBlock _kpiDownLbl = new() { FontSize = 11.5, Foreground = UiKit.SubtleTextBrush() };
    private readonly TextBlock _kpiDownVal = new() { Text = "↓ 0 B/s", FontSize = 15, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Bottom };
    private readonly TextBlock _kpiDownSub = new() { Text = "· 0 B", FontSize = 11.5, Foreground = UiKit.SubtleTextBrush(), VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, 0, 1), TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly TextBlock _kpiUpLbl = new() { FontSize = 11.5, Foreground = UiKit.SubtleTextBrush() };
    private readonly TextBlock _kpiUpVal = new() { Text = "↑ 0 B/s", FontSize = 15, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Bottom };
    private readonly TextBlock _kpiUpSub = new() { Text = "· 0 B", FontSize = 11.5, Foreground = UiKit.SubtleTextBrush(), VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, 0, 1), TextTrimming = TextTrimming.CharacterEllipsis };

    private Grid _kpiGrid = null!;
    private Border _k1 = null!, _k2 = null!, _k3 = null!, _k4 = null!;

    // Row 1: View Mode Tabs (Active / Closed / Statistics) + CommandBar
    private readonly SelectorBar _viewModeBar = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly SelectorBarItem _tabLiveItem = new() { Tag = "live", FontSize = 14 };
    private readonly SelectorBarItem _tabClosedItem = new() { Tag = "closed", FontSize = 14 };
    private readonly SelectorBarItem _tabStatsItem = new() { Tag = "stats", FontSize = 14 };

    private readonly CommandBar _cmdBar = new()
    {
        DefaultLabelPosition = CommandBarDefaultLabelPosition.Right,
        Background = UiKit.BrushOf(Microsoft.UI.Colors.Transparent),
        VerticalAlignment = VerticalAlignment.Center
    };
    private readonly AppBarToggleButton _pauseCmd = new() { Icon = new SymbolIcon(Symbol.Pause), AccessKey = "U" };
    private readonly AppBarButton _resetCmd = new() { Icon = new SymbolIcon(Symbol.ClearSelection), Visibility = Visibility.Collapsed, AccessKey = "C" };
    private readonly AppBarButton _closeFilteredCmd = new() { Icon = new SymbolIcon(Symbol.Cancel), Visibility = Visibility.Collapsed };
    private readonly AppBarButton _clearClosedCmd = new() { Icon = new SymbolIcon(Symbol.Clear), Visibility = Visibility.Collapsed };
    private readonly AppBarSeparator _closeAllSep = new();
    private readonly AppBarButton _closeAllCmd = new() { Icon = new SymbolIcon(Symbol.Delete), AccessKey = "X" };

    private Grid _modeHeaderGrid = null!;

    // Row 2: Search + Network / Route / Outbound Filters + Sort / Stats Dimension Controls
    private AutoSuggestBox _searchBox = null!;
    private readonly DropDownButton _netDropDown = new() { Height = 32, MinHeight = 32, CornerRadius = new CornerRadius(6), Padding = new Thickness(9, 0, 9, 0), VerticalAlignment = VerticalAlignment.Center, AccessKey = "N" };
    private readonly TextBlock _netDropLabel = new() { FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center };
    private readonly RadioMenuFlyoutItem _netAllItem = new() { GroupName = "ConnNetGroup", Tag = "", IsChecked = true };
    private readonly RadioMenuFlyoutItem _netTcpItem = new() { GroupName = "ConnNetGroup", Tag = "tcp", Text = "TCP" };
    private readonly RadioMenuFlyoutItem _netUdpItem = new() { GroupName = "ConnNetGroup", Tag = "udp", Text = "UDP" };

    private readonly DropDownButton _routeDropDown = new() { Height = 32, MinHeight = 32, CornerRadius = new CornerRadius(6), Padding = new Thickness(9, 0, 9, 0), VerticalAlignment = VerticalAlignment.Center, AccessKey = "O" };
    private readonly TextBlock _routeDropLabel = new() { FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center };
    private readonly RadioMenuFlyoutItem _routeAllItem = new() { GroupName = "ConnRouteGroup", Tag = "", IsChecked = true };
    private readonly RadioMenuFlyoutItem _routeProxyItem = new() { GroupName = "ConnRouteGroup", Tag = "proxy" };
    private readonly RadioMenuFlyoutItem _routeDirectItem = new() { GroupName = "ConnRouteGroup", Tag = "direct" };
    private readonly RadioMenuFlyoutItem _routeRejectItem = new() { GroupName = "ConnRouteGroup", Tag = "reject" };

    private readonly DropDownButton _outboundDropDown = new() { Height = 32, MinHeight = 32, MaxWidth = 160, CornerRadius = new CornerRadius(6), Padding = new Thickness(9, 0, 9, 0), VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _outboundDropLabel = new() { FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly MenuFlyout _outboundMenu = new() { Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft };

    // Sort controls (Active / Closed tabs)
    private readonly DropDownButton _sortDropDown = new() { Height = 32, MinHeight = 32, CornerRadius = new CornerRadius(6), Padding = new Thickness(9, 0, 9, 0), VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _sortDropLabel = new() { FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center };
    private readonly RadioMenuFlyoutItem _sortTimeItem = new() { GroupName = "ConnSortGroup", Tag = "time", IsChecked = true };
    private readonly RadioMenuFlyoutItem _sortDownRateItem = new() { GroupName = "ConnSortGroup", Tag = "downRate" };
    private readonly RadioMenuFlyoutItem _sortUpRateItem = new() { GroupName = "ConnSortGroup", Tag = "upRate" };
    private readonly RadioMenuFlyoutItem _sortDownTotalItem = new() { GroupName = "ConnSortGroup", Tag = "downTotal" };
    private readonly RadioMenuFlyoutItem _sortUpTotalItem = new() { GroupName = "ConnSortGroup", Tag = "upTotal" };
    private readonly RadioMenuFlyoutItem _sortDurationItem = new() { GroupName = "ConnSortGroup", Tag = "duration" };

    private readonly Button _sortDirBtn = new()
    {
        Width = 32,
        Height = 32,
        Padding = new Thickness(0),
        CornerRadius = new CornerRadius(6),
        VerticalAlignment = VerticalAlignment.Center
    };
    private readonly FontIcon _sortDirIcon = UiKit.FluentIcon("\uE74B", 12);
    private StackPanel _sortControls = null!;

    // Stats dimension & scope controls (Statistics tab)
    private readonly DropDownButton _groupByDropDown = new() { Height = 32, MinHeight = 32, CornerRadius = new CornerRadius(6), Padding = new Thickness(9, 0, 9, 0), VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _groupByDropLabel = new() { FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center };
    private readonly RadioMenuFlyoutItem _groupOutboundItem = new() { GroupName = "ConnStatsDim", Tag = "outbound", IsChecked = true };
    private readonly RadioMenuFlyoutItem _groupHostItem = new() { GroupName = "ConnStatsDim", Tag = "host" };
    private readonly RadioMenuFlyoutItem _groupRuleItem = new() { GroupName = "ConnStatsDim", Tag = "rule" };
    private readonly RadioMenuFlyoutItem _groupProcessItem = new() { GroupName = "ConnStatsDim", Tag = "process" };

    private readonly DropDownButton _statsScopeDropDown = new() { Height = 32, MinHeight = 32, CornerRadius = new CornerRadius(6), Padding = new Thickness(9, 0, 9, 0), VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _statsScopeDropLabel = new() { FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center };
    private readonly RadioMenuFlyoutItem _scopeAllItem = new() { GroupName = "ConnStatsScope", Tag = "all", IsChecked = true };
    private readonly RadioMenuFlyoutItem _scopeActiveItem = new() { GroupName = "ConnStatsScope", Tag = "active" };
    private StackPanel _statsControls = null!;

    private Grid _filterGrid = null!;
    private StackPanel _leftFilters = null!;
    private StackPanel _rightControls = null!;

    private readonly Border _emptyHost = new() { Visibility = Visibility.Collapsed };
    private ItemsRepeater _rowsRepeater = null!;
    private ConnectionRowElementFactory _rowFactory = null!;
    private ItemsRepeater _statsRepeater = null!;
    private StatsRowElementFactory _statsFactory = null!;

    // View & Filter state
    private List<ConnectionItem> _currentFiltered = [];
    private List<ConnectionGroupStat> _currentStats = [];
    private string _viewMode = "live"; // "live" | "closed" | "stats"
    private string _netFilter = "";
    private string _routeFilter = "";
    private string _outboundFilter = "";
    private string _sortBy = "time";
    private bool _sortDesc = true;
    private string _statsGroupBy = "outbound";
    private bool _statsIncludeClosed = true;
    private DateTimeOffset _lastRenderUtc = DateTimeOffset.UtcNow;

    private bool _isCompactKpi;
    private bool _isCompactModeBar;
    private bool _isCompactFilterBar;
    private bool _isActive;
    private bool _suppressFilterEvents;
    private int _refreshSeq;
    private int _boundRowsCount = -1;
    private int _boundStatsCount = -1;
    private ConnectionSnapshotView? _lastRenderedSnap;
    private string _lastRenderedFilterKey = "";

    public string TabKey => "conns";

    public ConnectionsView()
    {
        InitializeComponent();
        SizeChanged += OnConnsSizeChanged;
        Unloaded += (_, _) => SetPollingActive(false);
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        _isActive = true;
        var shell = App.CurrentApp.MainShell!;
        EnsureBuilt();
        SetPollingActive(!shell.IsHiddenInTray);
        UiKit.ApplyArmedPageEntrance(Content as UIElement);
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        _isActive = false;
        SetPollingActive(false, clearCache: false);
        _currentFiltered = [];
        _currentStats = [];
        _lastRenderedSnap = null;
        _lastRenderedFilterKey = "";
        if (_initialized)
        {
            _boundRowsCount = -1;
            _boundStatsCount = -1;
            _rowsRepeater.ItemsSource = null;
            _statsRepeater.ItemsSource = null;
            _rowFactory.TrimPool();
            _statsFactory.TrimPool();
        }
    }

    public void OnHostMetricsChanged(double viewportWidth, double viewportHeight, bool forceRelayout = false)
    {
        EnsureBuilt();
        if (viewportWidth > 0)
            ApplyResponsiveLayout(viewportWidth, force: forceRelayout);
        if (viewportHeight > 0)
            _emptyHost.MinHeight = Math.Clamp(viewportHeight - 210, 96, 360);
    }

    public Task RefreshPageAsync(CoreRuntimeStatus? preloadedStatus = null)
    {
        EnsureBuilt();
        return RefreshAsync();
    }

    public bool FocusSearchBox()
    {
        if (!_initialized) return false;
        return _searchBox.Focus(FocusState.Keyboard);
    }

    internal static string ClassifyRoute(ConnectionItem c) => ConnectionAnalytics.ClassifyRoute(c);

    private void EnsureBuilt()
    {
        if (_initialized) return;
        _ctrl ??= App.CurrentApp.Controller;
        _initialized = true;

        _pollTimer = DispatcherQueue.GetForCurrentThread().CreateTimer();
        _pollTimer.Interval = TimeSpan.FromSeconds(1.0);
        _pollTimer.Tick += async (_, _) =>
        {
            // Skip foreground UI polling when display is off or user paused updates
            if (_isActive && _pauseCmd.IsChecked != true && !App.CurrentApp.IsDisplayOff)
            {
                try { await RefreshAsync(); }
                catch { }
            }
        };

        // 4-KPI Summary Strip (uniform 2-line height across all 4 cards)
        _kpiGrid = new Grid { ColumnSpacing = 8, RowSpacing = 8 };
        _k1 = UiKit.MakePanel(new StackPanel { Spacing = 2, Children = { _kpiActiveLbl, _kpiActiveVal } }, new Thickness(12, 8, 12, 8));
        _k2 = UiKit.MakePanel(new StackPanel { Spacing = 2, Children = { _kpiProtoLbl, _kpiProtoVal } }, new Thickness(12, 8, 12, 8));
        var downValRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { _kpiDownVal, _kpiDownSub } };
        var upValRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { _kpiUpVal, _kpiUpSub } };
        _k3 = UiKit.MakePanel(new StackPanel { Spacing = 2, Children = { _kpiDownLbl, downValRow } }, new Thickness(12, 8, 12, 8));
        _k4 = UiKit.MakePanel(new StackPanel { Spacing = 2, Children = { _kpiUpLbl, upValRow } }, new Thickness(12, 8, 12, 8));
        _kpiGrid.Children.Add(_k1);
        _kpiGrid.Children.Add(_k2);
        _kpiGrid.Children.Add(_k3);
        _kpiGrid.Children.Add(_k4);

        // Row 1: View Mode SelectorBar + CommandBar
        _viewModeBar.Items.Add(_tabLiveItem);
        _viewModeBar.Items.Add(_tabClosedItem);
        _viewModeBar.Items.Add(_tabStatsItem);
        _viewModeBar.SelectedItem = _tabLiveItem;
        _viewModeBar.SelectionChanged += (_, _) =>
        {
            if (_suppressFilterEvents) return;
            if (_viewModeBar.SelectedItem is SelectorBarItem { Tag: string next } && next != _viewMode)
            {
                _viewMode = next;
                ReapplyCurrentSnapshot();
            }
        };

        _pauseCmd.Click += async (_, _) =>
        {
            ApplyStaticLabels(_ctrl.Store.GetSettings().Language);
            if (_pauseCmd.IsChecked != true)
            {
                try { await RefreshAsync(forceLive: true); }
                catch (Exception ex) { _ctrl.RaiseToast(ex.Message, true); }
            }
        };

        _resetCmd.Click += (_, _) =>
        {
            _suppressFilterEvents = true;
            _searchBox.Text = "";
            _netFilter = "";
            _routeFilter = "";
            _outboundFilter = "";
            _netAllItem.IsChecked = true;
            _routeAllItem.IsChecked = true;
            _suppressFilterEvents = false;
            ReapplyCurrentSnapshot();
        };

        _closeFilteredCmd.Click += async (_, _) =>
        {
            var ids = _currentFiltered.Select(c => c.Id).Where(id => !string.IsNullOrEmpty(id)).ToList();
            if (ids.Count == 0) return;
            _closeFilteredCmd.IsEnabled = false;
            try
            {
                await _ctrl.Api.CloseConnectionsManyAsync(ids);
                _ctrl.Connections.Invalidate();
                await RefreshAsync(forceLive: true);
            }
            catch (Exception ex) { _ctrl.RaiseToast(ex.Message, true); }
            finally { _closeFilteredCmd.IsEnabled = true; }
        };

        _clearClosedCmd.Click += (_, _) =>
        {
            _ctrl.Connections.ClearClosedHistory();
            if (_ctrl.Connections.LastSnapshot is { } updated)
                ApplySnapshotToUi(updated, _ctrl.Store.GetSettings().Language == "en");
            else
                ReapplyCurrentSnapshot();
        };

        _closeAllCmd.Click += async (_, _) =>
        {
            _closeAllCmd.IsEnabled = false;
            try
            {
                await _ctrl.Api.CloseAllConnectionsAsync();
                _ctrl.Connections.Invalidate();
                await RefreshAsync(forceLive: true);
            }
            catch (Exception ex) { _ctrl.RaiseToast(ex.Message, true); }
            finally { _closeAllCmd.IsEnabled = true; }
        };

        _cmdBar.PrimaryCommands.Add(_pauseCmd);
        _cmdBar.PrimaryCommands.Add(_resetCmd);
        _cmdBar.PrimaryCommands.Add(_closeFilteredCmd);
        _cmdBar.PrimaryCommands.Add(_clearClosedCmd);
        _cmdBar.PrimaryCommands.Add(_closeAllSep);
        _cmdBar.PrimaryCommands.Add(_closeAllCmd);

        _modeHeaderGrid = new Grid { ColumnSpacing = 8, RowSpacing = 4 };
        _modeHeaderGrid.Children.Add(_viewModeBar);
        _modeHeaderGrid.Children.Add(_cmdBar);

        // Row 2: Search & Multi-Dimension Filters
        _searchBox = UiKit.CreateSearchBox(I18n.T("conns.searchPlaceholder", _ctrl.Store.GetSettings().Language), 220);
        _searchBox.TextChanged += (_, _) => { if (!_suppressFilterEvents) ReapplyCurrentSnapshot(); };
        _searchBox.QuerySubmitted += (_, _) => { if (!_suppressFilterEvents) ReapplyCurrentSnapshot(); };

        _netDropDown.Content = _netDropLabel;
        var netMenu = new MenuFlyout { Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft };
        void OnNetClick(object s, RoutedEventArgs e)
        {
            if (s is RadioMenuFlyoutItem { Tag: string v }) { _netFilter = v; ReapplyCurrentSnapshot(); }
        }
        _netAllItem.Click += OnNetClick;
        _netTcpItem.Click += OnNetClick;
        _netUdpItem.Click += OnNetClick;
        netMenu.Items.Add(_netAllItem);
        netMenu.Items.Add(_netTcpItem);
        netMenu.Items.Add(_netUdpItem);
        _netDropDown.Flyout = netMenu;

        _routeDropDown.Content = _routeDropLabel;
        var routeMenu = new MenuFlyout { Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft };
        void OnRouteClick(object s, RoutedEventArgs e)
        {
            if (s is RadioMenuFlyoutItem { Tag: string v }) { _routeFilter = v; ReapplyCurrentSnapshot(); }
        }
        _routeAllItem.Click += OnRouteClick;
        _routeProxyItem.Click += OnRouteClick;
        _routeDirectItem.Click += OnRouteClick;
        _routeRejectItem.Click += OnRouteClick;
        routeMenu.Items.Add(_routeAllItem);
        routeMenu.Items.Add(_routeProxyItem);
        routeMenu.Items.Add(_routeDirectItem);
        routeMenu.Items.Add(_routeRejectItem);
        _routeDropDown.Flyout = routeMenu;

        _outboundDropDown.Content = _outboundDropLabel;
        _outboundMenu.Opening += (_, _) => PopulateOutboundFilterFlyout();
        _outboundDropDown.Flyout = _outboundMenu;

        // Sort Controls (Active / Closed)
        _sortDropDown.Content = _sortDropLabel;
        var sortMenu = new MenuFlyout { Placement = FlyoutPlacementMode.BottomEdgeAlignedRight };
        void OnSortClick(object s, RoutedEventArgs e)
        {
            if (s is RadioMenuFlyoutItem { Tag: string v }) { _sortBy = v; ReapplyCurrentSnapshot(); }
        }
        foreach (var item in new[] { _sortTimeItem, _sortDownRateItem, _sortUpRateItem, _sortDownTotalItem, _sortUpTotalItem, _sortDurationItem })
        {
            item.Click += OnSortClick;
            sortMenu.Items.Add(item);
        }
        _sortDropDown.Flyout = sortMenu;

        _sortDirBtn.Content = _sortDirIcon;
        _sortDirBtn.Click += (_, _) =>
        {
            _sortDesc = !_sortDesc;
            ReapplyCurrentSnapshot();
        };

        _sortControls = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { _sortDropDown, _sortDirBtn }
        };

        // Stats Controls (Statistics tab)
        _groupByDropDown.Content = _groupByDropLabel;
        var groupMenu = new MenuFlyout { Placement = FlyoutPlacementMode.BottomEdgeAlignedRight };
        void OnGroupByClick(object s, RoutedEventArgs e)
        {
            if (s is RadioMenuFlyoutItem { Tag: string v }) { _statsGroupBy = v; ReapplyCurrentSnapshot(); }
        }
        foreach (var item in new[] { _groupOutboundItem, _groupHostItem, _groupRuleItem, _groupProcessItem })
        {
            item.Click += OnGroupByClick;
            groupMenu.Items.Add(item);
        }
        _groupByDropDown.Flyout = groupMenu;

        _statsScopeDropDown.Content = _statsScopeDropLabel;
        var scopeMenu = new MenuFlyout { Placement = FlyoutPlacementMode.BottomEdgeAlignedRight };
        void OnScopeClick(object s, RoutedEventArgs e)
        {
            if (s is RadioMenuFlyoutItem { Tag: string v })
            {
                _statsIncludeClosed = v == "all";
                ReapplyCurrentSnapshot();
            }
        }
        _scopeAllItem.Click += OnScopeClick;
        _scopeActiveItem.Click += OnScopeClick;
        scopeMenu.Items.Add(_scopeAllItem);
        scopeMenu.Items.Add(_scopeActiveItem);
        _statsScopeDropDown.Flyout = scopeMenu;

        _statsControls = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed,
            Children = { _groupByDropDown, _statsScopeDropDown }
        };

        _leftFilters = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { _searchBox, _netDropDown, _routeDropDown, _outboundDropDown }
        };

        _rightControls = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { _sortControls, _statsControls }
        };

        _filterGrid = new Grid { ColumnSpacing = 8, RowSpacing = 8 };
        _filterGrid.Children.Add(_leftFilters);
        _filterGrid.Children.Add(_rightControls);

        // Connection List Repeater (NativeAOT-safe AotItemsVector + pooled rows)
        _rowFactory = new ConnectionRowElementFactory(
            onFilterText: text =>
            {
                _searchBox.Text = text;
                if (_viewMode == "stats")
                    SwitchViewMode("live");
                else
                    ReapplyCurrentSnapshot();
            },
            onFilterOutbound: outbound =>
            {
                _outboundFilter = outbound;
                if (_viewMode == "stats")
                    SwitchViewMode("live");
                else
                    ReapplyCurrentSnapshot();
            },
            onShowDetails: async conn =>
            {
                var isEn = _ctrl.Store.GetSettings().Language == "en";
                try { await AppDialogs.ShowConnectionDetailsDialogAsync(XamlRoot, conn, isEn); }
                catch (Exception ex) { _ctrl.RaiseToast(ex.Message, true); }
            },
            onAddQuickRule: async (matchType, rawValue, target) =>
            {
                try
                {
                    var summary = await _ctrl.AddQuickLocalRuleAsync(matchType, rawValue, target);
                    var isEn = _ctrl.Store.GetSettings().Language == "en";
                    _ctrl.RaiseToast(isEn ? $"Rule added: {summary}" : $"已添加本地规则：{summary}", isError: false);
                }
                catch (OperationSupersededException) { }
                catch (Exception ex) { _ctrl.RaiseToast(ex.Message, true); }
            },
            onCopyText: (text, toastLabel) =>
            {
                CopyToClipboard(text);
                var isEn = _ctrl.Store.GetSettings().Language == "en";
                _ctrl.RaiseToast(isEn ? $"Copied {toastLabel}" : $"已复制{toastLabel}", isError: false);
            },
            onCloseConn: async connId =>
            {
                try
                {
                    await _ctrl.Api.CloseConnectionAsync(connId);
                    _ctrl.Connections.Invalidate();
                    await RefreshAsync(forceLive: true);
                }
                catch { }
            });

        _rowsRepeater = new ItemsRepeater
        {
            Layout = new StackLayout { Spacing = 4 },
            ItemTemplate = _rowFactory
        };
        _rowsRepeater.ElementPrepared += OnRowPrepared;
        _rowsRepeater.ElementClearing += OnRowClearing;

        // Stats Aggregation Repeater (NativeAOT-safe AotItemsVector + pooled rows)
        _statsFactory = new StatsRowElementFactory(OnStatCardClicked);
        _statsRepeater = new ItemsRepeater
        {
            Layout = new StackLayout { Spacing = 6 },
            ItemTemplate = _statsFactory,
            Visibility = Visibility.Collapsed
        };
        _statsRepeater.ElementPrepared += OnStatsRowPrepared;
        _statsRepeater.ElementClearing += OnStatsRowClearing;

        var controlsPanel = UiKit.MakePanel(
            new StackPanel
            {
                Spacing = 4,
                Children = { _modeHeaderGrid, UiKit.MakeHorizontalDivider(), _filterGrid }
            },
            new Thickness(10, 2, 8, 6));

        var root = new StackPanel { Spacing = 8 };
        EntranceNavigationTransitionInfo.SetIsTargetElement(root, true);
        root.Children.Add(_kpiGrid);
        root.Children.Add(controlsPanel);
        root.Children.Add(_emptyHost);
        root.Children.Add(_rowsRepeater);
        root.Children.Add(_statsRepeater);
        Content = root;

        var initLang = _ctrl.Store.GetSettings().Language;
        ApplyResponsiveLayout(ActualWidth > 0 ? ActualWidth : 1024, force: true);
        ApplyStaticLabels(initLang);
        RenderInitialStateSync(initLang);
    }

    private void SwitchViewMode(string targetMode)
    {
        _viewMode = targetMode;
        _suppressFilterEvents = true;
        _viewModeBar.SelectedItem = targetMode switch
        {
            "closed" => _tabClosedItem,
            "stats" => _tabStatsItem,
            _ => _tabLiveItem
        };
        _suppressFilterEvents = false;
        ReapplyCurrentSnapshot();
    }

    private void OnStatCardClicked(ConnectionGroupStat stat)
    {
        _suppressFilterEvents = true;
        if (_statsGroupBy == "outbound")
        {
            if (!string.IsNullOrEmpty(stat.Key) && stat.Key != "-")
                _outboundFilter = stat.Key;
        }
        else if (!string.IsNullOrEmpty(stat.Key))
        {
            _searchBox.Text = stat.Key;
        }
        _suppressFilterEvents = false;
        var nextTab = stat.ActiveCount > 0 ? "live" : "closed";
        SwitchViewMode(nextTab);
    }

    private void PopulateOutboundFilterFlyout()
    {
        var lang = _ctrl.Store.GetSettings().Language;
        var isEn = lang == "en";
        _outboundMenu.Items.Clear();

        var allItem = new RadioMenuFlyoutItem
        {
            GroupName = "ConnOutboundGroup",
            Text = isEn ? "All outbounds" : "全部出站节点",
            IsChecked = string.IsNullOrEmpty(_outboundFilter)
        };
        allItem.Click += (_, _) => { _outboundFilter = ""; ReapplyCurrentSnapshot(); };
        _outboundMenu.Items.Add(allItem);

        var snap = _lastRenderedSnap ?? _ctrl.Connections.LastSnapshot;
        IEnumerable<ConnectionItem> pool = snap == null
            ? []
            : (_viewMode == "closed" ? snap.ClosedRows : snap.Rows.Concat(snap.ClosedRows));

        var outbounds = ConnectionAnalytics.CollectDistinctOutbounds(pool);
        var hasSelectedInPool = string.IsNullOrEmpty(_outboundFilter);

        if (outbounds.Count > 0)
            _outboundMenu.Items.Add(new MenuFlyoutSeparator());

        foreach (var (name, count) in outbounds.Take(32))
        {
            var matched = string.Equals(name, _outboundFilter, StringComparison.OrdinalIgnoreCase);
            if (matched) hasSelectedInPool = true;
            var captured = name;
            var item = new RadioMenuFlyoutItem
            {
                GroupName = "ConnOutboundGroup",
                Text = $"{UiKit.CleanStrategyName(name, lang)} ({count})",
                IsChecked = matched
            };
            item.Click += (_, _) => { _outboundFilter = captured; ReapplyCurrentSnapshot(); };
            _outboundMenu.Items.Add(item);
        }

        if (!hasSelectedInPool && !string.IsNullOrEmpty(_outboundFilter))
        {
            var captured = _outboundFilter;
            var pinned = new RadioMenuFlyoutItem
            {
                GroupName = "ConnOutboundGroup",
                Text = $"{UiKit.CleanStrategyName(captured, lang)} (0)",
                IsChecked = true
            };
            pinned.Click += (_, _) => { _outboundFilter = captured; ReapplyCurrentSnapshot(); };
            _outboundMenu.Items.Add(pinned);
        }
    }

    private void ReapplyCurrentSnapshot()
    {
        var lang = _ctrl.Store.GetSettings().Language;
        ApplyStaticLabels(lang);
        if (_lastRenderedSnap != null)
            ApplySnapshotToUi(_lastRenderedSnap, lang == "en");
        else if (_ctrl.Connections.LastSnapshot is { } cached)
            ApplySnapshotToUi(cached, lang == "en");
    }

    private void OnConnsSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!_initialized) return;
        ApplyResponsiveLayout(e.NewSize.Width, force: false);
    }

    private void ApplyResponsiveLayout(double width, bool force)
    {
        var kpiCompact = width < 620;
        var modeCompact = width < 640;
        var filterCompact = width < 720;
        _searchBox.Width = width < 720 ? 220 : (width < 920 ? 235 : 280);

        if (force || kpiCompact != _isCompactKpi)
        {
            _isCompactKpi = kpiCompact;
            _kpiGrid.ColumnDefinitions.Clear();
            _kpiGrid.RowDefinitions.Clear();

            if (kpiCompact)
            {
                _kpiGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                _kpiGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                _kpiGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                _kpiGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                Grid.SetColumn(_k1, 0); Grid.SetRow(_k1, 0);
                Grid.SetColumn(_k2, 1); Grid.SetRow(_k2, 0);
                Grid.SetColumn(_k3, 0); Grid.SetRow(_k3, 1);
                Grid.SetColumn(_k4, 1); Grid.SetRow(_k4, 1);
            }
            else
            {
                for (var i = 0; i < 4; i++)
                    _kpiGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                Grid.SetColumn(_k1, 0); Grid.SetRow(_k1, 0);
                Grid.SetColumn(_k2, 1); Grid.SetRow(_k2, 0);
                Grid.SetColumn(_k3, 2); Grid.SetRow(_k3, 0);
                Grid.SetColumn(_k4, 3); Grid.SetRow(_k4, 0);
            }
        }

        if (force || modeCompact != _isCompactModeBar)
        {
            _isCompactModeBar = modeCompact;
            _modeHeaderGrid.ColumnDefinitions.Clear();
            _modeHeaderGrid.RowDefinitions.Clear();

            if (modeCompact)
            {
                _modeHeaderGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                _modeHeaderGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                Grid.SetColumn(_viewModeBar, 0); Grid.SetRow(_viewModeBar, 0);
                Grid.SetColumn(_cmdBar, 0); Grid.SetRow(_cmdBar, 1);
            }
            else
            {
                _modeHeaderGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                _modeHeaderGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                Grid.SetColumn(_viewModeBar, 0); Grid.SetRow(_viewModeBar, 0);
                Grid.SetColumn(_cmdBar, 1); Grid.SetRow(_cmdBar, 0);
            }
        }

        if (force || filterCompact != _isCompactFilterBar)
        {
            _isCompactFilterBar = filterCompact;
            _filterGrid.ColumnDefinitions.Clear();
            _filterGrid.RowDefinitions.Clear();

            if (filterCompact)
            {
                _filterGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                _filterGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                Grid.SetColumn(_leftFilters, 0); Grid.SetRow(_leftFilters, 0);
                Grid.SetColumn(_rightControls, 0); Grid.SetRow(_rightControls, 1);
                _rightControls.HorizontalAlignment = HorizontalAlignment.Left;
            }
            else
            {
                _filterGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                _filterGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                Grid.SetColumn(_leftFilters, 0); Grid.SetRow(_leftFilters, 0);
                Grid.SetColumn(_rightControls, 1); Grid.SetRow(_rightControls, 0);
                _rightControls.HorizontalAlignment = HorizontalAlignment.Right;
            }
        }
    }

    private void ApplyStaticLabels(string lang)
    {
        var isEn = lang == "en";
        var activeCount = _lastRenderedSnap?.TotalConnections ?? 0;
        var closedCount = _lastRenderedSnap?.ClosedRows.Count ?? 0;

        _tabLiveItem.Text = isEn ? $"Active ({activeCount})" : $"活动连接 ({activeCount})";
        _tabClosedItem.Text = isEn ? $"Closed ({closedCount})" : $"已关闭 ({closedCount})";
        _tabStatsItem.Text = isEn ? "Statistics" : "统计排行";

        _kpiActiveLbl.Text = _viewMode switch
        {
            "closed" => isEn ? "Filtered / Closed" : "筛选 / 已关闭",
            "stats" => isEn ? "Groups / Matched" : "分组数 / 匹配连接",
            _ => isEn ? "Filtered / Active" : "筛选 / 活动连接"
        };
        _kpiProtoLbl.Text = isEn ? "TCP / UDP" : "TCP / UDP 会话";
        _kpiDownLbl.Text = isEn ? "Download Speed / Total" : "实时 / 累计下载";
        _kpiUpLbl.Text = isEn ? "Upload Speed / Total" : "实时 / 累计上传";
        _kpiDownVal.Foreground = UiKit.BrushOf(UiKit.AccessibleSuccessColor());
        _kpiUpVal.Foreground = UiKit.BrushOf(UiKit.AccessibleAccentColor());

        var searchPh = I18n.T("conns.searchPlaceholder", lang);
        _searchBox.PlaceholderText = searchPh;
        AutomationProperties.SetName(_searchBox, searchPh);
        ToolTipService.SetToolTip(_searchBox, $"{searchPh} (Ctrl+F)");

        _netAllItem.Text = I18n.T("conns.allNetworks", lang);
        _netDropLabel.Text = string.IsNullOrEmpty(_netFilter) ? _netAllItem.Text : _netFilter.ToUpperInvariant();
        AutomationProperties.SetName(_netDropDown, isEn ? "Protocol filter" : "网络协议筛选");

        _routeAllItem.Text = I18n.T("conns.allRoutes", lang);
        _routeProxyItem.Text = isEn ? "Proxy" : "代理";
        _routeDirectItem.Text = isEn ? "Direct" : "直连";
        _routeRejectItem.Text = isEn ? "Reject" : "拒绝";
        _routeDropLabel.Text = _routeFilter switch
        {
            "proxy" => _routeProxyItem.Text,
            "direct" => _routeDirectItem.Text,
            "reject" => _routeRejectItem.Text,
            _ => _routeAllItem.Text
        };
        AutomationProperties.SetName(_routeDropDown, isEn ? "Outbound route filter" : "出站路由筛选");

        _outboundDropLabel.Text = string.IsNullOrEmpty(_outboundFilter)
            ? (isEn ? "All nodes" : "全部节点")
            : UiKit.CleanStrategyName(_outboundFilter, lang);
        AutomationProperties.SetName(_outboundDropDown, isEn ? "Outbound node filter" : "出站节点筛选");

        // Sort controls labels
        _sortTimeItem.Text = isEn ? "Newest" : "最新时间";
        _sortDownRateItem.Text = isEn ? "Download Speed" : "下载速率";
        _sortUpRateItem.Text = isEn ? "Upload Speed" : "上传速率";
        _sortDownTotalItem.Text = isEn ? "Total Download" : "累计下载";
        _sortUpTotalItem.Text = isEn ? "Total Upload" : "累计上传";
        _sortDurationItem.Text = isEn ? "Duration" : "连接时长";
        _sortDropLabel.Text = _sortBy switch
        {
            "downRate" => _sortDownRateItem.Text,
            "upRate" => _sortUpRateItem.Text,
            "downTotal" => _sortDownTotalItem.Text,
            "upTotal" => _sortUpTotalItem.Text,
            "duration" => _sortDurationItem.Text,
            _ => _sortTimeItem.Text
        };
        _sortDirIcon.Glyph = _sortDesc ? "\uE74B" : "\uE74A";
        var dirTip = _sortDesc ? (isEn ? "Descending" : "降序排列") : (isEn ? "Ascending" : "升序排列");
        AutomationProperties.SetName(_sortDirBtn, dirTip);
        ToolTipService.SetToolTip(_sortDirBtn, dirTip);

        // Stats dimension & scope labels
        _groupOutboundItem.Text = isEn ? "By Outbound" : "按出站节点";
        _groupHostItem.Text = isEn ? "By Host" : "按目标主机";
        _groupRuleItem.Text = isEn ? "By Rule" : "按命中规则";
        _groupProcessItem.Text = isEn ? "By Process" : "按来源进程";
        _groupByDropLabel.Text = _statsGroupBy switch
        {
            "host" => _groupHostItem.Text,
            "rule" => _groupRuleItem.Text,
            "process" => _groupProcessItem.Text,
            _ => _groupOutboundItem.Text
        };

        _scopeAllItem.Text = isEn ? "All Session" : "全部会话";
        _scopeActiveItem.Text = isEn ? "Active Only" : "仅活动连接";
        _statsScopeDropLabel.Text = _statsIncludeClosed ? _scopeAllItem.Text : _scopeActiveItem.Text;

        var isStats = _viewMode == "stats";
        _sortControls.Visibility = isStats ? Visibility.Collapsed : Visibility.Visible;
        _statsControls.Visibility = isStats ? Visibility.Visible : Visibility.Collapsed;

        _pauseCmd.Label = _pauseCmd.IsChecked == true ? (isEn ? "Paused" : "已暂停") : (isEn ? "Pause" : "暂停");
        _resetCmd.Label = I18n.T("conns.reset", lang);
        _closeFilteredCmd.Label = I18n.T("conns.closeMatches", lang);
        _clearClosedCmd.Label = isEn ? "Clear History" : "清空历史";
        _closeAllCmd.Label = I18n.T("conns.closeAll", lang);
    }

    public void SetPollingActive(bool active, bool clearCache = false)
    {
        if (!_initialized || _pollTimer == null) return;
        if (active)
        {
            _pauseCmd.IsChecked = false;
            _pollTimer.Start();
        }
        else
        {
            _refreshSeq++;
            _pollTimer.Stop();
            if (clearCache)
                _ctrl.Connections.ClearLastSnapshot();
            _currentFiltered = [];
            _currentStats = [];
            _lastRenderedSnap = null;
            _lastRenderedFilterKey = "";
            _boundRowsCount = -1;
            _boundStatsCount = -1;
            _rowsRepeater.ItemsSource = null;
            _statsRepeater.ItemsSource = null;
            _rowFactory.TrimPool();
            _statsFactory.TrimPool();
        }
    }

    private void RenderInitialStateSync(string lang)
    {
        if (!_ctrl.Core.IsRunning)
        {
            ApplyStoppedState(lang == "en");
            return;
        }
        if (_ctrl.Connections.LastSnapshot is { } cached)
            ApplySnapshotToUi(cached, lang == "en");
    }

    private void ApplyStoppedState(bool isEn)
    {
        _kpiActiveVal.Text = "0";
        _kpiProtoVal.Text = "0 / 0";
        _kpiDownVal.Text = "↓ 0 B/s";
        _kpiDownSub.Text = "· 0 B";
        _kpiUpVal.Text = "↑ 0 B/s";
        _kpiUpSub.Text = "· 0 B";
        _currentFiltered = [];
        _currentStats = [];
        _lastRenderedSnap = null;
        _lastRenderedFilterKey = "";
        _boundRowsCount = -1;
        _boundStatsCount = -1;
        _rowsRepeater.ItemsSource = null;
        _rowsRepeater.Visibility = Visibility.Collapsed;
        _statsRepeater.ItemsSource = null;
        _statsRepeater.Visibility = Visibility.Collapsed;
        _rowFactory.TrimPool();
        _statsFactory.TrimPool();
        _closeFilteredCmd.Visibility = Visibility.Collapsed;
        _clearClosedCmd.Visibility = Visibility.Collapsed;
        _emptyHost.Child = UiKit.MakePanel(new TextBlock
        {
            Text = isEn ? "Core is not running. Start it to inspect active connections." : "内核尚未运行，启动后可实时查看活动网络连接。",
            Foreground = UiKit.SubtleTextBrush(),
            FontSize = 12.5
        });
        _emptyHost.Visibility = Visibility.Visible;
        ApplyStaticLabels(isEn ? "en" : "zh");
    }

    private void ApplySnapshotToUi(ConnectionSnapshotView snap, bool isEn)
    {
        var q = _searchBox.Text.Trim();
        var filterKey = $"{snap.Sequence}|{isEn}|{UiKit.IsDarkTheme}|{UiKit.IsHighContrast}|{_viewMode}|{q}|{_netFilter}|{_routeFilter}|{_outboundFilter}|{_sortBy}|{_sortDesc}|{_statsGroupBy}|{_statsIncludeClosed}";
        if (ReferenceEquals(snap, _lastRenderedSnap) && filterKey == _lastRenderedFilterKey)
            return;
        _lastRenderedSnap = snap;
        _lastRenderedFilterKey = filterKey;
        _lastRenderUtc = DateTimeOffset.UtcNow;

        ApplyStaticLabels(isEn ? "en" : "zh");

        var hasFilter = !string.IsNullOrEmpty(q) ||
                        !string.IsNullOrEmpty(_netFilter) ||
                        !string.IsNullOrEmpty(_routeFilter) ||
                        !string.IsNullOrEmpty(_outboundFilter);

        _resetCmd.Visibility = hasFilter ? Visibility.Visible : Visibility.Collapsed;
        _closeAllSep.Visibility = _viewMode == "live" ? Visibility.Visible : Visibility.Collapsed;
        _closeAllCmd.Visibility = _viewMode == "live" ? Visibility.Visible : Visibility.Collapsed;
        _clearClosedCmd.Visibility = _viewMode == "closed" && snap.ClosedRows.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        _kpiDownVal.Text = $"↓ {I18n.FormatRate(snap.TotalDownRate)}";
        _kpiDownSub.Text = $"· {I18n.FormatBytes(snap.Down)}";
        _kpiUpVal.Text = $"↑ {I18n.FormatRate(snap.TotalUpRate)}";
        _kpiUpSub.Text = $"· {I18n.FormatBytes(snap.Up)}";

        if (_viewMode == "stats")
        {
            _closeFilteredCmd.Visibility = Visibility.Collapsed;
            if (_boundRowsCount >= 0)
            {
                _boundRowsCount = -1;
                _rowsRepeater.ItemsSource = null;
            }
            _rowsRepeater.Visibility = Visibility.Collapsed;

            _currentStats = ConnectionAnalytics.Aggregate(
                snap.Rows,
                snap.ClosedRows,
                _statsIncludeClosed,
                _statsGroupBy,
                q,
                _netFilter,
                _routeFilter,
                _outboundFilter);

            var matchedConns = _currentStats.Sum(s => s.ConnectionCount);
            var scopeRows = _statsIncludeClosed ? snap.Rows.Concat(snap.ClosedRows) : snap.Rows;
            var filteredScope = scopeRows.Where(c => ConnectionAnalytics.MatchesFilters(c, q, _netFilter, _routeFilter, _outboundFilter)).ToList();
            var tcpCount = filteredScope.Count(c => string.Equals(c.Metadata.Network, "tcp", StringComparison.OrdinalIgnoreCase));
            var udpCount = filteredScope.Count - tcpCount;
            _kpiActiveVal.Text = $"{_currentStats.Count} / {matchedConns}";
            _kpiProtoVal.Text = $"{tcpCount} / {udpCount}";

            if (_currentStats.Count == 0)
            {
                _boundStatsCount = -1;
                _statsRepeater.ItemsSource = null;
                _statsRepeater.Visibility = Visibility.Collapsed;
                _emptyHost.Child = UiKit.MakePanel(new TextBlock
                {
                    Text = isEn ? "No connections available to aggregate." : "暂无可供统计汇总的连接记录。",
                    Foreground = UiKit.SubtleTextBrush(),
                    FontSize = 12.5
                });
                _emptyHost.Visibility = Visibility.Visible;
                return;
            }

            _emptyHost.Visibility = Visibility.Collapsed;
            _statsRepeater.Visibility = Visibility.Visible;
            var lang = isEn ? "en" : "zh";
            if (_boundStatsCount == _currentStats.Count)
            {
                // Update realized rows in-place so the ranking bars never flicker on periodic refresh
                for (var i = 0; i < _currentStats.Count; i++)
                {
                    if (_statsRepeater.TryGetElement(i) is StatsRowControl row)
                        row.Bind(i + 1, _currentStats[i], _statsGroupBy, lang);
                }
            }
            else
            {
                _boundStatsCount = _currentStats.Count;
                _statsRepeater.ItemsSource = AotItemsVector.FromCount(_currentStats.Count);
            }
            return;
        }

        if (_boundStatsCount >= 0)
        {
            _boundStatsCount = -1;
            _statsRepeater.ItemsSource = null;
        }
        _statsRepeater.Visibility = Visibility.Collapsed;

        var sourceRows = _viewMode == "closed" ? snap.ClosedRows : snap.Rows;
        var filtered = sourceRows.Where(c => ConnectionAnalytics.MatchesFilters(c, q, _netFilter, _routeFilter, _outboundFilter));
        var effectiveSort = _viewMode == "closed" && _sortBy is "downRate" or "upRate"
            ? (_sortBy == "downRate" ? "downTotal" : "upTotal")
            : _sortBy;
        _currentFiltered = ConnectionAnalytics.SortConnections(filtered, effectiveSort, _sortDesc, _lastRenderUtc);

        _closeFilteredCmd.Visibility = _viewMode == "live" && hasFilter && _currentFiltered.Count > 0
            ? Visibility.Visible
            : Visibility.Collapsed;

        var rowTcp = _currentFiltered.Count(c => string.Equals(c.Metadata.Network, "tcp", StringComparison.OrdinalIgnoreCase));
        var rowUdp = _currentFiltered.Count - rowTcp;
        var totalDenominator = _viewMode == "closed" ? snap.ClosedRows.Count : snap.TotalConnections;
        _kpiActiveVal.Text = $"{_currentFiltered.Count} / {totalDenominator}";
        _kpiProtoVal.Text = $"{rowTcp} / {rowUdp}";

        if (_currentFiltered.Count == 0)
        {
            _boundRowsCount = -1;
            _rowsRepeater.ItemsSource = null;
            _rowsRepeater.Visibility = Visibility.Collapsed;
            _emptyHost.Child = UiKit.MakePanel(new TextBlock
            {
                Text = _viewMode == "closed"
                    ? (isEn ? "No closed connection history yet." : "暂无已关闭的连接历史记录。")
                    : (isEn ? "No matching connections." : "未找到匹配当前筛选条件的连接。"),
                Foreground = UiKit.SubtleTextBrush(),
                FontSize = 12.5
            });
            _emptyHost.Visibility = Visibility.Visible;
            return;
        }

        _emptyHost.Visibility = Visibility.Collapsed;
        _rowsRepeater.Visibility = Visibility.Visible;
        if (_boundRowsCount == _currentFiltered.Count)
        {
            for (var i = 0; i < _currentFiltered.Count; i++)
            {
                if (_rowsRepeater.TryGetElement(i) is ConnectionRowControl row)
                    row.Bind(_currentFiltered[i], isEn, _lastRenderUtc);
            }
        }
        else
        {
            _boundRowsCount = _currentFiltered.Count;
            _rowsRepeater.ItemsSource = AotItemsVector.FromCount(_currentFiltered.Count);
        }
    }

    public async Task RefreshAsync(bool forceLive = false)
    {
        if (!_initialized || !_isActive) return;
        var seq = ++_refreshSeq;
        var lang = _ctrl.Store.GetSettings().Language;
        var isEn = lang == "en";
        ApplyStaticLabels(lang);

        if (!_ctrl.Core.IsRunning)
        {
            ApplyStoppedState(isEn);
            return;
        }

        // In Pause mode, apply local filter/sort/tab changes to the frozen snapshot without hitting the API
        if (_pauseCmd.IsChecked == true && !forceLive)
        {
            if (_lastRenderedSnap != null)
                ApplySnapshotToUi(_lastRenderedSnap, isEn);
            return;
        }

        ConnectionSnapshotView snap;
        try
        {
            snap = await _ctrl.Connections.GetSnapshotAsync();
        }
        catch
        {
            return;
        }
        if (seq != _refreshSeq || !_isActive) return;

        // 1.0s live interval for responsive speed/short-connection tracking; back off when busy or in low-power state
        if (_pollTimer != null)
        {
            var baseSec = snap.TotalConnections > ConnectionSnapshotService.MaxUiConnections ? 2.0 : 1.0;
            _pollTimer.Interval = TimeSpan.FromSeconds(App.CurrentApp.IsLowPowerState ? baseSec * 2.0 : baseSec);
        }

        ApplySnapshotToUi(snap, isEn);
    }

    private void OnRowPrepared(ItemsRepeater sender, ItemsRepeaterElementPreparedEventArgs args)
    {
        if (args.Element is ConnectionRowControl row && args.Index >= 0 && args.Index < _currentFiltered.Count)
            row.Bind(_currentFiltered[args.Index], _ctrl.Store.GetSettings().Language == "en", _lastRenderUtc);
    }

    private static void OnRowClearing(ItemsRepeater sender, ItemsRepeaterElementClearingEventArgs args)
    {
        if (args.Element is ConnectionRowControl row)
            row.Clear();
    }

    private void OnStatsRowPrepared(ItemsRepeater sender, ItemsRepeaterElementPreparedEventArgs args)
    {
        if (args.Element is StatsRowControl row && args.Index >= 0 && args.Index < _currentStats.Count)
            row.Bind(args.Index + 1, _currentStats[args.Index], _statsGroupBy, _ctrl.Store.GetSettings().Language);
    }

    private static void OnStatsRowClearing(ItemsRepeater sender, ItemsRepeaterElementClearingEventArgs args)
    {
        if (args.Element is StatsRowControl row)
            row.Clear();
    }

    private static void CopyToClipboard(string text)
    {
        if (string.IsNullOrEmpty(text)) return;
        try
        {
            var dp = new DataPackage();
            dp.SetText(text);
            Clipboard.SetContent(dp);
        }
        catch { }
    }

    private sealed partial class ConnectionRowElementFactory : IElementFactory
    {
        private readonly Action<string> _onFilterText;
        private readonly Action<string> _onFilterOutbound;
        private readonly Func<ConnectionItem, Task> _onShowDetails;
        private readonly Func<string, string, string, Task> _onAddQuickRule;
        private readonly Action<string, string> _onCopyText;
        private readonly Func<string, Task> _onCloseConn;
        private readonly Stack<ConnectionRowControl> _pool = new();

        // Single shared MenuFlyout across all rows to avoid per-row native XAML COM peer multiplication
        private readonly MenuFlyout _ctxFlyout = new();
        private readonly MenuFlyoutItem _ctxDetailsItem = new();
        private readonly MenuFlyoutItem _ctxCopyHostItem = new();
        private readonly MenuFlyoutItem _ctxCopyEndpointItem = new();
        private readonly MenuFlyoutItem _ctxCopyRuleItem = new();
        private readonly MenuFlyoutItem _ctxCopyProcPathItem = new();
        private readonly MenuFlyoutItem _ctxFilterHostItem = new();
        private readonly MenuFlyoutItem _ctxFilterOutboundItem = new();
        private readonly MenuFlyoutItem _ctxFilterProcItem = new();
        private readonly MenuFlyoutSubItem _ctxRuleSubMenu = new();
        private readonly MenuFlyoutItem _ctxRuleHostProxy = new();
        private readonly MenuFlyoutItem _ctxRuleHostDirect = new();
        private readonly MenuFlyoutItem _ctxRuleHostReject = new();
        private readonly MenuFlyoutSeparator _ctxRuleProcSep = new();
        private readonly MenuFlyoutItem _ctxRuleProcProxy = new();
        private readonly MenuFlyoutItem _ctxRuleProcDirect = new();
        private readonly MenuFlyoutItem _ctxRuleProcReject = new();
        private readonly MenuFlyoutSeparator _ctxCloseSep = new();
        private readonly MenuFlyoutItem _ctxCloseItem = new();

        private ConnectionItem? _ctxSnapConn;
        private bool _ctxSnapIsEn;
        private string _ctxSnapHostOrIp = "";
        private string _ctxSnapEndpoint = "";
        private string _ctxSnapOutbound = "";
        private string _ctxSnapProc = "";
        private string _ctxSnapHostMatchType = "";
        private string _ctxSnapHostMatchVal = "";

        public ConnectionRowElementFactory(
            Action<string> onFilterText,
            Action<string> onFilterOutbound,
            Func<ConnectionItem, Task> onShowDetails,
            Func<string, string, string, Task> onAddQuickRule,
            Action<string, string> onCopyText,
            Func<string, Task> onCloseConn)
        {
            _onFilterText = onFilterText;
            _onFilterOutbound = onFilterOutbound;
            _onShowDetails = onShowDetails;
            _onAddQuickRule = onAddQuickRule;
            _onCopyText = onCopyText;
            _onCloseConn = onCloseConn;

            _ctxRuleSubMenu.Items.Add(_ctxRuleHostProxy);
            _ctxRuleSubMenu.Items.Add(_ctxRuleHostDirect);
            _ctxRuleSubMenu.Items.Add(_ctxRuleHostReject);
            _ctxRuleSubMenu.Items.Add(_ctxRuleProcSep);
            _ctxRuleSubMenu.Items.Add(_ctxRuleProcProxy);
            _ctxRuleSubMenu.Items.Add(_ctxRuleProcDirect);
            _ctxRuleSubMenu.Items.Add(_ctxRuleProcReject);

            _ctxFlyout.Items.Add(_ctxDetailsItem);
            _ctxFlyout.Items.Add(new MenuFlyoutSeparator());
            _ctxFlyout.Items.Add(_ctxCopyHostItem);
            _ctxFlyout.Items.Add(_ctxCopyEndpointItem);
            _ctxFlyout.Items.Add(_ctxCopyRuleItem);
            _ctxFlyout.Items.Add(_ctxCopyProcPathItem);
            _ctxFlyout.Items.Add(new MenuFlyoutSeparator());
            _ctxFlyout.Items.Add(_ctxFilterHostItem);
            _ctxFlyout.Items.Add(_ctxFilterOutboundItem);
            _ctxFlyout.Items.Add(_ctxFilterProcItem);
            _ctxFlyout.Items.Add(new MenuFlyoutSeparator());
            _ctxFlyout.Items.Add(_ctxRuleSubMenu);
            _ctxFlyout.Items.Add(_ctxCloseSep);
            _ctxFlyout.Items.Add(_ctxCloseItem);

            _ctxDetailsItem.Click += async (_, _) => { if (_ctxSnapConn is { } c) await _onShowDetails(c); };
            _ctxCopyHostItem.Click += (_, _) => _onCopyText(_ctxSnapHostOrIp, _ctxSnapIsEn ? "host" : "域名/IP");
            _ctxCopyEndpointItem.Click += (_, _) => _onCopyText(_ctxSnapEndpoint, _ctxSnapIsEn ? "endpoint" : "目标端点");
            _ctxCopyRuleItem.Click += (_, _) => { if (_ctxSnapConn != null) _onCopyText(_ctxSnapConn.Rule, _ctxSnapIsEn ? "rule" : "规则"); };
            _ctxCopyProcPathItem.Click += (_, _) => { if (_ctxSnapConn != null) _onCopyText(_ctxSnapConn.Metadata.ProcessPath, _ctxSnapIsEn ? "process path" : "进程路径"); };
            _ctxFilterHostItem.Click += (_, _) => { if (!string.IsNullOrEmpty(_ctxSnapHostOrIp)) _onFilterText(_ctxSnapHostOrIp); };
            _ctxFilterOutboundItem.Click += (_, _) => { if (!string.IsNullOrEmpty(_ctxSnapOutbound)) _onFilterOutbound(_ctxSnapOutbound); };
            _ctxFilterProcItem.Click += (_, _) => { if (!string.IsNullOrEmpty(_ctxSnapProc)) _onFilterText(_ctxSnapProc); };

            _ctxRuleHostProxy.Click += async (_, _) => { if (!string.IsNullOrEmpty(_ctxSnapHostMatchVal)) await _onAddQuickRule(_ctxSnapHostMatchType, _ctxSnapHostMatchVal, "proxy"); };
            _ctxRuleHostDirect.Click += async (_, _) => { if (!string.IsNullOrEmpty(_ctxSnapHostMatchVal)) await _onAddQuickRule(_ctxSnapHostMatchType, _ctxSnapHostMatchVal, "direct"); };
            _ctxRuleHostReject.Click += async (_, _) => { if (!string.IsNullOrEmpty(_ctxSnapHostMatchVal)) await _onAddQuickRule(_ctxSnapHostMatchType, _ctxSnapHostMatchVal, "reject"); };

            _ctxRuleProcProxy.Click += async (_, _) => { if (!string.IsNullOrEmpty(_ctxSnapProc)) await _onAddQuickRule("process_name", _ctxSnapProc, "proxy"); };
            _ctxRuleProcDirect.Click += async (_, _) => { if (!string.IsNullOrEmpty(_ctxSnapProc)) await _onAddQuickRule("process_name", _ctxSnapProc, "direct"); };
            _ctxRuleProcReject.Click += async (_, _) => { if (!string.IsNullOrEmpty(_ctxSnapProc)) await _onAddQuickRule("process_name", _ctxSnapProc, "reject"); };

            _ctxCloseItem.Click += async (_, _) => { if (_ctxSnapConn is { ClosedAtUnixMs: 0, Id.Length: > 0 } c) await _onCloseConn(c.Id); };
        }

        public UIElement GetElement(ElementFactoryGetArgs args) =>
            _pool.Count > 0
                ? _pool.Pop()
                : new ConnectionRowControl(_onFilterText, _onShowDetails, _onCloseConn, ShowContextMenu);

        public void RecycleElement(ElementFactoryRecycleArgs args)
        {
            if (args.Element is ConnectionRowControl row)
            {
                row.Clear();
                if (_pool.Count < 16)
                    _pool.Push(row);
            }
        }

        public void TrimPool() => _pool.Clear();

        private void ShowContextMenu(ConnectionRowControl row, FrameworkElement target, ContextRequestedEventArgs args)
        {
            var conn = row.BoundConn;
            if (conn == null) return;

            var isEn = row.BoundIsEn;
            _ctxSnapConn = conn;
            _ctxSnapIsEn = isEn;
            _ctxSnapHostOrIp = ConnectionAnalytics.GetHostOrIp(conn);
            _ctxSnapEndpoint = string.IsNullOrEmpty(conn.Metadata.DestinationPort)
                ? _ctxSnapHostOrIp
                : $"{_ctxSnapHostOrIp}:{conn.Metadata.DestinationPort}";
            _ctxSnapOutbound = ConnectionAnalytics.GetPrimaryOutbound(conn);
            _ctxSnapProc = ConnectionAnalytics.GetProcessName(conn);

            _ctxDetailsItem.Text = isEn ? "Connection Details" : "查看连接详情";
            _ctxCopyHostItem.Text = isEn ? "Copy Host / IP" : "复制域名 / IP";
            _ctxCopyEndpointItem.Text = isEn ? "Copy Endpoint (Host:Port)" : "复制目标端点与端口";
            _ctxCopyRuleItem.Text = isEn ? "Copy Matched Rule" : "复制命中规则";
            _ctxCopyProcPathItem.Text = isEn ? "Copy Process Path" : "复制进程路径";
            _ctxCopyProcPathItem.Visibility = string.IsNullOrEmpty(conn.Metadata.ProcessPath) ? Visibility.Collapsed : Visibility.Visible;

            _ctxFilterHostItem.Text = isEn ? "Filter by This Host" : "仅看此主机连接";
            _ctxFilterOutboundItem.Text = isEn ? $"Filter by Outbound ({UiKit.CleanStrategyName(_ctxSnapOutbound, "en")})" : $"仅看此出站 ({UiKit.CleanStrategyName(_ctxSnapOutbound, "zh")})";
            _ctxFilterOutboundItem.Visibility = string.IsNullOrEmpty(_ctxSnapOutbound) || _ctxSnapOutbound == "-" ? Visibility.Collapsed : Visibility.Visible;
            _ctxFilterProcItem.Text = isEn ? $"Filter by Process ({_ctxSnapProc})" : $"仅看此进程 ({_ctxSnapProc})";
            _ctxFilterProcItem.Visibility = string.IsNullOrEmpty(_ctxSnapProc) ? Visibility.Collapsed : Visibility.Visible;

            _ctxRuleSubMenu.Text = isEn ? "Add Local Routing Rule" : "添加本地分流规则";
            if (ConnectionAnalytics.IsDomainHost(conn.Metadata.Host, out var domain))
            {
                _ctxSnapHostMatchType = "domain_suffix";
                _ctxSnapHostMatchVal = domain;
                _ctxRuleHostProxy.Text = isEn ? $"Domain → Proxy ({domain})" : $"域名后缀 → 代理 ({domain})";
                _ctxRuleHostDirect.Text = isEn ? $"Domain → Direct ({domain})" : $"域名后缀 → 直连 ({domain})";
                _ctxRuleHostReject.Text = isEn ? $"Domain → Reject ({domain})" : $"域名后缀 → 拒绝 ({domain})";
                _ctxRuleHostProxy.Visibility = Visibility.Visible;
                _ctxRuleHostDirect.Visibility = Visibility.Visible;
                _ctxRuleHostReject.Visibility = Visibility.Visible;
            }
            else if (ConnectionAnalytics.TryNormalizeIp(conn.Metadata.DestinationIp, out var ip) && ip != null)
            {
                _ctxSnapHostMatchType = "ip_cidr";
                _ctxSnapHostMatchVal = ip.ToString();
                _ctxRuleHostProxy.Text = isEn ? $"IP-CIDR → Proxy ({ip})" : $"目标 IP → 代理 ({ip})";
                _ctxRuleHostDirect.Text = isEn ? $"IP-CIDR → Direct ({ip})" : $"目标 IP → 直连 ({ip})";
                _ctxRuleHostReject.Text = isEn ? $"IP-CIDR → Reject ({ip})" : $"目标 IP → 拒绝 ({ip})";
                _ctxRuleHostProxy.Visibility = Visibility.Visible;
                _ctxRuleHostDirect.Visibility = Visibility.Visible;
                _ctxRuleHostReject.Visibility = Visibility.Visible;
            }
            else
            {
                _ctxSnapHostMatchType = "";
                _ctxSnapHostMatchVal = "";
                _ctxRuleHostProxy.Visibility = Visibility.Collapsed;
                _ctxRuleHostDirect.Visibility = Visibility.Collapsed;
                _ctxRuleHostReject.Visibility = Visibility.Collapsed;
            }

            var hasHostRule = !string.IsNullOrEmpty(_ctxSnapHostMatchVal);
            var hasProcRule = !string.IsNullOrEmpty(_ctxSnapProc);
            _ctxRuleProcSep.Visibility = hasHostRule && hasProcRule ? Visibility.Visible : Visibility.Collapsed;
            _ctxRuleProcProxy.Visibility = hasProcRule ? Visibility.Visible : Visibility.Collapsed;
            _ctxRuleProcDirect.Visibility = hasProcRule ? Visibility.Visible : Visibility.Collapsed;
            _ctxRuleProcReject.Visibility = hasProcRule ? Visibility.Visible : Visibility.Collapsed;
            if (hasProcRule)
            {
                _ctxRuleProcProxy.Text = isEn ? $"Process → Proxy ({_ctxSnapProc})" : $"进程规则 → 代理 ({_ctxSnapProc})";
                _ctxRuleProcDirect.Text = isEn ? $"Process → Direct ({_ctxSnapProc})" : $"进程规则 → 直连 ({_ctxSnapProc})";
                _ctxRuleProcReject.Text = isEn ? $"Process → Reject ({_ctxSnapProc})" : $"进程规则 → 拒绝 ({_ctxSnapProc})";
            }
            _ctxRuleSubMenu.Visibility = hasHostRule || hasProcRule ? Visibility.Visible : Visibility.Collapsed;

            var canClose = conn.ClosedAtUnixMs == 0 && !string.IsNullOrEmpty(conn.Id);
            _ctxCloseSep.Visibility = canClose ? Visibility.Visible : Visibility.Collapsed;
            _ctxCloseItem.Visibility = canClose ? Visibility.Visible : Visibility.Collapsed;
            _ctxCloseItem.Text = isEn ? "Close Connection" : "断开此连接";

            if (args.TryGetPosition(target, out var pt))
                _ctxFlyout.ShowAt(target, pt);
            else
                _ctxFlyout.ShowAt(target);
            args.Handled = true;
        }
    }

    private sealed partial class ConnectionRowControl : UserControl
    {
        private readonly Border _routePillHost = new() { VerticalAlignment = VerticalAlignment.Center };
        private readonly Border _netBadgeHost = new() { VerticalAlignment = VerticalAlignment.Center };
        private readonly Border _closedBadgeHost = new() { VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed };
        private readonly HyperlinkButton _hostBtn = new() { Padding = new Thickness(0), FontSize = 13, FontWeight = FontWeights.SemiBold };
        private readonly TextBlock _durationText = new() { FontSize = 11, FontFamily = UiKit.MonoFontFamily, Foreground = UiKit.SubtleTextBrush(), VerticalAlignment = VerticalAlignment.Center };
        private readonly TextBlock _ruleText = new() { FontSize = 11.5, Foreground = UiKit.SubtleTextBrush(), TextTrimming = TextTrimming.CharacterEllipsis };
        private readonly TextBlock _chainText = new() { FontSize = 12, Foreground = UiKit.PrimaryTextBrush(), TextTrimming = TextTrimming.CharacterEllipsis, HorizontalAlignment = HorizontalAlignment.Right };
        private readonly TextBlock _trafficText = new() { FontSize = 11, FontFamily = UiKit.MonoFontFamily, Foreground = UiKit.SubtleTextBrush(), HorizontalAlignment = HorizontalAlignment.Right };
        private readonly Button _actionBtn;
        private readonly FontIcon _actionIcon = UiKit.FluentIcon("\uE711", 10);

        private ConnectionItem? _boundConn;
        private bool _boundIsEn;
        private string _boundHost = "";
        private string _boundId = "";
        private bool _boundIsClosed;
        private string _lastRouteBadgeKey = "";
        private string _lastNetBadgeKey = "";
        private string _lastClosedBadgeKey = "";
        private string _lastEndpoint = "";
        private string _lastActionKey = "";

        internal ConnectionItem? BoundConn => _boundConn;
        internal bool BoundIsEn => _boundIsEn;

        public ConnectionRowControl(
            Action<string> onFilterText,
            Func<ConnectionItem, Task> onShowDetails,
            Func<string, Task> onCloseConn,
            Action<ConnectionRowControl, FrameworkElement, ContextRequestedEventArgs> onContextRequested)
        {
            _hostBtn.Click += (_, _) =>
            {
                if (!string.IsNullOrEmpty(_boundHost))
                    onFilterText(_boundHost);
            };

            _actionBtn = new Button
            {
                Content = _actionIcon,
                Padding = new Thickness(8, 6, 8, 6),
                CornerRadius = new CornerRadius(6),
                VerticalAlignment = VerticalAlignment.Center
            };
            _actionBtn.Click += async (_, _) =>
            {
                if (_boundIsClosed)
                {
                    if (_boundConn is { } c)
                        await onShowDetails(c);
                    return;
                }
                var id = _boundId;
                if (string.IsNullOrEmpty(id)) return;
                _actionBtn.IsEnabled = false;
                try { await onCloseConn(id); }
                finally { _actionBtn.IsEnabled = true; }
            };

            var leftTop = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                Children = { _routePillHost, _netBadgeHost, _closedBadgeHost, _hostBtn, _durationText }
            };
            var leftStack = new StackPanel { Spacing = 2, Children = { leftTop, _ruleText } };
            var rightStack = new StackPanel { Spacing = 2, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center, Children = { _chainText, _trafficText } };

            var grid = new Grid { ColumnSpacing = 12 };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.35, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetColumn(leftStack, 0);
            Grid.SetColumn(rightStack, 1);
            Grid.SetColumn(_actionBtn, 2);
            grid.Children.Add(leftStack);
            grid.Children.Add(rightStack);
            grid.Children.Add(_actionBtn);

            var panel = UiKit.MakePanel(grid, new Thickness(10, 6, 10, 6), 6);
            panel.ContextRequested += (_, args) => onContextRequested(this, panel, args);
            Content = panel;
        }

        public void Bind(ConnectionItem conn, bool isEn, DateTimeOffset nowUtc)
        {
            var lang = isEn ? "en" : "zh";
            _boundConn = conn;
            _boundIsEn = isEn;
            _boundId = conn.Id;
            _boundIsClosed = conn.ClosedAtUnixMs > 0;
            var hostOrIp = ConnectionAnalytics.GetHostOrIp(conn);
            _boundHost = hostOrIp;

            var routeCat = ConnectionAnalytics.ClassifyRoute(conn);
            var routeKey = $"{routeCat}|{UiKit.IsDarkTheme}|{UiKit.IsHighContrast}";
            if (!string.Equals(_lastRouteBadgeKey, routeKey, StringComparison.Ordinal))
            {
                _lastRouteBadgeKey = routeKey;
                _routePillHost.Child = routeCat switch
                {
                    "direct" => UiKit.MakeBadge("DIRECT", "pass"),
                    "reject" => UiKit.MakeBadge("REJECT", "fail"),
                    _ => UiKit.MakeBadge("PROXY", "accent")
                };
            }

            var netUpper = conn.Metadata.Network.ToUpperInvariant();
            var isUdp = string.Equals(netUpper, "UDP", StringComparison.Ordinal);
            var netKey = $"{netUpper}|{UiKit.IsDarkTheme}|{UiKit.IsHighContrast}";
            if (!string.Equals(_lastNetBadgeKey, netKey, StringComparison.Ordinal))
            {
                _lastNetBadgeKey = netKey;
                _netBadgeHost.Child = UiKit.MakeBadge(netUpper, isUdp ? "warn" : "indigo");
            }

            if (_boundIsClosed)
            {
                var closedKey = $"{isEn}|{UiKit.IsDarkTheme}|{UiKit.IsHighContrast}";
                if (!string.Equals(_lastClosedBadgeKey, closedKey, StringComparison.Ordinal))
                {
                    _lastClosedBadgeKey = closedKey;
                    _closedBadgeHost.Child = UiKit.MakeBadge(isEn ? "CLOSED" : "已关闭", "neutral");
                }
                _closedBadgeHost.Visibility = Visibility.Visible;
            }
            else
            {
                _closedBadgeHost.Visibility = Visibility.Collapsed;
            }

            var endpoint = string.IsNullOrEmpty(conn.Metadata.DestinationPort)
                ? hostOrIp
                : $"{hostOrIp}:{conn.Metadata.DestinationPort}";
            if (!string.Equals(_lastEndpoint, endpoint, StringComparison.Ordinal))
            {
                _lastEndpoint = endpoint;
                _hostBtn.Content = endpoint;
            }

            var durStr = ConnectionAnalytics.FormatDuration(ConnectionAnalytics.GetDurationSeconds(conn, nowUtc));
            if (!string.Equals(_durationText.Text, durStr, StringComparison.Ordinal))
                _durationText.Text = durStr;

            var actionKey = $"{_boundIsClosed}|{isEn}|{endpoint}";
            if (!string.Equals(_lastActionKey, actionKey, StringComparison.Ordinal))
            {
                _lastActionKey = actionKey;
                if (_boundIsClosed)
                {
                    _actionIcon.Glyph = "\uE946";
                    var infoLabel = isEn ? $"Inspect connection {endpoint}" : $"查看连接详情 {endpoint}";
                    AutomationProperties.SetName(_actionBtn, infoLabel);
                    ToolTipService.SetToolTip(_actionBtn, infoLabel);
                }
                else
                {
                    _actionIcon.Glyph = "\uE711";
                    var closeLabel = isEn ? $"Close connection {endpoint}" : $"断开连接 {endpoint}";
                    AutomationProperties.SetName(_actionBtn, closeLabel);
                    ToolTipService.SetToolTip(_actionBtn, closeLabel);
                }
            }

            var procName = ConnectionAnalytics.GetProcessName(conn);
            var ruleDisplay = !string.IsNullOrEmpty(conn.RulePayload) && !conn.Rule.Contains(conn.RulePayload, StringComparison.OrdinalIgnoreCase)
                ? $"{conn.Rule} ({conn.RulePayload})"
                : conn.Rule;
            var metaParts = new List<string>(3);
            if (!string.IsNullOrEmpty(procName)) metaParts.Add(procName);
            if (!string.IsNullOrEmpty(ruleDisplay)) metaParts.Add(ruleDisplay);
            if (!string.IsNullOrEmpty(conn.Metadata.Host) &&
                !string.IsNullOrEmpty(conn.Metadata.DestinationIp) &&
                !string.Equals(conn.Metadata.Host, conn.Metadata.DestinationIp, StringComparison.OrdinalIgnoreCase))
            {
                metaParts.Add(conn.Metadata.DestinationIp);
            }
            var ruleStr = metaParts.Count > 0 ? string.Join(" · ", metaParts) : "-";
            if (!string.Equals(_ruleText.Text, ruleStr, StringComparison.Ordinal))
                _ruleText.Text = ruleStr;

            var chainStr = conn.Chains.Count > 0
                ? string.Join(" → ", Enumerable.Reverse(conn.Chains).Select(c => UiKit.CleanStrategyName(c, lang)))
                : "-";
            if (!string.Equals(_chainText.Text, chainStr, StringComparison.Ordinal))
                _chainText.Text = chainStr;

            string trafficStr;
            if (_boundIsClosed)
            {
                var closedAt = DateTimeOffset.FromUnixTimeMilliseconds(conn.ClosedAtUnixMs).ToLocalTime().ToString("HH:mm:ss");
                trafficStr = $"{closedAt} · ↓ {I18n.FormatBytes(conn.Download)} · ↑ {I18n.FormatBytes(conn.Upload)}";
            }
            else if (conn.DownloadRate > 0 || conn.UploadRate > 0)
            {
                var downPart = conn.DownloadRate > 0
                    ? $"↓ {I18n.FormatRate(conn.DownloadRate)} ({I18n.FormatBytes(conn.Download)})"
                    : $"↓ {I18n.FormatBytes(conn.Download)}";
                var upPart = conn.UploadRate > 0
                    ? $"↑ {I18n.FormatRate(conn.UploadRate)} ({I18n.FormatBytes(conn.Upload)})"
                    : $"↑ {I18n.FormatBytes(conn.Upload)}";
                trafficStr = $"{downPart} · {upPart}";
            }
            else
            {
                trafficStr = $"↓ {I18n.FormatBytes(conn.Download)} · ↑ {I18n.FormatBytes(conn.Upload)}";
            }
            if (!string.Equals(_trafficText.Text, trafficStr, StringComparison.Ordinal))
                _trafficText.Text = trafficStr;
        }

        public void Clear()
        {
            _boundConn = null;
            _boundId = "";
            _boundHost = "";
            _boundIsClosed = false;
            _lastRouteBadgeKey = "";
            _lastNetBadgeKey = "";
            _lastClosedBadgeKey = "";
            _lastEndpoint = "";
            _lastActionKey = "";
            _actionBtn.IsEnabled = true;
        }
    }

    private sealed partial class StatsRowElementFactory(Action<ConnectionGroupStat> onDrillDown) : IElementFactory
    {
        private readonly Stack<StatsRowControl> _pool = new();

        public UIElement GetElement(ElementFactoryGetArgs args) =>
            _pool.Count > 0 ? _pool.Pop() : new StatsRowControl(onDrillDown);

        public void RecycleElement(ElementFactoryRecycleArgs args)
        {
            if (args.Element is StatsRowControl row)
            {
                row.Clear();
                if (_pool.Count < 16)
                    _pool.Push(row);
            }
        }

        public void TrimPool() => _pool.Clear();
    }

    private sealed partial class StatsRowControl : UserControl
    {
        private readonly Button _cardBtn = new()
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(12, 8, 12, 8),
            CornerRadius = new CornerRadius(8)
        };
        private readonly Border _rankBadgeHost = new() { VerticalAlignment = VerticalAlignment.Center };
        private readonly TextBlock _titleText = new() { FontSize = 13, FontWeight = FontWeights.SemiBold, Foreground = UiKit.PrimaryTextBrush(), TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
        private readonly Border _countBadgeHost = new() { VerticalAlignment = VerticalAlignment.Center };
        private readonly TextBlock _speedText = new() { FontSize = 11.5, FontFamily = UiKit.MonoFontFamily, VerticalAlignment = VerticalAlignment.Center };
        private readonly TextBlock _bytesText = new() { FontSize = 11.5, FontFamily = UiKit.MonoFontFamily, Foreground = UiKit.PrimaryTextBrush(), VerticalAlignment = VerticalAlignment.Center };
        private readonly TextBlock _pctText = new() { FontSize = 11.5, FontFamily = UiKit.MonoFontFamily, Foreground = UiKit.SubtleTextBrush(), VerticalAlignment = VerticalAlignment.Center, MinWidth = 44, TextAlignment = TextAlignment.Right };
        private readonly ColumnDefinition _shareFillCol = new() { Width = new GridLength(0, GridUnitType.Star) };
        private readonly ColumnDefinition _shareEmptyCol = new() { Width = new GridLength(100, GridUnitType.Star) };
        private readonly Border _shareFill = new() { CornerRadius = new CornerRadius(2), Visibility = Visibility.Collapsed };
        private readonly Border _shareTrack = new() { Height = 4, CornerRadius = new CornerRadius(2), HorizontalAlignment = HorizontalAlignment.Stretch };

        private ConnectionGroupStat? _boundStat;
        private string _lastRankKey = "";
        private string _lastCountKey = "";

        public StatsRowControl(Action<ConnectionGroupStat> onDrillDown)
        {
            _cardBtn.Click += (_, _) =>
            {
                if (_boundStat is { } stat)
                    onDrillDown(stat);
            };

            var left = new Grid { ColumnSpacing = 8 };
            left.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            left.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            left.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetColumn(_rankBadgeHost, 0);
            Grid.SetColumn(_titleText, 1);
            Grid.SetColumn(_countBadgeHost, 2);
            left.Children.Add(_rankBadgeHost);
            left.Children.Add(_titleText);
            left.Children.Add(_countBadgeHost);
            var right = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 10,
                HorizontalAlignment = HorizontalAlignment.Right,
                Children = { _speedText, _bytesText, _pctText }
            };

            var topGrid = new Grid { ColumnSpacing = 12 };
            topGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            topGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetColumn(left, 0);
            Grid.SetColumn(right, 1);
            topGrid.Children.Add(left);
            topGrid.Children.Add(right);

            var barGrid = new Grid();
            barGrid.ColumnDefinitions.Add(_shareFillCol);
            barGrid.ColumnDefinitions.Add(_shareEmptyCol);
            Grid.SetColumn(_shareFill, 0);
            barGrid.Children.Add(_shareFill);
            _shareTrack.Background = UiKit.DividerBrush();
            _shareTrack.Child = barGrid;

            _cardBtn.Content = new StackPanel { Spacing = 6, Children = { topGrid, _shareTrack } };
            Content = _cardBtn;
        }

        public void Bind(int rank, ConnectionGroupStat stat, string groupBy, string lang)
        {
            var isEn = lang == "en";
            _boundStat = stat;

            var rankTone = rank <= 3 ? "accent" : "neutral";
            var rankKey = $"{rank}|{rankTone}|{UiKit.IsDarkTheme}|{UiKit.IsHighContrast}";
            if (!string.Equals(_lastRankKey, rankKey, StringComparison.Ordinal))
            {
                _lastRankKey = rankKey;
                _rankBadgeHost.Child = UiKit.MakeBadge($"#{rank}", rankTone);
            }

            string label;
            if (string.IsNullOrWhiteSpace(stat.DisplayName))
            {
                label = groupBy switch
                {
                    "process" => isEn ? "(Unknown Process)" : "(未知进程)",
                    "rule" => isEn ? "(Unmatched)" : "(无规则)",
                    _ => isEn ? "(Unknown)" : "(未知)"
                };
            }
            else if (groupBy == "outbound")
            {
                label = UiKit.CleanStrategyName(stat.DisplayName, lang);
            }
            else
            {
                label = stat.DisplayName;
            }
            if (!string.Equals(_titleText.Text, label, StringComparison.Ordinal))
                _titleText.Text = label;

            var countLabel = stat.ActiveCount > 0 && stat.ActiveCount < stat.ConnectionCount
                ? (isEn ? $"{stat.ActiveCount} live / {stat.ConnectionCount}" : $"{stat.ActiveCount} 活动 / 共 {stat.ConnectionCount}")
                : (isEn ? $"{stat.ConnectionCount} conns" : $"{stat.ConnectionCount} 条连接");
            var countTone = stat.ActiveCount > 0 ? "teal" : "neutral";
            var countKey = $"{countLabel}|{countTone}|{UiKit.IsDarkTheme}|{UiKit.IsHighContrast}";
            if (!string.Equals(_lastCountKey, countKey, StringComparison.Ordinal))
            {
                _lastCountKey = countKey;
                _countBadgeHost.Child = UiKit.MakeBadge(countLabel, countTone);
            }

            if (stat.DownloadRate > 0 || stat.UploadRate > 0)
            {
                var speedStr = $"↓ {I18n.FormatRate(stat.DownloadRate)} · ↑ {I18n.FormatRate(stat.UploadRate)}";
                if (!string.Equals(_speedText.Text, speedStr, StringComparison.Ordinal))
                    _speedText.Text = speedStr;
                _speedText.Foreground = UiKit.BrushOf(UiKit.AccessibleSuccessColor());
                _speedText.Visibility = Visibility.Visible;
            }
            else
            {
                _speedText.Visibility = Visibility.Collapsed;
            }

            var bytesStr = $"↓ {I18n.FormatBytes(stat.Download)} · ↑ {I18n.FormatBytes(stat.Upload)}";
            if (!string.Equals(_bytesText.Text, bytesStr, StringComparison.Ordinal))
                _bytesText.Text = bytesStr;

            var pct = Math.Clamp(stat.TrafficShare * 100.0, 0.0, 100.0);
            var pctStr = $"{pct:0.0}%";
            if (!string.Equals(_pctText.Text, pctStr, StringComparison.Ordinal))
                _pctText.Text = pctStr;

            _shareTrack.Background = UiKit.DividerBrush();
            _shareFill.Background = UiKit.BrushOf(UiKit.AccessibleAccentColor());
            _shareFill.Visibility = pct > 0.05 ? Visibility.Visible : Visibility.Collapsed;
            _shareFillCol.Width = new GridLength(pct, GridUnitType.Star);
            _shareEmptyCol.Width = new GridLength(Math.Max(0.0, 100.0 - pct), GridUnitType.Star);

            var tip = isEn ? $"Click to filter connections for {label}" : $"点击下钻查看「{label}」的连接明细";
            ToolTipService.SetToolTip(_cardBtn, tip);
            AutomationProperties.SetName(_cardBtn, $"{label}, {countLabel}, {bytesStr}");
        }

        public void Clear()
        {
            _boundStat = null;
            _lastRankKey = "";
            _lastCountKey = "";
        }
    }
}
