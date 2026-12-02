using Dart.App.Dialogs;
using Dart.App.Helpers;
using Dart.Core.Converter;
using Dart.Core.Localization;
using Dart.Core.Models;
using Dart.Core.Runtime;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Navigation;
using Windows.System;

namespace Dart.App.Views;

public sealed partial class RulesView : Page, IShellPage
{
    private DartController _ctrl = null!;
    private bool _initialized;

    // Official SelectorBar + CommandBar Pattern
    private readonly SelectorBar _tabBar = new();
    private readonly SelectorBarItem _tabLocalItem = new() { Tag = "local" };
    private readonly SelectorBarItem _tabRemoteItem = new() { Tag = "remote" };
    private readonly SelectorBarItem _tabLiveItem = new() { Tag = "live" };
    private string _activeSubTab = "local";
    private bool _suppressTabEvents;

    private readonly Border _summaryBadgeHost = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly CommandBar _cmdBar = new()
    {
        DefaultLabelPosition = CommandBarDefaultLabelPosition.Right,
        Background = UiKit.BrushOf(Microsoft.UI.Colors.Transparent),
        VerticalAlignment = VerticalAlignment.Center
    };
    private readonly AppBarButton _addLocalCmd = new() { Icon = new SymbolIcon(Symbol.Add), AccessKey = "N" };
    private readonly AppBarButton _routeTestCmd = new() { Icon = UiKit.FluentIcon("\uE816", 15), AccessKey = "I" };
    private readonly AppBarButton _refreshCmd = new() { Icon = new SymbolIcon(Symbol.Refresh), AccessKey = "R" };

    private Grid _topHeaderGrid = null!;
    private Grid _crsForm = null!;
    private Grid _liveToolbar = null!;

    // Pane 1: Local Rules
    private readonly StackPanel _localPane = new() { Spacing = 6 };
    private readonly InfoBar _localInfoBar = new() { Severity = InfoBarSeverity.Informational, IsClosable = false, IsOpen = true };
    private readonly StackPanel _localList = new() { Spacing = 6 };

    // Pane 2: Remote Rule-Sets
    private readonly StackPanel _remotePane = new() { Spacing = 8, Visibility = Visibility.Collapsed };
    private readonly TextBox _crsName = new() { MinWidth = 160, Height = 32, MinHeight = 32, FontSize = 13, Padding = new Thickness(10, 5, 10, 5), VerticalAlignment = VerticalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center, CornerRadius = new CornerRadius(6) };
    private readonly TextBox _crsUrl = new() { Height = 32, MinHeight = 32, FontSize = 13, Padding = new Thickness(10, 5, 10, 5), VerticalAlignment = VerticalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center, CornerRadius = new CornerRadius(6) };
    private readonly ComboBox _crsTarget = new() { Width = 120, Height = 32, MinHeight = 32, FontSize = 13, VerticalAlignment = VerticalAlignment.Center, CornerRadius = new CornerRadius(6) };
    private readonly Button _crsAddBtn = new() { MinWidth = 92, Height = 32, MinHeight = 32, Padding = new Thickness(14, 0, 14, 0), FontSize = 13, VerticalAlignment = VerticalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center, CornerRadius = new CornerRadius(6) };
    private readonly StackPanel _remoteList = new() { Spacing = 6 };

    // Pane 3: Live Active Rules Inspector
    private readonly StackPanel _livePane = new() { Spacing = 8, Visibility = Visibility.Collapsed };
    private AutoSuggestBox _ruleSearch = null!;
    private readonly SelectorBar _liveTargetBar = new();
    private readonly SelectorBarItem _fltAll = new() { Tag = "", FontSize = 14 };
    private readonly SelectorBarItem _fltProxy = new() { Tag = "proxy", FontSize = 14 };
    private readonly SelectorBarItem _fltDirect = new() { Tag = "direct", FontSize = 14 };
    private readonly SelectorBarItem _fltReject = new() { Tag = "reject", FontSize = 14 };
    private ItemsRepeater _liveRepeater = null!;
    private readonly LiveRuleRowFactory _liveFactory = new();
    private readonly Border _liveEmptyHost = new() { Visibility = Visibility.Collapsed };

    private List<RuleDisplayItem> _cachedRules = [];
    private List<RuleDisplayItem> _filteredRules = [];
    private bool _isCompactWidth;
    private bool _isActive;
    private bool _suppressLiveFilter;
    private int _refreshSeq;
    private string _lastStoreRenderKey = "";

