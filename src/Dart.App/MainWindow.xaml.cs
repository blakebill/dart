using Dart.App.Helpers;
using Dart.App.Views;
using Dart.Core.Models;
using Dart.Core.Runtime;
using Dart.Core.SystemIntegration;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.Graphics;
using Windows.UI.ViewManagement;
using VirtualKey = Windows.System.VirtualKey;
using VirtualKeyModifiers = Windows.System.VirtualKeyModifiers;

namespace Dart.App;

public sealed partial class MainWindow : Window
{
    private const int MinLogicalWidth = 500;
    private const int MinLogicalHeight = 420;
    private const int DefaultLogicalWidth = 1180;
    private const int DefaultLogicalHeight = 760;
    private const nuint DpiSubclassId = 0xDA27_0001;

    private readonly record struct TabSpec(string Key, Type PageType, string NavZh, string NavEn, string HeaderZh, string HeaderEn);

    private static readonly TabSpec[] Tabs =
    [
        new("dashboard", typeof(DashboardView), "控制台", "Home", "控制台", "Home"),
        new("nodes", typeof(NodesView), "代理与策略", "Proxies & Groups", "代理与策略", "Proxies & Groups"),
        new("subs", typeof(ProfilesView), "节点管理", "Node Management", "节点管理", "Node Management"),
        new("rules", typeof(RulesView), "分流规则", "Routing Rules", "分流规则", "Routing Rules"),
        new("conns", typeof(ConnectionsView), "实时连接", "Connections", "实时连接", "Connections"),
        new("dns", typeof(DnsView), "DNS 记录", "DNS", "DNS 记录", "DNS Records"),
        new("logs", typeof(LogsView), "运行日志", "Logs", "运行日志", "Logs"),
        new("tools", typeof(ToolsView), "诊断工具", "Toolbox", "诊断工具", "Toolbox"),
        new("settings", typeof(SettingsView), "设置", "Settings", "设置", "Settings")
    ];

    private static int FindTabIndex(string? key)
    {
        if (string.IsNullOrWhiteSpace(key)) return -1;
        for (var i = 0; i < Tabs.Length; i++)
        {
            if (string.Equals(Tabs[i].Key, key, StringComparison.OrdinalIgnoreCase))
                return i;
        }
        return -1;
    }

    private readonly DartController _ctrl;
    private readonly Action _onCloseToTrayRequested;
    private readonly AccessibilitySettings _a11ySettings = new();
    private readonly DispatcherQueue _dispatcher;
    private nint _hwnd;
    private uint _pendingDpi;
    private uint _lastWindowDpi;
    private double _lastRestoredLogicalW = DefaultLogicalWidth;
    private double _lastRestoredLogicalH = DefaultLogicalHeight;
    private bool _isApplyingDpiResize;
    private bool _userManuallyCollapsedPane;
    private Win32Native.RECT _pendingMonitorWork;
    private bool _hasPendingMonitorWork;
    private bool _inSizeMove;
    private bool _pendingMonitorClampAfterDrag;
    private bool _pendingDisplayReconcileOnRestore;
    private double _lastRasterizationScale = 1.0;
    private ulong _lastDisplayId;
    private RectInt32 _lastWorkArea;
    private bool _xamlRootSubscribed;
    private bool _subclassInstalled;

    private readonly NavigationViewItem[] _navItems;

    private DispatcherQueueTimer? _toastTimer;
    private DispatcherQueueTimer? _logCoalesceTimer;
    private DispatcherQueueTimer? _boundsSaveTimer;
    private DispatcherQueueTimer? _reflowTimer;
    private DispatcherQueueTimer? _snapBridgeSyncTimer;
    private bool _pendingForceReflow;
    private bool _pendingClampReflow;
    private bool _needsBridgeSizeResync;
    private MenuFlyout? _headerProfileFlyout;
    private MenuFlyout? _compactProfileFlyout;
    private MenuFlyout? _themeFlyout;
    private RadioMenuFlyoutItem? _themeMenuSystem;
    private RadioMenuFlyoutItem? _themeMenuLight;
    private RadioMenuFlyoutItem? _themeMenuDark;
    private string _activeProfileLabel = "";
    private int _logCoalescePending;
    private bool _suppressNavEvent;
    private string _activeTab = "dashboard";
    private string? _savedNodesSubTab;
    private bool _highContrastSubscribed;
    private string? _lastLabelsLang;
    private string? _lastLabelsTab;
    private double _lastAppliedGutter = -1;
    private bool? _lastShortWindow;
    private bool _sidebarCollapsed;
    private volatile bool _allowRealDestroy;
    private volatile bool _isHiddenInTray;
    private bool _wasMaximizedBeforeHide;
    private bool _wasArrangedBeforeHide;
    private bool _isDeepSleeping;
    private bool _isPowerTransitioning;
    private bool _whatsNewChecked;
    private int _refreshVersion;
    private long _lastNavTick;
    private double _lastWorkspaceScrollWidth;
    private readonly List<string> _errorToastHistory = [];
    internal WeakReference<NodesView>? CachedNodesViewRef;
    internal TrafficSample? LastTrafficSample { get; set; }

