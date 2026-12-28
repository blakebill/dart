using System.Diagnostics;
using Dart.App.Helpers;
using Dart.App.Services;
using Dart.Core.Localization;
using Dart.Core.Models;
using Dart.Core.Runtime;
using Dart.Core.Storage;
using Dart.Core.SystemIntegration;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Data;
using static System.Math;
using static Dart.App.Helpers.UiKit;
using static Microsoft.UI.Xaml.Visibility;
using AD = Dart.App.Dialogs.AppDialogs;
using HAlign = Microsoft.UI.Xaml.HorizontalAlignment;

namespace Dart.App.Views;

[Bindable]
public sealed partial class SettingsView : ShellPageBase {
    private static readonly bool IsLegacyUninstallerPresent = File.Exists(Path.Combine(AppContext.BaseDirectory, "unins000.exe"));
    private static readonly (string Key, string? Glyph)[] CatSpecs =
        [("general", "\uE713"), ("network", "\uE968"), ("routing", "\uE945"), ("about", "\uE946")];
    private static readonly (string Key, string Zh, string En)[] LangOpts = [("zh", "简体中文", "简体中文"), ("en", "English", "English")];
    private static readonly (string Key, string Zh, string En)[] ThemeOpts =
        [("system", "跟随系统", "Use system setting"), ("light", "浅色", "Light"), ("dark", "深色", "Dark")];
    private static readonly (string Key, string Zh, string En)[] SmartModes =
        [("balanced", "均衡选路", "Balanced"), ("latency", "低延迟优先", "Low Latency"), ("stable", "稳定性优先", "Stability First")];
    private static readonly (string Key, string Zh, string En)[] TunStackOpts =
        [(AppConstants.DefaultTunStack, "用户态（推荐）", "Userspace (Safe)"), ("system", "系统内核（实验性）", "System (Experimental)")];
    private static readonly (string Key, string Zh, string En)[] TunMtuOpts = [
        ("1280", "1280（隧道/校园网）", "1280 (Tunnel Safe)"), ("1400", "1400（二次封装）", "1400 (VPN Encap)"),
        ("1492", "1492（PPPoE 宽带）", "1492 (PPPoE)"), ("1500", "1500（标准兼容）", "1500 (Standard)"),
        ("4064", "4064（中型帧）", "4064 (Medium)"), ("9000", "9000（巨型帧高速）", "9000 (Jumbo Fast)")];
    private static readonly (string Key, string Zh, string En)[] TunDnsModeOpts =
        [("fake-ip", "Fake-IP（极速推荐）", "Fake-IP (Fastest)"), ("redir-host", "Redir-Host（真实 IP）", "Redir-Host (Real IP)")];
    private static readonly (string Key, string Zh, string En)[] DnsStrategies = [
        ("prefer_ipv4", "IPv4 优先", "Prefer IPv4"), ("prefer_ipv6", "IPv6 优先", "Prefer IPv6"),
        ("ipv4_only", "仅 IPv4", "IPv4 Only"), ("ipv6_only", "仅 IPv6", "IPv6 Only")];

    private AppUpdaterService? _appUpdater;
    private bool _isUpdatingApp, _loading, _lanAddressesLoadStarted;
    private int _lanLoadSeq;
    private string _activeCat = "general";
    private Action<string[]?, string?> _syncCatBar = null!;
    private Action<UIElement, int, bool> _navigateCatPane = null!;
    private readonly StackPanel _paneGeneral = new() { Spacing = 6 };
    private StackPanel? _paneNetwork, _paneRouting, _paneAbout;
    private SettingsExpanderCard _startupExpander = null!, _dnsExpander = null!;
    private readonly ToggleSwitch _autoLaunchSwitch = new(), _silentStartSwitch = new();
    private BadgeSlot _portsSummaryBadge = null!, _tunSummaryBadge = null!;
    private TextBlock _coreVerText = null!;
    private Button _checkUpdateBtn = null!, _installUpdateBtn = null!;
    private ProgressRing _checkUpdateRing = null!;
    private InfoBar _updateInfoBar = null!;
    private ProgressBar _updateProgressBar = null!;
    private readonly List<Action<bool, AppSettings>> _locUpdaters = [];
    private readonly List<Action<AppSettings>> _syncValues = [];