    public string TabKey => "rules";

    public RulesView()
    {
        InitializeComponent();
        SizeChanged += OnRulesSizeChanged;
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
        _refreshSeq++;
        _cachedRules = [];
        _filteredRules = [];
        if (_initialized)
            _liveRepeater.ItemsSource = null;
    }

    internal async Task SelectSubTabForTestAsync(string subTab)
    {
        EnsureBuilt();
        _tabBar.SelectedItem = subTab switch
        {
            "remote" => _tabRemoteItem,
            "live" => _tabLiveItem,
            _ => _tabLocalItem
        };
        if (subTab == "live")
            await RefreshAsync();
    }

    public void OnHostMetricsChanged(double viewportWidth, double viewportHeight, bool forceRelayout = false)
    {
        EnsureBuilt();
        if (viewportWidth > 0)
            ApplyResponsiveLayout(viewportWidth, force: forceRelayout);
        if (viewportHeight > 0)
            _liveEmptyHost.MinHeight = Math.Clamp(viewportHeight - 180, 96, 360);
    }

    public Task RefreshPageAsync(CoreRuntimeStatus? preloadedStatus = null)
    {
        EnsureBuilt();
        return RefreshAsync();
    }

    public bool FocusSearchBox()
    {
        if (!_initialized) return false;
        if (_activeSubTab != "live")
        {
            _activeSubTab = "live";
            _suppressTabEvents = true;
            _tabBar.SelectedItem = _tabLiveItem;
            _suppressTabEvents = false;
            SyncSubTabVisibility();
            if (_cachedRules.Count == 0)
                _ = RefreshAsync();
        }
        return _ruleSearch.Focus(FocusState.Keyboard);
    }

