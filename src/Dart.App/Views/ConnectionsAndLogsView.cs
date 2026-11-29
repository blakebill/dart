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
using VirtualKey = Windows.System.VirtualKey;
using VirtualKeyModifiers = Windows.System.VirtualKeyModifiers;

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
    private readonly TextBlock _kpiDownVal = new() { Text = "0 B", FontSize = 16, FontWeight = FontWeights.SemiBold };
    private readonly TextBlock _kpiUpLbl = new() { FontSize = 11.5, Foreground = UiKit.SubtleTextBrush() };
    private readonly TextBlock _kpiUpVal = new() { Text = "0 B", FontSize = 16, FontWeight = FontWeights.SemiBold };

    private Grid _kpiGrid = null!;
    private Border _k1 = null!, _k2 = null!, _k3 = null!, _k4 = null!;

    // Official CommandBar + DropDownButton Filters
    private AutoSuggestBox _searchBox = null!;
    private readonly DropDownButton _netDropDown = new() { Height = 32, MinHeight = 32, CornerRadius = new CornerRadius(6), Padding = new Thickness(12, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center, AccessKey = "N" };
    private readonly TextBlock _netDropLabel = new() { FontSize = 13, VerticalAlignment = VerticalAlignment.Center };
    private readonly RadioMenuFlyoutItem _netAllItem = new() { GroupName = "ConnNetGroup", Tag = "", IsChecked = true };
    private readonly RadioMenuFlyoutItem _netTcpItem = new() { GroupName = "ConnNetGroup", Tag = "tcp", Text = "TCP" };
    private readonly RadioMenuFlyoutItem _netUdpItem = new() { GroupName = "ConnNetGroup", Tag = "udp", Text = "UDP" };

    private readonly DropDownButton _routeDropDown = new() { Height = 32, MinHeight = 32, CornerRadius = new CornerRadius(6), Padding = new Thickness(12, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center, AccessKey = "O" };
    private readonly TextBlock _routeDropLabel = new() { FontSize = 13, VerticalAlignment = VerticalAlignment.Center };
    private readonly RadioMenuFlyoutItem _routeAllItem = new() { GroupName = "ConnRouteGroup", Tag = "", IsChecked = true };
    private readonly RadioMenuFlyoutItem _routeProxyItem = new() { GroupName = "ConnRouteGroup", Tag = "proxy" };
    private readonly RadioMenuFlyoutItem _routeDirectItem = new() { GroupName = "ConnRouteGroup", Tag = "direct" };
    private readonly RadioMenuFlyoutItem _routeRejectItem = new() { GroupName = "ConnRouteGroup", Tag = "reject" };

    private readonly CommandBar _cmdBar = new()
    {
        DefaultLabelPosition = CommandBarDefaultLabelPosition.Right,
        Background = UiKit.BrushOf(Microsoft.UI.Colors.Transparent),
        VerticalAlignment = VerticalAlignment.Center
    };
    private readonly AppBarToggleButton _pauseCmd = new() { Icon = new SymbolIcon(Symbol.Pause), AccessKey = "U" };
    private readonly AppBarButton _resetCmd = new() { Icon = new SymbolIcon(Symbol.ClearSelection), Visibility = Visibility.Collapsed, AccessKey = "C" };
    private readonly AppBarButton _closeFilteredCmd = new() { Icon = new SymbolIcon(Symbol.Cancel), Visibility = Visibility.Collapsed };
    private readonly AppBarButton _closeAllCmd = new() { Icon = new SymbolIcon(Symbol.Delete), AccessKey = "X" };

    private Grid _toolbarGrid = null!;
    private StackPanel _leftFilters = null!;

    private readonly Border _emptyHost = new() { Visibility = Visibility.Collapsed };
    private ItemsRepeater _rowsRepeater = null!;
    private ConnectionRowElementFactory _rowFactory = null!;

    private List<ConnectionItem> _currentFiltered = [];
    private string _netFilter = "";
    private string _routeFilter = "";
    private bool _isCompactWidth;
    private bool _isActive;
    private bool _suppressFilterEvents;
    private int _refreshSeq;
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
        _lastRenderedSnap = null;
        _lastRenderedFilterKey = "";
        if (_initialized)
            _rowsRepeater.ItemsSource = Array.Empty<ConnectionItem>();
    }

    public void OnHostMetricsChanged(double viewportWidth, double viewportHeight, bool forceRelayout = false)
    {
        EnsureBuilt();
        if (viewportWidth > 0)
            ApplyResponsiveLayout(viewportWidth, force: forceRelayout);
        if (viewportHeight > 0)
            _emptyHost.MinHeight = Math.Clamp(viewportHeight - 170, 96, 360);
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

    private void EnsureBuilt()
    {
        if (_initialized) return;
        _ctrl ??= App.CurrentApp.Controller;
        _initialized = true;

        _pollTimer = DispatcherQueue.GetForCurrentThread().CreateTimer();
        _pollTimer.Interval = TimeSpan.FromSeconds(2.5);
        _pollTimer.Tick += async (_, _) =>
        {
            // Per windows-apps-develop.pdf p. 182: skip foreground UI polling when display is off
            if (_isActive && _pauseCmd.IsChecked != true && !App.CurrentApp.IsDisplayOff)
            {
                try { await RefreshAsync(); }
                catch { }
            }
        };

        _kpiGrid = new Grid { ColumnSpacing = 8, RowSpacing = 8 };
        _k1 = UiKit.MakePanel(new StackPanel { Spacing = 2, Children = { _kpiActiveLbl, _kpiActiveVal } }, new Thickness(12, 8, 12, 8));
        _k2 = UiKit.MakePanel(new StackPanel { Spacing = 2, Children = { _kpiProtoLbl, _kpiProtoVal } }, new Thickness(12, 8, 12, 8));
        _k3 = UiKit.MakePanel(new StackPanel { Spacing = 2, Children = { _kpiDownLbl, _kpiDownVal } }, new Thickness(12, 8, 12, 8));
        _k4 = UiKit.MakePanel(new StackPanel { Spacing = 2, Children = { _kpiUpLbl, _kpiUpVal } }, new Thickness(12, 8, 12, 8));
        _kpiGrid.Children.Add(_k1);
        _kpiGrid.Children.Add(_k2);
        _kpiGrid.Children.Add(_k3);
        _kpiGrid.Children.Add(_k4);

        _searchBox = UiKit.CreateSearchBox(I18n.T("conns.searchPlaceholder", _ctrl.Store.GetSettings().Language), 240);
        _searchBox.TextChanged += async (_, _) => { if (!_suppressFilterEvents) try { await RefreshAsync(); } catch { } };
        _searchBox.QuerySubmitted += async (_, _) => { if (!_suppressFilterEvents) try { await RefreshAsync(); } catch { } };

        _netDropDown.Content = _netDropLabel;
        var netMenu = new MenuFlyout { Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft };
        void OnNetClick(object s, RoutedEventArgs e)
        {
            if (s is RadioMenuFlyoutItem { Tag: string v }) { _netFilter = v; _ = RefreshAsync(); }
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
            if (s is RadioMenuFlyoutItem { Tag: string v }) { _routeFilter = v; _ = RefreshAsync(); }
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

        _pauseCmd.Click += async (_, _) =>
        {
            ApplyStaticLabels(_ctrl.Store.GetSettings().Language);
            if (_pauseCmd.IsChecked != true)
            {
                try { await RefreshAsync(forceLive: true); }
                catch (Exception ex) { _ctrl.RaiseToast(ex.Message, true); }
            }
        };

        _resetCmd.Click += async (_, _) =>
        {
            _suppressFilterEvents = true;
            _searchBox.Text = "";
            _netFilter = "";
            _routeFilter = "";
            _netAllItem.IsChecked = true;
            _routeAllItem.IsChecked = true;
            _suppressFilterEvents = false;
            try { await RefreshAsync(); }
            catch (Exception ex) { _ctrl.RaiseToast(ex.Message, true); }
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
        _cmdBar.PrimaryCommands.Add(new AppBarSeparator());
        _cmdBar.PrimaryCommands.Add(_closeAllCmd);

        _leftFilters = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { _searchBox, _netDropDown, _routeDropDown }
        };

        _toolbarGrid = new Grid { ColumnSpacing = 8, RowSpacing = 8 };
        _toolbarGrid.Children.Add(_leftFilters);
        _toolbarGrid.Children.Add(_cmdBar);

        _rowFactory = new ConnectionRowElementFactory(
            host => _searchBox.Text = host,
            async connId =>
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

        var root = new StackPanel { Spacing = 8 };
        EntranceNavigationTransitionInfo.SetIsTargetElement(root, true);
        root.Children.Add(_kpiGrid);
        root.Children.Add(UiKit.MakePanel(_toolbarGrid, new Thickness(10, 2, 6, 2)));
        root.Children.Add(_emptyHost);
        root.Children.Add(_rowsRepeater);
        Content = root;

        var initLang = _ctrl.Store.GetSettings().Language;
        ApplyResponsiveLayout(ActualWidth > 0 ? ActualWidth : 1024, force: true);
        ApplyStaticLabels(initLang);
        RenderInitialStateSync(initLang);
    }

    private void OnConnsSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!_initialized) return;
        ApplyResponsiveLayout(e.NewSize.Width, force: false);
    }

    private void ApplyResponsiveLayout(double width, bool force)
    {
        var compact = width < 840;
        if (!force && compact == _isCompactWidth) return;
        _isCompactWidth = compact;

        _kpiGrid.ColumnDefinitions.Clear();
        _kpiGrid.RowDefinitions.Clear();
        _toolbarGrid.ColumnDefinitions.Clear();
        _toolbarGrid.RowDefinitions.Clear();

        if (compact)
        {
            _kpiGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            _kpiGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            _kpiGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            _kpiGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Grid.SetColumn(_k1, 0); Grid.SetRow(_k1, 0);
            Grid.SetColumn(_k2, 1); Grid.SetRow(_k2, 0);
            Grid.SetColumn(_k3, 0); Grid.SetRow(_k3, 1);
            Grid.SetColumn(_k4, 1); Grid.SetRow(_k4, 1);

            _toolbarGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            _toolbarGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Grid.SetColumn(_leftFilters, 0); Grid.SetRow(_leftFilters, 0);
            Grid.SetColumn(_cmdBar, 0); Grid.SetRow(_cmdBar, 1);
        }
        else
        {
            for (var i = 0; i < 4; i++)
                _kpiGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            Grid.SetColumn(_k1, 0); Grid.SetRow(_k1, 0);
            Grid.SetColumn(_k2, 1); Grid.SetRow(_k2, 0);
            Grid.SetColumn(_k3, 2); Grid.SetRow(_k3, 0);
            Grid.SetColumn(_k4, 3); Grid.SetRow(_k4, 0);

            _toolbarGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            _toolbarGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            Grid.SetColumn(_leftFilters, 0); Grid.SetRow(_leftFilters, 0);
            Grid.SetColumn(_cmdBar, 1); Grid.SetRow(_cmdBar, 0);
        }
    }

    private void ApplyStaticLabels(string lang)
    {
        var isEn = lang == "en";
        _kpiActiveLbl.Text = isEn ? "Filtered / Active" : "筛选 / 活动连接";
        _kpiProtoLbl.Text = isEn ? "TCP / UDP" : "TCP / UDP 会话";
        _kpiDownLbl.Text = isEn ? "Active Download" : "累计下载";
        _kpiUpLbl.Text = isEn ? "Active Upload" : "累计上传";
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

        _pauseCmd.Label = _pauseCmd.IsChecked == true ? (isEn ? "Paused" : "已暂停") : (isEn ? "Pause" : "暂停刷新");
        _resetCmd.Label = I18n.T("conns.reset", lang);
        _closeFilteredCmd.Label = I18n.T("conns.closeMatches", lang);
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
                _ctrl.Connections.Invalidate();
            _currentFiltered = [];
            _lastRenderedSnap = null;
            _lastRenderedFilterKey = "";
            _rowsRepeater.ItemsSource = Array.Empty<ConnectionItem>();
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
        _kpiDownVal.Text = "0 B";
        _kpiUpVal.Text = "0 B";
        _currentFiltered = [];
        _lastRenderedSnap = null;
        _lastRenderedFilterKey = "";
        _rowsRepeater.ItemsSource = Array.Empty<ConnectionItem>();
        _rowsRepeater.Visibility = Visibility.Collapsed;
        _emptyHost.Child = UiKit.MakePanel(new TextBlock
        {
            Text = isEn ? "Core is not running. Start it to inspect active connections." : "内核尚未运行，启动后可实时查看活动网络连接。",
            Foreground = UiKit.SubtleTextBrush(),
            FontSize = 12.5
        });
        _emptyHost.Visibility = Visibility.Visible;
    }

    private void ApplySnapshotToUi(ConnectionSnapshotView snap, bool isEn)
    {
        var q = _searchBox.Text.Trim();
        var filterKey = $"{isEn}|{UiKit.IsDarkTheme}|{UiKit.IsHighContrast}|{q}|{_netFilter}|{_routeFilter}";
        if (ReferenceEquals(snap, _lastRenderedSnap) && filterKey == _lastRenderedFilterKey)
            return;
        _lastRenderedSnap = snap;
        _lastRenderedFilterKey = filterKey;

        var hasFilter = !string.IsNullOrEmpty(q) || !string.IsNullOrEmpty(_netFilter) || !string.IsNullOrEmpty(_routeFilter);

        _currentFiltered = snap.Rows.Where(c => MatchesFilters(c, q, _netFilter, _routeFilter)).ToList();
        _resetCmd.Visibility = hasFilter ? Visibility.Visible : Visibility.Collapsed;
        _closeFilteredCmd.Visibility = hasFilter && _currentFiltered.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        var tcpCount = _currentFiltered.Count(c => string.Equals(c.Metadata.Network, "tcp", StringComparison.OrdinalIgnoreCase));
        var udpCount = _currentFiltered.Count - tcpCount;
        _kpiActiveVal.Text = $"{_currentFiltered.Count} / {snap.TotalConnections}";
        _kpiProtoVal.Text = $"{tcpCount} / {udpCount}";
        _kpiDownVal.Text = I18n.FormatBytes(snap.Down);
        _kpiUpVal.Text = I18n.FormatBytes(snap.Up);

        if (_currentFiltered.Count == 0)
        {
            _rowsRepeater.ItemsSource = Array.Empty<ConnectionItem>();
            _rowsRepeater.Visibility = Visibility.Collapsed;
            _emptyHost.Child = UiKit.MakePanel(new TextBlock
            {
                Text = isEn ? "No matching connections." : "未找到匹配当前筛选条件的连接。",
                Foreground = UiKit.SubtleTextBrush(),
                FontSize = 12.5
            });
            _emptyHost.Visibility = Visibility.Visible;
            return;
        }

        _emptyHost.Visibility = Visibility.Collapsed;
        _rowsRepeater.Visibility = Visibility.Visible;
        _rowsRepeater.ItemsSource = _currentFiltered;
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

        // In Pause mode, apply local search/net/route filter changes to the frozen snapshot without hitting the API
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

        // Per windows-apps-develop.pdf p. 181: back off polling interval in Energy Saver / low-power state
        if (_pollTimer != null)
        {
            var baseSec = snap.TotalConnections > snap.Rows.Count ? 4.0 : 2.5;
            _pollTimer.Interval = TimeSpan.FromSeconds(App.CurrentApp.IsLowPowerState ? baseSec * 2.0 : baseSec);
        }

        ApplySnapshotToUi(snap, isEn);
    }

    private void OnRowPrepared(ItemsRepeater sender, ItemsRepeaterElementPreparedEventArgs args)
    {
        if (args.Element is ConnectionRowControl row && args.Index >= 0 && args.Index < _currentFiltered.Count)
            row.Bind(_currentFiltered[args.Index], _ctrl.Store.GetSettings().Language == "en");
    }

    private static void OnRowClearing(ItemsRepeater sender, ItemsRepeaterElementClearingEventArgs args)
    {
        if (args.Element is ConnectionRowControl row)
            row.Clear();
    }

    private static bool MatchesFilters(ConnectionItem c, string q, string net, string route)
    {
        if (!string.IsNullOrEmpty(net) && !string.Equals(c.Metadata.Network, net, StringComparison.OrdinalIgnoreCase))
            return false;

        if (!string.IsNullOrEmpty(route) && ClassifyRoute(c) != route)
            return false;

        if (!string.IsNullOrEmpty(q))
        {
            var hay = $"{c.Metadata.Host}\n{c.Metadata.DestinationIp}\n{c.Metadata.DestinationPort}\n{c.Metadata.Process}\n{c.Metadata.ProcessPath}\n{c.Rule}\n{string.Join(' ', c.Chains)}";
            if (!hay.Contains(q, StringComparison.OrdinalIgnoreCase))
                return false;
        }
        return true;
    }

    internal static string ClassifyRoute(ConnectionItem c)
    {
        foreach (var tok in c.Chains.Append(c.Rule))
        {
            var t = tok.Trim().ToLowerInvariant();
            if (t is "reject" or "reject-drop" or "block") return "reject";
            if (t == "direct") return "direct";
        }
        return "proxy";
    }

    private sealed partial class ConnectionRowElementFactory(
        Action<string> onFilterHost,
        Func<string, Task> onCloseConn) : IElementFactory
    {
        private readonly Stack<ConnectionRowControl> _pool = new();

        public UIElement GetElement(ElementFactoryGetArgs args) =>
            _pool.Count > 0 ? _pool.Pop() : new ConnectionRowControl(onFilterHost, onCloseConn);

        public void RecycleElement(ElementFactoryRecycleArgs args)
        {
            if (args.Element is ConnectionRowControl row)
            {
                row.Clear();
                if (_pool.Count < 40)
                    _pool.Push(row);
            }
        }
    }

    private sealed partial class ConnectionRowControl : UserControl
    {
        private readonly Border _routePillHost = new() { VerticalAlignment = VerticalAlignment.Center };
        private readonly Border _netBadgeHost = new() { VerticalAlignment = VerticalAlignment.Center };
        private readonly HyperlinkButton _hostBtn = new() { Padding = new Thickness(0), FontSize = 13, FontWeight = FontWeights.SemiBold };
        private readonly TextBlock _ruleText = new() { FontSize = 11.5, Foreground = UiKit.SubtleTextBrush(), TextTrimming = TextTrimming.CharacterEllipsis };
        private readonly TextBlock _chainText = new() { FontSize = 12, Foreground = UiKit.PrimaryTextBrush(), TextTrimming = TextTrimming.CharacterEllipsis, HorizontalAlignment = HorizontalAlignment.Right };
        private readonly TextBlock _trafficText = new() { FontSize = 11, FontFamily = UiKit.MonoFontFamily, Foreground = UiKit.SubtleTextBrush(), HorizontalAlignment = HorizontalAlignment.Right };
        private readonly Button _closeBtn;

        private string _boundHost = "";
        private string _boundId = "";

        public ConnectionRowControl(Action<string> onFilterHost, Func<string, Task> onCloseConn)
        {
            _hostBtn.Click += (_, _) =>
            {
                if (!string.IsNullOrEmpty(_boundHost))
                    onFilterHost(_boundHost);
            };

            _closeBtn = new Button
            {
                Content = UiKit.FluentIcon("\uE711", 10),
                Padding = new Thickness(8, 6, 8, 6),
                CornerRadius = new CornerRadius(6),
                VerticalAlignment = VerticalAlignment.Center
            };
            _closeBtn.Click += async (_, _) =>
            {
                var id = _boundId;
                if (string.IsNullOrEmpty(id)) return;
                _closeBtn.IsEnabled = false;
                try { await onCloseConn(id); }
                finally { _closeBtn.IsEnabled = true; }
            };

            var leftTop = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { _routePillHost, _netBadgeHost, _hostBtn } };
            var leftStack = new StackPanel { Spacing = 2, Children = { leftTop, _ruleText } };
            var rightStack = new StackPanel { Spacing = 2, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center, Children = { _chainText, _trafficText } };

            var grid = new Grid { ColumnSpacing = 12 };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.3, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetColumn(leftStack, 0);
            Grid.SetColumn(rightStack, 1);
            Grid.SetColumn(_closeBtn, 2);
            grid.Children.Add(leftStack);
            grid.Children.Add(rightStack);
            grid.Children.Add(_closeBtn);

            Content = UiKit.MakePanel(grid, new Thickness(10, 6, 10, 6), 6);
        }

        public void Bind(ConnectionItem conn, bool isEn)
        {
            var lang = isEn ? "en" : "zh";
            _boundId = conn.Id;
            var hostOrIp = !string.IsNullOrEmpty(conn.Metadata.Host) ? conn.Metadata.Host : conn.Metadata.DestinationIp;
            _boundHost = hostOrIp;

            var routeCat = ClassifyRoute(conn);
            _routePillHost.Child = routeCat switch
            {
                "direct" => UiKit.MakeBadge("DIRECT", "pass"),
                "reject" => UiKit.MakeBadge("REJECT", "fail"),
                _ => UiKit.MakeBadge("PROXY", "accent")
            };

            var isUdp = conn.Metadata.Network.Equals("udp", StringComparison.OrdinalIgnoreCase);
            _netBadgeHost.Child = UiKit.MakeBadge(conn.Metadata.Network.ToUpperInvariant(), isUdp ? "warn" : "indigo");

            var endpoint = string.IsNullOrEmpty(conn.Metadata.DestinationPort)
                ? hostOrIp
                : $"{hostOrIp}:{conn.Metadata.DestinationPort}";
            _hostBtn.Content = endpoint;

            // Per PDF p. 4 ("Buttons and links"): icon-only button must expose accessible name + tooltip
            var closeLabel = isEn ? $"Close connection {endpoint}" : $"断开连接 {endpoint}";
            AutomationProperties.SetName(_closeBtn, closeLabel);
            ToolTipService.SetToolTip(_closeBtn, closeLabel);

            var procName = !string.IsNullOrEmpty(conn.Metadata.Process)
                ? conn.Metadata.Process
                : (!string.IsNullOrEmpty(conn.Metadata.ProcessPath) ? Path.GetFileName(conn.Metadata.ProcessPath) : "");
            var ruleDisplay = !string.IsNullOrEmpty(conn.RulePayload) && !conn.Rule.Contains(conn.RulePayload, StringComparison.OrdinalIgnoreCase)
                ? $"{conn.Rule} ({conn.RulePayload})"
                : conn.Rule;
            _ruleText.Text = string.IsNullOrEmpty(procName)
                ? ruleDisplay
                : $"{procName} · {ruleDisplay}";
            _chainText.Text = conn.Chains.Count > 0
                ? string.Join(" → ", Enumerable.Reverse(conn.Chains).Select(c => UiKit.CleanStrategyName(c, lang)))
                : "-";
            _trafficText.Text = $"↓ {I18n.FormatBytes(conn.Download)} · ↑ {I18n.FormatBytes(conn.Upload)}";
        }

        public void Clear()
        {
            _boundId = "";
            _boundHost = "";
            _closeBtn.IsEnabled = true;
        }
    }
}

