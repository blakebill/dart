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

    private static void SetToolTipIfChanged(DependencyObject target, string? tip)
    {
        var current = ToolTipService.GetToolTip(target) as string;
        if (string.Equals(current, tip, StringComparison.Ordinal))
            return;
        ToolTipService.SetToolTip(target, tip);
    }

    private void ApplyNavTooltips(string lang)
    {
        var isEn = string.Equals(lang, "en", StringComparison.OrdinalIgnoreCase);
        var idx = 1;
        foreach (var key in new[] { "dashboard", "nodes", "subs", "rules", "conns", "dns", "logs", "tools" })
        {
            if (_navMap.TryGetValue(key, out var item) && item.Content is string label)
            {
                // Only attach ToolTipService in collapsed icon-only rail mode.
                // In expanded mode, attaching tooltips to sibling NavigationViewItems causes WinUI 3's
                // zero-delay tooltip handoff to synchronously destroy/recreate windowed Popup HWNDs on
                // every PointerEntered once any tooltip opens, making sidebar hover highlight lag behind
                // the cursor. Full labels are already visible and AcceleratorKey stays exposed to UIA.
                SetToolTipIfChanged(item, _sidebarCollapsed ? $"{label} (Ctrl+{idx})" : null);
            }
            idx++;
        }

        var settingsLabel = I18n.T("nav.settings", lang);
        if (!string.Equals(NavSettingsLabel.Text, settingsLabel, StringComparison.Ordinal))
            NavSettingsLabel.Text = settingsLabel;
        AutomationProperties.SetName(NavSettings, settingsLabel);
        SetToolTipIfChanged(NavSettings, _sidebarCollapsed ? $"{settingsLabel} (Ctrl+,)" : null);

        var themeName = isEn ? "Appearance Theme" : "外观主题";
        var themeTip = isEn ? "Switch Appearance Theme (Alt+T)" : "切换外观主题 (Alt+T)";
        NavCompactTheme.Content = themeName;
        AutomationProperties.SetName(NavCompactTheme, themeName);
        SetToolTipIfChanged(NavCompactTheme, _sidebarCollapsed ? themeTip : null);
        SetToolTipIfChanged(ThemeDropDownBtn, themeTip);
        AutomationProperties.SetName(ThemeDropDownBtn, themeName);

        var profileTip = string.IsNullOrEmpty(_activeProfileLabel)
            ? (isEn ? "Switch Active Profile (Alt+M)" : "切换当前配置订阅 (Alt+M)")
            : (isEn ? $"Profile: {_activeProfileLabel} (Alt+M)" : $"当前配置：{_activeProfileLabel} (Alt+M)");
        SetToolTipIfChanged(HeaderProfileDropDown, profileTip);
        SetToolTipIfChanged(CompactProfileBtn, profileTip);
        AutomationProperties.SetName(HeaderProfileDropDown, isEn ? "Active Profile" : "当前配置订阅");
        AutomationProperties.SetName(CompactProfileBtn, isEn ? "Switch Active Profile" : "切换当前配置订阅");
    }

    public void ApplyLanguageImmediately(string lang)
    {
        var isEn = string.Equals(lang, "en", StringComparison.OrdinalIgnoreCase);
        ApplyStaticLabels(lang);

        var running = _ctrl.Core.IsRunning;
        var tunOn = running && _ctrl.Store.GetSettings().EnableTun;
        var nextStatus = !running
            ? I18n.T("status.stopped", lang)
            : (tunOn ? (isEn ? "Running · Dart TUN" : "运行中 · Dart TUN") : I18n.T("status.running", lang));
        if (!string.Equals(SidebarStatusText.Text, nextStatus, StringComparison.Ordinal))
            SidebarStatusText.Text = nextStatus;

        var powerLabel = I18n.T(running ? "power.stop" : "power.start", lang);
        SetToolTipIfChanged(PowerBtn, $"{powerLabel} (Alt+P)");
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
            NavDns.Content = isEn ? "DNS" : "DNS 记录";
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
            "dns" => isEn ? "DNS Records" : "DNS 记录",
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
        catch (OperationSupersededException) { }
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
        if (!string.Equals(HeaderProfileText.Text, _activeProfileLabel, StringComparison.Ordinal))
            HeaderProfileText.Text = _activeProfileLabel;

        var profileTip = isEn
            ? $"Profile: {_activeProfileLabel} (Alt+M)"
            : $"当前配置：{_activeProfileLabel} (Alt+M)";
        SetToolTipIfChanged(HeaderProfileDropDown, profileTip);
        SetToolTipIfChanged(CompactProfileBtn, profileTip);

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
                    catch (OperationSupersededException) { }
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
}
