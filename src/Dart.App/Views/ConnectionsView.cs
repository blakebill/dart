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
using Microsoft.UI.Xaml.Navigation;

namespace Dart.App.Views;

public sealed partial class ConnectionsView : Page, IShellPage
{
    private static readonly (string Key, string Zh, string En)[] NetOptions =
        [("", "全部协议", "All Protocols"), ("tcp", "TCP", "TCP"), ("udp", "UDP", "UDP")];
    private static readonly (string Key, string Zh, string En)[] RouteOptions =
        [("", "全部路由", "All Routes"), ("proxy", "代理", "Proxy"), ("direct", "直连", "Direct"), ("reject", "拒绝", "Reject")];
    private static readonly (string Key, string Zh, string En)[] SortOptions =
    [
        ("time", "最新时间", "Newest"), ("downRate", "下载速率", "Download Speed"), ("upRate", "上传速率", "Upload Speed"),
        ("downTotal", "累计下载", "Total Download"), ("upTotal", "累计上传", "Total Upload"), ("duration", "连接时长", "Duration")
    ];
    private static readonly (string Key, string Zh, string En)[] StatsDimOptions =
        [("outbound", "按出站节点", "By Outbound"), ("host", "按目标主机", "By Host"), ("rule", "按命中规则", "By Rule"), ("process", "按来源进程", "By Process")];
    private static readonly (string Key, string Zh, string En)[] StatsScopeOptions =
        [("all", "全部会话", "All Session"), ("active", "仅活动连接", "Active Only")];

    private DartController _ctrl = null!;
    private DispatcherQueueTimer? _pollTimer;
    private bool _initialized;

    // 4-KPI Summary Strip
    private Grid _kpiGrid = null!;
    private TextBlock[] _kpiLabels = null!;
    private TextBlock[] _kpiValues = null!;
    private Action<double> _applyKpiWidth = null!;
    private readonly TextBlock _kpiDownVal = UiKit.Txt("↓ 0 B/s", size: 15, semi: true);
    private readonly TextBlock _kpiDownSub = UiKit.Txt("· 0 B", size: 11.5, subtle: true, ellipsis: true);
    private readonly TextBlock _kpiUpVal = UiKit.Txt("↑ 0 B/s", size: 15, semi: true);
    private readonly TextBlock _kpiUpSub = UiKit.Txt("· 0 B", size: 11.5, subtle: true, ellipsis: true);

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
    private Action<double> _applyModeBarWidth = null!;

