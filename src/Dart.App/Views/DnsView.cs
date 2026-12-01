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
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Navigation;
using Windows.ApplicationModel.DataTransfer;

namespace Dart.App.Views;

public sealed partial class DnsView : Page, IShellPage
{
    private DartController _ctrl = null!;
    private DispatcherQueueTimer? _pollTimer;
    private bool _initialized;

    // 4-KPI Summary Strip (aligned with ConnectionsView)
    private readonly TextBlock _kpiRecordsLbl = new() { FontSize = 11.5, Foreground = UiKit.SubtleTextBrush() };
    private readonly TextBlock _kpiRecordsVal = new() { Text = "0", FontSize = 16, FontWeight = FontWeights.SemiBold, Foreground = UiKit.PrimaryTextBrush() };
    private readonly TextBlock _kpiCacheLbl = new() { FontSize = 11.5, Foreground = UiKit.SubtleTextBrush() };
    private readonly TextBlock _kpiCacheVal = new() { Text = "0", FontSize = 16, FontWeight = FontWeights.SemiBold };
    private readonly TextBlock _kpiFakeIpLbl = new() { FontSize = 11.5, Foreground = UiKit.SubtleTextBrush() };
    private readonly TextBlock _kpiFakeIpVal = new() { Text = "0", FontSize = 16, FontWeight = FontWeights.SemiBold };
    private readonly TextBlock _kpiTotalLbl = new() { FontSize = 11.5, Foreground = UiKit.SubtleTextBrush() };
    private readonly TextBlock _kpiTotalVal = new() { Text = "0", FontSize = 16, FontWeight = FontWeights.SemiBold, Foreground = UiKit.PrimaryTextBrush() };

    private Grid _kpiGrid = null!;
    private Border _k1 = null!, _k2 = null!, _k3 = null!, _k4 = null!;

