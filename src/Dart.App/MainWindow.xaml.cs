using System.Runtime.InteropServices;
using System.Text.Json;
using Dart.App.Dialogs;
using Dart.App.Helpers;
using Dart.App.Views;
using Dart.Core.Localization;
using Dart.Core.Models;
using Dart.Core.Runtime;
using Dart.Core.Storage;
using Dart.Core.SystemIntegration;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Navigation;
using Windows.Graphics;
using Windows.UI.Core;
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

    private readonly Dictionary<string, NavigationViewItem> _navMap;
    private static readonly Dictionary<string, Type> TabToPageType = new(StringComparer.OrdinalIgnoreCase)
    {
        ["dashboard"] = typeof(DashboardView),
        ["nodes"] = typeof(NodesView),
        ["subs"] = typeof(ProfilesView),
        ["rules"] = typeof(RulesView),
        ["conns"] = typeof(ConnectionsView),
        ["dns"] = typeof(DnsView),
        ["logs"] = typeof(LogsView),
        ["tools"] = typeof(ToolsView),
        ["settings"] = typeof(SettingsView)
    };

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
    private bool _suppressNextPageAnimation;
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
    private readonly List<string> _errorToastHistory = [];

    public bool IsHiddenInTray => _isHiddenInTray;
    private IShellPage? ActiveShellPage => ContentFrame.Content as IShellPage;

    internal string ActiveTabKey => _activeTab;
    internal IShellPage? CurrentShellPage => ActiveShellPage;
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

        // Ctrl+, (Comma) shortcut to open Settings
        var settingsAccel = new KeyboardAccelerator
        {
            Key = (VirtualKey)188, // OEM_COMMA
            Modifiers = VirtualKeyModifiers.Control
        };
        settingsAccel.Invoked += (_, e) =>
        {
            e.Handled = true;
            NavigateToTab("settings");
        };
        RootGrid.KeyboardAccelerators.Add(settingsAccel);

        RootGrid.ActualThemeChanged += (_, _) =>
        {
            UpdateEffectiveThemePalette();
            _ = RefreshShellAndActiveTabAsync();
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

        _navMap = new Dictionary<string, NavigationViewItem>(StringComparer.OrdinalIgnoreCase)
        {
            ["dashboard"] = NavDashboard,
            ["nodes"] = NavNodes,
            ["subs"] = NavSubs,
            ["rules"] = NavRules,
            ["conns"] = NavConns,
            ["dns"] = NavDns,
            ["logs"] = NavLogs,
            ["tools"] = NavTools,
            ["settings"] = NavSettings
        };

        ApplyStaticLabels(_ctrl.Store.GetSettings().Language);

        _ctrl.StateChanged += OnControllerStateChanged;
        _ctrl.TrafficUpdated += OnControllerTrafficUpdated;
        _ctrl.LogAdded += OnControllerLogAdded;
        _ctrl.ToastRequested += OnControllerToastRequested;

        NavigateToTab(string.IsNullOrWhiteSpace(initialTab) ? "dashboard" : initialTab, isInitial: true);
    }
}
