using System.Runtime.CompilerServices;
using Dart.App.Dialogs;
using Dart.App.Helpers;
using Dart.App.Views;
using Dart.Core.Localization;
using Dart.Core.Models;
using Dart.Core.Runtime;
using Dart.Core.Storage;
using Dart.Core.SystemIntegration;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Navigation;
using Windows.Graphics;
using Windows.UI.ViewManagement;
using static System.Math;
using static Dart.App.Helpers.UiKit;
using static Dart.App.Services.VelopackLifecycle;
using static Microsoft.UI.Xaml.Visibility;
using VK = Windows.System.VirtualKey;
using VKM = Windows.System.VirtualKeyModifiers;
using W32 = Dart.Core.SystemIntegration.Win32Native;

namespace Dart.App;

public sealed partial class MainWindow : Window {
    private const int MinLogicalW = 500, MinLogicalH = 420, DefaultLogicalW = 1080, DefaultLogicalH = 736;
    private const nuint DpiSubclassId = 0xDA27_0001;
    private const uint SwpFrameChanged =
        W32.SWP_NOMOVE | W32.SWP_NOSIZE | W32.SWP_NOZORDER | W32.SWP_NOACTIVATE | W32.SWP_FRAMECHANGED;

    private readonly record struct TabSpec(string Key, Type PageType, string NavZh, string NavEn, string? HeaderEn = null);

    private static readonly TabSpec[] Tabs = [
        new("dashboard", typeof(DashboardView), "控制台", "Home"), new("nodes", typeof(NodesView), "代理与策略", "Proxies & Groups"),
        new("subs", typeof(ProfilesView), "节点管理", "Node Management"), new("rules", typeof(RulesView), "分流规则", "Routing Rules"),
        new("conns", typeof(ConnectionsView), "实时连接", "Connections"), new("dns", typeof(DnsView), "DNS 记录", "DNS", "DNS Records"),
        new("logs", typeof(LogsView), "运行日志", "Logs"), new("tools", typeof(ToolsView), "诊断工具", "Toolbox"),
        new("settings", typeof(SettingsView), "设置", "Settings")
    ];
    private static readonly (string Tag, string Key)[] ThemeOptions =
        [("system", "theme.system"), ("light", "theme.light"), ("dark", "theme.dark")];
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<nint, MainWindow> SubclassedWindows = new();

    private static int FindTabIndex(string? key) => string.IsNullOrWhiteSpace(key)
        ? -1 : Array.FindIndex(Tabs, t => string.Equals(t.Key, key, StringComparison.OrdinalIgnoreCase));
    private static bool IsEn(string lang) => string.Equals(lang, "en", StringComparison.OrdinalIgnoreCase);
    private static int ScalePx(double logical, double scale) => (int)Round(logical * scale);

    private readonly DartController _ctrl;
    private readonly Action _onCloseToTrayRequested;
    private readonly AccessibilitySettings _a11ySettings = new();
    private readonly DispatcherQueue _dispatcher;
    private readonly NavigationViewItem[] _navItems;
    private readonly StackPanel _toastActionsPanel;
    private readonly List<string> _errorToastHistory = [];
    private nint _hwnd;
    private uint _pendingDpi, _lastWindowDpi;
    private ulong _lastDisplayId;
    private double _lastRestoredLogicalW = DefaultLogicalW, _lastRestoredLogicalH = DefaultLogicalH;
    private (int X, int Y, int W, int H, int Ew, int Eh, int Dpi)? _lastPersistableBounds;
    private double _lastRasterizationScale = 1.0, _lastAppliedGutter = -1, _lastWorkspaceScrollWidth, _lastWorkspaceScrollHeight;
    private RectInt32 _lastWorkArea;
    private W32.RECT _pendingMonitorWork;
    private bool _isApplyingDpiResize, _userManuallyCollapsedPane, _hasPendingMonitorWork, _inSizeMove, _startMaximized;
    private bool _pendingMonitorClampAfterDrag, _pendingDisplayReconcileOnRestore, _xamlRootSubscribed, _subclassInstalled;
    private bool _pendingForceReflow, _pendingClampReflow, _needsBridgeSizeResync, _suppressNavEvent;
    private bool _highContrastSubscribed, _sidebarCollapsed, _wasMaximizedBeforeHide, _wasArrangedBeforeHide;
    private bool _isDeepSleeping, _isPowerTransitioning, _whatsNewChecked, _wtsRegistered, _pendingSessionReflowOnReconnect;
    private bool _toastCopyFeedbackActive;
    private bool? _lastShortWindow;
    private volatile bool _allowRealDestroy, _isHiddenInTray, _isSessionDisconnectedOrLocked, _isWindowActivated;
    private int _logCoalescePending, _refreshVersion, _toastSeq;
    private ToastNotification? _pendingNotification;
    private long _lastNavTick;
    private string _activeProfileLabel = "", _activeTab = "dashboard", _activeErrorToastMessage = "";
    private string? _savedNodesSubTab, _lastLabelsLang, _lastLabelsTab;
    private (string? ActiveId, int Count, string Name, string Lang) _profileMenuCache;
    private DispatcherQueueTimer? _toastTimer, _toastCopyTimer, _logCoalesceTimer, _boundsSaveTimer, _reflowTimer, _snapBridgeSyncTimer;
    private DispatcherQueueTimer? _sessionReconnectTimer;
    private MenuFlyout? _themeFlyout;

    internal WeakReference<NodesView>? CachedNodesViewRef;
    internal TrafficSample? LastTrafficSample { get; set; }
    public bool IsHiddenInTray => _isHiddenInTray;
    internal bool IsSessionDisconnectedOrLocked => _isSessionDisconnectedOrLocked;
    internal bool IsWindowActivated => _isWindowActivated;
    internal ScrollViewer HostScrollViewer => WorkspaceScroll;
    internal string ActiveTabKey => _activeTab;
    internal bool IsNavigationPaneOpenForTest => MainNav.IsPaneOpen;
    internal double MainNavActualWidthForTest => MainNav.ActualWidth;
    internal double MainNavExpandedThresholdForTest => MainNav.ExpandedModeThresholdWidth;
    internal bool IsWindowWideEnoughForExpandedNavForTest => MainNav.ActualWidth >= MainNav.ExpandedModeThresholdWidth;
    internal IShellPage? CurrentShellPage => ContentFrame.Content as IShellPage;
    internal List<string> SnapshotErrorToasts() { lock (_errorToastHistory) return [.. _errorToastHistory]; }
    internal string CurrentPageHeaderTitle => PageHeaderTitle.Text;
    internal string CurrentNavDashboardLabel => NavDashboard.Content?.ToString() ?? "";
    internal string CurrentNavLogsLabel => NavLogs.Content?.ToString() ?? "";
    internal string CurrentNavSettingsLabel => NavSettingsLabel.Text;
    internal ElementTheme CurrentRootRequestedTheme => RootGrid.RequestedTheme;
    internal bool CanNavigateBack => ContentFrame.CanGoBack;
    internal bool IsBackButtonUiEnabled => AppTitleBar.IsBackButtonEnabled;
    internal int BackStackCount => ContentFrame.BackStack.Count;
    internal bool HasFrameContent => ContentFrame.Content != null;
    internal bool IsDeepSleeping => _isDeepSleeping;
    internal bool HasAnimatedSettingsIconForTest => NavSettings.Icon is AnimatedIcon;
    internal bool HasExpectedShellAutomationIdsForTest => AutomationProperties.GetAutomationId(PowerBtn) == "SidebarPowerButton"
        && AutomationProperties.GetAutomationId(NavDashboard) == "NavDashboard"
        && AutomationProperties.GetAutomationId(NavSettings) == "NavSettings";

