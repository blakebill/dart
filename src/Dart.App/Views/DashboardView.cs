using Dart.App.Controls;
using Dart.App.Dialogs;
using Dart.App.Helpers;
using Dart.Core.Localization;
using Dart.Core.Models;
using Dart.Core.Runtime;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Navigation;
using Microsoft.UI.Xaml.Shapes;

namespace Dart.App.Views;

public sealed partial class DashboardView : Page, IShellPage
{
    private DartController _ctrl = null!;
    private MainWindow _shell = null!;
    private bool _initialized;

    // Section 1: Core Control & Immediate ToggleSwitches
    private readonly Border _statusIconBox = new() { Width = 38, Height = 38, CornerRadius = new CornerRadius(8), VerticalAlignment = VerticalAlignment.Center };
    private readonly FontIcon _statusGlyph = UiKit.FluentIcon("\uE950", 18);
    private readonly TextBlock _heroHeadline = new() { FontSize = 18, FontWeight = FontWeights.Bold, Foreground = UiKit.PrimaryTextBrush(), VerticalAlignment = VerticalAlignment.Center };
    private readonly Border _heroStateBadgeHost = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _heroSubtitle = new() { FontSize = 11.5, Foreground = UiKit.SubtleTextBrush(), TextTrimming = TextTrimming.CharacterEllipsis };