    public bool IsHiddenInTray => _isHiddenInTray;
    internal string ActiveTabKey => _activeTab;
    internal IShellPage? CurrentShellPage => ContentFrame.Content as IShellPage;
    internal List<string> SnapshotErrorToasts()
    {
        lock (_errorToastHistory) return [.. _errorToastHistory];
    }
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

    public MainWindow(DartController ctrl, Action onCloseToTrayRequested, string? initialTab = null)
    {
        _ctrl = ctrl;
        _onCloseToTrayRequested = onCloseToTrayRequested;
        _dispatcher = DispatcherQueue;
        App.CurrentApp.RegisterActiveMainWindow(this);
        InitializeComponent();

        // Official TitleBar registration (PDF pp. 2795 & 3641)
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        AppTitleBar.Subtitle = $"v{AppConstants.AppVersion}";

        // Ctrl+1..Ctrl+8 primary tab shortcuts & Ctrl+, for Settings
        for (var i = 0; i < 8; i++)
        {
            var navAcc = new KeyboardAccelerator { Key = VirtualKey.Number1 + i, Modifiers = VirtualKeyModifiers.Control };
            navAcc.Invoked += OnNavDigitAcceleratorInvoked;
            RootGrid.KeyboardAccelerators.Add(navAcc);
        }
        var settingsAccel = new KeyboardAccelerator { Key = (VirtualKey)188, Modifiers = VirtualKeyModifiers.Control }; // OEM_COMMA
        settingsAccel.Invoked += (_, e) => { e.Handled = true; NavigateToTab("settings"); };
        RootGrid.KeyboardAccelerators.Add(settingsAccel);

        RootGrid.ActualThemeChanged += (_, _) =>
        {
            UpdateEffectiveThemePalette();
            _ = RefreshShellAndActiveTabAsync(forceImmediate: true);
        };
        RootGrid.Loaded += (_, _) =>
        {
            if (!_xamlRootSubscribed && RootGrid.XamlRoot != null)
            {
                _xamlRootSubscribed = true;
                _lastRasterizationScale = RootGrid.XamlRoot.RasterizationScale;
                RootGrid.XamlRoot.Changed += OnXamlRootChanged;
            }
            UpdateEffectiveThemePalette();
            ApplyResponsiveShellMetrics(RootGrid.ActualWidth, RootGrid.ActualHeight);
            NotifyActivePageViewport();
            _ = Task.Run(() =>
            {
                try
                {
                    var nodes = _ctrl.GetCachedDisplayNodes();
                    _ = Dart.Core.Parsers.NodeRegionDetector.SummarizeRegions(nodes, _ctrl.Store.CurrentLanguage);
                }
                catch { }
            });
            _ = TryShowWhatsNewIfPendingAsync();
        };

        App.CurrentApp.PowerStateChanged += OnAppPowerStateChanged;
        try
        {
            _a11ySettings.HighContrastChanged += OnHighContrastChanged;
            _highContrastSubscribed = true;
        }
        catch { }

        ConfigureAppWindow();
        EnsureThemeFlyout();
        ApplyConfiguredTheme();

        _navItems =
        [
            NavDashboard, NavNodes, NavSubs, NavRules,
            NavConns, NavDns, NavLogs, NavTools, NavSettings
        ];

        ApplyStaticLabels(_ctrl.Store.CurrentLanguage);
        UiKit.AttachHoverSpringScale(PowerBtn, 1.06f);

        _ctrl.StateChanged += OnControllerStateChanged;
        _ctrl.TrafficUpdated += OnControllerTrafficUpdated;
        _ctrl.LogAdded += OnControllerLogAdded;
        _ctrl.ToastRequested += OnControllerToastRequested;

        NavigateToTab(string.IsNullOrWhiteSpace(initialTab) ? "dashboard" : initialTab, isInitial: true);
    }
}
