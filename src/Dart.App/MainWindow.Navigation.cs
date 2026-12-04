using Dart.App.Helpers;
using Dart.App.Views;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Navigation;
using Windows.UI.Core;
using VirtualKey = Windows.System.VirtualKey;

namespace Dart.App;

public sealed partial class MainWindow
{
    // ==================== RESPONSIVE GUTTERS, VERTICAL ADAPTATION & NAVIGATION PANE ====================
    private void OnRootGridSizeChanged(object sender, SizeChangedEventArgs e)
    {
        ApplyResponsiveShellMetrics(e.NewSize.Width, e.NewSize.Height, force: false);
        NotifyActivePageViewport(forceRelayout: false);
    }

    private void OnWorkspaceScrollSizeChanged(object sender, SizeChangedEventArgs e)
    {
        // Ignore narrow scrollbar appearance/disappearance width jitter during NavigationThemeTransition
        // so LayoutTransition is never cancelled mid-flight by a 12px scrollbar toggle.
        if (Environment.TickCount64 - _lastNavTick < UiKit.EntranceSettleWindowMs &&
            _lastWorkspaceScrollWidth > 0 &&
            Math.Abs(e.NewSize.Width - _lastWorkspaceScrollWidth) <= 20)
        {
            return;
        }
        _lastWorkspaceScrollWidth = e.NewSize.Width;
        NotifyActivePageViewport(forceRelayout: false);
    }

    internal ScrollViewer HostScrollViewer => WorkspaceScroll;

    internal double CurrentContentViewportWidth =>
        ContentFrame.ActualWidth > 0
            ? ContentFrame.ActualWidth
            : (WorkspaceScroll.ActualWidth > 0
                ? Math.Max(320, WorkspaceScroll.ActualWidth - (RootGrid.ActualWidth is > 0 and < 680 ? 24.0 : 48.0))
                : Math.Max(320, _lastRestoredLogicalW - (_sidebarCollapsed ? 72.0 : 260.0) - (_lastRestoredLogicalW < 680 ? 24.0 : 48.0)));

    internal (double Width, double Height) CurrentContentViewportMetrics
    {
        get
        {
            var availW = CurrentContentViewportWidth;
            var availH = WorkspaceScroll.ActualHeight > 0
                ? Math.Max(200, WorkspaceScroll.ActualHeight - WorkspaceScroll.Padding.Top - WorkspaceScroll.Padding.Bottom)
                : Math.Max(200, (RootGrid.ActualHeight > 0 ? RootGrid.ActualHeight : _lastRestoredLogicalH) - 128);
            return (availW, availH);
        }
    }

    private void NotifyActivePageViewport(bool forceRelayout = false)
    {
        if (CurrentShellPage is not { } page) return;
        var (availW, availH) = CurrentContentViewportMetrics;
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
        if (args.DisplayMode == NavigationViewDisplayMode.Expanded && !_userManuallyCollapsedPane && !sender.IsPaneOpen)
            sender.IsPaneOpen = true;
        _sidebarCollapsed = !sender.IsPaneOpen || args.DisplayMode == NavigationViewDisplayMode.Minimal;
        SyncPaneCompactVisuals();
        ScheduleCrossMonitorReflow(clampToWorkArea: false, clampPosition: false, forcePageRelayout: true);
    }

    private void OnTitleBarPaneToggleRequested(TitleBar sender, object args)
    {
        MainNav.IsPaneOpen = !MainNav.IsPaneOpen;
        _userManuallyCollapsedPane = !MainNav.IsPaneOpen;
    }

    private void OnTitleBarBackRequested(TitleBar sender, object args) => TryGoBack();

    public bool TryGoBack()
    {
        if (!ContentFrame.CanGoBack) return false;
        if (WorkspaceScroll.VerticalOffset > 0.5)
            WorkspaceScroll.ChangeView(0, 0, null, disableAnimation: true);
        _lastNavTick = Environment.TickCount64;
        ContentFrame.GoBack();
        NotifyActivePageViewport();
        return true;
    }