    // Filters + CommandBar
    private AutoSuggestBox _searchBox = null!;
    private readonly DropDownButton _srcDropDown = new() { Height = 32, MinHeight = 32, CornerRadius = new CornerRadius(6), Padding = new Thickness(12, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center, AccessKey = "S" };
    private readonly TextBlock _srcDropLabel = new() { FontSize = 13, VerticalAlignment = VerticalAlignment.Center };
    private readonly RadioMenuFlyoutItem _srcAllItem = new() { GroupName = "DnsSrcGroup", Tag = "", IsChecked = true };
    private readonly RadioMenuFlyoutItem _srcFakeIpItem = new() { GroupName = "DnsSrcGroup", Tag = "fake-ip", Text = "Fake-IP" };
    private readonly RadioMenuFlyoutItem _srcCacheItem = new() { GroupName = "DnsSrcGroup", Tag = "cache" };
    private readonly RadioMenuFlyoutItem _srcUpstreamItem = new() { GroupName = "DnsSrcGroup", Tag = "upstream" };
    private readonly RadioMenuFlyoutItem _srcHostsItem = new() { GroupName = "DnsSrcGroup", Tag = "hosts", Text = "Hosts" };
    private readonly RadioMenuFlyoutItem _srcErrorItem = new() { GroupName = "DnsSrcGroup", Tag = "error" };

    private readonly DropDownButton _typeDropDown = new() { Height = 32, MinHeight = 32, CornerRadius = new CornerRadius(6), Padding = new Thickness(12, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center, AccessKey = "T" };
    private readonly TextBlock _typeDropLabel = new() { FontSize = 13, VerticalAlignment = VerticalAlignment.Center };
    private readonly RadioMenuFlyoutItem _typeAllItem = new() { GroupName = "DnsTypeGroup", Tag = "", IsChecked = true };
    private readonly RadioMenuFlyoutItem _typeAItem = new() { GroupName = "DnsTypeGroup", Tag = "A", Text = "A" };
    private readonly RadioMenuFlyoutItem _typeAaaaItem = new() { GroupName = "DnsTypeGroup", Tag = "AAAA", Text = "AAAA" };
    private readonly RadioMenuFlyoutItem _typeHttpsItem = new() { GroupName = "DnsTypeGroup", Tag = "HTTPS", Text = "HTTPS" };
    private readonly RadioMenuFlyoutItem _typeHostItem = new() { GroupName = "DnsTypeGroup", Tag = "HOST", Text = "HOST" };

    private readonly TextBlock _hideFakeIpLbl = new() { FontSize = 12.5, Foreground = UiKit.PrimaryTextBrush(), VerticalAlignment = VerticalAlignment.Center };
    private readonly CheckBox _hideFakeIpCheck = new()
    {
        MinWidth = 0,
        Margin = new Thickness(4, 0, 0, 0),
        Padding = new Thickness(6, 0, 0, 0),
        VerticalAlignment = VerticalAlignment.Center
    };

    private readonly CommandBar _cmdBar = new()
    {
        DefaultLabelPosition = CommandBarDefaultLabelPosition.Right,
        Background = UiKit.BrushOf(Microsoft.UI.Colors.Transparent),
        VerticalAlignment = VerticalAlignment.Center
    };
    private readonly AppBarToggleButton _pauseCmd = new() { Icon = new SymbolIcon(Symbol.Pause), AccessKey = "U" };
    private readonly AppBarButton _resetCmd = new() { Icon = new SymbolIcon(Symbol.ClearSelection), Visibility = Visibility.Collapsed, AccessKey = "C" };
    private readonly AppBarButton _clearListCmd = new() { Icon = new SymbolIcon(Symbol.Clear), AccessKey = "L" };
    private readonly AppBarButton _flushDnsCmd = new() { Icon = new SymbolIcon(Symbol.Refresh), AccessKey = "D" };
    private readonly AppBarButton _flushFakeIpCmd = new() { Icon = new SymbolIcon(Symbol.Delete), AccessKey = "K" };

    private Grid _toolbarGrid = null!;
    private StackPanel _leftFilters = null!;

    private readonly Border _emptyHost = new() { Visibility = Visibility.Collapsed };
    private ItemsRepeater _rowsRepeater = null!;
    private DnsRowElementFactory _rowFactory = null!;

    private List<DnsRecordItem> _currentFiltered = [];
    private string _srcFilter = "";
    private string _typeFilter = "";
    private bool _isCompactKpi;
    private bool _isCompactToolbar;
    private bool _isActive;
    private bool _suppressFilterEvents;
    private int _refreshSeq;
    private DnsRecordsSnapshot? _lastSnap;
    private string _lastRenderSig = "";

    public string TabKey => "dns";

    public DnsView()
    {
        InitializeComponent();
        SizeChanged += OnDnsSizeChanged;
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
        SetPollingActive(false);
        _currentFiltered = [];
        _lastSnap = null;
        _lastRenderSig = "";
        if (_initialized)
            _rowsRepeater.ItemsSource = null;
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
            if (_isActive && _pauseCmd.IsChecked != true && !App.CurrentApp.IsDisplayOff)
            {
                try { await RefreshAsync(); }
                catch { }
            }
        };

        _kpiGrid = new Grid { ColumnSpacing = 8, RowSpacing = 8 };
        _k1 = UiKit.MakePanel(new StackPanel { Spacing = 2, Children = { _kpiRecordsLbl, _kpiRecordsVal } }, new Thickness(12, 8, 12, 8));
        _k2 = UiKit.MakePanel(new StackPanel { Spacing = 2, Children = { _kpiCacheLbl, _kpiCacheVal } }, new Thickness(12, 8, 12, 8));
        _k3 = UiKit.MakePanel(new StackPanel { Spacing = 2, Children = { _kpiFakeIpLbl, _kpiFakeIpVal } }, new Thickness(12, 8, 12, 8));
        _k4 = UiKit.MakePanel(new StackPanel { Spacing = 2, Children = { _kpiTotalLbl, _kpiTotalVal } }, new Thickness(12, 8, 12, 8));
        _kpiGrid.Children.Add(_k1);
        _kpiGrid.Children.Add(_k2);
        _kpiGrid.Children.Add(_k3);
        _kpiGrid.Children.Add(_k4);

        _searchBox = UiKit.CreateSearchBox(I18n.T("dns.searchPlaceholder", _ctrl.Store.GetSettings().Language), 190);
        _searchBox.TextChanged += async (_, _) => { if (!_suppressFilterEvents) try { await RefreshAsync(); } catch { } };
        _searchBox.QuerySubmitted += async (_, _) => { if (!_suppressFilterEvents) try { await RefreshAsync(); } catch { } };

        _srcDropDown.Content = _srcDropLabel;
        var srcMenu = new MenuFlyout { Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft };
        void OnSrcClick(object s, RoutedEventArgs e)
        {
            if (s is RadioMenuFlyoutItem { Tag: string v })
            {
                _srcFilter = v;
                if (v == "fake-ip" && _hideFakeIpCheck.IsChecked == true)
                {
                    _hideFakeIpCheck.IsChecked = false;
                    _ctrl.Store.UpdateSettings(st => st.DnsHideFakeIp = false);
                }
                _ = RefreshAsync();
            }
        }
        _srcAllItem.Click += OnSrcClick;
        _srcFakeIpItem.Click += OnSrcClick;
        _srcCacheItem.Click += OnSrcClick;
        _srcUpstreamItem.Click += OnSrcClick;
        _srcHostsItem.Click += OnSrcClick;
        _srcErrorItem.Click += OnSrcClick;
        srcMenu.Items.Add(_srcAllItem);
        srcMenu.Items.Add(_srcFakeIpItem);
        srcMenu.Items.Add(_srcCacheItem);
        srcMenu.Items.Add(_srcUpstreamItem);
        srcMenu.Items.Add(_srcHostsItem);
        srcMenu.Items.Add(_srcErrorItem);
        _srcDropDown.Flyout = srcMenu;

        _typeDropDown.Content = _typeDropLabel;
        var typeMenu = new MenuFlyout { Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft };
        void OnTypeClick(object s, RoutedEventArgs e)
        {
            if (s is RadioMenuFlyoutItem { Tag: string v }) { _typeFilter = v; _ = RefreshAsync(); }
        }
        _typeAllItem.Click += OnTypeClick;
        _typeAItem.Click += OnTypeClick;
        _typeAaaaItem.Click += OnTypeClick;
        _typeHttpsItem.Click += OnTypeClick;
        _typeHostItem.Click += OnTypeClick;
        typeMenu.Items.Add(_typeAllItem);
        typeMenu.Items.Add(_typeAItem);
        typeMenu.Items.Add(_typeAaaaItem);
        typeMenu.Items.Add(_typeHttpsItem);
        typeMenu.Items.Add(_typeHostItem);
        _typeDropDown.Flyout = typeMenu;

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
            _srcFilter = "";
            _typeFilter = "";
            _srcAllItem.IsChecked = true;
            _typeAllItem.IsChecked = true;
            _suppressFilterEvents = false;
            try { await RefreshAsync(); }
            catch (Exception ex) { _ctrl.RaiseToast(ex.Message, true); }
        };

        _clearListCmd.Click += async (_, _) =>
        {
            _clearListCmd.IsEnabled = false;
            var isEn = _ctrl.Store.GetSettings().Language == "en";
            try
            {
                await _ctrl.Api.ClearDnsRecordsAsync();
                await RefreshAsync(forceLive: true);
            }
            catch (Exception ex) { _ctrl.RaiseToast(ex.Message, true); }
            finally
            {
                _clearListCmd.IsEnabled = _ctrl.Core.IsRunning && (_lastSnap?.Supported ?? true);
            }
        };

        _flushDnsCmd.Click += async (_, _) =>
        {
            _flushDnsCmd.IsEnabled = false;
            var isEn = _ctrl.Store.GetSettings().Language == "en";
            try
            {
                var ok = await _ctrl.Api.FlushDnsCacheAsync();
                _ctrl.RaiseToast(
                    ok
                        ? (isEn ? "DNS cache flushed." : "已刷新内核 DNS 缓存。")
                        : (isEn ? "Active core does not support DNS cache flush." : "当前内核不支持刷新 DNS 缓存。"),
                    !ok);
                await RefreshAsync(forceLive: true);
            }
            catch (Exception ex) { _ctrl.RaiseToast(ex.Message, true); }
            finally { _flushDnsCmd.IsEnabled = _ctrl.Core.IsRunning; }
        };

        _flushFakeIpCmd.Click += async (_, _) =>
        {
            _flushFakeIpCmd.IsEnabled = false;
            var isEn = _ctrl.Store.GetSettings().Language == "en";
            try
            {
                var ok = await _ctrl.Api.FlushFakeIpCacheAsync();
                _ctrl.RaiseToast(
                    ok
                        ? (isEn ? "Fake-IP cache pool flushed." : "已清空 Fake-IP 映射缓存池。")
                        : (isEn ? "Active core does not support Fake-IP flush." : "当前内核不支持清空 Fake-IP 缓存。"),
                    !ok);
                await RefreshAsync(forceLive: true);
            }
            catch (Exception ex) { _ctrl.RaiseToast(ex.Message, true); }
            finally { _flushFakeIpCmd.IsEnabled = _ctrl.Core.IsRunning; }
        };

        _cmdBar.PrimaryCommands.Add(_pauseCmd);
        _cmdBar.PrimaryCommands.Add(_resetCmd);
        _cmdBar.PrimaryCommands.Add(_clearListCmd);
        _cmdBar.PrimaryCommands.Add(_flushDnsCmd);
        _cmdBar.PrimaryCommands.Add(_flushFakeIpCmd);

        _hideFakeIpCheck.Content = _hideFakeIpLbl;
        _hideFakeIpCheck.IsChecked = _ctrl.Store.GetSettings().DnsHideFakeIp;
        _hideFakeIpCheck.Click += async (_, _) =>
        {
            var hide = _hideFakeIpCheck.IsChecked == true;
            _ctrl.Store.UpdateSettings(s => s.DnsHideFakeIp = hide);
            if (hide && _srcFilter == "fake-ip")
            {
                _srcFilter = "";
                _srcAllItem.IsChecked = true;
            }
            var lang = _ctrl.Store.GetSettings().Language;
            ApplyStaticLabels(lang);
            if (_lastSnap != null)
                ApplySnapshotToUi(_lastSnap, lang == "en");
            else
            {
                try { await RefreshAsync(); }
                catch { }
            }
        };

        _leftFilters = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { _searchBox, _srcDropDown, _typeDropDown, _hideFakeIpCheck }
        };

