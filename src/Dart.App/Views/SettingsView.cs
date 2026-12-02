using System.Diagnostics;
using Dart.App.Dialogs;
using Dart.App.Helpers;
using Dart.App.Services;
using Dart.Core.Localization;
using Dart.Core.Models;
using Dart.Core.Runtime;
using Dart.Core.SystemIntegration;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Navigation;
using Windows.UI;

namespace Dart.App.Views;

/// <summary>
/// Official Windows 11 Settings Page Pattern (windows-apps-develop.pdf pp. 2932-2936 & 3495-3500):
/// - SelectorBar category tabs
/// - Individual SettingsCards & Expander SettingsGroups on 4-epx grid
/// - Immediate ToggleSwitch & ComboBox application
/// - UIA LabeledBy & localized HelpText on every control
/// </summary>
public sealed partial class SettingsView : Page, IShellPage
{
    private DartController _ctrl = null!;
    private MainWindow _shell = null!;
    private AppUpdaterService _appUpdater = null!;
    private AppUpdateCheckResult? _lastUpdateCheck;
    private bool _isUpdatingApp;
    private bool _initialized;
    private bool _isActive;
    private bool _loading;
    private int _refreshSeq;
    private string? _lastLocalizedComboLang;

    private readonly SelectorBar _catBar = new();
    private readonly SelectorBarItem _catGeneralItem = new() { Tag = "general" };
    private readonly SelectorBarItem _catNetworkItem = new() { Tag = "network" };
    private readonly SelectorBarItem _catRoutingItem = new() { Tag = "routing" };
    private readonly SelectorBarItem _catAboutItem = new() { Tag = "about" };
    private string _activeCat = "general";
    private bool _suppressCatEvent;

    private readonly StackPanel _paneGeneral = new() { Spacing = 6 };
    private readonly StackPanel _paneNetwork = new() { Spacing = 6, Visibility = Visibility.Collapsed };
    private readonly StackPanel _paneRouting = new() { Spacing = 6, Visibility = Visibility.Collapsed };
    private readonly StackPanel _paneAbout = new() { Spacing = 6, Visibility = Visibility.Collapsed };

    private readonly ComboBox _langCombo = new() { Width = 176 };
    private readonly ComboBox _themeCombo = new() { Width = 176 };
    private Expander _startupExpander = null!;
    private readonly ToggleSwitch _autoLaunchSwitch = new();
    private readonly ToggleSwitch _silentStartSwitch = new();
    private readonly ToggleSwitch _autoProxySwitch = new();
    private readonly ToggleSwitch _notifySwitch = new();

    private Expander _portsExpander = null!;
    private readonly Border _portsSummaryBadge = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly NumberBox _mixedPortBox = new() { Width = 160, FontSize = 13, Minimum = 1, Maximum = 65535, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact };
    private readonly NumberBox _clashPortBox = new() { Width = 160, FontSize = 13, Minimum = 1, Maximum = 65535, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact };
    private readonly Button _applyPortsBtn = new() { MinWidth = 100, FontSize = 12.5, CornerRadius = new CornerRadius(6) };
    private readonly ToggleSwitch _ipv6Switch = new();
    private readonly ToggleSwitch _blockQuicSwitch = new();
    private Expander _tunExpander = null!;
    private readonly Border _tunSummaryBadge = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly ComboBox _tunStackCombo = new() { Width = 176 };
    private readonly ComboBox _tunMtuCombo = new() { Width = 176 };
    private readonly ToggleSwitch _tunStrictRouteSwitch = new();
    private readonly ToggleSwitch _builtinRulesSwitch = new();
    private readonly ComboBox _logLevelCombo = new() { Width = 176 };

    private Expander _smartExpander = null!;
    private readonly ComboBox _smartModeCombo = new() { Width = 180 };
    private readonly Button _smartRegionsBtn = new() { FontSize = 12.5, CornerRadius = new CornerRadius(6) };
    private readonly TextBox _testUrlBox = new() { MinWidth = 220, MaxWidth = 300, FontSize = 13 };
    private readonly Button _applyTestUrlBtn = new() { FontSize = 12.5, CornerRadius = new CornerRadius(6) };

    private readonly ToggleSwitch _useProfileDnsSwitch = new();
    private Expander _dnsExpander = null!;
    private readonly ToggleSwitch _dnsOverrideSwitch = new();
    private readonly TextBox _dnsRemoteBox = new() { MinWidth = 220, MaxWidth = 300, FontSize = 13 };
    private readonly TextBox _dnsLocalBox = new() { MinWidth = 220, MaxWidth = 300, FontSize = 13 };
    private readonly ComboBox _dnsStrategyCombo = new() { Width = 180 };
    private readonly Button _applyDnsBtn = new() { FontSize = 12.5, CornerRadius = new CornerRadius(6) };

    private readonly ComboBox _coreTypeCombo = new() { Width = 196 };
    private readonly TextBlock _coreVerText = new() { VerticalAlignment = VerticalAlignment.Center, FontSize = 12.5, Foreground = UiKit.SubtleTextBrush() };
    private readonly Button _coreManageBtn = new() { FontSize = 12.5, CornerRadius = new CornerRadius(6) };
    private readonly Button _geoManageBtn = new() { FontSize = 12.5, CornerRadius = new CornerRadius(6) };
    private readonly TextBlock _aboutVerText = new() { VerticalAlignment = VerticalAlignment.Center, FontSize = 12.5, Foreground = UiKit.SubtleTextBrush() };
    private readonly Button _whatsNewBtn = new() { FontSize = 12.5, CornerRadius = new CornerRadius(6) };
    private readonly Button _checkUpdateBtn = new() { CornerRadius = new CornerRadius(6) };
    private readonly ProgressRing _checkUpdateRing = new() { Width = 14, Height = 14, IsActive = false, Visibility = Visibility.Collapsed };
    private readonly TextBlock _checkUpdateLbl = new() { FontSize = 12.5 };
    private readonly Button _installUpdateBtn = new() { Visibility = Visibility.Collapsed, FontSize = 12.5, CornerRadius = new CornerRadius(6) };
    private readonly HyperlinkButton _homepageLink = new() { Content = "GitHub Repository", FontSize = 12.5 };
    private readonly InfoBar _updateInfoBar = new() { IsClosable = true, IsOpen = false, Visibility = Visibility.Collapsed };
    private readonly ProgressBar _updateProgressBar = new() { Minimum = 0, Maximum = 100, Value = 0, Visibility = Visibility.Collapsed, Margin = new Thickness(0, 2, 0, 8) };

    private readonly List<(string TitleZh, string TitleEn, string DescZh, string DescEn, TextBlock TitleLbl, TextBlock DescLbl, FrameworkElement? TargetCtrl)> _rowLabels = [];

    private static readonly (string Key, string Zh, string En)[] ThemeOptions =
    [
        ("system", "跟随系统", "Use system setting"),
        ("light", "浅色", "Light"),
        ("dark", "深色", "Dark")
    ];

    private static readonly (string Key, string Zh, string En)[] SmartModes =
    [
        ("balanced", "均衡选路", "Balanced"),
        ("latency", "低延迟优先", "Low Latency"),
        ("stable", "稳定性优先", "Stability First")
    ];

    private static readonly (string Key, string Zh, string En)[] CoreTypeOptions =
    [
        (AppConstants.CoreTypeFletch, "Fletch 专属内核", "Fletch Core"),
        (AppConstants.CoreTypeMihomo, "Mihomo 内核", "Mihomo Core")
    ];

    private static readonly (string Key, string Zh, string En)[] LogLevelOptions =
    [
        ("silent", "静默 (silent)", "Silent"),
        ("error", "错误 (error)", "Error"),
        ("warn", "警告 (warn)", "Warning"),
        ("info", "信息 (info)", "Info"),
        ("debug", "调试 (debug)", "Debug"),
        ("trace", "追踪 (trace)", "Trace")
    ];