public sealed partial class LogsView : Page, IShellPage
{
    private DartController _ctrl = null!;
    private bool _initialized;
    private string _levelFilter = "all";
    private bool _suppressLevelEvent;
    private bool _isCompactWidth;

    // Official SelectorBar + Uniform 32px Compact Log Controls
    private readonly SelectorBar _lvlSelectorBar = new();
    private readonly SelectorBarItem[] _lvlItems = [new(), new(), new(), new(), new()];
    private readonly string[] _lvlKeys = ["all", "debug", "info", "warning", "error"];
    private readonly string[] _lvlI18n = ["logs.all", "logs.debug", "logs.info", "logs.warn", "logs.error"];

    private AutoSuggestBox _logSearch = null!;
    private readonly ToggleButton _wrapBtn = new()
    {
        Height = 32,
        MinHeight = 32,
        Padding = new Thickness(9, 0, 9, 0),
        CornerRadius = new CornerRadius(6),
        VerticalAlignment = VerticalAlignment.Center,
        VerticalContentAlignment = VerticalAlignment.Center,
        IsChecked = true,
        AccessKey = "W"
    };
    private readonly TextBlock _wrapLbl = new() { FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center };
    private readonly ToggleButton _autoScrollBtn = new()
    {
        Height = 32,
        MinHeight = 32,
        Padding = new Thickness(9, 0, 9, 0),
        CornerRadius = new CornerRadius(6),
        VerticalAlignment = VerticalAlignment.Center,
        VerticalContentAlignment = VerticalAlignment.Center,
        IsChecked = true,
        AccessKey = "A"
    };
    private readonly TextBlock _autoScrollLbl = new() { FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center };
    private readonly Button _copyBtn = new()
    {
        Height = 32,
        MinHeight = 32,
        Padding = new Thickness(9, 0, 9, 0),
        CornerRadius = new CornerRadius(6),
        VerticalAlignment = VerticalAlignment.Center,
        VerticalContentAlignment = VerticalAlignment.Center,
        AccessKey = "C"
    };
    private readonly TextBlock _copyLbl = new() { FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center };
    private readonly Button _clearBtn = new()
    {
        Height = 32,
        MinHeight = 32,
        Padding = new Thickness(9, 0, 9, 0),
        CornerRadius = new CornerRadius(6),
        VerticalAlignment = VerticalAlignment.Center,
        VerticalContentAlignment = VerticalAlignment.Center,
        AccessKey = "L"
    };
    private readonly TextBlock _clearLbl = new() { FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center };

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
    // Plain StackPanel with pooled LogRowControl instances (CoreManager caps logs at 400 rows).
    // Eliminates the WinUI 3 ItemsRepeater + StackLayout variable-height anchor-oscillation bug
    // that causes continuous downward jitter when scrolled to the bottom with wrapped text.
    private readonly StackPanel _logStack = new()
    {
        Spacing = 2,
        HorizontalAlignment = HorizontalAlignment.Stretch
    };
    private readonly List<LogRowControl> _activeRows = [];
    private readonly Stack<LogRowControl> _rowPool = new();
    private readonly TextBlock _emptyHint = new() { FontSize = 12.5, Foreground = UiKit.SubtleTextBrush(), Margin = new Thickness(16) };