        _toolbarGrid = new Grid { ColumnSpacing = 8, RowSpacing = 8 };
        _toolbarGrid.Children.Add(_leftFilters);
        _toolbarGrid.Children.Add(_cmdBar);

        _rowFactory = new DnsRowElementFactory(
            domain => _searchBox.Text = domain,
            text =>
            {
                try
                {
                    var pkg = new DataPackage();
                    pkg.SetText(text);
                    Clipboard.SetContent(pkg);
                    var isEn = _ctrl.Store.GetSettings().Language == "en";
                    _ctrl.RaiseToast(isEn ? "Copied DNS record." : "已复制 DNS 记录。", false);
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
        if (!_ctrl.Core.IsRunning)
            ApplyStoppedState(initLang == "en");
    }

    private void OnDnsSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!_initialized) return;
        ApplyResponsiveLayout(e.NewSize.Width, force: false);
    }

    private void ApplyResponsiveLayout(double width, bool force)
    {
        var kpiCompact = width < 700;
        var toolbarCompact = width < 920;
        if (!force && kpiCompact == _isCompactKpi && toolbarCompact == _isCompactToolbar) return;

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

        if (force || toolbarCompact != _isCompactToolbar)
        {
            _isCompactToolbar = toolbarCompact;
            _toolbarGrid.ColumnDefinitions.Clear();
            _toolbarGrid.RowDefinitions.Clear();

            if (toolbarCompact)
            {
                _toolbarGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                _toolbarGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                Grid.SetColumn(_leftFilters, 0); Grid.SetRow(_leftFilters, 0);
                Grid.SetColumn(_cmdBar, 0); Grid.SetRow(_cmdBar, 1);
            }
            else
            {
                _toolbarGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                _toolbarGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                Grid.SetColumn(_leftFilters, 0); Grid.SetRow(_leftFilters, 0);
                Grid.SetColumn(_cmdBar, 1); Grid.SetRow(_cmdBar, 0);
            }
        }
    }

