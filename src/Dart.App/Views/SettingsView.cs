using System.Diagnostics;
using Dart.App.Dialogs;
using Dart.App.Helpers;
using Dart.App.Services;
using Dart.Core.Localization;
using Dart.Core.Models;
using Dart.Core.Runtime;
using Dart.Core.SystemIntegration;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

namespace Dart.App.Views;

/// <summary>
/// Official Windows 11 Settings Page Pattern (windows-apps-develop.pdf pp. 2932-2936 & 3495-3500):
/// - SelectorBar category tabs with lazy-built secondary panes
/// - Individual SettingsCards & Expander SettingsGroups on 4-epx grid
/// - Immediate ToggleSwitch & ComboBox application
/// - UIA LabeledBy & localized HelpText on every control
/// </summary>
public sealed partial class SettingsView : Page, IShellPage
{
    private static readonly bool IsLegacyUninstallerPresent =
        File.Exists(Path.Combine(AppContext.BaseDirectory, "unins000.exe"));

    private DartController _ctrl = null!;
    private MainWindow _shell = null!;
    private AppUpdaterService? _appUpdater;
    private AppUpdateCheckResult? _lastUpdateCheck;
    private bool _isUpdatingApp;
    private bool _initialized;
    private bool _isActive;
    private bool _loading;
    private int _refreshSeq;
    private double _lastViewportWidth = 1024;
    private string? _lastGeneralComboLang;
    private string? _lastNetworkComboLang;
    private string? _lastRoutingComboLang;
    private string? _lastAboutComboLang;

    private readonly SelectorBar _catBar = new();
    private readonly SelectorBarItem _catGeneralItem = new() { Tag = "general" };
    private readonly SelectorBarItem _catNetworkItem = new() { Tag = "network" };
    private readonly SelectorBarItem _catRoutingItem = new() { Tag = "routing" };
    private readonly SelectorBarItem _catAboutItem = new() { Tag = "about" };
    private string _activeCat = "general";
    private bool _suppressCatEvent;
    private Action<UIElement, int, bool> _navigateCatPane = null!;

    private readonly StackPanel _paneGeneral = new() { Spacing = 6 };
    private StackPanel? _paneNetwork;
    private StackPanel? _paneRouting;
    private StackPanel? _paneAbout;
    private bool _networkBuilt, _routingBuilt, _aboutBuilt;

    // General pane (built eagerly)
    private readonly ComboBox _langCombo = new() { Width = 176 };
    private readonly ComboBox _themeCombo = new() { Width = 176 };
    private Expander _startupExpander = null!;
    private readonly ToggleSwitch _autoLaunchSwitch = new();
    private readonly ToggleSwitch _silentStartSwitch = new();
    private readonly ToggleSwitch _autoProxySwitch = new();
    private readonly ToggleSwitch _notifySwitch = new();

    // Network pane (lazy)
    private BadgeSlot _portsSummaryBadge = null!;
    private NumberBox _mixedPortBox = null!;
    private NumberBox _clashPortBox = null!;
    private Button _applyPortsBtn = null!;
    private ToggleSwitch _ipv6Switch = null!;
    private ToggleSwitch _blockQuicSwitch = null!;
    private BadgeSlot _tunSummaryBadge = null!;
    private ComboBox _tunStackCombo = null!;
    private ComboBox _tunMtuCombo = null!;
    private ToggleSwitch _tunStrictRouteSwitch = null!;
    private ToggleSwitch _builtinRulesSwitch = null!;
    private ComboBox _logLevelCombo = null!;

    // Routing pane (lazy)
    private ComboBox _smartModeCombo = null!;
    private Button _smartRegionsBtn = null!;
    private TextBox _testUrlBox = null!;
    private Button _applyTestUrlBtn = null!;
    private ToggleSwitch _useProfileDnsSwitch = null!;
    private Expander _dnsExpander = null!;
    private ToggleSwitch _dnsOverrideSwitch = null!;
    private TextBox _dnsRemoteBox = null!;
    private TextBox _dnsLocalBox = null!;
    private ComboBox _dnsStrategyCombo = null!;
    private Button _applyDnsBtn = null!;