    private static readonly (string Key, string Zh, string En)[] TunStackOptions =
    [
        ("gvisor", "用户态（推荐）", "Userspace (Safe)"),
        ("system", "系统内核（实验性）", "System (Experimental)")
    ];

    private static readonly (string Key, string Zh, string En)[] TunMtuOptions =
    [
        ("1500", "1500（标准兼容）", "1500 (Standard)"),
        ("9000", "9000（巨型帧高速）", "9000 (Jumbo Fast)")
    ];

    private static readonly (string Key, string Zh, string En)[] DnsStrategies =
    [
        ("prefer_ipv4", "IPv4 优先", "Prefer IPv4"),
        ("prefer_ipv6", "IPv6 优先", "Prefer IPv6"),
        ("ipv4_only", "仅 IPv4", "IPv4 Only"),
        ("ipv6_only", "仅 IPv6", "IPv6 Only")
    ];

    public string TabKey => "settings";

    public SettingsView()
    {
        InitializeComponent();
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
        return RefreshAsync();
    }

    public bool FocusSearchBox() => false;

    public void OnHostMetricsChanged(double viewportWidth, double viewportHeight, bool forceRelayout = false)
    {
        EnsureBuilt();
        if (viewportWidth <= 0) return;
        var narrow = viewportWidth < 700;
        var inputMinW = narrow ? 130.0 : 210.0;
        var inputMaxW = narrow ? 200.0 : 300.0;
        var comboW = narrow ? 136.0 : 176.0;
        var numW = narrow ? 116.0 : 160.0;
        _testUrlBox.MinWidth = inputMinW;
        _testUrlBox.MaxWidth = inputMaxW;
        _dnsRemoteBox.MinWidth = inputMinW;
        _dnsRemoteBox.MaxWidth = inputMaxW;
        _dnsLocalBox.MinWidth = inputMinW;
        _dnsLocalBox.MaxWidth = inputMaxW;
        _langCombo.Width = comboW;
        _themeCombo.Width = comboW;
        _smartModeCombo.Width = comboW;
        _dnsStrategyCombo.Width = comboW;
        _coreTypeCombo.Width = narrow ? 156.0 : 196.0;
        _logLevelCombo.Width = numW;
        _mixedPortBox.Width = numW;
        _clashPortBox.Width = numW;
    }

    private void NotifyShellThemeOrLanguageChanged()
    {
        _shell.ApplyConfiguredTheme();
        _ = _shell.RefreshShellAndActiveTabAsync();
    }