    private void ApplyStaticLabels(string lang)
    {
        var isEn = lang == "en";
        _kpiRecordsLbl.Text = isEn ? "Filtered / Records" : "筛选 / 记录数";
        _kpiCacheLbl.Text = isEn ? "DNS Cache" : "DNS 缓存条目";
        _kpiFakeIpLbl.Text = isEn ? "Fake-IP Pool" : "Fake-IP 映射池";
        _kpiTotalLbl.Text = isEn ? "Queries / Cache Rate" : "累计解析 / 缓存命中";
        _kpiCacheVal.Foreground = UiKit.BrushOf(UiKit.AccessibleSuccessColor());
        _kpiFakeIpVal.Foreground = UiKit.BrushOf(UiKit.AccessibleAccentColor());

        var searchPh = I18n.T("dns.searchPlaceholder", lang);
        _searchBox.PlaceholderText = searchPh;
        AutomationProperties.SetName(_searchBox, searchPh);
        ToolTipService.SetToolTip(_searchBox, $"{searchPh} (Ctrl+F)");

        _srcAllItem.Text = I18n.T("dns.allSources", lang);
        _srcCacheItem.Text = isEn ? "Cache Hit" : "缓存命中";
        _srcUpstreamItem.Text = isEn ? "Upstream" : "上游解析";
        _srcErrorItem.Text = isEn ? "Error" : "解析失败";
        _srcDropLabel.Text = _srcFilter switch
        {
            "fake-ip" => "Fake-IP",
            "cache" => _srcCacheItem.Text,
            "upstream" => _srcUpstreamItem.Text,
            "hosts" => "Hosts",
            "error" => _srcErrorItem.Text,
            _ => _srcAllItem.Text
        };
        AutomationProperties.SetName(_srcDropDown, isEn ? "DNS source filter" : "DNS 来源筛选");

        _typeAllItem.Text = I18n.T("dns.allTypes", lang);
        _typeDropLabel.Text = string.IsNullOrEmpty(_typeFilter) ? _typeAllItem.Text : _typeFilter;
        AutomationProperties.SetName(_typeDropDown, isEn ? "DNS record type filter" : "DNS 记录类型筛选");

        _hideFakeIpLbl.Text = isEn ? "Hide Fake-IP" : "隐藏 Fake-IP";
        _hideFakeIpLbl.Foreground = UiKit.PrimaryTextBrush();
        AutomationProperties.SetName(_hideFakeIpCheck, _hideFakeIpLbl.Text);
        ToolTipService.SetToolTip(_hideFakeIpCheck, isEn
            ? "Hide Fake-IP entries and show only real DNS resolutions"
            : "隐藏 Fake-IP 与拦截项，仅显示真实上游与缓存解析");

        _pauseCmd.Label = _pauseCmd.IsChecked == true ? (isEn ? "Paused" : "已暂停") : (isEn ? "Pause" : "暂停");
        _resetCmd.Label = I18n.T("dns.reset", lang);
        _clearListCmd.Label = I18n.T("dns.clearList", lang);
        _flushDnsCmd.Label = I18n.T("dns.flushDns", lang);
        _flushFakeIpCmd.Label = I18n.T("dns.flushFakeIp", lang);
        ToolTipService.SetToolTip(_pauseCmd, isEn ? "Pause / resume live refresh" : "暂停 / 恢复实时刷新");
        ToolTipService.SetToolTip(_clearListCmd, isEn ? "Clear displayed DNS query history" : "清空当前显示的 DNS 查询记录");
        ToolTipService.SetToolTip(_flushDnsCmd, isEn ? "Clear cached real DNS answers in core memory" : "清除内核内存中的真实 DNS 解析缓存");
        ToolTipService.SetToolTip(_flushFakeIpCmd, isEn ? "Clear 198.18.x.x Fake-IP domain mapping pool" : "清空 198.18.x.x Fake-IP 域名映射池");
    }