    private List<LogEntry> _filteredEntries = [];
    private bool _isActive;
    private string _lastRenderKey = "";
    private string _lastAutoScrolledKey = "";

    public string TabKey => "logs";

    public LogsView()
    {
        InitializeComponent();
        SizeChanged += OnLogsSizeChanged;
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        _isActive = true;
        EnsureBuilt();
        UiKit.ApplyArmedPageEntrance(Content as UIElement);
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        _isActive = false;
        _lastRenderKey = "";
        _lastAutoScrolledKey = "";
        _filteredEntries = [];
        if (_initialized)
            ReleaseAllLogRows();
    }

    private void ReleaseAllLogRows()
    {
        _logStack.Children.Clear();
        foreach (var row in _activeRows)
        {
            if (_rowPool.Count < 160)
                _rowPool.Push(row);
        }
        _activeRows.Clear();
    }

    public void OnHostMetricsChanged(double viewportWidth, double viewportHeight, bool forceRelayout = false)
    {
        EnsureBuilt();
        if (viewportWidth > 0)
            ApplyResponsiveLayout(viewportWidth, force: forceRelayout);
        if (viewportHeight > 0)
            UpdateLogScrollHeight(viewportHeight);
    }

    private void UpdateLogScrollHeight(double viewportHeight)
    {
        _viewportHeight = viewportHeight;
        _logScroll.Height = Math.Max(180, viewportHeight - 78.0);
    }

