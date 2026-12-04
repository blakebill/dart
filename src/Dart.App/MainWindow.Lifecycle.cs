using Dart.App.Dialogs;
using Dart.App.Helpers;
using Dart.App.Views;
using Dart.Core.Localization;
using Dart.Core.Models;
using Dart.Core.SystemIntegration;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace Dart.App;

public sealed partial class MainWindow
{
    public async Task RefreshShellAndActiveTabAsync()
    {
        if (IsHiddenInTray || _allowRealDestroy) return;
        var myVersion = ++_refreshVersion;

        try
        {
            var lang = _ctrl.Store.CurrentLanguage;
            var isEn = string.Equals(lang, "en", StringComparison.OrdinalIgnoreCase);
            ApplyStaticLabels(lang);

            var queryAllGroups = _activeTab == "nodes" ||
                                 _ctrl.LastRuntimeStatus is not { Running: true } ||
                                 (_ctrl.Core.IsRunning && (_ctrl.LastRuntimeStatus.AutoNow == null || _ctrl.LastRuntimeStatus.SmartNow == null || _ctrl.LastRuntimeStatus.FallbackNow == null));
            var connSnapTask = _ctrl.Core.IsRunning ? _ctrl.Connections.GetSnapshotAsync() : null;
            var st = await _ctrl.GetRuntimeStatusAsync(queryAllGroups);
            if (myVersion != _refreshVersion || IsHiddenInTray || _allowRealDestroy) return;

            SyncHeaderProfileMenu(st.ActiveProfileId, lang);

            var activeColor = !st.Running
                ? UiKit.MutedGray
                : (st.TunOn ? UiKit.AccessibleAccentColor() : UiKit.AccessibleSuccessColor());
            SidebarStatusDot.Fill = UiKit.BrushOf(activeColor);

            var nextStatusText = !st.Running
                ? I18n.T("status.stopped", lang)
                : (st.TunOn ? (isEn ? "Running · Dart TUN" : "运行中 · Dart TUN") : I18n.T("status.running", lang));
            if (!string.Equals(SidebarStatusText.Text, nextStatusText, StringComparison.Ordinal))
                SidebarStatusText.Text = nextStatusText;

            var powerLabel = I18n.T(st.Running ? "power.stop" : "power.start", lang);
            var nextPowerGlyph = st.Running ? "\uE71A" : "\uE768";
            if (!string.Equals(PowerBtnIcon.Glyph, nextPowerGlyph, StringComparison.Ordinal))
                PowerBtnIcon.Glyph = nextPowerGlyph;
            SetToolTipIfChanged(PowerBtn, $"{powerLabel} (Alt+P)");
            AutomationProperties.SetName(PowerBtn, powerLabel);
            var nextPowerStyle = st.Running ? null : UiKit.TryGetStyle("AccentButtonStyle");
            if (!ReferenceEquals(PowerBtn.Style, nextPowerStyle))
                PowerBtn.Style = nextPowerStyle;

            if (!st.Running)
            {
                const string zeroRate = "↓ 0 B/s · ↑ 0 B/s";
                if (!string.Equals(SidebarMiniRateText.Text, zeroRate, StringComparison.Ordinal))
                    SidebarMiniRateText.Text = zeroRate;
                if (NavConnsBadge.Visibility != Visibility.Collapsed)
                    NavConnsBadge.Visibility = Visibility.Collapsed;
            }
            else
            {
                if (_ctrl.LastDnsSnapshot == null)
                    _ = _ctrl.PrewarmLiveViewCachesAsync();
                var snap = connSnapTask != null ? await connSnapTask : await _ctrl.Connections.GetSnapshotAsync();
                if (myVersion != _refreshVersion || IsHiddenInTray || _allowRealDestroy) return;
                if (snap.TotalConnections > 0)
                {
                    if (NavConnsBadge.Value != snap.TotalConnections)
                        NavConnsBadge.Value = snap.TotalConnections;
                    if (NavConnsBadge.Visibility != Visibility.Visible)
                        NavConnsBadge.Visibility = Visibility.Visible;
                }
                else
                {
                    if (NavConnsBadge.Visibility != Visibility.Collapsed)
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
            var lang = _ctrl.Store.CurrentLanguage;
            if (!_sidebarCollapsed)
            {
                var nextRate = $"↓ {I18n.FormatRate(sample.Down)} · ↑ {I18n.FormatRate(sample.Up)}";
                if (!string.Equals(SidebarMiniRateText.Text, nextRate, StringComparison.Ordinal))
                    SidebarMiniRateText.Text = nextRate;
            }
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
        if (isError && !string.IsNullOrWhiteSpace(message))
        {
            lock (_errorToastHistory)
            {
                if (_errorToastHistory.Count < 32)
                    _errorToastHistory.Add(message);
            }
        }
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
        ScheduleCaptionButtonHoverReset(hwnd);
    }

    public void HideToTray()
    {
        _isHiddenInTray = true;
        _toastTimer?.Stop();
        GlobalToast.IsOpen = false;
        AppDialogs.DismissActiveDialog();
        ShellFileDialogCom.DismissActiveDialog();
        _ctrl.Connections.TrimForBackground();
        if (CachedNodesViewRef != null && CachedNodesViewRef.TryGetTarget(out var cachedNv))
            cachedNv.TrimForBackground();
        if (ContentFrame.Content is ConnectionsView cv)
            cv.SetPollingActive(false, clearCache: true);
        else if (ContentFrame.Content is DnsView dv)
            dv.SetPollingActive(false);
        try { RootGrid.Focus(FocusState.Programmatic); } catch { }
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        _wasMaximizedBeforeHide = hwnd != 0 && Win32Native.IsZoomed(hwnd);
        _wasArrangedBeforeHide = hwnd != 0 && Win32Native.TryIsWindowArranged(hwnd);
        _snapBridgeSyncTimer?.Stop();
        ResetCaptionButtonHoverState(hwnd, repaintFrame: false);
        Win32Native.ShowWindow(hwnd, Win32Native.SW_HIDE);
    }

    private static void ResetCaptionButtonHoverState(nint hwnd, bool repaintFrame)
    {
        if (hwnd == 0) return;
        try
        {
            // Clear stuck DWM / WinUI AppWindowTitleBar caption-button hover state (WindowsAppSDK #12232)
            // that occurs when hiding to tray while the pointer is still over HTCLOSE.
            Win32Native.SendMessageW(hwnd, Win32Native.WM_CANCELMODE, 0, 0);
            Win32Native.SendMessageW(hwnd, Win32Native.WM_NCMOUSEMOVE, Win32Native.HTNOWHERE, 0);
            Win32Native.SendMessageW(hwnd, Win32Native.WM_NCMOUSELEAVE, 0, 0);
            Win32Native.SendMessageW(hwnd, Win32Native.WM_MOUSELEAVE, 0, 0);

            nint child = 0;
            for (var i = 0; i < 32; i++)
            {
                child = Win32Native.FindWindowExW(hwnd, child, null, null);
                if (child == 0) break;
                Win32Native.PostMessageW(child, Win32Native.WM_NCMOUSELEAVE, 0, 0);
                Win32Native.PostMessageW(child, Win32Native.WM_MOUSELEAVE, 0, 0);
            }

            if (repaintFrame)
            {
                Win32Native.SetWindowPos(
                    hwnd, 0, 0, 0, 0, 0,
                    Win32Native.SWP_NOMOVE | Win32Native.SWP_NOSIZE | Win32Native.SWP_NOZORDER |
                    Win32Native.SWP_NOACTIVATE | Win32Native.SWP_FRAMECHANGED);
                Win32Native.RedrawWindow(hwnd, 0, 0, Win32Native.RDW_FRAME | Win32Native.RDW_INVALIDATE);
            }
        }
        catch { }
    }

    private void ScheduleCaptionButtonHoverReset(nint hwnd)
    {
        if (hwnd == 0) return;
        ResetCaptionButtonHoverState(hwnd, repaintFrame: true);
        _dispatcher.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            if (!_allowRealDestroy && !_isHiddenInTray && hwnd != 0)
                ResetCaptionButtonHoverState(hwnd, repaintFrame: true);
        });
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
        _snapBridgeSyncTimer?.Stop();
        _logCoalesceTimer?.Stop();
        Volatile.Write(ref _logCoalescePending, 0);
        _toastTimer?.Stop();
        GlobalToast.IsOpen = false;
        AppDialogs.DismissActiveDialog();
        ShellFileDialogCom.DismissActiveDialog();
        if (ContentFrame.Content is NodesView nv)
            _savedNodesSubTab = nv.ActiveSubTab;
        if (CachedNodesViewRef != null && CachedNodesViewRef.TryGetTarget(out var cachedNv))
            cachedNv.TrimForBackground();
        if (ContentFrame.Content is ConnectionsView cv)
            cv.SetPollingActive(false, clearCache: true);
        else if (ContentFrame.Content is DnsView dv)
            dv.SetPollingActive(false);

        var prevCacheSize = ContentFrame.CacheSize;
        ContentFrame.CacheSize = 0;
        ContentFrame.BackStack.Clear();
        ContentFrame.Content = null;
        ContentFrame.CacheSize = prevCacheSize > 0 ? prevCacheSize : 4;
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
        var wasArranged = _wasArrangedBeforeHide;
        _wasArrangedBeforeHide = false;
        var skipClamp = wasMax || wasArranged || Win32Native.IsZoomed(hwnd) || Win32Native.TryIsWindowArranged(hwnd);
        if (!skipClamp)
            ClampWindowToCurrentMonitorWorkArea(clampPosition: needsDisplayReconcile);
        var showCmd = Win32Native.IsIconic(hwnd)
            ? Win32Native.SW_RESTORE
            : (wasMax ? Win32Native.SW_SHOWMAXIMIZED : Win32Native.SW_SHOW);
        _wasMaximizedBeforeHide = false;
        Win32Native.ShowWindow(hwnd, showCmd);
        Win32Native.SetForegroundWindow(hwnd);
        Activate();
        ScheduleCaptionButtonHoverReset(hwnd);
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
            else if (ContentFrame.Content is DnsView dv)
                dv.SetPollingActive(true);
            _ = RefreshShellAndActiveTabAsync();
        }
        ScheduleCrossMonitorReflow(clampToWorkArea: !skipClamp, clampPosition: needsDisplayReconcile, forcePageRelayout: true);
        _dispatcher.TryEnqueue(() => EnsureXamlBridgeMatchesClientRect(forceWmSize: false));
        _ = TryShowWhatsNewIfPendingAsync();
    }