    private void EnsureBuilt()
    {
        if (_initialized) return;
        _ctrl ??= App.CurrentApp.Controller;
        _shell ??= App.CurrentApp.MainShell!;
        _appUpdater ??= new AppUpdaterService(_ctrl.Updates);
        _initialized = true;

        _catGeneralItem.Icon = UiKit.FluentIcon("\uE713", 16);
        _catNetworkItem.Icon = UiKit.FluentIcon("\uE968", 16);
        _catRoutingItem.Icon = UiKit.FluentIcon("\uE945", 16);
        _catAboutItem.Icon = UiKit.FluentIcon("\uE946", 16);
        foreach (var tabItem in new[] { _catGeneralItem, _catNetworkItem, _catRoutingItem, _catAboutItem })
        {
            tabItem.FontSize = 14;
            _catBar.Items.Add(tabItem);
        }
        _catBar.SelectedItem = _catGeneralItem;
        _catBar.SelectionChanged += (_, _) =>
        {
            if (_suppressCatEvent) return;
            if (_catBar.SelectedItem is SelectorBarItem { Tag: string cat })
            {
                _activeCat = cat;
                SyncCategoryVisibility();
            }
        };

        _langCombo.Items.Add(new ComboBoxItem { Content = "简体中文", Tag = "zh" });
        _langCombo.Items.Add(new ComboBoxItem { Content = "English", Tag = "en" });

        _langCombo.SelectionChanged += (_, _) =>
        {
            if (_loading) return;
            var code = (_langCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "zh";
            var updated = _ctrl.Store.UpdateSettings(s => s.Language = code);
            ApplyLocalizedLabels(updated);
            _shell.ApplyLanguageImmediately(code);
        };

        _themeCombo.SelectionChanged += (_, _) =>
        {
            if (_loading) return;
            var themeKey = (_themeCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "system";
            _ctrl.Store.UpdateSettings(s => s.Theme = themeKey);
            NotifyShellThemeOrLanguageChanged();
        };

        _autoLaunchSwitch.Toggled += async (_, _) =>
        {
            if (_loading) return;
            var on = _autoLaunchSwitch.IsOn;
            var prev = !on;
            var isEn = _ctrl.Store.GetSettings().Language == "en";
            _autoLaunchSwitch.IsEnabled = false;
            _silentStartSwitch.IsEnabled = on;
            if (on) _startupExpander.IsExpanded = true;
            try
            {
                var next = _ctrl.Store.UpdateSettings(s => s.AutoLaunch = on);
                if (!_ctrl.IsCustomDataDirectory)
                {
                    var ok = await AutoLaunchService.ApplyAsync(next.AutoLaunch, next.SilentStart, elevatedForTun: false, interactive: true);
                    if (!ok)
                    {
                        _ctrl.Store.UpdateSettings(s => s.AutoLaunch = prev);
                        _loading = true;
                        try
                        {
                            _autoLaunchSwitch.IsOn = prev;
                            _silentStartSwitch.IsEnabled = prev;
                        }
                        finally { _loading = false; }
                        _ctrl.RaiseToast(
                            isEn ? "Failed to update Windows auto-start setting." : "更新开机自启设置失败，已恢复原状态。",
                            true);
                    }
                }
            }
            catch (Exception ex)
            {
                _ctrl.Store.UpdateSettings(s => s.AutoLaunch = prev);
                _loading = true;
                try
                {
                    _autoLaunchSwitch.IsOn = prev;
                    _silentStartSwitch.IsEnabled = prev;
                }
                finally { _loading = false; }
                _ctrl.RaiseToast(ex.Message, true);
            }
            finally
            {
                _autoLaunchSwitch.IsEnabled = true;
            }
        };

        _silentStartSwitch.Toggled += async (_, _) =>
        {
            if (_loading) return;
            var on = _silentStartSwitch.IsOn;
            var prev = !on;
            var isEn = _ctrl.Store.GetSettings().Language == "en";
            _silentStartSwitch.IsEnabled = false;
            try
            {
                var next = _ctrl.Store.UpdateSettings(s => s.SilentStart = on);
                if (!_ctrl.IsCustomDataDirectory && next.AutoLaunch)
                {
                    var ok = await AutoLaunchService.ApplyAsync(next.AutoLaunch, next.SilentStart, elevatedForTun: false, interactive: true);
                    if (!ok)
                    {
                        _ctrl.Store.UpdateSettings(s => s.SilentStart = prev);
                        _loading = true;
                        try { _silentStartSwitch.IsOn = prev; }
                        finally { _loading = false; }
                        _ctrl.RaiseToast(
                            isEn ? "Failed to update silent start setting." : "更新静默启动设置失败，已恢复原状态。",
                            true);
                    }
                }
            }
            catch (Exception ex)
            {
                _ctrl.Store.UpdateSettings(s => s.SilentStart = prev);
                _loading = true;
                try { _silentStartSwitch.IsOn = prev; }
                finally { _loading = false; }
                _ctrl.RaiseToast(ex.Message, true);
            }
            finally
            {
                _silentStartSwitch.IsEnabled = _autoLaunchSwitch.IsOn;
            }
        };

        _autoProxySwitch.Toggled += (_, _) =>
        {
            if (_loading) return;
            _ctrl.Store.UpdateSettings(s => s.AutoSetSystemProxy = _autoProxySwitch.IsOn);
        };

        _notifySwitch.Toggled += (_, _) =>
        {
            if (_loading) return;
            _ctrl.Store.UpdateSettings(s => s.Notifications = _notifySwitch.IsOn);
        };

        _ipv6Switch.Toggled += async (_, _) =>
        {
            if (_loading) return;
            try
            {
                _ctrl.Store.UpdateSettings(s => s.EnableIpv6 = _ipv6Switch.IsOn);
                await _ctrl.RestartCoreIfRunningAsync();
            }
            catch (OperationSupersededException) { }
            catch (Exception ex) { _ctrl.RaiseToast(ex.Message, true); }
        };

        _blockQuicSwitch.Toggled += async (_, _) =>
        {
            if (_loading) return;
            try
            {
                _ctrl.Store.UpdateSettings(s => s.BlockQuic = _blockQuicSwitch.IsOn);
                await _ctrl.RestartCoreIfRunningAsync();
            }
            catch (OperationSupersededException) { }
            catch (Exception ex) { _ctrl.RaiseToast(ex.Message, true); }
        };

        _tunStackCombo.SelectionChanged += async (_, _) =>
        {
            if (_loading) return;
            var prev = AppConstants.NormalizeTunStack(_ctrl.Store.GetSettings().TunStack);
            var stack = (_tunStackCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? AppConstants.DefaultTunStack;
            if (string.Equals(stack, prev, StringComparison.OrdinalIgnoreCase)) return;
            try
            {
                await _ctrl.SetTunStackAsync(stack);
                UpdateTunSummaryBadge(_ctrl.Store.GetSettings());
            }
            catch (OperationSupersededException) { }
            catch (Exception ex)
            {
                _loading = true;
                _tunStackCombo.SelectedIndex = Math.Max(0, Array.FindIndex(TunStackOptions, o => o.Key == prev));
                _loading = false;
                _ctrl.RaiseToast(ex.Message, true);
            }
        };

        _tunMtuCombo.SelectionChanged += async (_, _) =>
        {
            if (_loading) return;
            var prev = AppConstants.NormalizeTunMtu(_ctrl.Store.GetSettings().TunMtu);
            var rawKey = (_tunMtuCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "1500";
            var mtu = int.TryParse(rawKey, out var parsed) ? AppConstants.NormalizeTunMtu(parsed) : AppConstants.DefaultTunMtu;
            if (mtu == prev) return;
            try
            {
                var hotSwitched = await _ctrl.SetTunMtuAsync(mtu);
                var updated = _ctrl.Store.GetSettings();
                UpdateTunSummaryBadge(updated);
                if (hotSwitched)
                {
                    var isEn = updated.Language == "en";
                    _ctrl.RaiseToast(isEn
                        ? $"Switched TUN MTU to {mtu} (live, no restart)."
                        : $"已实时切换 TUN MTU 为 {mtu}（无需重启）。", false);
                }
            }
            catch (OperationSupersededException) { }
            catch (Exception ex)
            {
                _loading = true;
                _tunMtuCombo.SelectedIndex = Math.Max(0, Array.FindIndex(TunMtuOptions, o => o.Key == prev.ToString()));
                _loading = false;
                _ctrl.RaiseToast(ex.Message, true);
            }
        };

        _tunStrictRouteSwitch.Toggled += async (_, _) =>
        {
            if (_loading) return;
            try
            {
                _ctrl.Store.UpdateSettings(s => s.TunStrictRoute = _tunStrictRouteSwitch.IsOn);
                if (_ctrl.Store.GetSettings().EnableTun)
                    await _ctrl.RestartCoreIfRunningAsync();
            }
            catch (OperationSupersededException) { }
            catch (Exception ex) { _ctrl.RaiseToast(ex.Message, true); }
        };

        _builtinRulesSwitch.Toggled += async (_, _) =>
        {
            if (_loading) return;
            try
            {
                _ctrl.Store.UpdateSettings(s => s.UseBuiltinRules = _builtinRulesSwitch.IsOn);
                await _ctrl.RestartCoreIfRunningAsync();
            }
            catch (OperationSupersededException) { }
            catch (Exception ex) { _ctrl.RaiseToast(ex.Message, true); }
        };

        _logLevelCombo.SelectionChanged += async (_, _) =>
        {
            if (_loading) return;
            var prev = AppConstants.NormalizeLogLevel(_ctrl.Store.GetSettings().LogLevel);
            var lvl = (_logLevelCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "info";
            if (string.Equals(lvl, prev, StringComparison.OrdinalIgnoreCase)) return;
            try
            {
                await _ctrl.SetLogLevelAsync(lvl);
            }
            catch (OperationSupersededException) { }
            catch (Exception ex)
            {
                _loading = true;
                _logLevelCombo.SelectedIndex = Math.Max(0, Array.FindIndex(LogLevelOptions, l => l.Key == prev));
                _loading = false;
                _ctrl.RaiseToast(ex.Message, true);
            }
        };

        _smartModeCombo.SelectionChanged += async (_, _) =>
        {
            if (_loading) return;
            var mode = (_smartModeCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "balanced";
            try { await _ctrl.SetSmartModeAsync(mode); }
            catch (OperationSupersededException) { }
            catch (Exception ex) { _ctrl.RaiseToast(ex.Message, true); }
        };

        _useProfileDnsSwitch.Toggled += async (_, _) =>
        {
            if (_loading) return;
            try
            {
                _ctrl.Store.UpdateSettings(s => s.UseProfileDns = _useProfileDnsSwitch.IsOn);
                await _ctrl.RestartCoreIfRunningAsync();
            }
            catch (OperationSupersededException) { }
            catch (Exception ex) { _ctrl.RaiseToast(ex.Message, true); }
        };

        _dnsOverrideSwitch.Toggled += async (_, _) =>
        {
            if (_loading) return;
            var on = _dnsOverrideSwitch.IsOn;
            _dnsRemoteBox.IsEnabled = on;
            _dnsLocalBox.IsEnabled = on;
            _applyDnsBtn.IsEnabled = on;
            if (on) _dnsExpander.IsExpanded = true;
            try
            {
                _ctrl.Store.UpdateSettings(s => s.EnableDnsOverride = on);
                await _ctrl.RestartCoreIfRunningAsync();
            }
            catch (OperationSupersededException) { }
            catch (Exception ex) { _ctrl.RaiseToast(ex.Message, true); }
        };

        _dnsStrategyCombo.SelectionChanged += async (_, _) =>
        {
            if (_loading) return;
            try
            {
                var st = (_dnsStrategyCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "prefer_ipv4";
                _ctrl.Store.UpdateSettings(s => s.DnsStrategy = st);
                await _ctrl.RestartCoreIfRunningAsync();
            }
            catch (OperationSupersededException) { }
            catch (Exception ex) { _ctrl.RaiseToast(ex.Message, true); }
        };

        _applyPortsBtn.Style = UiKit.TryGetStyle("AccentButtonStyle");
        _applyPortsBtn.Click += async (_, _) =>
        {
            _applyPortsBtn.IsEnabled = false;
            try
            {
                var prev = _ctrl.Store.GetSettings();
                var mp = double.IsNaN(_mixedPortBox.Value) ? prev.MixedPort : (int)Math.Round(_mixedPortBox.Value);
                var cp = double.IsNaN(_clashPortBox.Value) ? prev.ClashApiPort : (int)Math.Round(_clashPortBox.Value);
                _ctrl.Store.UpdateSettings(s => { s.MixedPort = mp; s.ClashApiPort = cp; });
                _portsSummaryBadge.Child = UiKit.MakeBadge($"Mixed {mp} · API {cp}", "accent");
                await _ctrl.RestartCoreIfRunningAsync();
                _ctrl.RaiseToast(prev.Language == "en" ? "Ports updated." : "监听端口已应用。", false);
            }
            catch (OperationSupersededException) { }
            catch (Exception ex) { _ctrl.RaiseToast(ex.Message, true); }
            finally { _applyPortsBtn.IsEnabled = true; }
        };

        _applyTestUrlBtn.Style = UiKit.TryGetStyle("AccentButtonStyle");
        _applyTestUrlBtn.Click += (_, _) =>
        {
            try
            {
                var url = _testUrlBox.Text.Trim();
                var next = _ctrl.Store.UpdateSettings(s => s.TestUrl = url);
                _ctrl.RaiseToast(next.Language == "en" ? "Probe URL saved." : "测速探测地址已保存。", false);
            }
            catch (Exception ex) { _ctrl.RaiseToast(ex.Message, true); }
        };

        _applyDnsBtn.Style = UiKit.TryGetStyle("AccentButtonStyle");
        _applyDnsBtn.Click += async (_, _) =>
        {
            _applyDnsBtn.IsEnabled = false;
            try
            {
                var r = _dnsRemoteBox.Text.Trim();
                var l = _dnsLocalBox.Text.Trim();
                var next = _ctrl.Store.UpdateSettings(s => { s.DnsRemote = r; s.DnsLocal = l; });
                await _ctrl.RestartCoreIfRunningAsync();
                _ctrl.RaiseToast(next.Language == "en" ? "DNS servers updated." : "DNS 服务器地址已应用。", false);
            }
            catch (OperationSupersededException) { }
            catch (Exception ex) { _ctrl.RaiseToast(ex.Message, true); }
            finally { _applyDnsBtn.IsEnabled = _ctrl.Store.GetSettings().EnableDnsOverride; }
        };

        _coreTypeCombo.SelectionChanged += async (_, _) =>
        {
            if (_loading) return;
            var target = (_coreTypeCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? AppConstants.CoreTypeFletch;
            var prev = AppConstants.NormalizeCoreType(_ctrl.Store.GetSettings().CoreType);
            if (string.Equals(target, prev, StringComparison.Ordinal)) return;

            if (_ctrl.Core.ResolveBinaryPathForCore(target) == null)
            {
                _loading = true;
                try
                {
                    _coreTypeCombo.SelectedIndex = Math.Max(0, Array.FindIndex(CoreTypeOptions, o => o.Key == prev));
                }
                finally { _loading = false; }

                try
                {
                    await AppDialogs.ShowCoreManageDialogAsync(XamlRoot, _ctrl, target);
                    await RefreshAsync();
                }
                catch (Exception ex) { _ctrl.RaiseToast(ex.Message, true); }
                return;
            }

            _coreTypeCombo.IsEnabled = false;
            try
            {
                await _ctrl.SwitchCoreTypeAsync(target);
                await RefreshAsync();
                var isEn = _ctrl.Store.GetSettings().Language == "en";
                var label = target == AppConstants.CoreTypeFletch
                    ? (isEn ? "Fletch Core" : "Fletch 专属内核")
                    : "Mihomo";
                _ctrl.RaiseToast(
                    isEn ? $"Switched active core to {label}." : $"已切换运行内核为 {label}。",
                    false);
            }
            catch (OperationSupersededException) { }
            catch (Exception ex)
            {
                _loading = true;
                try
                {
                    _coreTypeCombo.SelectedIndex = Math.Max(0, Array.FindIndex(CoreTypeOptions, o => o.Key == prev));
                }
                finally { _loading = false; }
                _ctrl.RaiseToast(ex.Message, true);
            }
            finally
            {
                _coreTypeCombo.IsEnabled = true;
            }
        };

        _coreManageBtn.Click += async (_, _) =>
        {
            try
            {
                await AppDialogs.ShowCoreManageDialogAsync(XamlRoot, _ctrl);
                await RefreshAsync();
            }
            catch (Exception ex) { _ctrl.RaiseToast(ex.Message, true); }
        };
        _geoManageBtn.Click += async (_, _) =>
        {
            try { await AppDialogs.ShowGeoDataDialogAsync(XamlRoot, _ctrl); }
            catch (Exception ex) { _ctrl.RaiseToast(ex.Message, true); }
        };
        _smartRegionsBtn.Click += async (_, _) =>
        {
            try
            {
                await AppDialogs.ShowSmartRegionsDialogAsync(XamlRoot, _ctrl);
                await RefreshAsync();
            }
            catch (Exception ex) { _ctrl.RaiseToast(ex.Message, true); }
        };

        _whatsNewBtn.Click += async (_, _) =>
        {
            if (ReleaseNotesCatalog.TryGetForVersion(AppConstants.AppVersion, out var entry) && entry != null)
            {
                await AppDialogs.ShowWhatsNewAsync(XamlRoot, entry, _ctrl.Store.GetSettings().Language);
            }
        };

        _checkUpdateBtn.Content = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            Children = { _checkUpdateRing, _checkUpdateLbl }
        };
        _checkUpdateBtn.Click += async (_, _) =>
        {
            if (_isUpdatingApp) return;
            _checkUpdateBtn.IsEnabled = false;
            _checkUpdateRing.Visibility = Visibility.Visible;
            _checkUpdateRing.IsActive = true;
            var isEn = _ctrl.Store.GetSettings().Language == "en";
            try
            {
                var proxyPort = _ctrl.Core.IsRunning ? _ctrl.Store.GetSettings().MixedPort : 0;
                var result = await _appUpdater.CheckForUpdatesAsync(proxyPort);
                _lastUpdateCheck = result;
                // Per PDF p. 3560: close and re-open InfoBar so screen readers announce updated content
                _updateInfoBar.IsOpen = false;
                _updateInfoBar.IsClosable = true;
                _updateInfoBar.Visibility = Visibility.Visible;
                _updateProgressBar.Visibility = Visibility.Collapsed;
                if (result.HasUpdate)
                {
                    _updateInfoBar.Severity = InfoBarSeverity.Informational;
                    if (result.IsSeamlessVelopack)
                    {
                        _updateInfoBar.Message = result.IsDeltaUpdate
                            ? (isEn
                                ? $"Update available: v{result.LatestVersion} (incremental patch, restarts automatically without an installer wizard)"
                                : $"发现新版本：v{result.LatestVersion}（增量更新，无需安装向导，下载后自动重启生效）")
                            : (isEn
                                ? $"Update available: v{result.LatestVersion} (restarts automatically without an installer wizard)"
                                : $"发现新版本：v{result.LatestVersion}（无需安装向导，下载后自动重启生效）");
                    }
                    else
                    {
                        if (!string.IsNullOrWhiteSpace(result.VelopackFailureReason))
                            _ctrl.Core.AppendGuiLog($"Velopack update feed unavailable: {result.VelopackFailureReason}");

                        var isLegacyInstalled = File.Exists(Path.Combine(AppContext.BaseDirectory, "unins000.exe"));
                        var hasVerifiedFallback = result.FallbackInfo is { DownloadUrl: not null, Sha256: not null };
                        if (result.IsInstalledApp)
                        {
                            _updateInfoBar.Message = hasVerifiedFallback
                                ? (isEn
                                    ? $"Update available: v{result.LatestVersion} (delta feed unavailable — click to download and run the installer)"
                                    : $"发现新版本：v{result.LatestVersion}（自动增量通道暂时不可用，可点击下载新版安装程序直接升级）")
                                : (isEn
                                    ? $"Update available: v{result.LatestVersion} (automatic update feed unavailable — open GitHub Releases to download)"
                                    : $"发现新版本：v{result.LatestVersion}（自动更新通道暂时不可用，请点击前往 GitHub 手动下载）");
                        }
                        else if (isLegacyInstalled)
                        {
                            _updateInfoBar.Message = isEn
                                ? $"Update available: v{result.LatestVersion} (click to migrate to automatic updates)"
                                : $"发现新版本：v{result.LatestVersion}（点击下载新版并自动切换为免向导更新）";
                        }
                        else
                        {
                            _updateInfoBar.Message = isEn
                                ? $"Update available: v{result.LatestVersion} (portable build — open GitHub Releases to download)"
                                : $"发现新版本：v{result.LatestVersion}（当前为便携版，点击前往 GitHub 下载新版）";
                        }
                    }
                    UpdateInstallButtonLabel(isEn);
                    _installUpdateBtn.Visibility = Visibility.Visible;
                    _installUpdateBtn.Tag = result;
                }
                else
                {
                    _updateInfoBar.Severity = InfoBarSeverity.Success;
                    _updateInfoBar.Message = isEn ? "You are on the latest version." : "当前已是最新版本。";
                    _installUpdateBtn.Visibility = Visibility.Collapsed;
                }
                _updateInfoBar.IsOpen = true;
            }
            catch (Exception ex)
            {
                _updateInfoBar.IsOpen = false;
                _updateInfoBar.IsClosable = true;
                _updateInfoBar.Visibility = Visibility.Visible;
                _updateInfoBar.Severity = InfoBarSeverity.Error;
                _updateInfoBar.Message = ex.Message;
                _updateInfoBar.IsOpen = true;
            }
            finally
            {
                _checkUpdateRing.IsActive = false;
                _checkUpdateRing.Visibility = Visibility.Collapsed;
                _checkUpdateBtn.IsEnabled = !_isUpdatingApp;
            }
        };

        _installUpdateBtn.Style = UiKit.TryGetStyle("AccentButtonStyle");
        _installUpdateBtn.Click += async (_, _) =>
        {
            if (_isUpdatingApp || _installUpdateBtn.Tag is not AppUpdateCheckResult result) return;
            var isEn = _ctrl.Store.GetSettings().Language == "en";

            if (result.IsSeamlessVelopack)
            {
                _isUpdatingApp = true;
                _installUpdateBtn.IsEnabled = false;
                _checkUpdateBtn.IsEnabled = false;
                _updateInfoBar.IsClosable = false;
                _updateInfoBar.Severity = InfoBarSeverity.Informational;
                _updateInfoBar.Message = isEn ? $"Downloading v{result.LatestVersion}..." : $"正在下载 v{result.LatestVersion}...";
                _updateInfoBar.Visibility = Visibility.Visible;
                _updateInfoBar.IsOpen = true;
                _updateProgressBar.IsIndeterminate = false;
                _updateProgressBar.Value = 0;
                _updateProgressBar.Visibility = Visibility.Visible;

                try
                {
                    var proxyPort = _ctrl.Core.IsRunning ? _ctrl.Store.GetSettings().MixedPort : 0;
                    var progress = new Progress<int>(pct =>
                    {
                        _updateProgressBar.Value = pct;
                        _updateInfoBar.Message = isEn
                            ? $"Downloading v{result.LatestVersion}... {pct}%"
                            : $"正在下载 v{result.LatestVersion}... {pct}%";
                    });

                    await _appUpdater.DownloadVelopackUpdateAsync(result, proxyPort, progress);

                    _updateProgressBar.IsIndeterminate = true;
                    _updateInfoBar.Message = isEn
                        ? "Applying update and restarting..."
                        : "正在应用更新并自动重启...";

                    if (await App.CurrentApp.PrepareForUpdateExitAsync())
                    {
                        _appUpdater.ScheduleSilentApplyAndRestart(result);
                        App.CurrentApp.FinishExitAfterUpdatePrepared();
                    }
                    return;
                }
                catch (Exception ex)
                {
                    _isUpdatingApp = false;
                    _updateProgressBar.IsIndeterminate = false;
                    _updateProgressBar.Visibility = Visibility.Collapsed;
                    _updateInfoBar.IsClosable = true;
                    _updateInfoBar.Severity = InfoBarSeverity.Error;
                    _updateInfoBar.Message = ex.Message;
                    _updateInfoBar.IsOpen = true;
                    _ctrl.RaiseToast(ex.Message, true);
                    _installUpdateBtn.IsEnabled = true;
                    _checkUpdateBtn.IsEnabled = true;
                    return;
                }
            }

            // Installed build whose Velopack feed was unavailable, or legacy Inno build: download & launch verified Setup.exe
            var isLegacyInstalled = File.Exists(Path.Combine(AppContext.BaseDirectory, "unins000.exe"));
            if ((result.IsInstalledApp || isLegacyInstalled) && result.FallbackInfo is { DownloadUrl: not null, Sha256: not null } fallback)
            {
                _isUpdatingApp = true;
                _installUpdateBtn.IsEnabled = false;
                _checkUpdateBtn.IsEnabled = false;
                _updateInfoBar.IsClosable = false;
                _updateProgressBar.IsIndeterminate = false;
                _updateProgressBar.Value = 0;
                _updateProgressBar.Visibility = Visibility.Visible;
                try
                {
                    var proxyPort = _ctrl.Core.IsRunning ? _ctrl.Store.GetSettings().MixedPort : 0;
                    var dlProgress = new Progress<double>(p =>
                    {
                        var pct = (int)Math.Clamp(Math.Round(p * 100), 0, 100);
                        _updateProgressBar.Value = pct;
                        _updateInfoBar.Message = isEn
                            ? $"Downloading v{result.LatestVersion}... {pct}%"
                            : $"正在下载 v{result.LatestVersion}... {pct}%";
                    });
                    var exe = await _ctrl.Updates.DownloadVerifiedAppInstallerAsync(fallback, proxyPort, dlProgress);
                    Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true });
                    await Task.Delay(800);
                    await App.CurrentApp.QuitApplicationAsync();
                    return;
                }
                catch (Exception ex)
                {
                    _isUpdatingApp = false;
                    _updateProgressBar.Visibility = Visibility.Collapsed;
                    _updateInfoBar.IsClosable = true;
                    _ctrl.RaiseToast(ex.Message, true);
                    OpenReleasePageBestEffort(result.ReleasePageUrl);
                    _installUpdateBtn.IsEnabled = true;
                    _checkUpdateBtn.IsEnabled = true;
                    return;
                }
            }

            // Portable or dev build: open GitHub Release page cleanly without mutating portable folder
            OpenReleasePageBestEffort(result.ReleasePageUrl);
        };

        _homepageLink.NavigateUri = new Uri(AppConstants.HomepageUrl);

        // Category 1: General & Startup
        _paneGeneral.Children.Add(RegisterCard("\uF2B7", "界面显示语言", "Display Language", "选择应用程序界面显示语言", "Choose application display language", _langCombo));
        _paneGeneral.Children.Add(RegisterCard("\uE793", "窗口外观主题", "App Theme", "选择浅色、深色或跟随系统主题", "Choose Light, Dark, or Windows default theme", _themeCombo));

        var silentChildRow = RegisterRow("\uEC46", "开机静默启动", "Silent Start at Login", "随系统启动时隐藏至系统托盘，手动启动时正常显示窗口", "Minimize to tray at login; manual launch opens the window", _silentStartSwitch);
        _startupExpander = RegisterExpander("\uE7E8", "开机自动启动", "Launch at Login", "登录 Windows 时自动启动 Dart", "Automatically launch Dart when signing in to Windows", _autoLaunchSwitch, silentChildRow, isExpanded: true);
        _paneGeneral.Children.Add(_startupExpander);

        _paneGeneral.Children.Add(RegisterCard("\uE774", "启动时自动开启系统代理", "Auto System Proxy", "启动内核时自动启用系统代理，停止内核时自动还原", "Enable System Proxy when core starts and restore on stop", _autoProxySwitch));
        _paneGeneral.Children.Add(RegisterCard("\uEA8F", "状态与后台异常通知", "Notifications", "在内核异常或状态变更时发送 Windows 通知", "Show Windows notifications for status changes and errors", _notifySwitch));

        // Category 2: Network & Ports
        var portsBody = new StackPanel { Spacing = 6 };
        portsBody.Children.Add(RegisterRow("\uE968", "混合代理端口", "Mixed Proxy Port", "本地 HTTP / SOCKS5 代理端口", "Local HTTP & SOCKS5 proxy port", _mixedPortBox));
        portsBody.Children.Add(UiKit.MakeHorizontalDivider());
        portsBody.Children.Add(RegisterRow("\uE943", "Clash 控制接口端口", "Clash API Port", "本地控制接口监听端口", "Local controller API listening port", new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { _clashPortBox, _applyPortsBtn } }));
        _portsExpander = RegisterExpander("\uE968", "本地监听端口", "Listening Ports", "配置本地代理与控制接口监听端口", "Configure local proxy and controller API ports", _portsSummaryBadge, portsBody, isExpanded: true);
        _paneNetwork.Children.Add(_portsExpander);

        _paneNetwork.Children.Add(RegisterCard("\uE839", "启用 IPv6 转发", "Enable IPv6", "允许通过代理转发 IPv6 网络连接（TUN 下自动配置双栈 Fake-IPv6）", "Allow forwarding IPv6 connections (auto dual-stack Fake-IPv6 in TUN mode)", _ipv6Switch));
        _paneNetwork.Children.Add(RegisterCard("\uE711", "屏蔽代理 QUIC (UDP 443)", "Block Proxied QUIC (UDP 443)", "立即拒绝非国内站点的 UDP 443 流量，让浏览器 0ms 回退到更稳的 TCP HTTP/2，减少网页元素卡顿（需 GeoData；不影响 Hysteria2/TUIC 节点）", "Reject non-CN UDP 443 so browsers immediately fall back to TCP HTTP/2, preventing stalled page elements (requires GeoData; does not affect Hysteria2/TUIC nodes)", _blockQuicSwitch));

        var tunBody = new StackPanel { Spacing = 6 };
        tunBody.Children.Add(RegisterRow(
            "\uE950",
            "TUN 协议栈",
            "TUN Stack",
            "默认纯用户态（Fletch 4 分片 smoltcp / Mihomo gVisor），规避 Win11 24H2 WFP 蓝屏；系统内核栈与部分安全软件并存时可能不稳定",
            "Default pure userspace stack (Fletch 4-shard smoltcp / Mihomo gVisor) prevents Win11 24H2 WFP BSODs; system stack may conflict with WFP drivers",
            _tunStackCombo));
        tunBody.Children.Add(UiKit.MakeHorizontalDivider());
        tunBody.Children.Add(RegisterRow(
            "\uEC4A",
            "TUN 网卡 MTU",
            "TUN Interface MTU",
            "1500 标准兼容（推荐日常与游戏）；9000 巨型帧可大幅减少拆包次数、提升千兆大流量吞吐（Fletch 支持免重启热切换）",
            "1500 for best compatibility; 9000 jumbo frames reduce packet overhead ~6x for multi-Gbps throughput (hot-switches live on Fletch without restart)",
            _tunMtuCombo));
        tunBody.Children.Add(UiKit.MakeHorizontalDivider());
        tunBody.Children.Add(RegisterRow(
            "\uEA18",
            "TUN 严格路由 (strict-route)",
            "TUN Strict Route",
            "防止非局域网流量绕过 TUN 网卡；若与 WSL2、Docker、Hyper-V 或企业 VPN 共存时网络异常，可关闭此项",
            "Prevent non-LAN traffic from bypassing TUN. Disable if it conflicts with WSL2, Docker, Hyper-V, or corporate VPNs",
            _tunStrictRouteSwitch));
        _tunExpander = RegisterExpander(
            "\uE968",
            "TUN 虚拟网卡配置",
            "TUN Virtual Adapter",
            "调整 TUN 协议栈、网卡 MTU（1500 / 9000）与严格路由策略",
            "Configure TUN stack mode, adapter MTU (1500 / 9000), and strict routing",
            _tunSummaryBadge,
            tunBody,
            isExpanded: true);
        _paneNetwork.Children.Add(_tunExpander);

        _paneNetwork.Children.Add(RegisterCard("\uE8A5", "使用精简内置分流规则", "Built-in Rules", "启用内置精简分流规则（国内直连与广告拦截）", "Use built-in China-direct and ad-blocking rules", _builtinRulesSwitch));
        _paneNetwork.Children.Add(RegisterCard("\uE9D5", "内核日志级别", "Core Log Level", "实时切换内核日志级别（无需重启；设为警告或静默几乎零开销）", "Switch core log verbosity live (no restart; near-zero overhead on warn/silent)", _logLevelCombo));

        // Category 3: Smart Routing & DNS
        var smartBody = new StackPanel { Spacing = 6 };
        smartBody.Children.Add(RegisterRow("\uE816", "Smart 参与地区范围", "Candidate Regions", "限定 Smart 引擎仅从选定地区中选择节点", "Restrict Smart selection to chosen regions", _smartRegionsBtn));
        smartBody.Children.Add(UiKit.MakeHorizontalDivider());
        smartBody.Children.Add(RegisterRow("\uEC4A", "延迟探测地址", "Latency Probe URL", "节点延迟探测所使用的测试 URL", "URL used for node latency probing", new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { _testUrlBox, _applyTestUrlBtn } }));
        _smartExpander = RegisterExpander("\uE945", "Smart 智能选路引擎", "Smart Routing Engine", "综合延迟与稳定性自动优选最佳出站节点", "Automatically select optimal nodes by latency and stability", _smartModeCombo, smartBody, isExpanded: true);
        _paneRouting.Children.Add(_smartExpander);

        _paneRouting.Children.Add(RegisterCard(
            "\uE72E",
            "使用配置文件 DNS 与 Hosts 映射",
            "Use Profile DNS & Hosts",
            "保留订阅 hosts 映射，仅让节点关联域名与特定内网后缀走订阅私有 DNS，日常网站保持分流解析",
            "Keep profile hosts mappings and route only node domains & targeted private suffixes via profile DNS",
            _useProfileDnsSwitch));

        var dnsBody = new StackPanel { Spacing = 6 };
        dnsBody.Children.Add(RegisterRow("\uE753", "远程加密 DNS", "Remote Encrypted DNS", "用于代理域名的远程加密 DNS 服务器", "Encrypted DNS servers for proxied domains", _dnsRemoteBox));
        dnsBody.Children.Add(UiKit.MakeHorizontalDivider());
        dnsBody.Children.Add(RegisterRow("\uE80F", "国内直连 DNS", "Direct Local DNS", "用于直连域名与节点解析的本地 DNS 服务器", "Local DNS servers for direct domains and nodes", new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { _dnsLocalBox, _applyDnsBtn } }));
        dnsBody.Children.Add(UiKit.MakeHorizontalDivider());
        dnsBody.Children.Add(RegisterRow("\uE8AB", "双栈解析策略", "IPv4 / IPv6 Strategy", "指定域名解析时的 IPv4 / IPv6 优先顺序", "Preferred IPv4 / IPv6 resolution order", _dnsStrategyCombo));
        _dnsExpander = RegisterExpander("\uE713", "覆写订阅 DNS 配置", "Override Subscription DNS", "使用自定义防污染 DNS（TUN 模式下自动启用 Fake-IP）", "Use custom anti-hijack DNS (auto Fake-IP in TUN mode)", _dnsOverrideSwitch, dnsBody, isExpanded: true);
        _paneRouting.Children.Add(_dnsExpander);

        // Category 4: Core, GeoData & About
        _paneAbout.Children.Add(RegisterCard("\uE943", "代理运行内核", "Proxy Core Engine", "默认使用 Fletch 专属内核，也可随时切换至 Mihomo 内核，两者共享配置与规则数据", "Uses the dedicated Fletch Core by default, or switch anytime to Mihomo with shared config & rules", _coreTypeCombo));
        _paneAbout.Children.Add(RegisterCard("\uE950", "内核版本与管理", "Core Version & Management", "查看当前内核版本、状态与目录，或独立在线更新 Fletch / Mihomo 内核", "Check active core version, status, and folder, or independently update Fletch / Mihomo", new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Children = { _coreVerText, _coreManageBtn } }));
        _paneAbout.Children.Add(RegisterCard("\uE774", "GeoIP / Geosite 规则数据", "GeoData & Rule Index", "查看与更新 GeoIP / GeoSite 分流规则库与快速规则索引", "View and update GeoIP / GeoSite routing databases and fast rule index", _geoManageBtn));
        _paneAbout.Children.Add(RegisterCard("\uE946", "应用版本与在线更新", "App Version & Updates", "查看当前应用版本、本版更新日志并检查在线更新", "Check current version, release highlights, and online updates", new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { _aboutVerText, _whatsNewBtn, _checkUpdateBtn, _installUpdateBtn } }));
        _paneAbout.Children.Add(_updateInfoBar);
        _paneAbout.Children.Add(_updateProgressBar);
        _paneAbout.Children.Add(RegisterCard("\uE71B", "开源项目仓库", "Source Repository", "访问 GitHub 仓库查看源代码与发行说明", "Visit GitHub for source code and release notes", _homepageLink));

        var navPanel = UiKit.MakePanel(_catBar, new Thickness(6, 2, 6, 2));
        // Host category panes in a single Grid slot without RepositionThemeTransition so first-click tab switches never play a stray slide-in animation.
        var panesHost = new Grid
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Children = { _paneGeneral, _paneNetwork, _paneRouting, _paneAbout }
        };
        var root = new StackPanel
        {
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Children = { navPanel, panesHost }
        };
        EntranceNavigationTransitionInfo.SetIsTargetElement(root, true);
        Content = root;