    // Row 2: Search + Network / Route / Outbound Filters + Sort / Stats Dimension Controls
    private AutoSuggestBox _searchBox = null!;
    private DropDownButton _netDropDown = null!, _routeDropDown = null!, _sortDropDown = null!;
    private Action<bool, string> _syncNetDrop = null!, _syncRouteDrop = null!, _syncSortDrop = null!;
    private readonly DropDownButton _outboundDropDown = new() { Height = 32, MinHeight = 32, MaxWidth = 160, CornerRadius = new CornerRadius(6), Padding = new Thickness(9, 0, 9, 0), VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _outboundDropLabel = UiKit.Txt(size: 12.5, ellipsis: true);
    private readonly MenuFlyout _outboundMenu = new() { Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft };

    private readonly Button _sortDirBtn = new() { Width = 32, Height = 32, Padding = new Thickness(0), CornerRadius = new CornerRadius(6), VerticalAlignment = VerticalAlignment.Center };
    private readonly FontIcon _sortDirIcon = UiKit.FluentIcon("\uE74B", 12);
    private StackPanel _sortControls = null!;

    // Lazy Stats dimension & scope controls
    private bool _statsUiBuilt;
    private Action<bool, string>? _syncStatsDimDrop, _syncStatsScopeDrop;
    private StackPanel? _statsControls;

    private Action<double> _applyFilterBarWidth = null!;
    private StackPanel _rootStack = null!;
    private StackPanel _rightControls = null!;

    private Action<UIElement, int, bool> _navigateModePane = null!;
    private readonly StackPanel _livePane = new();
    private readonly Border _liveEmptyHost = new() { Visibility = Visibility.Collapsed };
    private ItemsRepeater _liveRepeater = null!;
    private PooledElementFactory _rowFactory = null!;
    private ConnectionRowContextMenu _ctxMenu = null!;
    private bool _closedUiBuilt;
    private StackPanel? _closedPane;
    private Border? _closedEmptyHost;
    private ItemsRepeater? _closedRepeater;
    private StackPanel? _statsPane;
    private Border? _statsEmptyHost;
    private ItemsRepeater? _statsRepeater;
    private PooledElementFactory? _statsFactory;

    // View & Filter state
    private List<ConnectionItem> _currentLiveFiltered = [];
    private List<ConnectionItem> _currentClosedFiltered = [];
    private List<ConnectionGroupStat> _currentStats = [];
    private string _viewMode = "live";
    private string _netFilter = "";
    private string _routeFilter = "";
    private string _outboundFilter = "";
    private string _sortBy = "time";
    private bool _sortDesc = true;
    private string _statsGroupBy = "outbound";
    private bool _statsIncludeClosed = true;
    private DateTimeOffset _lastRenderUtc = DateTimeOffset.UtcNow;

    private bool _isActive;
    private bool _suppressFilterEvents;
    private int _refreshSeq;
    private int _boundLiveCount;
    private int _boundClosedCount;
    private int _boundStatsCount;
    private long _enteredTick;
    private bool _hasInitialRender;
    private double _lastViewportHeight = 680;
    private ConnectionSnapshotView? _lastRenderedSnap;
    private string _lastRenderedFilterKey = "";

    public string TabKey => "conns";

    public ConnectionsView()
    {
        InitializeComponent();
        SizeChanged += (_, e) => { if (_initialized) ApplyResponsiveLayout(e.NewSize.Width); };
        Unloaded += (_, _) => SetPollingActive(false);
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        _isActive = true;
        _enteredTick = Environment.TickCount64;
        EnsureBuilt();
        if (!_hasInitialRender)
            RenderInitialStateSync(_ctrl.Store.CurrentLanguage);
        SetPollingActive(!App.CurrentApp.MainShell!.IsHiddenInTray);
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        _isActive = false;
        _hasInitialRender = false;
        SetPollingActive(false, clearCache: false);
    }

    public void OnHostMetricsChanged(double viewportWidth, double viewportHeight, bool forceRelayout = false)
    {
        EnsureBuilt();
        if (viewportWidth > 0) ApplyResponsiveLayout(viewportWidth);
        if (viewportHeight > 0)
        {
            _lastViewportHeight = viewportHeight;
            var minH = Math.Clamp(viewportHeight - 210, 96, 360);
            _liveEmptyHost.MinHeight = minH;
            if (_closedEmptyHost != null) _closedEmptyHost.MinHeight = minH;
            if (_statsEmptyHost != null) _statsEmptyHost.MinHeight = minH;
        }
    }

    public Task RefreshPageAsync(CoreRuntimeStatus? preloadedStatus = null)
    {
        EnsureBuilt();
        return RefreshAsync();
    }

    public bool FocusSearchBox() => _initialized && _searchBox.Focus(FocusState.Keyboard);

    private void EnsureBuilt()
    {
        if (_initialized) return;
        _ctrl ??= App.CurrentApp.Controller;
        _initialized = true;

        _pollTimer = DispatcherQueue.GetForCurrentThread().CreateTimer();
        _pollTimer.Interval = TimeSpan.FromSeconds(1.0);
        _pollTimer.Tick += async (_, _) =>
        {
            if (_isActive && _pauseCmd.IsChecked != true && !App.CurrentApp.IsDisplayOff)
            {
                try { await RefreshAsync(); }
                catch { }
            }
        };

        _kpiDownVal.VerticalAlignment = _kpiUpVal.VerticalAlignment = VerticalAlignment.Bottom;
        _kpiDownSub.VerticalAlignment = _kpiUpSub.VerticalAlignment = VerticalAlignment.Bottom;
        _kpiDownSub.Margin = _kpiUpSub.Margin = new Thickness(0, 0, 0, 1);
        (_kpiGrid, _kpiLabels, _kpiValues, _applyKpiWidth) = UiKit.CreateKpiStrip(
            4, wrapBelowWidth: 620,
            [null!, null!, UiKit.HStack(6, _kpiDownVal, _kpiDownSub), UiKit.HStack(6, _kpiUpVal, _kpiUpSub)]);
        _kpiValues[0].Text = "0";
        _kpiValues[1].Text = "0 / 0";
        _kpiValues[0].FontSize = _kpiValues[1].FontSize = 16;
        _kpiValues[0].FontWeight = _kpiValues[1].FontWeight = FontWeights.SemiBold;

        _viewModeBar.Items.Add(_tabLiveItem);
        _viewModeBar.Items.Add(_tabClosedItem);
        _viewModeBar.Items.Add(_tabStatsItem);
        _viewModeBar.SelectedItem = _tabLiveItem;
        _viewModeBar.SelectionChanged += (_, _) =>
        {
            if (!_suppressFilterEvents && _viewModeBar.SelectedItem is SelectorBarItem { Tag: string next } && next != _viewMode)
            {
                var idx = _viewModeBar.Items.IndexOf(_viewModeBar.SelectedItem);
                _viewMode = next;
                ReapplyCurrentSnapshot();
                _navigateModePane(EnsureActiveModePane().Pane, idx, false);
            }
        };

        _pauseCmd.Click += async (_, _) =>
        {
            ApplyStaticLabels(_ctrl.Store.CurrentLanguage);
            if (_pauseCmd.IsChecked != true)
                await UiKit.RunSafeAsync(_ctrl, () => RefreshAsync(forceLive: true));
        };

        _resetCmd.Click += (_, _) =>
        {
            _suppressFilterEvents = true;
            _searchBox.Text = "";
            _netFilter = _routeFilter = _outboundFilter = "";
            _suppressFilterEvents = false;
            ReapplyCurrentSnapshot();
        };

        _closeFilteredCmd.Click += async (_, _) =>
        {
            var ids = _currentLiveFiltered.Select(c => c.Id).Where(id => !string.IsNullOrEmpty(id)).ToList();
            if (ids.Count == 0) return;
            await UiKit.RunSafeAsync(_ctrl, async () =>
            {
                await _ctrl.Api.CloseConnectionsManyAsync(ids);
                _ctrl.Connections.Invalidate();
                await RefreshAsync(forceLive: true);
            }, _closeFilteredCmd);
        };

        _clearClosedCmd.Click += (_, _) =>
        {
            _ctrl.Connections.ClearClosedHistory();
            if (_ctrl.Connections.LastSnapshot is { } updated)
                ApplySnapshotToUi(updated, _ctrl.Store.CurrentLanguage == "en");
            else
                ReapplyCurrentSnapshot();
        };

        _closeAllCmd.Click += async (_, _) => await UiKit.RunSafeAsync(_ctrl, async () =>
        {
            await _ctrl.Api.CloseAllConnectionsAsync();
            _ctrl.Connections.Invalidate();
            await RefreshAsync(forceLive: true);
        }, _closeAllCmd);

        _cmdBar.PrimaryCommands.Add(_pauseCmd);
        _cmdBar.PrimaryCommands.Add(_resetCmd);
        _cmdBar.PrimaryCommands.Add(_closeFilteredCmd);
        _cmdBar.PrimaryCommands.Add(_clearClosedCmd);
        _cmdBar.PrimaryCommands.Add(_closeAllSep);
        _cmdBar.PrimaryCommands.Add(_closeAllCmd);

        var (modeHeaderGrid, applyModeBarWidth) = UiKit.CreateReflowHeaderBar(_viewModeBar, _cmdBar, wrapBelowWidth: 640, columnSpacing: 8, rowSpacing: 4);
        _applyModeBarWidth = applyModeBarWidth;

        _searchBox = UiKit.CreateSearchBox(I18n.T("conns.searchPlaceholder", _ctrl.Store.CurrentLanguage), 220);
        _searchBox.TextChanged += (_, _) => { if (!_suppressFilterEvents) ReapplyCurrentSnapshot(); };
        _searchBox.QuerySubmitted += (_, _) => { if (!_suppressFilterEvents) ReapplyCurrentSnapshot(); };

        (_netDropDown, _syncNetDrop) = UiKit.CreateLocalizedRadioDropDown("ConnNetGroup", NetOptions, "", v => { _netFilter = v; ReapplyCurrentSnapshot(); }, accessKey: "N");
        (_routeDropDown, _syncRouteDrop) = UiKit.CreateLocalizedRadioDropDown("ConnRouteGroup", RouteOptions, "", v => { _routeFilter = v; ReapplyCurrentSnapshot(); }, accessKey: "O");
        (_sortDropDown, _syncSortDrop) = UiKit.CreateLocalizedRadioDropDown("ConnSortGroup", SortOptions, "time", v => { _sortBy = v; ReapplyCurrentSnapshot(); });
        _netDropDown.Padding = _routeDropDown.Padding = _sortDropDown.Padding = new Thickness(9, 0, 9, 0);

        _outboundDropDown.Content = _outboundDropLabel;
        _outboundMenu.Opening += (_, _) => PopulateOutboundFilterFlyout();
        _outboundDropDown.Flyout = _outboundMenu;

        _sortDirBtn.Content = _sortDirIcon;
        _sortDirBtn.Click += (_, _) => { _sortDesc = !_sortDesc; ReapplyCurrentSnapshot(); };
        _sortControls = UiKit.HStack(6, _sortDropDown, _sortDirBtn);

        var leftFilters = UiKit.HStack(6, _searchBox, _netDropDown, _routeDropDown, _outboundDropDown);
        _rightControls = UiKit.HStack(6, _sortControls);
        _rightControls.HorizontalAlignment = HorizontalAlignment.Right;

        var (filterGrid, applyFilterBarWidth) = UiKit.CreateReflowHeaderBar(leftFilters, _rightControls, wrapBelowWidth: 700, columnSpacing: 8, rowSpacing: 8);
        _applyFilterBarWidth = applyFilterBarWidth;

        _ctxMenu = new ConnectionRowContextMenu(
            onFilterText: text =>
            {
                _searchBox.Text = text;
                if (_viewMode == "stats") SwitchViewMode("live");
                else ReapplyCurrentSnapshot();
            },
            onFilterOutbound: outbound =>
            {
                _outboundFilter = outbound;
                if (_viewMode == "stats") SwitchViewMode("live");
                else ReapplyCurrentSnapshot();
            },
            onShowDetails: conn => UiKit.RunSafeAsync(_ctrl, () => AppDialogs.ShowConnectionDetailsDialogAsync(XamlRoot, conn, _ctrl.Store.CurrentLanguage == "en")),
            onAddQuickRule: (matchType, rawValue, target) => UiKit.RunSafeAsync(_ctrl, async () =>
            {
                var summary = await _ctrl.AddQuickLocalRuleAsync(matchType, rawValue, target);
                var isEn = _ctrl.Store.CurrentLanguage == "en";
                _ctrl.RaiseToast(isEn ? $"Rule added: {summary}" : $"已添加本地规则：{summary}", false);
            }),
            onCopyText: (text, toastLabel) => UiKit.CopyTextWithToast(
                text, _ctrl, _ctrl.Store.CurrentLanguage == "en" ? $"Copied {toastLabel}" : $"已复制{toastLabel}"),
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

        _rowFactory = new PooledElementFactory(
            () => new ConnectionRowControl(
                text => _ctxMenu.FilterText(text),
                conn => _ctxMenu.ShowDetails(conn),
                id => _ctxMenu.CloseConn(id),
                _ctxMenu.Show),
            el => (el as ConnectionRowControl)?.Clear(),
            maxPool: 16);

        _liveRepeater = new ItemsRepeater { Layout = new StackLayout { Spacing = 4 }, ItemTemplate = _rowFactory };
        _liveRepeater.ElementPrepared += (_, e) =>
        {
            if (e.Element is ConnectionRowControl row && e.Index >= 0 && e.Index < _currentLiveFiltered.Count)
                row.Bind(_currentLiveFiltered[e.Index], _ctrl.Store.CurrentLanguage == "en", _lastRenderUtc);
        };
        _liveRepeater.ElementClearing += (_, e) => (e.Element as ConnectionRowControl)?.Clear();

        var controlsPanel = UiKit.MakePanel(UiKit.VStack(4, modeHeaderGrid, UiKit.MakeHorizontalDivider(), filterGrid), new Thickness(10, 2, 8, 6));
        _livePane.Children.Add(_liveEmptyHost);
        _livePane.Children.Add(_liveRepeater);
        var (subTabFrame, navModePane) = UiKit.CreateSubTabFrame(_livePane, 0);
        _navigateModePane = navModePane;
        _rootStack = UiKit.VStack(8, _kpiGrid, controlsPanel, subTabFrame);
        Content = _rootStack;

        var initLang = _ctrl.Store.CurrentLanguage;
        ApplyResponsiveLayout(ActualWidth > 0 ? ActualWidth : (App.CurrentApp.MainShell?.CurrentContentViewportWidth ?? 780));
        ApplyStaticLabels(initLang);
        RenderInitialStateSync(initLang);
    }

    private void EnsureClosedUiBuilt()
    {
        if (_closedUiBuilt) return;
        _closedUiBuilt = true;
        _closedEmptyHost = new Border { Visibility = Visibility.Collapsed };
        _closedRepeater = new ItemsRepeater { Layout = new StackLayout { Spacing = 4 }, ItemTemplate = _rowFactory };
        _closedRepeater.ElementPrepared += (_, e) =>
        {
            if (e.Element is ConnectionRowControl row && e.Index >= 0 && e.Index < _currentClosedFiltered.Count)
                row.Bind(_currentClosedFiltered[e.Index], _ctrl.Store.CurrentLanguage == "en", _lastRenderUtc);
        };
        _closedRepeater.ElementClearing += (_, e) => (e.Element as ConnectionRowControl)?.Clear();
        _closedPane = UiKit.VStack(0, _closedEmptyHost, _closedRepeater);
    }

    private void EnsureStatsUiBuilt()
    {
        if (_statsUiBuilt) return;
        _statsUiBuilt = true;

        DropDownButton groupDrop, scopeDrop;
        (groupDrop, _syncStatsDimDrop) = UiKit.CreateLocalizedRadioDropDown("ConnStatsDim", StatsDimOptions, _statsGroupBy, v => { _statsGroupBy = v; ReapplyCurrentSnapshot(); });
        (scopeDrop, _syncStatsScopeDrop) = UiKit.CreateLocalizedRadioDropDown("ConnStatsScope", StatsScopeOptions, "all", v => { _statsIncludeClosed = v == "all"; ReapplyCurrentSnapshot(); });
        groupDrop.Padding = scopeDrop.Padding = new Thickness(9, 0, 9, 0);

        _statsControls = UiKit.HStack(6, groupDrop, scopeDrop);
        _statsControls.Visibility = Visibility.Collapsed;
        _rightControls.Children.Add(_statsControls);

        _statsEmptyHost = new Border { Visibility = Visibility.Collapsed };
        _statsFactory = new PooledElementFactory(() => new StatsRowControl(OnStatCardClicked), el => (el as StatsRowControl)?.Clear(), maxPool: 16);
        _statsRepeater = new ItemsRepeater { Layout = new StackLayout { Spacing = 6 }, ItemTemplate = _statsFactory };
        _statsRepeater.ElementPrepared += (_, e) =>
        {
            if (e.Element is StatsRowControl row && e.Index >= 0 && e.Index < _currentStats.Count)
                row.Bind(e.Index + 1, _currentStats[e.Index], _statsGroupBy, _ctrl.Store.CurrentLanguage);
        };
        _statsRepeater.ElementClearing += (_, e) => (e.Element as StatsRowControl)?.Clear();
        _statsPane = UiKit.VStack(0, _statsEmptyHost, _statsRepeater);
    }

    private (UIElement Pane, Border EmptyHost, ItemsRepeater Repeater) EnsureActiveModePane()
    {
        if (_viewMode == "stats") { EnsureStatsUiBuilt(); return (_statsPane!, _statsEmptyHost!, _statsRepeater!); }
        if (_viewMode == "closed") { EnsureClosedUiBuilt(); return (_closedPane!, _closedEmptyHost!, _closedRepeater!); }
        return (_livePane, _liveEmptyHost, _liveRepeater);
    }

    private void SwitchViewMode(string targetMode)
    {
        var newItem = targetMode switch { "closed" => _tabClosedItem, "stats" => _tabStatsItem, _ => _tabLiveItem };
        var idx = _viewModeBar.Items.IndexOf(newItem);
        _viewMode = targetMode;
        _suppressFilterEvents = true;
        _viewModeBar.SelectedItem = newItem;
        _suppressFilterEvents = false;
        ReapplyCurrentSnapshot();
        _navigateModePane(EnsureActiveModePane().Pane, idx, false);
    }

    private void OnStatCardClicked(ConnectionGroupStat stat)
    {
        _suppressFilterEvents = true;
        if (_statsGroupBy == "outbound")
        {
            if (!string.IsNullOrEmpty(stat.Key) && stat.Key != "-") _outboundFilter = stat.Key;
        }
        else if (!string.IsNullOrEmpty(stat.Key))
        {
            _searchBox.Text = stat.Key;
        }
        _suppressFilterEvents = false;
        SwitchViewMode(stat.ActiveCount > 0 ? "live" : "closed");
    }

    private void PopulateOutboundFilterFlyout()
    {
        var lang = _ctrl.Store.CurrentLanguage;
        var isEn = lang == "en";
        _outboundMenu.Items.Clear();

        void AddItem(string text, string key, bool selected)
        {
            var item = new RadioMenuFlyoutItem { GroupName = "ConnOutboundGroup", Text = text, IsChecked = selected };
            item.Click += (_, _) => { _outboundFilter = key; ReapplyCurrentSnapshot(); };
            _outboundMenu.Items.Add(item);
        }

        AddItem(isEn ? "All outbounds" : "全部出站节点", "", string.IsNullOrEmpty(_outboundFilter));
        var snap = _lastRenderedSnap ?? _ctrl.Connections.LastSnapshot;
        var pool = snap == null ? [] : (_viewMode == "closed" ? snap.ClosedRows : snap.Rows.Concat(snap.ClosedRows));
        var outbounds = ConnectionAnalytics.CollectDistinctOutbounds(pool);
        var hasSelected = string.IsNullOrEmpty(_outboundFilter);

        if (outbounds.Count > 0) _outboundMenu.Items.Add(new MenuFlyoutSeparator());
        foreach (var (name, count) in outbounds.Take(32))
        {
            var matched = string.Equals(name, _outboundFilter, StringComparison.OrdinalIgnoreCase);
            if (matched) hasSelected = true;
            AddItem($"{UiKit.CleanStrategyName(name, lang)} ({count})", name, matched);
        }
        if (!hasSelected && !string.IsNullOrEmpty(_outboundFilter))
            AddItem($"{UiKit.CleanStrategyName(_outboundFilter, lang)} (0)", _outboundFilter, true);
    }

    private void ReapplyCurrentSnapshot()
    {
        var lang = _ctrl.Store.CurrentLanguage;
        ApplyStaticLabels(lang);
        if (!_ctrl.Core.IsRunning)
            ApplyStoppedState(lang == "en");
        else if (_lastRenderedSnap != null)
            ApplySnapshotToUi(_lastRenderedSnap, lang == "en");
        else if (_ctrl.Connections.LastSnapshot is { } cached)
            ApplySnapshotToUi(cached, lang == "en");
    }

    private void ApplyResponsiveLayout(double width)
    {
        _searchBox.Width = width < 700 ? 220 : (width < 920 ? 235 : 280);
        _applyKpiWidth(width);
        _applyModeBarWidth(width);
        _applyFilterBarWidth(width);
    }

    private void ApplyStaticLabels(string lang)
    {
        var isEn = lang == "en";
        var activeCount = _lastRenderedSnap?.TotalConnections ?? 0;
        var closedCount = _lastRenderedSnap?.ClosedRows.Count ?? 0;

        _tabLiveItem.Text = isEn ? $"Active ({activeCount})" : $"活动连接 ({activeCount})";
        _tabClosedItem.Text = isEn ? $"Closed ({closedCount})" : $"已关闭 ({closedCount})";
        _tabStatsItem.Text = isEn ? "Statistics" : "统计排行";

        _kpiLabels[0].Text = _viewMode switch
        {
            "closed" => isEn ? "Filtered / Closed" : "筛选 / 已关闭",
            "stats" => isEn ? "Groups / Matched" : "分组数 / 匹配连接",
            _ => isEn ? "Filtered / Active" : "筛选 / 活动连接"
        };
        _kpiLabels[1].Text = isEn ? "TCP / UDP" : "TCP / UDP 会话";
        _kpiLabels[2].Text = isEn ? "Download Speed / Total" : "实时 / 累计下载";
        _kpiLabels[3].Text = isEn ? "Upload Speed / Total" : "实时 / 累计上传";
        _kpiDownVal.Foreground = UiKit.BrushOf(UiKit.AccessibleSuccessColor());
        _kpiUpVal.Foreground = UiKit.BrushOf(UiKit.AccessibleAccentColor());

        UiKit.SetSearchPlaceholder(_searchBox, I18n.T("conns.searchPlaceholder", lang));
        _syncNetDrop(isEn, _netFilter);
        AutomationProperties.SetName(_netDropDown, isEn ? "Protocol filter" : "网络协议筛选");
        _syncRouteDrop(isEn, _routeFilter);
        AutomationProperties.SetName(_routeDropDown, isEn ? "Outbound route filter" : "出站路由筛选");

        _outboundDropLabel.Text = string.IsNullOrEmpty(_outboundFilter)
            ? (isEn ? "All nodes" : "全部节点")
            : UiKit.CleanStrategyName(_outboundFilter, lang);
        AutomationProperties.SetName(_outboundDropDown, isEn ? "Outbound node filter" : "出站节点筛选");

        _syncSortDrop(isEn, _sortBy);
        _sortDirIcon.Glyph = _sortDesc ? "\uE74B" : "\uE74A";
        UiKit.SetA11y(_sortDirBtn, _sortDesc ? (isEn ? "Descending" : "降序排列") : (isEn ? "Ascending" : "升序排列"));

        var isStats = _viewMode == "stats";
        if (isStats) EnsureStatsUiBuilt();
        if (_statsUiBuilt)
        {
            _syncStatsDimDrop!(isEn, _statsGroupBy);
            _syncStatsScopeDrop!(isEn, _statsIncludeClosed ? "all" : "active");
            _statsControls!.Visibility = isStats ? Visibility.Visible : Visibility.Collapsed;
        }
        _sortControls.Visibility = isStats ? Visibility.Collapsed : Visibility.Visible;

        _pauseCmd.Label = _pauseCmd.IsChecked == true ? (isEn ? "Paused" : "已暂停") : (isEn ? "Pause" : "暂停");
        _resetCmd.Label = I18n.T("conns.reset", lang);
        _closeFilteredCmd.Label = I18n.T("conns.closeMatches", lang);
        _clearClosedCmd.Label = isEn ? "Clear History" : "清空历史";
        _closeAllCmd.Label = I18n.T("conns.closeAll", lang);
    }

    private void ClearListsAndPools(bool trimPool = true)
    {
        _currentLiveFiltered = [];
        _currentClosedFiltered = [];
        _currentStats = [];
        _lastRenderedSnap = null;
        _lastRenderedFilterKey = "";
        _boundLiveCount = 0;
        _boundClosedCount = 0;
        _boundStatsCount = 0;
        if (_initialized)
        {
            _liveRepeater.ItemsSource = null;
            if (_closedRepeater != null) _closedRepeater.ItemsSource = null;
            if (_statsRepeater != null) _statsRepeater.ItemsSource = null;
            if (trimPool)
            {
                _rowFactory.TrimPool();
                _statsFactory?.TrimPool();
            }
        }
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
            if (clearCache) _ctrl.Connections.TrimForBackground();
            ClearListsAndPools();
        }
    }

    private void RenderInitialStateSync(string lang)
    {
        var isEn = lang == "en";
        if (!_ctrl.Core.IsRunning)
        {
            ApplyStoppedState(isEn);
        }
        else if (_ctrl.Connections.LastSnapshot is { } cached)
        {
            ApplySnapshotToUi(cached, isEn);
        }
        else
        {
            var (_, emptyHost, repeater) = EnsureActiveModePane();
            ShowEmpty(emptyHost, repeater, isEn ? "Loading active connections..." : "正在读取实时活动连接...");
        }
        _hasInitialRender = true;
    }

    private static void ShowEmpty(Border host, ItemsRepeater repeater, string message)
    {
        repeater.MinHeight = 0;
        repeater.Visibility = Visibility.Collapsed;
        host.Child = UiKit.MakeEmptyPanel(message);
        host.Visibility = Visibility.Visible;
    }

    private void ApplyStoppedState(bool isEn)
    {
        _kpiValues[0].Text = "0";
        _kpiValues[1].Text = "0 / 0";
        _kpiDownVal.Text = "↓ 0 B/s";
        _kpiDownSub.Text = "· 0 B";
        _kpiUpVal.Text = "↑ 0 B/s";
        _kpiUpSub.Text = "· 0 B";
        ClearListsAndPools();
        _closeFilteredCmd.Visibility = Visibility.Collapsed;
        _clearClosedCmd.Visibility = Visibility.Collapsed;
        var (_, emptyHost, repeater) = EnsureActiveModePane();
        ShowEmpty(emptyHost, repeater, isEn ? "Core is not running. Start it to inspect active connections." : "内核尚未运行，启动后可实时查看活动网络连接。");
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

        var hasFilter = !string.IsNullOrEmpty(q) || !string.IsNullOrEmpty(_netFilter) || !string.IsNullOrEmpty(_routeFilter) || !string.IsNullOrEmpty(_outboundFilter);
        _resetCmd.Visibility = hasFilter ? Visibility.Visible : Visibility.Collapsed;
        _closeAllSep.Visibility = _closeAllCmd.Visibility = _viewMode == "live" ? Visibility.Visible : Visibility.Collapsed;
        _clearClosedCmd.Visibility = _viewMode == "closed" && snap.ClosedRows.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        _kpiDownVal.Text = $"↓ {I18n.FormatRate(snap.TotalDownRate)}";
        _kpiDownSub.Text = $"· {I18n.FormatBytes(snap.Down)}";
        _kpiUpVal.Text = $"↑ {I18n.FormatRate(snap.TotalUpRate)}";
        _kpiUpSub.Text = $"· {I18n.FormatBytes(snap.Up)}";

        if (_viewMode == "stats")
        {
            EnsureStatsUiBuilt();
            _closeFilteredCmd.Visibility = Visibility.Collapsed;

            var (groups, matchedConns, tcpCount, udpCount) = ConnectionAnalytics.AggregateWithCounts(
                snap.Rows, snap.ClosedRows, _statsIncludeClosed, _statsGroupBy, q, _netFilter, _routeFilter, _outboundFilter);
            _currentStats = groups;

            _kpiValues[0].Text = $"{_currentStats.Count} / {matchedConns}";
            _kpiValues[1].Text = $"{tcpCount} / {udpCount}";

            if (_currentStats.Count == 0)
            {
                _boundStatsCount = 0;
                _statsRepeater!.ItemsSource = null;
                ShowEmpty(_statsEmptyHost!, _statsRepeater, isEn ? "No connections available to aggregate." : "暂无可供统计汇总的连接记录。");
                return;
            }

            _statsEmptyHost!.Visibility = Visibility.Collapsed;
            _statsRepeater!.MinHeight = Math.Min(_currentStats.Count * 54.0, Math.Max(160.0, _lastViewportHeight - 210.0));
            _statsRepeater.Visibility = Visibility.Visible;
            var lang = isEn ? "en" : "zh";
            UiKit.SyncRepeater(_statsRepeater, _currentStats.Count, ref _boundStatsCount, (el, idx) =>
            {
                if (el is StatsRowControl row && idx < _currentStats.Count)
                    row.Bind(idx + 1, _currentStats[idx], _statsGroupBy, lang);
            });
            return;
        }

        var isClosed = _viewMode == "closed";
        if (isClosed) EnsureClosedUiBuilt();
        var sourceRows = isClosed ? snap.ClosedRows : snap.Rows;
        var filtered = sourceRows.Where(c => ConnectionAnalytics.MatchesFilters(c, q, _netFilter, _routeFilter, _outboundFilter));
        var effectiveSort = isClosed && _sortBy is "downRate" or "upRate"
            ? (_sortBy == "downRate" ? "downTotal" : "upTotal")
            : _sortBy;
        var sorted = ConnectionAnalytics.SortConnections(filtered, effectiveSort, _sortDesc, _lastRenderUtc);
        if (isClosed) _currentClosedFiltered = sorted;
        else _currentLiveFiltered = sorted;

        _closeFilteredCmd.Visibility = !isClosed && hasFilter && sorted.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        var rowTcp = 0;
        for (var i = 0; i < sorted.Count; i++)
        {
            if (string.Equals(sorted[i].Metadata.Network, "tcp", StringComparison.OrdinalIgnoreCase)) rowTcp++;
        }
        var totalDenom = isClosed ? snap.ClosedRows.Count : snap.TotalConnections;
        _kpiValues[0].Text = $"{sorted.Count} / {totalDenom}";
        _kpiValues[1].Text = $"{rowTcp} / {sorted.Count - rowTcp}";

        var emptyHost = isClosed ? _closedEmptyHost! : _liveEmptyHost;
        var repeater = isClosed ? _closedRepeater! : _liveRepeater;
        ref var boundCount = ref (isClosed ? ref _boundClosedCount : ref _boundLiveCount);

        if (sorted.Count == 0)
        {
            boundCount = 0;
            repeater.ItemsSource = null;
            ShowEmpty(emptyHost, repeater, isClosed
                ? (isEn ? "No closed connection history yet." : "暂无已关闭的连接历史记录。")
                : (isEn ? "No matching connections." : "未找到匹配当前筛选条件的连接。"));
            return;
        }

        emptyHost.Visibility = Visibility.Collapsed;
        repeater.MinHeight = Math.Min(sorted.Count * 54.0, Math.Max(160.0, _lastViewportHeight - 210.0));
        repeater.Visibility = Visibility.Visible;
        UiKit.SyncRepeater(repeater, sorted.Count, ref boundCount, (el, idx) =>
        {
            if (el is ConnectionRowControl row && idx < sorted.Count)
                row.Bind(sorted[idx], isEn, _lastRenderUtc);
        });
    }

    public async Task RefreshAsync(bool forceLive = false)
    {
        if (!_initialized || !_isActive) return;
        var seq = ++_refreshSeq;
        if (!forceLive && _hasInitialRender && UiKit.AreAnimationsEnabled())
        {
            var rem = 380 - (Environment.TickCount64 - _enteredTick);
            if (rem > 0)
            {
                await Task.Delay((int)rem);
                if (seq != _refreshSeq || !_isActive) return;
            }
        }
        var lang = _ctrl.Store.CurrentLanguage;
        var isEn = lang == "en";
        ApplyStaticLabels(lang);

        if (!_ctrl.Core.IsRunning) { ApplyStoppedState(isEn); return; }
        if (_pauseCmd.IsChecked == true && !forceLive)
        {
            if (_lastRenderedSnap != null) ApplySnapshotToUi(_lastRenderedSnap, isEn);
            return;
        }

        ConnectionSnapshotView snap;
        try { snap = await _ctrl.Connections.GetSnapshotAsync(); }
        catch { return; }
        if (seq != _refreshSeq || !_isActive) return;

        if (_pollTimer != null)
        {
            var baseSec = snap.TotalConnections > ConnectionSnapshotService.MaxUiConnections ? 2.0 : 1.0;
            _pollTimer.Interval = TimeSpan.FromSeconds(App.CurrentApp.IsLowPowerState ? baseSec * 2.0 : baseSec);
        }

        ApplySnapshotToUi(snap, isEn);
    }

    private sealed class ConnectionRowContextMenu
    {
        public readonly Action<string> FilterText;
        public readonly Func<ConnectionItem, Task> ShowDetails;
        public readonly Func<string, Task> CloseConn;

        private readonly MenuFlyout _ctxFlyout = new();
        private readonly MenuFlyoutItem _ctxDetailsItem = new(), _ctxCopyHostItem = new(), _ctxCopyEndpointItem = new(),
            _ctxCopyRuleItem = new(), _ctxCopyProcPathItem = new(), _ctxFilterHostItem = new(),
            _ctxFilterOutboundItem = new(), _ctxFilterProcItem = new(), _ctxCloseItem = new();
        private readonly MenuFlyoutSubItem _ctxRuleSubMenu = new();
        private readonly MenuFlyoutItem[] _hostRuleItems = new MenuFlyoutItem[3];
        private readonly MenuFlyoutItem[] _procRuleItems = new MenuFlyoutItem[3];
        private readonly MenuFlyoutSeparator _ctxRuleProcSep = new(), _ctxCloseSep = new();

        private ConnectionItem? _ctxSnapConn;
        private bool _ctxSnapIsEn;
        private string _ctxSnapHostOrIp = "", _ctxSnapEndpoint = "", _ctxSnapOutbound = "", _ctxSnapProc = "", _ctxSnapHostMatchType = "", _ctxSnapHostMatchVal = "";

        public ConnectionRowContextMenu(
            Action<string> onFilterText,
            Action<string> onFilterOutbound,
            Func<ConnectionItem, Task> onShowDetails,
            Func<string, string, string, Task> onAddQuickRule,
            Action<string, string> onCopyText,
            Func<string, Task> onCloseConn)
        {
            FilterText = onFilterText;
            ShowDetails = onShowDetails;
            CloseConn = onCloseConn;

            _ctxDetailsItem.Click += async (_, _) => { if (_ctxSnapConn is { } c) await onShowDetails(c); };
            _ctxCopyHostItem.Click += (_, _) => onCopyText(_ctxSnapHostOrIp, _ctxSnapIsEn ? "host" : "域名/IP");
            _ctxCopyEndpointItem.Click += (_, _) => onCopyText(_ctxSnapEndpoint, _ctxSnapIsEn ? "endpoint" : "目标端点");
            _ctxCopyRuleItem.Click += (_, _) => { if (_ctxSnapConn != null) onCopyText(_ctxSnapConn.Rule, _ctxSnapIsEn ? "rule" : "规则"); };
            _ctxCopyProcPathItem.Click += (_, _) => { if (_ctxSnapConn != null) onCopyText(_ctxSnapConn.Metadata.ProcessPath, _ctxSnapIsEn ? "process path" : "进程路径"); };
            _ctxFilterHostItem.Click += (_, _) => { if (!string.IsNullOrEmpty(_ctxSnapHostOrIp)) onFilterText(_ctxSnapHostOrIp); };
            _ctxFilterOutboundItem.Click += (_, _) => { if (!string.IsNullOrEmpty(_ctxSnapOutbound)) onFilterOutbound(_ctxSnapOutbound); };
            _ctxFilterProcItem.Click += (_, _) => { if (!string.IsNullOrEmpty(_ctxSnapProc)) onFilterText(_ctxSnapProc); };
            _ctxCloseItem.Click += async (_, _) => { if (_ctxSnapConn is { ClosedAtUnixMs: 0, Id.Length: > 0 } c) await onCloseConn(c.Id); };

            string[] targets = ["proxy", "direct", "reject"];
            for (var i = 0; i < 3; i++)
            {
                var t = targets[i];
                _hostRuleItems[i] = new MenuFlyoutItem();
                _hostRuleItems[i].Click += async (_, _) => { if (!string.IsNullOrEmpty(_ctxSnapHostMatchVal)) await onAddQuickRule(_ctxSnapHostMatchType, _ctxSnapHostMatchVal, t); };
                _procRuleItems[i] = new MenuFlyoutItem();
                _procRuleItems[i].Click += async (_, _) => { if (!string.IsNullOrEmpty(_ctxSnapProc)) await onAddQuickRule("process_name", _ctxSnapProc, t); };
                _ctxRuleSubMenu.Items.Add(_hostRuleItems[i]);
            }
            _ctxRuleSubMenu.Items.Add(_ctxRuleProcSep);
            foreach (var p in _procRuleItems) _ctxRuleSubMenu.Items.Add(p);

            foreach (var item in new MenuFlyoutItemBase[]
            {
                _ctxDetailsItem, new MenuFlyoutSeparator(),
                _ctxCopyHostItem, _ctxCopyEndpointItem, _ctxCopyRuleItem, _ctxCopyProcPathItem, new MenuFlyoutSeparator(),
                _ctxFilterHostItem, _ctxFilterOutboundItem, _ctxFilterProcItem, new MenuFlyoutSeparator(),
                _ctxRuleSubMenu, _ctxCloseSep, _ctxCloseItem
            })
            {
                _ctxFlyout.Items.Add(item);
            }
        }

        public void Show(ConnectionRowControl row, FrameworkElement target, ContextRequestedEventArgs args)
        {
            var conn = row.BoundConn;
            if (conn == null) return;

            var isEn = row.BoundIsEn;
            _ctxSnapConn = conn;
            _ctxSnapIsEn = isEn;
            _ctxSnapHostOrIp = ConnectionAnalytics.GetHostOrIp(conn);
            _ctxSnapEndpoint = string.IsNullOrEmpty(conn.Metadata.DestinationPort) ? _ctxSnapHostOrIp : $"{_ctxSnapHostOrIp}:{conn.Metadata.DestinationPort}";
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
            string[] tEn = ["Proxy", "Direct", "Reject"], tZh = ["代理", "直连", "拒绝"];
            string? hostKindEn = null, hostKindZh = null;
            if (ConnectionAnalytics.IsDomainHost(conn.Metadata.Host, out var domain))
            {
                _ctxSnapHostMatchType = "domain_suffix";
                _ctxSnapHostMatchVal = domain;
                hostKindEn = "Domain"; hostKindZh = "域名后缀";
            }
            else if (ConnectionAnalytics.TryNormalizeIp(conn.Metadata.DestinationIp, out var ip) && ip != null)
            {
                _ctxSnapHostMatchType = "ip_cidr";
                _ctxSnapHostMatchVal = ip.ToString();
                hostKindEn = "IP-CIDR"; hostKindZh = "目标 IP";
            }
            else
            {
                _ctxSnapHostMatchType = _ctxSnapHostMatchVal = "";
            }

            var hasHostRule = !string.IsNullOrEmpty(_ctxSnapHostMatchVal);
            var hasProcRule = !string.IsNullOrEmpty(_ctxSnapProc);
            for (var i = 0; i < 3; i++)
            {
                _hostRuleItems[i].Visibility = hasHostRule ? Visibility.Visible : Visibility.Collapsed;
                if (hasHostRule)
                    _hostRuleItems[i].Text = isEn ? $"{hostKindEn} → {tEn[i]} ({_ctxSnapHostMatchVal})" : $"{hostKindZh} → {tZh[i]} ({_ctxSnapHostMatchVal})";

                _procRuleItems[i].Visibility = hasProcRule ? Visibility.Visible : Visibility.Collapsed;
                if (hasProcRule)
                    _procRuleItems[i].Text = isEn ? $"Process → {tEn[i]} ({_ctxSnapProc})" : $"进程规则 → {tZh[i]} ({_ctxSnapProc})";
            }

            _ctxRuleProcSep.Visibility = hasHostRule && hasProcRule ? Visibility.Visible : Visibility.Collapsed;
            _ctxRuleSubMenu.Visibility = hasHostRule || hasProcRule ? Visibility.Visible : Visibility.Collapsed;

            var canClose = conn.ClosedAtUnixMs == 0 && !string.IsNullOrEmpty(conn.Id);
            _ctxCloseSep.Visibility = _ctxCloseItem.Visibility = canClose ? Visibility.Visible : Visibility.Collapsed;
            _ctxCloseItem.Text = isEn ? "Close Connection" : "断开此连接";

            if (args.TryGetPosition(target, out var pt)) _ctxFlyout.ShowAt(target, pt);
            else _ctxFlyout.ShowAt(target);
            args.Handled = true;
        }
    }

    private sealed partial class ConnectionRowControl : Grid
    {
        private readonly BadgeSlot _routeBadge = new();
        private readonly BadgeSlot _netBadge = new();
        private readonly BadgeSlot _closedBadge = new() { Visibility = Visibility.Collapsed };
        private readonly HyperlinkButton _hostBtn = new() { Padding = new Thickness(0), FontSize = 13, FontWeight = FontWeights.SemiBold };
        private readonly TextBlock _durationText = UiKit.Txt(size: 11, subtle: true, mono: true);
        private readonly TextBlock _ruleText = UiKit.Txt(size: 11.5, subtle: true, ellipsis: true);
        private readonly TextBlock _chainText = UiKit.Txt(size: 12, ellipsis: true);
        private readonly TextBlock _trafficText = UiKit.Txt(size: 11, subtle: true, mono: true);
        private readonly Button _actionBtn;
        private readonly FontIcon _actionIcon = UiKit.FluentIcon("\uE711", 10);

        private ConnectionItem? _boundConn;
        private bool _boundIsEn;
        private string _boundHost = "", _boundId = "", _lastStaticConnKey = "";
        private bool _boundIsClosed;

        internal ConnectionItem? BoundConn => _boundConn;
        internal bool BoundIsEn => _boundIsEn;

        public ConnectionRowControl(
            Action<string> onFilterText,
            Func<ConnectionItem, Task> onShowDetails,
            Func<string, Task> onCloseConn,
            Action<ConnectionRowControl, FrameworkElement, ContextRequestedEventArgs> onContextRequested)
        {
            UiKit.StyleCardPanel(this, new Thickness(10, 6, 10, 6), 6);
            ColumnSpacing = 12;
            _chainText.HorizontalAlignment = HorizontalAlignment.Right;
            _trafficText.HorizontalAlignment = HorizontalAlignment.Right;

            _hostBtn.Click += (_, _) => { if (!string.IsNullOrEmpty(_boundHost)) onFilterText(_boundHost); };
            _actionBtn = new Button { Content = _actionIcon, Padding = new Thickness(8, 6, 8, 6), CornerRadius = new CornerRadius(6), VerticalAlignment = VerticalAlignment.Center };
            _actionBtn.Click += async (_, _) =>
            {
                if (_boundIsClosed) { if (_boundConn is { } c) await onShowDetails(c); return; }
                if (string.IsNullOrEmpty(_boundId)) return;
                _actionBtn.IsEnabled = false;
                try { await onCloseConn(_boundId); }
                finally { _actionBtn.IsEnabled = true; }
            };

            var leftStack = UiKit.VStack(2, UiKit.HStack(6, _routeBadge, _netBadge, _closedBadge, _hostBtn, _durationText), _ruleText);
            var rightStack = UiKit.VStack(2, _chainText, _trafficText);
            rightStack.HorizontalAlignment = HorizontalAlignment.Right;
            rightStack.VerticalAlignment = VerticalAlignment.Center;

            ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.35, GridUnitType.Star) });
            ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            SetColumn(leftStack, 0);
            SetColumn(rightStack, 1);
            SetColumn(_actionBtn, 2);
            Children.Add(leftStack);
            Children.Add(rightStack);
            Children.Add(_actionBtn);
            ContextRequested += (_, args) => onContextRequested(this, this, args);
        }

        public void Bind(ConnectionItem conn, bool isEn, DateTimeOffset nowUtc)
        {
            _boundConn = conn;
            _boundIsEn = isEn;
            _boundId = conn.Id;
            _boundIsClosed = conn.ClosedAtUnixMs > 0;

            var staticKey = $"{conn.Id}|{_boundIsClosed}|{isEn}|{UiKit.IsDarkTheme}|{UiKit.IsHighContrast}";
            if (!string.Equals(_lastStaticConnKey, staticKey, StringComparison.Ordinal))
            {
                _lastStaticConnKey = staticKey;
                var lang = isEn ? "en" : "zh";
                _boundHost = ConnectionAnalytics.GetHostOrIp(conn);

                var (routeText, routeTone) = ConnectionAnalytics.ClassifyRoute(conn) switch
                {
                    "direct" => ("DIRECT", "pass"),
                    "reject" => ("REJECT", "fail"),
                    _ => ("PROXY", "accent")
                };
                _routeBadge.Set(routeText, routeTone);

                var netUpper = conn.Metadata.Network.ToUpperInvariant();
                _netBadge.Set(netUpper, string.Equals(netUpper, "UDP", StringComparison.Ordinal) ? "warn" : "indigo");

                if (_boundIsClosed) _closedBadge.Set(isEn ? "CLOSED" : "已关闭", "neutral");
                _closedBadge.SetVisible(_boundIsClosed);

                var endpoint = string.IsNullOrEmpty(conn.Metadata.DestinationPort) ? _boundHost : $"{_boundHost}:{conn.Metadata.DestinationPort}";
                _hostBtn.Content = endpoint;
                _actionIcon.Glyph = _boundIsClosed ? "\uE946" : "\uE711";
                UiKit.SetA11y(_actionBtn, _boundIsClosed
                    ? (isEn ? $"Inspect connection {endpoint}" : $"查看连接详情 {endpoint}")
                    : (isEn ? $"Close connection {endpoint}" : $"断开连接 {endpoint}"));

                var procName = ConnectionAnalytics.GetProcessName(conn);
                var ruleDisplay = !string.IsNullOrEmpty(conn.RulePayload) && !conn.Rule.Contains(conn.RulePayload, StringComparison.OrdinalIgnoreCase)
                    ? $"{conn.Rule} ({conn.RulePayload})"
                    : conn.Rule;
                var metaParts = new List<string>(3);
                if (!string.IsNullOrEmpty(procName)) metaParts.Add(procName);
                if (!string.IsNullOrEmpty(ruleDisplay)) metaParts.Add(ruleDisplay);
                if (!string.IsNullOrEmpty(conn.Metadata.Host) && !string.IsNullOrEmpty(conn.Metadata.DestinationIp) &&
                    !string.Equals(conn.Metadata.Host, conn.Metadata.DestinationIp, StringComparison.OrdinalIgnoreCase))
                {
                    metaParts.Add(conn.Metadata.DestinationIp);
                }
                _ruleText.Text = metaParts.Count > 0 ? string.Join(" · ", metaParts) : "-";
                _chainText.Text = conn.Chains.Count > 0
                    ? string.Join(" → ", Enumerable.Reverse(conn.Chains).Select(c => UiKit.CleanStrategyName(c, lang)))
                    : "-";
            }

            var durStr = ConnectionAnalytics.FormatDuration(ConnectionAnalytics.GetDurationSeconds(conn, nowUtc));
            if (!string.Equals(_durationText.Text, durStr, StringComparison.Ordinal)) _durationText.Text = durStr;

            string trafficStr;
            if (_boundIsClosed)
            {
                var closedAt = DateTimeOffset.FromUnixTimeMilliseconds(conn.ClosedAtUnixMs).ToLocalTime().ToString("HH:mm:ss");
                trafficStr = $"{closedAt} · ↓ {I18n.FormatBytes(conn.Download)} · ↑ {I18n.FormatBytes(conn.Upload)}";
            }
            else if (conn.DownloadRate > 0 || conn.UploadRate > 0)
            {
                var downPart = conn.DownloadRate > 0 ? $"↓ {I18n.FormatRate(conn.DownloadRate)} ({I18n.FormatBytes(conn.Download)})" : $"↓ {I18n.FormatBytes(conn.Download)}";
                var upPart = conn.UploadRate > 0 ? $"↑ {I18n.FormatRate(conn.UploadRate)} ({I18n.FormatBytes(conn.Upload)})" : $"↑ {I18n.FormatBytes(conn.Upload)}";
                trafficStr = $"{downPart} · {upPart}";
            }
            else
            {
                trafficStr = $"↓ {I18n.FormatBytes(conn.Download)} · ↑ {I18n.FormatBytes(conn.Upload)}";
            }
            if (!string.Equals(_trafficText.Text, trafficStr, StringComparison.Ordinal)) _trafficText.Text = trafficStr;
        }

        public void Clear()
        {
            _boundConn = null;
            _boundId = _boundHost = _lastStaticConnKey = "";
            _boundIsClosed = false;
            _actionBtn.IsEnabled = true;
        }
    }

    private sealed partial class StatsRowControl : Button
    {
        private readonly BadgeSlot _rankBadge = new();
        private readonly TextBlock _titleText = UiKit.Txt(size: 13, semi: true, ellipsis: true);
        private readonly BadgeSlot _countBadge = new();
        private readonly TextBlock _speedText = UiKit.Txt(size: 11.5, mono: true);
        private readonly TextBlock _bytesText = UiKit.Txt(size: 11.5, mono: true);
        private readonly TextBlock _pctText = UiKit.Txt(size: 11.5, subtle: true, mono: true);
        private readonly Grid _shareTrack;
        private readonly ColumnDefinition _shareFillCol, _shareEmptyCol;
        private readonly Border _shareFill;
        private ConnectionGroupStat? _boundStat;

        public StatsRowControl(Action<ConnectionGroupStat> onDrillDown)
        {
            HorizontalAlignment = HorizontalAlignment.Stretch;
            HorizontalContentAlignment = HorizontalAlignment.Stretch;
            Padding = new Thickness(12, 8, 12, 8);
            CornerRadius = new CornerRadius(8);
            Click += (_, _) => { if (_boundStat is { } stat) onDrillDown(stat); };

            _pctText.MinWidth = 44;
            _pctText.TextAlignment = TextAlignment.Right;

            var left = UiKit.Cols("Auto,*,Auto", 8, _rankBadge, _titleText, _countBadge);
            var right = UiKit.HStack(10, _speedText, _bytesText, _pctText);
            right.HorizontalAlignment = HorizontalAlignment.Right;
            var topGrid = UiKit.Cols("*,Auto", 12, left, right);

            (_shareTrack, _shareFillCol, _shareEmptyCol, _shareFill) = UiKit.CreateProportionalTrack(UiKit.BrushOf(UiKit.AccessibleAccentColor()), height: 4, cornerRadius: 2);
            _shareTrack.HorizontalAlignment = HorizontalAlignment.Stretch;
            Content = UiKit.VStack(6, topGrid, _shareTrack);
        }

        public void Bind(int rank, ConnectionGroupStat stat, string groupBy, string lang)
        {
            var isEn = lang == "en";
            _boundStat = stat;
            _rankBadge.Set($"#{rank}", rank <= 3 ? "accent" : "neutral");

            var label = string.IsNullOrWhiteSpace(stat.DisplayName)
                ? groupBy switch { "process" => isEn ? "(Unknown Process)" : "(未知进程)", "rule" => isEn ? "(Unmatched)" : "(无规则)", _ => isEn ? "(Unknown)" : "(未知)" }
                : (groupBy == "outbound" ? UiKit.CleanStrategyName(stat.DisplayName, lang) : stat.DisplayName);
            if (!string.Equals(_titleText.Text, label, StringComparison.Ordinal)) _titleText.Text = label;

            var countLabel = stat.ActiveCount > 0 && stat.ActiveCount < stat.ConnectionCount
                ? (isEn ? $"{stat.ActiveCount} live / {stat.ConnectionCount}" : $"{stat.ActiveCount} 活动 / 共 {stat.ConnectionCount}")
                : (isEn ? $"{stat.ConnectionCount} conns" : $"{stat.ConnectionCount} 条连接");
            _countBadge.Set(countLabel, stat.ActiveCount > 0 ? "teal" : "neutral");

            if (stat.DownloadRate > 0 || stat.UploadRate > 0)
            {
                var speedStr = $"↓ {I18n.FormatRate(stat.DownloadRate)} · ↑ {I18n.FormatRate(stat.UploadRate)}";
                if (!string.Equals(_speedText.Text, speedStr, StringComparison.Ordinal)) _speedText.Text = speedStr;
                _speedText.Foreground = UiKit.BrushOf(UiKit.AccessibleSuccessColor());
                _speedText.Visibility = Visibility.Visible;
            }
            else
            {
                _speedText.Visibility = Visibility.Collapsed;
            }

            var bytesStr = $"↓ {I18n.FormatBytes(stat.Download)} · ↑ {I18n.FormatBytes(stat.Upload)}";
            if (!string.Equals(_bytesText.Text, bytesStr, StringComparison.Ordinal)) _bytesText.Text = bytesStr;

            var ratio = Math.Clamp(stat.TrafficShare, 0.0, 1.0);
            var pctStr = $"{ratio * 100.0:0.0}%";
            if (!string.Equals(_pctText.Text, pctStr, StringComparison.Ordinal)) _pctText.Text = pctStr;

            _shareTrack.Background = UiKit.DividerBrush();
            _shareFill.Background = UiKit.BrushOf(UiKit.AccessibleAccentColor());
            _shareFill.Visibility = ratio > 0.0005 ? Visibility.Visible : Visibility.Collapsed;
            UiKit.SetProportionalTrack(_shareFillCol, _shareEmptyCol, ratio);

            ToolTipService.SetToolTip(this, isEn ? $"Click to filter connections for {label}" : $"点击下钻查看「{label}」的连接明细");
            AutomationProperties.SetName(this, $"{label}, {countLabel}, {bytesStr}");
        }

        public void Clear() => _boundStat = null;
    }
}