    private void EnsureBuilt()
    {
        if (_initialized) return;
        _ctrl ??= App.CurrentApp.Controller;
        _initialized = true;

        _tabLocalItem.FontSize = 14;
        _tabRemoteItem.FontSize = 14;
        _tabLiveItem.FontSize = 14;
        _tabLocalItem.Icon = UiKit.FluentIcon("\uE8A5", 16);
        _tabRemoteItem.Icon = UiKit.FluentIcon("\uE753", 16);
        _tabLiveItem.Icon = UiKit.FluentIcon("\uE721", 16);
        _tabBar.Items.Add(_tabLocalItem);
        _tabBar.Items.Add(_tabRemoteItem);
        _tabBar.Items.Add(_tabLiveItem);
        _tabBar.SelectedItem = _tabLocalItem;
        _tabBar.SelectionChanged += async (_, _) =>
        {
            if (_suppressTabEvents) return;
            if (_tabBar.SelectedItem is SelectorBarItem { Tag: string key })
            {
                _activeSubTab = key;
                SyncSubTabVisibility();
                try
                {
                    if (key == "live" && _cachedRules.Count == 0)
                        await RefreshAsync();
                    else
                        RenderStoreRulesSync(_ctrl.Store.GetSettings().Language,
                            totalRuleCountOverride: key == "live" ? _cachedRules.Count : null,
                            isLive: _ctrl.Core.IsRunning);
                }
                catch (Exception ex) { _ctrl.RaiseToast(ex.Message, true); }
            }
        };

        _addLocalCmd.KeyboardAcceleratorPlacementMode = KeyboardAcceleratorPlacementMode.Hidden;
        _addLocalCmd.KeyboardAccelerators.Add(new KeyboardAccelerator
        {
            Key = VirtualKey.N,
            Modifiers = VirtualKeyModifiers.Control
        });
        _addLocalCmd.Click += async (_, _) =>
        {
            try
            {
                await AppDialogs.ShowLocalRuleDialogAsync(XamlRoot, _ctrl, null);
                await RefreshAsync();
            }
            catch (Exception ex) { _ctrl.RaiseToast(ex.Message, true); }
        };
        _routeTestCmd.Click += async (_, _) =>
        {
            try { await AppDialogs.ShowRouteInspectorDialogAsync(XamlRoot, _ctrl); }
            catch (Exception ex) { _ctrl.RaiseToast(ex.Message, true); }
        };
        _refreshCmd.Click += async (_, _) =>
        {
            try { await RefreshAsync(); }
            catch (Exception ex) { _ctrl.RaiseToast(ex.Message, true); }
        };

        _cmdBar.PrimaryCommands.Add(_addLocalCmd);
        _cmdBar.PrimaryCommands.Add(new AppBarSeparator());
        _cmdBar.PrimaryCommands.Add(_routeTestCmd);
        _cmdBar.PrimaryCommands.Add(_refreshCmd);

        _topHeaderGrid = new Grid { ColumnSpacing = 12, RowSpacing = 8 };
        _topHeaderGrid.Children.Add(_tabBar);
        _topHeaderGrid.Children.Add(_summaryBadgeHost);
        _topHeaderGrid.Children.Add(_cmdBar);

        _localPane.Children.Add(_localInfoBar);
        _localPane.Children.Add(_localList);

        _crsTarget.Items.Add(new ComboBoxItem { Content = "代理", Tag = "proxy" });
        _crsTarget.Items.Add(new ComboBoxItem { Content = "直连", Tag = "direct" });
        _crsTarget.Items.Add(new ComboBoxItem { Content = "拒绝", Tag = "reject" });
        _crsTarget.SelectedIndex = 0;

        _crsAddBtn.Style = UiKit.TryGetStyle("AccentButtonStyle");
        _crsAddBtn.Click += async (_, _) =>
        {
            _crsAddBtn.IsEnabled = false;
            try
            {
                var target = (_crsTarget.SelectedItem as ComboBoxItem)?.Tag as string ?? "proxy";
                await _ctrl.AddRemoteRuleSetAsync(_crsName.Text, _crsUrl.Text, target);
                _crsName.Text = "";
                _crsUrl.Text = "";
                await RefreshAsync();
            }
            catch (Exception ex) { _ctrl.RaiseToast(ex.Message, true); }
            finally { _crsAddBtn.IsEnabled = true; }
        };

        _crsForm = new Grid { ColumnSpacing = 8, RowSpacing = 8 };
        _crsForm.Children.Add(_crsName);
        _crsForm.Children.Add(_crsUrl);
        _crsForm.Children.Add(_crsTarget);
        _crsForm.Children.Add(_crsAddBtn);

        _remotePane.Children.Add(UiKit.MakeLayerContainer(_crsForm, new Thickness(12, 8, 12, 8), 8));
        _remotePane.Children.Add(_remoteList);

        // Official AutoSuggestBox with TextChanged + QuerySubmitted (PDF pp. 3592-3595)
        _ruleSearch = UiKit.CreateSearchBox("搜索域名、CIDR、规则类型或出站...");
        _liveTargetBar.Items.Add(_fltAll);
        _liveTargetBar.Items.Add(_fltProxy);
        _liveTargetBar.Items.Add(_fltDirect);
        _liveTargetBar.Items.Add(_fltReject);
        _liveTargetBar.SelectedItem = _fltAll;

        _ruleSearch.TextChanged += (_, _) => { if (!_suppressLiveFilter) FilterLiveRules(); };
        _ruleSearch.QuerySubmitted += (_, _) => { if (!_suppressLiveFilter) FilterLiveRules(); };
        _liveTargetBar.SelectionChanged += (_, _) => { if (!_suppressLiveFilter) FilterLiveRules(); };

        _liveToolbar = new Grid { ColumnSpacing = 10, RowSpacing = 6 };
        _liveToolbar.Children.Add(_ruleSearch);
        _liveToolbar.Children.Add(_liveTargetBar);

        _liveRepeater = new ItemsRepeater
        {
            Layout = new StackLayout { Spacing = 4 },
            ItemTemplate = _liveFactory
        };
        _liveRepeater.ElementPrepared += (_, e) =>
        {
            if (e.Element is LiveRuleRowControl r && e.Index >= 0 && e.Index < _filteredRules.Count)
                r.Bind(_filteredRules[e.Index], _ctrl.Store.GetSettings().Language);
        };

        _livePane.Children.Add(UiKit.MakePanel(_liveToolbar, new Thickness(10, 4, 10, 4)));
        _livePane.Children.Add(_liveEmptyHost);
        _livePane.Children.Add(_liveRepeater);

        var root = new StackPanel { Spacing = 8 };
        EntranceNavigationTransitionInfo.SetIsTargetElement(root, true);
        root.Children.Add(UiKit.MakePanel(_topHeaderGrid, new Thickness(10, 2, 6, 2)));
        root.Children.Add(_localPane);
        root.Children.Add(_remotePane);
        root.Children.Add(_livePane);
        Content = root;

        var initLang = _ctrl.Store.GetSettings().Language;
        ApplyResponsiveLayout(ActualWidth > 0 ? ActualWidth : 1024, force: true);
        ApplyStaticLabels(initLang);
        RenderStoreRulesSync(initLang, totalRuleCountOverride: null, isLive: _ctrl.Core.IsRunning);
    }