    public Task RefreshPageAsync(CoreRuntimeStatus? preloadedStatus = null)
    {
        EnsureBuilt();
        Refresh();
        return Task.CompletedTask;
    }

    public bool FocusSearchBox()
    {
        if (!_initialized) return false;
        return _logSearch.Focus(FocusState.Keyboard);
    }

    private void EnsureBuilt()
    {
        if (_initialized) return;
        _ctrl ??= App.CurrentApp.Controller;
        _initialized = true;

        for (var i = 0; i < 5; i++)
        {
            _lvlItems[i].Tag = _lvlKeys[i];
            _lvlItems[i].Padding = new Thickness(9, 4, 9, 4);
            _lvlSelectorBar.Items.Add(_lvlItems[i]);
        }
        _lvlSelectorBar.VerticalAlignment = VerticalAlignment.Center;
        _lvlSelectorBar.SelectedItem = _lvlItems[0];
        _lvlSelectorBar.SelectionChanged += (_, _) =>
        {
            if (_suppressLevelEvent) return;
            if (_lvlSelectorBar.SelectedItem is SelectorBarItem { Tag: string key })
            {
                _levelFilter = key;
                Refresh();
            }
        };

        _logSearch = UiKit.CreateSearchBox("搜索关键词...");
        _logSearch.MinWidth = 110;
        _logSearch.MaxWidth = 360;
        _logSearch.HorizontalAlignment = HorizontalAlignment.Stretch;
        _logSearch.TextChanged += (_, _) => Refresh();
        _logSearch.QuerySubmitted += (_, _) => Refresh();

        var wrapIcon = UiKit.FluentIcon("\uE751", 13);
        wrapIcon.VerticalAlignment = VerticalAlignment.Center;
        _wrapBtn.Content = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 5,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { wrapIcon, _wrapLbl }
        };
        _wrapBtn.Click += (_, _) =>
        {
            _wrapLines = _wrapBtn.IsChecked == true;
            ApplyWrapMode();
        };