    // About pane (lazy)
    private ComboBox _coreTypeCombo = null!;
    private TextBlock _coreVerText = null!;
    private Button _coreManageBtn = null!;
    private Button _geoManageBtn = null!;
    private TextBlock _aboutVerText = null!;
    private Button _whatsNewBtn = null!;
    private Button _checkUpdateBtn = null!;
    private ProgressRing _checkUpdateRing = null!;
    private TextBlock _checkUpdateLbl = null!;
    private Button _installUpdateBtn = null!;
    private HyperlinkButton _homepageLink = null!;
    private InfoBar _updateInfoBar = null!;
    private ProgressBar _updateProgressBar = null!;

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
        _lastViewportWidth = viewportWidth;
        ApplyMetricsToBuiltPanes(viewportWidth);
    }

    private void ApplyMetricsToBuiltPanes(double viewportWidth)
    {
        var narrow = viewportWidth < 700;
        var inputMinW = narrow ? 130.0 : 210.0;
        var inputMaxW = narrow ? 200.0 : 300.0;
        var comboW = narrow ? 136.0 : 176.0;
        var numW = narrow ? 116.0 : 160.0;
        _langCombo.Width = comboW;
        _themeCombo.Width = comboW;
        if (_networkBuilt)
        {
            _logLevelCombo.Width = numW;
            _mixedPortBox.Width = numW;
            _clashPortBox.Width = numW;
            _tunStackCombo.Width = comboW;
            _tunMtuCombo.Width = comboW;
        }
        if (_routingBuilt)
        {
            _testUrlBox.MinWidth = inputMinW;
            _testUrlBox.MaxWidth = inputMaxW;
            _dnsRemoteBox.MinWidth = inputMinW;
            _dnsRemoteBox.MaxWidth = inputMaxW;
            _dnsLocalBox.MinWidth = inputMinW;
            _dnsLocalBox.MaxWidth = inputMaxW;
            _smartModeCombo.Width = comboW;
            _dnsStrategyCombo.Width = comboW;
        }
        if (_aboutBuilt)
        {
            _coreTypeCombo.Width = narrow ? 156.0 : 196.0;
        }
    }

    private void NotifyShellThemeOrLanguageChanged()
    {
        _shell.ApplyConfiguredTheme();
        _ = _shell.RefreshShellAndActiveTabAsync();
    }

    private void BindRestartToggle(ToggleSwitch sw, Action<AppSettings, bool> setter, Func<AppSettings, bool>? shouldRestart = null)
    {
        sw.Toggled += async (_, _) =>
        {
            if (_loading) return;
            try
            {
                var updated = _ctrl.Store.UpdateSettings(s => setter(s, sw.IsOn));
                if (shouldRestart == null || shouldRestart(updated))
                    await _ctrl.RestartCoreIfRunningAsync();
            }
            catch (OperationSupersededException) { }
            catch (Exception ex) { _ctrl.RaiseToast(ex.Message, true); }
        };
    }

    private void EnsureBuilt()
    {
        if (_initialized) return;
        _ctrl ??= App.CurrentApp.Controller;
        _shell ??= App.CurrentApp.MainShell!;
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
                var idx = _catBar.Items.IndexOf(_catBar.SelectedItem);
                _activeCat = cat;
                if (cat == "network") EnsureNetworkPaneBuilt();
                else if (cat == "routing") EnsureRoutingPaneBuilt();
                else if (cat == "about") EnsureAboutPaneBuilt();
                UIElement activePane = cat switch
                {
                    "network" => _paneNetwork!,
                    "routing" => _paneRouting!,
                    "about" => _paneAbout!,
                    _ => _paneGeneral
                };
                _navigateCatPane(activePane, idx, false);
                if (cat == "about")
                    _ = RefreshCoreVersionAsync(++_refreshSeq);
            }
        };

        _langCombo.Items.Add(new ComboBoxItem { Content = "简体中文", Tag = "zh" });
        _langCombo.Items.Add(new ComboBoxItem { Content = "English", Tag = "en" });

        _langCombo.SelectionChanged += (_, _) =>
        {
            if (_loading) return;
            var code = ComboTag(_langCombo) ?? "zh";
            var updated = _ctrl.Store.UpdateSettings(s => s.Language = code);
            ApplyLocalizedLabels(updated);
            _shell.ApplyLanguageImmediately(code);
        };

        _themeCombo.SelectionChanged += (_, _) =>
        {
            if (_loading) return;
            var themeKey = ComboTag(_themeCombo) ?? "system";
            _ctrl.Store.UpdateSettings(s => s.Theme = themeKey);
            NotifyShellThemeOrLanguageChanged();
        };

        _autoLaunchSwitch.Toggled += async (_, _) =>
        {
            if (_loading) return;
            var on = _autoLaunchSwitch.IsOn;
            var prev = !on;
            var isEn = _ctrl.Store.CurrentLanguage == "en";
            _autoLaunchSwitch.IsEnabled = false;
            _silentStartSwitch.IsEnabled = on;
            if (on) _startupExpander.IsExpanded = true;
            try
            {
                var next = _ctrl.Store.UpdateSettings(s => s.AutoLaunch = on);
                if (!_ctrl.IsCustomDataDirectory &&
                    !await AutoLaunchService.ApplyAsync(next.AutoLaunch, next.SilentStart, elevatedForTun: false, interactive: true))
                {
                    RevertAutoLaunch(prev);
                    _ctrl.RaiseToast(isEn ? "Failed to update Windows auto-start setting." : "更新开机自启设置失败，已恢复原状态。", true);
                }
            }
            catch (Exception ex)
            {
                RevertAutoLaunch(prev);
                _ctrl.RaiseToast(ex.Message, true);
            }
            finally { _autoLaunchSwitch.IsEnabled = true; }
        };

        _silentStartSwitch.Toggled += async (_, _) =>
        {
            if (_loading) return;
            var on = _silentStartSwitch.IsOn;
            var prev = !on;
            var isEn = _ctrl.Store.CurrentLanguage == "en";
            _silentStartSwitch.IsEnabled = false;
            try
            {
                var next = _ctrl.Store.UpdateSettings(s => s.SilentStart = on);
                if (!_ctrl.IsCustomDataDirectory && next.AutoLaunch &&
                    !await AutoLaunchService.ApplyAsync(next.AutoLaunch, next.SilentStart, elevatedForTun: false, interactive: true))
                {
                    RevertSilentStart(prev);
                    _ctrl.RaiseToast(isEn ? "Failed to update silent start setting." : "更新静默启动设置失败，已恢复原状态。", true);
                }
            }
            catch (Exception ex)
            {
                RevertSilentStart(prev);
                _ctrl.RaiseToast(ex.Message, true);
            }
            finally { _silentStartSwitch.IsEnabled = _autoLaunchSwitch.IsOn; }
        };

        _autoProxySwitch.Toggled += (_, _) => { if (!_loading) _ctrl.Store.UpdateSettings(s => s.AutoSetSystemProxy = _autoProxySwitch.IsOn); };
        _notifySwitch.Toggled += (_, _) => { if (!_loading) _ctrl.Store.UpdateSettings(s => s.Notifications = _notifySwitch.IsOn); };

        // Category 1: General & Startup (built eagerly)
        _paneGeneral.Children.Add(RegisterCard("\uF2B7", "界面显示语言", "Display Language", "选择应用程序界面显示语言", "Choose application display language", _langCombo));
        _paneGeneral.Children.Add(RegisterCard("\uE793", "窗口外观主题", "App Theme", "选择浅色、深色或跟随系统主题", "Choose Light, Dark, or Windows default theme", _themeCombo));

        var silentChildRow = RegisterRow("\uEC46", "开机静默启动", "Silent Start at Login", "随系统启动时隐藏至系统托盘，手动启动时正常显示窗口", "Minimize to tray at login; manual launch opens the window", _silentStartSwitch);
        _startupExpander = RegisterExpander("\uE7E8", "开机自动启动", "Launch at Login", "登录 Windows 时自动启动 Dart", "Automatically launch Dart when signing in to Windows", _autoLaunchSwitch, silentChildRow, isExpanded: true);
        _paneGeneral.Children.Add(_startupExpander);

        _paneGeneral.Children.Add(RegisterCard("\uE774", "启动时自动开启系统代理", "Auto System Proxy", "启动内核时自动启用系统代理，停止内核时自动还原", "Enable System Proxy when core starts and restore on stop", _autoProxySwitch));
        _paneGeneral.Children.Add(RegisterCard("\uEA8F", "状态与后台异常通知", "Notifications", "在内核异常或状态变更时发送 Windows 通知", "Show Windows notifications for status changes and errors", _notifySwitch));

        var navPanel = UiKit.MakePanel(_catBar, new Thickness(6, 2, 6, 2));
        var (subTabFrame, navCatPane) = UiKit.CreateSubTabFrame(_paneGeneral, 0);
        _navigateCatPane = navCatPane;
        var root = new StackPanel
        {
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Children = { navPanel, subTabFrame }
        };
        Content = root;

        var initial = _ctrl.Store.GetSettings();
        ApplyLocalizedLabels(initial);
        PopulateValues(initial);
    }

    private void RevertAutoLaunch(bool prev)
    {
        _ctrl.Store.UpdateSettings(s => s.AutoLaunch = prev);
        _loading = true;
        try { _autoLaunchSwitch.IsOn = prev; _silentStartSwitch.IsEnabled = prev; }
        finally { _loading = false; }
    }

    private void RevertSilentStart(bool prev)
    {
        _ctrl.Store.UpdateSettings(s => s.SilentStart = prev);
        _loading = true;
        try { _silentStartSwitch.IsOn = prev; }
        finally { _loading = false; }
    }

    private void EnsureNetworkPaneBuilt()
    {
        if (_networkBuilt) return;
        _networkBuilt = true;

        _portsSummaryBadge = new BadgeSlot();
        _mixedPortBox = new NumberBox { Width = 160, FontSize = 13, Minimum = 1, Maximum = 65535, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact };
        _clashPortBox = new NumberBox { Width = 160, FontSize = 13, Minimum = 1, Maximum = 65535, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact };
        _applyPortsBtn = new Button { MinWidth = 100, FontSize = 12.5, CornerRadius = new CornerRadius(6), Style = UiKit.TryGetStyle("AccentButtonStyle") };
        _ipv6Switch = new ToggleSwitch();
        _blockQuicSwitch = new ToggleSwitch();
        _tunSummaryBadge = new BadgeSlot();
        _tunStackCombo = new ComboBox { Width = 176 };
        _tunMtuCombo = new ComboBox { Width = 176 };
        _tunStrictRouteSwitch = new ToggleSwitch();
        _builtinRulesSwitch = new ToggleSwitch();
        _logLevelCombo = new ComboBox { Width = 176 };

        BindRestartToggle(_ipv6Switch, (s, on) => s.EnableIpv6 = on);
        BindRestartToggle(_blockQuicSwitch, (s, on) => s.BlockQuic = on);
        BindRestartToggle(_tunStrictRouteSwitch, (s, on) => s.TunStrictRoute = on, s => s.EnableTun);
        BindRestartToggle(_builtinRulesSwitch, (s, on) => s.UseBuiltinRules = on);

        _tunStackCombo.SelectionChanged += async (_, _) =>
        {
            if (_loading) return;
            var prev = AppConstants.NormalizeTunStack(_ctrl.Store.GetSettings().TunStack);
            var stack = ComboTag(_tunStackCombo) ?? AppConstants.DefaultTunStack;
            if (string.Equals(stack, prev, StringComparison.OrdinalIgnoreCase)) return;
            try
            {
                await _ctrl.SetTunStackAsync(stack);
                UpdateTunSummaryBadge(_ctrl.Store.GetSettings());
            }
            catch (OperationSupersededException) { }
            catch (Exception ex)
            {
                RevertCombo(_tunStackCombo, TunStackOptions, prev);
                _ctrl.RaiseToast(ex.Message, true);
            }
        };

        _tunMtuCombo.SelectionChanged += async (_, _) =>
        {
            if (_loading) return;
            var prev = AppConstants.NormalizeTunMtu(_ctrl.Store.GetSettings().TunMtu);
            var mtu = int.TryParse(ComboTag(_tunMtuCombo) ?? "1500", out var parsed)
                ? AppConstants.NormalizeTunMtu(parsed)
                : AppConstants.DefaultTunMtu;
            if (mtu == prev) return;
            try
            {
                var hotSwitched = await _ctrl.SetTunMtuAsync(mtu);
                var updated = _ctrl.Store.GetSettings();
                UpdateTunSummaryBadge(updated);
                if (hotSwitched)
                {
                    var isEn = updated.Language == "en";
                    _ctrl.RaiseToast(isEn ? $"Switched TUN MTU to {mtu} (live, no restart)." : $"已实时切换 TUN MTU 为 {mtu}（无需重启）。", false);
                }
            }
            catch (OperationSupersededException) { }
            catch (Exception ex)
            {
                RevertCombo(_tunMtuCombo, TunMtuOptions, prev.ToString());
                _ctrl.RaiseToast(ex.Message, true);
            }
        };

        _logLevelCombo.SelectionChanged += async (_, _) =>
        {
            if (_loading) return;
            var prev = AppConstants.NormalizeLogLevel(_ctrl.Store.GetSettings().LogLevel);
            var lvl = ComboTag(_logLevelCombo) ?? "info";
            if (string.Equals(lvl, prev, StringComparison.OrdinalIgnoreCase)) return;
            try { await _ctrl.SetLogLevelAsync(lvl); }
            catch (OperationSupersededException) { }
            catch (Exception ex)
            {
                RevertCombo(_logLevelCombo, LogLevelOptions, prev);
                _ctrl.RaiseToast(ex.Message, true);
            }
        };

        _applyPortsBtn.Click += async (_, _) =>
        {
            _applyPortsBtn.IsEnabled = false;
            try
            {
                var prev = _ctrl.Store.GetSettings();
                var mp = double.IsNaN(_mixedPortBox.Value) ? prev.MixedPort : (int)Math.Round(_mixedPortBox.Value);
                var cp = double.IsNaN(_clashPortBox.Value) ? prev.ClashApiPort : (int)Math.Round(_clashPortBox.Value);
                _ctrl.Store.UpdateSettings(s => { s.MixedPort = mp; s.ClashApiPort = cp; });
                _portsSummaryBadge.Set($"Mixed {mp} · API {cp}", "accent");
                await _ctrl.RestartCoreIfRunningAsync();
                _ctrl.RaiseToast(prev.Language == "en" ? "Ports updated." : "监听端口已应用。", false);
            }
            catch (OperationSupersededException) { }
            catch (Exception ex) { _ctrl.RaiseToast(ex.Message, true); }
            finally { _applyPortsBtn.IsEnabled = true; }
        };

        _paneNetwork = new StackPanel { Spacing = 6 };
        var portsBody = new StackPanel { Spacing = 6 };
        portsBody.Children.Add(RegisterRow("\uE968", "混合代理端口", "Mixed Proxy Port", "本地 HTTP / SOCKS5 代理端口", "Local HTTP & SOCKS5 proxy port", _mixedPortBox));
        portsBody.Children.Add(UiKit.MakeHorizontalDivider());
        portsBody.Children.Add(RegisterRow("\uE943", "Clash 控制接口端口", "Clash API Port", "本地控制接口监听端口", "Local controller API listening port", new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { _clashPortBox, _applyPortsBtn } }));
        _paneNetwork.Children.Add(RegisterExpander("\uE968", "本地监听端口", "Listening Ports", "配置本地代理与控制接口监听端口", "Configure local proxy and controller API ports", _portsSummaryBadge, portsBody, isExpanded: true));

        _paneNetwork.Children.Add(RegisterCard("\uE839", "启用 IPv6 转发", "Enable IPv6", "允许通过代理转发 IPv6 网络连接（TUN 下自动配置双栈 Fake-IPv6）", "Allow forwarding IPv6 connections (auto dual-stack Fake-IPv6 in TUN mode)", _ipv6Switch));
        _paneNetwork.Children.Add(RegisterCard("\uE711", "屏蔽代理 QUIC (UDP 443)", "Block Proxied QUIC (UDP 443)", "立即拒绝非国内站点的 UDP 443 流量，让浏览器 0ms 回退到更稳的 TCP HTTP/2，减少网页元素卡顿（需 GeoData；不影响 Hysteria2/TUIC 节点）", "Reject non-CN UDP 443 so browsers immediately fall back to TCP HTTP/2, preventing stalled page elements (requires GeoData; does not affect Hysteria2/TUIC nodes)", _blockQuicSwitch));

        var tunBody = new StackPanel { Spacing = 6 };
        tunBody.Children.Add(RegisterRow("\uE950", "TUN 协议栈", "TUN Stack", "默认纯用户态（Fletch 4 分片 smoltcp / Mihomo gVisor），规避 Win11 24H2 WFP 蓝屏；系统内核栈与部分安全软件并存时可能不稳定", "Default pure userspace stack (Fletch 4-shard smoltcp / Mihomo gVisor) prevents Win11 24H2 WFP BSODs; system stack may conflict with WFP drivers", _tunStackCombo));
        tunBody.Children.Add(UiKit.MakeHorizontalDivider());
        tunBody.Children.Add(RegisterRow("\uEC4A", "TUN 网卡 MTU", "TUN Interface MTU", "1500 标准兼容（推荐日常与游戏）；9000 巨型帧可大幅减少拆包次数、提升千兆大流量吞吐（Fletch 支持免重启热切换）", "1500 for best compatibility; 9000 jumbo frames reduce packet overhead ~6x for multi-Gbps throughput (hot-switches live on Fletch without restart)", _tunMtuCombo));
        tunBody.Children.Add(UiKit.MakeHorizontalDivider());
        tunBody.Children.Add(RegisterRow("\uEA18", "TUN 严格路由 (strict-route)", "TUN Strict Route", "防止非局域网流量绕过 TUN 网卡；若与 WSL2、Docker、Hyper-V 或企业 VPN 共存时网络异常，可关闭此项", "Prevent non-LAN traffic from bypassing TUN. Disable if it conflicts with WSL2, Docker, Hyper-V, or corporate VPNs", _tunStrictRouteSwitch));
        _paneNetwork.Children.Add(RegisterExpander("\uE968", "TUN 虚拟网卡配置", "TUN Virtual Adapter", "调整 TUN 协议栈、网卡 MTU（1500 / 9000）与严格路由策略", "Configure TUN stack mode, adapter MTU (1500 / 9000), and strict routing", _tunSummaryBadge, tunBody, isExpanded: true));

        _paneNetwork.Children.Add(RegisterCard("\uE8A5", "使用精简内置分流规则", "Built-in Rules", "启用内置精简分流规则（国内直连与广告拦截）", "Use built-in China-direct and ad-blocking rules", _builtinRulesSwitch));
        _paneNetwork.Children.Add(RegisterCard("\uE9D5", "内核日志级别", "Core Log Level", "实时切换内核日志级别（无需重启；设为警告或静默几乎零开销）", "Switch core log verbosity live (no restart; near-zero overhead on warn/silent)", _logLevelCombo));

        var s = _ctrl.Store.GetSettings();
        ApplyMetricsToBuiltPanes(_lastViewportWidth);
        ApplyLocalizedLabels(s);
        PopulateValues(s);
    }

    private void EnsureRoutingPaneBuilt()
    {
        if (_routingBuilt) return;
        _routingBuilt = true;

        _smartModeCombo = new ComboBox { Width = 180 };
        _smartRegionsBtn = new Button { FontSize = 12.5, CornerRadius = new CornerRadius(6) };
        _testUrlBox = new TextBox { MinWidth = 220, MaxWidth = 300, FontSize = 13 };
        _applyTestUrlBtn = new Button { FontSize = 12.5, CornerRadius = new CornerRadius(6), Style = UiKit.TryGetStyle("AccentButtonStyle") };
        _useProfileDnsSwitch = new ToggleSwitch();
        _dnsOverrideSwitch = new ToggleSwitch();
        _dnsRemoteBox = new TextBox { MinWidth = 220, MaxWidth = 300, FontSize = 13 };
        _dnsLocalBox = new TextBox { MinWidth = 220, MaxWidth = 300, FontSize = 13 };
        _dnsStrategyCombo = new ComboBox { Width = 180 };
        _applyDnsBtn = new Button { FontSize = 12.5, CornerRadius = new CornerRadius(6), Style = UiKit.TryGetStyle("AccentButtonStyle") };

        _smartModeCombo.SelectionChanged += (_, _) =>
        {
            if (_loading) return;
            _ = UiKit.RunSafeAsync(_ctrl, () => _ctrl.SetSmartModeAsync(ComboTag(_smartModeCombo) ?? "balanced"));
        };

        BindRestartToggle(_useProfileDnsSwitch, (s, on) => s.UseProfileDns = on);

        _dnsOverrideSwitch.Toggled += (_, _) =>
        {
            if (_loading) return;
            var on = _dnsOverrideSwitch.IsOn;
            _dnsRemoteBox.IsEnabled = on;
            _dnsLocalBox.IsEnabled = on;
            _applyDnsBtn.IsEnabled = on;
            if (on) _dnsExpander.IsExpanded = true;
            _ = UiKit.RunSafeAsync(_ctrl, () =>
            {
                _ctrl.Store.UpdateSettings(s => s.EnableDnsOverride = on);
                return _ctrl.RestartCoreIfRunningAsync();
            });
        };

        _dnsStrategyCombo.SelectionChanged += (_, _) =>
        {
            if (_loading) return;
            _ = UiKit.RunSafeAsync(_ctrl, () =>
            {
                _ctrl.Store.UpdateSettings(s => s.DnsStrategy = ComboTag(_dnsStrategyCombo) ?? "prefer_ipv4");
                return _ctrl.RestartCoreIfRunningAsync();
            });
        };

        _applyTestUrlBtn.Click += (_, _) =>
        {
            try
            {
                var next = _ctrl.Store.UpdateSettings(s => s.TestUrl = _testUrlBox.Text.Trim());
                _ctrl.RaiseToast(next.Language == "en" ? "Probe URL saved." : "测速探测地址已保存。", false);
            }
            catch (Exception ex) { _ctrl.RaiseToast(ex.Message, true); }
        };

        _applyDnsBtn.Click += async (_, _) =>
        {
            _applyDnsBtn.IsEnabled = false;
            try
            {
                var next = _ctrl.Store.UpdateSettings(s => { s.DnsRemote = _dnsRemoteBox.Text.Trim(); s.DnsLocal = _dnsLocalBox.Text.Trim(); });
                await _ctrl.RestartCoreIfRunningAsync();
                _ctrl.RaiseToast(next.Language == "en" ? "DNS servers updated." : "DNS 服务器地址已应用。", false);
            }
            catch (OperationSupersededException) { }
            catch (Exception ex) { _ctrl.RaiseToast(ex.Message, true); }
            finally { _applyDnsBtn.IsEnabled = _ctrl.Store.GetSettings().EnableDnsOverride; }
        };

        _smartRegionsBtn.Click += async (_, _) =>
        {
            try { await AppDialogs.ShowSmartRegionsDialogAsync(XamlRoot, _ctrl); await RefreshAsync(); }
            catch (Exception ex) { _ctrl.RaiseToast(ex.Message, true); }
        };

        _paneRouting = new StackPanel { Spacing = 6 };
        var smartBody = new StackPanel { Spacing = 6 };
        smartBody.Children.Add(RegisterRow("\uE816", "Smart 参与地区范围", "Candidate Regions", "限定 Smart 引擎仅从选定地区中选择节点", "Restrict Smart selection to chosen regions", _smartRegionsBtn));
        smartBody.Children.Add(UiKit.MakeHorizontalDivider());
        smartBody.Children.Add(RegisterRow("\uEC4A", "延迟探测地址", "Latency Probe URL", "节点延迟探测所使用的测试 URL", "URL used for node latency probing", new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { _testUrlBox, _applyTestUrlBtn } }));
        _paneRouting.Children.Add(RegisterExpander("\uE945", "Smart 智能选路引擎", "Smart Routing Engine", "启发式追踪时延、抖动与真实连接表现，自适应锁定最优链路并实现毫秒级无感调度", "Heuristically tracks latency, jitter, and live traffic health to lock onto optimal routes with seamless dispatch", _smartModeCombo, smartBody, isExpanded: true));

        _paneRouting.Children.Add(RegisterCard("\uE72E", "使用配置文件 DNS 与 Hosts 映射", "Use Profile DNS & Hosts", "保留订阅 hosts 映射，仅让节点关联域名与特定内网后缀走订阅私有 DNS，日常网站保持分流解析", "Keep profile hosts mappings and route only node domains & targeted private suffixes via profile DNS", _useProfileDnsSwitch));

        var dnsBody = new StackPanel { Spacing = 6 };
        dnsBody.Children.Add(RegisterRow("\uE753", "远程加密 DNS", "Remote Encrypted DNS", "用于代理域名的远程加密 DNS 服务器", "Encrypted DNS servers for proxied domains", _dnsRemoteBox));
        dnsBody.Children.Add(UiKit.MakeHorizontalDivider());
        dnsBody.Children.Add(RegisterRow("\uE80F", "国内直连 DNS", "Direct Local DNS", "用于直连域名与节点解析的本地 DNS 服务器", "Local DNS servers for direct domains and nodes", new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { _dnsLocalBox, _applyDnsBtn } }));
        dnsBody.Children.Add(UiKit.MakeHorizontalDivider());
        dnsBody.Children.Add(RegisterRow("\uE8AB", "双栈解析策略", "IPv4 / IPv6 Strategy", "指定域名解析时的 IPv4 / IPv6 优先顺序", "Preferred IPv4 / IPv6 resolution order", _dnsStrategyCombo));
        _dnsExpander = RegisterExpander("\uE713", "覆写订阅 DNS 配置", "Override Subscription DNS", "使用自定义防污染 DNS（TUN 模式下自动启用 Fake-IP）", "Use custom anti-hijack DNS (auto Fake-IP in TUN mode)", _dnsOverrideSwitch, dnsBody, isExpanded: true);
        _paneRouting.Children.Add(_dnsExpander);

        var s = _ctrl.Store.GetSettings();
        ApplyMetricsToBuiltPanes(_lastViewportWidth);
        ApplyLocalizedLabels(s);
        PopulateValues(s);
    }

    private void EnsureAboutPaneBuilt()
    {
        if (_aboutBuilt) return;
        _aboutBuilt = true;
        _appUpdater ??= new AppUpdaterService(_ctrl.Updates);

        _coreTypeCombo = new ComboBox { Width = 196 };
        _coreVerText = new TextBlock { VerticalAlignment = VerticalAlignment.Center, FontSize = 12.5, Foreground = UiKit.SubtleTextBrush() };
        _coreManageBtn = new Button { FontSize = 12.5, CornerRadius = new CornerRadius(6) };
        _geoManageBtn = new Button { FontSize = 12.5, CornerRadius = new CornerRadius(6) };
        _aboutVerText = new TextBlock { VerticalAlignment = VerticalAlignment.Center, FontSize = 12.5, Foreground = UiKit.SubtleTextBrush() };
        _whatsNewBtn = new Button { FontSize = 12.5, CornerRadius = new CornerRadius(6) };
        _checkUpdateBtn = new Button { CornerRadius = new CornerRadius(6) };
        _checkUpdateRing = new ProgressRing { Width = 14, Height = 14, IsActive = false, Visibility = Visibility.Collapsed };
        _checkUpdateLbl = new TextBlock { FontSize = 12.5 };
        _installUpdateBtn = new Button { Visibility = Visibility.Collapsed, FontSize = 12.5, CornerRadius = new CornerRadius(6), Style = UiKit.TryGetStyle("AccentButtonStyle") };
        _homepageLink = new HyperlinkButton { Content = "GitHub Repository", FontSize = 12.5, NavigateUri = new Uri(AppConstants.HomepageUrl) };
        _updateInfoBar = new InfoBar { IsClosable = true, IsOpen = false, Visibility = Visibility.Collapsed };
        _updateProgressBar = new ProgressBar { Minimum = 0, Maximum = 100, Value = 0, Visibility = Visibility.Collapsed, Margin = new Thickness(0, 2, 0, 8) };

        _coreTypeCombo.SelectionChanged += async (_, _) =>
        {
            if (_loading) return;
            var target = ComboTag(_coreTypeCombo) ?? AppConstants.CoreTypeFletch;
            var prev = AppConstants.NormalizeCoreType(_ctrl.Store.CurrentCoreType);
            if (string.Equals(target, prev, StringComparison.Ordinal)) return;

            if (_ctrl.Core.ResolveBinaryPathForCore(target) == null)
            {
                RevertCombo(_coreTypeCombo, CoreTypeOptions, prev);
                await UiKit.RunSafeAsync(_ctrl, async () => { await AppDialogs.ShowCoreManageDialogAsync(XamlRoot, _ctrl, target); await RefreshAsync(); });
                return;
            }

            _coreTypeCombo.IsEnabled = false;
            try
            {
                await _ctrl.SwitchCoreTypeAsync(target);
                await RefreshAsync();
                var isEn = _ctrl.Store.CurrentLanguage == "en";
                var label = target == AppConstants.CoreTypeFletch ? (isEn ? "Fletch Core" : "Fletch 专属内核") : "Mihomo";
                _ctrl.RaiseToast(isEn ? $"Switched active core to {label}." : $"已切换运行内核为 {label}。", false);
            }
            catch (OperationSupersededException) { }
            catch (Exception ex)
            {
                RevertCombo(_coreTypeCombo, CoreTypeOptions, prev);
                _ctrl.RaiseToast(ex.Message, true);
            }
            finally { _coreTypeCombo.IsEnabled = true; }
        };

        _coreManageBtn.Click += (_, _) => _ = UiKit.RunSafeAsync(_ctrl, async () => { await AppDialogs.ShowCoreManageDialogAsync(XamlRoot, _ctrl); await RefreshAsync(); });
        _geoManageBtn.Click += (_, _) => _ = UiKit.RunSafeAsync(_ctrl, () => AppDialogs.ShowGeoDataDialogAsync(XamlRoot, _ctrl));
        _whatsNewBtn.Click += async (_, _) =>
        {
            if (ReleaseNotesCatalog.TryGetForVersion(AppConstants.AppVersion, out var entry) && entry != null)
                await AppDialogs.ShowWhatsNewAsync(XamlRoot, entry, _ctrl.Store.CurrentLanguage);
        };

        _checkUpdateBtn.Content = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            Children = { _checkUpdateRing, _checkUpdateLbl }
        };
        _checkUpdateBtn.Click += OnCheckUpdateClick;
        _installUpdateBtn.Click += OnInstallUpdateClick;

        _paneAbout = new StackPanel { Spacing = 6 };
        _paneAbout.Children.Add(RegisterCard("\uE943", "代理运行内核", "Proxy Core Engine", "默认使用 Fletch 专属内核，也可随时切换至 Mihomo 内核，两者共享配置与规则数据", "Uses the dedicated Fletch Core by default, or switch anytime to Mihomo with shared config & rules", _coreTypeCombo));
        _paneAbout.Children.Add(RegisterCard("\uE950", "内核版本与管理", "Core Version & Management", "查看当前内核版本、状态与目录，或独立在线更新 Fletch / Mihomo 内核", "Check active core version, status, and folder, or independently update Fletch / Mihomo", new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Children = { _coreVerText, _coreManageBtn } }));
        _paneAbout.Children.Add(RegisterCard("\uE774", "GeoIP / Geosite 规则数据", "GeoData & Rule Index", "查看与更新 GeoIP / GeoSite 分流规则库与快速规则索引", "View and update GeoIP / GeoSite routing databases and fast rule index", _geoManageBtn));
        _paneAbout.Children.Add(RegisterCard("\uE946", "应用版本与在线更新", "App Version & Updates", "查看当前应用版本、本版更新日志并检查在线更新", "Check current version, release highlights, and online updates", new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { _aboutVerText, _whatsNewBtn, _checkUpdateBtn, _installUpdateBtn } }));
        _paneAbout.Children.Add(_updateInfoBar);
        _paneAbout.Children.Add(_updateProgressBar);
        _paneAbout.Children.Add(RegisterCard("\uE71B", "开源项目仓库", "Source Repository", "访问 GitHub 仓库查看源代码与发行说明", "Visit GitHub for source code and release notes", _homepageLink));

        var s = _ctrl.Store.GetSettings();
        ApplyMetricsToBuiltPanes(_lastViewportWidth);
        ApplyLocalizedLabels(s);
        PopulateValues(s);
    }

    private async void OnCheckUpdateClick(object sender, RoutedEventArgs e)
    {
        if (_isUpdatingApp) return;
        _checkUpdateBtn.IsEnabled = false;
        _checkUpdateRing.Visibility = Visibility.Visible;
        _checkUpdateRing.IsActive = true;
        var isEn = _ctrl.Store.CurrentLanguage == "en";
        try
        {
            var proxyPort = _ctrl.Core.IsRunning ? _ctrl.Store.CurrentMixedPort : 0;
            var result = await _appUpdater!.CheckForUpdatesAsync(proxyPort);
            _lastUpdateCheck = result;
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
                        ? (isEn ? $"Update available: v{result.LatestVersion} (incremental patch, restarts automatically without an installer wizard)" : $"发现新版本：v{result.LatestVersion}（增量更新，无需安装向导，下载后自动重启生效）")
                        : (isEn ? $"Update available: v{result.LatestVersion} (restarts automatically without an installer wizard)" : $"发现新版本：v{result.LatestVersion}（无需安装向导，下载后自动重启生效）");
                }
                else
                {
                    if (!string.IsNullOrWhiteSpace(result.VelopackFailureReason))
                        _ctrl.Core.AppendGuiLog($"Velopack update feed unavailable: {result.VelopackFailureReason}");
                    var isLegacyInstalled = IsLegacyUninstallerPresent;
                    var hasVerifiedFallback = result.FallbackInfo is { DownloadUrl: not null, Sha256: not null };
                    if (result.IsInstalledApp)
                    {
                        _updateInfoBar.Message = hasVerifiedFallback
                            ? (isEn ? $"Update available: v{result.LatestVersion} (delta feed unavailable — click to download and run the installer)" : $"发现新版本：v{result.LatestVersion}（自动增量通道暂时不可用，可点击下载新版安装程序直接升级）")
                            : (isEn ? $"Update available: v{result.LatestVersion} (automatic update feed unavailable — open GitHub Releases to download)" : $"发现新版本：v{result.LatestVersion}（自动更新通道暂时不可用，请点击前往 GitHub 手动下载）");
                    }
                    else if (isLegacyInstalled)
                    {
                        _updateInfoBar.Message = isEn ? $"Update available: v{result.LatestVersion} (click to migrate to automatic updates)" : $"发现新版本：v{result.LatestVersion}（点击下载新版并自动切换为免向导更新）";
                    }
                    else
                    {
                        _updateInfoBar.Message = isEn ? $"Update available: v{result.LatestVersion} (portable build — open GitHub Releases to download)" : $"发现新版本：v{result.LatestVersion}（当前为便携版，点击前往 GitHub 下载新版）";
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
    }

    private async void OnInstallUpdateClick(object sender, RoutedEventArgs e)
    {
        if (_isUpdatingApp || _installUpdateBtn.Tag is not AppUpdateCheckResult result) return;
        var isEn = _ctrl.Store.CurrentLanguage == "en";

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
                var proxyPort = _ctrl.Core.IsRunning ? _ctrl.Store.CurrentMixedPort : 0;
                var progress = new Progress<int>(pct =>
                {
                    _updateProgressBar.Value = pct;
                    _updateInfoBar.Message = isEn ? $"Downloading v{result.LatestVersion}... {pct}%" : $"正在下载 v{result.LatestVersion}... {pct}%";
                });
                await _appUpdater!.DownloadVelopackUpdateAsync(result, proxyPort, progress);
                _updateProgressBar.IsIndeterminate = true;
                _updateInfoBar.Message = isEn ? "Applying update and restarting..." : "正在应用更新并自动重启...";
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

        if ((result.IsInstalledApp || IsLegacyUninstallerPresent) && result.FallbackInfo is { DownloadUrl: not null, Sha256: not null } fallback)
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
                var proxyPort = _ctrl.Core.IsRunning ? _ctrl.Store.CurrentMixedPort : 0;
                var dlProgress = new Progress<double>(p =>
                {
                    var pct = (int)Math.Clamp(Math.Round(p * 100), 0, 100);
                    _updateProgressBar.Value = pct;
                    _updateInfoBar.Message = isEn ? $"Downloading v{result.LatestVersion}... {pct}%" : $"正在下载 v{result.LatestVersion}... {pct}%";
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

        OpenReleasePageBestEffort(result.ReleasePageUrl);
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

        foreach (var (tZh, tEn, dZh, dEn, tLbl, dLbl, ctrl) in _rowLabels)
        {
            var title = isEn ? tEn : tZh;
            var desc = isEn ? dEn : dZh;
            tLbl.Text = title;
            dLbl.Text = desc;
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
        if (!string.Equals(_lastGeneralComboLang, lang, StringComparison.OrdinalIgnoreCase))
        {
            _lastGeneralComboLang = lang;
            RebuildLocalizedComboBox(_themeCombo, ThemeOptions, isEn, FindOptionIndex(ThemeOptions, s.Theme));
        }
        _langCombo.SelectedIndex = isEn ? 1 : 0;

        if (_networkBuilt)
        {
            if (!string.Equals(_lastNetworkComboLang, lang, StringComparison.OrdinalIgnoreCase))
            {
                _lastNetworkComboLang = lang;
                RebuildLocalizedComboBox(_logLevelCombo, LogLevelOptions, isEn, FindOptionIndex(LogLevelOptions, AppConstants.NormalizeLogLevel(s.LogLevel)));
                RebuildLocalizedComboBox(_tunStackCombo, TunStackOptions, isEn, FindOptionIndex(TunStackOptions, AppConstants.NormalizeTunStack(s.TunStack)));
                RebuildLocalizedComboBox(_tunMtuCombo, TunMtuOptions, isEn, FindOptionIndex(TunMtuOptions, AppConstants.NormalizeTunMtu(s.TunMtu).ToString()));
            }
            _applyPortsBtn.Content = isEn ? "Apply" : "应用端口";
            _portsSummaryBadge.Set($"Mixed {s.MixedPort} · API {s.ClashApiPort}", "accent");
            UpdateTunSummaryBadge(s);
        }

        if (_routingBuilt)
        {
            if (!string.Equals(_lastRoutingComboLang, lang, StringComparison.OrdinalIgnoreCase))
            {
                _lastRoutingComboLang = lang;
                RebuildLocalizedComboBox(_smartModeCombo, SmartModes, isEn, FindOptionIndex(SmartModes, s.SmartMode));
                RebuildLocalizedComboBox(_dnsStrategyCombo, DnsStrategies, isEn, FindOptionIndex(DnsStrategies, s.DnsStrategy));
            }
            _applyTestUrlBtn.Content = isEn ? "Save" : "保存";
            _applyDnsBtn.Content = isEn ? "Apply" : "应用";
            _smartRegionsBtn.Content = s.SmartRegions.Count == 0
                ? I18n.T("nodes.allRegions", lang)
                : (isEn ? $"{s.SmartRegions.Count} regions" : $"已选 {s.SmartRegions.Count} 个地区");
        }

        if (_aboutBuilt)
        {
            if (!string.Equals(_lastAboutComboLang, lang, StringComparison.OrdinalIgnoreCase))
            {
                _lastAboutComboLang = lang;
                RebuildLocalizedComboBox(_coreTypeCombo, CoreTypeOptions, isEn, FindOptionIndex(CoreTypeOptions, AppConstants.NormalizeCoreType(s.CoreType)));
            }
            _coreManageBtn.Content = isEn ? "Manage Core" : "管理内核";
            _geoManageBtn.Content = isEn ? "Manage Data" : "管理数据";
            _whatsNewBtn.Content = isEn ? "What's New" : "更新日志";
            _checkUpdateLbl.Text = isEn ? "Check Updates" : "检查更新";
            UpdateInstallButtonLabel(isEn);
            _homepageLink.Content = isEn ? "Open GitHub" : "访问 GitHub";
            _aboutVerText.Text = $"v{AppConstants.AppVersion}";
            if (_coreVerText.Text is "未安装" or "Not installed")
                _coreVerText.Text = isEn ? "Not installed" : "未安装";
        }
        _loading = prevLoading;
    }

    private void UpdateTunSummaryBadge(AppSettings s)
    {
        if (!_networkBuilt) return;
        var isEn = s.Language == "en";
        var stack = AppConstants.NormalizeTunStack(s.TunStack);
        var mtu = AppConstants.NormalizeTunMtu(s.TunMtu);
        var stackLabel = stack == "system" ? (isEn ? "System" : "系统内核") : (isEn ? "Userspace" : "用户态");
        _tunSummaryBadge.Set($"{stackLabel} · MTU {mtu}", stack == "system" ? "warn" : "accent");
    }

    private void UpdateInstallButtonLabel(bool isEn)
    {
        if (!_aboutBuilt) return;
        if (_lastUpdateCheck is { IsSeamlessVelopack: true })
            _installUpdateBtn.Content = isEn ? "Update & Restart" : "立即更新并重启";
        else if ((_lastUpdateCheck is { IsInstalledApp: true } || IsLegacyUninstallerPresent)
                 && _lastUpdateCheck?.FallbackInfo is { DownloadUrl: not null, Sha256: not null })
            _installUpdateBtn.Content = isEn ? "Download & Upgrade" : "下载并升级";
        else
            _installUpdateBtn.Content = isEn ? "Open Releases" : "前往下载";
    }

    private static void OpenReleasePageBestEffort(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return;
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch { }
    }

    private static string? ComboTag(ComboBox combo) => (combo.SelectedItem as ComboBoxItem)?.Tag as string;

    private static int FindOptionIndex((string Key, string Zh, string En)[] options, string? key) =>
        Math.Max(0, Array.FindIndex(options, o => string.Equals(o.Key, key, StringComparison.OrdinalIgnoreCase)));

    private void RevertCombo(ComboBox combo, (string Key, string Zh, string En)[] options, string key)
    {
        _loading = true;
        try { combo.SelectedIndex = FindOptionIndex(options, key); }
        finally { _loading = false; }
    }

    private static void RebuildLocalizedComboBox(ComboBox combo, (string Key, string Zh, string En)[] options, bool isEn, int targetIndex)
    {
        if (combo.Items.Count == options.Length)
        {
            for (var i = 0; i < options.Length; i++)
            {
                if (combo.Items[i] is ComboBoxItem ci)
                    ci.Content = isEn ? options[i].En : options[i].Zh;
            }
        }
        else
        {
            combo.Items.Clear();
            foreach (var (key, zh, en) in options)
                combo.Items.Add(new ComboBoxItem { Content = isEn ? en : zh, Tag = key });
        }
        if (targetIndex >= 0 && targetIndex < combo.Items.Count)
            combo.SelectedIndex = targetIndex;
    }

    private void PopulateValues(AppSettings s)
    {
        var isEn = s.Language == "en";
        _loading = true;
        _langCombo.SelectedIndex = isEn ? 1 : 0;
        _themeCombo.SelectedIndex = FindOptionIndex(ThemeOptions, s.Theme);
        _autoLaunchSwitch.IsOn = s.AutoLaunch;
        _silentStartSwitch.IsOn = s.SilentStart;
        _silentStartSwitch.IsEnabled = s.AutoLaunch;
        _autoProxySwitch.IsOn = s.AutoSetSystemProxy;
        _notifySwitch.IsOn = s.Notifications;

        if (_networkBuilt)
        {
            if (_mixedPortBox.FocusState == FocusState.Unfocused) _mixedPortBox.Value = s.MixedPort;
            if (_clashPortBox.FocusState == FocusState.Unfocused) _clashPortBox.Value = s.ClashApiPort;
            _ipv6Switch.IsOn = s.EnableIpv6;
            _blockQuicSwitch.IsOn = s.BlockQuic;
            _tunStackCombo.SelectedIndex = FindOptionIndex(TunStackOptions, AppConstants.NormalizeTunStack(s.TunStack));
            _tunMtuCombo.SelectedIndex = FindOptionIndex(TunMtuOptions, AppConstants.NormalizeTunMtu(s.TunMtu).ToString());
            _tunStrictRouteSwitch.IsOn = s.TunStrictRoute;
            UpdateTunSummaryBadge(s);
            _builtinRulesSwitch.IsOn = s.UseBuiltinRules;
            _logLevelCombo.SelectedIndex = FindOptionIndex(LogLevelOptions, AppConstants.NormalizeLogLevel(s.LogLevel));
        }

        if (_routingBuilt)
        {
            _smartModeCombo.SelectedIndex = FindOptionIndex(SmartModes, s.SmartMode);
            if (_testUrlBox.FocusState == FocusState.Unfocused) _testUrlBox.Text = s.TestUrl;
            _useProfileDnsSwitch.IsOn = s.UseProfileDns;
            _dnsOverrideSwitch.IsOn = s.EnableDnsOverride;
            if (_dnsRemoteBox.FocusState == FocusState.Unfocused) _dnsRemoteBox.Text = s.DnsRemote;
            if (_dnsLocalBox.FocusState == FocusState.Unfocused) _dnsLocalBox.Text = s.DnsLocal;
            _dnsStrategyCombo.SelectedIndex = FindOptionIndex(DnsStrategies, s.DnsStrategy);
            _dnsRemoteBox.IsEnabled = s.EnableDnsOverride;
            _dnsLocalBox.IsEnabled = s.EnableDnsOverride;
            _applyDnsBtn.IsEnabled = s.EnableDnsOverride;
        }

        if (_aboutBuilt)
            _coreTypeCombo.SelectedIndex = FindOptionIndex(CoreTypeOptions, AppConstants.NormalizeCoreType(s.CoreType));
        _loading = false;
    }

    public async Task RefreshAsync()
    {
        if (!_initialized || !_isActive) return;
        var seq = ++_refreshSeq;
        var s = _ctrl.Store.GetSettings();
        ApplyLocalizedLabels(s);
        PopulateValues(s);
        if (_aboutBuilt)
            await RefreshCoreVersionAsync(seq);
    }

    private async Task RefreshCoreVersionAsync(int seq)
    {
        if (!_aboutBuilt) return;
        string? ver;
        try { ver = await _ctrl.Core.GetCoreVersionAsync(); }
        catch { ver = null; }
        CoreRuntimeStatus? liveStatus = null;
        if (_ctrl.Core.IsRunning)
        {
            try { liveStatus = await _ctrl.GetRuntimeStatusAsync(); }
            catch { liveStatus = null; }
        }
        if (seq != _refreshSeq || !_isActive || !_aboutBuilt) return;
        var isEn = _ctrl.Store.CurrentLanguage == "en";
        var isFletch = AppConstants.NormalizeCoreType(_ctrl.Store.CurrentCoreType) == AppConstants.CoreTypeFletch;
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