    private void OnRulesSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!_initialized) return;
        ApplyResponsiveLayout(e.NewSize.Width, force: false);
    }

    private void ApplyResponsiveLayout(double width, bool force)
    {
        var compact = width < 840;
        if (!force && compact == _isCompactWidth) return;
        _isCompactWidth = compact;

        _topHeaderGrid.ColumnDefinitions.Clear();
        _topHeaderGrid.RowDefinitions.Clear();
        _crsForm.ColumnDefinitions.Clear();
        _crsForm.RowDefinitions.Clear();
        _liveToolbar.ColumnDefinitions.Clear();
        _liveToolbar.RowDefinitions.Clear();

        if (compact)
        {
            _topHeaderGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            _topHeaderGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            _topHeaderGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            _topHeaderGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Grid.SetColumn(_tabBar, 0); Grid.SetRow(_tabBar, 0);
            Grid.SetColumn(_summaryBadgeHost, 1); Grid.SetRow(_summaryBadgeHost, 0);
            Grid.SetColumn(_cmdBar, 0); Grid.SetRow(_cmdBar, 1);
            Grid.SetColumnSpan(_cmdBar, 2);

            _crsForm.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            _crsForm.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            _crsForm.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            _crsForm.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Grid.SetColumn(_crsName, 0); Grid.SetRow(_crsName, 0);
            Grid.SetColumn(_crsTarget, 1); Grid.SetRow(_crsTarget, 0);
            Grid.SetColumn(_crsUrl, 0); Grid.SetRow(_crsUrl, 1);
            Grid.SetColumn(_crsAddBtn, 1); Grid.SetRow(_crsAddBtn, 1);

            _liveToolbar.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            _liveToolbar.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Grid.SetColumn(_ruleSearch, 0); Grid.SetRow(_ruleSearch, 0);
            Grid.SetColumn(_liveTargetBar, 0); Grid.SetRow(_liveTargetBar, 1);
        }
        else
        {
            _topHeaderGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            _topHeaderGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            _topHeaderGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetColumn(_tabBar, 0); Grid.SetRow(_tabBar, 0);
            Grid.SetColumn(_summaryBadgeHost, 1); Grid.SetRow(_summaryBadgeHost, 0);
            Grid.SetColumn(_cmdBar, 2); Grid.SetRow(_cmdBar, 0);
            Grid.SetColumnSpan(_cmdBar, 1);

            _crsForm.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(176) });
            _crsForm.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            _crsForm.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            _crsForm.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetColumn(_crsName, 0); Grid.SetRow(_crsName, 0);
            Grid.SetColumn(_crsUrl, 1); Grid.SetRow(_crsUrl, 0);
            Grid.SetColumn(_crsTarget, 2); Grid.SetRow(_crsTarget, 0);
            Grid.SetColumn(_crsAddBtn, 3); Grid.SetRow(_crsAddBtn, 0);

            _liveToolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            _liveToolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetColumn(_ruleSearch, 0); Grid.SetRow(_ruleSearch, 0);
            Grid.SetColumn(_liveTargetBar, 1); Grid.SetRow(_liveTargetBar, 0);
        }
    }

    private void SyncSubTabVisibility()
    {
        _localPane.Visibility = _activeSubTab == "local" ? Visibility.Visible : Visibility.Collapsed;
        _remotePane.Visibility = _activeSubTab == "remote" ? Visibility.Visible : Visibility.Collapsed;
        _livePane.Visibility = _activeSubTab == "live" ? Visibility.Visible : Visibility.Collapsed;
        _addLocalCmd.Visibility = _activeSubTab == "local" ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ApplyStaticLabels(string lang)
    {
        var isEn = lang == "en";
        _suppressTabEvents = true;
        _tabLocalItem.Text = I18n.T("rules.local", lang);
        _tabRemoteItem.Text = I18n.T("rules.remote", lang);
        _tabLiveItem.Text = I18n.T("rules.activeTitle", lang);
        _tabBar.SelectedItem = _activeSubTab switch
        {
            "remote" => _tabRemoteItem,
            "live" => _tabLiveItem,
            _ => _tabLocalItem
        };
        _suppressTabEvents = false;

        _addLocalCmd.Label = isEn ? "New Rule" : "新建规则";
        ToolTipService.SetToolTip(_addLocalCmd, isEn ? "New Local Rule (Ctrl+N)" : "新建本地分流规则 (Ctrl+N)");
        _routeTestCmd.Label = isEn ? "Route Tester" : "路由测试";
        _refreshCmd.Label = isEn ? "Refresh" : "刷新";

        _localInfoBar.Message = isEn
            ? "Custom rules take highest priority for routing specific apps, domains, or IPs."
            : "自定义规则具有最高优先级，可为指定应用、域名或 IP 配置分流策略。";

        _crsName.PlaceholderText = I18n.T("subs.namePlaceholder", lang);
        AutomationProperties.SetName(_crsName, _crsName.PlaceholderText);
        _crsUrl.PlaceholderText = isEn ? "Remote rule-set URL..." : "远程规则集 URL...";
        AutomationProperties.SetName(_crsUrl, _crsUrl.PlaceholderText);
        AutomationProperties.SetName(_crsTarget, isEn ? "Target action" : "目标策略");
        ((ComboBoxItem)_crsTarget.Items[0]).Content = isEn ? "Proxy" : "代理";
        ((ComboBoxItem)_crsTarget.Items[1]).Content = isEn ? "Direct" : "直连";
        ((ComboBoxItem)_crsTarget.Items[2]).Content = isEn ? "Reject" : "拒绝";
        _crsAddBtn.Content = I18n.T("subs.addBtn", lang);

        _suppressLiveFilter = true;
        var searchPh = isEn ? "Search domain, process, or rule..." : "搜索域名、进程名或规则...";
        _ruleSearch.PlaceholderText = searchPh;
        AutomationProperties.SetName(_ruleSearch, searchPh);
        ToolTipService.SetToolTip(_ruleSearch, $"{searchPh} (Ctrl+F)");
        _fltAll.Text = isEn ? "All" : "全部";
        _fltProxy.Text = isEn ? "Proxy" : "代理";
        _fltDirect.Text = isEn ? "Direct" : "直连";
        _fltReject.Text = isEn ? "Reject" : "拒绝";
        _suppressLiveFilter = false;

        SyncSubTabVisibility();
    }

    public async Task RefreshAsync()
    {
        if (!_initialized || !_isActive) return;
        var seq = ++_refreshSeq;
        var lang = _ctrl.Store.GetSettings().Language;
        ApplyStaticLabels(lang);

        var parsedItems = new List<RuleDisplayItem>();
        var live = _ctrl.Core.IsRunning;
        var totalRuleCount = 0;

        if (_activeSubTab == "live")
        {
            if (live)
            {
                try
                {
                    var liveRules = await _ctrl.Api.GetLiveRulesAsync();
                    if (liveRules.Count > 0)
                        parsedItems = liveRules.Select((r, idx) => new RuleDisplayItem(idx + 1, r.Type, r.Payload, r.Proxy)).ToList();
                }
                catch { }
            }
            if (parsedItems.Count == 0)
            {
                try
                {
                    var (_, built) = await _ctrl.BuildCurrentConfigInternalAsync();
                    var builtYaml = built.Yaml;
                    var parsedRules = await Task.Run(() =>
                    {
                        var parsed = Dart.Core.Parsers.ClashYamlParser.Parse(builtYaml);
                        var list = new List<RuleDisplayItem>(parsed.Rules.Count);
                        for (var i = 0; i < parsed.Rules.Count; i++)
                            list.Add(ParseRawRuleLine(i + 1, parsed.Rules[i]));
                        return list;
                    });
                    parsedItems = parsedRules;
                    live = false;
                }
                catch { }
            }
            totalRuleCount = parsedItems.Count;
        }
        else
        {
            totalRuleCount = _ctrl.Store.GetSubscription(_ctrl.Store.ActiveSubId)?.ClashRules.Count ?? 0;
        }

        if (seq != _refreshSeq || !_isActive) return;
        _cachedRules = parsedItems;

        RenderStoreRulesSync(lang, totalRuleCountOverride: totalRuleCount, isLive: live);
        FilterLiveRules();
    }

    private void RenderStoreRulesSync(string lang, int? totalRuleCountOverride, bool isLive)
    {
        var isEn = lang == "en";
        var localRules = _ctrl.Store.ListLocalRules();
        var remoteSets = _ctrl.Store.ListCustomRuleSets();
        var totalRuleCount = totalRuleCountOverride ?? (_ctrl.Store.GetSubscription(_ctrl.Store.ActiveSubId)?.ClashRules.Count ?? 0);

        _summaryBadgeHost.Child = UiKit.MakeBadge(
            isEn
                ? $"{localRules.Count} local · {remoteSets.Count} sets · {totalRuleCount} {(isLive && _activeSubTab == "live" ? "live" : "rules")}"
                : $"本地 {localRules.Count} 组 · 远程集 {remoteSets.Count} 个 · {totalRuleCount} 条规则",
            isLive ? "pass" : "accent");
        _summaryBadgeHost.HorizontalAlignment = HorizontalAlignment.Left;

        // Avoid tearing down and recreating card visual trees mid-entrance-animation when store data is unchanged.
        // Include full Rules/Values payloads so editing rule content always invalidates the cache.
        var storeKey = $"{lang}|{UiKit.IsDarkTheme}|{UiKit.IsHighContrast}|" +
                       string.Join(';', localRules.Select(r => $"{r.Id}:{r.Name}:{r.Enabled}:{r.Mode}:{r.MatchType}:{r.Target}:{string.Join('\u001f', r.Rules)}:{string.Join('\u001f', r.Values)}")) + "|" +
                       string.Join(';', remoteSets.Select(r => $"{r.Id}:{r.Name}:{r.Enabled}:{r.AutoUpdateMinutes}:{r.Target}:{r.Count}:{r.Url}:{r.Error}"));
        if (storeKey == _lastStoreRenderKey && _localList.Children.Count > 0 && _remoteList.Children.Count > 0)
            return;
        _lastStoreRenderKey = storeKey;

        // Local Rules Cards
        _localList.Children.Clear();
        if (localRules.Count == 0)
        {
            _localList.Children.Add(UiKit.MakePanel(new TextBlock
            {
                Text = isEn ? "No custom rules yet. Click New Rule above to create one." : "暂无自定义规则，点击右上角「新建规则」即可创建。",
                FontSize = 12.5,
                Foreground = UiKit.SubtleTextBrush()
            }));
        }
        foreach (var lr in localRules)
        {
            var count = lr.Mode == "text" ? lr.Rules.Count : lr.Values.Count;
            var ruleId = lr.Id;

            var sw = new ToggleSwitch { IsOn = lr.Enabled, OnContent = null, OffContent = null, MinWidth = 0 };
            sw.Toggled += async (_, _) =>
            {
                var latest = _ctrl.Store.ListLocalRules().FirstOrDefault(x => x.Id == ruleId);
                if (latest == null || latest.Enabled == sw.IsOn) return;
                sw.IsEnabled = false;
                try
                {
                    latest.Enabled = sw.IsOn;
                    _ctrl.Store.SaveLocalRule(latest);
                    await _ctrl.RestartCoreIfRunningAsync();
                    await RefreshAsync();
                }
                catch (OperationSupersededException) { }
                catch (Exception ex) { _ctrl.RaiseToast(ex.Message, true); }
                finally { sw.IsEnabled = true; }
            };

            var menu = new MenuFlyout { Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.BottomEdgeAlignedRight };
            var mDel = new MenuFlyoutItem { Text = I18n.T("subs.delete", lang), Icon = UiKit.FluentIcon("\uE74D", 14), Foreground = UiKit.BrushOf(UiKit.AccessibleDangerColor()) };
            mDel.Click += async (_, _) =>
            {
                try
                {
                    _ctrl.Store.RemoveLocalRule(ruleId);
                    await _ctrl.RestartCoreIfRunningAsync();
                    await RefreshAsync();
                }
                catch (OperationSupersededException) { }
                catch (Exception ex) { _ctrl.RaiseToast(ex.Message, true); }
            };
            menu.Items.Add(mDel);

            var splitEdit = new SplitButton
            {
                Content = I18n.T("subs.edit", lang),
                Flyout = menu
            };
            splitEdit.Click += async (_, _) =>
            {
                try
                {
                    var latest = _ctrl.Store.ListLocalRules().FirstOrDefault(x => x.Id == ruleId);
                    if (latest == null) return;
                    await AppDialogs.ShowLocalRuleDialogAsync(XamlRoot, _ctrl, latest);
                    await RefreshAsync();
                }
                catch (Exception ex) { _ctrl.RaiseToast(ex.Message, true); }
            };

            var rightCluster = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 12,
                VerticalAlignment = VerticalAlignment.Center,
                Children = { sw, splitEdit }
            };

            var previewText = lr.Mode == "text"
                ? string.Join(" · ", lr.Rules.Take(3))
                : string.Join(" · ", lr.Values.Take(4));
            var desc = $"{(lr.Mode == "text" ? "RAW" : lr.MatchType.ToUpperInvariant())} → {lr.Target.ToUpperInvariant()} ({count})  ·  {previewText}";

            var card = UiKit.MakeSettingsCard(
                lr.MatchType == "process_name" ? "\uECAA" : "\uE8A5",
                lr.Name,
                desc,
                rightCluster,
                out _,
                out _);
            _localList.Children.Add(card);
        }

        // Remote Rule-Sets Cards
        _remoteList.Children.Clear();
        if (remoteSets.Count == 0)
        {
            _remoteList.Children.Add(UiKit.MakePanel(new TextBlock
            {
                Text = isEn ? "No remote rule-sets yet. Enter a rule-set URL above to add one." : "暂无远程规则集，请在上方输入规则集链接并添加。",
                FontSize = 12.5,
                Foreground = UiKit.SubtleTextBrush()
            }));
        }
        foreach (var crs in remoteSets)
        {
            var crsId = crs.Id;
            var menu = new MenuFlyout { Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.BottomEdgeAlignedRight };
            var mEdit = new MenuFlyoutItem { Text = I18n.T("subs.edit", lang), Icon = UiKit.FluentIcon("\uE70F", 14) };
            mEdit.Click += async (_, _) =>
            {
                try
                {
                    var latest = _ctrl.Store.ListCustomRuleSets().FirstOrDefault(x => x.Id == crsId);
                    if (latest == null) return;
                    await AppDialogs.ShowRemoteRuleDialogAsync(XamlRoot, _ctrl, latest);
                    await RefreshAsync();
                }
                catch (Exception ex) { _ctrl.RaiseToast(ex.Message, true); }
            };
            var mDel = new MenuFlyoutItem { Text = I18n.T("subs.delete", lang), Icon = UiKit.FluentIcon("\uE74D", 14), Foreground = UiKit.BrushOf(UiKit.AccessibleDangerColor()) };
            mDel.Click += async (_, _) =>
            {
                try
                {
                    _ctrl.Store.RemoveCustomRuleSet(crsId);
                    await _ctrl.RestartCoreIfRunningAsync();
                    await RefreshAsync();
                }
                catch (OperationSupersededException) { }
                catch (Exception ex) { _ctrl.RaiseToast(ex.Message, true); }
            };
            menu.Items.Add(mEdit);
            menu.Items.Add(new MenuFlyoutSeparator());
            menu.Items.Add(mDel);

            var splitSync = new SplitButton
            {
                Content = isEn ? "Sync" : "更新",
                Flyout = menu
            };
            splitSync.Click += async (_, _) =>
            {
                splitSync.IsEnabled = false;
                try { await _ctrl.RefreshRemoteRuleSetAsync(crsId); await RefreshAsync(); }
                catch (Exception ex) { _ctrl.RaiseToast(ex.Message, true); }
                finally { splitSync.IsEnabled = true; }
            };

            var desc = !string.IsNullOrEmpty(crs.Error)
                ? $"⚠ {crs.Error}"
                : $"{crs.Target.ToUpperInvariant()} · {crs.Count} rules · {crs.Url}";
            var card = UiKit.MakeSettingsCard("\uE753", crs.Name, desc, splitSync, out _, out _);
            _remoteList.Children.Add(card);
        }
    }

    private static RuleDisplayItem ParseRawRuleLine(int idx, string raw)
    {
        if (CoreConfigBuilder.TrySplitClashRule(raw, out var type, out var payload, out var target, out _))
            return new RuleDisplayItem(idx, type, string.IsNullOrEmpty(payload) ? "-" : payload, target);
        var parts = raw.Split(',', StringSplitOptions.TrimEntries);
        if (parts.Length >= 3)
            return new RuleDisplayItem(idx, parts[0], parts[1], parts[2]);
        if (parts.Length == 2)
            return new RuleDisplayItem(idx, parts[0], "-", parts[1]);
        return new RuleDisplayItem(idx, "RULE", raw, "-");
    }

    private void FilterLiveRules()
    {
        var q = _ruleSearch.Text.Trim();
        var cat = (_liveTargetBar.SelectedItem as SelectorBarItem)?.Tag as string ?? "";

        IEnumerable<RuleDisplayItem> query = _cachedRules;
        if (!string.IsNullOrEmpty(cat))
            query = query.Where(r => r.Category == cat);
        if (!string.IsNullOrEmpty(q))
            query = query.Where(r =>
                r.Type.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                r.Payload.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                r.Target.Contains(q, StringComparison.OrdinalIgnoreCase));

        _filteredRules = query.Take(400).ToList();
        _liveEmptyHost.Visibility = _filteredRules.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (_filteredRules.Count == 0)
        {
            var isEn = _ctrl.Store.GetSettings().Language == "en";
            _liveEmptyHost.Child = UiKit.MakePanel(new TextBlock
            {
                Text = isEn ? "No matching rules found." : "未找到匹配当前筛选条件的规则。",
                Foreground = UiKit.SubtleTextBrush(),
                HorizontalAlignment = HorizontalAlignment.Center
            });
        }
        _liveRepeater.Visibility = _filteredRules.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        _liveRepeater.ItemsSource = AotItemsVector.FromCount(_filteredRules.Count);
    }

    private sealed record RuleDisplayItem(int Index, string Type, string Payload, string Target)
    {
        public string Category
        {
            get
            {
                var t = Target.Trim().ToLowerInvariant();
                if (t is "direct") return "direct";
                if (t is "reject" or "reject-drop" or "block") return "reject";
                return "proxy";
            }
        }
    }

    private sealed partial class LiveRuleRowFactory : IElementFactory
    {
        private readonly Stack<LiveRuleRowControl> _pool = new();

        public UIElement GetElement(ElementFactoryGetArgs args) =>
            _pool.Count > 0 ? _pool.Pop() : new LiveRuleRowControl();

        public void RecycleElement(ElementFactoryRecycleArgs args)
        {
            if (args.Element is LiveRuleRowControl r && _pool.Count < 40)
                _pool.Push(r);
        }
    }

    private sealed partial class LiveRuleRowControl : UserControl
    {
        private readonly TextBlock _idxText = new() { Width = 48, FontSize = 11, FontFamily = UiKit.MonoFontFamily, Foreground = UiKit.SubtleTextBrush(), VerticalAlignment = VerticalAlignment.Center };
        private readonly Border _typeBadgeHost = new() { MinWidth = 120, VerticalAlignment = VerticalAlignment.Center };
        private readonly TextBlock _payloadText = new() { FontSize = 12.5, FontFamily = UiKit.MonoFontFamily, Foreground = UiKit.PrimaryTextBrush(), TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center, IsTextSelectionEnabled = true };
        private readonly Border _targetBadgeHost = new() { VerticalAlignment = VerticalAlignment.Center };

        public LiveRuleRowControl()
        {
            var grid = new Grid { ColumnSpacing = 12 };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetColumn(_idxText, 0);
            Grid.SetColumn(_typeBadgeHost, 1);
            Grid.SetColumn(_payloadText, 2);
            Grid.SetColumn(_targetBadgeHost, 3);
            grid.Children.Add(_idxText);
            grid.Children.Add(_typeBadgeHost);
            grid.Children.Add(_payloadText);
            grid.Children.Add(_targetBadgeHost);

            Content = UiKit.MakePanel(grid, new Thickness(10, 6, 10, 6), 6);
        }

        public void Bind(RuleDisplayItem item, string lang)
        {
            _idxText.Text = $"#{item.Index}";
            _typeBadgeHost.Child = UiKit.MakeBadge(item.Type.ToUpperInvariant(), "indigo");
            _payloadText.Text = string.IsNullOrEmpty(item.Payload) ? "*" : item.Payload;
            var status = item.Category switch { "direct" => "pass", "reject" => "fail", _ => "accent" };
            _targetBadgeHost.Child = UiKit.MakeBadge(UiKit.CleanStrategyName(item.Target, lang), status);
        }
    }
}