    private readonly TextBlock _routeCaptionText = new() { FontSize = 11.5, Foreground = UiKit.SubtleTextBrush(), VerticalAlignment = VerticalAlignment.Center };
    private readonly HyperlinkButton _routeLinkBtn = new() { Padding = new Thickness(4, 1, 4, 1), FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
    private readonly Button _heroPingBtn = new() { Padding = new Thickness(10, 3, 10, 3), CornerRadius = new CornerRadius(6), FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center };
    private readonly ProgressRing _heroPingRing = new() { Width = 12, Height = 12, IsActive = false, Visibility = Visibility.Collapsed };
    private readonly TextBlock _heroPingText = new() { FontSize = 11.5 };

    // Primary Call-to-Action Button (Alt+K avoids colliding with Settings Alt+S)
    private readonly Button _masterPowerBtn = new() { MinWidth = 112, Height = 34, CornerRadius = new CornerRadius(6), VerticalAlignment = VerticalAlignment.Center, AccessKey = "K" };
    private readonly ProgressRing _masterPowerRing = new() { Width = 14, Height = 14, IsActive = false, Visibility = Visibility.Collapsed };
    private readonly FontIcon _masterPowerIcon = UiKit.FluentIcon("\uE768", 12);
    private readonly TextBlock _masterPowerLabel = new() { FontSize = 13, FontWeight = FontWeights.SemiBold };

    private readonly InfoBar _missingCoreBar = new() { Severity = InfoBarSeverity.Warning, IsClosable = false, Visibility = Visibility.Collapsed };
    private readonly Button _missingCoreActionBtn = new() { FontSize = 12, CornerRadius = new CornerRadius(6) };

    // Routing Mode SelectorBar + Genuine ToggleSwitch SettingsCards
    private readonly SelectorBar _modeSelectorBar = new()
    {
        HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center,
        Margin = new Thickness(0)
    };
    private readonly SelectorBarItem[] _modeItems = [new(), new(), new(), new()];
    private readonly string[] _modeKeys = ["rule", "global", "direct", "block"];
    private readonly string[] _modeGlyphs = ["\uE8AB", "\uE774", "\uE896", "\uE733"];

    private readonly ToggleSwitch _sysProxySwitch = new() { OnContent = null, OffContent = null, MinWidth = 0 };
    private TextBlock _sysProxyTitle = null!, _sysProxySub = null!;
    private readonly ToggleSwitch _tunSwitch = new() { OnContent = null, OffContent = null, MinWidth = 0 };
    private TextBlock _tunTitle = null!, _tunSub = null!;

    private Border _modePanel = null!, _sysProxyCard = null!, _tunCard = null!;
    private readonly Grid _controlsRow = new() { ColumnSpacing = 8, RowSpacing = 8 };

    // Section 2 Left: Real-Time Throughput with Genuine CheckBox Series Filters
    private readonly TextBlock _trafficTitle = UiKit.MakeSectionHeader("");
    private readonly Border _peakBadgeHost = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly CheckBox _downSeriesCheck = new() { IsChecked = true, MinWidth = 0, Padding = new Thickness(0), VerticalAlignment = VerticalAlignment.Center };
    private readonly CheckBox _upSeriesCheck = new() { IsChecked = true, MinWidth = 0, Padding = new Thickness(0), VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _downSpeedVal = new() { Text = "↓ 0 B/s", FontSize = 17, FontWeight = FontWeights.Bold };
    private readonly TextBlock _downTotalText = new() { FontSize = 11.5, Foreground = UiKit.SubtleTextBrush() };
    private readonly TextBlock _upSpeedVal = new() { Text = "↑ 0 B/s", FontSize = 17, FontWeight = FontWeights.Bold };
    private readonly TextBlock _upTotalText = new() { FontSize = 11.5, Foreground = UiKit.SubtleTextBrush() };
    private readonly TrafficChartControl _chart = new(60) { Height = 96 };

    // Section 2 Right: Active Subscription + Accessible KPI Navigation Links
    private readonly TextBlock _profileCardTitle = UiKit.MakeSectionHeader("");
    private readonly HyperlinkButton _manageProfilesLink = new() { Padding = new Thickness(6, 1, 6, 1), FontSize = 11.5 };
    private readonly StackPanel _activeSubBox = new() { Spacing = 6 };
    private readonly TextBlock _kpiConnsLabel = new() { FontSize = 11.5, Foreground = UiKit.SubtleTextBrush() };
    private readonly HyperlinkButton _kpiConnsLink = new() { Padding = new Thickness(0), FontSize = 16, FontWeight = FontWeights.SemiBold };
    private readonly TextBlock _kpiNodesLabel = new() { FontSize = 11.5, Foreground = UiKit.SubtleTextBrush() };
    private readonly HyperlinkButton _kpiNodesLink = new() { Padding = new Thickness(0), FontSize = 16, FontWeight = FontWeights.SemiBold };
    private readonly TextBlock _kpiQualityLabel = new() { FontSize = 11.5, Foreground = UiKit.SubtleTextBrush() };
    private readonly Border _kpiQualityBadgeHost = new() { Margin = new Thickness(0, 2, 0, 0) };

    private Border _leftTier2Panel = null!, _rightTier2Panel = null!;
    private readonly Grid _tier2Grid = new() { ColumnSpacing = 10, RowSpacing = 10 };

    // Section 3: Genuine Action Card Buttons + Structured Event Feed
    private readonly TextBlock _quickTitle = UiKit.MakeSectionHeader("");
    private Button _qaTestBtn = null!, _qaUpdateBtn = null!, _qaDiagBtn = null!, _qaRouteBtn = null!;
    private readonly ProgressRing _qaTestRing = new(), _qaUpdateRing = new();
    private readonly TextBlock _qaTestLbl = new() { FontSize = 13, FontWeight = FontWeights.Bold, Foreground = UiKit.PrimaryTextBrush() };
    private readonly TextBlock _qaTestDesc = new() { FontSize = 11.5, Foreground = UiKit.SubtleTextBrush(), TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly TextBlock _qaUpdateLbl = new() { FontSize = 13, FontWeight = FontWeights.Bold, Foreground = UiKit.PrimaryTextBrush() };
    private readonly TextBlock _qaUpdateDesc = new() { FontSize = 11.5, Foreground = UiKit.SubtleTextBrush(), TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly TextBlock _qaDiagLbl = new() { FontSize = 13, FontWeight = FontWeights.Bold, Foreground = UiKit.PrimaryTextBrush() };
    private readonly TextBlock _qaDiagDesc = new() { FontSize = 11.5, Foreground = UiKit.SubtleTextBrush(), TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly TextBlock _qaRouteLbl = new() { FontSize = 13, FontWeight = FontWeights.Bold, Foreground = UiKit.PrimaryTextBrush() };
    private readonly TextBlock _qaRouteDesc = new() { FontSize = 11.5, Foreground = UiKit.SubtleTextBrush(), TextTrimming = TextTrimming.CharacterEllipsis };

    private readonly TextBlock _eventsTitle = UiKit.MakeSectionHeader("");
    private readonly HyperlinkButton _viewLogsBtn = new() { Padding = new Thickness(6, 1, 6, 1), FontSize = 11.5 };
    private readonly StackPanel _eventsList = new() { Spacing = 6 };

    private Border _leftTier3Panel = null!, _rightTier3Panel = null!;
    private readonly Grid _tier3Grid = new() { ColumnSpacing = 10, RowSpacing = 10 };
    private StackPanel _rootStack = null!;
    private Border _heroContainer = null!;

    private bool _isCompactWidth;
    private bool _isActive;
    private double _viewportHeight = 680;
    private int _maxEventRows = 4;
    private bool _suppressSwitchEvents;
    private bool _suppressModeEvents;
    private int _refreshSeq;
    private string _lastPeakBadgeKey = "";
    private string _lastSessionKey = "";
    private string _lastActiveSubKey = "";
    private string? _lastResolvedNode;

    public string TabKey => "dashboard";

    public DashboardView()
    {
        InitializeComponent();
        SizeChanged += OnDashboardSizeChanged;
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
    }

    public Task RefreshPageAsync(CoreRuntimeStatus? preloadedStatus = null)
    {
        EnsureBuilt();
        return RefreshAsync(preloadedStatus);
    }

    public bool FocusSearchBox() => false;

    public void OnHostMetricsChanged(double viewportWidth, double viewportHeight, bool forceRelayout = false)
    {
        EnsureBuilt();
        if (viewportWidth > 0)
            ApplyResponsiveGridState(viewportWidth, force: forceRelayout);
        if (viewportHeight > 0)
            ApplyVerticalViewportAdaptation(viewportHeight);
        if (forceRelayout)
            _chart.Redraw();
    }

    private void EnsureBuilt()
    {
        if (_initialized) return;
        _ctrl ??= App.CurrentApp.Controller;
        _shell ??= App.CurrentApp.MainShell!;
        _initialized = true;

        _rootStack = new StackPanel { Spacing = 10 };
        EntranceNavigationTransitionInfo.SetIsTargetElement(_rootStack, true);

        // ==================== SECTION 1: CORE CONTROL & TOGGLE CARDS ====================
        AutomationProperties.SetHeadingLevel(_heroHeadline, AutomationHeadingLevel.Level2);
        AutomationProperties.SetAccessibilityView(_statusGlyph, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);
        _statusIconBox.Child = _statusGlyph;

        _masterPowerBtn.Content = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Center,
            Children = { _masterPowerRing, _masterPowerIcon, _masterPowerLabel }
        };
        _masterPowerBtn.Click += async (_, _) => await _shell.ToggleCoreWithUiAsync();

        _routeLinkBtn.Click += (_, _) => _shell.NavigateToTab("nodes");
        _heroPingBtn.Content = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            Children = { _heroPingRing, _heroPingText }
        };
        _heroPingBtn.Click += async (_, _) =>
        {
            _heroPingBtn.IsEnabled = false;
            _heroPingRing.Visibility = Visibility.Visible;
            _heroPingRing.IsActive = true;
            try
            {
                var st = await _ctrl.GetRuntimeStatusAsync();
                if (!_isActive) return;
                if (!st.Running || string.IsNullOrEmpty(st.ResolvedNode))
                {
                    _shell.NavigateToTab("nodes");
                    return;
                }
                var targetNode = st.ResolvedNode;
                var d = await _ctrl.Api.TestNodeDelayAsync(targetNode, _ctrl.Store.GetSettings().TestUrl, 8000, force: true);
                if (_isActive && string.Equals(_lastResolvedNode, targetNode, StringComparison.Ordinal))
                {
                    _heroPingText.Text = d.HasValue ? $"{d.Value} ms" : I18n.T("nodes.timeout", _ctrl.Store.GetSettings().Language);
                    _heroPingText.Foreground = UiKit.BrushOf(UiKit.DelayColor(d));
                }
            }
            catch (Exception ex) { _ctrl.RaiseToast(ex.Message, true); }
            finally
            {
                _heroPingRing.IsActive = false;
                _heroPingRing.Visibility = Visibility.Collapsed;
                _heroPingBtn.IsEnabled = true;
            }
        };

        var heroTitleRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Children = { _heroHeadline, _heroStateBadgeHost }
        };

        var routeRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 2,
            Children = { _routeCaptionText, _routeLinkBtn, _heroPingBtn }
        };

        var heroMidInfo = new StackPanel
        {
            Spacing = 2,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { heroTitleRow, _heroSubtitle, routeRow }
        };

        var heroTopBannerGrid = new Grid { ColumnSpacing = 12 };
        heroTopBannerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        heroTopBannerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        heroTopBannerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(_statusIconBox, 0);
        Grid.SetColumn(heroMidInfo, 1);
        Grid.SetColumn(_masterPowerBtn, 2);
        heroTopBannerGrid.Children.Add(_statusIconBox);
        heroTopBannerGrid.Children.Add(heroMidInfo);
        heroTopBannerGrid.Children.Add(_masterPowerBtn);

        // Use native WinUI 3 SelectorBarItem default geometry (no overridden Height/asymmetric Padding)
        // so icon, label, and bottom selection indicator stay optically centered inside the card.
        for (var i = 0; i < 4; i++)
        {
            _modeItems[i].Tag = _modeKeys[i];
            _modeItems[i].FontSize = 14;
            _modeItems[i].Icon = UiKit.FluentIcon(_modeGlyphs[i], 16);
            _modeSelectorBar.Items.Add(_modeItems[i]);
        }
        _modeSelectorBar.SelectionChanged += async (_, _) =>
        {
            if (_suppressModeEvents) return;
            if (_modeSelectorBar.SelectedItem is SelectorBarItem { Tag: string modeKey })
            {
                _modeSelectorBar.IsEnabled = false;
                try { await _ctrl.SetClashModeAsync(modeKey); }
                catch (OperationSupersededException) { }
                catch (Exception ex)
                {
                    _ctrl.RaiseToast(ex.Message, true);
                    if (_isActive) await RefreshAsync();
                }
                finally { _modeSelectorBar.IsEnabled = true; }
            }
        };

        _sysProxySwitch.Toggled += async (_, _) =>
        {
            if (_suppressSwitchEvents) return;
            var want = _sysProxySwitch.IsOn;
            _sysProxySwitch.IsEnabled = false;
            try { await _ctrl.SetSystemProxyAsync(want); }
            catch (OperationSupersededException) { }
            catch (Exception ex)
            {
                _ctrl.RaiseToast(ex.Message, true);
                if (_isActive) await RefreshAsync();
                else
                {
                    _suppressSwitchEvents = true;
                    _sysProxySwitch.IsOn = !want;
                    _suppressSwitchEvents = false;
                }
            }
            finally
            {
                var s = _ctrl.Store.GetSettings();
                _sysProxySwitch.IsEnabled = (_ctrl.Core.IsRunning && !s.EnableTun) || _sysProxySwitch.IsOn;
            }
        };

        _tunSwitch.Toggled += async (_, _) =>
        {
            if (_suppressSwitchEvents) return;
            var want = _tunSwitch.IsOn;
            _tunSwitch.IsEnabled = false;
            try
            {
                var ok = await _ctrl.SetTunModeAsync(want);
                if (!ok)
                {
                    _suppressSwitchEvents = true;
                    _tunSwitch.IsOn = !want;
                    _suppressSwitchEvents = false;
                }
            }
            catch (OperationSupersededException) { }
            catch (TunElevationCanceledException ex)
            {
                _suppressSwitchEvents = true;
                _tunSwitch.IsOn = !want;
                _suppressSwitchEvents = false;
                _ctrl.RaiseToast(ex.Message, false);
            }
            catch (Exception ex)
            {
                _ctrl.RaiseToast(ex.Message, true);
                if (_isActive) await RefreshAsync();
                else
                {
                    _suppressSwitchEvents = true;
                    _tunSwitch.IsOn = !want;
                    _suppressSwitchEvents = false;
                }
            }
            finally
            {
                _tunSwitch.IsEnabled = true;
            }
        };

        // Center mode SelectorBar both horizontally and vertically inside the compact card
        var modeCenterHost = new Grid
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { _modeSelectorBar }
        };
        _modePanel = UiKit.MakePanel(modeCenterHost, new Thickness(6, 2, 6, 2), 8);
        _modePanel.MinHeight = 42;
        _sysProxyCard = UiKit.MakeSettingsCard("\uE774", "系统代理", "", _sysProxySwitch, out _sysProxyTitle, out _sysProxySub);
        _sysProxyCard.MinHeight = 42;
        _sysProxyCard.Padding = new Thickness(12, 4, 12, 4);
        _tunCard = UiKit.MakeSettingsCard("\uEA18", "Dart TUN", "", _tunSwitch, out _tunTitle, out _tunSub);
        _tunCard.MinHeight = 42;
        _tunCard.Padding = new Thickness(12, 4, 12, 4);

        _controlsRow.Children.Add(_modePanel);
        _controlsRow.Children.Add(_sysProxyCard);
        _controlsRow.Children.Add(_tunCard);

        _missingCoreActionBtn.Click += async (_, _) =>
        {
            try
            {
                await AppDialogs.ShowCoreManageDialogAsync(XamlRoot, _ctrl);
                await RefreshAsync();
            }
            catch (Exception ex) { _ctrl.RaiseToast(ex.Message, true); }
        };
        _missingCoreBar.ActionButton = _missingCoreActionBtn;

        var heroStack = new StackPanel
        {
            Spacing = 10,
            Children = { heroTopBannerGrid, _missingCoreBar, _controlsRow }
        };
        _heroContainer = UiKit.MakeLayerContainer(heroStack, new Thickness(14, 10, 14, 10), 8);
        _rootStack.Children.Add(_heroContainer);

        // ==================== SECTION 2: THROUGHPUT + SUBSCRIPTION ====================
        var trafficHeader = new Grid();
        trafficHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        trafficHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(_trafficTitle, 0);
        Grid.SetColumn(_peakBadgeHost, 1);
        trafficHeader.Children.Add(_trafficTitle);
        trafficHeader.Children.Add(_peakBadgeHost);

        _downSeriesCheck.Checked += (_, _) => { _chart.ShowDownload = true; _chart.Redraw(); };
        _downSeriesCheck.Unchecked += (_, _) => { _chart.ShowDownload = false; _chart.Redraw(); };
        _upSeriesCheck.Checked += (_, _) => { _chart.ShowUpload = true; _chart.Redraw(); };
        _upSeriesCheck.Unchecked += (_, _) => { _chart.ShowUpload = false; _chart.Redraw(); };

        var downCard = UiKit.MakeSubPanel(BuildSeriesReadoutRow("\uE896", UiKit.StatusGreen, _downSpeedVal, _downTotalText, _downSeriesCheck), new Thickness(10, 6, 8, 6), 6);
        var upCard = UiKit.MakeSubPanel(BuildSeriesReadoutRow("\uE898", UiKit.AccentBlue, _upSpeedVal, _upTotalText, _upSeriesCheck), new Thickness(10, 6, 8, 6), 6);

        var readoutsGrid = new Grid { ColumnSpacing = 8 };
        readoutsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        readoutsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(downCard, 0);
        Grid.SetColumn(upCard, 1);
        readoutsGrid.Children.Add(downCard);
        readoutsGrid.Children.Add(upCard);

        var chartSubBox = UiKit.MakeSubPanel(_chart, new Thickness(10, 6, 10, 6), 6);
        var trafficStack = new StackPanel { Spacing = 8, Children = { trafficHeader, readoutsGrid, chartSubBox } };

        var profHeader = new Grid();
        profHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        profHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _manageProfilesLink.Click += (_, _) => _shell.NavigateToTab("subs");
        Grid.SetColumn(_profileCardTitle, 0);
        Grid.SetColumn(_manageProfilesLink, 1);
        profHeader.Children.Add(_profileCardTitle);
        profHeader.Children.Add(_manageProfilesLink);

        var activeSubSurface = UiKit.MakeSubPanel(_activeSubBox, new Thickness(12, 8, 12, 8), 6);

        _kpiConnsLink.Click += (_, _) => _shell.NavigateToTab("conns");
        _kpiNodesLink.Click += (_, _) => _shell.NavigateToTab("nodes");
        AutomationProperties.SetLabeledBy(_kpiConnsLink, _kpiConnsLabel);
        AutomationProperties.SetLabeledBy(_kpiNodesLink, _kpiNodesLabel);

        var kpiGrid = new Grid { ColumnSpacing = 8 };
        kpiGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        kpiGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        kpiGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var kpi1 = UiKit.MakeSubPanel(new StackPanel { Spacing = 2, Children = { _kpiConnsLabel, _kpiConnsLink } }, new Thickness(10, 6, 10, 6), 6);
        var kpi2 = UiKit.MakeSubPanel(new StackPanel { Spacing = 2, Children = { _kpiNodesLabel, _kpiNodesLink } }, new Thickness(10, 6, 10, 6), 6);
        var kpi3 = UiKit.MakeSubPanel(new StackPanel { Spacing = 2, Children = { _kpiQualityLabel, _kpiQualityBadgeHost } }, new Thickness(10, 6, 10, 6), 6);
        Grid.SetColumn(kpi1, 0); Grid.SetColumn(kpi2, 1); Grid.SetColumn(kpi3, 2);
        kpiGrid.Children.Add(kpi1); kpiGrid.Children.Add(kpi2); kpiGrid.Children.Add(kpi3);

        var rightTier2Stack = new StackPanel { Spacing = 8, Children = { profHeader, activeSubSurface, kpiGrid } };

        _leftTier2Panel = UiKit.MakePanel(trafficStack);
        _rightTier2Panel = UiKit.MakePanel(rightTier2Stack);
        _tier2Grid.Children.Add(_leftTier2Panel);
        _tier2Grid.Children.Add(_rightTier2Panel);
        _rootStack.Children.Add(_tier2Grid);

        // ==================== SECTION 3: GENUINE BUTTON ACTION CARDS + EVENTS ====================
        _qaTestBtn = UiKit.MakeActionCardButton("\uEC4A", UiKit.AccentBlue, _qaTestLbl, _qaTestDesc, inlineSpinner: _qaTestRing);
        _qaTestBtn.Click += async (_, _) =>
        {
            _qaTestBtn.IsEnabled = false;
            _qaTestRing.Visibility = Visibility.Visible;
            _qaTestRing.IsActive = true;
            try { await _ctrl.TestAllNodesDelayAsync(); }
            catch (OperationSupersededException) { }
            catch (Exception ex) { _ctrl.RaiseToast(ex.Message, true); }
            finally
            {
                _qaTestRing.IsActive = false;
                _qaTestRing.Visibility = Visibility.Collapsed;
                _qaTestBtn.IsEnabled = true;
            }
        };

        _qaUpdateBtn = UiKit.MakeActionCardButton("\uE72C", UiKit.AccentTeal, _qaUpdateLbl, _qaUpdateDesc, inlineSpinner: _qaUpdateRing);
        _qaUpdateBtn.Click += async (_, _) =>
        {
            var id = _ctrl.Store.ActiveSubId;
            if (string.IsNullOrEmpty(id)) { _shell.NavigateToTab("subs"); return; }
            _qaUpdateBtn.IsEnabled = false;
            _qaUpdateRing.Visibility = Visibility.Visible;
            _qaUpdateRing.IsActive = true;
            try { await _ctrl.RefreshSubscriptionAsync(id); }
            catch (Exception ex) { _ctrl.RaiseToast(ex.Message, true); }
            finally
            {
                _qaUpdateRing.IsActive = false;
                _qaUpdateRing.Visibility = Visibility.Collapsed;
                _qaUpdateBtn.IsEnabled = true;
            }
        };

        _qaDiagBtn = UiKit.MakeActionCardButton("\uE9D2", UiKit.StatusGreen, _qaDiagLbl, _qaDiagDesc, showChevron: true);
        _qaDiagBtn.Click += async (_, _) =>
        {
            try { await AppDialogs.ShowNetworkDiagnosticsDialogAsync(XamlRoot, _shell, _ctrl); }
            catch (Exception ex) { _ctrl.RaiseToast(ex.Message, true); }
        };

        _qaRouteBtn = UiKit.MakeActionCardButton("\uE816", UiKit.AccentIndigo, _qaRouteLbl, _qaRouteDesc, showChevron: true);
        _qaRouteBtn.Click += async (_, _) =>
        {
            try { await AppDialogs.ShowRouteInspectorDialogAsync(XamlRoot, _ctrl); }
            catch (Exception ex) { _ctrl.RaiseToast(ex.Message, true); }
        };

        var qaGrid = new Grid { ColumnSpacing = 8, RowSpacing = 8 };
        qaGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        qaGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        qaGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        qaGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Grid.SetColumn(_qaTestBtn, 0); Grid.SetRow(_qaTestBtn, 0);
        Grid.SetColumn(_qaUpdateBtn, 1); Grid.SetRow(_qaUpdateBtn, 0);
        Grid.SetColumn(_qaDiagBtn, 0); Grid.SetRow(_qaDiagBtn, 1);
        Grid.SetColumn(_qaRouteBtn, 1); Grid.SetRow(_qaRouteBtn, 1);
        qaGrid.Children.Add(_qaTestBtn);
        qaGrid.Children.Add(_qaUpdateBtn);
        qaGrid.Children.Add(_qaDiagBtn);
        qaGrid.Children.Add(_qaRouteBtn);

        var qaStack = new StackPanel { Spacing = 8, Children = { _quickTitle, qaGrid } };

        var evHeader = new Grid();
        evHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        evHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _viewLogsBtn.Click += (_, _) => _shell.NavigateToTab("logs");
        Grid.SetColumn(_eventsTitle, 0);
        Grid.SetColumn(_viewLogsBtn, 1);
        evHeader.Children.Add(_eventsTitle);
        evHeader.Children.Add(_viewLogsBtn);

        var evStack = new StackPanel { Spacing = 8, Children = { evHeader, _eventsList } };

        _leftTier3Panel = UiKit.MakePanel(qaStack);
        _rightTier3Panel = UiKit.MakePanel(evStack);
        _tier3Grid.Children.Add(_leftTier3Panel);
        _tier3Grid.Children.Add(_rightTier3Panel);
        _rootStack.Children.Add(_tier3Grid);

        Content = _rootStack;
        ApplyResponsiveGridState(ActualWidth > 0 ? ActualWidth : 1024, force: true);
        ApplyVerticalViewportAdaptation(_viewportHeight);
        var initSettings = _ctrl.Store.GetSettings();
        var initIsEn = initSettings.Language == "en";
        _peakBadgeHost.Child = UiKit.MakeBadge(initIsEn ? "Peak 0 B/s" : "峰值 0 B/s");
        _lastPeakBadgeKey = initIsEn ? "Peak 0 B/s|neutral" : "峰值 0 B/s|neutral";
        _downTotalText.Text = $"{I18n.T("dash.sessionDown", initSettings.Language)} 0 B";
        _upTotalText.Text = $"{I18n.T("dash.sessionUp", initSettings.Language)} 0 B";
        ApplyStaticStrings(initSettings);
    }

