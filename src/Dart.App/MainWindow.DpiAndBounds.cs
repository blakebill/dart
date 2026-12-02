using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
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

public sealed partial class MainWindow
{
    private static readonly ConcurrentDictionary<nint, MainWindow> SubclassedWindows = new();

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static unsafe nint NativeWindowSubclassProc(nint hWnd, uint uMsg, nuint wParam, nint lParam, nuint uIdSubclass, nuint dwRefData)
    {
        if (uMsg == Win32Native.WM_NCDESTROY)
        {
            if (SubclassedWindows.TryRemove(hWnd, out var closing))
                closing._subclassInstalled = false;
            Win32Native.RemoveWindowSubclass(hWnd, &NativeWindowSubclassProc, uIdSubclass);
            return Win32Native.DefSubclassProc(hWnd, uMsg, wParam, lParam);
        }

        if (SubclassedWindows.TryGetValue(hWnd, out var win))
            return win.OnWindowSubclassProc(hWnd, uMsg, wParam, lParam, uIdSubclass, dwRefData);

        return Win32Native.DefSubclassProc(hWnd, uMsg, wParam, lParam);
    }

    private void ConfigureAppWindow()
    {
        try
        {
            _hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);

            // Install PerMonitorV2 subclass BEFORE resizing so WM_GETMINMAXINFO & WM_DPICHANGED adapt seamlessly across 100% <-> 200% monitors
            if (_hwnd != 0 && !_subclassInstalled)
            {
                SubclassedWindows[_hwnd] = this;
                unsafe
                {
                    _subclassInstalled = Win32Native.SetWindowSubclass(_hwnd, &NativeWindowSubclassProc, DpiSubclassId, 0);
                }
                if (!_subclassInstalled)
                    SubclassedWindows.TryRemove(_hwnd, out _);
            }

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

                    Win32Native.GetInvisibleFrameMargins(_hwnd, out var bL, out var bT, out var bR, out var bB);
                    var maxOuterW = work.Width + bL + bR;
                    var maxOuterH = work.Height + bT + bB;
                    var clampedW = Math.Clamp(physW, Math.Min(physMinW, maxOuterW), maxOuterW);
                    var clampedH = Math.Clamp(physH, Math.Min(physMinH, maxOuterH), maxOuterH);
                    var minOuterX = work.X - bL;
                    var maxOuterX = Math.Max(minOuterX, work.X + work.Width + bR - clampedW);
                    var minOuterY = work.Y - bT;
                    var maxOuterY = Math.Max(minOuterY, work.Y + work.Height + bB - clampedH);
                    var clampedX = Math.Clamp(savedX, minOuterX, maxOuterX);
                    var clampedY = Math.Clamp(savedY, minOuterY, maxOuterY);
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
                    // Defer HideToTray by one dispatcher tick so Windows/WinUI finishes unwinding the
                    // Close caption button's pointer-release state before SW_HIDE; avoids stuck red hover.
                    _dispatcher.TryEnqueue(() =>
                    {
                        if (!_allowRealDestroy && !_isHiddenInTray)
                            _onCloseToTrayRequested();
                    });
                }
            };
        }
        catch { }
    }

    private nint OnWindowSubclassProc(nint hWnd, uint uMsg, nuint wParam, nint lParam, nuint uIdSubclass, nuint dwRefData)
    {
        try
        {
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
                            var mi = new Win32Native.MONITORINFO { cbSize = (uint)Unsafe.SizeOf<Win32Native.MONITORINFO>() };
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
                {
                    ScheduleCrossMonitorReflow(clampToWorkArea: needsClamp, clampPosition: false, forcePageRelayout: needsClamp);
                    EnsureXamlBridgeMatchesClientRect(forceWmSize: false);
                });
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
                    var mi = new Win32Native.MONITORINFO { cbSize = (uint)Unsafe.SizeOf<Win32Native.MONITORINFO>() };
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
                !Win32Native.TryIsWindowArranged(_hwnd) &&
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
                    Win32Native.GetInvisibleFrameMargins(_hwnd, out var bL, out var bT, out var bR, out var bB);
                    targetW = Math.Min(targetW, work.Width + bL + bR);
                    targetH = Math.Min(targetH, work.Height + bT + bB);
                    if (!_inSizeMove)
                    {
                        var minOuterX = work.X - bL;
                        var maxOuterX = Math.Max(minOuterX, work.X + work.Width + bR - targetW);
                        var minOuterY = work.Y - bT;
                        var maxOuterY = Math.Max(minOuterY, work.Y + work.Height + bB - targetH);
                        targetX = Math.Clamp(targetX, minOuterX, maxOuterX);
                        targetY = Math.Clamp(targetY, minOuterY, maxOuterY);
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

        ScheduleCrossMonitorReflow(clampToWorkArea: !_inSizeMove, clampPosition: !_inSizeMove, forcePageRelayout: true, resyncBridge: true);
    }

    private void OnXamlRootChanged(XamlRoot sender, XamlRootChangedEventArgs args)
    {
        if (Math.Abs(sender.RasterizationScale - _lastRasterizationScale) > 0.005)
        {
            _lastRasterizationScale = sender.RasterizationScale;
            // Re-sync WinUI TitleBar drag regions & force two-stage reflow once new DPI settles
            try { SetTitleBar(AppTitleBar); } catch { }
            ScheduleCrossMonitorReflow(clampToWorkArea: !_inSizeMove, clampPosition: !_inSizeMove, forcePageRelayout: true, resyncBridge: true);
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

        if (resyncBridge)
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
    /// across monitors with different DPI scales or snapping via Windows Snap Layouts / Win+Arrow can
    /// leave the internal DesktopChildSiteBridge / XAML ContentSite smaller than the client rect.
    /// Synchronizes child HWNDs and replays WM_SIZE without modifying outer HWND bounds (preserving Snap Groups).
    /// </summary>
    private void ResyncXamlContentSiteAfterDpiChange()
    {
        if (_allowRealDestroy || IsHiddenInTray || _hwnd == 0) return;
        try
        {
            if (Win32Native.IsZoomed(_hwnd))
            {
                Win32Native.SetWindowPos(
                    _hwnd, 0, 0, 0, 0, 0,
                    Win32Native.SWP_NOMOVE | Win32Native.SWP_NOSIZE | Win32Native.SWP_NOZORDER |
                    Win32Native.SWP_NOACTIVATE | Win32Native.SWP_FRAMECHANGED);
            }
        }
        catch { }

        EnsureXamlBridgeMatchesClientRect(forceWmSize: true);
    }

    private void EnsureXamlBridgeMatchesClientRect(bool forceWmSize)
    {
        if (_allowRealDestroy || IsHiddenInTray || _hwnd == 0 || Win32Native.IsIconic(_hwnd)) return;
        try
        {
            if (!Win32Native.GetClientRect(_hwnd, out var cr) || cr.Right <= 0 || cr.Bottom <= 0)
                return;

            var scale = RootGrid.XamlRoot?.RasterizationScale is > 0
                ? RootGrid.XamlRoot.RasterizationScale
                : (Math.Max(96u, Win32Native.GetDpiForWindow(_hwnd)) / 96.0);

            var bridge = Win32Native.FindWindowExW(_hwnd, 0, "Microsoft.UI.Content.DesktopChildSiteBridge", null);
            var bridgeMismatch = false;
            if (bridge != 0 && Win32Native.GetClientRect(bridge, out var br))
            {
                bridgeMismatch = Math.Abs(br.Right - cr.Right) > 2 || Math.Abs(br.Bottom - cr.Bottom) > 2;
            }

            var xamlW = RootGrid.ActualWidth * scale;
            var xamlH = RootGrid.ActualHeight * scale;
            var sizeMismatch = bridgeMismatch ||
                Math.Abs(xamlW - cr.Right) > 2.5 ||
                Math.Abs(xamlH - cr.Bottom) > 2.5;

            if (!forceWmSize && !sizeMismatch)
                return;

            if (bridge != 0)
            {
                Win32Native.SetWindowPos(
                    bridge, 0, 0, 0, cr.Right, cr.Bottom,
                    Win32Native.SWP_NOZORDER | Win32Native.SWP_NOACTIVATE);
            }

            var ncInput = Win32Native.FindWindowExW(_hwnd, 0, "InputNonClientPointerSource", null);
            if (ncInput != 0)
            {
                Win32Native.SetWindowPos(
                    ncInput, 0, 0, 0, cr.Right, cr.Bottom,
                    Win32Native.SWP_NOZORDER | Win32Native.SWP_NOACTIVATE);
            }

            var lp = (nint)(((cr.Bottom & 0xFFFF) << 16) | (cr.Right & 0xFFFF));
            var sizeType = Win32Native.IsZoomed(_hwnd) ? Win32Native.SIZE_MAXIMIZED : Win32Native.SIZE_RESTORED;
            Win32Native.SendMessageW(_hwnd, Win32Native.WM_SIZE, sizeType, lp);

            try { SetTitleBar(AppTitleBar); } catch { }
            ApplyFullLayoutReflow(forcePageRelayout: true);
        }
        catch { }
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
            // after an intermediate DPI transition or Snap/Unsnap frame when logicalW is wide enough for Expanded.
            if (logicalW >= MainNav.ExpandedModeThresholdWidth && !_userManuallyCollapsedPane)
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
            if (Win32Native.IsZoomed(_hwnd) || Win32Native.IsIconic(_hwnd) || Win32Native.TryIsWindowArranged(_hwnd))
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

            Win32Native.GetInvisibleFrameMargins(_hwnd, out var bL, out var bT, out var bR, out var bB);
            var maxOuterW = work.Width + bL + bR;
            var maxOuterH = work.Height + bT + bB;
            newW = Math.Min(Math.Max(1, newW), maxOuterW);
            newH = Math.Min(Math.Max(1, newH), maxOuterH);

            var visLeft = pos.X + bL;
            var visTop = pos.Y + bT;
            var visW = Math.Max(1, newW - bL - bR);
            var visH = Math.Max(1, newH - bT - bB);

            var newX = pos.X;
            var newY = pos.Y;
            var offScreen = visLeft + visW <= work.X + 80 || visLeft >= work.X + work.Width - 80 ||
                            visTop < work.Y || visTop >= work.Y + work.Height - 60;
            if (clampPosition || offScreen || newW != sz.Width || newH != sz.Height)
            {
                var clampedVisX = Math.Clamp(visLeft, work.X, Math.Max(work.X, work.X + work.Width - visW));
                var clampedVisY = Math.Clamp(visTop, work.Y, Math.Max(work.Y, work.Y + work.Height - visH));
                newX = clampedVisX - bL;
                newY = clampedVisY - bT;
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
                        forcePageRelayout: true,
                        resyncBridge: displayOrDpiChanged);
                }
            }
        }
        catch { }

        if (args.DidSizeChange)
        {
            if (_snapBridgeSyncTimer == null)
            {
                _snapBridgeSyncTimer = DispatcherQueue.CreateTimer();
                _snapBridgeSyncTimer.Interval = TimeSpan.FromMilliseconds(60);
                _snapBridgeSyncTimer.IsRepeating = false;
                _snapBridgeSyncTimer.Tick += (_, _) =>
                {
                    if (_allowRealDestroy || IsHiddenInTray || _inSizeMove) return;
                    EnsureXamlBridgeMatchesClientRect(forceWmSize: false);
                    NotifyActivePageViewport(forceRelayout: false);
                };
            }
            _snapBridgeSyncTimer.Start();
        }

        // Track user-chosen logical dimensions ONLY during genuine same-DPI unarranged Restored resizes
        if (!_isApplyingDpiResize && !displayOrDpiChanged && args.DidSizeChange &&
            !Win32Native.TryIsWindowArranged(_hwnd) &&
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
}
