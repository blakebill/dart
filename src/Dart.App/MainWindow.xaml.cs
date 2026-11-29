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
    private const int MinLogicalWidth = 640;
    private const int MinLogicalHeight = 480;
    private const int DefaultLogicalWidth = 1180;
    private const int DefaultLogicalHeight = 760;
    private const nuint DpiSubclassId = 0xDA27_0001;

    private readonly DartController _ctrl;
    private readonly Action _onCloseToTrayRequested;
    private readonly AccessibilitySettings _a11ySettings = new();
    private readonly Win32Native.SubclassProcDelegate _wndSubclassDelegate;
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
        ["logs"] = typeof(LogsView),
        ["tools"] = typeof(ToolsView),
        ["settings"] = typeof(SettingsView)
    };

    private DispatcherQueueTimer? _toastTimer;
    private DispatcherQueueTimer? _logCoalesceTimer;
    private DispatcherQueueTimer? _boundsSaveTimer;
    private DispatcherQueueTimer? _reflowTimer;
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
    private bool _isDeepSleeping;
    private bool _isPowerTransitioning;
    private int _refreshVersion;

    public bool IsHiddenInTray => _isHiddenInTray;
    private IShellPage? ActiveShellPage => ContentFrame.Content as IShellPage;

    public MainWindow(DartController ctrl, Action onCloseToTrayRequested, string? initialTab = null)
    {
        _ctrl = ctrl;
        _onCloseToTrayRequested = onCloseToTrayRequested;
        _wndSubclassDelegate = OnWindowSubclassProc;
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

    private void ConfigureAppWindow()
    {
        try
        {
            _hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);

            // Install PerMonitorV2 subclass BEFORE resizing so WM_GETMINMAXINFO & WM_DPICHANGED adapt seamlessly across 100% <-> 200% monitors
            if (_hwnd != 0 && !_subclassInstalled)
                _subclassInstalled = Win32Native.SetWindowSubclass(_hwnd, _wndSubclassDelegate, DpiSubclassId, 0);

            AppWindow.Title = AppConstants.AppName;
            var icoPath = Path.Combine(AppContext.BaseDirectory, "Assets", "icon.ico");
            if (File.Exists(icoPath))
                AppWindow.SetIcon(icoPath);

            var displayArea = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary);
            var restoredFromSaved = false;

            if (!_ctrl.IsCustomDataDirectory && TryLoadWindowBounds(out var savedX, out var savedY, out var savedLogicalW, out var savedLogicalH))
            {
                var probeRect = new RectInt32(savedX, savedY, 100, 100);
                var nearest = DisplayArea.GetFromRect(probeRect, DisplayAreaFallback.Primary);
                if (nearest != null)
                {
                    var work = nearest.WorkArea;
                    var monRect = new Win32Native.RECT
                    {
                        Left = work.X,
                        Top = work.Y,
                        Right = work.X + work.Width,
                        Bottom = work.Y + work.Height
                    };
                    var hMon = Win32Native.MonitorFromRect(ref monRect, Win32Native.MONITOR_DEFAULTTONEAREST);
                    uint targetDpi = 0;
                    if (hMon != 0 && Win32Native.GetDpiForMonitor(hMon, Win32Native.MDT_EFFECTIVE_DPI, out var dpiX, out _) == 0 && dpiX > 0)
                        targetDpi = dpiX;
                    if (targetDpi == 0)
                        targetDpi = Win32Native.GetDpiForWindow(_hwnd);
                    var targetScale = targetDpi > 0 ? targetDpi / 96.0 : 1.0;
                    var physMinW = (int)Math.Round(MinLogicalWidth * targetScale);
                    var physMinH = (int)Math.Round(MinLogicalHeight * targetScale);
                    var physW = (int)Math.Round(savedLogicalW * targetScale);
                    var physH = (int)Math.Round(savedLogicalH * targetScale);

                    var clampedW = Math.Clamp(physW, Math.Min(physMinW, work.Width), work.Width);
                    var clampedH = Math.Clamp(physH, Math.Min(physMinH, work.Height), work.Height);
                    var clampedX = Math.Clamp(savedX, work.X, Math.Max(work.X, work.X + work.Width - clampedW));
                    var clampedY = Math.Clamp(savedY, work.Y, Math.Max(work.Y, work.Y + work.Height - clampedH));
                    AppWindow.MoveAndResize(new RectInt32(clampedX, clampedY, clampedW, clampedH));
                    restoredFromSaved = true;
                }
            }

            if (!restoredFromSaved)
            {
                var dpi = Win32Native.GetDpiForWindow(_hwnd);
                var scale = dpi > 0 ? dpi / 96.0 : 1.0;
                var minW = (int)Math.Round(MinLogicalWidth * scale);
                var minH = (int)Math.Round(MinLogicalHeight * scale);
                var targetW = (int)Math.Round(DefaultLogicalWidth * scale);
                var targetH = (int)Math.Round(DefaultLogicalHeight * scale);

                if (displayArea != null)
                {
                    var work = displayArea.WorkArea;
                    var maxW = Math.Min(work.Width, Math.Max(Math.Min(minW, work.Width), work.Width - (int)Math.Round(48 * scale)));
                    var maxH = Math.Min(work.Height, Math.Max(Math.Min(minH, work.Height), work.Height - (int)Math.Round(48 * scale)));
                    targetW = Math.Min(targetW, maxW);
                    targetH = Math.Min(targetH, maxH);
                    var posX = work.X + Math.Max(0, (work.Width - targetW) / 2);
                    var posY = work.Y + Math.Max(0, (work.Height - targetH) / 2);
                    AppWindow.MoveAndResize(new RectInt32(posX, posY, targetW, targetH));
                }
                else
                {
                    AppWindow.Resize(new SizeInt32(targetW, targetH));
                }
            }

            var initDpi = _hwnd != 0 ? Win32Native.GetDpiForWindow(_hwnd) : 96u;
            _lastWindowDpi = initDpi > 0 ? initDpi : 96u;
            var initScale = _lastWindowDpi / 96.0;
            if (AppWindow.Size.Width > 0 && AppWindow.Size.Height > 0)
            {
                _lastRestoredLogicalW = Math.Max(MinLogicalWidth, AppWindow.Size.Width / initScale);
                _lastRestoredLogicalH = Math.Max(MinLogicalHeight, AppWindow.Size.Height / initScale);
            }

            var activeArea = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary);
            if (activeArea != null)
            {
                _lastDisplayId = activeArea.DisplayId.Value;
                _lastWorkArea = activeArea.WorkArea;
            }

            AppWindow.Changed += OnAppWindowChanged;
            AppWindow.Closing += (_, e) =>
            {
                SaveWindowBoundsNow();
                if (!_allowRealDestroy)
                {
                    e.Cancel = true;
                    _onCloseToTrayRequested();
                }
            };
        }
        catch { }
    }

    private nint OnWindowSubclassProc(nint hWnd, uint uMsg, nuint wParam, nint lParam, nuint uIdSubclass, nuint dwRefData)
    {
        try
        {
            if (uMsg == Win32Native.WM_NCDESTROY)
            {
                Win32Native.RemoveWindowSubclass(hWnd, _wndSubclassDelegate, uIdSubclass);
                _subclassInstalled = false;
                return Win32Native.DefSubclassProc(hWnd, uMsg, wParam, lParam);
            }

            if (uMsg == Win32Native.WM_GETMINMAXINFO && lParam != 0)
            {
                var res = Win32Native.DefSubclassProc(hWnd, uMsg, wParam, lParam);
                unsafe
                {
                    var mmi = (Win32Native.MINMAXINFO*)lParam;
                    var dpi = _pendingDpi > 0 ? _pendingDpi : Win32Native.GetDpiForWindow(hWnd);
                    var scale = dpi > 0 ? dpi / 96.0 : 1.0;
                    var minW = (int)Math.Round(MinLogicalWidth * scale);
                    var minH = (int)Math.Round(MinLogicalHeight * scale);

                    if (_hasPendingMonitorWork)
                    {
                        var workW = Math.Max(320, _pendingMonitorWork.Right - _pendingMonitorWork.Left);
                        var workH = Math.Max(240, _pendingMonitorWork.Bottom - _pendingMonitorWork.Top);
                        minW = Math.Min(minW, workW);
                        minH = Math.Min(minH, workH);
                    }
                    else
                    {
                        var hMon = Win32Native.MonitorFromWindow(hWnd, Win32Native.MONITOR_DEFAULTTONEAREST);
                        if (hMon != 0)
                        {
                            var mi = new Win32Native.MONITORINFO { cbSize = (uint)Marshal.SizeOf<Win32Native.MONITORINFO>() };
                            if (Win32Native.GetMonitorInfoW(hMon, ref mi))
                            {
                                var workW = Math.Max(320, mi.rcWork.Right - mi.rcWork.Left);
                                var workH = Math.Max(240, mi.rcWork.Bottom - mi.rcWork.Top);
                                minW = Math.Min(minW, workW);
                                minH = Math.Min(minH, workH);
                            }
                        }
                    }
                    mmi->ptMinTrackSize.X = minW;
                    mmi->ptMinTrackSize.Y = minH;
                }
                return res;
            }

            if (uMsg == Win32Native.WM_QUERYENDSESSION)
            {
                return 1;
            }

            if (uMsg == Win32Native.WM_ENDSESSION)
            {
                if (wParam != 0)
                    _ctrl.EmergencySessionEnd(isCrash: false);
                return 0;
            }

            if (uMsg == Win32Native.WM_ENTERSIZEMOVE)
            {
                _inSizeMove = true;
                return Win32Native.DefSubclassProc(hWnd, uMsg, wParam, lParam);
            }

            if (uMsg == Win32Native.WM_EXITSIZEMOVE)
            {
                _inSizeMove = false;
                var needsClamp = _pendingMonitorClampAfterDrag;
                _pendingMonitorClampAfterDrag = false;
                var res = Win32Native.DefSubclassProc(hWnd, uMsg, wParam, lParam);
                _dispatcher.TryEnqueue(() =>
                    ScheduleCrossMonitorReflow(clampToWorkArea: needsClamp, clampPosition: false, forcePageRelayout: needsClamp));
                return res;
            }

            if (uMsg == Win32Native.WM_DISPLAYCHANGE ||
                (uMsg == Win32Native.WM_SETTINGCHANGE && wParam == Win32Native.SPI_SETWORKAREA))
            {
                var res = Win32Native.DefSubclassProc(hWnd, uMsg, wParam, lParam);
                if (_isHiddenInTray)
                {
                    _pendingDisplayReconcileOnRestore = true;
                }
                else
                {
                    _dispatcher.TryEnqueue(() =>
                        ScheduleCrossMonitorReflow(clampToWorkArea: true, clampPosition: true, forcePageRelayout: true));
                }
                return res;
            }

            if (uMsg == Win32Native.WM_DPICHANGED && lParam != 0)
            {
                var newDpi = (uint)(wParam & 0xFFFF);
                Win32Native.RECT suggested;
                unsafe { suggested = *(Win32Native.RECT*)lParam; }

                var hasTargetWork = false;
                var targetWork = default(Win32Native.RECT);
                var hMon = Win32Native.MonitorFromRect(ref suggested, Win32Native.MONITOR_DEFAULTTONEAREST);
                if (hMon != 0)
                {
                    var mi = new Win32Native.MONITORINFO { cbSize = (uint)Marshal.SizeOf<Win32Native.MONITORINFO>() };
                    if (Win32Native.GetMonitorInfoW(hMon, ref mi))
                    {
                        targetWork = mi.rcWork;
                        hasTargetWork = true;
                    }
                }

                _pendingDpi = newDpi;
                _pendingMonitorWork = targetWork;
                _hasPendingMonitorWork = hasTargetWork;
                try
                {
                    // Let WinUI 3's own WM_DPICHANGED handler run cleanly WITHOUT calling SetWindowPos
                    // re-entrantly inside WM_DPICHANGED (a nested WM_SIZE inside WM_DPICHANGED causes
                    // WinUI 3's DesktopWindowXamlSource to drop the new ContentSite size and freeze RootGrid
                    // at half/double scale). All clamping & logical-size reconciliation runs asynchronously
                    // via AppWindow.MoveAndResize once WM_DPICHANGED returns.
                    var res = Win32Native.DefSubclassProc(hWnd, uMsg, wParam, lParam);
                    var capturedNewDpi = newDpi;
                    var capturedSuggested = suggested;
                    var capturedWork = targetWork;
                    var capturedHasWork = hasTargetWork;
                    _dispatcher.TryEnqueue(() =>
                        ReconcileAfterDpiChanged(capturedNewDpi, capturedSuggested, capturedWork, capturedHasWork));
                    return res;
                }
                finally
                {
                    _pendingDpi = 0;
                    _hasPendingMonitorWork = false;
                }
            }
        }
        catch { }

        return Win32Native.DefSubclassProc(hWnd, uMsg, wParam, lParam);
    }

    private void ReconcileAfterDpiChanged(uint newDpi, Win32Native.RECT suggested, Win32Native.RECT targetWork, bool hasTargetWork)
    {
        if (_allowRealDestroy || _hwnd == 0) return;
        try
        {
            var effectiveDpi = Win32Native.GetDpiForWindow(_hwnd);
            if (effectiveDpi == 0) effectiveDpi = newDpi > 0 ? newDpi : 96u;
            _lastWindowDpi = effectiveDpi;

            if (!IsHiddenInTray && !Win32Native.IsZoomed(_hwnd) && !Win32Native.IsIconic(_hwnd) &&
                AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Restored })
            {
                var newScale = effectiveDpi / 96.0;
                var desiredW = (int)Math.Round(_lastRestoredLogicalW * newScale);
                var desiredH = (int)Math.Round(_lastRestoredLogicalH * newScale);
                var pos = AppWindow.Position;
                var sz = AppWindow.Size;

                var targetW = desiredW > 0 ? desiredW : sz.Width;
                var targetH = desiredH > 0 ? desiredH : sz.Height;
                var targetX = pos.X;
                var targetY = pos.Y;

                var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary);
                var work = area?.WorkArea ?? (hasTargetWork
                    ? new RectInt32(targetWork.Left, targetWork.Top, targetWork.Right - targetWork.Left, targetWork.Bottom - targetWork.Top)
                    : default);

                if (work.Width > 0 && work.Height > 0)
                {
                    targetW = Math.Min(targetW, work.Width);
                    targetH = Math.Min(targetH, work.Height);
                    if (!_inSizeMove)
                    {
                        targetX = Math.Clamp(targetX, work.X, Math.Max(work.X, work.X + work.Width - targetW));
                        targetY = Math.Clamp(targetY, work.Y, Math.Max(work.Y, work.Y + work.Height - targetH));
                    }
                    else
                    {
                        _pendingMonitorClampAfterDrag = true;
                    }
                }

                if (Math.Abs(targetW - sz.Width) > 2 || Math.Abs(targetH - sz.Height) > 2 ||
                    (!_inSizeMove && (Math.Abs(targetX - pos.X) > 2 || Math.Abs(targetY - pos.Y) > 2)))
                {
                    _isApplyingDpiResize = true;
                    try
                    {
                        AppWindow.MoveAndResize(new RectInt32(targetX, targetY, targetW, targetH));
                    }
                    finally
                    {
                        _isApplyingDpiResize = false;
                    }
                }
            }
        }
        catch { }

        ScheduleCrossMonitorReflow(clampToWorkArea: !_inSizeMove, clampPosition: !_inSizeMove, forcePageRelayout: true);
    }

    private void OnXamlRootChanged(XamlRoot sender, XamlRootChangedEventArgs args)
    {
        if (Math.Abs(sender.RasterizationScale - _lastRasterizationScale) > 0.005)
        {
            _lastRasterizationScale = sender.RasterizationScale;
            // Re-sync WinUI TitleBar drag regions & force two-stage reflow once new DPI settles
            try { SetTitleBar(AppTitleBar); } catch { }
            ScheduleCrossMonitorReflow(clampToWorkArea: !_inSizeMove, clampPosition: !_inSizeMove, forcePageRelayout: true);
        }
        else
        {
            ApplyResponsiveShellMetrics(sender.Size.Width, sender.Size.Height, force: false);
            NotifyActivePageViewport(forceRelayout: false);
        }
    }

    private void ScheduleCrossMonitorReflow(bool clampToWorkArea, bool clampPosition, bool forcePageRelayout, bool resyncBridge = false)
    {
        if (_allowRealDestroy || IsHiddenInTray) return;

        if (resyncBridge || forcePageRelayout)
            _needsBridgeSizeResync = true;

        if (clampToWorkArea && !_inSizeMove)
            ClampWindowToCurrentMonitorWorkArea(clampPosition);

        ApplyFullLayoutReflow(forcePageRelayout);

        // Second-stage settled reflow: WinUI 3 updates XamlRoot.RasterizationScale, NavigationView
        // Expanded/Compact pane mode, and DesktopWindowXamlSource ContentSite asynchronously after
        // WM_DPICHANGED / WM_DISPLAYCHANGE / monitor switch. Coalesce into one clean 120ms pass.
        _pendingForceReflow |= forcePageRelayout;
        _pendingClampReflow |= clampToWorkArea;
        if (_reflowTimer == null)
        {
            _reflowTimer = DispatcherQueue.CreateTimer();
            _reflowTimer.Interval = TimeSpan.FromMilliseconds(120);
            _reflowTimer.IsRepeating = false;
            _reflowTimer.Tick += (_, _) =>
            {
                var doForce = _pendingForceReflow;
                var doClamp = _pendingClampReflow;
                var doResync = _needsBridgeSizeResync;
                _pendingForceReflow = false;
                _pendingClampReflow = false;
                _needsBridgeSizeResync = false;
                if (_allowRealDestroy || IsHiddenInTray) return;
                if (doClamp && !_inSizeMove)
                    ClampWindowToCurrentMonitorWorkArea(clampPosition: false);
                if (doResync && !_inSizeMove)
                {
                    ResyncXamlContentSiteAfterDpiChange();
                }
                else
                {
                    ApplyFullLayoutReflow(doForce);
                }
            };
        }
        _reflowTimer.Start();
    }

    /// <summary>
    /// Works around a Windows App SDK 1.7 WinUI 3 DesktopWindowXamlSource bug where moving a Window
    /// across monitors with different DPI scales (e.g. 96 DPI &lt;-&gt; 192 DPI) can leave the internal
    /// XAML ContentSite stuck at half/double scale until a fresh post-DPI WM_SIZE is processed.
    /// </summary>
    private void ResyncXamlContentSiteAfterDpiChange()
    {
        if (_allowRealDestroy || IsHiddenInTray || _hwnd == 0) return;
        try
        {
            try { SetTitleBar(AppTitleBar); } catch { }

            if (Win32Native.IsZoomed(_hwnd))
            {
                Win32Native.SetWindowPos(
                    _hwnd, 0, 0, 0, 0, 0,
                    Win32Native.SWP_NOMOVE | Win32Native.SWP_NOSIZE | Win32Native.SWP_NOZORDER |
                    Win32Native.SWP_NOACTIVATE | Win32Native.SWP_FRAMECHANGED);
                if (Win32Native.GetClientRect(_hwnd, out var cr) && cr.Right > 0 && cr.Bottom > 0)
                {
                    var lp = (nint)(((cr.Bottom & 0xFFFF) << 16) | (cr.Right & 0xFFFF));
                    Win32Native.SendMessageW(_hwnd, Win32Native.WM_SIZE, Win32Native.SIZE_MAXIMIZED, lp);
                }
                _dispatcher.TryEnqueue(() => ApplyFullLayoutReflow(forcePageRelayout: true));
                return;
            }

            if (!Win32Native.IsIconic(_hwnd) &&
                AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Restored })
            {
                var orig = AppWindow.Size;
                if (orig.Width > 200 && orig.Height > 200)
                {
                    var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary);
                    var nudgeW = (area != null && orig.Width + 1 <= area.WorkArea.Width)
                        ? orig.Width + 1
                        : orig.Width - 1;
                    _isApplyingDpiResize = true;
                    try
                    {
                        AppWindow.Resize(new SizeInt32(nudgeW, orig.Height));
                    }
                    finally
                    {
                        _isApplyingDpiResize = false;
                    }

                    _dispatcher.TryEnqueue(() =>
                    {
                        if (_allowRealDestroy || IsHiddenInTray || _inSizeMove) return;
                        if (AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Restored } &&
                            AppWindow.Size.Width == nudgeW && AppWindow.Size.Height == orig.Height)
                        {
                            _isApplyingDpiResize = true;
                            try
                            {
                                AppWindow.Resize(orig);
                            }
                            finally
                            {
                                _isApplyingDpiResize = false;
                            }
                        }
                        ApplyFullLayoutReflow(forcePageRelayout: true);
                    });
                    return;
                }
            }
        }
        catch { }

        ApplyFullLayoutReflow(forcePageRelayout: true);
    }

    private void ApplyFullLayoutReflow(bool forcePageRelayout)
    {
        if (_allowRealDestroy || IsHiddenInTray) return;
        try
        {
            if (RootGrid.XamlRoot != null && Math.Abs(RootGrid.XamlRoot.RasterizationScale - _lastRasterizationScale) > 0.005)
            {
                _lastRasterizationScale = RootGrid.XamlRoot.RasterizationScale;
                try { SetTitleBar(AppTitleBar); } catch { }
            }

            AppTitleBar.InvalidateMeasure();
            MainNav.InvalidateMeasure();
            WorkspaceScroll.InvalidateMeasure();
            ContentFrame.InvalidateMeasure();
            RootGrid.InvalidateMeasure();
            RootGrid.UpdateLayout();

            var logicalW = RootGrid.ActualWidth > 0
                ? RootGrid.ActualWidth
                : (RootGrid.XamlRoot?.Size.Width ?? 0);
            var logicalH = RootGrid.ActualHeight > 0
                ? RootGrid.ActualHeight
                : (RootGrid.XamlRoot?.Size.Height ?? 0);

            if (logicalW <= 0 && _hwnd != 0)
            {
                var dpi = Win32Native.GetDpiForWindow(_hwnd);
                var scale = dpi > 0 ? dpi / 96.0 : 1.0;
                logicalW = AppWindow.Size.Width / scale;
                logicalH = AppWindow.Size.Height / scale;
            }

            ApplyResponsiveShellMetrics(logicalW, logicalH, force: forcePageRelayout);

            // Prevent WinUI 3 NavigationView SplitView pane from remaining stuck at compact 48px width
            // after an intermediate 96<->192 DPI transition frame when logicalW is wide enough for Expanded.
            if (forcePageRelayout && logicalW >= MainNav.ExpandedModeThresholdWidth && !_userManuallyCollapsedPane)
            {
                if (!MainNav.IsPaneOpen)
                    MainNav.IsPaneOpen = true;
                MainNav.InvalidateMeasure();
                MainNav.InvalidateArrange();
                _sidebarCollapsed = false;
                SyncPaneCompactVisuals();
            }

            RootGrid.UpdateLayout();
            NotifyActivePageViewport(forceRelayout: forcePageRelayout);
        }
        catch { }
    }

    private void ClampWindowToCurrentMonitorWorkArea(bool clampPosition)
    {
        if (_hwnd == 0 || _allowRealDestroy) return;
        try
        {
            if (Win32Native.IsZoomed(_hwnd) || Win32Native.IsIconic(_hwnd))
                return;
            if (AppWindow.Presenter is OverlappedPresenter { State: not OverlappedPresenterState.Restored })
                return;

            var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary);
            if (area == null) return;
            var work = area.WorkArea;
            if (work.Width <= 0 || work.Height <= 0) return;

            var pos = AppWindow.Position;
            var sz = AppWindow.Size;
            var curDpi = Win32Native.GetDpiForWindow(_hwnd);
            if (curDpi == 0) curDpi = 96;

            int newW = sz.Width;
            int newH = sz.Height;
            // If DPI changed without WM_DPICHANGED resizing the window (e.g. programmatic/tool cross-monitor move),
            // preserve the logical size at the new DPI before clamping to the destination monitor's work area.
            if (_lastWindowDpi > 0 && curDpi != _lastWindowDpi)
            {
                var newScale = curDpi / 96.0;
                newW = (int)Math.Round(_lastRestoredLogicalW * newScale);
                newH = (int)Math.Round(_lastRestoredLogicalH * newScale);
                _lastWindowDpi = curDpi;
            }

            newW = Math.Min(Math.Max(1, newW), work.Width);
            newH = Math.Min(Math.Max(1, newH), work.Height);

            var newX = pos.X;
            var newY = pos.Y;
            var offScreen = pos.X + newW <= work.X + 80 || pos.X >= work.X + work.Width - 80 ||
                            pos.Y < work.Y || pos.Y >= work.Y + work.Height - 60;
            if (clampPosition || offScreen || newW != sz.Width || newH != sz.Height)
            {
                newX = Math.Clamp(pos.X, work.X, Math.Max(work.X, work.X + work.Width - newW));
                newY = Math.Clamp(pos.Y, work.Y, Math.Max(work.Y, work.Y + work.Height - newH));
            }

            if (Math.Abs(newW - sz.Width) > 2 || Math.Abs(newH - sz.Height) > 2 ||
                Math.Abs(newX - pos.X) > 2 || Math.Abs(newY - pos.Y) > 2)
            {
                _isApplyingDpiResize = true;
                try
                {
                    AppWindow.MoveAndResize(new RectInt32(newX, newY, newW, newH));
                }
                finally
                {
                    _isApplyingDpiResize = false;
                }
            }
        }
        catch { }
    }

    private void OnAppWindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (IsHiddenInTray || _allowRealDestroy) return;
        if (!args.DidSizeChange && !args.DidPositionChange) return;

        var curDpi = _hwnd != 0 ? Win32Native.GetDpiForWindow(_hwnd) : 96u;
        if (curDpi == 0) curDpi = 96u;

        // Detect cross-monitor transitions (including same-DPI monitors with different resolutions,
        // e.g. 2560x1440@100% <-> 1920x1080@100%, or maximized Win+Shift+Arrow monitor jumps).
        var displayOrDpiChanged = curDpi != _lastWindowDpi;
        try
        {
            var area = DisplayArea.GetFromWindowId(sender.Id, DisplayAreaFallback.Primary);
            if (area != null)
            {
                var displayChanged = area.DisplayId.Value != _lastDisplayId;
                var workChanged = area.WorkArea.Width != _lastWorkArea.Width || area.WorkArea.Height != _lastWorkArea.Height;
                if (displayChanged || workChanged || displayOrDpiChanged)
                {
                    _lastDisplayId = area.DisplayId.Value;
                    _lastWorkArea = area.WorkArea;
                    if (_inSizeMove)
                        _pendingMonitorClampAfterDrag = true;
                    ScheduleCrossMonitorReflow(
                        clampToWorkArea: !_inSizeMove,
                        clampPosition: !_inSizeMove && (displayChanged || displayOrDpiChanged),
                        forcePageRelayout: true);
                }
            }
        }
        catch { }

        // Track user-chosen logical dimensions ONLY during genuine same-DPI Restored resizes
        if (!_isApplyingDpiResize && !displayOrDpiChanged && args.DidSizeChange &&
            sender.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Restored })
        {
            var scale = curDpi / 96.0;
            var lw = sender.Size.Width / scale;
            var lh = sender.Size.Height / scale;
            if (lw >= MinLogicalWidth && lh >= MinLogicalHeight)
            {
                _lastRestoredLogicalW = lw;
                _lastRestoredLogicalH = lh;
            }
        }

        if (_ctrl.IsCustomDataDirectory) return;
        if (sender.Presenter is OverlappedPresenter { State: not OverlappedPresenterState.Restored }) return;

        if (_boundsSaveTimer == null)
        {
            _boundsSaveTimer = DispatcherQueue.CreateTimer();
            _boundsSaveTimer.Interval = TimeSpan.FromMilliseconds(500);
            _boundsSaveTimer.IsRepeating = false;
            _boundsSaveTimer.Tick += (_, _) => SaveWindowBoundsNow();
        }
        _boundsSaveTimer.Start();
    }

    private string WindowBoundsPath => Path.Combine(_ctrl.Store.RootDirectory, "window-bounds.json");

    private bool TryLoadWindowBounds(out int x, out int y, out int logicalW, out int logicalH)
    {
        x = y = logicalW = logicalH = 0;
        try
        {
            if (!File.Exists(WindowBoundsPath)) return false;
            using var doc = JsonDocument.Parse(File.ReadAllText(WindowBoundsPath));
            var r = doc.RootElement;
            if (!r.TryGetProperty("x", out var px) || !r.TryGetProperty("y", out var py))
                return false;
            x = px.GetInt32();
            y = py.GetInt32();

            if (r.TryGetProperty("ew", out var pew) && r.TryGetProperty("eh", out var peh))
            {
                logicalW = pew.GetInt32();
                logicalH = peh.GetInt32();
            }
            else if (r.TryGetProperty("w", out var pw) && r.TryGetProperty("h", out var ph))
            {
                var savedDpi = r.TryGetProperty("dpi", out var pdpi) && pdpi.GetInt32() > 0 ? pdpi.GetInt32() : 96;
                var scale = savedDpi / 96.0;
                logicalW = (int)Math.Round(pw.GetInt32() / scale);
                logicalH = (int)Math.Round(ph.GetInt32() / scale);
            }
            return logicalW >= MinLogicalWidth && logicalH >= MinLogicalHeight;
        }
        catch
        {
            return false;
        }
    }

    private void SaveWindowBoundsNow()
    {
        if (_ctrl.IsCustomDataDirectory) return;
        try
        {
            if (AppWindow.Presenter is OverlappedPresenter { State: not OverlappedPresenterState.Restored })
                return;
            var pos = AppWindow.Position;
            var sz = AppWindow.Size;
            var dpi = _hwnd != 0 ? (int)Win32Native.GetDpiForWindow(_hwnd) : 96;
            if (dpi <= 0) dpi = 96;
            var scale = dpi / 96.0;
            var ew = (int)Math.Round(sz.Width / scale);
            var eh = (int)Math.Round(sz.Height / scale);
            if (ew < MinLogicalWidth || eh < MinLogicalHeight) return;
            FileUtils.WriteTextAtomic(
                WindowBoundsPath,
                $"{{\"x\":{pos.X},\"y\":{pos.Y},\"w\":{sz.Width},\"h\":{sz.Height},\"ew\":{ew},\"eh\":{eh},\"dpi\":{dpi}}}");
        }
        catch { }
    }

    // ==================== RESPONSIVE GUTTERS, VERTICAL ADAPTATION & NAVIGATION PANE ====================
    private void OnRootGridSizeChanged(object sender, SizeChangedEventArgs e)
    {
        ApplyResponsiveShellMetrics(e.NewSize.Width, e.NewSize.Height, force: false);
        NotifyActivePageViewport(forceRelayout: false);
    }

    private void OnWorkspaceScrollSizeChanged(object sender, SizeChangedEventArgs e)
    {
        NotifyActivePageViewport(forceRelayout: false);
    }

    private void OnContentFrameSizeChanged(object sender, SizeChangedEventArgs e)
    {
        NotifyActivePageViewport(forceRelayout: false);
    }

    private void NotifyActivePageViewport(bool forceRelayout = false)
    {
        if (ActiveShellPage is not { } page) return;
        var gutter = RootGrid.ActualWidth is > 0 and < 680 ? 12.0 : 24.0;
        var availW = ContentFrame.ActualWidth > 0
            ? ContentFrame.ActualWidth
            : Math.Max(320, WorkspaceScroll.ActualWidth - gutter * 2);
        var availH = WorkspaceScroll.ActualHeight > 0
            ? Math.Max(200, WorkspaceScroll.ActualHeight - WorkspaceScroll.Padding.Top - WorkspaceScroll.Padding.Bottom)
            : Math.Max(200, RootGrid.ActualHeight - 128);
        page.OnHostMetricsChanged(availW, availH, forceRelayout);
    }

    private void ApplyResponsiveShellMetrics(double logicalWidth, double logicalHeight, bool force = false)
    {
        if (logicalWidth <= 0) return;

        // Per windows-apps-develop.pdf p. 2804 & p. 4550: 12 epx gutters below 680px, 24 epx above; 28 epx TitleTextBlockStyle with generous header breathing room
        var gutter = logicalWidth < 680 ? 12.0 : 24.0;
        var shortWindow = logicalHeight is > 0 and < 620;

        if (force || _lastAppliedGutter != gutter || _lastShortWindow != shortWindow)
        {
            _lastAppliedGutter = gutter;
            _lastShortWindow = shortWindow;
            PageHeaderTitle.FontSize = shortWindow ? 24 : 28;
            PageHeaderPanel.Padding = shortWindow ? new Thickness(gutter, 12, gutter, 8) : new Thickness(gutter, 20, gutter, 14);
            GlobalToast.Margin = new Thickness(gutter, 0, gutter, 8);
            WorkspaceScroll.Padding = shortWindow ? new Thickness(gutter, 2, gutter, 12) : new Thickness(gutter, 4, gutter, 20);
        }

        var nextCollapsed = !MainNav.IsPaneOpen;
        if (force || nextCollapsed != _sidebarCollapsed)
        {
            _sidebarCollapsed = nextCollapsed;
            SyncPaneCompactVisuals();
        }
    }

    private void OnMainNavDisplayModeChanged(NavigationView sender, NavigationViewDisplayModeChangedEventArgs args)
    {
        _sidebarCollapsed = !sender.IsPaneOpen;
        SyncPaneCompactVisuals();
        ScheduleCrossMonitorReflow(clampToWorkArea: false, clampPosition: false, forcePageRelayout: false);
    }

    private void OnTitleBarPaneToggleRequested(TitleBar sender, object args)
    {
        MainNav.IsPaneOpen = !MainNav.IsPaneOpen;
        _userManuallyCollapsedPane = !MainNav.IsPaneOpen;
    }

    private void OnTitleBarBackRequested(TitleBar sender, object args)
    {
        TryGoBack();
    }

    public bool TryGoBack()
    {
        if (!ContentFrame.CanGoBack)
            return false;

        _suppressNextPageAnimation = false;
        ContentFrame.GoBack(new Microsoft.UI.Xaml.Media.Animation.SuppressNavigationTransitionInfo());
        return true;
    }

    // ==================== KEYBOARD ACCELERATORS & F6 PANE TRAVERSAL (PDF pp. 44-47 & 1736-1744) ====================
    private void OnBackAcceleratorInvoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = TryGoBack();
    }

    private void OnSearchAcceleratorInvoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (ActiveShellPage?.FocusSearchBox() == true)
            args.Handled = true;
    }

    private void OnRefreshAcceleratorInvoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        _ = RefreshShellAndActiveTabAsync();
    }

    private void OnNavDigitAcceleratorInvoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        var tab = sender.Key switch
        {
            VirtualKey.Number1 => "dashboard",
            VirtualKey.Number2 => "nodes",
            VirtualKey.Number3 => "subs",
            VirtualKey.Number4 => "rules",
            VirtualKey.Number5 => "conns",
            VirtualKey.Number6 => "logs",
            VirtualKey.Number7 => "tools",
            _ => null
        };
        if (tab != null)
        {
            args.Handled = true;
            NavigateCore(tab, subTab: null, drillIn: false, recordBackStack: true);
        }
    }

    private void OnRootGridPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        var props = e.GetCurrentPoint(RootGrid).Properties;
        if (props.IsXButton1Pressed && TryGoBack())
            e.Handled = true;
    }

    private void OnRootGridPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        // Per windows-apps-develop.pdf pp. 44-45: Explicit F6 / Shift+F6 pane cycling
        if (e.Key != VirtualKey.F6) return;

        var shiftDown = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift)
            .HasFlag(CoreVirtualKeyStates.Down);

        Control? navTarget = MainNav.SelectedItem as Control ?? NavDashboard;
        Control? capsuleTarget = _sidebarCollapsed ? CompactProfileBtn : HeaderProfileDropDown;
        Control? contentTarget = FindFirstFocusableInContent();

        var panes = new List<Control> { navTarget, capsuleTarget };
        if (contentTarget != null)
            panes.Add(contentTarget);

        var focused = FocusManager.GetFocusedElement(RootGrid.XamlRoot) as DependencyObject;
        var currentIdx = GetContainingPaneIndex(focused);
        var nextIdx = shiftDown
            ? (currentIdx <= 0 ? panes.Count - 1 : currentIdx - 1)
            : (currentIdx + 1) % panes.Count;

        if (panes[nextIdx].Focus(FocusState.Keyboard))
            e.Handled = true;
    }

    private int GetContainingPaneIndex(DependencyObject? element)
    {
        var cur = element;
        while (cur != null)
        {
            if (ReferenceEquals(cur, SidebarPowerCapsule)) return 1;
            if (ReferenceEquals(cur, WorkspaceMainRegion)) return 2;
            if (ReferenceEquals(cur, MainNav)) return 0;
            cur = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(cur);
        }
        return -1;
    }

    private Control? FindFirstFocusableInContent()
    {
        if (ContentFrame.Content is not DependencyObject root) return null;
        return FindFirstFocusableControl(root);
    }

    private static Control? FindFirstFocusableControl(DependencyObject parent)
    {
        var count = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(parent);
        for (var i = 0; i < count; i++)
        {
            var child = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(parent, i);
            if (child is UIElement { Visibility: Visibility.Collapsed })
                continue;
            if (child is Control { IsEnabled: true, IsTabStop: true } ctrl)
                return ctrl;
            var nested = FindFirstFocusableControl(child);
            if (nested != null)
                return nested;
        }
        return null;
    }

    // ==================== FRAME & PAGE NAVIGATION ====================
    private void OnMainNavItemInvoked(NavigationView sender, NavigationViewItemInvokedEventArgs args)
    {
        if (ReferenceEquals(args.InvokedItemContainer, NavCompactTheme))
        {
            ShowThemeFlyoutAt(NavCompactTheme, FlyoutPlacementMode.RightEdgeAlignedBottom);
        }
    }

    private void OnMainNavSelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (_suppressNavEvent) return;
        if (args.SelectedItem is NavigationViewItem { Tag: string tabKey })
            NavigateCore(tabKey, subTab: null, drillIn: false, recordBackStack: true);
    }

    private void OnMainNavPaneOpening(NavigationView sender, object args)
    {
        _sidebarCollapsed = false;
        SyncPaneCompactVisuals();
        ScheduleCrossMonitorReflow(clampToWorkArea: false, clampPosition: false, forcePageRelayout: false);
    }

    private void OnMainNavPaneClosing(NavigationView sender, NavigationViewPaneClosingEventArgs args)
    {
        _sidebarCollapsed = true;
        SyncPaneCompactVisuals();
        ScheduleCrossMonitorReflow(clampToWorkArea: false, clampPosition: false, forcePageRelayout: false);
    }

    private void SyncPaneCompactVisuals()
    {
        var expandedVis = _sidebarCollapsed ? Visibility.Collapsed : Visibility.Visible;
        var compactVis = _sidebarCollapsed ? Visibility.Visible : Visibility.Collapsed;

        NavHeaderCore.Visibility = expandedVis;
        NavHeaderMonitor.Visibility = expandedVis;

        HeaderProfileDropDown.Visibility = expandedVis;
        CompactProfileBtn.Visibility = compactVis;
        SidebarCapsuleDivider.Margin = _sidebarCollapsed ? new Thickness(4, 3, 4, 3) : new Thickness(2, 6, 2, 6);

        CapsuleTextColumn.Visibility = expandedVis;
        CapsuleTextColDef.Width = _sidebarCollapsed ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
        CapsuleGrid.ColumnSpacing = _sidebarCollapsed ? 0 : 8;
        SidebarPowerCapsule.Margin = _sidebarCollapsed ? new Thickness(4, 2, 4, 4) : new Thickness(6, 2, 6, 4);
        SidebarPowerCapsule.Padding = _sidebarCollapsed ? new Thickness(3) : new Thickness(8, 6, 8, 6);
        SidebarPowerCapsule.HorizontalAlignment = _sidebarCollapsed ? HorizontalAlignment.Center : HorizontalAlignment.Stretch;

        NavCompactTheme.Visibility = compactVis;
        ApplyNavTooltips(_ctrl.Store.GetSettings().Language);
    }

    public void NavigateToTab(string tabKey) =>
        NavigateToTab(tabKey, isInitial: false);

    private void NavigateToTab(string tabKey, bool isInitial)
    {
        var requestedGroupsSubTab = string.Equals(tabKey, "groups", StringComparison.OrdinalIgnoreCase);
        var normalized = requestedGroupsSubTab ? "nodes" : tabKey.ToLowerInvariant();
        if (!TabToPageType.ContainsKey(normalized))
            normalized = "dashboard";

        NavigateCore(
            normalized,
            subTab: requestedGroupsSubTab ? "groups" : null,
            drillIn: !isInitial,
            recordBackStack: !isInitial);
    }

    private void NavigateCore(string tabKey, string? subTab, bool drillIn, bool recordBackStack)
    {
        if (!TabToPageType.TryGetValue(tabKey, out var targetType))
            targetType = typeof(DashboardView);

        // Check Content != null because EnterDeepSleep clears ContentFrame.Content without resetting CurrentSourcePageType!
        if (ContentFrame.Content != null && ContentFrame.CurrentSourcePageType == targetType)
        {
            if (tabKey == "nodes" && subTab != null && ContentFrame.Content is NodesView nv)
                nv.SetSubTab(subTab);
            _ = RefreshShellAndActiveTabAsync();
            return;
        }

        // Suppress Frame's built-in NavigationThemeTransition and drive the bottom-to-top entrance
        // deterministically via GPU Composition in Page.OnNavigatedTo so rapid clicks, cached pages,
        // Back navigation, and in-page links never miss their slide-up animation.
        _suppressNextPageAnimation = !recordBackStack;
        ContentFrame.Navigate(
            targetType,
            subTab ?? "",
            new Microsoft.UI.Xaml.Media.Animation.SuppressNavigationTransitionInfo());
        if (!recordBackStack)
        {
            ContentFrame.BackStack.Clear();
            AppTitleBar.IsBackButtonEnabled = false;
        }
    }

    private void OnContentFrameNavigated(object sender, NavigationEventArgs e)
    {
        var shouldAnimate = !_suppressNextPageAnimation;
        _suppressNextPageAnimation = false;
        UiKit.ArmNextPageEntrance(shouldAnimate);

        var tabKey = (e.Content as IShellPage)?.TabKey ?? "dashboard";
        _activeTab = tabKey;

        AppTitleBar.IsBackButtonEnabled = ContentFrame.CanGoBack;

        _suppressNavEvent = true;
        if (_navMap.TryGetValue(tabKey, out var navItem) && !ReferenceEquals(MainNav.SelectedItem, navItem))
        {
            MainNav.SelectedItem = navItem;
        }
        _suppressNavEvent = false;

        WorkspaceScroll.ChangeView(0, 0, null, disableAnimation: true);
        ApplyStaticLabels(_ctrl.Store.GetSettings().Language);

        // In WinUI 3, Frame.Navigated fires BEFORE Page.OnNavigatedTo.
        // Enqueue viewport sync & page refresh so OnNavigatedTo (EnsureBuilt + sub-tab param + entrance animation) always completes first.
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_allowRealDestroy || IsHiddenInTray) return;
            NotifyActivePageViewport();
            _ = RefreshShellAndActiveTabAsync();
        });
    }

    private void OnContentFrameNavigationFailed(object sender, NavigationFailedEventArgs e)
    {
        _suppressNextPageAnimation = false;
        UiKit.ArmNextPageEntrance(false);
        e.Handled = true;
        _ctrl.Core.AppendGuiLog($"Page navigation failed ({e.SourcePageType.Name}): {e.Exception?.Message}");
        ShowToast(e.Exception?.Message ?? "Navigation failed", isError: true);
    }

    // ==================== THEMING & CONTRAST THEMES ====================
    private void OnAppPowerStateChanged()
    {
        if (!App.CurrentApp.IsDisplayOff && !IsHiddenInTray && !_allowRealDestroy)
            _ = RefreshShellAndActiveTabAsync();
    }

    private void OnHighContrastChanged(AccessibilitySettings sender, object args)
    {
        _dispatcher.TryEnqueue(() =>
        {
            if (_allowRealDestroy) return;
            ApplyConfiguredTheme();
            _ = RefreshShellAndActiveTabAsync();
        });
    }

    public void ApplyConfiguredTheme()
    {
        var pref = _ctrl.Store.GetSettings().Theme;
        if (_a11ySettings.HighContrast)
        {
            RootGrid.RequestedTheme = ElementTheme.Default;
        }
        else
        {
            RootGrid.RequestedTheme = pref switch
            {
                "light" => ElementTheme.Light,
                "dark" => ElementTheme.Dark,
                _ => ElementTheme.Default
            };
        }
        UpdateEffectiveThemePalette();
    }

    private void UpdateEffectiveThemePalette()
    {
        var pref = _ctrl.Store.GetSettings().Theme;
        bool isDark;
        if (_a11ySettings.HighContrast)
        {
            isDark = RootGrid.ActualTheme == ElementTheme.Default
                ? Application.Current.RequestedTheme == ApplicationTheme.Dark
                : RootGrid.ActualTheme == ElementTheme.Dark;
        }
        else
        {
            isDark = pref switch
            {
                "dark" => true,
                "light" => false,
                _ => RootGrid.ActualTheme == ElementTheme.Default
                    ? Application.Current.RequestedTheme == ApplicationTheme.Dark
                    : RootGrid.ActualTheme == ElementTheme.Dark
            };
        }

        UiKit.SyncThemePalette(isDark);
        App.CurrentApp.SyncTrayTheme(isDark);

        var themeGlyph = pref switch
        {
            "light" => "\uE706",
            "dark" => "\uE708",
            _ => "\uE793"
        };
        ThemeCycleIcon.Glyph = themeGlyph;
        CompactThemeIcon.Glyph = themeGlyph;

        EnsureThemeFlyout();
        _themeMenuSystem!.IsChecked = pref is not ("light" or "dark");
        _themeMenuLight!.IsChecked = pref == "light";
        _themeMenuDark!.IsChecked = pref == "dark";

        try
        {
            if (AppWindowTitleBar.IsCustomizationSupported())
            {
                var tb = AppWindow.TitleBar;
                tb.ButtonBackgroundColor = Microsoft.UI.Colors.Transparent;
                tb.ButtonInactiveBackgroundColor = Microsoft.UI.Colors.Transparent;

                if (UiKit.IsHighContrast)
                {
                    var fg = new UISettings().GetColorValue(UIColorType.Foreground);
                    tb.ButtonForegroundColor = fg;
                    tb.ButtonInactiveForegroundColor = fg;
                    tb.ButtonHoverForegroundColor = null;
                    tb.ButtonHoverBackgroundColor = null;
                    tb.ButtonPressedForegroundColor = null;
                    tb.ButtonPressedBackgroundColor = null;
                }
                else
                {
                    tb.ButtonForegroundColor = isDark
                        ? Windows.UI.Color.FromArgb(255, 241, 245, 249)
                        : Windows.UI.Color.FromArgb(255, 15, 23, 42);
                    tb.ButtonInactiveForegroundColor = Windows.UI.Color.FromArgb(160, 148, 163, 184);
                    tb.ButtonHoverForegroundColor = isDark ? Microsoft.UI.Colors.White : Microsoft.UI.Colors.Black;
                    tb.ButtonHoverBackgroundColor = isDark
                        ? Windows.UI.Color.FromArgb(28, 255, 255, 255)
                        : Windows.UI.Color.FromArgb(20, 15, 23, 42);
                    tb.ButtonPressedForegroundColor = isDark ? Microsoft.UI.Colors.White : Microsoft.UI.Colors.Black;
                    tb.ButtonPressedBackgroundColor = isDark
                        ? Windows.UI.Color.FromArgb(44, 255, 255, 255)
                        : Windows.UI.Color.FromArgb(36, 15, 23, 42);
                }
            }
        }
        catch { }
    }

    private void ApplyNavTooltips(string lang)
    {
        var isEn = string.Equals(lang, "en", StringComparison.OrdinalIgnoreCase);
        var idx = 1;
        foreach (var key in new[] { "dashboard", "nodes", "subs", "rules", "conns", "logs", "tools" })
        {
            if (_navMap.TryGetValue(key, out var item) && item.Content is string label)
            {
                ToolTipService.SetToolTip(item, _sidebarCollapsed ? $"{label} (Ctrl+{idx})" : $"Ctrl+{idx}");
            }
            idx++;
        }

        var settingsLabel = I18n.T("nav.settings", lang);
        NavSettingsLabel.Text = settingsLabel;
        AutomationProperties.SetName(NavSettings, settingsLabel);
        ToolTipService.SetToolTip(NavSettings, _sidebarCollapsed ? $"{settingsLabel} (Ctrl+,)" : "Ctrl+,");

        var themeName = isEn ? "Appearance Theme" : "外观主题";
        var themeTip = isEn ? "Switch Appearance Theme (Alt+T)" : "切换外观主题 (Alt+T)";
        NavCompactTheme.Content = themeName;
        AutomationProperties.SetName(NavCompactTheme, themeName);
        ToolTipService.SetToolTip(NavCompactTheme, themeTip);
        ToolTipService.SetToolTip(ThemeDropDownBtn, themeTip);
        AutomationProperties.SetName(ThemeDropDownBtn, themeName);

        var profileTip = string.IsNullOrEmpty(_activeProfileLabel)
            ? (isEn ? "Switch Active Profile (Alt+M)" : "切换当前配置订阅 (Alt+M)")
            : (isEn ? $"Profile: {_activeProfileLabel} (Alt+M)" : $"当前配置：{_activeProfileLabel} (Alt+M)");
        ToolTipService.SetToolTip(HeaderProfileDropDown, profileTip);
        ToolTipService.SetToolTip(CompactProfileBtn, profileTip);
        AutomationProperties.SetName(HeaderProfileDropDown, isEn ? "Active Profile" : "当前配置订阅");
        AutomationProperties.SetName(CompactProfileBtn, isEn ? "Switch Active Profile" : "切换当前配置订阅");
    }

    public void ApplyLanguageImmediately(string lang)
    {
        var isEn = string.Equals(lang, "en", StringComparison.OrdinalIgnoreCase);
        ApplyStaticLabels(lang);

        var running = _ctrl.Core.IsRunning;
        var tunOn = running && _ctrl.Store.GetSettings().EnableTun;
        SidebarStatusText.Text = !running
            ? I18n.T("status.stopped", lang)
            : (tunOn ? (isEn ? "Running · Dart TUN" : "运行中 · Dart TUN") : I18n.T("status.running", lang));

        var powerLabel = I18n.T(running ? "power.stop" : "power.start", lang);
        ToolTipService.SetToolTip(PowerBtn, $"{powerLabel} (Alt+P)");
        AutomationProperties.SetName(PowerBtn, powerLabel);

        SyncHeaderProfileMenu(_ctrl.Store.ActiveSubId, lang);

        // Evict cached Frame pages (DashboardView / NodesView) so navigating to any tab renders in the new language immediately
        var prevCacheSize = ContentFrame.CacheSize;
        if (prevCacheSize > 0)
        {
            ContentFrame.CacheSize = 0;
            ContentFrame.CacheSize = prevCacheSize;
        }

        _ = RefreshShellAndActiveTabAsync();
    }

    private void ApplyStaticLabels(string lang)
    {
        var isEn = string.Equals(lang, "en", StringComparison.OrdinalIgnoreCase);

        if (!string.Equals(_lastLabelsLang, lang, StringComparison.OrdinalIgnoreCase))
        {
            _lastLabelsLang = lang;
            NavHeaderCore.Content = isEn ? "Core" : "核心控制";
            NavHeaderMonitor.Content = isEn ? "Monitor & Tools" : "监控与工具";

            NavDashboard.Content = isEn ? "Home" : "控制台";
            NavNodes.Content = isEn ? "Proxies & Groups" : "代理与策略";
            NavSubs.Content = isEn ? "Profiles" : "配置订阅";
            NavRules.Content = isEn ? "Routing Rules" : "分流规则";
            NavConns.Content = isEn ? "Connections" : "实时连接";
            NavLogs.Content = isEn ? "Logs" : "运行日志";
            NavTools.Content = isEn ? "Toolbox" : "诊断工具";

            ApplyNavTooltips(lang);

            EnsureThemeFlyout();
            _themeMenuSystem!.Text = I18n.T("theme.system", lang);
            _themeMenuLight!.Text = I18n.T("theme.light", lang);
            _themeMenuDark!.Text = I18n.T("theme.dark", lang);
            _lastLabelsTab = null;
        }

        if (string.Equals(_lastLabelsTab, _activeTab, StringComparison.OrdinalIgnoreCase))
            return;
        _lastLabelsTab = _activeTab;

        PageHeaderTitle.Text = _activeTab switch
        {
            "nodes" => isEn ? "Proxies & Groups" : "代理与策略",
            "subs" => isEn ? "Profiles" : "配置订阅",
            "rules" => isEn ? "Routing Rules" : "分流规则",
            "conns" => isEn ? "Connections" : "实时连接",
            "logs" => isEn ? "Logs" : "运行日志",
            "tools" => isEn ? "Toolbox" : "诊断工具",
            "settings" => isEn ? "Settings" : "设置",
            _ => isEn ? "Home" : "控制台"
        };
    }

    private void EnsureThemeFlyout()
    {
        if (_themeFlyout != null) return;
        _themeFlyout = new MenuFlyout();
        _themeMenuSystem = new RadioMenuFlyoutItem { Text = "跟随系统", GroupName = "AppThemeGroup", Tag = "system" };
        _themeMenuLight = new RadioMenuFlyoutItem { Text = "浅色", GroupName = "AppThemeGroup", Tag = "light" };
        _themeMenuDark = new RadioMenuFlyoutItem { Text = "深色", GroupName = "AppThemeGroup", Tag = "dark" };
        _themeMenuSystem.Click += OnThemeMenuClick;
        _themeMenuLight.Click += OnThemeMenuClick;
        _themeMenuDark.Click += OnThemeMenuClick;
        _themeFlyout.Items.Add(_themeMenuSystem);
        _themeFlyout.Items.Add(_themeMenuLight);
        _themeFlyout.Items.Add(_themeMenuDark);
    }

    private void ShowThemeFlyoutAt(FrameworkElement target, FlyoutPlacementMode placement)
    {
        EnsureThemeFlyout();
        _themeFlyout!.ShowAt(target, new FlyoutShowOptions { Placement = placement });
    }

    private void OnThemeBtnClick(object sender, RoutedEventArgs e)
    {
        ShowThemeFlyoutAt(ThemeDropDownBtn, FlyoutPlacementMode.TopEdgeAlignedRight);
    }

    private void OnThemeBtnTapped(object sender, TappedRoutedEventArgs e)
    {
        e.Handled = true;
    }

    private void OnThemeMenuClick(object sender, RoutedEventArgs e)
    {
        if (sender is RadioMenuFlyoutItem { Tag: string next })
        {
            _ctrl.Store.UpdateSettings(s => s.Theme = next);
            ApplyConfiguredTheme();
            _ = RefreshShellAndActiveTabAsync();
        }
    }

    private async void OnPowerBtnClick(object sender, RoutedEventArgs e)
    {
        await ToggleCoreWithUiAsync();
    }

    public async Task ToggleCoreWithUiAsync()
    {
        if (_isPowerTransitioning) return;
        _isPowerTransitioning = true;
        PowerBtn.IsEnabled = false;
        PowerBtnIcon.Visibility = Visibility.Collapsed;
        SidebarPowerRing.Visibility = Visibility.Visible;
        SidebarPowerRing.IsActive = true;
        var startedDashboard = ContentFrame.Content as DashboardView;
        startedDashboard?.SetPowerBusy(true);

        try
        {
            if (_ctrl.Core.IsRunning)
            {
                await _ctrl.StopCoreAsync(rememberStopped: true);
            }
            else
            {
                await _ctrl.StartCoreAsync();
            }
        }
        catch (TunElevationCanceledException ex)
        {
            ShowToast(ex.Message, isError: false);
        }
        catch (Exception ex)
        {
            ShowToast(ex.Message, isError: true);
        }
        finally
        {
            _isPowerTransitioning = false;
            if (!_allowRealDestroy)
            {
                SidebarPowerRing.IsActive = false;
                SidebarPowerRing.Visibility = Visibility.Collapsed;
                PowerBtnIcon.Visibility = Visibility.Visible;
                PowerBtn.IsEnabled = true;
                startedDashboard?.SetPowerBusy(false);
                if (ContentFrame.Content is DashboardView dvDone && !ReferenceEquals(dvDone, startedDashboard))
                    dvDone.SetPowerBusy(false);
                await RefreshShellAndActiveTabAsync();
            }
        }
    }

    private void SyncHeaderProfileMenu(string? activeId, string lang)
    {
        var isEn = string.Equals(lang, "en", StringComparison.OrdinalIgnoreCase);
        var subs = _ctrl.Store.ListSubscriptions();

        if (subs.Count == 0)
        {
            _activeProfileLabel = isEn ? "No Profile" : "未添加配置";
        }
        else
        {
            var activeSub = subs.FirstOrDefault(s => s.Id == activeId) ?? subs[0];
            _activeProfileLabel = activeSub.Name;
        }
        HeaderProfileText.Text = _activeProfileLabel;

        var profileTip = isEn
            ? $"Profile: {_activeProfileLabel} (Alt+M)"
            : $"当前配置：{_activeProfileLabel} (Alt+M)";
        ToolTipService.SetToolTip(HeaderProfileDropDown, profileTip);
        ToolTipService.SetToolTip(CompactProfileBtn, profileTip);

        if (_headerProfileFlyout == null)
        {
            _headerProfileFlyout = new MenuFlyout
            {
                Placement = FlyoutPlacementMode.TopEdgeAlignedLeft
            };
            _headerProfileFlyout.Opening += (_, _) => PopulateProfileFlyout(_headerProfileFlyout);
            HeaderProfileDropDown.Flyout = _headerProfileFlyout;
        }

        if (_compactProfileFlyout == null)
        {
            _compactProfileFlyout = new MenuFlyout
            {
                Placement = FlyoutPlacementMode.RightEdgeAlignedBottom
            };
            _compactProfileFlyout.Opening += (_, _) => PopulateProfileFlyout(_compactProfileFlyout);
            CompactProfileBtn.Flyout = _compactProfileFlyout;
        }
    }

    private void PopulateProfileFlyout(MenuFlyout flyout)
    {
        flyout.Items.Clear();

        var lang = _ctrl.Store.GetSettings().Language;
        var isEn = string.Equals(lang, "en", StringComparison.OrdinalIgnoreCase);
        var activeId = _ctrl.Store.ActiveSubId;
        var subs = _ctrl.Store.ListSubscriptions();

        if (subs.Count > 0)
        {
            foreach (var s in subs)
            {
                var subId = s.Id;
                var radio = new RadioMenuFlyoutItem
                {
                    Text = $"{s.Name} ({s.NodeCount})",
                    GroupName = "ActiveProfileGroup",
                    IsChecked = s.Id == activeId
                };
                radio.Click += async (_, _) =>
                {
                    if (subId == _ctrl.Store.ActiveSubId) return;
                    try
                    {
                        await _ctrl.ActivateSubscriptionAsync(subId);
                        await RefreshShellAndActiveTabAsync();
                    }
                    catch (Exception ex)
                    {
                        ShowToast(ex.Message, isError: true);
                    }
                };
                flyout.Items.Add(radio);
            }
            flyout.Items.Add(new MenuFlyoutSeparator());
        }

        var manageItem = new MenuFlyoutItem
        {
            Text = isEn ? "Manage Profiles..." : "管理配置订阅...",
            Icon = UiKit.FluentIcon("\uE8B7", 14)
        };
        manageItem.Click += (_, _) => NavigateToTab("subs");
        flyout.Items.Add(manageItem);
    }

    public async Task RefreshShellAndActiveTabAsync()
    {
        if (IsHiddenInTray || _allowRealDestroy) return;
        var myVersion = ++_refreshVersion;

        try
        {
            var settings = _ctrl.Store.GetSettings();
            var lang = settings.Language;
            var isEn = string.Equals(lang, "en", StringComparison.OrdinalIgnoreCase);
            ApplyStaticLabels(lang);

            var queryAllGroups = _activeTab == "nodes";
            var st = await _ctrl.GetRuntimeStatusAsync(queryAllGroups);
            if (myVersion != _refreshVersion || IsHiddenInTray || _allowRealDestroy) return;

            SyncHeaderProfileMenu(st.ActiveProfileId, lang);

            var activeColor = !st.Running
                ? UiKit.MutedGray
                : (st.TunOn ? UiKit.AccessibleAccentColor() : UiKit.AccessibleSuccessColor());
            SidebarStatusDot.Fill = UiKit.BrushOf(activeColor);

            SidebarStatusText.Text = !st.Running
                ? I18n.T("status.stopped", lang)
                : (st.TunOn ? (isEn ? "Running · Dart TUN" : "运行中 · Dart TUN") : I18n.T("status.running", lang));

            var powerLabel = I18n.T(st.Running ? "power.stop" : "power.start", lang);
            PowerBtnIcon.Glyph = st.Running ? "\uE71A" : "\uE768";
            ToolTipService.SetToolTip(PowerBtn, $"{powerLabel} (Alt+P)");
            AutomationProperties.SetName(PowerBtn, powerLabel);
            PowerBtn.Style = st.Running ? null : UiKit.TryGetStyle("AccentButtonStyle");

            if (!st.Running)
            {
                SidebarMiniRateText.Text = "↓ 0 B/s · ↑ 0 B/s";
                NavConnsBadge.Visibility = Visibility.Collapsed;
            }
            else
            {
                var snap = await _ctrl.Connections.GetSnapshotAsync();
                if (myVersion != _refreshVersion || IsHiddenInTray || _allowRealDestroy) return;
                if (snap.TotalConnections > 0)
                {
                    NavConnsBadge.Value = snap.TotalConnections;
                    NavConnsBadge.Visibility = Visibility.Visible;
                }
                else
                {
                    NavConnsBadge.Visibility = Visibility.Collapsed;
                }
            }

            if (ActiveShellPage is { } activePage)
                await activePage.RefreshPageAsync(st);
        }
        catch (Exception ex)
        {
            _ctrl.Core.AppendGuiLog($"UI refresh error ({_activeTab}): {ex.Message}");
            ShowToast(ex.Message, isError: true);
        }
    }

    private void OnControllerStateChanged()
    {
        if (_isHiddenInTray || _allowRealDestroy || App.CurrentApp.IsDisplayOff) return;
        _dispatcher.TryEnqueue(() => _ = RefreshShellAndActiveTabAsync());
    }

    private void OnControllerTrafficUpdated(TrafficSample sample)
    {
        // Per windows-apps-develop.pdf p. 182: skip foreground graphics updates when display is off
        if (_isHiddenInTray || _allowRealDestroy || App.CurrentApp.IsDisplayOff) return;
        _dispatcher.TryEnqueue(() =>
        {
            if (_isHiddenInTray || _allowRealDestroy || App.CurrentApp.IsDisplayOff) return;
            var lang = _ctrl.Store.GetSettings().Language;
            if (!_sidebarCollapsed)
                SidebarMiniRateText.Text = $"↓ {I18n.FormatRate(sample.Down)} · ↑ {I18n.FormatRate(sample.Up)}";
            if (ContentFrame.Content is DashboardView dv)
                dv.PushTraffic(sample, lang);
        });
    }

    private void OnControllerLogAdded(LogEntry entry)
    {
        if (_isHiddenInTray || _allowRealDestroy || App.CurrentApp.IsDisplayOff || _activeTab != "logs")
            return;
        if (Interlocked.CompareExchange(ref _logCoalescePending, 1, 0) != 0)
            return;

        var queued = _dispatcher.TryEnqueue(() =>
        {
            if (_allowRealDestroy) { Volatile.Write(ref _logCoalescePending, 0); return; }
            if (_logCoalesceTimer == null)
            {
                _logCoalesceTimer = _dispatcher.CreateTimer();
                _logCoalesceTimer.Interval = TimeSpan.FromMilliseconds(150);
                _logCoalesceTimer.IsRepeating = false;
                _logCoalesceTimer.Tick += (_, _) =>
                {
                    Volatile.Write(ref _logCoalescePending, 0);
                    if (!_isHiddenInTray && !_allowRealDestroy && ContentFrame.Content is LogsView lv)
                        lv.Refresh();
                };
            }
            _logCoalesceTimer.Start();
        });
        if (!queued)
            Volatile.Write(ref _logCoalescePending, 0);
    }

    private void OnControllerToastRequested(string message, bool isError)
    {
        if (_isHiddenInTray || _allowRealDestroy) return;
        _dispatcher.TryEnqueue(() => ShowToast(message, isError));
    }

    public void ShowToast(string message, bool isError)
    {
        if (_allowRealDestroy) return;
        // Per windows-apps-develop.pdf p. 3560: Close and re-open InfoBar so screen readers announce updated content
        GlobalToast.IsOpen = false;
        GlobalToast.Severity = isError ? InfoBarSeverity.Error : InfoBarSeverity.Success;
        GlobalToast.Message = message;
        GlobalToast.IsOpen = true;

        if (_toastTimer == null)
        {
            _toastTimer = _dispatcher.CreateTimer();
            _toastTimer.IsRepeating = false;
            _toastTimer.Tick += (_, _) => { if (!_allowRealDestroy) GlobalToast.IsOpen = false; };
        }
        _toastTimer.Stop();
        _toastTimer.Interval = TimeSpan.FromSeconds(isError ? 5.0 : 3.4);
        _toastTimer.Start();
    }

    public void ActivateInitial()
    {
        _isHiddenInTray = false;
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        Win32Native.ShowWindow(hwnd, Win32Native.SW_SHOWNORMAL);
        Win32Native.SetForegroundWindow(hwnd);
        Activate();
    }

    public void HideToTray()
    {
        _isHiddenInTray = true;
        _toastTimer?.Stop();
        GlobalToast.IsOpen = false;
        AppDialogs.DismissActiveDialog();
        ShellFileDialogCom.DismissActiveDialog();
        if (ContentFrame.Content is ConnectionsView cv)
            cv.SetPollingActive(false, clearCache: true);
        try { RootGrid.Focus(FocusState.Programmatic); } catch { }
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        _wasMaximizedBeforeHide = hwnd != 0 && Win32Native.IsZoomed(hwnd);
        Win32Native.ShowWindow(hwnd, Win32Native.SW_HIDE);
    }

    /// <summary>
    /// Releases cached page visual trees while hidden in the system tray WITHOUT closing the Window.
    /// Closing the last Window in WinUI 3 terminates Application.Start() and can trigger
    /// Microsoft.UI.Xaml.dll 0xc0000005 teardown crashes while leaving mihomo.exe running orphaned.
    /// </summary>
    public void EnterDeepSleep()
    {
        if (_allowRealDestroy || !_isHiddenInTray || _isDeepSleeping) return;
        _isDeepSleeping = true;
        SaveWindowBoundsNow();
        _boundsSaveTimer?.Stop();
        _reflowTimer?.Stop();
        _logCoalesceTimer?.Stop();
        Volatile.Write(ref _logCoalescePending, 0);
        _toastTimer?.Stop();
        GlobalToast.IsOpen = false;
        AppDialogs.DismissActiveDialog();
        ShellFileDialogCom.DismissActiveDialog();
        if (ContentFrame.Content is NodesView nv)
            _savedNodesSubTab = nv.ActiveSubTab;
        if (ContentFrame.Content is ConnectionsView cv)
            cv.SetPollingActive(false, clearCache: true);

        var prevCacheSize = ContentFrame.CacheSize;
        ContentFrame.CacheSize = 0;
        ContentFrame.BackStack.Clear();
        ContentFrame.Content = null;
        ContentFrame.CacheSize = prevCacheSize > 0 ? prevCacheSize : 2;
        AppTitleBar.IsBackButtonEnabled = false;
    }

    public void RestoreAndActivate(string? requestedTab = null)
    {
        var wasDeepSleeping = _isDeepSleeping || ContentFrame.Content == null;
        var needsDisplayReconcile = _pendingDisplayReconcileOnRestore;
        _pendingDisplayReconcileOnRestore = false;
        _isDeepSleeping = false;
        _isHiddenInTray = false;
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        var wasMax = _wasMaximizedBeforeHide;
        if (!wasMax && !Win32Native.IsZoomed(hwnd))
            ClampWindowToCurrentMonitorWorkArea(clampPosition: needsDisplayReconcile);
        var showCmd = Win32Native.IsIconic(hwnd)
            ? Win32Native.SW_RESTORE
            : (wasMax ? Win32Native.SW_SHOWMAXIMIZED : Win32Native.SW_SHOW);
        _wasMaximizedBeforeHide = false;
        Win32Native.ShowWindow(hwnd, showCmd);
        Win32Native.SetForegroundWindow(hwnd);
        Activate();
        if (!string.IsNullOrWhiteSpace(requestedTab))
        {
            NavigateToTab(requestedTab, isInitial: wasDeepSleeping);
        }
        else if (wasDeepSleeping)
        {
            var restoreTab = _activeTab == "nodes" && string.Equals(_savedNodesSubTab, "groups", StringComparison.OrdinalIgnoreCase)
                ? "groups"
                : _activeTab;
            NavigateToTab(restoreTab, isInitial: true);
        }
        else
        {
            if (ContentFrame.Content is ConnectionsView cv)
                cv.SetPollingActive(true);
            _ = RefreshShellAndActiveTabAsync();
        }
        ScheduleCrossMonitorReflow(clampToWorkArea: !wasMax && !Win32Native.IsZoomed(hwnd), clampPosition: needsDisplayReconcile, forcePageRelayout: true);
    }

    public void DestroyForShutdown()
    {
        if (_allowRealDestroy) return;
        _allowRealDestroy = true;
        _isDeepSleeping = false;
        SaveWindowBoundsNow();
        _boundsSaveTimer?.Stop();
        _reflowTimer?.Stop();
        _logCoalesceTimer?.Stop();
        Volatile.Write(ref _logCoalescePending, 0);
        _toastTimer?.Stop();
        AppDialogs.DismissActiveDialog();
        ShellFileDialogCom.DismissActiveDialog();
        if (ContentFrame.Content is ConnectionsView cv)
            cv.SetPollingActive(false, clearCache: true);
        // Move focus away from any TextBox/AutoSuggestBox before closing to avoid WinUI 3 teardown AV (0xc0000005)
        try { RootGrid.Focus(FocusState.Programmatic); } catch { }
        if (_highContrastSubscribed)
        {
            try { _a11ySettings.HighContrastChanged -= OnHighContrastChanged; } catch { }
            _highContrastSubscribed = false;
        }
        if (_subclassInstalled && _hwnd != 0)
        {
            try { Win32Native.RemoveWindowSubclass(_hwnd, _wndSubclassDelegate, DpiSubclassId); } catch { }
            _subclassInstalled = false;
        }
        if (_xamlRootSubscribed && RootGrid.XamlRoot != null)
        {
            try { RootGrid.XamlRoot.Changed -= OnXamlRootChanged; } catch { }
            _xamlRootSubscribed = false;
        }
        App.CurrentApp.PowerStateChanged -= OnAppPowerStateChanged;
        _ctrl.StateChanged -= OnControllerStateChanged;
        _ctrl.TrafficUpdated -= OnControllerTrafficUpdated;
        _ctrl.LogAdded -= OnControllerLogAdded;
        _ctrl.ToastRequested -= OnControllerToastRequested;
        ContentFrame.CacheSize = 0;
        ContentFrame.BackStack.Clear();
        ContentFrame.Content = null;
        try { Close(); } catch { }
    }
}