    private async Task TryShowWhatsNewIfPendingAsync()
    {
        if (_whatsNewChecked || _allowRealDestroy || _isHiddenInTray || App.CurrentApp.IsUiSelfTestMode)
            return;
        if (RootGrid.XamlRoot == null)
            return;

        var entry = _ctrl.PeekPendingWhatsNew();
        if (entry == null)
        {
            _whatsNewChecked = true;
            return;
        }

        _whatsNewChecked = true;
        await Task.Delay(350);
        if (_allowRealDestroy || _isHiddenInTray || RootGrid.XamlRoot == null)
        {
            _whatsNewChecked = false;
            return;
        }

        var lang = _ctrl.Store.CurrentLanguage;
        var shown = await AppDialogs.ShowWhatsNewAsync(RootGrid.XamlRoot, entry, lang);
        if (shown)
            _ctrl.AcknowledgeWhatsNew(entry.Version);
        else
            _whatsNewChecked = false;
    }

    public void DestroyForShutdown()
    {
        if (_allowRealDestroy) return;
        _allowRealDestroy = true;
        _isDeepSleeping = false;
        SaveWindowBoundsNow();
        _boundsSaveTimer?.Stop();
        _reflowTimer?.Stop();
        _snapBridgeSyncTimer?.Stop();
        _logCoalesceTimer?.Stop();
        Volatile.Write(ref _logCoalescePending, 0);
        _toastTimer?.Stop();
        AppDialogs.DismissActiveDialog();
        ShellFileDialogCom.DismissActiveDialog();
        _ctrl.Connections.TrimForBackground();
        if (CachedNodesViewRef != null && CachedNodesViewRef.TryGetTarget(out var cachedNv))
            cachedNv.TrimForBackground();
        if (ContentFrame.Content is ConnectionsView cv)
            cv.SetPollingActive(false, clearCache: true);
        else if (ContentFrame.Content is DnsView dv)
            dv.SetPollingActive(false);
        // Move focus away from any TextBox/AutoSuggestBox before closing to avoid WinUI 3 teardown AV (0xc0000005)
        try { RootGrid.Focus(FocusState.Programmatic); } catch { }
        if (_highContrastSubscribed)
        {
            try { _a11ySettings.HighContrastChanged -= OnHighContrastChanged; } catch { }
            _highContrastSubscribed = false;
        }
        if (_subclassInstalled && _hwnd != 0)
        {
            SubclassedWindows.TryRemove(_hwnd, out _);
            try { unsafe { Win32Native.RemoveWindowSubclass(_hwnd, &NativeWindowSubclassProc, DpiSubclassId); } } catch { }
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