    private void ApplyVerticalViewportAdaptation(double viewportHeight)
    {
        _viewportHeight = viewportHeight;
        var shortH = viewportHeight < 600;
        _rootStack.Spacing = shortH ? 10 : (viewportHeight > 860 ? 14 : 12);
        _tier2Grid.RowSpacing = _rootStack.Spacing;
        _tier3Grid.RowSpacing = _rootStack.Spacing;

        var panelPad = shortH ? new Thickness(12, 10, 12, 10) : new Thickness(14, 12, 14, 12);
        _leftTier2Panel.Padding = panelPad;
        _rightTier2Panel.Padding = panelPad;
        _leftTier3Panel.Padding = panelPad;
        _rightTier3Panel.Padding = panelPad;
        _heroContainer.Padding = shortH ? new Thickness(14, 10, 14, 10) : new Thickness(16, 12, 16, 12);

        // Smoothly stretch/compact traffic chart so all 3 sections fit at normal height and grow gracefully when dragged taller
        var targetChartH = _isCompactWidth
            ? Math.Clamp(viewportHeight * 0.20, 80, 160)
            : Math.Clamp(viewportHeight - 496, 76, 260);
        if (Math.Abs(_chart.Height - targetChartH) > 1.5)
        {
            _chart.Height = targetChartH;
        }

        var prevMax = _maxEventRows;
        _maxEventRows = viewportHeight > 880 ? 7 : (viewportHeight > 740 ? 5 : 4);
        if (_maxEventRows != prevMax && _initialized && _isActive)
            RenderEventsList(_ctrl.Store.GetSettings().Language);
    }