        var autoIcon = UiKit.FluentIcon("\uE74B", 13);
        autoIcon.VerticalAlignment = VerticalAlignment.Center;
        _autoScrollBtn.Content = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 5,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { autoIcon, _autoScrollLbl }
        };
        _autoScrollBtn.Click += (_, _) =>
        {
            if (_autoScrollBtn.IsChecked == true)
                _lastAutoScrolledKey = "";
            Refresh();
        };

        var copyIcon = UiKit.FluentIcon("\uE8C8", 13);
        copyIcon.VerticalAlignment = VerticalAlignment.Center;
        _copyBtn.Content = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 5,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { copyIcon, _copyLbl }
        };
        _copyBtn.KeyboardAcceleratorPlacementMode = KeyboardAcceleratorPlacementMode.Hidden;
        _copyBtn.KeyboardAccelerators.Add(new KeyboardAccelerator
        {
            Key = VirtualKey.C,
            Modifiers = VirtualKeyModifiers.Control | VirtualKeyModifiers.Shift
        });
        _copyBtn.Click += (_, _) =>
        {
            if (_filteredEntries.Count == 0) return;
            try
            {
                var dp = new DataPackage();
                var text = string.Join(Environment.NewLine, _filteredEntries.Select(e => $"[{e.Timestamp:HH:mm:ss}] [{e.Level.ToUpperInvariant()}] {e.Line}"));
                dp.SetText(text);
                Clipboard.SetContent(dp);
                var isEn = _ctrl.Store.GetSettings().Language == "en";
                _ctrl.RaiseToast(isEn ? $"Copied {_filteredEntries.Count} log entries." : $"已复制 {_filteredEntries.Count} 条日志。", false);
            }
            catch (Exception ex) { _ctrl.RaiseToast(ex.Message, true); }
        };

        var clearIcon = UiKit.FluentIcon("\uE74D", 13);
        clearIcon.VerticalAlignment = VerticalAlignment.Center;
        _clearBtn.Content = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 5,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { clearIcon, _clearLbl }
        };
        _clearBtn.Click += (_, _) => { _ctrl.Core.ClearLogs(); Refresh(); };

        _actionsBar = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { _wrapBtn, _autoScrollBtn, _copyBtn, _clearBtn }
        };

        // Always keep level filter, search box, and action buttons on a single horizontal row
        _toolbar = new Grid { ColumnSpacing = 8 };
        _toolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _toolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _toolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(_lvlSelectorBar, 0);
        Grid.SetColumn(_logSearch, 1);
        Grid.SetColumn(_actionsBar, 2);
        _toolbar.Children.Add(_lvlSelectorBar);
        _toolbar.Children.Add(_logSearch);
        _toolbar.Children.Add(_actionsBar);

        _logScroll.Content = _logStack;

        var logHost = new Grid { Padding = new Thickness(2) };
        logHost.Children.Add(_logScroll);
        logHost.Children.Add(_emptyHint);

        var root = new StackPanel { Spacing = 8 };
        EntranceNavigationTransitionInfo.SetIsTargetElement(root, true);
        root.Children.Add(UiKit.MakePanel(_toolbar, new Thickness(8, 4, 8, 4)));
        root.Children.Add(UiKit.MakePanel(logHost, new Thickness(6)));
        Content = root;

        ApplyResponsiveLayout(ActualWidth > 0 ? ActualWidth : 1024, force: true);
        ApplyWrapMode(rebind: false);
        Refresh();
    }

    private void ApplyWrapMode(bool rebind = true)
    {
        if (_wrapLines)
        {
            _logScroll.HorizontalScrollMode = ScrollMode.Disabled;
            _logScroll.HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
            _logStack.HorizontalAlignment = HorizontalAlignment.Stretch;
            _logScroll.ChangeView(0, null, null, disableAnimation: true);
        }
        else
        {
            _logScroll.HorizontalScrollMode = ScrollMode.Auto;
            _logScroll.HorizontalScrollBarVisibility = ScrollBarVisibility.Auto;
            _logStack.HorizontalAlignment = HorizontalAlignment.Left;
        }

        if (rebind)
        {
            _lastRenderKey = "";
            _lastAutoScrolledKey = "";
            Refresh();
        }
    }

    private void OnLogsSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!_initialized) return;
        ApplyResponsiveLayout(e.NewSize.Width, force: false);
    }

    private void ApplyResponsiveLayout(double width, bool force)
    {
        // Stay on a single row at all normal window widths; only collapse button labels to icon-only on very narrow widths
        var compact = width < 720;
        if (!force && compact == _isCompactWidth) return;
        _isCompactWidth = compact;

        var lblVis = compact ? Visibility.Collapsed : Visibility.Visible;
        _wrapLbl.Visibility = lblVis;
        _autoScrollLbl.Visibility = lblVis;
        _copyLbl.Visibility = lblVis;
        _clearLbl.Visibility = lblVis;

        var btnPad = compact ? new Thickness(8, 0, 8, 0) : new Thickness(9, 0, 9, 0);
        _wrapBtn.Padding = btnPad;
        _autoScrollBtn.Padding = btnPad;
        _copyBtn.Padding = btnPad;
        _clearBtn.Padding = btnPad;
        _logSearch.MinWidth = compact ? 100 : 110;
        _logSearch.MaxWidth = compact ? 220 : 360;

        UpdateLogScrollHeight(_viewportHeight);
    }

    public void Refresh()
    {
        if (!_initialized) return;
        var lang = _ctrl.Store.GetSettings().Language;
        var isEn = lang == "en";

        _suppressLevelEvent = true;
        for (var i = 0; i < 5; i++)
        {
            _lvlItems[i].Text = I18n.T(_lvlI18n[i], lang);
            if (_lvlKeys[i] == _levelFilter && !ReferenceEquals(_lvlSelectorBar.SelectedItem, _lvlItems[i]))
                _lvlSelectorBar.SelectedItem = _lvlItems[i];
        }
        _suppressLevelEvent = false;

        var searchPh = isEn ? "Search logs..." : "搜索日志...";
        _logSearch.PlaceholderText = searchPh;
        AutomationProperties.SetName(_logSearch, searchPh);
        ToolTipService.SetToolTip(_logSearch, $"{searchPh} (Ctrl+F)");

        _wrapLbl.Text = isEn ? "Wrap" : "换行";
        AutomationProperties.SetName(_wrapBtn, isEn ? "Word wrap" : "自动换行");
        ToolTipService.SetToolTip(_wrapBtn, isEn ? "Toggle word wrap / horizontal scroll (Alt+W)" : "切换自动换行 / 横向滚动 (Alt+W)");

        _autoScrollLbl.Text = I18n.T("logs.autoScroll", lang);
        AutomationProperties.SetName(_autoScrollBtn, _autoScrollLbl.Text);
        ToolTipService.SetToolTip(_autoScrollBtn, $"{_autoScrollLbl.Text} (Alt+A)");
        _copyLbl.Text = isEn ? "Copy" : "复制";
        AutomationProperties.SetName(_copyBtn, _copyLbl.Text);
        ToolTipService.SetToolTip(_copyBtn, isEn ? "Copy filtered logs (Ctrl+Shift+C)" : "复制筛选日志 (Ctrl+Shift+C)");
        _clearLbl.Text = I18n.T("logs.clear", lang);
        AutomationProperties.SetName(_clearBtn, _clearLbl.Text);
        ToolTipService.SetToolTip(_clearBtn, $"{_clearLbl.Text} (Alt+L)");

        var entries = _ctrl.Core.GetRecentLogs();
        if (_levelFilter != "all")
            entries = entries.Where(e => e.Level == _levelFilter).ToList();

        var q = _logSearch.Text.Trim();
        if (!string.IsNullOrEmpty(q))
            entries = entries.Where(e => e.Line.Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();

        var firstSeq = entries.Count > 0 ? entries[0].Sequence : 0L;
        var lastSeq = entries.Count > 0 ? entries[^1].Sequence : 0L;
        var themeKey = (UiKit.IsDarkTheme ? 1 : 0) | (UiKit.IsHighContrast ? 2 : 0);
        var renderKey = $"{entries.Count}|{firstSeq}|{lastSeq}|{_levelFilter}|{q}|{_wrapLines}|{lang}|{themeKey}";
        _emptyHint.Text = isEn ? "No logs yet." : "暂无日志。";
        _emptyHint.Visibility = entries.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        var scrollKey = entries.Count > 0 ? $"{lastSeq}|{_levelFilter}|{q}|{_wrapLines}" : "";
        if (renderKey == _lastRenderKey)
        {
            if (_autoScrollBtn.IsChecked == true && entries.Count > 0 && scrollKey != _lastAutoScrolledKey)
            {
                _lastAutoScrolledKey = scrollKey;
                ScrollLogsToBottomOnce();
            }
            return;
        }
        _lastRenderKey = renderKey;
        _filteredEntries = entries;

        // Grow or shrink pooled StackPanel rows incrementally so existing rows keep exact layout and selection
        while (_activeRows.Count > entries.Count)
        {
            var lastIdx = _activeRows.Count - 1;
            var row = _activeRows[lastIdx];
            _activeRows.RemoveAt(lastIdx);
            _logStack.Children.RemoveAt(lastIdx);
            if (_rowPool.Count < 400)
                _rowPool.Push(row);
        }

        while (_activeRows.Count < entries.Count)
        {
            var row = _rowPool.Count > 0 ? _rowPool.Pop() : new LogRowControl();
            _activeRows.Add(row);
            _logStack.Children.Add(row);
        }

        for (var i = 0; i < entries.Count; i++)
            _activeRows[i].BindIfChanged(entries[i], _wrapLines, themeKey);

        if (_autoScrollBtn.IsChecked == true && entries.Count > 0 && scrollKey != _lastAutoScrolledKey)
        {
            _lastAutoScrolledKey = scrollKey;
            ScrollLogsToBottomOnce();
        }
    }

    private void ScrollLogsToBottomOnce()
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!_isActive || !_initialized || _autoScrollBtn.IsChecked != true) return;
            _logScroll.UpdateLayout();
            var targetY = _logScroll.ScrollableHeight;
            if (Math.Abs(_logScroll.VerticalOffset - targetY) > 1.0)
                _logScroll.ChangeView(_wrapLines ? 0 : null, targetY, null, disableAnimation: true);
        });
    }

    private sealed partial class LogRowControl : UserControl
    {
        private readonly ColumnDefinition _msgColDef = new() { Width = new GridLength(1, GridUnitType.Star) };
        private readonly TextBlock _timeText = new()
        {
            Width = 64,
            FontSize = 11.5,
            FontFamily = UiKit.MonoFontFamily,
            Foreground = UiKit.SubtleTextBrush(),
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 2, 0, 0)
        };
        private readonly Border _lvlBadgeHost = new()
        {
            MinWidth = 44,
            VerticalAlignment = VerticalAlignment.Top,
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
            IsTextSelectionEnabled = true
        };
        private bool _appliedWrap = true;
        private long _boundSeq = -1;
        private int _boundThemeKey = -1;

        public LogRowControl()
        {
            var g = new Grid { ColumnSpacing = 8, Padding = new Thickness(6, 3, 6, 3) };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            g.ColumnDefinitions.Add(_msgColDef);
            Grid.SetColumn(_timeText, 0);
            Grid.SetColumn(_lvlBadgeHost, 1);
            Grid.SetColumn(_msgText, 2);
            g.Children.Add(_timeText);
            g.Children.Add(_lvlBadgeHost);
            g.Children.Add(_msgText);
            Content = g;
        }

        public void BindIfChanged(LogEntry e, bool wrapLines, int themeKey)
        {
            if (_boundSeq == e.Sequence && _appliedWrap == wrapLines && _boundThemeKey == themeKey)
                return;

            _boundSeq = e.Sequence;
            _boundThemeKey = themeKey;

            if (_appliedWrap != wrapLines)
            {
                _appliedWrap = wrapLines;
                _msgColDef.Width = wrapLines ? new GridLength(1, GridUnitType.Star) : GridLength.Auto;
                _msgText.TextWrapping = wrapLines ? TextWrapping.Wrap : TextWrapping.NoWrap;
            }

            _timeText.Text = e.Timestamp.ToString("HH:mm:ss");
            _timeText.Foreground = UiKit.SubtleTextBrush();
            var (tag, status) = e.Level switch
            {
                "error" => ("ERR", "fail"),
                "warning" => ("WRN", "warn"),
                "debug" => ("DBG", "neutral"),
                _ => ("INF", "accent")
            };
            _lvlBadgeHost.Child = UiKit.MakeBadge(tag, status);
            _msgText.Text = e.Line;
            _msgText.Foreground = e.Level == "error" ? UiKit.BrushOf(UiKit.AccessibleDangerColor()) : UiKit.PrimaryTextBrush();
        }
    }
}
