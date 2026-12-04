using Dart.App.Dialogs;
using Dart.App.Helpers;
using Dart.Core.Converter;
using Dart.Core.Localization;
using Dart.Core.Models;
using Dart.Core.Runtime;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Navigation;
using Windows.System;

namespace Dart.App.Views;

public sealed partial class RulesView : Page, IShellPage
{
    private DartController _ctrl = null!;
    private bool _initialized;

    private readonly SelectorBar _tabBar = new();
    private readonly SelectorBarItem _tabLocalItem = new() { Tag = "local", FontSize = 14 };
    private readonly SelectorBarItem _tabRemoteItem = new() { Tag = "remote", FontSize = 14 };
    private readonly SelectorBarItem _tabLiveItem = new() { Tag = "live", FontSize = 14 };
    private string _activeSubTab = "local";
    private bool _suppressTabEvents;
    private Action<UIElement, int, bool> _navigateSubTab = null!;

    private readonly BadgeSlot _summaryBadge = new() { HorizontalAlignment = HorizontalAlignment.Left };
    private readonly CommandBar _cmdBar = new()
    {
        DefaultLabelPosition = CommandBarDefaultLabelPosition.Right,
        Background = UiKit.BrushOf(Microsoft.UI.Colors.Transparent),
        VerticalAlignment = VerticalAlignment.Center
    };
    private readonly AppBarButton _addLocalCmd = new() { Icon = new SymbolIcon(Symbol.Add), AccessKey = "N" };
    private readonly AppBarButton _routeTestCmd = new() { Icon = UiKit.FluentIcon("\uE816", 15), AccessKey = "I" };
    private readonly AppBarButton _refreshCmd = new() { Icon = new SymbolIcon(Symbol.Refresh), AccessKey = "R" };

    private Action<double> _applyHeaderWidth = null!;
    private StackPanel _rootStack = null!;

    // Pane 1: Local Rules
    private readonly StackPanel _localPane = new() { Spacing = 6 };
    private readonly InfoBar _localInfoBar = new() { Severity = InfoBarSeverity.Informational, IsClosable = false, IsOpen = true };
    private readonly StackPanel _localList = new() { Spacing = 6 };

    // Pane 2: Remote Rule-Sets (lazy)
    private bool _remotePaneBuilt;
    private StackPanel? _remotePane, _remoteList;
    private Grid? _crsForm;
    private TextBox? _crsName, _crsUrl;
    private ComboBox? _crsTarget;
    private Button? _crsAddBtn;

    // Pane 3: Live Active Rules Inspector (lazy)
    private bool _livePaneBuilt;
    private StackPanel? _livePane;
    private Action<double>? _applyLiveToolbarWidth;
    private AutoSuggestBox? _ruleSearch;
    private SelectorBar? _liveTargetBar;
    private SelectorBarItem? _fltAll, _fltProxy, _fltDirect, _fltReject;
    private ItemsRepeater? _liveRepeater;
    private PooledElementFactory? _liveFactory;
    private Border? _liveEmptyHost;
    private double _lastViewportHeight = 680;
    private double _lastViewportWidth = 1024;
    private int _boundLiveCount;

    private List<RuleDisplayItem> _cachedRules = [];
    private List<RuleDisplayItem> _filteredRules = [];
    private bool _isCompactWidth;
    private bool _isActive;
    private bool _suppressLiveFilter;
    private int _refreshSeq;
    private string _lastLocalRenderKey = "";
    private string _lastRemoteRenderKey = "";

    public string TabKey => "rules";

    public RulesView()
    {
        InitializeComponent();
        SizeChanged += (_, e) => { if (_initialized) ApplyResponsiveLayout(e.NewSize.Width, force: false); };
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        _isActive = true;
        EnsureBuilt();
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        _isActive = false;
        _refreshSeq++;
        _cachedRules = [];
        _filteredRules = [];
        _boundLiveCount = 0;
        if (_liveRepeater != null) _liveRepeater.ItemsSource = null;
        _liveFactory?.TrimPool();
    }