    public override string TabKey => "settings";
    protected override Task RefreshCoreAsync(CoreRuntimeStatus? s, bool f) => RefreshAsync();
    protected override void OnViewReady() => SyncBuiltPaneState();
    private void ToastSaveFailed(Exception ex) => Toast(
        $"Save failed; original configuration unchanged ({ex.Message}).", $"保存失败，原配置未改变（{ex.Message}）。", true);
    private void ToastSettingsSaved(string appliedEn, string appliedZh, string pendingEn, string pendingZh) {
        if (Ctrl.ConsistencyState is RuntimeConsistencyState.SavedNotApplied or RuntimeConsistencyState.Unknown) return;
        if (Ctrl.ConsistencyState == RuntimeConsistencyState.SavedPendingStart) Toast(pendingEn, pendingZh);
        else Toast(appliedEn, appliedZh);
    }
    private Button LocBtn(string en, string zh, bool accent = false, double minW = 0, string? autoId = null) {
        var btn = MakeBtn(accent: accent, minWidth: minW); if (autoId != null) Id(btn, autoId);
        _locUpdaters.Add((isEn, _) => btn.Content = isEn ? en : zh); return btn;
    }
    private Button LocBusyBtn(string en, string zh, out ProgressRing ring, bool accent = false, double minW = 0) {
        var btn = CreateActionButton(null, "", out var lbl, out var r, out _, withRing: true, accent: accent);
        if (minW > 0) btn.MinWidth = minW;
        ring = r!;
        _locUpdaters.Add((isEn, _) => lbl.Text = isEn ? en : zh);
        return btn;
    }
    private NumberBox BindPortBox(Func<AppSettings, int> get) {
        var nb = new NumberBox {
            Width = 160, FontSize = 13, Minimum = 1, Maximum = 65535,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact
        };
        OnWidth(w => nb.Width = w < 700 ? 116 : 160);
        _syncValues.Add(s => { if (nb.FocusState == FocusState.Unfocused) nb.Value = get(s); });
        return nb;
    }
    private TextBox BindTextBox(Func<AppSettings, string> get) {
        var tb = new TextBox { MinWidth = 220, MaxWidth = 300, FontSize = 13 };
        OnWidth(w => (tb.MinWidth, tb.MaxWidth) = w < 700 ? (130, 200) : (210, 300));
        _syncValues.Add(s => { if (tb.FocusState == FocusState.Unfocused) tb.Text = get(s); });
        return tb;
    }
    private FrameworkElement MakeToggle(Func<AppSettings, bool> get, Action<AppSettings, bool> set,
        bool restartCore = false, Func<AppSettings, bool>? shouldRestart = null, Action<bool>? onToggled = null,
        Func<bool>? isSupported = null) {
        var sw = new ToggleSwitch();
        FrameworkElement host = sw;
        ProgressRing? ring = null;
        if (restartCore) (host, ring) = WrapBusyControl(sw);
        _syncValues.Add(s => {
            sw.IsOn = get(s);
            if (isSupported != null) sw.IsEnabled = isSupported();
        });
        void SyncAuthoritative() {
            var auth = Ctrl.Store.GetSettings(); PopulateValues(auth);
            onToggled?.Invoke(get(auth));
        }
        sw.Toggled += async (_, _) => {
            if (_loading) return;
            if (isSupported != null && !isSupported()) { SyncAuthoritative(); return; }
            var (on, prev) = (sw.IsOn, get(Ctrl.Store.GetSettings())); onToggled?.Invoke(on);
            if (!restartCore) {
                try { Ctrl.Store.UpdateSettings(s => set(s, on)); } catch (Exception ex) { SyncAuthoritative(); ToastSaveFailed(ex); }
                return;
            }
            await RunBusyControlAsync(sw, ring!, async () => {
                var persisted = false;
                try {
                    var u = Ctrl.Store.UpdateSettings(s => set(s, on)); persisted = true;
                    if (shouldRestart == null || shouldRestart(u)) await Ctrl.RestartCoreIfRunningAsync();
                } catch (OperationSupersededException) { SyncAuthoritative(); } catch (Exception ex) {
                    if (persisted) try { Ctrl.Store.UpdateSettings(s => set(s, prev)); } catch { }
                    SyncAuthoritative(); if (!persisted) ToastSaveFailed(ex); else Ctrl.RaiseToast(ex.Message, true);
                }
            }, isSupported);
        };
        return host;
    }
    private Border BindToggleCard(string g, string tZh, string tEn, string dZh, string dEn,
        Func<AppSettings, bool> get, Action<AppSettings, bool> set, bool restartCore = false, Func<AppSettings, bool>? shouldRestart = null) =>
        RegCard(g, tZh, tEn, dZh, dEn, MakeToggle(get, set, restartCore, shouldRestart));
    private FrameworkElement BindCombo((string, string, string)[] opts, string init, Func<AppSettings, string> get,
        Action<string>? onSync = null, Func<string, Task>? onAsync = null, bool numSized = false, string? autoId = null,
        Func<bool>? isSupported = null) {
        Action<bool, string?>? syncRef = null;
        ComboBox cb = null!;
        ProgressRing? ring = null;
        var (combo, sync) = CreateLocalizedComboBox(opts, init, async next => {
            if (_loading) return;
            if (isSupported != null && !isSupported()) { syncRef!(IsEn, get(Ctrl.Store.GetSettings())); return; }
            var prev = get(Ctrl.Store.GetSettings());
            if (onSync != null) {
                if (EqI(next, prev)) return;
                try { onSync(next); } catch (Exception ex) { syncRef!(IsEn, get(Ctrl.Store.GetSettings())); Ctrl.RaiseToast(ex.Message, true); }
                return;
            }
            if (onAsync == null || EqI(next, prev)) return;
            await RunBusyControlAsync(cb, ring!, async () => {
                try { await onAsync(next); } catch (OperationSupersededException) { syncRef!(IsEn, get(Ctrl.Store.GetSettings())); } catch (Exception ex) { syncRef!(IsEn, get(Ctrl.Store.GetSettings())); Ctrl.RaiseToast(ex.Message, true); }
            }, isSupported);
        });
        (cb, syncRef) = (combo, sync); if (autoId != null) Id(cb, autoId);
        OnWidth(w => cb.Width = numSized ? (w < 700 ? 116 : 160) : (w < 700 ? 136 : 176));
        _locUpdaters.Add((en, s) => sync(en, get(s)));
        if (onAsync == null) return cb;
        var wrapped = WrapBusyControl(cb);
        ring = wrapped.Ring;
        return wrapped.Host;
    }
    private StackPanel BindAutoLaunchToggle(ToggleSwitch sw, bool isAuto, string failEn, string failZh) {
        var (host, ring) = WrapBusyControl(sw);
        AppSettings Save(bool v) => Ctrl.Store.UpdateSettings(s => { if (isAuto) s.AutoLaunch = v; else s.SilentStart = v; });
        void Revert(bool prev) {
            try { Save(prev); } catch { }
            var auth = Ctrl.Store.GetSettings(); var val = isAuto ? auth.AutoLaunch : auth.SilentStart;
            _loading = true;
            try {
                sw.IsOn = val;
                if (isAuto) _silentStartSwitch.IsEnabled = val;
            } finally { _loading = false; }
        }
        sw.Toggled += async (_, _) => {
            if (_loading) return;
            var on = sw.IsOn;
            if (isAuto) { _silentStartSwitch.IsEnabled = on; if (on) _startupExpander.IsExpanded = true; }
            await RunBusyControlAsync(sw, ring, async () => {
                try {
                    var next = Save(on);
                    if (!Ctrl.IsCustomDataDirectory && (isAuto || next.AutoLaunch)
                        && !await AutoLaunchService.ApplyAsync(next.AutoLaunch, next.SilentStart, interactive: true)) {
                        Revert(!on); Toast(failEn, failZh, true);
                    }
                } catch (Exception ex) { Revert(!on); Ctrl.RaiseToast(ex.Message, true); }
            }, () => isAuto || _autoLaunchSwitch.IsOn);
        };
        return host;
    }
    protected override void BuildView() {
        var (catBar, _, syncCatBar) = CreateSelectorBar(CatSpecs, "general", (cat, idx) => {
            _activeCat = cat;
            _navigateCatPane(cat switch {
                "network" => EnsureNetworkPaneBuilt(),
                "routing" => EnsureRoutingPaneBuilt(),
                "about" => EnsureAboutPaneBuilt(),
                _ => _paneGeneral
            }, idx, false);
            if (cat == "about") _ = RefreshCoreVersionAsync(++RefreshSeq);
        });
        _syncCatBar = syncCatBar; Id(catBar, "SettingsCategoryBar");
        var langCombo = BindCombo(LangOpts, "zh", s => s.Language, code => {
            ApplyLocalizedLabels(Ctrl.Store.UpdateSettings(s => s.Language = code));
            Shell.ApplyLanguageImmediately(code);
        }, autoId: "SettingsLanguageCombo");
        var themeCombo = BindCombo(ThemeOpts, "system", s => s.Theme, k => {
            Ctrl.Store.UpdateSettings(s => s.Theme = k);
            Shell.ApplyConfiguredTheme();
            _ = Shell.RefreshShellAndActiveTabAsync();
        }, autoId: "SettingsThemeCombo");
        var autoLaunchHost = BindAutoLaunchToggle(_autoLaunchSwitch, true, "Failed to update Windows auto-start setting.", "更新开机自启设置失败，已恢复原状态。");
        var silentStartHost = BindAutoLaunchToggle(_silentStartSwitch, false, "Failed to update silent start setting.", "更新静默启动设置失败，已恢复原状态。");
        _syncValues.Add(s => (_autoLaunchSwitch.IsOn, _silentStartSwitch.IsOn, _silentStartSwitch.IsEnabled) =
            (s.AutoLaunch, s.SilentStart, s.AutoLaunch));
        _startupExpander = RegExpander("\uE7E8", "开机自动启动", "Launch at Login", "登录 Windows 时自动启动 Dart",
            "Automatically launch Dart when signing in to Windows", autoLaunchHost,
            RegRow("\uEC46", "开机静默启动", "Silent Start at Login", "随系统启动时隐藏至托盘，手动启动正常显示",
                "Minimize to tray at login; manual launch opens the window", silentStartHost), true);
        var sysProxyBypassBtn = Id(MakeBtn(), "SettingsSystemProxyBypassButton");
        _locUpdaters.Add((en, s) => {
            var cnt = s.SystemProxyBypass.Count;
            sysProxyBypassBtn.Content = s.UseDefaultSystemProxyBypass
                ? (cnt == 0 ? (en ? "Default · Edit" : "默认 · 编辑") : (en ? $"Default +{cnt} · Edit" : $"默认 +{cnt} 项 · 编辑"))
                : (en ? $"{cnt} custom · Edit" : $"自定义 {cnt} 项 · 编辑");
        });
        OnClickSafe(sysProxyBypassBtn, async () => { if (await AD.ShowSystemProxyBypassDialogAsync(XamlRoot, Ctrl)) await RefreshAsync(); });
        AddTo(_paneGeneral,
            RegCard("\uF2B7", "界面显示语言", "Display Language", "选择应用程序界面显示语言", "Choose application display language", langCombo),
            RegCard("\uE793", "窗口外观主题", "App Theme", "选择浅色、深色或跟随系统主题", "Choose Light, Dark, or Windows default theme", themeCombo),
            _startupExpander,
            BindToggleCard("\uE774", "启动时自动开启系统代理", "Auto System Proxy", "启动内核时自动启用系统代理，停止时还原",
                "Enable System Proxy when core starts and restore on stop", s => s.AutoSetSystemProxy, (s, on) => s.AutoSetSystemProxy = on),
            RegCard("\uE72E", "系统代理绕过列表", "System Proxy Bypass", "配置不经过 Windows 系统代理的域名、IP 与通配符规则（保存后实时生效）",
                "Configure domains, IPs, and wildcards that bypass Windows System Proxy (applies live)", sysProxyBypassBtn),
            BindToggleCard("\uEA8F", "状态与后台异常通知", "Notifications", "在内核异常或状态变更时发送 Windows 通知",
                "Show Windows notifications for status changes and errors", s => s.Notifications, (s, on) => s.Notifications = on));
        var (subTabFrame, navCatPane) = CreateSubTabFrame(_paneGeneral, 0); _navigateCatPane = navCatPane;
        var catScroll = new ScrollViewer {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden, HorizontalScrollMode = ScrollMode.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollMode = ScrollMode.Disabled, Content = catBar
        };
        Content = Align(VStack(8, MakePanel(catScroll, new(6, 2, 6, 2)), subTabFrame), HAlign.Stretch);
    }
    private void SyncBuiltPaneState() {
        var s = Ctrl.Store.GetSettings(); OnHostMetricsChanged(LastViewportWidth, 0);
        ApplyLocalizedLabels(s); PopulateValues(s);
    }
    private StackPanel EnsureNetworkPaneBuilt() {
        if (_paneNetwork != null) return _paneNetwork;
        (_portsSummaryBadge, _tunSummaryBadge) = (new(), new());
        NumberBox mixedPortBox = BindPortBox(s => s.MixedPort), clashPortBox = BindPortBox(s => s.ClashApiPort);
        void SyncPortsBadge(AppSettings s) => _portsSummaryBadge.Set($"Mixed {s.MixedPort} · API {s.ClashApiPort}", "accent");
        void RevertPorts(bool resetBoxes) {
            var auth = Ctrl.Store.GetSettings(); PopulateValues(auth);
            if (resetBoxes) (mixedPortBox.Value, clashPortBox.Value) = (auth.MixedPort, auth.ClashApiPort);
            SyncPortsBadge(auth); UpdateTunSummaryBadge(auth);
        }
        _syncValues.Add(UpdateTunSummaryBadge);
        _locUpdaters.Add((_, s) => { SyncPortsBadge(s); UpdateTunSummaryBadge(s); });
        var applyPortsBtn = LocBusyBtn("Apply", "应用端口", out var applyPortsRing, accent: true, minW: 100);
        applyPortsBtn.Click += async (_, _) => await RunBusyControlAsync(applyPortsBtn, applyPortsRing, async () => {
            try {
                var prev = Ctrl.Store.GetSettings();
                int mp = double.IsNaN(mixedPortBox.Value) ? prev.MixedPort : (int)Round(mixedPortBox.Value),
                    cp = double.IsNaN(clashPortBox.Value) ? prev.ClashApiPort : (int)Round(clashPortBox.Value);
                SyncPortsBadge(Ctrl.Store.UpdateSettings(s => { s.MixedPort = mp; s.ClashApiPort = cp; }));
                await Ctrl.ApplySavedSettingsAsync(true);
                ToastSettingsSaved("Ports updated.", "监听端口已应用。",
                    "Ports saved; applies on next start.", "监听端口已保存，下次启动内核后生效。");
            } catch (OperationSupersededException) { RevertPorts(false); } catch (Exception ex) { RevertPorts(true); Ctrl.RaiseToast(ex.Message, true); }
        });
        var tunStackCombo = BindCombo(TunStackOpts, AppConstants.DefaultTunStack, s => AppConstants.NormalizeTunStack(s.TunStack),
            onAsync: async st => { await Ctrl.SetTunStackAsync(st); UpdateTunSummaryBadge(Ctrl.Store.GetSettings()); });
        var tunMtuCombo = BindCombo(TunMtuOpts, AppConstants.DefaultTunMtu.ToString(), s => AppConstants.NormalizeTunMtu(s.TunMtu).ToString(),
            onAsync: async key => {
                var mtu = int.TryParse(key, out var p) ? AppConstants.NormalizeTunMtu(p) : AppConstants.DefaultTunMtu;
                var hot = await Ctrl.SetTunMtuAsync(mtu);
                UpdateTunSummaryBadge(Ctrl.Store.GetSettings());
                if (hot) Toast($"Switched TUN MTU to {mtu} (live, no restart).", $"已实时切换 TUN MTU 为 {mtu}（无需重启）。");
            });
        var tunDnsModeCombo = BindCombo(TunDnsModeOpts, "fake-ip", s => AppConstants.NormalizeTunDnsMode(s.TunDnsMode),
            onAsync: async mode => {
                var prev = AppConstants.NormalizeTunDnsMode(Ctrl.Store.GetSettings().TunDnsMode);
                var u = Ctrl.Store.UpdateSettings(s => s.TunDnsMode = mode);
                try { if (u.EnableTun) await Ctrl.RestartCoreIfRunningAsync(); UpdateTunSummaryBadge(Ctrl.Store.GetSettings()); } catch (OperationSupersededException) { UpdateTunSummaryBadge(Ctrl.Store.GetSettings()); throw; } catch {
                    try { Ctrl.Store.UpdateSettings(s => s.TunDnsMode = prev); } catch { }
                    UpdateTunSummaryBadge(Ctrl.Store.GetSettings());
                    throw;
                }
            });
        var tunBypassBtn = MakeBtn();
        _locUpdaters.Add((en, s) => {
            var cnt = s.TunBypassCidrs.Count + s.TunBypassProcesses.Count + s.TunBypassDomains.Count;
            tunBypassBtn.Content = cnt == 0 ? (en ? "Configure..." : "配置绕过...") : (en ? $"{cnt} item(s) · Edit" : $"已设 {cnt} 项 · 编辑");
        });
        OnClickSafe(tunBypassBtn, async () => { if (await AD.ShowTunBypassDialogAsync(XamlRoot, Ctrl)) await RefreshAsync(); });
        FrameworkElement TunToggle(Func<AppSettings, bool> g, Action<AppSettings, bool> a, Func<bool>? isSupported = null) =>
            MakeToggle(g, a, true, static s => s.EnableTun, isSupported: isSupported);

        var allowLanSwitch = Id(new ToggleSwitch(), "SettingsAllowLanToggle");
        var bindAddrCombo = Id(new ComboBox { FontSize = 13, Padding = new(11, 5, 8, 5) }, "SettingsBindAddressCombo");
        OnWidth(w => bindAddrCombo.Width = w < 700 ? 156 : 220);
        var refreshLanBtn = new Button { Content = FluentIcon("\uE72C", 13), VerticalAlignment = Microsoft.UI.Xaml.VerticalAlignment.Center };
        var viewLanIpsBtn = LocBtn("View LAN IPs", "查看局域网地址", autoId: "SettingsViewLanIpsButton");
        var lanComboSuppress = false;
        List<LanAddressEntry> cachedLanEntries = [];

        void PopulateBindAddrCombo(bool en, AppSettings s) {
            var curBind = AppConstants.NormalizeBindAddress(s.BindAddress);
            lanComboSuppress = true;
            try {
                bindAddrCombo.Items.Clear();
                bindAddrCombo.Items.Add(new ComboBoxItem {
                    Content = en ? "All Interfaces (*)" : "全部网卡 (*)",
                    Tag = AppConstants.DefaultBindAddress
                });
                var foundCur = Eq(curBind, AppConstants.DefaultBindAddress);
                foreach (var entry in cachedLanEntries) {
                    if (Eq(entry.Address, curBind)) foundCur = true;
                    bindAddrCombo.Items.Add(new ComboBoxItem {
                        Content = $"{entry.Address} · {entry.InterfaceName}",
                        Tag = entry.Address
                    });
                }
                if (!foundCur) {
                    bindAddrCombo.Items.Add(new ComboBoxItem {
                        Content = en ? $"{curBind} (saved)" : $"{curBind}（已保存）",
                        Tag = curBind
                    });
                }
                for (var i = 0; i < bindAddrCombo.Items.Count; i++) {
                    if (bindAddrCombo.Items[i] is ComboBoxItem { Tag: string tag } && Eq(tag, curBind)) {
                        bindAddrCombo.SelectedIndex = i;
                        break;
                    }
                }
            } finally { lanComboSuppress = false; }
        }

        var allowLanExpander = new SettingsExpanderCard("\uE839", "允许局域网连接", "", allowLanSwitch,
            VStackDivided(6,
                RegRow("\uE968", "绑定监听地址", "Bind Address",
                    "选择监听全部网卡 (*) 或指定本机局域网接口 IP",
                    "Listen on all interfaces (*) or bind to a specific local interface IP",
                    HStack(6, bindAddrCombo, refreshLanBtn)),
                RegRow("\uE774", "局域网代理地址", "LAN Proxy Addresses",
                    "查看本机可用 IPv4 / IPv6 地址并一键复制 ip:port",
                    "Inspect active IPv4 / IPv6 addresses and copy ip:port endpoints",
                    viewLanIpsBtn)),
            out var allowLanTitle, out var allowLanDesc, isExpanded: true);

        void SyncAllowLanLabels(bool en, AppSettings s) {
            var bind = AppConstants.NormalizeBindAddress(s.BindAddress);
            allowLanTitle.Text = en ? "Allow LAN" : "允许局域网连接";
            var desc = s.AllowLan
                ? (en
                    ? $"LAN sharing active ({bind}:{s.MixedPort}). Trusted networks only; allow inbound port {s.MixedPort} in Windows Defender Firewall if devices cannot connect."
                    : $"已开放局域网代理（{bind}:{s.MixedPort}）。仅限受信任局域网使用；若无法连接请在 Windows Defender 防火墙放行入站端口 {s.MixedPort}。")
                : (en
                    ? "Allow other devices on your LAN to connect to the proxy port (default: 127.0.0.1 only)"
                    : "允许局域网内其他设备通过本机代理端口联网（默认仅监听 127.0.0.1）");
            allowLanDesc.Text = desc;
            SetVis(allowLanDesc, true);
            AutomationProperties.SetHelpText(allowLanSwitch, desc);
            SetA11y(refreshLanBtn, en ? "Refresh network interfaces" : "刷新本机网卡列表");
            PopulateBindAddrCombo(en, s);
        }

        _syncValues.Add(s => {
            allowLanSwitch.IsOn = s.AllowLan;
            SyncAllowLanLabels(s.Language == "en", s);
        });
        _locUpdaters.Add((en, s) => SyncAllowLanLabels(en, s));

        allowLanSwitch.Toggled += async (_, _) => {
            if (_loading) return;
            var on = allowLanSwitch.IsOn;
            var prev = Ctrl.Store.GetSettings().AllowLan;
            allowLanSwitch.IsEnabled = false;
            try {
                var hot = await Ctrl.SetAllowLanAsync(on);
                var auth = Ctrl.Store.GetSettings();
                PopulateValues(auth);
                if (hot) {
                    Toast(on ? "LAN sharing enabled (live, no restart)." : "LAN sharing disabled (live, no restart).",
                        on ? "已实时开启局域网共享（无需重启）。" : "已实时关闭局域网共享（无需重启）。");
                } else {
                    ToastSettingsSaved(
                        on ? "LAN sharing enabled." : "LAN sharing disabled.",
                        on ? "局域网共享已开启。" : "局域网共享已关闭。",
                        "LAN sharing setting saved; applies on next start.",
                        "局域网共享设置已保存，下次启动内核后生效。");
                }
            } catch (OperationSupersededException) {
                PopulateValues(Ctrl.Store.GetSettings());
            } catch (Exception ex) {
                try { Ctrl.Store.UpdateSettings(x => x.AllowLan = prev); } catch { }
                PopulateValues(Ctrl.Store.GetSettings());
                Ctrl.RaiseToast(ex.Message, true);
            } finally { allowLanSwitch.IsEnabled = true; }
        };

        bindAddrCombo.SelectionChanged += async (_, _) => {
            if (_loading || lanComboSuppress) return;
            if (bindAddrCombo.SelectedItem is not ComboBoxItem { Tag: string nextBind }) return;
            var prev = AppConstants.NormalizeBindAddress(Ctrl.Store.GetSettings().BindAddress);
            if (Eq(nextBind, prev)) return;
            bindAddrCombo.IsEnabled = false;
            try {
                var hot = await Ctrl.SetBindAddressAsync(nextBind);
                var auth = Ctrl.Store.GetSettings();
                PopulateValues(auth);
                if (hot) {
                    Toast($"Bind address switched to {auth.BindAddress} (live, no restart).",
                        $"绑定地址已实时切换为 {auth.BindAddress}（无需重启）。");
                } else {
                    ToastSettingsSaved(
                        $"Bind address updated to {auth.BindAddress}.",
                        $"绑定地址已更新为 {auth.BindAddress}。",
                        "Bind address saved; applies on next start.",
                        "绑定地址已保存，下次启动内核后生效。");
                }
            } catch (OperationSupersededException) {
                PopulateValues(Ctrl.Store.GetSettings());
            } catch (Exception ex) {
                try { Ctrl.Store.UpdateSettings(x => x.BindAddress = prev); } catch { }
                PopulateValues(Ctrl.Store.GetSettings());
                Ctrl.RaiseToast(ex.Message, true);
            } finally { bindAddrCombo.IsEnabled = true; }
        };

        async Task ReloadLanAddressesAsync() {
            var seq = ++_lanLoadSeq;
            refreshLanBtn.IsEnabled = false;
            try {
                var found = await Task.Run(LanAddressService.GetLocalLanAddresses);
                if (seq != _lanLoadSeq || !IsPageActive) return;
                cachedLanEntries = found;
                var cur = Ctrl.Store.GetSettings();
                SyncAllowLanLabels(cur.Language == "en", cur);
            } finally {
                if (seq == _lanLoadSeq) refreshLanBtn.IsEnabled = true;
            }
        }
        refreshLanBtn.Click += (_, _) => _ = ReloadLanAddressesAsync();
        OnClickSafe(viewLanIpsBtn, () => AD.ShowLanAddressesDialogAsync(XamlRoot, Ctrl));

        _paneNetwork = VStack(6,
            RegExpander("\uE968", "本地监听端口", "Listening Ports", "配置本地代理与控制接口监听端口",
                "Configure local proxy and controller API ports", _portsSummaryBadge, VStackDivided(6,
                    RegRow("\uE968", "混合代理端口", "Mixed Proxy Port", "本地 HTTP / SOCKS5 代理端口",
                        "Local HTTP & SOCKS5 proxy port", mixedPortBox),
                    RegRow("\uE943", "Clash 控制接口端口", "Clash API Port", "本地控制接口监听端口",
                        "Local controller API listening port", HStack(8, clashPortBox, applyPortsBtn))), true),
            allowLanExpander,
            BindToggleCard("\uE839", "启用 IPv6 转发", "Enable IPv6", "允许通过代理转发 IPv6（TUN 下自动配置双栈 Fake-IPv6）",
                "Forward IPv6 connections (auto dual-stack Fake-IPv6 in TUN mode)", s => s.EnableIpv6, (s, on) => s.EnableIpv6 = on, true),
            BindToggleCard("\uE711", "屏蔽代理 QUIC (UDP 443)", "Block Proxied QUIC (UDP 443)",
                "拦截非国内 UDP 443，让浏览器回退 TCP HTTP/2 减少卡顿（不影响 HALO/Hysteria2/TUIC 底层 QUIC）",
                "Reject non-CN UDP 443 so browsers fall back to TCP HTTP/2 (HALO/Hysteria2/TUIC outer QUIC unaffected)",
                s => s.BlockQuic, (s, on) => s.BlockQuic = on, true),
            RegExpander("\uE968", "TUN 虚拟网卡配置", "TUN Virtual Adapter", "调整 TUN 协议栈、MTU、路由、DNS 劫持与绕过白名单",
                "Configure TUN stack, MTU, routing, DNS hijack, and bypass lists", _tunSummaryBadge, VStackDivided(6,
                    RegRow("\uE950", "TUN 协议栈", "TUN Stack",
                        "默认纯用户态 (4 分片 smoltcp) 规避 Win11 24H2 WFP 蓝屏；系统内核栈属实验性",
                        "Pure userspace (4-shard smoltcp) prevents Win11 24H2 WFP BSODs; system stack may conflict with WFP drivers",
                        tunStackCombo),
                    RegRow("\uEC4A", "TUN 网卡 MTU", "TUN Interface MTU",
                        "1500 标准兼容；1280/1400/1492 适合隧道与 PPPoE；9000 巨型帧高速（免重启热切换）",
                        "1500 standard; 1280/1400/1492 for tunnels/PPPoE; 9000 jumbo frames (live switch)", tunMtuCombo),
                    RegRow("\uE774", "TUN DNS 模式", "TUN DNS Mode",
                        "Fake-IP 极速防污染；Redir-Host 返回真实 IP（兼容部分联机游戏或局域网工具）",
                        "Fake-IP for fastest anti-hijack DNS; Redir-Host returns real IPs for sensitive apps", tunDnsModeCombo),
                    RegRow("\uE8AB", "自动接管全局路由 (auto-route)", "TUN Auto Route",
                        "自动写入系统路由接管全机流量；关闭后仅接管手动指向 Dart TUN 的流量",
                        "Automatically install system default routes; disable for manual route-table steering",
                        TunToggle(s => s.TunAutoRoute, (s, on) => s.TunAutoRoute = on)),
                    RegCapabilityRow("\uEA18", "TUN 严格路由 (strict-route)", "TUN Strict Route",
                        "防止非局域网流量绕过 TUN；若与 WSL2 / Docker / Hyper-V / VPN 冲突可关闭",
                        "Prevent non-LAN TUN bypass; disable if conflicting with WSL2, Docker, Hyper-V, or VPNs",
                        TunToggle(s => s.TunStrictRoute, (s, on) => s.TunStrictRoute = on, () => Ctrl.KernelCapabilities.TunStrictRoute),
                        () => Ctrl.KernelCapabilities.TunStrictRoute),
                    RegRow("\uE964", "DNS 流量劫持 (dns-hijack)", "TUN DNS Hijack",
                        "自动劫持 53 端口 UDP / TCP DNS 查询交由内核解析；排查内网 DNS 冲突时可关闭",
                        "Hijack port 53 UDP/TCP DNS queries into core resolver; disable if conflicting with LAN DNS",
                        TunToggle(s => s.TunDnsHijack, (s, on) => s.TunDnsHijack = on)),
                    RegCapabilityRow("\uE839", "自动探测物理出站网卡", "Auto-Detect Interface",
                        "自动绑定物理上游网卡防止 TUN 回环；多网卡特殊路由环境可关闭",
                        "Bind physical egress NIC automatically to prevent TUN loops",
                        TunToggle(s => s.TunAutoDetectInterface, (s, on) => s.TunAutoDetectInterface = on, () => Ctrl.KernelCapabilities.TunAutoDetectInterface),
                        () => Ctrl.KernelCapabilities.TunAutoDetectInterface),
                    RegRow("\uE704", "绕过局域网与异地组网 (LAN / Tailscale)", "Bypass LAN & Private Subnets",
                        "直连绕过内网、组播与 Tailscale / ZeroTier (100.64.0.0/10)；需代理远端内网时可关闭",
                        "Bypass RFC1918 LAN, multicast, and Tailscale/ZeroTier (100.64.0.0/10); disable to proxy remote LANs",
                        TunToggle(s => s.TunBypassLan, (s, on) => s.TunBypassLan = on)),
                    RegRow("\uE72E", "自定义 TUN 绕过（网段 / 进程 / 域名）", "Custom TUN Bypass Lists",
                        "添加系统路由级绕过网段、直连绕过进程与 Fake-IP 豁免域名（开启 TUN 时生效）",
                        "Configure OS-route subnet exclusions, bypassed processes, and Fake-IP exempt domains", tunBypassBtn)), true));
        SyncBuiltPaneState();
        if (!_lanAddressesLoadStarted) {
            _lanAddressesLoadStarted = true;
            _ = ReloadLanAddressesAsync();
        }
        return _paneNetwork;
    }
    private StackPanel EnsureRoutingPaneBuilt() {
        if (_paneRouting != null) return _paneRouting;
        TextBox testUrlBox = BindTextBox(s => s.TestUrl), dnsRemoteBox = BindTextBox(s => s.DnsRemote),
                dnsLocalBox = BindTextBox(s => s.DnsLocal);
        Button applyTestUrlBtn = LocBtn("Save", "保存", accent: true),
               applyDnsBtn = LocBusyBtn("Apply", "应用", out var applyDnsRing, accent: true);
        var dnsOverrideSwitch = MakeToggle(s => s.EnableDnsOverride, (s, on) => s.EnableDnsOverride = on, true, onToggled: on => {
            dnsRemoteBox.IsEnabled = dnsLocalBox.IsEnabled = applyDnsBtn.IsEnabled = on;
            if (on) _dnsExpander.IsExpanded = true;
        });
        _syncValues.Add(s => dnsRemoteBox.IsEnabled = dnsLocalBox.IsEnabled = applyDnsBtn.IsEnabled = s.EnableDnsOverride);
        applyTestUrlBtn.Click += (_, _) => {
            try {
                testUrlBox.Text = Ctrl.Store.UpdateSettings(s => s.TestUrl = testUrlBox.Text.Trim()).TestUrl;
                Toast("Probe URL saved.", "测速探测地址已保存。");
            } catch (Exception ex) {
                var auth = Ctrl.Store.GetSettings();
                PopulateValues(auth); testUrlBox.Text = auth.TestUrl;
                Ctrl.RaiseToast(ex.Message, true);
            }
        };
        applyDnsBtn.Click += async (_, _) => await RunBusyControlAsync(applyDnsBtn, applyDnsRing, async () => {
            try {
                var u = Ctrl.Store.UpdateSettings(s => { s.DnsRemote = dnsRemoteBox.Text.Trim(); s.DnsLocal = dnsLocalBox.Text.Trim(); });
                (dnsRemoteBox.Text, dnsLocalBox.Text) = (u.DnsRemote, u.DnsLocal);
                await Ctrl.ApplySavedSettingsAsync(true);
                ToastSettingsSaved("DNS servers updated.", "DNS 服务器地址已应用。",
                    "DNS servers saved; applies on next start.", "DNS 服务器地址已保存，下次启动内核后生效。");
            } catch (OperationSupersededException) { PopulateValues(Ctrl.Store.GetSettings()); } catch (Exception ex) {
                var auth = Ctrl.Store.GetSettings();
                PopulateValues(auth); (dnsRemoteBox.Text, dnsLocalBox.Text) = (auth.DnsRemote, auth.DnsLocal);
                Ctrl.RaiseToast(ex.Message, true);
            }
        }, () => Ctrl.Store.GetSettings().EnableDnsOverride);
        var dnsStratCombo = BindCombo(DnsStrategies, "prefer_ipv4", s => s.DnsStrategy, onAsync: async st => {
            if (!Ctrl.KernelCapabilities.ProxyIpVersion) return;
            var prev = Ctrl.Store.GetSettings().DnsStrategy;
            Ctrl.Store.UpdateSettings(s => s.DnsStrategy = st);
            try { await Ctrl.RestartCoreIfRunningAsync(); } catch (OperationSupersededException) { throw; } catch { try { Ctrl.Store.UpdateSettings(s => s.DnsStrategy = prev); } catch { } throw; }
        }, isSupported: () => Ctrl.KernelCapabilities.ProxyIpVersion);
        var smartModeCombo = BindCombo(SmartModes, "balanced", s => s.SmartMode, onAsync: mode => Ctrl.SetSmartModeAsync(mode));
        _dnsExpander = RegExpander("\uE713", "覆写订阅 DNS 配置", "Override Subscription DNS", "使用自定义防污染 DNS（TUN 模式下自动启用 Fake-IP）",
            "Use custom anti-hijack DNS (auto Fake-IP in TUN mode)", dnsOverrideSwitch, VStackDivided(6,
                RegRow("\uE753", "远程加密 DNS", "Remote Encrypted DNS", "用于代理域名的远程加密 DNS 服务器",
                    "Encrypted DNS servers for proxied domains", dnsRemoteBox),
                RegRow("\uE80F", "国内直连 DNS", "Direct Local DNS", "用于直连域名与节点解析的本地 DNS 服务器",
                    "Local DNS servers for direct domains and nodes", HStack(8, dnsLocalBox, applyDnsBtn)),
                RegCapabilityRow("\uE8AB", "双栈解析策略", "IPv4 / IPv6 Strategy", "指定域名解析时的 IPv4 / IPv6 优先顺序",
                    "Preferred IPv4 / IPv6 resolution order", dnsStratCombo, () => Ctrl.KernelCapabilities.ProxyIpVersion)), true);
        _paneRouting = VStack(6,
            RegExpander("\uE945", "Smart 智能选路引擎", "Smart Routing Engine", "启发式追踪时延、抖动与连接质量，自适应锁定最优链路",
                "Tracks latency, jitter, and live health to lock onto optimal routes seamlessly", smartModeCombo,
                RegRow("\uEC4A", "延迟探测地址", "Latency Probe URL", "节点延迟探测所使用的测试 URL",
                    "URL used for node latency probing", HStack(8, testUrlBox, applyTestUrlBtn)), true),
            BindToggleCard("\uE8A5", I18n.T("settings.builtinRules", "zh"), I18n.T("settings.builtinRules", "en"),
                I18n.T("settings.builtinRulesDesc", "zh"), I18n.T("settings.builtinRulesDesc", "en"),
                s => s.UseBuiltinRules, (s, on) => s.UseBuiltinRules = on, true),
            BindToggleCard("\uE72E", "使用配置文件 DNS 与 Hosts 映射", "Use Profile DNS & Hosts",
                "保留订阅 hosts 映射，仅让节点关联域名与内网后缀走订阅私有 DNS",
                "Keep profile hosts mappings and route only node domains & private suffixes via profile DNS",
                s => s.UseProfileDns, (s, on) => s.UseProfileDns = on, true), _dnsExpander);
        SyncBuiltPaneState(); return _paneRouting;
    }
    private StackPanel EnsureAboutPaneBuilt() {
        if (_paneAbout != null) return _paneAbout;
        (_appUpdater, _coreVerText) = (_appUpdater ?? new(Ctrl.Updates), Txt(size: 12.5, subtle: true));
        var mainCfgBadge = new BadgeSlot();
        var globalMergeBadge = new BadgeSlot();
        Button coreManageBtn = LocBtn("Manage Core", "管理内核", autoId: "SettingsCoreManageButton"),
               resetMainCfgBtn = LocBtn("Reset", "恢复默认", autoId: "SettingsResetMainConfigButton"),
               editMainCfgBtn = LocBtn("Edit Main Config", "编辑主配置", autoId: "SettingsEditMainConfigButton"),
               resetGlobalMergeBtn = LocBtn("Reset", "清除", autoId: "SettingsResetGlobalProfileMergeButton"),
               editGlobalMergeBtn = LocBtn("Edit Merge YAML", "编辑全局覆写", autoId: "SettingsEditGlobalProfileMergeButton"),
               geoManageBtn = LocBtn("Manage Data", "管理数据", autoId: "SettingsGeoManageButton"),
               whatsNewBtn = LocBtn("What's New", "更新日志");
        void SyncMainCfgUi(bool en, AppSettings s) {
            var hasCustom = !string.IsNullOrWhiteSpace(s.MainConfigYaml);
            mainCfgBadge.Set(hasCustom ? (en ? "Customized" : "已自定义") : (en ? "Default" : "默认"),
                hasCustom ? "accent" : "neutral");
            SetVis(resetMainCfgBtn, hasCustom);
        }
        _syncValues.Add(s => SyncMainCfgUi(s.Language == "en", s));
        _locUpdaters.Add(SyncMainCfgUi);
        OnClickSafe(editMainCfgBtn, async () => {
            await AD.ShowMainConfigEditorDialogAsync(XamlRoot, Ctrl); await RefreshAsync();
        });
        OnClickSafe(resetMainCfgBtn, async () => {
            if (await AD.ShowResetMainConfigConfirmDialogAsync(XamlRoot, Ctrl)) await RefreshAsync();
        });
        void SyncGlobalMergeUi(bool en, AppSettings s) {
            var hasCustom = !string.IsNullOrWhiteSpace(s.GlobalProfileMergeYaml);
            globalMergeBadge.Set(hasCustom ? (en ? "Customized" : "已自定义") : (en ? "None" : "未设置"),
                hasCustom ? "accent" : "neutral");
            SetVis(resetGlobalMergeBtn, hasCustom);
        }
        _syncValues.Add(s => SyncGlobalMergeUi(s.Language == "en", s));
        _locUpdaters.Add(SyncGlobalMergeUi);
        OnClickSafe(editGlobalMergeBtn, async () => {
            await AD.ShowGlobalProfileMergeEditorDialogAsync(XamlRoot, Ctrl); await RefreshAsync();
        });
        OnClickSafe(resetGlobalMergeBtn, async () => {
            if (await AD.ShowResetGlobalProfileMergeConfirmDialogAsync(XamlRoot, Ctrl)) await RefreshAsync();
        });
        var checkUpdateLbl = new TextBlock { FontSize = 12.5 };
        (_checkUpdateRing, _checkUpdateBtn) = (MakeProgressRing(14), Id(MakeBtn(), "SettingsCheckUpdateButton"));
        _checkUpdateBtn.Content = HStack(6, _checkUpdateRing, checkUpdateLbl);
        (_installUpdateBtn = MakeBtn(accent: true)).Visibility = Collapsed;
        var homepageLink = new HyperlinkButton { Content = "GitHub Repository", FontSize = 12.5 };
        homepageLink.Click += (_, _) => TryOpenShellTarget(AppConstants.HomepageUrl);
        _updateInfoBar = MakeInfoBar(closable: true);
        _updateProgressBar = new() { Minimum = 0, Maximum = 100, Value = 0, Visibility = Collapsed, Margin = new(0, 2, 0, 8) };
        _locUpdaters.Add((en, _) => {
            (checkUpdateLbl.Text, homepageLink.Content) = (en ? "Check Updates" : "检查更新", en ? "Open GitHub" : "访问 GitHub");
            UpdateInstallButtonLabel(en);
            if (_coreVerText.Text is "未安装" or "Not installed") _coreVerText.Text = en ? "Not installed" : "未安装";
        });
        OnClickSafe(coreManageBtn, async () => { await AD.ShowCoreManageDialogAsync(XamlRoot, Ctrl); await RefreshAsync(); });
        OnClickSafe(geoManageBtn, () => AD.ShowGeoDataDialogAsync(XamlRoot, Ctrl));
        whatsNewBtn.Click += async (_, _) => {
            if (ReleaseNotesCatalog.TryGetEffectiveForVersion(AppConstants.AppVersion, out var entry) && entry != null)
                await AD.ShowWhatsNewAsync(XamlRoot, entry, Lang);
        };
        _checkUpdateBtn.Click += OnCheckUpdateClick; _installUpdateBtn.Click += OnInstallUpdateClick;
        var verRow = HStack(8, Txt($"v{AppConstants.AppVersion}", 12.5, subtle: true), whatsNewBtn, _checkUpdateBtn, _installUpdateBtn);
        _paneAbout = VStack(6,
            RegCard("\uE950", "内核版本与管理", "Core Version & Management", "查看当前 Fletch 内核版本与状态，或独立在线更新内核",
                "Check Fletch Core version and status, or update Fletch Core independently", HStack(10, _coreVerText, coreManageBtn)),
            RegCard("\uE943", "主配置文件 (YAML)", "Main Configuration (YAML)",
                "编辑全局参数、嗅探、TUN、自定义 DNS 与前置规则（保存后持久化并自动合并）",
                "Edit global params, sniffer, TUN, custom DNS, and extra rules (persisted & merged automatically)",
                HStack(8, mainCfgBadge, resetMainCfgBtn, editMainCfgBtn)),
            RegCard("\uE71D", "全局配置覆写 (Merge YAML)", "Global Profile Merge (YAML)",
                "为所有订阅统一叠加前置/后置规则、节点、策略组、DNS、Hosts 与规则集（更新订阅后不丢失）",
                "Layer shared prepend/append rules, proxies, groups, DNS, hosts, and providers across all profiles",
                HStack(8, globalMergeBadge, resetGlobalMergeBtn, editGlobalMergeBtn)),
            RegCard("\uE774", "GeoIP / Geosite 规则数据", "GeoData & Rule Index", "查看与更新统一规则索引 fletch.fgd（GeoIP / GeoSite / Country / ASN）",
                "View and update unified rule index fletch.fgd (GeoIP, GeoSite, Country & ASN)", geoManageBtn),
            RegCard("\uE946", "应用版本与在线更新", "App Version & Updates", "查看当前应用版本、本版更新日志并检查在线更新",
                "Check current version, release highlights, and online updates", verRow),
            _updateInfoBar, _updateProgressBar,
            RegCard("\uE71B", "开源项目仓库", "Source Repository", "访问 GitHub 仓库查看源代码与发行说明",
                "Visit GitHub for source code and release notes", homepageLink));
        SyncBuiltPaneState(); return _paneAbout;
    }
    private static bool CanRunFallback(AppUpdateCheckResult? r) =>
        r != null && (r.IsInstalledApp || IsLegacyUninstallerPresent) && r.FallbackInfo is { DownloadUrl: not null, Sha256: not null };
    private static void OpenRelease(AppUpdateCheckResult r) {
        if (!string.IsNullOrWhiteSpace(r.ReleasePageUrl)) TryOpenShellTarget(r.ReleasePageUrl);
    }
    private void ShowUpdateBar(InfoBarSeverity sev, string msg, bool closable = true) {
        (_updateInfoBar.IsOpen, _updateInfoBar.IsClosable, _updateInfoBar.Severity, _updateInfoBar.Message, _updateInfoBar.Visibility) =
            (false, closable, sev, msg, Visible);
        _updateInfoBar.IsOpen = true;
    }
    private void SetUpdateBusy(bool busy) {
        (_isUpdatingApp, _updateProgressBar.IsIndeterminate) = (busy, false);
        _installUpdateBtn.IsEnabled = _checkUpdateBtn.IsEnabled = _updateInfoBar.IsClosable = !busy;
        if (busy) _updateProgressBar.Value = 0; SetVis(_updateProgressBar, busy);
    }
    private static string FormatUpdateMessage(AppUpdateCheckResult r, bool en) {
        var (nEn, nZh) = r.IsSeamlessVelopack
            ? (r.IsDeltaUpdate ? ("incremental patch, restarts automatically", "增量更新，下载后自动重启生效")
                               : ("restarts automatically without a wizard", "无需安装向导，下载后自动重启生效"))
            : r.IsInstalledApp
                ? (r.FallbackInfo is { DownloadUrl: not null, Sha256: not null }
                    ? ("delta feed unavailable — click to download installer", "增量通道暂不可用，可点击下载安装程序升级")
                    : ("update feed unavailable — open GitHub Releases", "更新通道暂不可用，请前往 GitHub 下载"))
                : IsLegacyUninstallerPresent ? ("click to migrate to automatic updates", "点击下载并切换为免向导更新")
                                             : ("portable build — open GitHub Releases", "当前为便携版，点击前往 GitHub 下载");
        return en ? $"Update available: v{r.LatestVersion} ({nEn})" : $"发现新版本：v{r.LatestVersion}（{nZh}）";
    }
    private async void OnCheckUpdateClick(object sender, RoutedEventArgs e) {
        if (_isUpdatingApp) return;
        _checkUpdateBtn.IsEnabled = false; SetRingActive(_checkUpdateRing, true);
        var en = IsEn;
        try {
            var r = await _appUpdater!.CheckForUpdatesAsync(Ctrl.Core.IsRunning ? Ctrl.Store.CurrentMixedPort : 0);
            _updateProgressBar.Visibility = Collapsed;
            if (!r.HasUpdate) {
                ShowUpdateBar(InfoBarSeverity.Success, en ? "You are on the latest version." : "当前已是最新版本。");
                _installUpdateBtn.Visibility = Collapsed;
                return;
            }
            if (!r.IsSeamlessVelopack && !string.IsNullOrWhiteSpace(r.VelopackFailureReason))
                Ctrl.Core.AppendGuiLog($"Velopack update feed unavailable: {r.VelopackFailureReason}");
            ShowUpdateBar(InfoBarSeverity.Informational, FormatUpdateMessage(r, en));
            (_installUpdateBtn.Tag, _installUpdateBtn.Visibility) = (r, Visible); UpdateInstallButtonLabel(en);
        } catch (Exception ex) { ShowUpdateBar(InfoBarSeverity.Error, ex.Message); } finally { SetRingActive(_checkUpdateRing, false); _checkUpdateBtn.IsEnabled = !_isUpdatingApp; }
    }
    private async void OnInstallUpdateClick(object sender, RoutedEventArgs e) {
        if (_isUpdatingApp || _installUpdateBtn.Tag is not AppUpdateCheckResult r) return;
        if (!r.IsSeamlessVelopack && !CanRunFallback(r)) { OpenRelease(r); return; }
        var en = IsEn; SetUpdateBusy(true);
        ShowUpdateBar(InfoBarSeverity.Informational, en ? $"Downloading v{r.LatestVersion}..." : $"正在下载 v{r.LatestVersion}...", false);
        try {
            var port = Ctrl.Core.IsRunning ? Ctrl.Store.CurrentMixedPort : 0;
            Action<int> onPct = pct => (_updateProgressBar.Value, _updateInfoBar.Message) =
                (pct, en ? $"Downloading v{r.LatestVersion}... {pct}%" : $"正在下载 v{r.LatestVersion}... {pct}%");
            Action apply;
            if (r.IsSeamlessVelopack) {
                await _appUpdater!.DownloadVelopackUpdateAsync(r, port, new Progress<int>(onPct));
                apply = () => _appUpdater.ScheduleSilentApplyAndRestart(r);
            } else {
                var exe = await Ctrl.Updates.DownloadVerifiedAppInstallerAsync(r.FallbackInfo!, port,
                    new Progress<double>(p => onPct((int)Clamp(Round(p * 100), 0, 100))));
                apply = () => Process.Start(new ProcessStartInfo(exe) {
                    UseShellExecute = true, WorkingDirectory = FileUtils.ResolveSafeExternalWorkingDirectory(exe)
                });
            }
            (_updateProgressBar.IsIndeterminate, _updateInfoBar.Message) = (true, r.IsSeamlessVelopack
                ? (en ? "Applying update and restarting..." : "正在应用更新并自动重启...")
                : (en ? "Preparing update and closing..." : "正在停止服务并启动安装程序..."));
            if (!await App.CurrentApp.PrepareForUpdateExitAsync()) return;
            try { apply(); } catch { OpenRelease(r); } finally { App.CurrentApp.FinishExitAfterUpdatePrepared(); }
        } catch (Exception ex) {
            SetUpdateBusy(false); ShowUpdateBar(InfoBarSeverity.Error, ex.Message);
            Ctrl.RaiseToast(ex.Message, true);
            if (!r.IsSeamlessVelopack) OpenRelease(r);
        }
    }
    private void TrackRow(string tZh, string tEn, string dZh, string dEn, TextBlock tLbl, TextBlock dLbl, FrameworkElement? ctrl) =>
        _locUpdaters.Add((en, _) => {
            var desc = en ? dEn : dZh;
            (tLbl.Text, dLbl.Text) = (en ? tEn : tZh, desc);
            if (desc.Length == 0) return;
            if (ctrl is Control c) AutomationProperties.SetHelpText(c, desc);
            else if (ctrl is Panel p) foreach (var ch in p.Children) if (ch is Control cc and not ProgressRing) AutomationProperties.SetHelpText(cc, desc);
        });
    private Border RegCard(string g, string tZh, string tEn, string dZh, string dEn, FrameworkElement right) {
        var c = MakeSettingsCard(g, tZh, dZh, right, out var t, out var d);
        TrackRow(tZh, tEn, dZh, dEn, t, d, right); return c;
    }
    private SettingsExpanderCard RegExpander(string g, string tZh, string tEn, string dZh, string dEn,
        FrameworkElement? right, UIElement body, bool exp) {
        var c = new SettingsExpanderCard(g, tZh, dZh, right, body, out var t, out var d, exp);
        TrackRow(tZh, tEn, dZh, dEn, t, d, right); return c;
    }
    private Grid RegRow(string g, string tZh, string tEn, string dZh, string dEn, FrameworkElement right) {
        var r = BuildSettingsHeader(g, tZh, dZh, right, out var t, out var d);
        r.Padding = new(0, 2, 0, 2);
        TrackRow(tZh, tEn, dZh, dEn, t, d, right); return r;
    }
    private Grid RegCapabilityRow(string g, string tZh, string tEn, string dZh, string dEn,
        FrameworkElement right, Func<bool> isSupported) {
        var r = BuildSettingsHeader(g, tZh, dZh, right, out var t, out var d);
        r.Padding = new(0, 2, 0, 2);
        _locUpdaters.Add((en, _) => {
            var supported = isSupported();
            var baseDesc = en ? dEn : dZh;
            var desc = supported ? baseDesc
                : $"{baseDesc}{(en ? " (Requires a newer Fletch core)" : "（需要更新 Fletch 内核）")}";
            (t.Text, d.Text) = (en ? tEn : tZh, desc);
            if (right is Control c) {
                c.IsEnabled = supported;
                if (desc.Length > 0) AutomationProperties.SetHelpText(c, desc);
            } else if (right is Panel p) {
                foreach (var ch in p.Children) if (ch is Control cc and not ProgressRing) {
                    cc.IsEnabled = supported;
                    if (desc.Length > 0) AutomationProperties.SetHelpText(cc, desc);
                }
            }
        });
        return r;
    }
    internal (int CardCount, int LegacyExpanderCount, bool ToggleWorked) ExerciseAllCategoriesForTest() {
        EnsureBuilt(); EnsureNetworkPaneBuilt();
        EnsureRoutingPaneBuilt(); EnsureAboutPaneBuilt();
        var init = _startupExpander.IsExpanded; _startupExpander.IsExpanded = !init;
        var toggled = _startupExpander.IsExpanded; _startupExpander.IsExpanded = init;
        int cards = 0, legacy = 0;
        foreach (var p in (StackPanel?[])[_paneGeneral, _paneNetwork, _paneRouting, _paneAbout])
            if (p != null) CountExpanders(p, ref cards, ref legacy);
        return (cards, legacy, toggled != init && _startupExpander.IsExpanded == init);
    }
    private static void CountExpanders(UIElement root, ref int cards, ref int legacy) {
        if (root is SettingsExpanderCard) cards++; else if (root is Expander) legacy++;
        if (root is Panel p) foreach (var c in p.Children) CountExpanders(c, ref cards, ref legacy);
        else if (root is Border { Child: { } bc }) CountExpanders(bc, ref cards, ref legacy);
        else if (root is ContentControl { Content: UIElement cc }) CountExpanders(cc, ref cards, ref legacy);
    }
    private void ApplyLocalizedLabels(AppSettings s) {
        var en = s.Language == "en";
        _syncCatBar([en ? "General & Startup" : "常规与启动", en ? "Network & Ports" : "网络与端口",
            I18n.T("settings.catRouting", s.Language), en ? "Core & About" : "内核与关于"], _activeCat);
        foreach (var update in _locUpdaters) update(en, s);
    }
    private void UpdateTunSummaryBadge(AppSettings s) {
        if (_paneNetwork == null) return;
        var (en, stack) = (s.Language == "en", AppConstants.NormalizeTunStack(s.TunStack));
        var sLbl = stack == "system" ? (en ? "System" : "系统内核") : (en ? "Userspace" : "用户态");
        var cnt = s.TunBypassCidrs.Count + s.TunBypassProcesses.Count + s.TunBypassDomains.Count;
        var bSfx = cnt > 0 ? (en ? $" · {cnt} bypass" : $" · 绕过 {cnt}") : "";
        _tunSummaryBadge.Set($"{sLbl} · MTU {AppConstants.NormalizeTunMtu(s.TunMtu)}{bSfx}", stack == "system" ? "warn" : "accent");
    }
    private void UpdateInstallButtonLabel(bool en) {
        if (_paneAbout == null) return;
        var r = _installUpdateBtn.Tag as AppUpdateCheckResult;
        _installUpdateBtn.Content = r is { IsSeamlessVelopack: true } ? (en ? "Update & Restart" : "立即更新并重启")
            : CanRunFallback(r) ? (en ? "Download & Upgrade" : "下载并升级") : (en ? "Open Releases" : "前往下载");
    }
    private void PopulateValues(AppSettings s) {
        _loading = true;
        try { foreach (var fn in _syncValues) fn(s); } finally { _loading = false; }
    }
    private async Task RefreshAsync() {
        if (!Initialized || !IsPageActive) return;
        var (seq, s) = (++RefreshSeq, Ctrl.Store.GetSettings());
        ApplyLocalizedLabels(s); PopulateValues(s);
        if (_paneAbout != null) await RefreshCoreVersionAsync(seq);
    }
    private async Task RefreshCoreVersionAsync(int seq) {
        if (_paneAbout == null) return;
        static async Task<T?> SafeAsync<T>(Func<Task<T?>> fn) where T : class {
            try { return await fn(); } catch { return null; }
        }
        var verTask = SafeAsync(() => Ctrl.Core.GetCoreVersionAsync());
        var infoTask = Ctrl.Core.IsRunning
            ? SafeAsync(() => Ctrl.GetCachedFletchInfoAsync())
            : Task.FromResult<FletchInfoResponse?>(null);
        await Task.WhenAll(verTask, infoTask);
        if (seq != RefreshSeq || !IsPageActive || _paneAbout == null) return;
        var (ver, info) = (verTask.Result, infoTask.Result);
        var accel = EqI(info?.GeodataBackend, "fgd-mmap") ? L(" · Fast Index", " · 规则加速") : "";
        _coreVerText.Text = ver != null ? $"Fletch v{ver}{accel}" : L("Not installed", "未安装");
    }
}