    private void OnDashboardSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!_initialized) return;
        ApplyResponsiveGridState(e.NewSize.Width, force: false);
    }

    private void ApplyResponsiveGridState(double width, bool force)
    {
        var compact = width < 840;
        if (!force && compact == _isCompactWidth) return;
        _isCompactWidth = compact;

        _controlsRow.ColumnDefinitions.Clear();
        _controlsRow.RowDefinitions.Clear();
        _tier2Grid.ColumnDefinitions.Clear();
        _tier2Grid.RowDefinitions.Clear();
        _tier3Grid.ColumnDefinitions.Clear();
        _tier3Grid.RowDefinitions.Clear();

        if (compact)
        {
            _controlsRow.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            _controlsRow.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            _controlsRow.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Grid.SetColumn(_modePanel, 0); Grid.SetRow(_modePanel, 0);
            Grid.SetColumn(_sysProxyCard, 0); Grid.SetRow(_sysProxyCard, 1);
            Grid.SetColumn(_tunCard, 0); Grid.SetRow(_tunCard, 2);

            _tier2Grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            _tier2Grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Grid.SetColumn(_leftTier2Panel, 0); Grid.SetRow(_leftTier2Panel, 0);
            Grid.SetColumn(_rightTier2Panel, 0); Grid.SetRow(_rightTier2Panel, 1);

            _tier3Grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            _tier3Grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Grid.SetColumn(_leftTier3Panel, 0); Grid.SetRow(_leftTier3Panel, 0);
            Grid.SetColumn(_rightTier3Panel, 0); Grid.SetRow(_rightTier3Panel, 1);
        }
        else
        {
            _controlsRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.15, GridUnitType.Star) });
            _controlsRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            _controlsRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            Grid.SetColumn(_modePanel, 0); Grid.SetRow(_modePanel, 0);
            Grid.SetColumn(_sysProxyCard, 1); Grid.SetRow(_sysProxyCard, 0);
            Grid.SetColumn(_tunCard, 2); Grid.SetRow(_tunCard, 0);

            _tier2Grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.4, GridUnitType.Star) });
            _tier2Grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.0, GridUnitType.Star) });
            Grid.SetColumn(_leftTier2Panel, 0); Grid.SetRow(_leftTier2Panel, 0);
            Grid.SetColumn(_rightTier2Panel, 1); Grid.SetRow(_rightTier2Panel, 0);

            _tier3Grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.05, GridUnitType.Star) });
            _tier3Grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.15, GridUnitType.Star) });
            Grid.SetColumn(_leftTier3Panel, 0); Grid.SetRow(_leftTier3Panel, 0);
            Grid.SetColumn(_rightTier3Panel, 1); Grid.SetRow(_rightTier3Panel, 0);
        }
    }

    public void SetPowerBusy(bool busy)
    {
        if (!_initialized) return;
        _masterPowerBtn.IsEnabled = !busy;
        _masterPowerIcon.Visibility = busy ? Visibility.Collapsed : Visibility.Visible;
        _masterPowerRing.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        _masterPowerRing.IsActive = busy;
    }

    private static Grid BuildSeriesReadoutRow(string glyph, Windows.UI.Color accent, TextBlock speedVal, TextBlock totalText, CheckBox seriesCheck)
    {
        var iconChip = UiKit.MakeIconChip(glyph, accent, 32, 14, 6);
        var textStack = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center, Children = { speedVal, totalText } };
        var row = new Grid { ColumnSpacing = 10 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(iconChip, 0);
        Grid.SetColumn(textStack, 1);
        Grid.SetColumn(seriesCheck, 2);
        row.Children.Add(iconChip);
        row.Children.Add(textStack);
        row.Children.Add(seriesCheck);
        return row;
    }

    private void SyncModeSelection(string activeMode)
    {
        _suppressModeEvents = true;
        for (var i = 0; i < 4; i++)
        {
            if (_modeKeys[i] == activeMode)
            {
                _modeSelectorBar.SelectedItem = _modeItems[i];
                break;
            }
        }
        _suppressModeEvents = false;
    }

    private void ApplyStaticStrings(AppSettings settings)
    {
        var lang = settings.Language;
        var isEn = lang == "en";

        _suppressModeEvents = true;
        for (var i = 0; i < 4; i++)
            _modeItems[i].Text = I18n.T("mode." + _modeKeys[i], lang);
        _suppressModeEvents = false;
        SyncModeSelection(settings.ClashMode);
        AutomationProperties.SetName(_modeSelectorBar, isEn ? "Routing Mode" : "代理路由模式");

        _sysProxyTitle.Text = I18n.T("dash.sysProxy", lang);
        _tunTitle.Text = "Dart TUN";

        _downSpeedVal.Foreground = UiKit.BrushOf(UiKit.AccessibleSuccessColor());
        _upSpeedVal.Foreground = UiKit.BrushOf(UiKit.AccessibleAccentColor());
        AutomationProperties.SetName(_downSeriesCheck, isEn ? "Show download throughput curve" : "显示下载流量曲线");
        AutomationProperties.SetName(_upSeriesCheck, isEn ? "Show upload throughput curve" : "显示上传流量曲线");
        ToolTipService.SetToolTip(_downSeriesCheck, AutomationProperties.GetName(_downSeriesCheck));
        ToolTipService.SetToolTip(_upSeriesCheck, AutomationProperties.GetName(_upSeriesCheck));

        _routeCaptionText.Text = isEn ? "Outbound:" : "当前选路：";
        _trafficTitle.Text = isEn ? "Real-Time Throughput" : "实时吞吐流量";

        _profileCardTitle.Text = isEn ? "Active Subscription" : "当前订阅与运行状态";
        _manageProfilesLink.Content = isEn ? "Manage Profiles" : "管理订阅";
        _kpiConnsLabel.Text = I18n.T("dash.activeConns", lang);
        _kpiNodesLabel.Text = isEn ? "Available Nodes" : "可用节点";
        _kpiQualityLabel.Text = I18n.T("dash.netQuality", lang);

        _quickTitle.Text = I18n.T("dash.quickActions", lang);
        _qaTestLbl.Text = I18n.T("dash.testAll", lang);
        _qaTestDesc.Text = isEn ? "Test latency for all nodes" : "测试全部节点延迟";
        _qaUpdateLbl.Text = I18n.T("dash.updateProfile", lang);
        _qaUpdateDesc.Text = isEn ? "Sync nodes and quota" : "同步节点与流量信息";
        _qaDiagLbl.Text = I18n.T("dash.diagnostics", lang);
        _qaDiagDesc.Text = isEn ? "Check proxy connectivity" : "检测代理与网络状态";
        _qaRouteLbl.Text = I18n.T("dash.routeCheck", lang);
        _qaRouteDesc.Text = isEn ? "Inspect matched rule & outbound" : "查询域名命中规则与出站";

        _eventsTitle.Text = I18n.T("dash.events", lang);
        _viewLogsBtn.Content = I18n.T("dash.viewLogs", lang);
    }

    public void PushTraffic(TrafficSample sample, string lang)
    {
        if (!_initialized) return;
        var isEn = lang == "en";
        _chart.PushSample(sample.Up, sample.Down);
        var downStr = I18n.FormatRate(sample.Down);
        var upStr = I18n.FormatRate(sample.Up);
        var downSpeedText = $"↓ {downStr}";
        if (!string.Equals(_downSpeedVal.Text, downSpeedText, StringComparison.Ordinal))
            _downSpeedVal.Text = downSpeedText;
        var upSpeedText = $"↑ {upStr}";
        if (!string.Equals(_upSpeedVal.Text, upSpeedText, StringComparison.Ordinal))
            _upSpeedVal.Text = upSpeedText;
        var downTotalText = $"{I18n.T("dash.sessionDown", lang)} {I18n.FormatBytes(sample.TotalDown)}";
        if (!string.Equals(_downTotalText.Text, downTotalText, StringComparison.Ordinal))
            _downTotalText.Text = downTotalText;
        var upTotalText = $"{I18n.T("dash.sessionUp", lang)} {I18n.FormatBytes(sample.TotalUp)}";
        if (!string.Equals(_upTotalText.Text, upTotalText, StringComparison.Ordinal))
            _upTotalText.Text = upTotalText;
        var peakText = isEn ? $"Peak {I18n.FormatRate((long)_chart.PeakBytesPerSec)}" : $"峰值 {I18n.FormatRate((long)_chart.PeakBytesPerSec)}";
        var peakStatus = _chart.PeakBytesPerSec > 1024 ? "accent" : "neutral";
        var peakKey = $"{peakText}|{peakStatus}|{UiKit.IsDarkTheme}|{UiKit.IsHighContrast}";
        if (!string.Equals(_lastPeakBadgeKey, peakKey, StringComparison.Ordinal))
        {
            _lastPeakBadgeKey = peakKey;
            _peakBadgeHost.Child = UiKit.MakeBadge(peakText, peakStatus);
        }
        var summary = isEn
            ? $"Real-time throughput: download {downStr}, upload {upStr}"
            : $"实时吞吐图表：下载 {downStr}，上传 {upStr}";
        if (!string.Equals(AutomationProperties.GetName(_chart), summary, StringComparison.Ordinal))
            _chart.UpdateAccessibleSummary(summary);
    }

    public async Task RefreshAsync(CoreRuntimeStatus? preloadedStatus = null)
    {
        if (!_initialized || !_isActive) return;
        var seq = ++_refreshSeq;
        var settings = _ctrl.Store.GetSettings();
        var lang = settings.Language;
        var isEn = lang == "en";
        ApplyStaticStrings(settings);

        CoreRuntimeStatus st;
        try
        {
            st = preloadedStatus ?? await _ctrl.GetRuntimeStatusAsync();
        }
        catch
        {
            return;
        }
        if (seq != _refreshSeq || !_isActive) return;

        int totalConns = 0;
        if (st.Running)
        {
            try
            {
                var snap = await _ctrl.Connections.GetSnapshotAsync();
                if (seq != _refreshSeq || !_isActive) return;
                totalConns = snap.TotalConnections;
            }
            catch { }
        }

        var allNodes = await _ctrl.GetAllDisplayNodesAsync();
        if (seq != _refreshSeq || !_isActive) return;

        _lastResolvedNode = st.ResolvedNode;
        var sessionKey = st.Running ? $"{_ctrl.Core.ProcessId}|{st.ActiveProfileId}" : "stopped";
        if (!string.Equals(sessionKey, _lastSessionKey, StringComparison.Ordinal))
        {
            _lastSessionKey = sessionKey;
            _chart.Reset();
        }
        _chart.Redraw();

        var baseAccent = !st.Running ? UiKit.AccentBlue : (st.TunOn ? UiKit.AccentTeal : UiKit.StatusGreen);
        var accentCol = UiKit.AdaptIconAccentColor(baseAccent);
        _statusIconBox.Background = UiKit.IsHighContrast
            ? UiKit.CardSurfaceBrush()
            : UiKit.BrushOf(Windows.UI.Color.FromArgb(UiKit.IsDarkTheme ? (byte)42 : (byte)26, accentCol.R, accentCol.G, accentCol.B));
        _statusIconBox.BorderBrush = UiKit.IsHighContrast ? UiKit.CardBorderBrush() : null;
        _statusIconBox.BorderThickness = UiKit.IsHighContrast ? new Thickness(1) : new Thickness(0);
        _statusGlyph.Foreground = UiKit.BrushOf(accentCol);
        _statusGlyph.Glyph = st.Running ? (st.TunOn ? "\uEA18" : "\uE73E") : "\uE950";

        _masterPowerIcon.Glyph = st.Running ? "\uE71A" : "\uE768";
        _masterPowerLabel.Text = st.Running
            ? (isEn ? "Stop Core" : "停止内核")
            : (isEn ? "Start Core" : "启动内核");
        _masterPowerBtn.Style = st.Running ? null : UiKit.TryGetStyle("AccentButtonStyle");
        ToolTipService.SetToolTip(_masterPowerBtn, $"{_masterPowerLabel.Text} (Alt+K)");

        var isFletch = st.CoreType == AppConstants.CoreTypeFletch;
        var coreLabel = isFletch
            ? (string.IsNullOrEmpty(st.CoreVersion) ? "Fletch" : $"Fletch v{st.CoreVersion}")
            : (string.IsNullOrEmpty(st.CoreVersion) ? "Mihomo" : $"Mihomo v{st.CoreVersion}");
        var fgdTag = isFletch && string.Equals(st.GeodataBackend, "fgd-mmap", StringComparison.OrdinalIgnoreCase)
            ? (isEn ? " · Fast Rules" : " · 规则加速")
            : "";

        if (st.Running)
        {
            _heroHeadline.Text = isEn ? $"{AppConstants.CoreDisplayName(st.CoreType)} Core Running" : $"{AppConstants.CoreDisplayName(st.CoreType)} 内核运行中";
            _heroStateBadgeHost.Child = UiKit.MakeBadge(
                st.TunOn ? "Dart TUN" : (st.SystemProxyOn ? (isEn ? "System Proxy" : "系统代理") : (isEn ? "Listening" : "本地监听")),
                st.TunOn ? "teal" : "pass");
            _heroSubtitle.Text = isEn
                ? $"{coreLabel}{fgdTag} · Proxy {settings.MixedPort} · API {settings.ClashApiPort}"
                : $"{coreLabel}{fgdTag} · 代理端口 {settings.MixedPort} · 控制端口 {settings.ClashApiPort}";
        }
        else
        {
            _heroHeadline.Text = isEn ? $"{AppConstants.CoreDisplayName(st.CoreType)} Core Stopped" : $"{AppConstants.CoreDisplayName(st.CoreType)} 内核已停止";
            _heroStateBadgeHost.Child = UiKit.MakeBadge(I18n.T("status.stopped", lang));
            _heroSubtitle.Text = isEn
                ? $"{coreLabel} · Proxy port {settings.MixedPort} · Click Start Core to enable service"
                : $"{coreLabel} · 代理端口 {settings.MixedPort} · 点击「启动内核」以启用服务";
        }

        var cachedDelay = st.ResolvedNode != null ? _ctrl.Api.GetCachedDelay(st.ResolvedNode) : null;
        _routeLinkBtn.Content = st.Running
            ? UiKit.CleanStrategyName(st.ResolvedNode, lang)
            : UiKit.CleanStrategyName(st.Selected, lang);
        _heroPingBtn.Visibility = st.Running && !string.IsNullOrEmpty(st.ResolvedNode) ? Visibility.Visible : Visibility.Collapsed;
        if (st.Running)
        {
            _heroPingText.Text = cachedDelay.HasValue ? $"{cachedDelay.Value} ms" : I18n.T("nodes.test", lang);
            _heroPingText.Foreground = cachedDelay.HasValue ? UiKit.BrushOf(UiKit.DelayColor(cachedDelay)) : UiKit.PrimaryTextBrush();
            AutomationProperties.SetName(_heroPingBtn, isEn ? "Probe outbound latency" : "探测当前节点延迟");
        }

        SyncModeSelection(st.ClashMode);

        _suppressSwitchEvents = true;
        _sysProxySwitch.IsOn = st.SystemProxyOn;
        _sysProxySwitch.IsEnabled = (st.Running && !settings.EnableTun) || st.SystemProxyOn;
        _sysProxySub.Visibility = Visibility.Collapsed;
        ToolTipService.SetToolTip(_sysProxyCard, settings.EnableTun
            ? (isEn ? "Not required while TUN mode is active" : "启用 TUN 模式时无需开启系统代理")
            : (st.SystemProxyOn
                ? $"127.0.0.1:{settings.MixedPort}"
                : (isEn ? "Route proxy-aware apps through local proxy" : "启用后，支持系统代理的应用将自动转发流量")));

        _tunSwitch.IsOn = settings.EnableTun;
        _tunSub.Visibility = Visibility.Collapsed;
        ToolTipService.SetToolTip(_tunCard, st.TunOn
            ? (isEn ? "Dart TUN virtual adapter is active" : "Dart TUN 虚拟网卡运行中")
            : (isEn ? "Capture all system traffic via Dart TUN without restarting the app (UAC elevation required once)" : "通过 Dart TUN 虚拟网卡接管全局流量，无需重启软件（首次开启将请求一次管理员授权）"));
        _suppressSwitchEvents = false;

        _missingCoreBar.Message = isFletch
            ? I18n.T("dash.missingFletch", lang)
            : I18n.T("dash.missingCore", lang);
        _missingCoreActionBtn.Content = isEn ? "Manage Core" : "管理内核";
        _missingCoreBar.IsOpen = !st.CoreInstalled;
        _missingCoreBar.Visibility = !st.CoreInstalled ? Visibility.Visible : Visibility.Collapsed;

        if (!st.Running)
        {
            _chart.Reset();
            _downSpeedVal.Text = "↓ 0 B/s";
            _upSpeedVal.Text = "↑ 0 B/s";
            _downTotalText.Text = $"{I18n.T("dash.sessionDown", lang)} 0 B";
            _upTotalText.Text = $"{I18n.T("dash.sessionUp", lang)} 0 B";
            var stoppedPeak = isEn ? "Peak 0 B/s" : "峰值 0 B/s";
            _lastPeakBadgeKey = $"{stoppedPeak}|neutral|{UiKit.IsDarkTheme}|{UiKit.IsHighContrast}";
            _peakBadgeHost.Child = UiKit.MakeBadge(stoppedPeak);
        }
        else
        {
            var runPeakText = isEn ? $"Peak {I18n.FormatRate((long)_chart.PeakBytesPerSec)}" : $"峰值 {I18n.FormatRate((long)_chart.PeakBytesPerSec)}";
            var runPeakStatus = _chart.PeakBytesPerSec > 1024 ? "accent" : "neutral";
            var runPeakKey = $"{runPeakText}|{runPeakStatus}|{UiKit.IsDarkTheme}|{UiKit.IsHighContrast}";
            if (!string.Equals(_lastPeakBadgeKey, runPeakKey, StringComparison.Ordinal))
            {
                _lastPeakBadgeKey = runPeakKey;
                _peakBadgeHost.Child = UiKit.MakeBadge(runPeakText, runPeakStatus);
            }
        }

        // Active Subscription Summary (skip rebuild when unchanged to avoid bar/layout flicker)
        var subs = _ctrl.Store.ListSubscriptions();
        var activeSub = subs.FirstOrDefault(s => s.Id == st.ActiveProfileId) ?? subs.FirstOrDefault();
        var subUsed = (activeSub?.UserInfo?.Upload ?? 0) + (activeSub?.UserInfo?.Download ?? 0);
        var subTotal = activeSub?.UserInfo?.Total ?? 0;
        var activeSubKey = $"{isEn}|{UiKit.IsDarkTheme}|{UiKit.IsHighContrast}|{activeSub?.Id}|{activeSub?.Name}|{activeSub?.NodeCount}|{subUsed}|{subTotal}|{activeSub?.UserInfo?.Expire}|{activeSub?.UpdatedAt}";
        if (!string.Equals(_lastActiveSubKey, activeSubKey, StringComparison.Ordinal))
        {
            _lastActiveSubKey = activeSubKey;
            _activeSubBox.Children.Clear();
            if (activeSub == null)
            {
                var addBtn = new Button
                {
                    Content = isEn ? "Add Subscription Profile" : "添加配置订阅",
                    Style = UiKit.TryGetStyle("AccentButtonStyle"),
                    MinWidth = 120,
                    CornerRadius = new CornerRadius(6)
                };
                addBtn.Click += (_, _) => _shell.NavigateToTab("subs");
                _activeSubBox.Children.Add(new TextBlock
                {
                    Text = isEn ? "No profile configured. Add a subscription or local file below." : "尚未添加配置，请点击下方按钮导入订阅或本地文件。",
                    FontSize = 12,
                    Foreground = UiKit.SubtleTextBrush(),
                    TextWrapping = TextWrapping.Wrap
                });
                _activeSubBox.Children.Add(addBtn);
            }
            else
            {
                var topLine = new Grid();
                topLine.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                topLine.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                var nameTxt = new TextBlock
                {
                    Text = activeSub.Name,
                    FontSize = 14,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = UiKit.PrimaryTextBrush(),
                    TextTrimming = TextTrimming.CharacterEllipsis
                };
                var nodesTag = UiKit.MakeBadge(isEn ? $"{activeSub.NodeCount} nodes" : $"{activeSub.NodeCount} 节点", "accent");
                Grid.SetColumn(nameTxt, 0);
                Grid.SetColumn(nodesTag, 1);
                topLine.Children.Add(nameTxt);
                topLine.Children.Add(nodesTag);
                _activeSubBox.Children.Add(topLine);

                var expText = "";
                if (activeSub.UserInfo?.Expire is > 0 && UiKit.TryParseUnixTimestamp(activeSub.UserInfo.Expire.Value, out var expUtc))
                {
                    var expDate = expUtc.ToLocalTime();
                    var daysLeft = (int)Math.Ceiling((expDate - DateTimeOffset.Now).TotalDays);
                    expText = daysLeft < 0
                        ? (isEn ? " · Expired" : " · 已过期")
                        : (isEn ? $" · {daysLeft}d left" : $" · 剩余 {daysLeft} 天");
                }
                if (subTotal > 0)
                {
                    var pct = Math.Clamp((double)subUsed / subTotal * 100.0, 0, 100);
                    var barGrid = new Grid();
                    barGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(pct, GridUnitType.Star) });
                    barGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Max(0, 100.0 - pct), GridUnitType.Star) });
                    if (pct > 0.05)
                    {
                        var fill = new Border
                        {
                            CornerRadius = new CornerRadius(2.5),
                            Background = UiKit.BrushOf(UiKit.AccessibleAccentColor())
                        };
                        Grid.SetColumn(fill, 0);
                        barGrid.Children.Add(fill);
                    }
                    var quotaTrack = new Border
                    {
                        Height = 5,
                        CornerRadius = new CornerRadius(2.5),
                        Background = UiKit.DividerBrush(),
                        Child = barGrid
                    };
                    AutomationProperties.SetName(quotaTrack, isEn ? $"Subscription data usage {pct:0}%" : $"订阅流量已用 {pct:0}%");
                    _activeSubBox.Children.Add(quotaTrack);
                    _activeSubBox.Children.Add(new TextBlock
                    {
                        Text = $"{I18n.FormatBytes(subUsed)} / {I18n.FormatBytes(subTotal)} ({pct:0}%){expText}",
                        FontSize = 12,
                        Foreground = UiKit.SubtleTextBrush()
                    });
                }
                else
                {
                    var updatedStr = activeSub.UpdatedAt > 0 && UiKit.TryParseUnixTimestamp(activeSub.UpdatedAt, out var updatedUtc)
                        ? updatedUtc.ToLocalTime().ToString("MM-dd HH:mm")
                        : "-";
                    _activeSubBox.Children.Add(new TextBlock
                    {
                        Text = (isEn ? $"Last synced: {updatedStr}" : $"上次更新：{updatedStr}") + expText,
                        FontSize = 12,
                        Foreground = UiKit.SubtleTextBrush()
                    });
                }
            }
        }

        _kpiConnsLink.Content = st.Running ? totalConns.ToString() : "0";
        var qualities = _ctrl.Smart.GetNodeQualities();
        var activeNodeNames = new HashSet<string>(allNodes.Select(n => n.Name), StringComparer.Ordinal);
        var matchedQualities = qualities.Where(kv => activeNodeNames.Contains(kv.Key)).ToList();
        var healthyCount = matchedQualities.Count(kv => kv.Value.Level is "good" or "mid" or "probing");
        _kpiNodesLink.Content = allNodes.Count > 0
            ? (matchedQualities.Count > 0 ? $"{healthyCount} / {allNodes.Count}" : allNodes.Count.ToString())
            : "0";
        _kpiQualityBadgeHost.Child = !st.Running
            ? UiKit.MakeBadge(I18n.T("status.stopped", lang))
            : UiKit.MakeBadge(
                cachedDelay is < 200 ? (isEn ? "Good" : "良好") : cachedDelay is < 500 ? (isEn ? "Fair" : "一般") : (isEn ? "Online" : "在线"),
                cachedDelay is < 200 ? "pass" : cachedDelay is < 500 ? "warn" : "accent");

        // Runtime Events
        RenderEventsList(lang);
    }

    private void RenderEventsList(string lang)
    {
        _eventsList.Children.Clear();
        var importantLogs = _ctrl.Core.GetRecentLogs()
            .Where(l => l.Line.StartsWith("[gui]", StringComparison.Ordinal) || l.Level is "warning" or "error")
            .TakeLast(_maxEventRows)
            .Reverse()
            .ToList();
        if (importantLogs.Count == 0)
        {
            _eventsList.Children.Add(UiKit.MakeSubPanel(new TextBlock
            {
                Text = I18n.T("dash.noEvents", lang),
                FontSize = 12,
                Foreground = UiKit.SubtleTextBrush()
            }, new Thickness(12, 8, 12, 8), 6));
        }
        else
        {
            foreach (var ev in importantLogs)
            {
                var dotColor = ev.Level == "error"
                    ? UiKit.AccessibleDangerColor()
                    : ev.Level == "warning" ? UiKit.AccessibleWarningColor() : UiKit.AccessibleAccentColor();

                var row = new Grid { ColumnSpacing = 8 };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

                var dot = new Ellipse { Width = 6, Height = 6, Fill = UiKit.BrushOf(dotColor), VerticalAlignment = VerticalAlignment.Center };
                var ts = new TextBlock
                {
                    Text = ev.Timestamp.ToString("HH:mm:ss"),
                    FontSize = 11,
                    FontFamily = UiKit.MonoFontFamily,
                    Foreground = UiKit.SubtleTextBrush(),
                    VerticalAlignment = VerticalAlignment.Center
                };
                var cleanLine = ev.Line.StartsWith("[gui]", StringComparison.Ordinal) ? ev.Line[5..].Trim() : ev.Line;
                var msg = new TextBlock
                {
                    Text = cleanLine,
                    FontSize = 12,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    Foreground = ev.Level == "error" ? UiKit.BrushOf(UiKit.AccessibleDangerColor()) : UiKit.PrimaryTextBrush(),
                    VerticalAlignment = VerticalAlignment.Center,
                    IsTextSelectionEnabled = true
                };
                Grid.SetColumn(dot, 0);
                Grid.SetColumn(ts, 1);
                Grid.SetColumn(msg, 2);
                row.Children.Add(dot);
                row.Children.Add(ts);
                row.Children.Add(msg);
                _eventsList.Children.Add(UiKit.MakeSubPanel(row, new Thickness(10, 4, 10, 4), 6));
            }
        }
    }
}