    internal async Task SelectSubTabForTestAsync(string subTab)
    {
        EnsureBuilt();
        _tabBar.SelectedItem = subTab switch { "remote" => _tabRemoteItem, "live" => _tabLiveItem, _ => _tabLocalItem };
        if (subTab == "live") await RefreshAsync();
    }

    public void OnHostMetricsChanged(double viewportWidth, double viewportHeight, bool forceRelayout = false)
    {
        EnsureBuilt();
        if (viewportWidth > 0) ApplyResponsiveLayout(viewportWidth, force: forceRelayout);
        if (viewportHeight > 0)
        {
            _lastViewportHeight = viewportHeight;
            if (_liveEmptyHost != null) _liveEmptyHost.MinHeight = Math.Clamp(viewportHeight - 180, 96, 360);
        }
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
            EnsureLivePaneBuilt();
            _addLocalCmd.Visibility = Visibility.Collapsed;
            _navigateSubTab(_livePane!, 2, true);
            if (_cachedRules.Count == 0) _ = RefreshAsync();
        }
        EnsureLivePaneBuilt();
        return _ruleSearch!.Focus(FocusState.Keyboard);
    }

    private void EnsureBuilt()
    {
        if (_initialized) return;
        _ctrl ??= App.CurrentApp.Controller;
        _initialized = true;

        _tabLocalItem.Icon = UiKit.FluentIcon("\uE8A5", 16);
        _tabRemoteItem.Icon = UiKit.FluentIcon("\uE753", 16);
        _tabLiveItem.Icon = UiKit.FluentIcon("\uE721", 16);
        _tabBar.Items.Add(_tabLocalItem);
        _tabBar.Items.Add(_tabRemoteItem);
        _tabBar.Items.Add(_tabLiveItem);
        _tabBar.SelectedItem = _tabLocalItem;
        _tabBar.SelectionChanged += async (_, _) =>
        {
            if (_suppressTabEvents || _tabBar.SelectedItem is not SelectorBarItem { Tag: string key }) return;
            var idx = _tabBar.Items.IndexOf(_tabBar.SelectedItem);
            _activeSubTab = key;
            if (key == "remote") EnsureRemotePaneBuilt();
            else if (key == "live") EnsureLivePaneBuilt();
            _addLocalCmd.Visibility = key == "local" ? Visibility.Visible : Visibility.Collapsed;
            UIElement activePane = key switch { "remote" => _remotePane!, "live" => _livePane!, _ => _localPane };
            if (key != "live" || _cachedRules.Count > 0)
                RenderStoreRulesSync(_ctrl.Store.CurrentLanguage, totalRuleCountOverride: key == "live" ? _cachedRules.Count : null, isLive: _ctrl.Core.IsRunning);
            _navigateSubTab(activePane, idx, false);
            if (key == "live" && _cachedRules.Count == 0)
                await UiKit.RunSafeAsync(_ctrl, () => RefreshAsync());
        };

        _addLocalCmd.KeyboardAcceleratorPlacementMode = KeyboardAcceleratorPlacementMode.Hidden;
        _addLocalCmd.KeyboardAccelerators.Add(new KeyboardAccelerator { Key = VirtualKey.N, Modifiers = VirtualKeyModifiers.Control });
        _addLocalCmd.Click += async (_, _) => await UiKit.RunSafeAsync(_ctrl, async () =>
        {
            await AppDialogs.ShowLocalRuleDialogAsync(XamlRoot, _ctrl, null);
            await RefreshAsync();
        });
        _routeTestCmd.Click += async (_, _) => await UiKit.RunSafeAsync(_ctrl, () => AppDialogs.ShowRouteInspectorDialogAsync(XamlRoot, _ctrl));
        _refreshCmd.Click += async (_, _) => await UiKit.RunSafeAsync(_ctrl, () => RefreshAsync());

        _cmdBar.PrimaryCommands.Add(_addLocalCmd);
        _cmdBar.PrimaryCommands.Add(new AppBarSeparator());
        _cmdBar.PrimaryCommands.Add(_routeTestCmd);
        _cmdBar.PrimaryCommands.Add(_refreshCmd);

        var (topHeaderGrid, applyHeaderWidth) = UiKit.CreateReflowCommandHeader(_tabBar, _summaryBadge, _cmdBar, wrapBelowWidth: 680);
        _applyHeaderWidth = applyHeaderWidth;

        _localPane.Children.Add(_localInfoBar);
        _localPane.Children.Add(_localList);

        var (subTabFrame, navSubTab) = UiKit.CreateSubTabFrame(_localPane, 0);
        _navigateSubTab = navSubTab;

        _rootStack = UiKit.VStack(8, UiKit.MakePanel(topHeaderGrid, new Thickness(10, 2, 6, 2)), subTabFrame);
        Content = _rootStack;

        var initLang = _ctrl.Store.CurrentLanguage;
        ApplyResponsiveLayout(ActualWidth > 0 ? ActualWidth : 1024, force: true);
        ApplyStaticLabels(initLang);
        RenderStoreRulesSync(initLang, totalRuleCountOverride: null, isLive: _ctrl.Core.IsRunning);
    }

    private void EnsureRemotePaneBuilt()
    {
        if (_remotePaneBuilt) return;
        _remotePaneBuilt = true;

        _crsName = new TextBox { MinWidth = 160, Height = 32, MinHeight = 32, FontSize = 13, Padding = new Thickness(10, 5, 10, 5), VerticalAlignment = VerticalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center, CornerRadius = new CornerRadius(6) };
        _crsUrl = new TextBox { Height = 32, MinHeight = 32, FontSize = 13, Padding = new Thickness(10, 5, 10, 5), VerticalAlignment = VerticalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center, CornerRadius = new CornerRadius(6) };
        _crsTarget = new ComboBox { Width = 120, Height = 32, MinHeight = 32, FontSize = 13, VerticalAlignment = VerticalAlignment.Center, CornerRadius = new CornerRadius(6) };
        _crsTarget.Items.Add(new ComboBoxItem { Content = "代理", Tag = "proxy" });
        _crsTarget.Items.Add(new ComboBoxItem { Content = "直连", Tag = "direct" });
        _crsTarget.Items.Add(new ComboBoxItem { Content = "拒绝", Tag = "reject" });
        _crsTarget.SelectedIndex = 0;

        _crsAddBtn = new Button { MinWidth = 92, Height = 32, MinHeight = 32, Padding = new Thickness(14, 0, 14, 0), FontSize = 13, VerticalAlignment = VerticalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center, CornerRadius = new CornerRadius(6), Style = UiKit.TryGetStyle("AccentButtonStyle") };
        _crsAddBtn.Click += async (_, _) => await UiKit.RunSafeAsync(_ctrl, async () =>
        {
            var target = (_crsTarget.SelectedItem as ComboBoxItem)?.Tag as string ?? "proxy";
            await _ctrl.AddRemoteRuleSetAsync(_crsName.Text, _crsUrl.Text, target);
            _crsName.Text = _crsUrl.Text = "";
            await RefreshAsync();
        }, _crsAddBtn);

        _crsForm = new Grid { ColumnSpacing = 8, RowSpacing = 8, Children = { _crsName, _crsUrl, _crsTarget, _crsAddBtn } };
        _remoteList = new StackPanel { Spacing = 6 };
        _remotePane = UiKit.VStack(8, UiKit.MakeLayerContainer(_crsForm, new Thickness(12, 8, 12, 8), 8), _remoteList);

        ApplyRemoteLayout(_isCompactWidth);
        ApplyStaticLabels(_ctrl.Store.CurrentLanguage);
    }

    private void EnsureLivePaneBuilt()
    {
        if (_livePaneBuilt) return;
        _livePaneBuilt = true;

        _ruleSearch = UiKit.CreateSearchBox("搜索域名、CIDR、规则类型或出站...");
        _liveTargetBar = new SelectorBar();
        _fltAll = new SelectorBarItem { Tag = "", FontSize = 14 };
        _fltProxy = new SelectorBarItem { Tag = "proxy", FontSize = 14 };
        _fltDirect = new SelectorBarItem { Tag = "direct", FontSize = 14 };
        _fltReject = new SelectorBarItem { Tag = "reject", FontSize = 14 };
        foreach (var item in new[] { _fltAll, _fltProxy, _fltDirect, _fltReject }) _liveTargetBar.Items.Add(item);
        _liveTargetBar.SelectedItem = _fltAll;

        _ruleSearch.TextChanged += (_, _) => { if (!_suppressLiveFilter) FilterLiveRules(); };
        _ruleSearch.QuerySubmitted += (_, _) => { if (!_suppressLiveFilter) FilterLiveRules(); };
        _liveTargetBar.SelectionChanged += (_, _) => { if (!_suppressLiveFilter) FilterLiveRules(); };

        var (liveToolbar, applyLiveWidth) = UiKit.CreateReflowHeaderBar(_ruleSearch, _liveTargetBar, wrapBelowWidth: 680, columnSpacing: 10, rowSpacing: 6);
        _applyLiveToolbarWidth = applyLiveWidth;

        _liveFactory = new PooledElementFactory(() => new LiveRuleRowControl(), maxPool: 16);
        _liveRepeater = new ItemsRepeater { Layout = new StackLayout { Spacing = 4 }, ItemTemplate = _liveFactory };
        _liveRepeater.ElementPrepared += (_, e) =>
        {
            if (e.Element is LiveRuleRowControl r && e.Index >= 0 && e.Index < _filteredRules.Count)
                r.Bind(_filteredRules[e.Index], _ctrl.Store.CurrentLanguage);
        };
        _liveEmptyHost = new Border { Visibility = Visibility.Collapsed, MinHeight = Math.Clamp(_lastViewportHeight - 180, 96, 360) };

        _livePane = UiKit.VStack(8, UiKit.MakePanel(liveToolbar, new Thickness(10, 4, 10, 4)), _liveEmptyHost, _liveRepeater);

        applyLiveWidth(_lastViewportWidth);
        ApplyStaticLabels(_ctrl.Store.CurrentLanguage);
    }

    private void ApplyResponsiveLayout(double width, bool force)
    {
        _lastViewportWidth = width;
        _applyHeaderWidth(width);
        _applyLiveToolbarWidth?.Invoke(width);
        var compact = width < 680;
        if (!force && compact == _isCompactWidth) return;
        _isCompactWidth = compact;
        if (_remotePaneBuilt) ApplyRemoteLayout(compact);
    }

    private void ApplyRemoteLayout(bool compact)
    {
        _crsForm!.ColumnDefinitions.Clear();
        _crsForm.RowDefinitions.Clear();
        if (compact)
        {
            _crsForm.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            _crsForm.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            _crsForm.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            _crsForm.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Grid.SetColumn(_crsName!, 0); Grid.SetRow(_crsName!, 0);
            Grid.SetColumn(_crsTarget!, 1); Grid.SetRow(_crsTarget!, 0);
            Grid.SetColumn(_crsUrl!, 0); Grid.SetRow(_crsUrl!, 1);
            Grid.SetColumn(_crsAddBtn!, 1); Grid.SetRow(_crsAddBtn!, 1);
        }
        else
        {
            _crsForm.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(176) });
            _crsForm.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            _crsForm.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            _crsForm.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetColumn(_crsName!, 0); Grid.SetRow(_crsName!, 0);
            Grid.SetColumn(_crsUrl!, 1); Grid.SetRow(_crsUrl!, 0);
            Grid.SetColumn(_crsTarget!, 2); Grid.SetRow(_crsTarget!, 0);
            Grid.SetColumn(_crsAddBtn!, 3); Grid.SetRow(_crsAddBtn!, 0);
        }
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

        if (_remotePaneBuilt)
        {
            _crsName!.PlaceholderText = I18n.T("subs.namePlaceholder", lang);
            AutomationProperties.SetName(_crsName, _crsName.PlaceholderText);
            _crsUrl!.PlaceholderText = isEn ? "Remote rule-set URL..." : "远程规则集 URL...";
            AutomationProperties.SetName(_crsUrl, _crsUrl.PlaceholderText);
            AutomationProperties.SetName(_crsTarget!, isEn ? "Target action" : "目标策略");
            ((ComboBoxItem)_crsTarget!.Items[0]).Content = isEn ? "Proxy" : "代理";
            ((ComboBoxItem)_crsTarget.Items[1]).Content = isEn ? "Direct" : "直连";
            ((ComboBoxItem)_crsTarget.Items[2]).Content = isEn ? "Reject" : "拒绝";
            _crsAddBtn!.Content = I18n.T("subs.addBtn", lang);
        }

        if (_livePaneBuilt)
        {
            _suppressLiveFilter = true;
            UiKit.SetSearchPlaceholder(_ruleSearch!, isEn ? "Search domain, process, or rule..." : "搜索域名、进程名或规则...");
            _fltAll!.Text = isEn ? "All" : "全部";
            _fltProxy!.Text = isEn ? "Proxy" : "代理";
            _fltDirect!.Text = isEn ? "Direct" : "直连";
            _fltReject!.Text = isEn ? "Reject" : "拒绝";
            _suppressLiveFilter = false;
        }

        _addLocalCmd.Visibility = _activeSubTab == "local" ? Visibility.Visible : Visibility.Collapsed;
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
        if (_activeSubTab == "live")
            FilterLiveRules();
    }

    private void RenderStoreRulesSync(string lang, int? totalRuleCountOverride, bool isLive)
    {
        var isEn = lang == "en";
        var localRules = _ctrl.Store.ListLocalRules();
        var remoteSets = _ctrl.Store.ListCustomRuleSets();
        var totalRuleCount = totalRuleCountOverride ?? (_ctrl.Store.GetSubscription(_ctrl.Store.ActiveSubId)?.ClashRules.Count ?? 0);

        _summaryBadge.Set(
            isEn
                ? $"{localRules.Count} local · {remoteSets.Count} sets · {totalRuleCount} {(isLive && _activeSubTab == "live" ? "live" : "rules")}"
                : $"本地 {localRules.Count} 组 · 远程集 {remoteSets.Count} 个 · {totalRuleCount} 条规则",
            isLive ? "pass" : "accent");

        var themeSig = $"{lang}|{UiKit.IsDarkTheme}|{UiKit.IsHighContrast}|";
        if (_activeSubTab == "local")
        {
            var localKey = themeSig + string.Join(';', localRules.Select(r => $"{r.Id}:{r.Name}:{r.Enabled}:{r.Mode}:{r.MatchType}:{r.Target}:{string.Join('\u001f', r.Rules)}:{string.Join('\u001f', r.Values)}"));
            if (localKey == _lastLocalRenderKey && _localList.Children.Count > 0)
                return;
            _lastLocalRenderKey = localKey;

            _localList.Children.Clear();
            if (localRules.Count == 0)
            {
                _localList.Children.Add(UiKit.MakeEmptyPanel(
                    isEn ? "No custom rules yet. Click New Rule above to create one." : "暂无自定义规则，点击右上角「新建规则」即可创建。"));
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
                    await UiKit.RunSafeAsync(_ctrl, async () =>
                    {
                        latest.Enabled = sw.IsOn;
                        _ctrl.Store.SaveLocalRule(latest);
                        await _ctrl.RestartCoreIfRunningAsync();
                        await RefreshAsync();
                    }, sw);
                };

                var menu = new MenuFlyout { Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.BottomEdgeAlignedRight };
                menu.Items.Add(UiKit.MakeMenuItem(I18n.T("subs.delete", lang), "\uE74D", async () =>
                    await UiKit.RunSafeAsync(_ctrl, async () =>
                    {
                        _ctrl.Store.RemoveLocalRule(ruleId);
                        await _ctrl.RestartCoreIfRunningAsync();
                        await RefreshAsync();
                    }), danger: true));

                var splitEdit = new SplitButton { Content = I18n.T("subs.edit", lang), Flyout = menu };
                splitEdit.Click += async (_, _) => await UiKit.RunSafeAsync(_ctrl, async () =>
                {
                    if (_ctrl.Store.ListLocalRules().FirstOrDefault(x => x.Id == ruleId) is { } latest)
                    {
                        await AppDialogs.ShowLocalRuleDialogAsync(XamlRoot, _ctrl, latest);
                        await RefreshAsync();
                    }
                });

                var previewText = lr.Mode == "text" ? string.Join(" · ", lr.Rules.Take(3)) : string.Join(" · ", lr.Values.Take(4));
                var desc = $"{(lr.Mode == "text" ? "RAW" : lr.MatchType.ToUpperInvariant())} → {lr.Target.ToUpperInvariant()} ({count})  ·  {previewText}";

                _localList.Children.Add(UiKit.MakeSettingsCard(
                    lr.MatchType == "process_name" ? "\uECAA" : "\uE8A5", lr.Name, desc,
                    UiKit.HStack(12, sw, splitEdit), out _, out _));
            }
        }
        else if (_activeSubTab == "remote")
        {
            EnsureRemotePaneBuilt();
            var remoteKey = themeSig + string.Join(';', remoteSets.Select(r => $"{r.Id}:{r.Name}:{r.Enabled}:{r.AutoUpdateMinutes}:{r.Target}:{r.Count}:{r.Url}:{r.Error}"));
            if (remoteKey == _lastRemoteRenderKey && _remoteList!.Children.Count > 0)
                return;
            _lastRemoteRenderKey = remoteKey;

            _remoteList!.Children.Clear();
            if (remoteSets.Count == 0)
            {
                _remoteList.Children.Add(UiKit.MakeEmptyPanel(
                    isEn ? "No remote rule-sets yet. Enter a rule-set URL above to add one." : "暂无远程规则集，请在上方输入规则集链接并添加。"));
            }
            foreach (var crs in remoteSets)
            {
                var crsId = crs.Id;
                var menu = new MenuFlyout { Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.BottomEdgeAlignedRight };
                menu.Items.Add(UiKit.MakeMenuItem(I18n.T("subs.edit", lang), "\uE70F", async () =>
                    await UiKit.RunSafeAsync(_ctrl, async () =>
                    {
                        if (_ctrl.Store.ListCustomRuleSets().FirstOrDefault(x => x.Id == crsId) is { } latest)
                        {
                            await AppDialogs.ShowRemoteRuleDialogAsync(XamlRoot, _ctrl, latest);
                            await RefreshAsync();
                        }
                    })));
                menu.Items.Add(new MenuFlyoutSeparator());
                menu.Items.Add(UiKit.MakeMenuItem(I18n.T("subs.delete", lang), "\uE74D", async () =>
                    await UiKit.RunSafeAsync(_ctrl, async () =>
                    {
                        _ctrl.Store.RemoveCustomRuleSet(crsId);
                        await _ctrl.RestartCoreIfRunningAsync();
                        await RefreshAsync();
                    }), danger: true));

                var splitSync = new SplitButton { Content = isEn ? "Sync" : "更新", Flyout = menu };
                splitSync.Click += async (_, _) => await UiKit.RunSafeAsync(_ctrl, async () =>
                {
                    await _ctrl.RefreshRemoteRuleSetAsync(crsId);
                    await RefreshAsync();
                }, splitSync);

                var desc = !string.IsNullOrEmpty(crs.Error) ? $"⚠ {crs.Error}" : $"{crs.Target.ToUpperInvariant()} · {crs.Count} rules · {crs.Url}";
                _remoteList.Children.Add(UiKit.MakeSettingsCard("\uE753", crs.Name, desc, splitSync, out _, out _));
            }
        }
    }

    private static RuleDisplayItem ParseRawRuleLine(int idx, string raw)
    {
        if (CoreConfigBuilder.TrySplitClashRule(raw, out var type, out var payload, out var target, out _))
            return new RuleDisplayItem(idx, type, string.IsNullOrEmpty(payload) ? "-" : payload, target);
        var parts = raw.Split(',', StringSplitOptions.TrimEntries);
        if (parts.Length >= 3) return new RuleDisplayItem(idx, parts[0], parts[1], parts[2]);
        if (parts.Length == 2) return new RuleDisplayItem(idx, parts[0], "-", parts[1]);
        return new RuleDisplayItem(idx, "RULE", raw, "-");
    }

    private void FilterLiveRules()
    {
        EnsureLivePaneBuilt();
        var q = _ruleSearch!.Text.Trim();
        var cat = (_liveTargetBar!.SelectedItem as SelectorBarItem)?.Tag as string ?? "";

        var filtered = new List<RuleDisplayItem>(Math.Min(_cachedRules.Count, 400));
        var hasCat = !string.IsNullOrEmpty(cat);
        var hasQ = !string.IsNullOrEmpty(q);
        for (var i = 0; i < _cachedRules.Count && filtered.Count < 400; i++)
        {
            var r = _cachedRules[i];
            if (hasCat && r.Category != cat) continue;
            if (hasQ && !r.Type.Contains(q, StringComparison.OrdinalIgnoreCase) && !r.Payload.Contains(q, StringComparison.OrdinalIgnoreCase) && !r.Target.Contains(q, StringComparison.OrdinalIgnoreCase))
                continue;
            filtered.Add(r);
        }

        _filteredRules = filtered;
        _liveEmptyHost!.Visibility = _filteredRules.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (_filteredRules.Count == 0)
        {
            _liveEmptyHost.Child = UiKit.MakeEmptyPanel(
                _ctrl.Store.CurrentLanguage == "en" ? "No matching rules found." : "未找到匹配当前筛选条件的规则。", center: true);
            _boundLiveCount = 0;
            _liveRepeater!.ItemsSource = null;
            _liveRepeater.Visibility = Visibility.Collapsed;
            return;
        }
        _liveRepeater!.Visibility = Visibility.Visible;
        var lang = _ctrl.Store.CurrentLanguage;
        UiKit.SyncRepeater(_liveRepeater, _filteredRules.Count, ref _boundLiveCount, (el, idx) =>
        {
            if (el is LiveRuleRowControl row && idx < _filteredRules.Count)
                row.Bind(_filteredRules[idx], lang);
        });
    }

    private sealed record RuleDisplayItem(int Index, string Type, string Payload, string Target)
    {
        public string Category => Target.Trim().ToLowerInvariant() switch
        {
            "direct" => "direct",
            "reject" or "reject-drop" or "block" => "reject",
            _ => "proxy"
        };
    }

    private sealed partial class LiveRuleRowControl : Grid
    {
        private readonly TextBlock _idxText = UiKit.Txt(size: 11, subtle: true, mono: true);
        private readonly BadgeSlot _typeBadge = new() { MinWidth = 120, HorizontalAlignment = HorizontalAlignment.Left };
        private readonly TextBlock _payloadText = UiKit.Txt(size: 12.5, mono: true, ellipsis: true);
        private readonly BadgeSlot _targetBadge = new();

        public LiveRuleRowControl()
        {
            UiKit.StyleCardPanel(this, new Thickness(10, 6, 10, 6), 6);
            ColumnSpacing = 12;
            _idxText.Width = 48;
            _payloadText.IsTextSelectionEnabled = true;

            ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            SetColumn(_idxText, 0);
            SetColumn(_typeBadge, 1);
            SetColumn(_payloadText, 2);
            SetColumn(_targetBadge, 3);
            Children.Add(_idxText);
            Children.Add(_typeBadge);
            Children.Add(_payloadText);
            Children.Add(_targetBadge);
        }

        public void Bind(RuleDisplayItem item, string lang)
        {
            _idxText.Text = $"#{item.Index}";
            _typeBadge.Set(item.Type.ToUpperInvariant(), "indigo");
            _payloadText.Text = string.IsNullOrEmpty(item.Payload) ? "*" : item.Payload;
            var status = item.Category switch { "direct" => "pass", "reject" => "fail", _ => "accent" };
            _targetBadge.Set(UiKit.CleanStrategyName(item.Target, lang), status);
        }
    }
}