    private bool IsLive => !_allowRealDestroy && !_isHiddenInTray;
    private nint EnsureHwnd() => _hwnd != 0 ? _hwnd : (_hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this));
    private DisplayArea? ActiveDisplayArea() => DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary);
    private void ResetScrollTop() { if (WorkspaceScroll.VerticalOffset > 0.5) WorkspaceScroll.ChangeView(0, 0, null, true); }

    public MainWindow(DartController ctrl, Action onCloseToTrayRequested, string? initialTab = null) {
        (_ctrl, _onCloseToTrayRequested, _dispatcher) = (ctrl, onCloseToTrayRequested, DispatcherQueue);
        App.CurrentApp.RegisterActiveMainWindow(this); InitializeComponent();
        _toastActionsPanel = GlobalToastActions;
        GlobalToast.Content = null;
        SetStyle(GlobalToastViewLogsBtn, TryGetStyle("AccentButtonStyle"));
        ApplySafeSystemBackdrop();
        ExtendsContentIntoTitleBar = true; SetTitleBar(AppTitleBar);
        AppTitleBar.Subtitle = $"v{AppConstants.AppVersion}";
        Activated += (_, e) => {
            var active = e.WindowActivationState != WindowActivationState.Deactivated;
            _isWindowActivated = active;
            if (active && IsLive) {
                _isSessionDisconnectedOrLocked = false;
                App.CurrentApp.ReevaluateDisplayState(sessionActive: true);
            }
        };
        for (var i = 0; i < 9; i++) {
            var tab = i < 8 ? Tabs[i].Key : "settings";
            var acc = new KeyboardAccelerator { Key = i < 8 ? VK.Number1 + i : (VK)188, Modifiers = VKM.Control };
            acc.Invoked += (_, e) => { if (!AppDialogs.IsDialogOpen) NavigateFromAccelerator(tab, e); };
            RootGrid.KeyboardAccelerators.Add(acc);
        }
        RootGrid.ActualThemeChanged += OnRootThemeChanged;
        RootGrid.Loaded += (_, _) => {
            if (!_xamlRootSubscribed && RootGrid.XamlRoot is { } xr) {
                (_xamlRootSubscribed, _lastRasterizationScale) = (true, xr.RasterizationScale); xr.Changed += OnXamlRootChanged;
            }
            UpdateEffectiveThemePalette(); ApplyResponsiveShellMetrics(RootGrid.ActualWidth, RootGrid.ActualHeight);
            NotifyActivePageViewport();
            _ = Task.Run(() => TryIgnore(() => _ = Dart.Core.Parsers.NodeRegionDetector.SummarizeRegions(
                _ctrl.GetCachedDisplayNodes(), _ctrl.Store.CurrentLanguage)));
            _ = TryShowWhatsNewIfPendingAsync();
        };
        App.CurrentApp.PowerStateChanged += OnAppPowerStateChanged;
        TryIgnore(() => {
            _a11ySettings.HighContrastChanged += OnHighContrastChanged; _highContrastSubscribed = true;
        });
        ConfigureAppWindow(); EnsureThemeFlyout();
        ApplyConfiguredTheme();
        _navItems = [NavDashboard, NavNodes, NavSubs, NavRules, NavConns, NavDns, NavLogs, NavTools, NavSettings];
        ApplyStaticLabels(_ctrl.Store.CurrentLanguage); AttachHoverSpringScale(PowerBtn, 1.06f);
        _ctrl.StateChanged += OnControllerStateChanged; _ctrl.TrafficUpdated += OnControllerTrafficUpdated;
        _ctrl.LogAdded += OnControllerLogAdded; _ctrl.NotificationRequested += OnControllerNotificationRequested;
        NavigateToTab(string.IsNullOrWhiteSpace(initialTab) ? "dashboard" : initialTab, isInitial: true);
    }

    private void NavigateFromAccelerator(string tab, KeyboardAcceleratorInvokedEventArgs e) { e.Handled = true; NavigateCore(tab, null, true); }
    private void OnRootThemeChanged(FrameworkElement s, object e) { UpdateEffectiveThemePalette(); _ = RefreshShellAndActiveTabAsync(true); }
    // ==================== RESPONSIVE METRICS & NAVIGATION ====================
    private void OnRootGridSizeChanged(object s, SizeChangedEventArgs e) { ApplyResponsiveShellMetrics(e.NewSize.Width, e.NewSize.Height); NotifyActivePageViewport(); }
    private void OnWorkspaceScrollSizeChanged(object s, SizeChangedEventArgs e) {
        if (Environment.TickCount64 - _lastNavTick < EntranceSettleWindowMs && _lastWorkspaceScrollWidth > 0
            && Abs(e.NewSize.Width - _lastWorkspaceScrollWidth) <= 20
            && Abs(e.NewSize.Height - _lastWorkspaceScrollHeight) <= 1.5) return;
        (_lastWorkspaceScrollWidth, _lastWorkspaceScrollHeight) = (e.NewSize.Width, e.NewSize.Height);
        NotifyActivePageViewport();
    }
    internal double CurrentContentViewportWidth => ContentFrame.ActualWidth > 0 ? ContentFrame.ActualWidth
        : WorkspaceScroll.ActualWidth > 0
            ? Max(320, WorkspaceScroll.ActualWidth - (RootGrid.ActualWidth is > 0 and < 680 ? 24.0 : 48.0))
            : Max(320, _lastRestoredLogicalW - (_sidebarCollapsed ? 72.0 : 260.0) - (_lastRestoredLogicalW < 680 ? 24.0 : 48.0));
    internal (double Width, double Height) CurrentContentViewportMetrics => (CurrentContentViewportWidth,
        WorkspaceScroll.ActualHeight > 0
            ? Max(200, WorkspaceScroll.ActualHeight - WorkspaceScroll.Padding.Top - WorkspaceScroll.Padding.Bottom)
            : Max(200, (RootGrid.ActualHeight > 0 ? RootGrid.ActualHeight : _lastRestoredLogicalH) - 128));
    private void NotifyActivePageViewport(bool forceRelayout = false) { if (CurrentShellPage is { } p) { var (w, h) = CurrentContentViewportMetrics; p.OnHostMetricsChanged(w, h, forceRelayout); } }
    private void ApplyResponsiveShellMetrics(double logicalW, double logicalH, bool force = false) {
        if (logicalW <= 0) return;
        var g = logicalW < 680 ? 12.0 : 24.0; var shortW = logicalH is > 0 and < 620;
        if (force || _lastAppliedGutter != g || _lastShortWindow != shortW) {
            (_lastAppliedGutter, _lastShortWindow, PageHeaderTitle.FontSize) = (g, shortW, shortW ? 24 : 28);
            (PageHeaderPanel.Padding, GlobalToast.Margin, WorkspaceScroll.Padding) =
                (new(g, shortW ? 12 : 20, g, shortW ? 8 : 14), new(g, 0, g, 8), new(g, shortW ? 2 : 4, g, shortW ? 12 : 20));
        }
        if (force || !MainNav.IsPaneOpen != _sidebarCollapsed) SyncPaneCompactVisuals(!MainNav.IsPaneOpen);
    }

    private void OnMainNavDisplayModeChanged(NavigationView s, NavigationViewDisplayModeChangedEventArgs e) {
        if (e.DisplayMode == NavigationViewDisplayMode.Expanded && !_userManuallyCollapsedPane && !s.IsPaneOpen) s.IsPaneOpen = true;
        SyncPaneCompactVisuals(!s.IsPaneOpen || e.DisplayMode == NavigationViewDisplayMode.Minimal);
        ScheduleCrossMonitorReflow(false, false, forcePageRelayout: true);
    }
    private void OnTitleBarPaneToggleRequested(TitleBar s, object e) => _userManuallyCollapsedPane = !(MainNav.IsPaneOpen = !MainNav.IsPaneOpen);
    private void OnTitleBarBackRequested(TitleBar s, object e) => TryGoBack();
    private void OnMainNavPaneOpening(NavigationView s, object e) => SyncPaneCompactVisuals(false, true);
    private void OnMainNavPaneClosing(NavigationView s, NavigationViewPaneClosingEventArgs e) => SyncPaneCompactVisuals(true, true);
    private void OnThemeBtnTapped(object s, TappedRoutedEventArgs e) => e.Handled = true;
    private async void OnPowerBtnClick(object s, RoutedEventArgs e) => await ToggleCoreWithUiAsync();
    private void OnBackAcceleratorInvoked(KeyboardAccelerator s, KeyboardAcceleratorInvokedEventArgs e) { if (!AppDialogs.IsDialogOpen) e.Handled = TryGoBack(); }
    private void OnSearchAcceleratorInvoked(KeyboardAccelerator s, KeyboardAcceleratorInvokedEventArgs e) { if (!AppDialogs.IsDialogOpen && CurrentShellPage?.FocusSearchBox() == true) e.Handled = true; }
    private void OnRefreshAcceleratorInvoked(KeyboardAccelerator s, KeyboardAcceleratorInvokedEventArgs e) { if (!AppDialogs.IsDialogOpen) { e.Handled = true; _ = RefreshShellAndActiveTabAsync(true); } }
    private void OnRootGridPointerPressed(object s, PointerRoutedEventArgs e) { if (!AppDialogs.IsDialogOpen && e.GetCurrentPoint(RootGrid).Properties.IsXButton1Pressed && TryGoBack()) e.Handled = true; }
    private void OnMainNavItemInvoked(NavigationView s, NavigationViewItemInvokedEventArgs e) {
        if (ReferenceEquals(e.InvokedItemContainer, NavCompactTheme))
            EnsureThemeFlyout().ShowAt(NavCompactTheme, new FlyoutShowOptions { Placement = FlyoutPlacementMode.RightEdgeAlignedBottom });
    }
    private void OnMainNavSelectionChanged(NavigationView s, NavigationViewSelectionChangedEventArgs e) { if (!_suppressNavEvent && e.SelectedItem is NavigationViewItem { Tag: string key }) NavigateCore(key, null, true); }
    private void OnThemeBtnClick(object s, RoutedEventArgs e) =>
        EnsureThemeFlyout().ShowAt(ThemeDropDownBtn, new FlyoutShowOptions { Placement = FlyoutPlacementMode.TopEdgeAlignedRight });

    public bool TryGoBack() {
        if (!ContentFrame.CanGoBack) return false;
        ResetScrollTop(); _lastNavTick = Environment.TickCount64;
        ContentFrame.GoBack(); NotifyActivePageViewport();
        return true;
    }

    private void OnRootGridPreviewKeyDown(object s, KeyRoutedEventArgs e) {
        if (e.Key != VK.F6 || AppDialogs.IsDialogOpen) return;
        var shift = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VK.Shift)
            .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
        List<Control> panes = [MainNav.SelectedItem as Control ?? NavDashboard,
            _sidebarCollapsed ? CompactProfileBtn : HeaderProfileDropDown];
        if (ContentFrame.Content is DependencyObject cr && FindFirstFocusable(cr) is { } ct) panes.Add(ct);
        int cur = -1;
        for (var p = FocusManager.GetFocusedElement(RootGrid.XamlRoot) as DependencyObject;
            p != null && cur < 0; p = VisualTreeHelper.GetParent(p))
            cur = ReferenceEquals(p, SidebarPowerCapsule) ? 1 : ReferenceEquals(p, WorkspaceMainRegion) ? 2
                : ReferenceEquals(p, MainNav) ? 0 : -1;
        var next = shift ? (cur <= 0 ? panes.Count - 1 : cur - 1) : (cur + 1) % panes.Count;
        if (panes[next].Focus(FocusState.Keyboard)) e.Handled = true;
    }
    private static Control? FindFirstFocusable(DependencyObject parent) {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++) {
            var c = VisualTreeHelper.GetChild(parent, i);
            if (c is UIElement { Visibility: Collapsed }) continue;
            if (c is Control { IsEnabled: true, IsTabStop: true } ctrl) return ctrl;
            if (FindFirstFocusable(c) is { } nested) return nested;
        }
        return null;
    }
    private void SyncPaneCompactVisuals(bool? collapsed = null, bool reflow = false) {
        if (collapsed.HasValue) _sidebarCollapsed = collapsed.Value;
        var c = _sidebarCollapsed;
        NavHeaderCore.Visibility = NavHeaderMonitor.Visibility = HeaderProfileDropDown.Visibility =
            CapsuleTextColumn.Visibility = ThemeDropDownBtn.Visibility = c ? Collapsed : Visibility.Visible;
        CompactProfileBtn.Visibility = NavCompactTheme.Visibility = c ? Visibility.Visible : Collapsed;
        (SidebarCapsuleDivider.Margin, CapsuleTextColDef.Width, CapsuleGrid.ColumnSpacing) =
            (c ? new(4, 3, 4, 3) : new(2, 6, 2, 6), c ? new(0) : new(1, GridUnitType.Star), c ? 0 : 8);
        (SidebarPowerCapsule.Margin, SidebarPowerCapsule.Padding, SidebarPowerCapsule.HorizontalAlignment) =
            (c ? new(4, 2, 4, 4) : new(6, 2, 6, 4), c ? new(3) : new(8, 6, 8, 6),
             c ? HorizontalAlignment.Center : HorizontalAlignment.Stretch);
        ApplyNavTooltips(_ctrl.Store.CurrentLanguage);
        if (reflow) ScheduleCrossMonitorReflow(false, false, false);
    }
    public void NavigateToTab(string tabKey) => NavigateToTab(tabKey, isInitial: false);
    private void NavigateToTab(string tabKey, bool isInitial) {
        var grp = string.Equals(tabKey, "groups", StringComparison.OrdinalIgnoreCase);
        var norm = grp ? "nodes" : tabKey.ToLowerInvariant();
        NavigateCore(FindTabIndex(norm) < 0 ? "dashboard" : norm, grp ? "groups" : null, !isInitial);
    }
    private void NavigateCore(string tabKey, string? subTab, bool recordBackStack) {
        var targetType = FindTabIndex(tabKey) is >= 0 and var idx ? Tabs[idx].PageType : typeof(DashboardView);
        if (ContentFrame.Content != null && ContentFrame.CurrentSourcePageType == targetType) {
            if (tabKey == "nodes" && subTab != null && ContentFrame.Content is NodesView nv) nv.SetSubTab(subTab);
            _ = RefreshShellAndActiveTabAsync(forceImmediate: true); return;
        }
        ResetScrollTop(); _lastNavTick = Environment.TickCount64;
        ContentFrame.Navigate(targetType, subTab ?? "", recordBackStack && AreAnimationsEnabled()
            ? new EntranceNavigationTransitionInfo() : new SuppressNavigationTransitionInfo());
        if (!recordBackStack) { ContentFrame.BackStack.Clear(); AppTitleBar.IsBackButtonEnabled = false; }
        NotifyActivePageViewport();
    }
    private void OnContentFrameNavigated(object sender, NavigationEventArgs e) {
        _activeTab = (e.Content as IShellPage)?.TabKey ?? "dashboard";
        AppTitleBar.IsBackButtonEnabled = ContentFrame.CanGoBack; _suppressNavEvent = true;
        try {
            if (FindTabIndex(_activeTab) is >= 0 and var navIdx && !ReferenceEquals(MainNav.SelectedItem, _navItems[navIdx]))
                MainNav.SelectedItem = _navItems[navIdx];
        } finally { _suppressNavEvent = false; }
        ResetScrollTop(); ApplyStaticLabels(_ctrl.Store.CurrentLanguage);
        DispatcherQueue.TryEnqueue(() => { if (IsLive) _ = RefreshShellAndActiveTabAsync(); });
    }
    private void OnContentFrameNavigationFailed(object s, NavigationFailedEventArgs e) {
        e.Handled = true;
        _ctrl.Core.AppendGuiLog(DartController.FormatGuiErrorMessage($"Page navigation failed ({e.SourcePageType.Name}): {e.Exception?.Message}"));
        ShowToast(e.Exception?.Message ?? "Navigation failed", isError: true, ToastActionKind.CopyError, logError: false);
    }

    // ==================== THEMING, I18N & PROFILE MENU ====================
    private void OnAppPowerStateChanged() { if (!App.CurrentApp.IsDisplayOff && IsLive) _ = RefreshShellAndActiveTabAsync(); }
    private void OnHighContrastChanged(AccessibilitySettings s, object e) => _dispatcher.TryEnqueue(() => {
        if (!_allowRealDestroy) { ApplyConfiguredTheme(); _ = RefreshShellAndActiveTabAsync(true); }
    });

    public void ApplyConfiguredTheme() {
        RootGrid.RequestedTheme = _a11ySettings.HighContrast ? ElementTheme.Default : _ctrl.Store.CurrentTheme switch {
            "light" => ElementTheme.Light,
            "dark" => ElementTheme.Dark,
            _ => ElementTheme.Default
        };
        UpdateEffectiveThemePalette();
    }
    private void UpdateEffectiveThemePalette() {
        var pref = _ctrl.Store.CurrentTheme;
        var actualDark = RootGrid.ActualTheme == ElementTheme.Default
            ? Application.Current.RequestedTheme == ApplicationTheme.Dark : RootGrid.ActualTheme == ElementTheme.Dark;
        var isDark = _a11ySettings.HighContrast ? actualDark : pref switch { "dark" => true, "light" => false, _ => actualDark };
        SyncThemePalette(isDark); App.CurrentApp.SyncTrayTheme(isDark);
        ThemeCycleIcon.Glyph = CompactThemeIcon.Glyph = pref switch { "light" => "\uE706", "dark" => "\uE708", _ => "\uE793" };
        var activeTag = pref is "light" or "dark" ? pref : "system";
        foreach (var obj in EnsureThemeFlyout().Items)
            if (obj is RadioMenuFlyoutItem { Tag: string tag } r) r.IsChecked = tag == activeTag;
        ApplyTitleBarButtonColors(AppWindow, isDark); RawProfileEditorWindow.SyncActiveThemes(isDark);
    }

    private void ApplyNavTooltips(string lang) {
        var en = IsEn(lang);
        void Tip(DependencyObject el, string? t) => SetToolTipIfChanged(el, _sidebarCollapsed ? t : null);
        for (var i = 0; i < 8; i++) if (_navItems[i].Content is string lbl) Tip(_navItems[i], $"{lbl} (Ctrl+{i + 1})");
        var setLbl = I18n.T("nav.settings", lang);
        SetText(NavSettingsLabel, setLbl); AutomationProperties.SetName(NavSettings, setLbl);
        Tip(NavSettings, $"{setLbl} (Ctrl+,)");
        string thName = en ? "Appearance Theme" : "外观主题", thTip = en ? "Switch Appearance Theme (Alt+T)" : "切换外观主题 (Alt+T)";
        NavCompactTheme.Content = thName; AutomationProperties.SetName(NavCompactTheme, thName);
        Tip(NavCompactTheme, thTip); SetA11y(ThemeDropDownBtn, thName, thTip);
        var tip = string.IsNullOrEmpty(_activeProfileLabel)
            ? (en ? "Switch Active Subscription (Alt+M)" : "切换当前订阅 (Alt+M)")
            : (en ? $"Subscription: {_activeProfileLabel} (Alt+M)" : $"当前订阅：{_activeProfileLabel} (Alt+M)");
        SetA11y(HeaderProfileDropDown, en ? "Active Subscription" : "当前订阅", tip);
        SetA11y(CompactProfileBtn, en ? "Switch Active Subscription" : "切换当前订阅", tip);
    }
    public void ApplyLanguageImmediately(string lang) {
        ApplyStaticLabels(lang); var running = _ctrl.Core.IsRunning;
        SyncSidebarPowerLabels(running, running && _ctrl.Store.CurrentEnableTun, lang);
        SyncHeaderProfileMenu(_ctrl.Store.ActiveSubId, lang);
        if (ContentFrame.CacheSize is > 0 and var prev) { ContentFrame.CacheSize = 0; ContentFrame.CacheSize = prev; }
        _ = RefreshShellAndActiveTabAsync(forceImmediate: true);
    }
    private void ApplyStaticLabels(string lang) {
        var en = IsEn(lang);
        if (!string.Equals(_lastLabelsLang, lang, StringComparison.OrdinalIgnoreCase)) {
            (_lastLabelsLang, _lastLabelsTab) = (lang, null);
            (NavHeaderCore.Content, NavHeaderMonitor.Content) = (en ? "Core" : "核心控制", en ? "Monitor & Tools" : "监控与工具");
            for (var i = 0; i < 8; i++) _navItems[i].Content = en ? Tabs[i].NavEn : Tabs[i].NavZh;
            ApplyNavTooltips(lang);
            var fly = EnsureThemeFlyout();
            for (var i = 0; i < ThemeOptions.Length; i++)
                if (fly.Items[i] is RadioMenuFlyoutItem r) r.Text = I18n.T(ThemeOptions[i].Key, lang);
            ApplyToastStaticLabels(lang);
        }
        if (string.Equals(_lastLabelsTab, _activeTab, StringComparison.OrdinalIgnoreCase)) return;
        _lastLabelsTab = _activeTab;
        var spec = FindTabIndex(_activeTab) is >= 0 and var idx ? Tabs[idx] : Tabs[0];
        PageHeaderTitle.Text = en ? (spec.HeaderEn ?? spec.NavEn) : spec.NavZh;
    }
    private MenuFlyout EnsureThemeFlyout() {
        if (_themeFlyout != null) return _themeFlyout;
        _themeFlyout = new();
        foreach (var (tag, key) in ThemeOptions) {
            var item = new RadioMenuFlyoutItem { Text = I18n.T(key, "zh"), GroupName = "AppThemeGroup", Tag = tag };
            item.Click += (_, _) => {
                _ctrl.Store.UpdateSettings(s => s.Theme = tag); ApplyConfiguredTheme();
                _ = RefreshShellAndActiveTabAsync(true);
            };
            _themeFlyout.Items.Add(item);
        }
        return _themeFlyout;
    }

    public async Task ToggleCoreWithUiAsync() {
        if (_isPowerTransitioning) return;
        void SetBusy(bool b) => (PowerBtn.IsEnabled, PowerBtnIcon.Visibility, SidebarPowerRing.Visibility, SidebarPowerRing.IsActive) =
            (!b, b ? Collapsed : Visibility.Visible, b ? Visibility.Visible : Collapsed, b);
        _isPowerTransitioning = true; SetBusy(true);
        var startedDash = ContentFrame.Content as DashboardView; startedDash?.SetPowerBusy(true);
        try { if (_ctrl.Core.IsRunning) await _ctrl.StopCoreAsync(rememberStopped: true); else await _ctrl.StartCoreAsync(); } catch (OperationSupersededException) { } catch (TunElevationCanceledException ex) { ShowToast(ex.Message, false); } catch (Exception ex) { ShowToast(ex.Message, true, ToastActionKind.RetryCore); } finally {
            _isPowerTransitioning = false;
            if (!_allowRealDestroy) {
                SetBusy(false); startedDash?.SetPowerBusy(false);
                if (ContentFrame.Content is DashboardView dv && !ReferenceEquals(dv, startedDash)) dv.SetPowerBusy(false);
                await RefreshShellAndActiveTabAsync(forceImmediate: true);
            }
        }
    }

    private void SyncHeaderProfileMenu(string? activeId, string lang) {
        var en = IsEn(lang); var subs = _ctrl.Store.ListSubscriptions();
        var hasCustom = _ctrl.Store.HasEnabledCustomNodes();
        var matched = !string.IsNullOrEmpty(activeId) && activeId != AppConstants.CustomOnlyProfileId
            ? subs.FirstOrDefault(s => s.Id == activeId) : null;
        var next = matched != null ? matched.Name
            : hasCustom ? (en ? "Local Nodes" : "本地节点")
            : subs.Count > 0 ? (en ? "Subscription Disabled" : "订阅已停用")
            : (en ? "No Profile" : "未添加配置");
        var key = (activeId, subs.Count, next, lang);
        if (key != _profileMenuCache) {
            (_profileMenuCache, _activeProfileLabel) = (key, next); SetText(HeaderProfileText, next);
            var tip = en ? $"Profile: {next} (Alt+M)" : $"当前配置：{next} (Alt+M)";
            SetToolTipIfChanged(HeaderProfileDropDown, tip); SetToolTipIfChanged(CompactProfileBtn, tip);
        }
        MenuFlyout MakeFly(FlyoutPlacementMode p) {
            var f = new MenuFlyout { Placement = p };
            f.Opening += (_, _) => PopulateProfileFlyout(f); return f;
        }
        HeaderProfileDropDown.Flyout ??= MakeFly(FlyoutPlacementMode.TopEdgeAlignedLeft);
        CompactProfileBtn.Flyout ??= MakeFly(FlyoutPlacementMode.RightEdgeAlignedBottom);
    }

    private void PopulateProfileFlyout(MenuFlyout flyout) {
        flyout.Items.Clear(); var subs = _ctrl.Store.ListSubscriptions();
        var activeId = _ctrl.Store.ActiveSubId; var en = IsEn(_ctrl.Store.CurrentLanguage);
        var customCount = _ctrl.Store.ListCustomNodes().Count(static c => c.Enabled);
        void AddProfileRadio(string text, bool isChecked, Func<bool> isActive, Func<Task> switchAsync) {
            var radio = new RadioMenuFlyoutItem { Text = text, GroupName = "ActiveProfileGroup", IsChecked = isChecked };
            radio.Click += async (_, _) => {
                if (isActive()) return;
                try { await switchAsync(); await RefreshShellAndActiveTabAsync(true); } catch (OperationSupersededException) { } catch (Exception ex) { ShowToast(ex.Message, true); }
            };
            flyout.Items.Add(radio);
        }
        if (customCount > 0) AddProfileRadio(en ? $"Local Nodes Only ({customCount})" : $"仅本地节点 ({customCount})",
            string.IsNullOrEmpty(activeId), () => string.IsNullOrEmpty(_ctrl.Store.ActiveSubId), () => _ctrl.DeactivateSubscriptionAsync());
        foreach (var s in subs) {
            var subId = s.Id;
            AddProfileRadio($"{s.Name} ({s.NodeCount})", subId == activeId,
                () => subId == _ctrl.Store.ActiveSubId, () => _ctrl.ActivateSubscriptionAsync(subId));
        }
        if (flyout.Items.Count > 0) flyout.Items.Add(new MenuFlyoutSeparator());
        flyout.Items.Add(MakeMenuItem(en ? "Node Management..." : "节点管理...", "\uE8B7", () => NavigateToTab("subs")));
    }

    // ==================== SHELL LIFECYCLE, DEEP SLEEP & TELEMETRY ====================
    private void RestartOneShotTimer(ref DispatcherQueueTimer? timer, TimeSpan interval, Action onTick) {
        if (timer == null) {
            (timer = _dispatcher.CreateTimer()).IsRepeating = false;
            timer.Tick += (_, _) => onTick();
        }
        timer.Stop(); timer.Interval = interval;
        timer.Start();
    }
    private void SyncSidebarPowerLabels(bool running, bool tunOn, string lang) {
        SetText(SidebarStatusText, !running ? I18n.T("status.stopped", lang)
            : (tunOn ? (IsEn(lang) ? "Running · Dart TUN" : "运行中 · Dart TUN") : I18n.T("status.running", lang)));
        var lbl = I18n.T(running ? "power.stop" : "power.start", lang); SetA11y(PowerBtn, lbl, $"{lbl} (Alt+P)");
    }
    private void StopShellTimers() {
        _boundsSaveTimer?.Stop(); _reflowTimer?.Stop();
        _snapBridgeSyncTimer?.Stop(); _sessionReconnectTimer?.Stop();
        _logCoalesceTimer?.Stop(); _toastTimer?.Stop(); _toastCopyTimer?.Stop();
        Volatile.Write(ref _logCoalescePending, 0);
    }
    private void ClearContentFrame(bool restoreCacheSize) {
        var prev = ContentFrame.CacheSize; (ContentFrame.CacheSize, ContentFrame.Content) = (0, null);
        ContentFrame.BackStack.Clear(); if (restoreCacheSize) ContentFrame.CacheSize = prev > 0 ? prev : 3;
    }
    private void SetActiveViewPolling(bool active, bool clearConns = false) {
        if (ContentFrame.Content is ConnectionsView cv) cv.SetPollingActive(active, clearCache: clearConns);
        else if (ContentFrame.Content is DnsView dv) dv.SetPollingActive(active);
    }
    private void SuspendForegroundUiForBackground(bool focusRoot) {
        _toastSeq++;
        _toastTimer?.Stop(); _toastCopyTimer?.Stop(); _toastCopyFeedbackActive = false;
        GlobalToast.IsOpen = false; GlobalToast.ActionButton = null;
        if (LastTrafficSample is { } prev) LastTrafficSample = prev with { Up = 0, Down = 0 };
        AppDialogs.DismissActiveDialog(); ShellFileDialogCom.DismissActiveDialog();
        _ctrl.Connections.TrimForBackground();
        if (CachedNodesViewRef?.TryGetTarget(out var cachedNv) == true) cachedNv.TrimForBackground();
        SetActiveViewPolling(false, clearConns: true); if (focusRoot) TryIgnore(() => RootGrid.Focus(FocusState.Programmatic));
    }

    public async Task RefreshShellAndActiveTabAsync(bool forceImmediate = false) {
        if (!IsLive) return;
        var myVersion = ++_refreshVersion;
        try {
            var lang = _ctrl.Store.CurrentLanguage; ApplyStaticLabels(lang);
            var last = _ctrl.LastRuntimeStatus;
            var queryAll = _activeTab == "nodes" || last is not { Running: true }
                || (_ctrl.Core.IsRunning && (last.AutoNow == null || last.SmartNow == null || last.FallbackNow == null));
            var connSnapTask = _ctrl.Core.IsRunning ? _ctrl.Connections.GetSummaryAsync() : null;
            var st = await _ctrl.GetRuntimeStatusAsync(queryAll); if (myVersion != _refreshVersion || !IsLive) return;
            SyncHeaderProfileMenu(st.ActiveProfileId, lang);
            SidebarStatusDot.Fill = BrushOf(!st.Running ? MutedGray : (st.TunOn ? AccessibleAccentColor() : AccessibleSuccessColor()));
            SyncSidebarPowerLabels(st.Running, st.TunOn, lang);
            var glyph = st.Running ? "\uE71A" : "\uE768"; if (!Eq(PowerBtnIcon.Glyph, glyph)) PowerBtnIcon.Glyph = glyph;
            SetStyle(PowerBtn, st.Running ? null : TryGetStyle("AccentButtonStyle"));
            if (!st.Running) {
                LastTrafficSample = null; SetText(SidebarMiniRateText, "↓ 0 B/s · ↑ 0 B/s");
                SetVis(NavConnsBadge, false);
            } else {
                if (_ctrl.LastDnsSnapshot == null) _ = _ctrl.PrewarmLiveViewCachesAsync();
                var snap = connSnapTask != null ? await connSnapTask : await _ctrl.Connections.GetSummaryAsync();
                if (myVersion != _refreshVersion || !IsLive) return;
                LastTrafficSample = (LastTrafficSample ?? default) with { TotalUp = snap.Up, TotalDown = snap.Down };
                if (snap.TotalConnections is > 0 and var cnt && NavConnsBadge.Value != cnt) NavConnsBadge.Value = cnt;
                SetVis(NavConnsBadge, snap.TotalConnections > 0);
            }
            if (CurrentShellPage is { } activePage) await activePage.RefreshPageAsync(st, forceImmediate);
        } catch (Exception ex) { _ctrl.Core.AppendGuiLog(DartController.FormatGuiErrorMessage($"UI refresh error ({_activeTab}): {ex.Message}")); ShowToast(ex.Message, true, ToastActionKind.CopyError, logError: false); }
    }

    private void OnControllerStateChanged() { if (IsLive && !App.CurrentApp.IsDisplayOff) _dispatcher.TryEnqueue(() => _ = RefreshShellAndActiveTabAsync()); }
    private void OnControllerNotificationRequested(ToastNotification notification) {
        if (_allowRealDestroy) return;
        if (IsLive) {
            _dispatcher.TryEnqueue(() => {
                if (IsLive) ShowToast(notification, logError: false);
                else if (!_allowRealDestroy && notification.Severity != ToastSeverity.Success)
                    _pendingNotification = notification;
            });
        } else if (notification.Severity != ToastSeverity.Success) {
            _pendingNotification = notification;
        }
    }
    private void OnControllerTrafficUpdated(TrafficSample sample) {
        if (!IsLive || App.CurrentApp.IsDisplayOff) return;
        _dispatcher.TryEnqueue(() => {
            if (!IsLive || App.CurrentApp.IsDisplayOff) return;
            LastTrafficSample = sample;
            if (!_sidebarCollapsed) SetText(SidebarMiniRateText, $"↓ {I18n.FormatRate(sample.Down)} · ↑ {I18n.FormatRate(sample.Up)}");
            if (ContentFrame.Content is DashboardView dv) dv.PushTraffic(sample, _ctrl.Store.CurrentLanguage);
        });
    }
    private void OnControllerLogAdded(LogEntry entry) {
        if (!IsLive || App.CurrentApp.IsDisplayOff || _activeTab != "logs"
            || Interlocked.CompareExchange(ref _logCoalescePending, 1, 0) != 0) return;
        if (!_dispatcher.TryEnqueue(() => {
            if (_allowRealDestroy) { Volatile.Write(ref _logCoalescePending, 0); return; }
            RestartOneShotTimer(ref _logCoalesceTimer, TimeSpan.FromMilliseconds(150), () => {
                Volatile.Write(ref _logCoalescePending, 0);
                if (IsLive && ContentFrame.Content is LogsView lv) lv.Refresh();
            });
        })) Volatile.Write(ref _logCoalescePending, 0);
    }
    private void ApplyToastStaticLabels(string lang) {
        var en = IsEn(lang);
        var copyLbl = _toastCopyFeedbackActive ? (en ? "Copied" : "已复制") : (en ? "Copy" : "复制");
        var viewLogsLbl = I18n.T("dash.viewLogs", lang);
        SetText(GlobalToastCopyLabel, copyLbl);
        SetText(GlobalToastViewLogsLabel, viewLogsLbl);
        SetA11y(GlobalToastCopyBtn, en ? "Copy error message" : "复制错误信息", en ? "Copy error message to clipboard" : "复制错误信息到剪贴板");
        SetA11y(GlobalToastViewLogsBtn, viewLogsLbl, en ? "Open Logs view" : "前往运行日志页面");
        if (GlobalToast.IsOpen && GlobalToast.Severity == InfoBarSeverity.Error)
            GlobalToast.Title = en ? "Runtime Error" : "运行错误";
    }
    private void OnGlobalToastCopyClick(object s, RoutedEventArgs e) {
        if (string.IsNullOrEmpty(_activeErrorToastMessage)) return;
        CopyText(_activeErrorToastMessage);
        _toastCopyFeedbackActive = true;
        GlobalToastCopyIcon.Glyph = "\uE73E";
        SetText(GlobalToastCopyLabel, IsEn(_ctrl.Store.CurrentLanguage) ? "Copied" : "已复制");
        RestartOneShotTimer(ref _toastCopyTimer, TimeSpan.FromMilliseconds(1500), () => {
            if (_allowRealDestroy) return;
            _toastCopyFeedbackActive = false;
            GlobalToastCopyIcon.Glyph = "\uE8C8";
            SetText(GlobalToastCopyLabel, IsEn(_ctrl.Store.CurrentLanguage) ? "Copy" : "复制");
        });
    }
    private void OnGlobalToastViewLogsClick(object s, RoutedEventArgs e) {
        _toastSeq++;
        _toastTimer?.Stop(); _toastCopyTimer?.Stop();
        _toastCopyFeedbackActive = false; _activeErrorToastMessage = "";
        GlobalToast.IsOpen = false; GlobalToast.ActionButton = null;
        NavigateToTab("logs");
    }
    private void OnGlobalToastClosed(InfoBar s, InfoBarClosedEventArgs e) {
        _toastSeq++;
        _toastTimer?.Stop(); _toastCopyTimer?.Stop();
        _toastCopyFeedbackActive = false; _activeErrorToastMessage = "";
        GlobalToast.ActionButton = null;
    }
    public void ShowToast(string message, bool isError, bool logError = true) =>
        ShowToast(new ToastNotification(message, isError ? ToastSeverity.Error : ToastSeverity.Success), logError);
    public void ShowToast(string message, bool isError, ToastActionKind action, bool logError = true) =>
        ShowToast(new ToastNotification(message, isError ? ToastSeverity.Error : ToastSeverity.Success, action), logError);
    public void ShowToast(ToastNotification notification, bool logError = true) {
        if (_allowRealDestroy) return;
        var message = notification.Message;
        var isError = notification.Severity == ToastSeverity.Error;
        if (isError && !string.IsNullOrWhiteSpace(message)) {
            lock (_errorToastHistory) if (_errorToastHistory.Count < 32) _errorToastHistory.Add(message);
            if (logError) _ctrl.Core.AppendGuiLog(DartController.FormatGuiErrorMessage(message));
        }
        _toastTimer?.Stop(); _toastCopyTimer?.Stop();
        _toastCopyFeedbackActive = false;
        GlobalToast.IsOpen = false;
        var seq = ++_toastSeq;
        _activeErrorToastMessage = isError ? message : "";
        var en = IsEn(_ctrl.Store.CurrentLanguage);
        GlobalToastCopyIcon.Glyph = "\uE8C8";
        SetText(GlobalToastCopyLabel, en ? "Copy" : "复制");
        GlobalToastActions.Visibility = isError ? Visibility.Visible : Collapsed;
        GlobalToast.Content = isError ? _toastActionsPanel : null;
        GlobalToast.ActionButton = BuildToastActionButton(notification, seq);
        GlobalToast.Severity = notification.Severity switch {
            ToastSeverity.Error => InfoBarSeverity.Error,
            ToastSeverity.Warning => InfoBarSeverity.Warning,
            _ => InfoBarSeverity.Success
        };
        GlobalToast.Title = isError ? (en ? "Runtime Error" : "运行错误") : "";
        GlobalToast.Message = message;
        GlobalToast.IsOpen = true;
        if (notification.Severity == ToastSeverity.Success) {
            RestartOneShotTimer(ref _toastTimer, TimeSpan.FromSeconds(3.4), () => {
                if (!_allowRealDestroy && seq == _toastSeq) {
                    GlobalToast.IsOpen = false;
                    GlobalToast.ActionButton = null;
                }
            });
        }
    }
    private Button? BuildToastActionButton(ToastNotification notification, int seq) {
        if (notification.Action == ToastActionKind.None) return null;
        if (notification.Severity == ToastSeverity.Error && notification.Action is ToastActionKind.CopyError or ToastActionKind.ViewLogs)
            return null;
        var en = IsEn(_ctrl.Store.CurrentLanguage);
        var label = notification.Action switch {
            ToastActionKind.RetryCore => en ? "Retry Core" : "重试启动",
            ToastActionKind.ViewLogs => en ? "View Logs" : "查看日志",
            ToastActionKind.AuthorizeTun => en ? "Authorize TUN" : "授权 TUN",
            ToastActionKind.CopyError => en ? "Copy Error" : "复制错误",
            _ => null
        };
        if (label == null) return null;
        var btn = new Button { Content = label };
        btn.Click += async (_, _) => {
            if (_allowRealDestroy || seq != _toastSeq) return;
            switch (notification.Action) {
                case ToastActionKind.ViewLogs:
                    _toastSeq++;
                    _toastTimer?.Stop(); _toastCopyTimer?.Stop();
                    _toastCopyFeedbackActive = false; _activeErrorToastMessage = "";
                    GlobalToast.IsOpen = false;
                    GlobalToast.ActionButton = null;
                    NavigateToTab("logs");
                    break;
                case ToastActionKind.RetryCore:
                case ToastActionKind.AuthorizeTun:
                    _toastSeq++;
                    _toastTimer?.Stop(); _toastCopyTimer?.Stop();
                    _toastCopyFeedbackActive = false; _activeErrorToastMessage = "";
                    GlobalToast.IsOpen = false;
                    GlobalToast.ActionButton = null;
                    if (!_ctrl.Core.IsRunning) await ToggleCoreWithUiAsync();
                    break;
                case ToastActionKind.CopyError:
                    CopyTextWithToast(notification.Message, _ctrl, "Copied error message.", "已复制错误信息。");
                    break;
            }
        };
        return btn;
    }
    private void ReplayPendingNotifications() {
        var pending = _ctrl.ConsumePendingStartupNotification() ?? _pendingNotification;
        _pendingNotification = null;
        if (pending is { } n) ShowToast(n, logError: false);
    }
    private void ActivateInitialOrRestoreCommon(nint hwnd, int showCmd) {
        W32.ShowWindow(hwnd, showCmd); W32.SetForegroundWindow(hwnd);
        Activate(); ScheduleCaptionButtonHoverReset(hwnd);
    }
    public void ActivateInitial() {
        _isHiddenInTray = false;
        var showCmd = _startMaximized ? W32.SW_SHOWMAXIMIZED : W32.SW_SHOWNORMAL;
        _startMaximized = false;
        ActivateInitialOrRestoreCommon(EnsureHwnd(), showCmd);
        ReplayPendingNotifications();
    }
    public void HideToTray() {
        _isHiddenInTray = true; _isWindowActivated = false;
        (_inSizeMove, _pendingMonitorClampAfterDrag) = (false, false);
        SuspendForegroundUiForBackground(focusRoot: true);
        var h = EnsureHwnd();
        (_wasMaximizedBeforeHide, _wasArrangedBeforeHide) = (h != 0 && W32.IsZoomed(h), h != 0 && W32.TryIsWindowArranged(h));
        _snapBridgeSyncTimer?.Stop(); _sessionReconnectTimer?.Stop();
        ResetCaptionButtonHoverState(h, false);
        W32.ShowWindow(h, W32.SW_HIDE);
    }
    private static void ResetCaptionButtonHoverState(nint hwnd, bool repaintFrame) {
        if (hwnd == 0) return;
        TryIgnore(() => {
            foreach (var (m, w) in (ReadOnlySpan<(uint, nuint)>)[
                (W32.WM_CANCELMODE, 0), (W32.WM_NCMOUSEMOVE, W32.HTNOWHERE), (W32.WM_NCMOUSELEAVE, 0), (W32.WM_MOUSELEAVE, 0)])
                W32.SendMessageW(hwnd, m, w, 0);
            for (nint i = 0, child = 0; i < 32 && (child = W32.FindWindowExW(hwnd, child, null, null)) != 0; i++) {
                W32.PostMessageW(child, W32.WM_NCMOUSELEAVE, 0, 0); W32.PostMessageW(child, W32.WM_MOUSELEAVE, 0, 0);
            }
            if (!repaintFrame) return;
            W32.SetWindowPos(hwnd, 0, 0, 0, 0, 0, SwpFrameChanged); W32.RedrawWindow(hwnd, 0, 0, W32.RDW_FRAME | W32.RDW_INVALIDATE);
        });
    }
    private void ScheduleCaptionButtonHoverReset(nint hwnd) {
        if (hwnd == 0) return;
        ResetCaptionButtonHoverState(hwnd, true);
        _dispatcher.TryEnqueue(DispatcherQueuePriority.Low, () => { if (IsLive) ResetCaptionButtonHoverState(hwnd, true); });
    }
    public void EnterDeepSleep() {
        if (_allowRealDestroy || !_isHiddenInTray || _isDeepSleeping) return;
        _isDeepSleeping = true; SaveWindowBoundsNow();
        StopShellTimers();
        if (ContentFrame.Content is NodesView nv) _savedNodesSubTab = nv.ActiveSubTab;
        SuspendForegroundUiForBackground(focusRoot: false);
        ClearContentFrame(restoreCacheSize: true); AppTitleBar.IsBackButtonEnabled = false;
    }
    public void RestoreAndActivate(string? requestedTab = null) {
        bool wasDeep = _isDeepSleeping || ContentFrame.Content == null, needsReconcile = _pendingDisplayReconcileOnRestore;
        _pendingDisplayReconcileOnRestore = _isDeepSleeping = _isHiddenInTray = _isSessionDisconnectedOrLocked = false;
        var hwnd = EnsureHwnd(); bool wasMax = _wasMaximizedBeforeHide, wasArr = _wasArrangedBeforeHide;
        _wasMaximizedBeforeHide = _wasArrangedBeforeHide = false;
        ApplySafeSystemBackdrop();
        var skipClamp = wasMax || wasArr || W32.IsZoomed(hwnd) || W32.TryIsWindowArranged(hwnd);
        if (!skipClamp) ReconcileRestoredWindowBounds(clampPosition: needsReconcile);
        ActivateInitialOrRestoreCommon(hwnd, W32.IsIconic(hwnd) ? W32.SW_RESTORE : (wasMax ? W32.SW_SHOWMAXIMIZED : W32.SW_SHOW));
        App.CurrentApp.ReevaluateDisplayState(sessionActive: true);
        RawProfileEditorWindow.TryActivateActive();
        if (!string.IsNullOrWhiteSpace(requestedTab) && !AppDialogs.IsDialogOpen) NavigateToTab(requestedTab, isInitial: wasDeep);
        else if (wasDeep) {
            var wantGrp = _activeTab == "nodes" && string.Equals(_savedNodesSubTab, "groups", StringComparison.OrdinalIgnoreCase);
            NavigateToTab(wantGrp ? "groups" : _activeTab, isInitial: true);
        } else { SetActiveViewPolling(true); _ = RefreshShellAndActiveTabAsync(); }
        ScheduleCrossMonitorReflow(!skipClamp, needsReconcile, forcePageRelayout: true);
        _dispatcher.TryEnqueue(() => EnsureXamlBridgeMatchesClientRect(false)); _ = TryShowWhatsNewIfPendingAsync();
        ReplayPendingNotifications();
    }
    private async Task TryShowWhatsNewIfPendingAsync() {
        if (_whatsNewChecked || !IsLive || App.CurrentApp.IsUiSelfTestMode || RootGrid.XamlRoot == null) return;
        _whatsNewChecked = true;
        if (_ctrl.PeekPendingWhatsNew() is not { } entry) return;
        await Task.Delay(350);
        if (IsLive && RootGrid.XamlRoot != null
            && await AppDialogs.ShowWhatsNewAsync(RootGrid.XamlRoot, entry, _ctrl.Store.CurrentLanguage))
            _ctrl.AcknowledgeWhatsNew(entry.Version);
        else _whatsNewChecked = false;
    }

    public void DestroyForShutdown() {
        if (_allowRealDestroy) return;
        (_allowRealDestroy, _isDeepSleeping) = (true, false);
        SaveWindowBoundsNow(); StopShellTimers();
        SuspendForegroundUiForBackground(focusRoot: true);
        if (_highContrastSubscribed) TryIgnore(() => _a11ySettings.HighContrastChanged -= OnHighContrastChanged);
        if (_xamlRootSubscribed && RootGrid.XamlRoot is { } xr) TryIgnore(() => xr.Changed -= OnXamlRootChanged);
        _highContrastSubscribed = _xamlRootSubscribed = false;
        if (_wtsRegistered && _hwnd != 0) {
            _wtsRegistered = false; TryIgnore(() => W32.WTSUnRegisterSessionNotification(_hwnd));
        }
        if (_subclassInstalled && _hwnd != 0) {
            SubclassedWindows.TryRemove(_hwnd, out _); _subclassInstalled = false;
            TryIgnore(() => { unsafe { W32.RemoveWindowSubclass(_hwnd, &NativeWindowSubclassProc, DpiSubclassId); } });
        }
        App.CurrentApp.PowerStateChanged -= OnAppPowerStateChanged;
        _ctrl.StateChanged -= OnControllerStateChanged; _ctrl.TrafficUpdated -= OnControllerTrafficUpdated;
        _ctrl.LogAdded -= OnControllerLogAdded; _ctrl.NotificationRequested -= OnControllerNotificationRequested;
        ClearContentFrame(restoreCacheSize: false); TryIgnore(Close);
    }
    // ==================== DPI, MONITOR REFLOW & WINDOW BOUNDS ====================
    private uint CurrentDpi() => _hwnd != 0 && W32.GetDpiForWindow(_hwnd) is > 0 and var d ? d : 96u;
    private double DpiScale() => CurrentDpi() / 96.0;
    private string WindowBoundsPath => Path.Combine(_ctrl.Store.RootDirectory, "window-bounds.json");
    private static bool TryGetMonitorWorkRect(nint hMon, out W32.RECT work) {
        var mi = new W32.MONITORINFO { cbSize = (uint)Unsafe.SizeOf<W32.MONITORINFO>() };
        if (hMon != 0 && W32.GetMonitorInfoW(hMon, ref mi)) { work = mi.rcWork; return true; }
        work = default; return false;
    }
    private bool IsNormalRestoredState(bool checkPreHide = false) =>
        _hwnd != 0 && !(checkPreHide && (_wasMaximizedBeforeHide || _wasArrangedBeforeHide)) &&
        !W32.IsZoomed(_hwnd) && !W32.IsIconic(_hwnd) && !W32.TryIsWindowArranged(_hwnd) &&
        AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Restored };
    private bool IsCurrentlyMaximized(bool checkPreHide = true) =>
        (checkPreHide && _isHiddenInTray && _wasMaximizedBeforeHide)
        || (_hwnd != 0 && W32.IsZoomed(_hwnd))
        || AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Maximized };
    private bool CanCaptureRestoredOrArrangedBounds(bool checkPreHide = false) =>
        _hwnd != 0
        && !(checkPreHide && _isHiddenInTray && _wasMaximizedBeforeHide)
        && !W32.IsZoomed(_hwnd)
        && !W32.IsIconic(_hwnd)
        && AppWindow.Presenter is not OverlappedPresenter { State: OverlappedPresenterState.Maximized or OverlappedPresenterState.Minimized };
    private void TryCaptureCurrentBoundsSnapshot() {
        if (!CanCaptureRestoredOrArrangedBounds(checkPreHide: true)) return;
        var (pos, sz, dpi) = (AppWindow.Position, AppWindow.Size, (int)CurrentDpi());
        if (sz.Width < 320 || sz.Height < 240 || pos.X <= -30000 || pos.Y <= -30000) return;
        var scale = Max(96, dpi) / 96.0;
        int ew = Max(MinLogicalW, (int)Round(sz.Width / scale)), eh = Max(MinLogicalH, (int)Round(sz.Height / scale));
        _lastPersistableBounds = (pos.X, pos.Y, sz.Width, sz.Height, ew, eh, Max(96, dpi));
    }
    private void ApplySafeSystemBackdrop() =>
        UiKit.TryApplyMicaBackdrop(this, ex => _ctrl.Core.AppendGuiLog($"SystemBackdrop update skipped: {ex.Message}"));
    private bool SyncRasterizationScale(XamlRoot? xamlRoot) {
        if (xamlRoot == null || Abs(xamlRoot.RasterizationScale - _lastRasterizationScale) <= 0.005) return false;
        _lastRasterizationScale = xamlRoot.RasterizationScale; return true;
    }

    [System.Runtime.InteropServices.UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static unsafe nint NativeWindowSubclassProc(nint hWnd, uint uMsg, nuint wParam, nint lParam, nuint uId, nuint refData) {
        if (uMsg == W32.WM_NCDESTROY) {
            if (SubclassedWindows.TryRemove(hWnd, out var closing)) {
                closing._subclassInstalled = false;
                if (closing._wtsRegistered) {
                    closing._wtsRegistered = false; W32.WTSUnRegisterSessionNotification(hWnd);
                }
            }
            W32.RemoveWindowSubclass(hWnd, &NativeWindowSubclassProc, uId);
            return W32.DefSubclassProc(hWnd, uMsg, wParam, lParam);
        }
        return SubclassedWindows.TryGetValue(hWnd, out var win)
            ? win.OnWindowSubclassProc(hWnd, uMsg, wParam, lParam, uId, refData) : W32.DefSubclassProc(hWnd, uMsg, wParam, lParam);
    }

    private void ConfigureAppWindow() => TryIgnore(() => {
        _hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        if (_hwnd != 0 && !_subclassInstalled) {
            SubclassedWindows[_hwnd] = this;
            unsafe { _subclassInstalled = W32.SetWindowSubclass(_hwnd, &NativeWindowSubclassProc, DpiSubclassId, 0); }
            if (!_subclassInstalled) SubclassedWindows.TryRemove(_hwnd, out _);
        }
        if (_hwnd != 0 && !_wtsRegistered)
            _wtsRegistered = W32.WTSRegisterSessionNotification(_hwnd, W32.NOTIFY_FOR_THIS_SESSION);
        AppWindow.Title = AppConstants.AppName;
        UiKit.TryApplyWindowIcon(AppWindow);
        if (!_ctrl.IsCustomDataDirectory && TryLoadWindowBounds(out var sx, out var sy, out var sLw, out var sLh, out var sMax) &&
            DisplayArea.GetFromRect(new(sx, sy, 100, 100), DisplayAreaFallback.Primary) is { } nearest) {
            _startMaximized = sMax;
            var work = nearest.WorkArea;
            var mr = new W32.RECT { Left = work.X, Top = work.Y, Right = work.X + work.Width, Bottom = work.Y + work.Height };
            var hMon = W32.MonitorFromRect(ref mr, W32.MONITOR_DEFAULTTONEAREST);
            var s = hMon != 0 && W32.GetDpiForMonitor(hMon, W32.MDT_EFFECTIVE_DPI, out var dx, out _) == 0 && dx > 0
                ? dx / 96.0 : DpiScale();
            W32.GetInvisibleFrameMargins(_hwnd, out var bL, out var bT, out var bR, out var bB);
            (_lastRestoredLogicalW, _lastRestoredLogicalH) = (Max(MinLogicalW, sLw), Max(MinLogicalH, sLh));
            AppWindow.MoveAndResize(ComputeClampedOuterRect(work, bL, bT, bR, bB, sx, sy, ScalePx(sLw, s), ScalePx(sLh, s),
                ScalePx(MinLogicalW, s), ScalePx(MinLogicalH, s)));
        } else {
            var s = DpiScale(); int tw = ScalePx(DefaultLogicalW, s), th = ScalePx(DefaultLogicalH, s);
            if (ActiveDisplayArea() is { } da) {
                var w = da.WorkArea; var pad = ScalePx(48, s);
                tw = Min(tw, Max(Min(ScalePx(MinLogicalW, s), w.Width), w.Width - pad));
                th = Min(th, Max(Min(ScalePx(MinLogicalH, s), w.Height), w.Height - pad));
                AppWindow.MoveAndResize(new(w.X + Max(0, (w.Width - tw) / 2), w.Y + Max(0, (w.Height - th) / 2), tw, th));
            } else AppWindow.Resize(new(tw, th));
        }
        _lastWindowDpi = CurrentDpi();
        if (AppWindow.Size is { Width: > 0, Height: > 0 } sz)
            (_lastRestoredLogicalW, _lastRestoredLogicalH) =
                (Max(MinLogicalW, sz.Width / (_lastWindowDpi / 96.0)), Max(MinLogicalH, sz.Height / (_lastWindowDpi / 96.0)));
        if (ActiveDisplayArea() is { } area) (_lastDisplayId, _lastWorkArea) = (area.DisplayId.Value, area.WorkArea);
        TryCaptureCurrentBoundsSnapshot();
        AppWindow.Changed += OnAppWindowChanged;
        AppWindow.Closing += (_, e) => {
            SaveWindowBoundsNow(); if (_allowRealDestroy) return;
            e.Cancel = true;
            _dispatcher.TryEnqueue(() => { if (IsLive) _onCloseToTrayRequested(); });
        };
    });

    private nint OnWindowSubclassProc(nint hWnd, uint uMsg, nuint wParam, nint lParam, nuint uIdSubclass, nuint dwRefData) {
        nint Def() => W32.DefSubclassProc(hWnd, uMsg, wParam, lParam);
        try {
            switch (uMsg) {
                case W32.WM_GETMINMAXINFO when lParam != 0:
                    var resMmi = Def();
                    unsafe {
                        var mmi = (W32.MINMAXINFO*)lParam;
                        var s = (_pendingDpi > 0 ? _pendingDpi : Max(96u, W32.GetDpiForWindow(hWnd))) / 96.0;
                        int minW = ScalePx(MinLogicalW, s), minH = ScalePx(MinLogicalH, s); var work = _pendingMonitorWork;
                        var hMon = W32.MonitorFromWindow(hWnd, W32.MONITOR_DEFAULTTONEAREST);
                        if (_hasPendingMonitorWork || TryGetMonitorWorkRect(hMon, out work))
                            (minW, minH) = (Min(minW, Max(320, work.Right - work.Left)), Min(minH, Max(240, work.Bottom - work.Top)));
                        (mmi->ptMinTrackSize.X, mmi->ptMinTrackSize.Y) = (minW, minH);
                    }
                    return resMmi;
                case W32.WM_QUERYENDSESSION: return 1;
                case W32.WM_ENDSESSION:
                    if (wParam != 0) { SaveWindowBoundsNow(); _ctrl.EmergencySessionEnd(isCrash: false); }
                    return 0;
                case W32.WM_ENTERSIZEMOVE: _inSizeMove = true; break;
                case W32.WM_EXITSIZEMOVE:
                    var clamp = _pendingMonitorClampAfterDrag; (_inSizeMove, _pendingMonitorClampAfterDrag) = (false, false);
                    var resExit = Def();
                    _dispatcher.TryEnqueue(() => FinishExitSizeMove(clamp)); return resExit;
                case W32.WM_CANCELMODE:
                case W32.WM_CAPTURECHANGED:
                    (_inSizeMove, _pendingMonitorClampAfterDrag) = (false, false); break;
                case W32.WM_WTSSESSION_CHANGE:
                    if (wParam is W32.WTS_REMOTE_DISCONNECT or W32.WTS_CONSOLE_DISCONNECT or W32.WTS_SESSION_LOCK) {
                        _isSessionDisconnectedOrLocked = true; _pendingSessionReflowOnReconnect = true;
                        (_inSizeMove, _pendingMonitorClampAfterDrag) = (false, false);
                        _dispatcher.TryEnqueue(() => {
                            _reflowTimer?.Stop(); _snapBridgeSyncTimer?.Stop();
                            _boundsSaveTimer?.Stop(); _sessionReconnectTimer?.Stop();
                            App.CurrentApp.ReevaluateDisplayState(sessionActive: false);
                        });
                    } else if (wParam is W32.WTS_REMOTE_CONNECT or W32.WTS_CONSOLE_CONNECT or W32.WTS_SESSION_UNLOCK) {
                        _isSessionDisconnectedOrLocked = false;
                        (_inSizeMove, _pendingMonitorClampAfterDrag) = (false, false);
                        _dispatcher.TryEnqueue(HandleSessionReconnectOrUnlock);
                    }
                    break;
                case W32.WM_DISPLAYCHANGE:
                case W32.WM_SETTINGCHANGE when wParam == W32.SPI_SETWORKAREA:
                    var resDisp = Def();
                    if (_isSessionDisconnectedOrLocked) _pendingSessionReflowOnReconnect = true;
                    else if (_isHiddenInTray) _pendingDisplayReconcileOnRestore = true;
                    else _dispatcher.TryEnqueue(() => {
                        if (uMsg == W32.WM_DISPLAYCHANGE) App.CurrentApp.ReevaluateDisplayState(sessionActive: false);
                        ScheduleCrossMonitorReflow(true, true, true);
                    });
                    return resDisp;
                case W32.WM_DPICHANGED when lParam != 0:
                    if (_isSessionDisconnectedOrLocked) { _pendingSessionReflowOnReconnect = true; break; }
                    var newDpi = (uint)(wParam & 0xFFFF); W32.RECT sug;
                    unsafe { sug = *(W32.RECT*)lParam; }
                    var hasW = TryGetMonitorWorkRect(W32.MonitorFromRect(ref sug, W32.MONITOR_DEFAULTTONEAREST), out var tw);
                    (_pendingDpi, _pendingMonitorWork, _hasPendingMonitorWork) = (newDpi, tw, hasW);
                    try {
                        var resDpi = Def(); RectInt32? fb = hasW ? new(tw.Left, tw.Top, tw.Right - tw.Left, tw.Bottom - tw.Top) : null;
                        _dispatcher.TryEnqueue(() => ReconcileAfterDpiChanged(newDpi, fb)); return resDpi;
                    } finally { (_pendingDpi, _hasPendingMonitorWork) = (0, false); }
            }
        } catch { }
        return Def();
    }

    private void HandleSessionReconnectOrUnlock() {
        if (_allowRealDestroy) return;
        ApplySafeSystemBackdrop(); App.CurrentApp.ReevaluateDisplayState(sessionActive: true);
        if (_isHiddenInTray) {
            if (_pendingSessionReflowOnReconnect) _pendingDisplayReconcileOnRestore = true;
            return;
        }
        RestartOneShotTimer(ref _sessionReconnectTimer, TimeSpan.FromMilliseconds(250), () => {
            if (!IsLive || _isSessionDisconnectedOrLocked) return;
            _pendingSessionReflowOnReconnect = false;
            ApplySafeSystemBackdrop(); App.CurrentApp.ReevaluateDisplayState(sessionActive: true);
            if (_hwnd != 0 && !W32.IsIconic(_hwnd)) {
                TryIgnore(() => {
                    W32.SetWindowPos(_hwnd, 0, 0, 0, 0, 0, SwpFrameChanged);
                    W32.RedrawWindow(_hwnd, 0, 0, W32.RDW_FRAME | W32.RDW_INVALIDATE);
                });
            }
            if (!_inSizeMove) ReconcileRestoredWindowBounds(clampPosition: true);
            ApplyFullLayoutReflow(forcePageRelayout: true);
            _ = RefreshShellAndActiveTabAsync(forceImmediate: true);
        });
    }
    private void FinishExitSizeMove(bool clamp) { ScheduleCrossMonitorReflow(clamp, false, clamp); EnsureXamlBridgeMatchesClientRect(false); }
    private void ReconcileAfterDpiChanged(uint newDpi, RectInt32? fallbackWork) {
        if (_allowRealDestroy || _hwnd == 0) return;
        if (_isSessionDisconnectedOrLocked) { _pendingSessionReflowOnReconnect = true; return; }
        TryIgnore(() => {
            var eff = W32.GetDpiForWindow(_hwnd); _lastWindowDpi = eff > 0 ? eff : (newDpi > 0 ? newDpi : 96u);
            if (!IsHiddenInTray) ReconcileRestoredWindowBounds(!_inSizeMove, fallbackWork, useLogicalDpiSize: true);
        });
        if (!_inSizeMove) _pendingClampReflow = true;
        ScheduleCrossMonitorReflow(false, false, forcePageRelayout: true, resyncBridge: true);
    }
    private void OnXamlRootChanged(XamlRoot sender, XamlRootChangedEventArgs args) {
        if (_isSessionDisconnectedOrLocked) { _pendingSessionReflowOnReconnect = true; return; }
        if (SyncRasterizationScale(sender)) ScheduleCrossMonitorReflow(!_inSizeMove, !_inSizeMove, true, true);
        else { ApplyResponsiveShellMetrics(sender.Size.Width, sender.Size.Height); NotifyActivePageViewport(); }
    }
    private void ScheduleCrossMonitorReflow(bool clampWork, bool clampPos, bool forcePageRelayout, bool resyncBridge = false) {
        if (!IsLive || _isSessionDisconnectedOrLocked) {
            if (_isSessionDisconnectedOrLocked) _pendingSessionReflowOnReconnect = true;
            return;
        }
        if (resyncBridge) _needsBridgeSizeResync = true;
        if (clampWork && !_inSizeMove) ReconcileRestoredWindowBounds(clampPos);
        ApplyFullLayoutReflow(forcePageRelayout);
        (_pendingForceReflow, _pendingClampReflow) = (_pendingForceReflow || forcePageRelayout, _pendingClampReflow || clampWork);
        RestartOneShotTimer(ref _reflowTimer, TimeSpan.FromMilliseconds(120), () => {
            bool doForce = _pendingForceReflow, doClamp = _pendingClampReflow, doResync = _needsBridgeSizeResync;
            _pendingForceReflow = _pendingClampReflow = _needsBridgeSizeResync = false;
            if (!IsLive || _isSessionDisconnectedOrLocked) return;
            if (doClamp && !_inSizeMove) ReconcileRestoredWindowBounds(false);
            if (doResync && !_inSizeMove) EnsureXamlBridgeMatchesClientRect(forceResync: true);
            else ApplyFullLayoutReflow(doForce);
        });
    }

    private void EnsureXamlBridgeMatchesClientRect(bool forceResync) {
        if (!IsLive || _isSessionDisconnectedOrLocked || _hwnd == 0 || W32.IsIconic(_hwnd)) return;
        try {
            if (!W32.GetClientRect(_hwnd, out var cr) || cr.Right <= 0 || cr.Bottom <= 0) return;
            var s = RootGrid.XamlRoot?.RasterizationScale is > 0 ? RootGrid.XamlRoot.RasterizationScale : DpiScale();
            var bridge = W32.FindWindowExW(_hwnd, 0, "Microsoft.UI.Content.DesktopChildSiteBridge", null);
            var brOff = bridge != 0 && W32.GetClientRect(bridge, out var br)
                && (Abs(br.Right - cr.Right) > 2 || Abs(br.Bottom - cr.Bottom) > 2);
            if (!forceResync && !brOff && Abs(RootGrid.ActualWidth * s - cr.Right) <= 2.5
                && Abs(RootGrid.ActualHeight * s - cr.Bottom) <= 2.5) return;
            W32.SetWindowPos(_hwnd, 0, 0, 0, 0, 0, SwpFrameChanged);
            W32.RedrawWindow(_hwnd, 0, 0, W32.RDW_FRAME | W32.RDW_INVALIDATE);
            ApplyFullLayoutReflow(forcePageRelayout: true);
        } catch (Exception ex) { _ctrl.Core.AppendGuiLog($"Window layout resync error: {ex.Message}"); }
    }
    private void ApplyFullLayoutReflow(bool forcePageRelayout) {
        if (!IsLive || _isSessionDisconnectedOrLocked) return;
        try {
            SyncRasterizationScale(RootGrid.XamlRoot);
            double lw = RootGrid.ActualWidth > 0 ? RootGrid.ActualWidth : (RootGrid.XamlRoot?.Size.Width ?? 0),
                lh = RootGrid.ActualHeight > 0 ? RootGrid.ActualHeight : (RootGrid.XamlRoot?.Size.Height ?? 0);
            if (lw <= 0 && _hwnd != 0) { var s = DpiScale(); (lw, lh) = (AppWindow.Size.Width / s, AppWindow.Size.Height / s); }
            ApplyResponsiveShellMetrics(lw, lh, force: forcePageRelayout);
            if (lw >= MainNav.ExpandedModeThresholdWidth && !_userManuallyCollapsedPane) {
                if (!MainNav.IsPaneOpen) MainNav.IsPaneOpen = true;
                MainNav.InvalidateMeasure(); MainNav.InvalidateArrange();
                SyncPaneCompactVisuals(false);
            }
            foreach (FrameworkElement el in (FrameworkElement[])[AppTitleBar, WorkspaceScroll, ContentFrame, RootGrid])
                el.InvalidateMeasure();
            RootGrid.UpdateLayout(); NotifyActivePageViewport(forceRelayout: forcePageRelayout);
        } catch (Exception ex) { _ctrl.Core.AppendGuiLog($"Layout reflow error: {ex.Message}"); }
    }
    private void ReconcileRestoredWindowBounds(bool clampPosition, RectInt32? fallbackWork = null, bool useLogicalDpiSize = false) {
        if (_allowRealDestroy || !IsNormalRestoredState()) return;
        TryIgnore(() => {
            var work = ActiveDisplayArea()?.WorkArea ?? fallbackWork ?? default;
            if (work.Width <= 0 || work.Height <= 0) return;
            var (pos, sz, curDpi) = (AppWindow.Position, AppWindow.Size, CurrentDpi());
            int targetW = sz.Width, targetH = sz.Height;
            if (useLogicalDpiSize || (_lastWindowDpi > 0 && curDpi != _lastWindowDpi)) {
                var scale = curDpi / 96.0; _lastWindowDpi = curDpi;
                if (ScalePx(_lastRestoredLogicalW, scale) is > 0 and var dw) targetW = dw;
                if (ScalePx(_lastRestoredLogicalH, scale) is > 0 and var dh) targetH = dh;
            }
            W32.GetInvisibleFrameMargins(_hwnd, out var bL, out var bT, out var bR, out var bB);
            int maxW = work.Width + bL + bR, maxH = work.Height + bT + bB;
            int cw = Clamp(targetW, Min(1, maxW), maxW), ch = Clamp(targetH, Min(1, maxH), maxH);
            int visL = pos.X + bL, visT = pos.Y + bT, visW = Max(1, cw - bL - bR);
            var offScr = visL + visW <= work.X + 80 || visL >= work.X + work.Width - 80
                || visT < work.Y || visT >= work.Y + work.Height - 60;
            var doClamp = !_inSizeMove && (clampPosition || (!useLogicalDpiSize && (offScr || cw != sz.Width || ch != sz.Height)));
            RectInt32 target = doClamp ? ComputeClampedOuterRect(work, bL, bT, bR, bB, pos.X, pos.Y, cw, ch, 1, 1)
                : new(pos.X, pos.Y, cw, ch);
            if (_inSizeMove) _pendingMonitorClampAfterDrag = true;
            if (Abs(target.Width - sz.Width) <= 2 && Abs(target.Height - sz.Height) <= 2
                && (_inSizeMove || (Abs(target.X - pos.X) <= 2 && Abs(target.Y - pos.Y) <= 2))) return;
            _isApplyingDpiResize = true;
            try { AppWindow.MoveAndResize(target); } finally { _isApplyingDpiResize = false; }
        });
    }
    private static RectInt32 ComputeClampedOuterRect(
        RectInt32 work, int bL, int bT, int bR, int bB, int x, int y, int width, int height, int minW, int minH) {
        int maxW = work.Width + bL + bR, maxH = work.Height + bT + bB, minX = work.X - bL, minY = work.Y - bT;
        int cw = Clamp(width, Min(minW, maxW), maxW), ch = Clamp(height, Min(minH, maxH), maxH);
        return new(Clamp(x, minX, Max(minX, work.X + work.Width + bR - cw)),
            Clamp(y, minY, Max(minY, work.Y + work.Height + bB - ch)), cw, ch);
    }
    private void OnAppWindowChanged(AppWindow sender, AppWindowChangedEventArgs args) {
        if (!IsLive || (!args.DidSizeChange && !args.DidPositionChange && !args.DidPresenterChange)) return;
        if (_isSessionDisconnectedOrLocked) { _pendingSessionReflowOnReconnect = true; return; }
        var curDpi = CurrentDpi(); var dpiChanged = curDpi != _lastWindowDpi;
        TryIgnore(() => {
            if (DisplayArea.GetFromWindowId(sender.Id, DisplayAreaFallback.Primary) is not { } area) return;
            bool dispCh = area.DisplayId.Value != _lastDisplayId,
                workCh = area.WorkArea.Width != _lastWorkArea.Width || area.WorkArea.Height != _lastWorkArea.Height;
            if (!dispCh && !workCh && !dpiChanged) return;
            (_lastDisplayId, _lastWorkArea) = (area.DisplayId.Value, area.WorkArea);
            if (_inSizeMove) _pendingMonitorClampAfterDrag = true;
            ScheduleCrossMonitorReflow(!_inSizeMove, !_inSizeMove && (dispCh || dpiChanged), true, dpiChanged);
        });
        if (args.DidSizeChange)
            RestartOneShotTimer(ref _snapBridgeSyncTimer, TimeSpan.FromMilliseconds(60), () => {
                if (IsLive && !_inSizeMove) { EnsureXamlBridgeMatchesClientRect(false); NotifyActivePageViewport(); }
            });
        if (!_isApplyingDpiResize && !dpiChanged && args.DidSizeChange && IsNormalRestoredState()
            && sender.Size.Width >= 320 && sender.Size.Height >= 240) {
            var s = curDpi / 96.0;
            (_lastRestoredLogicalW, _lastRestoredLogicalH) =
                (Max(MinLogicalW, sender.Size.Width / s), Max(MinLogicalH, sender.Size.Height / s));
        }
        TryCaptureCurrentBoundsSnapshot();
        if (!_ctrl.IsCustomDataDirectory && (_hwnd == 0 || !W32.IsIconic(_hwnd)))
            RestartOneShotTimer(ref _boundsSaveTimer, TimeSpan.FromMilliseconds(500), SaveWindowBoundsNow);
    }

    internal static string FormatWindowBoundsJson(int x, int y, int w, int h, int ew, int eh, int dpi, bool maximized) =>
        $"{{\"x\":{x},\"y\":{y},\"w\":{w},\"h\":{h},\"ew\":{ew},\"eh\":{eh},\"dpi\":{dpi},\"max\":{(maximized ? "true" : "false")}}}";
    internal static bool TryParseWindowBoundsJson(
        string json, out int x, out int y, out int logicalW, out int logicalH, out bool maximized) {
        (x, y, logicalW, logicalH, maximized) = (0, 0, 0, 0, false);
        try {
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            var r = doc.RootElement;
            if (!r.TryGetProperty("x", out var px) || !r.TryGetProperty("y", out var py)) return false;
            (x, y) = (px.GetInt32(), py.GetInt32());
            if (x <= -30000 || y <= -30000) return false;
            if (r.TryGetProperty("max", out var pMax)
                && pMax.ValueKind is System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False)
                maximized = pMax.GetBoolean();
            int rawLw = 0, rawLh = 0;
            if (r.TryGetProperty("ew", out var p1) && r.TryGetProperty("eh", out var p2))
                (rawLw, rawLh) = (p1.GetInt32(), p2.GetInt32());
            else if (r.TryGetProperty("w", out var pw) && r.TryGetProperty("h", out var ph)) {
                var s = (r.TryGetProperty("dpi", out var pdpi) && pdpi.GetInt32() > 0 ? pdpi.GetInt32() : 96) / 96.0;
                (rawLw, rawLh) = ((int)Round(pw.GetInt32() / s), (int)Round(ph.GetInt32() / s));
            }
            if (rawLw < 320 || rawLh < 240) return false;
            (logicalW, logicalH) = (Max(MinLogicalW, rawLw), Max(MinLogicalH, rawLh));
            return true;
        } catch { return false; }
    }
    private bool TryLoadWindowBounds(out int x, out int y, out int logicalW, out int logicalH, out bool maximized) {
        (x, y, logicalW, logicalH, maximized) = (0, 0, 0, 0, false);
        try {
            return File.Exists(WindowBoundsPath)
                && TryParseWindowBoundsJson(File.ReadAllText(WindowBoundsPath), out x, out y, out logicalW, out logicalH, out maximized);
        } catch { return false; }
    }
    private void SaveWindowBoundsNow() {
        if (_ctrl.IsCustomDataDirectory || _isSessionDisconnectedOrLocked) return;
        TryIgnore(() => {
            TryCaptureCurrentBoundsSnapshot();
            if (_lastPersistableBounds is not { } b) return;
            FileUtils.WriteTextAtomic(WindowBoundsPath,
                FormatWindowBoundsJson(b.X, b.Y, b.W, b.H, b.Ew, b.Eh, b.Dpi, IsCurrentlyMaximized(checkPreHide: true)));
        });
    }
}
