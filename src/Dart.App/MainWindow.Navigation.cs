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
            VirtualKey.Number6 => "dns",
            VirtualKey.Number7 => "logs",
            VirtualKey.Number8 => "tools",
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

        ThemeDropDownBtn.Visibility = expandedVis;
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
}