    // ==================== KEYBOARD ACCELERATORS & F6 PANE TRAVERSAL (PDF pp. 44-47 & 1736-1744) ====================
    private void OnBackAcceleratorInvoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args) =>
        args.Handled = TryGoBack();

    private void OnSearchAcceleratorInvoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (CurrentShellPage?.FocusSearchBox() == true)
            args.Handled = true;
    }

    private void OnRefreshAcceleratorInvoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        _ = RefreshShellAndActiveTabAsync(forceImmediate: true);
    }

    private void OnNavDigitAcceleratorInvoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        var idx = (int)sender.Key - (int)VirtualKey.Number1;
        if ((uint)idx < 8)
        {
            args.Handled = true;
            NavigateCore(Tabs[idx].Key, subTab: null, recordBackStack: true);
        }
    }

    private void OnRootGridPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (e.GetCurrentPoint(RootGrid).Properties.IsXButton1Pressed && TryGoBack())
            e.Handled = true;
    }

    private void OnRootGridPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        // Per windows-apps-develop.pdf pp. 44-45: Explicit F6 / Shift+F6 pane cycling
        if (e.Key != VirtualKey.F6) return;

        var shiftDown = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift).HasFlag(CoreVirtualKeyStates.Down);
        Control? navTarget = MainNav.SelectedItem as Control ?? NavDashboard;
        Control? capsuleTarget = _sidebarCollapsed ? CompactProfileBtn : HeaderProfileDropDown;
        Control? contentTarget = ContentFrame.Content is DependencyObject contentRoot ? FindFirstFocusableControl(contentRoot) : null;

        var panes = new List<Control> { navTarget, capsuleTarget };
        if (contentTarget != null) panes.Add(contentTarget);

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
            cur = VisualTreeHelper.GetParent(cur);
        }
        return -1;
    }

    private static Control? FindFirstFocusableControl(DependencyObject parent)
    {
        var count = VisualTreeHelper.GetChildrenCount(parent);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is UIElement { Visibility: Visibility.Collapsed }) continue;
            if (child is Control { IsEnabled: true, IsTabStop: true } ctrl) return ctrl;
            if (FindFirstFocusableControl(child) is { } nested) return nested;
        }
        return null;
    }

    // ==================== FRAME & PAGE NAVIGATION ====================
    private void OnMainNavItemInvoked(NavigationView sender, NavigationViewItemInvokedEventArgs args)
    {
        if (ReferenceEquals(args.InvokedItemContainer, NavCompactTheme))
            ShowThemeFlyoutAt(NavCompactTheme, FlyoutPlacementMode.RightEdgeAlignedBottom);
    }

    private void OnMainNavSelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (!_suppressNavEvent && args.SelectedItem is NavigationViewItem { Tag: string tabKey })
            NavigateCore(tabKey, subTab: null, recordBackStack: true);
    }

    private void OnMainNavPaneOpening(NavigationView sender, object args) => SetSidebarCollapsedAndReflow(false);

    private void OnMainNavPaneClosing(NavigationView sender, NavigationViewPaneClosingEventArgs args) => SetSidebarCollapsedAndReflow(true);

    private void SetSidebarCollapsedAndReflow(bool collapsed)
    {
        _sidebarCollapsed = collapsed;
        SyncPaneCompactVisuals();
        ScheduleCrossMonitorReflow(clampToWorkArea: false, clampPosition: false, forcePageRelayout: false);
    }

    private void SyncPaneCompactVisuals()
    {
        var expandedVis = _sidebarCollapsed ? Visibility.Collapsed : Visibility.Visible;
        var compactVis = _sidebarCollapsed ? Visibility.Visible : Visibility.Collapsed;

        NavHeaderCore.Visibility = NavHeaderMonitor.Visibility = HeaderProfileDropDown.Visibility =
            CapsuleTextColumn.Visibility = ThemeDropDownBtn.Visibility = expandedVis;
        CompactProfileBtn.Visibility = NavCompactTheme.Visibility = compactVis;

        SidebarCapsuleDivider.Margin = _sidebarCollapsed ? new Thickness(4, 3, 4, 3) : new Thickness(2, 6, 2, 6);
        CapsuleTextColDef.Width = _sidebarCollapsed ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
        CapsuleGrid.ColumnSpacing = _sidebarCollapsed ? 0 : 8;
        SidebarPowerCapsule.Margin = _sidebarCollapsed ? new Thickness(4, 2, 4, 4) : new Thickness(6, 2, 6, 4);
        SidebarPowerCapsule.Padding = _sidebarCollapsed ? new Thickness(3) : new Thickness(8, 6, 8, 6);
        SidebarPowerCapsule.HorizontalAlignment = _sidebarCollapsed ? HorizontalAlignment.Center : HorizontalAlignment.Stretch;
        ApplyNavTooltips(_ctrl.Store.CurrentLanguage);
    }

    public void NavigateToTab(string tabKey) => NavigateToTab(tabKey, isInitial: false);

    private void NavigateToTab(string tabKey, bool isInitial)
    {
        var requestedGroupsSubTab = string.Equals(tabKey, "groups", StringComparison.OrdinalIgnoreCase);
        var normalized = requestedGroupsSubTab ? "nodes" : tabKey.ToLowerInvariant();
        if (FindTabIndex(normalized) < 0) normalized = "dashboard";

        NavigateCore(normalized, subTab: requestedGroupsSubTab ? "groups" : null, recordBackStack: !isInitial);
    }

    private void NavigateCore(string tabKey, string? subTab, bool recordBackStack)
    {
        var tabIdx = FindTabIndex(tabKey);
        var targetType = tabIdx >= 0 ? Tabs[tabIdx].PageType : typeof(DashboardView);

        // Check Content != null because EnterDeepSleep clears ContentFrame.Content without resetting CurrentSourcePageType!
        if (ContentFrame.Content != null && ContentFrame.CurrentSourcePageType == targetType)
        {
            if (tabKey == "nodes" && subTab != null && ContentFrame.Content is NodesView nv)
                nv.SetSubTab(subTab);
            _ = RefreshShellAndActiveTabAsync(forceImmediate: true);
            return;
        }

        // Reset vertical scroll before ContentFrame.Navigate so incoming NavigationThemeTransition
        // is not interrupted by a post-mount ChangeView + scrollbar toggle on Frame 1.
        if (WorkspaceScroll.VerticalOffset > 0.5)
            WorkspaceScroll.ChangeView(0, 0, null, disableAnimation: true);

        // Use WinUI 3's native NavigationThemeTransition (EntranceNavigationTransitionInfo)
        // for user tab navigation, and suppress only initial/silent restore navigations.
        _lastNavTick = Environment.TickCount64;
        if (recordBackStack)
        {
            NavigationTransitionInfo transition = UiKit.AreAnimationsEnabled()
                ? new EntranceNavigationTransitionInfo()
                : new SuppressNavigationTransitionInfo();
            ContentFrame.Navigate(targetType, subTab ?? "", transition);
        }
        else
        {
            ContentFrame.Navigate(targetType, subTab ?? "", new SuppressNavigationTransitionInfo());
            ContentFrame.BackStack.Clear();
            AppTitleBar.IsBackButtonEnabled = false;
        }
        NotifyActivePageViewport();
    }

    private void OnContentFrameNavigated(object sender, NavigationEventArgs e)
    {
        var tabKey = (e.Content as IShellPage)?.TabKey ?? "dashboard";
        _activeTab = tabKey;
        AppTitleBar.IsBackButtonEnabled = ContentFrame.CanGoBack;

        _suppressNavEvent = true;
        var navIdx = FindTabIndex(tabKey);
        if (navIdx >= 0 && !ReferenceEquals(MainNav.SelectedItem, _navItems[navIdx]))
            MainNav.SelectedItem = _navItems[navIdx];
        _suppressNavEvent = false;

        if (WorkspaceScroll.VerticalOffset > 0.5)
            WorkspaceScroll.ChangeView(0, 0, null, disableAnimation: true);
        ApplyStaticLabels(_ctrl.Store.CurrentLanguage);

        DispatcherQueue.TryEnqueue(() =>
        {
            if (!_allowRealDestroy && !IsHiddenInTray)
                _ = RefreshShellAndActiveTabAsync();
        });
    }

    private void OnContentFrameNavigationFailed(object sender, NavigationFailedEventArgs e)
    {
        e.Handled = true;
        _ctrl.Core.AppendGuiLog($"Page navigation failed ({e.SourcePageType.Name}): {e.Exception?.Message}");
        ShowToast(e.Exception?.Message ?? "Navigation failed", isError: true);
    }
}