    public void SetPollingActive(bool active)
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
            _currentFiltered = [];
            _lastSnap = null;
            _lastRenderSig = "";
            _rowsRepeater.ItemsSource = null;
        }
    }

    private void ApplyStoppedState(bool isEn)
    {
        _kpiRecordsVal.Text = "0";
        _kpiCacheVal.Text = "0";
        _kpiFakeIpVal.Text = "0";
        _kpiTotalVal.Text = "0";
        _flushDnsCmd.IsEnabled = false;
        _flushFakeIpCmd.IsEnabled = false;
        _clearListCmd.IsEnabled = false;
        _currentFiltered = [];
        _lastSnap = null;
        _lastRenderSig = "";
        _rowsRepeater.ItemsSource = null;
        _rowsRepeater.Visibility = Visibility.Collapsed;
        _emptyHost.Child = UiKit.MakePanel(new TextBlock
        {
            Text = isEn
                ? "Core is not running. Start it to inspect live DNS queries and flush DNS/Fake-IP caches."
                : "内核尚未运行，启动后可查看实时 DNS 解析记录并手动刷新 DNS / Fake-IP 缓存。",
            Foreground = UiKit.SubtleTextBrush(),
            FontSize = 12.5
        });
        _emptyHost.Visibility = Visibility.Visible;
    }

    private void ApplySnapshotToUi(DnsRecordsSnapshot snap, bool isEn)
    {
        _flushDnsCmd.IsEnabled = true;
        _flushFakeIpCmd.IsEnabled = true;
        _clearListCmd.IsEnabled = snap.Supported;

        if (!snap.Supported)
        {
            _kpiRecordsVal.Text = "—";
            _kpiCacheVal.Text = "—";
            _kpiFakeIpVal.Text = "—";
            _kpiTotalVal.Text = "—";
            _currentFiltered = [];
            _rowsRepeater.ItemsSource = null;
            _rowsRepeater.Visibility = Visibility.Collapsed;
            _emptyHost.Child = UiKit.MakePanel(new TextBlock
            {
                Text = isEn
                    ? "The active core (Mihomo) does not expose live DNS query history, but you can still use the Flush DNS / Flush Fake-IP buttons above. Switch to Fletch Core for full real-time DNS records."
                    : "当前运行的 Mihomo 内核不支持导出实时 DNS 查询记录，但仍可使用上方「刷新 DNS 缓存」与「清空 Fake-IP」按钮；切换至 Fletch 专属内核可查看完整实时 DNS 记录。",
                Foreground = UiKit.SubtleTextBrush(),
                FontSize = 12.5,
                TextWrapping = TextWrapping.Wrap
            });
            _emptyHost.Visibility = Visibility.Visible;
            return;
        }

        var q = _searchBox.Text.Trim();
        var hideFakeIp = _hideFakeIpCheck.IsChecked == true;
        var topId = snap.Records.Count > 0 ? snap.Records[0].Id : 0;
        var sig = $"{isEn}|{UiKit.IsDarkTheme}|{UiKit.IsHighContrast}|{q}|{_srcFilter}|{_typeFilter}|{hideFakeIp}|{snap.Records.Count}|{topId}|{snap.CacheCount}|{snap.FakeIpCount}|{snap.TotalQueries}|{snap.CacheHits}";
        if (sig == _lastRenderSig)
            return;
        _lastRenderSig = sig;
        _lastSnap = snap;

        var hasFilter = !string.IsNullOrEmpty(q) || !string.IsNullOrEmpty(_srcFilter) || !string.IsNullOrEmpty(_typeFilter);
        _currentFiltered = snap.Records.Where(r => DnsRecordItem.MatchesFilter(r, q, _srcFilter, _typeFilter, hideFakeIp)).ToList();
        _resetCmd.Visibility = hasFilter ? Visibility.Visible : Visibility.Collapsed;

        _kpiRecordsVal.Text = $"{_currentFiltered.Count} / {snap.Records.Count}";
        _kpiCacheVal.Text = snap.CacheCount.ToString();
        _kpiFakeIpVal.Text = snap.FakeIpEnabled
            ? snap.FakeIpCount.ToString()
            : (isEn ? "Off" : "未启用");

        var realQueries = Math.Max(0, snap.TotalQueries - snap.FakeIpHits);
        var hitPct = realQueries > 0 ? (int)Math.Round(snap.CacheHits * 100.0 / realQueries) : 0;
        _kpiTotalVal.Text = realQueries > 0
            ? $"{snap.TotalQueries} · {hitPct}%"
            : snap.TotalQueries.ToString();

        if (_currentFiltered.Count == 0)
        {
            _rowsRepeater.ItemsSource = null;
            _rowsRepeater.Visibility = Visibility.Collapsed;
            _emptyHost.Child = UiKit.MakePanel(new TextBlock
            {
                Text = snap.Records.Count == 0
                    ? (isEn ? "No DNS queries recorded yet." : "暂无 DNS 解析记录，访问网页后将自动显示。")
                    : (hideFakeIp && !hasFilter
                        ? (isEn ? "Fake-IP entries are hidden; no real upstream DNS queries recorded yet." : "已隐藏 Fake-IP 记录，当前暂无真实上游解析记录。")
                        : (isEn ? "No DNS records match the current filter." : "未找到匹配当前筛选条件的 DNS 记录。")),
                Foreground = UiKit.SubtleTextBrush(),
                FontSize = 12.5
            });
            _emptyHost.Visibility = Visibility.Visible;
            return;
        }

        _emptyHost.Visibility = Visibility.Collapsed;
        _rowsRepeater.Visibility = Visibility.Visible;
        _rowsRepeater.ItemsSource = AotItemsVector.FromCount(_currentFiltered.Count);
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

        if (_pauseCmd.IsChecked == true && !forceLive)
        {
            if (_lastSnap != null)
                ApplySnapshotToUi(_lastSnap, isEn);
            return;
        }

        DnsRecordsSnapshot snap;
        try
        {
            snap = await _ctrl.Api.GetDnsRecordsAsync();
        }
        catch
        {
            return;
        }
        if (seq != _refreshSeq || !_isActive) return;

        if (_pollTimer != null)
            _pollTimer.Interval = TimeSpan.FromSeconds(App.CurrentApp.IsLowPowerState ? 5.0 : 2.5);

        ApplySnapshotToUi(snap, isEn);
    }

    private void OnRowPrepared(ItemsRepeater sender, ItemsRepeaterElementPreparedEventArgs args)
    {
        if (args.Element is DnsRowControl row && args.Index >= 0 && args.Index < _currentFiltered.Count)
            row.Bind(_currentFiltered[args.Index], _ctrl.Store.GetSettings().Language == "en");
    }

    private static void OnRowClearing(ItemsRepeater sender, ItemsRepeaterElementClearingEventArgs args)
    {
        if (args.Element is DnsRowControl row)
            row.Clear();
    }

    internal static string ClassifySource(DnsRecordItem r) => DnsRecordItem.ClassifySource(r.Source);

    private sealed partial class DnsRowElementFactory(
        Action<string> onFilterDomain,
        Action<string> onCopyRecord) : IElementFactory
    {
        private readonly Stack<DnsRowControl> _pool = new();

        public UIElement GetElement(ElementFactoryGetArgs args) =>
            _pool.Count > 0 ? _pool.Pop() : new DnsRowControl(onFilterDomain, onCopyRecord);

        public void RecycleElement(ElementFactoryRecycleArgs args)
        {
            if (args.Element is DnsRowControl row)
            {
                row.Clear();
                if (_pool.Count < 40)
                    _pool.Push(row);
            }
        }
    }

    private sealed partial class DnsRowControl : UserControl
    {
        private readonly Border _srcBadgeHost = new() { VerticalAlignment = VerticalAlignment.Center };
        private readonly Border _typeBadgeHost = new() { VerticalAlignment = VerticalAlignment.Center };
        private readonly HyperlinkButton _domainBtn = new() { Padding = new Thickness(0), FontSize = 13, FontWeight = FontWeights.SemiBold };
        private readonly TextBlock _metaText = new() { FontSize = 11.5, Foreground = UiKit.SubtleTextBrush(), TextTrimming = TextTrimming.CharacterEllipsis };
        private readonly TextBlock _answerText = new() { FontSize = 12, FontFamily = UiKit.MonoFontFamily, Foreground = UiKit.PrimaryTextBrush(), TextTrimming = TextTrimming.CharacterEllipsis, HorizontalAlignment = HorizontalAlignment.Right };
        private readonly TextBlock _latencyText = new() { FontSize = 11, FontFamily = UiKit.MonoFontFamily, Foreground = UiKit.SubtleTextBrush(), HorizontalAlignment = HorizontalAlignment.Right };
        private readonly Button _copyBtn;

        private string _boundDomain = "";
        private string _boundCopyText = "";

        public DnsRowControl(Action<string> onFilterDomain, Action<string> onCopyRecord)
        {
            _domainBtn.Click += (_, _) =>
            {
                if (!string.IsNullOrEmpty(_boundDomain))
                    onFilterDomain(_boundDomain);
            };

            _copyBtn = new Button
            {
                Content = UiKit.FluentIcon("\uE8C8", 11),
                Padding = new Thickness(8, 6, 8, 6),
                CornerRadius = new CornerRadius(6),
                VerticalAlignment = VerticalAlignment.Center
            };
            _copyBtn.Click += (_, _) =>
            {
                if (!string.IsNullOrEmpty(_boundCopyText))
                    onCopyRecord(_boundCopyText);
            };

            var leftTop = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { _srcBadgeHost, _typeBadgeHost, _domainBtn } };
            var leftStack = new StackPanel { Spacing = 2, Children = { leftTop, _metaText } };
            var rightStack = new StackPanel { Spacing = 2, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center, Children = { _answerText, _latencyText } };

            var grid = new Grid { ColumnSpacing = 12 };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.3, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetColumn(leftStack, 0);
            Grid.SetColumn(rightStack, 1);
            Grid.SetColumn(_copyBtn, 2);
            grid.Children.Add(leftStack);
            grid.Children.Add(rightStack);
            grid.Children.Add(_copyBtn);

            Content = UiKit.MakePanel(grid, new Thickness(10, 6, 10, 6), 6);
        }

        public void Bind(DnsRecordItem item, bool isEn)
        {
            _boundDomain = item.Domain;
            var ansSummary = item.Answers.Count > 0 ? string.Join(", ", item.Answers) : (isEn ? "(empty)" : "无记录");
            _boundCopyText = $"{item.Domain} ({item.Qtype}) -> {ansSummary}";

            var srcKey = item.Source.Trim().ToLowerInvariant();
            var (srcLabel, srcTone) = srcKey switch
            {
                "fake-ip" or "fakeip" => ("FAKE-IP", "teal"),
                "suppressed" => (isEn ? "SKIP" : "已拦截", "neutral"),
                "cache" => ("CACHE", "pass"),
                "hosts" => ("HOSTS", "indigo"),
                "direct" => ("DIRECT", "pass"),
                "proxy-server" => ("NODE", "accent"),
                "policy" => ("POLICY", "accent"),
                "fallback" => ("FALLBACK", "warn"),
                "system" => ("SYSTEM", "neutral"),
                "error" => ("ERROR", "fail"),
                _ => ("DNS", "accent")
            };
            _srcBadgeHost.Child = UiKit.MakeBadge(srcLabel, srcTone);

            var qt = string.IsNullOrWhiteSpace(item.Qtype) ? "A" : item.Qtype.ToUpperInvariant();
            var qtTone = qt switch
            {
                "AAAA" => "teal",
                "HTTPS" or "SVCB" => "warn",
                "HOST" => "neutral",
                _ => "indigo"
            };
            _typeBadgeHost.Child = UiKit.MakeBadge(qt, qtTone);

            _domainBtn.Content = item.Domain;

            var timeText = FormatLocalTime(item.Time);
            _metaText.Text = string.IsNullOrEmpty(item.Upstream)
                ? timeText
                : $"{timeText} · {item.Upstream}";

            _answerText.Text = ansSummary;
            var latText = item.LatencyMs <= 0 ? "< 1 ms" : $"{item.LatencyMs} ms";
            _latencyText.Text = item.Cached
                ? (isEn ? $"{latText} · Cached" : $"{latText} · 缓存")
                : latText;

            var copyTip = isEn ? $"Copy {item.Domain}" : $"复制 {item.Domain} 解析记录";
            AutomationProperties.SetName(_copyBtn, copyTip);
            ToolTipService.SetToolTip(_copyBtn, copyTip);
        }

        public void Clear()
        {
            _boundDomain = "";
            _boundCopyText = "";
        }

        private static string FormatLocalTime(string iso)
        {
            if (DateTimeOffset.TryParse(iso, out var dto))
                return dto.ToLocalTime().ToString("HH:mm:ss");
            return iso;
        }
    }
}