        var initial = _ctrl.Store.GetSettings();
        ApplyLocalizedLabels(initial);
        PopulateValues(initial);
    }

    private Border RegisterCard(string glyph, string tZh, string tEn, string dZh, string dEn, FrameworkElement rightControl)
    {
        var card = UiKit.MakeSettingsCard(glyph, tZh, dZh, rightControl, out var tLbl, out var dLbl);
        _rowLabels.Add((tZh, tEn, dZh, dEn, tLbl, dLbl, rightControl));
        return card;
    }

    private Expander RegisterExpander(string glyph, string tZh, string tEn, string dZh, string dEn, FrameworkElement? rightControl, UIElement content, bool isExpanded)
    {
        var exp = UiKit.MakeSettingsExpander(glyph, tZh, dZh, rightControl, content, out var tLbl, out var dLbl, isExpanded);
        _rowLabels.Add((tZh, tEn, dZh, dEn, tLbl, dLbl, rightControl));
        return exp;
    }

    private Grid RegisterRow(string glyph, string tZh, string tEn, string dZh, string dEn, FrameworkElement rightControl)
    {
        var row = UiKit.BuildSettingsHeaderGrid(glyph, tZh, dZh, rightControl, out var tLbl, out var dLbl);
        row.Padding = new Thickness(0, 2, 0, 2);
        _rowLabels.Add((tZh, tEn, dZh, dEn, tLbl, dLbl, rightControl));
        return row;
    }

    private void SyncCategoryVisibility()
    {
        _paneGeneral.Visibility = _activeCat == "general" ? Visibility.Visible : Visibility.Collapsed;
        _paneNetwork.Visibility = _activeCat == "network" ? Visibility.Visible : Visibility.Collapsed;
        _paneRouting.Visibility = _activeCat == "routing" ? Visibility.Visible : Visibility.Collapsed;
        _paneAbout.Visibility = _activeCat == "about" ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ApplyLocalizedLabels(AppSettings s)
    {
        var lang = s.Language;
        var isEn = lang == "en";

        _suppressCatEvent = true;
        _catGeneralItem.Text = isEn ? "General & Startup" : "常规与启动";
        _catNetworkItem.Text = isEn ? "Network & Ports" : "网络与端口";
        _catRoutingItem.Text = isEn ? "Smart & DNS" : "智能选路与 DNS";
        _catAboutItem.Text = isEn ? "Core & About" : "内核与关于";
        _catBar.SelectedItem = _activeCat switch
        {
            "network" => _catNetworkItem,
            "routing" => _catRoutingItem,
            "about" => _catAboutItem,
            _ => _catGeneralItem
        };
        _suppressCatEvent = false;
        SyncCategoryVisibility();

        foreach (var (tZh, tEn, dZh, dEn, tLbl, dLbl, ctrl) in _rowLabels)
        {
            var title = isEn ? tEn : tZh;
            var desc = isEn ? dEn : dZh;
            tLbl.Text = title;
            dLbl.Text = desc;
            // Per PDF p. 8: Keep UIA HelpText localized dynamically (including controls inside StackPanel wrappers)
            if (!string.IsNullOrEmpty(desc))
            {
                if (ctrl is Control c)
                    AutomationProperties.SetHelpText(c, desc);
                else if (ctrl is Panel p)
                {
                    foreach (var child in p.Children)
                    {
                        if (child is Control cc)
                            AutomationProperties.SetHelpText(cc, desc);
                    }
                }
            }
        }

        var prevLoading = _loading;
        _loading = true;
        if (!string.Equals(_lastLocalizedComboLang, lang, StringComparison.OrdinalIgnoreCase))
        {
            _lastLocalizedComboLang = lang;
            RebuildLocalizedComboBox(_themeCombo, ThemeOptions, isEn, Math.Max(0, Array.FindIndex(ThemeOptions, t => t.Key == s.Theme)));
            RebuildLocalizedComboBox(_smartModeCombo, SmartModes, isEn, s.SmartMode switch { "latency" => 1, "stable" => 2, _ => 0 });
            RebuildLocalizedComboBox(_dnsStrategyCombo, DnsStrategies, isEn, Math.Max(0, Array.FindIndex(DnsStrategies, d => d.Key == s.DnsStrategy)));
            RebuildLocalizedComboBox(_coreTypeCombo, CoreTypeOptions, isEn, Math.Max(0, Array.FindIndex(CoreTypeOptions, c => c.Key == AppConstants.NormalizeCoreType(s.CoreType))));
            RebuildLocalizedComboBox(_logLevelCombo, LogLevelOptions, isEn, Math.Max(0, Array.FindIndex(LogLevelOptions, l => l.Key == AppConstants.NormalizeLogLevel(s.LogLevel))));
            RebuildLocalizedComboBox(_tunStackCombo, TunStackOptions, isEn, Math.Max(0, Array.FindIndex(TunStackOptions, o => o.Key == AppConstants.NormalizeTunStack(s.TunStack))));
            RebuildLocalizedComboBox(_tunMtuCombo, TunMtuOptions, isEn, Math.Max(0, Array.FindIndex(TunMtuOptions, o => o.Key == AppConstants.NormalizeTunMtu(s.TunMtu).ToString())));
        }
        _langCombo.SelectedIndex = isEn ? 1 : 0;
        _loading = prevLoading;

        _applyPortsBtn.Content = isEn ? "Apply" : "应用端口";
        _applyTestUrlBtn.Content = isEn ? "Save" : "保存";
        _applyDnsBtn.Content = isEn ? "Apply" : "应用";
        _coreManageBtn.Content = isEn ? "Manage Core" : "管理内核";
        _geoManageBtn.Content = isEn ? "Manage Data" : "管理数据";
        _whatsNewBtn.Content = isEn ? "What's New" : "更新日志";
        _checkUpdateLbl.Text = isEn ? "Check Updates" : "检查更新";
        UpdateInstallButtonLabel(isEn);
        _homepageLink.Content = isEn ? "Open GitHub" : "访问 GitHub";
        _aboutVerText.Text = $"v{AppConstants.AppVersion}";
        if (_coreVerText.Text is "未安装" or "Not installed")
            _coreVerText.Text = isEn ? "Not installed" : "未安装";
        _portsSummaryBadge.Child = UiKit.MakeBadge($"Mixed {s.MixedPort} · API {s.ClashApiPort}", "accent");
        UpdateTunSummaryBadge(s);
        _smartRegionsBtn.Content = s.SmartRegions.Count == 0
            ? I18n.T("nodes.allRegions", lang)
            : (isEn ? $"{s.SmartRegions.Count} regions" : $"已选 {s.SmartRegions.Count} 个地区");
    }

    private void UpdateTunSummaryBadge(AppSettings s)
    {
        var isEn = s.Language == "en";
        var stack = AppConstants.NormalizeTunStack(s.TunStack);
        var mtu = AppConstants.NormalizeTunMtu(s.TunMtu);
        var stackLabel = stack == "system"
            ? (isEn ? "System" : "系统内核")
            : (isEn ? "Userspace" : "用户态");
        _tunSummaryBadge.Child = UiKit.MakeBadge($"{stackLabel} · MTU {mtu}", stack == "system" ? "warn" : "accent");
    }

    private void UpdateInstallButtonLabel(bool isEn)
    {
        if (_lastUpdateCheck is { IsSeamlessVelopack: true })
        {
            _installUpdateBtn.Content = isEn ? "Update & Restart" : "立即更新并重启";
        }
        else if ((_lastUpdateCheck is { IsInstalledApp: true } || File.Exists(Path.Combine(AppContext.BaseDirectory, "unins000.exe")))
                 && _lastUpdateCheck?.FallbackInfo is { DownloadUrl: not null, Sha256: not null })
        {
            _installUpdateBtn.Content = isEn ? "Download & Upgrade" : "下载并升级";
        }
        else
        {
            _installUpdateBtn.Content = isEn ? "Open Releases" : "前往下载";
        }
    }

    private static void OpenReleasePageBestEffort(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return;
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch { }
    }

    private static void RebuildLocalizedComboBox(ComboBox combo, (string Key, string Zh, string En)[] options, bool isEn, int targetIndex)
    {
        combo.Items.Clear();
        foreach (var (key, zh, en) in options)
            combo.Items.Add(new ComboBoxItem { Content = isEn ? en : zh, Tag = key });
        if (targetIndex >= 0 && targetIndex < combo.Items.Count)
            combo.SelectedIndex = targetIndex;
    }

    private void PopulateValues(AppSettings s)
    {
        var isEn = s.Language == "en";
        _loading = true;
        _langCombo.SelectedIndex = isEn ? 1 : 0;
        _themeCombo.SelectedIndex = Math.Max(0, Array.FindIndex(ThemeOptions, t => t.Key == s.Theme));
        _autoLaunchSwitch.IsOn = s.AutoLaunch;
        _silentStartSwitch.IsOn = s.SilentStart;
        _silentStartSwitch.IsEnabled = s.AutoLaunch;
        _autoProxySwitch.IsOn = s.AutoSetSystemProxy;
        _notifySwitch.IsOn = s.Notifications;

        if (_mixedPortBox.FocusState == FocusState.Unfocused)
            _mixedPortBox.Value = s.MixedPort;
        if (_clashPortBox.FocusState == FocusState.Unfocused)
            _clashPortBox.Value = s.ClashApiPort;
        _ipv6Switch.IsOn = s.EnableIpv6;
        _blockQuicSwitch.IsOn = s.BlockQuic;
        _tunStackCombo.SelectedIndex = Math.Max(0, Array.FindIndex(TunStackOptions, o => o.Key == AppConstants.NormalizeTunStack(s.TunStack)));
        _tunMtuCombo.SelectedIndex = Math.Max(0, Array.FindIndex(TunMtuOptions, o => o.Key == AppConstants.NormalizeTunMtu(s.TunMtu).ToString()));
        _tunStrictRouteSwitch.IsOn = s.TunStrictRoute;
        UpdateTunSummaryBadge(s);
        _builtinRulesSwitch.IsOn = s.UseBuiltinRules;
        _logLevelCombo.SelectedIndex = Math.Max(0, Array.FindIndex(LogLevelOptions, l => l.Key == AppConstants.NormalizeLogLevel(s.LogLevel)));

        _smartModeCombo.SelectedIndex = s.SmartMode switch { "latency" => 1, "stable" => 2, _ => 0 };
        if (_testUrlBox.FocusState == FocusState.Unfocused)
            _testUrlBox.Text = s.TestUrl;

        _useProfileDnsSwitch.IsOn = s.UseProfileDns;
        _dnsOverrideSwitch.IsOn = s.EnableDnsOverride;
        if (_dnsRemoteBox.FocusState == FocusState.Unfocused)
            _dnsRemoteBox.Text = s.DnsRemote;
        if (_dnsLocalBox.FocusState == FocusState.Unfocused)
            _dnsLocalBox.Text = s.DnsLocal;
        _dnsStrategyCombo.SelectedIndex = Math.Max(0, Array.FindIndex(DnsStrategies, d => d.Key == s.DnsStrategy));
        _coreTypeCombo.SelectedIndex = Math.Max(0, Array.FindIndex(CoreTypeOptions, c => c.Key == AppConstants.NormalizeCoreType(s.CoreType)));
        _dnsRemoteBox.IsEnabled = s.EnableDnsOverride;
        _dnsLocalBox.IsEnabled = s.EnableDnsOverride;
        _applyDnsBtn.IsEnabled = s.EnableDnsOverride;
        _loading = false;
    }

    public async Task RefreshAsync()
    {
        if (!_initialized || !_isActive) return;
        var seq = ++_refreshSeq;
        var s = _ctrl.Store.GetSettings();
        ApplyLocalizedLabels(s);
        PopulateValues(s);

        string? ver;
        try { ver = await _ctrl.Core.GetCoreVersionAsync(); }
        catch { ver = null; }
        CoreRuntimeStatus? liveStatus = null;
        if (_ctrl.Core.IsRunning)
        {
            try { liveStatus = await _ctrl.GetRuntimeStatusAsync(); }
            catch { liveStatus = null; }
        }
        if (seq != _refreshSeq || !_isActive) return;
        var curSettings = _ctrl.Store.GetSettings();
        var isEn = curSettings.Language == "en";
        var isFletch = AppConstants.NormalizeCoreType(curSettings.CoreType) == AppConstants.CoreTypeFletch;
        var prefix = isFletch ? "Fletch" : "Mihomo";
        if (ver != null)
        {
            var accelSuffix = isFletch && string.Equals(liveStatus?.GeodataBackend, "fgd-mmap", StringComparison.OrdinalIgnoreCase)
                ? (isEn ? " · Fast Index" : " · 规则加速")
                : "";
            _coreVerText.Text = $"{prefix} v{ver}{accelSuffix}";
        }
        else
        {
            _coreVerText.Text = isEn ? "Not installed" : "未安装";
        }
    }
}
