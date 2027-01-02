using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Dart.App.Helpers;
using Dart.Core.Localization;
using Dart.Core.Models;
using Dart.Core.Parsers;
using Dart.Core.Runtime;
using Dart.Core.Services;
using Dart.Core.SystemIntegration;
using Microsoft.UI.Dispatching;
using static System.Math;
using static Dart.App.Services.VelopackLifecycle;
using W32 = Dart.Core.SystemIntegration.Win32Native;

namespace Dart.App.Services;

public sealed partial class SystemTrayIcon : IDisposable {
    private const uint TrayUid = 1001;
    private const nuint CmdToggleCore = 2001, CmdToggleSysProxy = 2002, CmdToggleTun = 2003, CmdShowWindow = 2020, CmdQuit = 2030;
    private const nuint DynamicCmdBase = 3000;
    private static readonly (nuint Cmd, string Mode, string Key)[] ClashModes = [
        (2010, "rule", "mode.rule"), (2011, "global", "mode.global"),
        (2012, "direct", "mode.direct"), (2013, "block", "mode.block")
    ];
    private static readonly string[] OutboundStrategies = [AppConstants.SmartGroup, AppConstants.AutoGroup, AppConstants.FallbackGroup];
    private static readonly (ProxyEnvShell Shell, string Label, string ToastKey)[] ProxyEnvShells = [
        (ProxyEnvShell.PowerShell, "PowerShell", "tray.copiedPowerShell"),
        (ProxyEnvShell.Cmd, "CMD", "tray.copiedCmd"),
        (ProxyEnvShell.Bash, "Bash", "tray.copiedBash")
    ];
    private static readonly string[] SlotFiles = ["icon.ico", "tray-stopped.png", "tray-running.png", "tray-tun.png"];
    private static readonly ConcurrentDictionary<nint, SystemTrayIcon> ActiveInstances = new();
    [ThreadStatic] private static SystemTrayIcon? _creatingInstance;

    private readonly DartController _controller;
    private readonly DispatcherQueue _dispatcher;
    private readonly Action<string?> _showWindow;
    private readonly Action _stateChangedHandler;
    private readonly Func<Task> _toggleCoreWithUiAsync, _quitAsync;
    private readonly nint[] _icons = new nint[4];
    private readonly TrayContextMenuSession _menuSession = new();
    private nint _hwnd, _suspendResumeHandle;
    private string? _windowClassName, _pendingBalloonTab;
    private uint _wmTaskbarCreated;
    private bool _added;
    private volatile bool _isDeepSleeping;
    private int _lastVisualMode = -1, _loadedIconSize, _loadedIconHeight, _iconLoadMask;
    private string _currentTip = AppConstants.AppName;
    private long _lastTipTick, _lastShowClickAt, _lastHoverTick, _prevUp, _prevDown, _latestUp, _latestDown;

    public SystemTrayIcon(DartController controller, DispatcherQueue dispatcher,
        Action<string?> showWindow, Func<Task> toggleCoreWithUiAsync, Func<Task> quitAsync) {
        (_controller, _dispatcher, _showWindow, _toggleCoreWithUiAsync, _quitAsync) =
            (controller, dispatcher, showWindow, toggleCoreWithUiAsync, quitAsync);
        _stateChangedHandler = () => _dispatcher.TryEnqueue(RefreshStatus);
        _controller.StateChanged += _stateChangedHandler; _controller.TrafficUpdated += OnTrafficSample;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static nint NativeWndProc(nint hWnd, uint msg, nuint wParam, nint lParam) {
        if (msg == W32.WM_NCDESTROY) { ActiveInstances.TryRemove(hWnd, out _); return W32.DefWindowProcW(hWnd, msg, wParam, lParam); }
        return ActiveInstances.TryGetValue(hWnd, out var inst) || (inst = _creatingInstance) != null
            ? inst.WndProc(hWnd, msg, wParam, lParam) : W32.DefWindowProcW(hWnd, msg, wParam, lParam);
    }

    public void Initialize() {
        var className = _windowClassName = $"DartTrayMessageWindow_{Environment.ProcessId}";
        _wmTaskbarCreated = W32.RegisterWindowMessageW("TaskbarCreated");
        var hInst = W32.GetModuleHandleW(null); var classPtr = Marshal.StringToHGlobalUni(className);
        try {
            nint proc; unsafe { proc = (nint)(delegate* unmanaged[Stdcall]<nint, uint, nuint, nint, nint>)&NativeWndProc; }
            var wc = new W32.WNDCLASSEXW {
                cbSize = (uint)Unsafe.SizeOf<W32.WNDCLASSEXW>(), lpfnWndProc = proc, hInstance = hInst, lpszClassName = classPtr
            };
            W32.RegisterClassExW(ref wc);
        } finally { Marshal.FreeHGlobal(classPtr); }
        _creatingInstance = this;
        try {
            if ((_hwnd = W32.CreateWindowExW(0, className, "DartTrayHost", 0, 0, 0, 0, 0, 0, 0, hInst, 0)) != 0)
                ActiveInstances[_hwnd] = this;
        } finally { _creatingInstance = null; }
        if (_hwnd != 0) TryIgnore(() =>
            _suspendResumeHandle = W32.RegisterSuspendResumeNotification(_hwnd, W32.DEVICE_NOTIFY_WINDOW_HANDLE));
        ReloadIconsForCurrentDpi(force: true); _lastVisualMode = CurrentVisualMode();
        _currentTip = FormatStoppedTooltip();
        var nid = CreateNotifyData(_currentTip, ActiveIconHandle()); _added = W32.Shell_NotifyIconW(W32.NIM_ADD, ref nid);
    }
    public void ApplyTheme(bool isDark) => TryIgnore(() => {
        _ = W32.SetPreferredAppMode(isDark ? 2 : 3); W32.FlushMenuThemes();
    });
    private static int GetSmIcon(int m, uint dpi) {
        try { return Clamp(W32.GetSystemMetricsForDpi(m, dpi), 16, 64); } catch { return Clamp(W32.GetSystemMetrics(m), 16, 64); }
    }
    private void DestroyIcons() {
        for (var i = 0; i < _icons.Length; i++)
            if (_icons[i] != 0) { W32.DestroyIcon(_icons[i]); _icons[i] = 0; }
    }
    private void ReloadIconsForCurrentDpi(bool force = false) {
        uint dpi = 96; TryIgnore(() => dpi = Max(96u, W32.GetDpiForSystem()));
        int cx = GetSmIcon(W32.SM_CXSMICON, dpi), cy = GetSmIcon(W32.SM_CYSMICON, dpi);
        if (!force && cx == _loadedIconSize && cy == _loadedIconHeight) return;
        (_loadedIconSize, _loadedIconHeight, _iconLoadMask) = (cx, cy, 0); DestroyIcons();
    }
    private nint EnsureIcon(int slot) {
        var bit = 1 << slot; if ((_iconLoadMask & bit) != 0) return _icons[slot];
        _iconLoadMask |= bit;
        int cx = _loadedIconSize > 0 ? _loadedIconSize : 16, cy = _loadedIconHeight > 0 ? _loadedIconHeight : cx;
        var path = Path.Combine(AppContext.BaseDirectory, "Assets", SlotFiles[slot]);
        try {
            if (!File.Exists(path)) return 0;
            _icons[slot] = slot == 0 ? W32.LoadImageW(0, path, W32.IMAGE_ICON, cx, cy, W32.LR_LOADFROMFILE)
                : File.ReadAllBytes(path) is { Length: >= 24 } b
                    ? W32.CreateIconFromResourceEx(b, (uint)b.Length, true, 0x00030000, cx, cy, 0) : 0;
        } catch { _icons[slot] = 0; }
        return _icons[slot];
    }
    private int CurrentVisualMode() => !_controller.Core.IsRunning ? 0 : (_controller.Store.CurrentEnableTun ? 2 : 1);
    private string FormatStoppedTooltip() =>
        BackgroundNotificationRouter.FormatTrayStoppedTooltip(_controller.StartupIssueKind, _controller.Store.CurrentLanguage);
    private static string FormatRateTip(long up, long down) =>
        $"{AppConstants.AppName}\n↑ {I18n.FormatRate(up)}   ↓ {I18n.FormatRate(down)}";
    private static bool IsSigRateChange(long c, long p) => (p == 0) != (c == 0) || Abs(c - p) >= Max(1024, Max(p, c) * 0.15);
    private nint ActiveIconHandle() => CurrentVisualMode() switch {
        2 when EnsureIcon(3) is not 0 and var tun => tun,
        >= 1 when EnsureIcon(2) is not 0 and var run => run,
        0 when EnsureIcon(1) is not 0 and var stop => stop,
        _ => EnsureIcon(0)
    };
    private void ApplyTip(string tip, bool force = false) {
        if (_hwnd == 0 || (!_added && !force) || (!force && string.Equals(_currentTip, tip, StringComparison.Ordinal))) return;
        _currentTip = tip; var nid = CreateNotifyData(tip, ActiveIconHandle());
        _added = (_added && W32.Shell_NotifyIconW(W32.NIM_MODIFY, ref nid)) || W32.Shell_NotifyIconW(W32.NIM_ADD, ref nid);
    }
    public void RefreshStatus() {
        if (!_added) return;
        var mode = CurrentVisualMode(); var changed = _lastVisualMode != mode;
        _lastVisualMode = mode;
        if (mode == 0) { _prevUp = _prevDown = 0; ApplyTip(FormatStoppedTooltip(), force: true); } else if (changed) ApplyTip(_currentTip, force: true);
    }
    public bool ShowBalloonNotification(string title, string message, bool isError, string targetTab = "dashboard") {
        if (_hwnd == 0 || !_added) return false;
        var safeTitle = BackgroundNotificationRouter.TruncateForWin32(title, BackgroundNotificationRouter.MaxWin32BalloonTitleLength);
        var safeMessage = BackgroundNotificationRouter.TruncateForWin32(message, BackgroundNotificationRouter.MaxWin32BalloonMessageLength);
        var resolvedTab = string.IsNullOrWhiteSpace(targetTab) ? "dashboard" : targetTab;
        Volatile.Write(ref _pendingBalloonTab, resolvedTab);
        bool DeliverOnUi() {
            if (_hwnd == 0 || !_added) return false;
            var tip = _controller.Core.IsRunning ? _currentTip : FormatStoppedTooltip();
            _currentTip = tip;
            var nid = CreateBalloonNotifyData(tip, ActiveIconHandle(), safeTitle, safeMessage, isError);
            return W32.Shell_NotifyIconW(W32.NIM_MODIFY, ref nid);
        }
        if (_dispatcher.HasThreadAccess) return DeliverOnUi();
        return _dispatcher.TryEnqueue(() => DeliverOnUi());
    }
    public void SetDeepSleepMode(bool active) {
        _isDeepSleeping = active;
        if (active) {
            Volatile.Write(ref _lastHoverTick, 0);
            Volatile.Write(ref _latestUp, 0); Volatile.Write(ref _latestDown, 0);
            _prevUp = _prevDown = 0;
            var idleTip = _controller.Core.IsRunning ? AppConstants.AppName : FormatStoppedTooltip();
            if (_added && !string.Equals(_currentTip, idleTip, StringComparison.Ordinal)) {
                void Reset() {
                    if (!_isDeepSleeping) return;
                    ApplyTip(_controller.Core.IsRunning ? AppConstants.AppName : FormatStoppedTooltip());
                }
                if (_dispatcher.HasThreadAccess) Reset(); else _dispatcher.TryEnqueue(Reset);
            }
        } else if (_added && _controller.Core.IsRunning) _dispatcher.TryEnqueue(RefreshLiveTooltipDirect);
    }
    private void OnTrafficSample(TrafficSample sample) {
        Volatile.Write(ref _latestUp, sample.Up); Volatile.Write(ref _latestDown, sample.Down);
        if (!_added || !_controller.Core.IsRunning) return;
        var now = Environment.TickCount64; var deep = _isDeepSleeping;
        if (deep) {
            if (Volatile.Read(ref _lastHoverTick) is var h && (h <= 0 || now - h > 8_500 || now - _lastTipTick < 900)) return;
        } else if (now - _lastTipTick < 2500 || (now - _lastTipTick < 10_000
            && !IsSigRateChange(sample.Up, _prevUp) && !IsSigRateChange(sample.Down, _prevDown))) return;
        else (_prevUp, _prevDown) = (sample.Up, sample.Down);
        _lastTipTick = now; var tip = FormatRateTip(sample.Up, sample.Down);
        _dispatcher.TryEnqueue(() => { if (_controller.Core.IsRunning && _isDeepSleeping == deep) ApplyTip(tip); });
    }
    private void RefreshLiveTooltipDirect() {
        if (_hwnd == 0 || !_added || !_controller.Core.IsRunning) return;
        long up = Volatile.Read(ref _latestUp), down = Volatile.Read(ref _latestDown);
        (_prevUp, _prevDown, _lastTipTick) = (up, down, Environment.TickCount64); ApplyTip(FormatRateTip(up, down));
    }
    private unsafe W32.NOTIFYICONDATAW CreateNotifyData(string tooltip, nint hIcon) {
        var nid = new W32.NOTIFYICONDATAW {
            cbSize = (uint)Unsafe.SizeOf<W32.NOTIFYICONDATAW>(), hWnd = _hwnd, uID = TrayUid,
            uCallbackMessage = W32.WM_TRAYICON, hIcon = hIcon, uFlags = W32.NIF_MESSAGE | W32.NIF_TIP | (hIcon != 0 ? W32.NIF_ICON : 0)
        };
        var max = Min(tooltip.Length, 127);
        for (var i = 0; i < max; i++) nid.szTip[i] = tooltip[i];
        nid.szTip[max] = 0; return nid;
    }
    private unsafe W32.NOTIFYICONDATAW CreateBalloonNotifyData(string tooltip, nint hIcon, string title, string message, bool isError) {
        var nid = CreateNotifyData(tooltip, hIcon);
        nid.uFlags |= W32.NIF_INFO;
        nid.dwInfoFlags = isError ? W32.NIIF_ERROR : W32.NIIF_WARNING;
        var titleLen = Min(title.Length, BackgroundNotificationRouter.MaxWin32BalloonTitleLength);
        for (var i = 0; i < titleLen; i++) nid.szInfoTitle[i] = title[i];
        nid.szInfoTitle[titleLen] = 0;
        var msgLen = Min(message.Length, BackgroundNotificationRouter.MaxWin32BalloonMessageLength);
        for (var i = 0; i < msgLen; i++) nid.szInfo[i] = message[i];
        nid.szInfo[msgLen] = 0;
        return nid;
    }
    private void PulseDeepSleepHoverTooltip(bool throttle) {
        if (!_isDeepSleeping || !_added || !_controller.Core.IsRunning) return;
        var now = Environment.TickCount64;
        if (throttle && Volatile.Read(ref _lastHoverTick) is > 0 and var prev && now - prev < 1000) return;
        Volatile.Write(ref _lastHoverTick, now); _controller.PulseTrafficStreamForTrayHover(8_000);
        if (Volatile.Read(ref _latestUp) > 0 || Volatile.Read(ref _latestDown) > 0) RefreshLiveTooltipDirect();
    }

    private nint WndProc(nint hWnd, uint msg, nuint wParam, nint lParam) {
        try {
            if (_wmTaskbarCreated != 0 && msg == _wmTaskbarCreated) {
                _added = false; ReloadIconsForCurrentDpi(true);
                ApplyTip(_currentTip, true); return 0;
            }
            switch (msg) {
                case W32.WM_DISPLAYCHANGE or W32.WM_SETTINGCHANGE or W32.WM_DPICHANGED:
                    var prev = _loadedIconSize; ReloadIconsForCurrentDpi();
                    if (_loadedIconSize != prev && _added) ApplyTip(_currentTip, true); break;
                case W32.WM_QUERYENDSESSION: return 1;
                case W32.WM_ENDSESSION: if (wParam != 0) _controller.EmergencySessionEnd(isCrash: false); return 0;
                case W32.WM_POWERBROADCAST when wParam is W32.PBT_APMRESUMEAUTOMATIC or W32.PBT_APMRESUMESUSPEND:
                    _controller.NotifySystemPowerResume(); return 1;
                case W32.WM_TRAYICON:
                    switch ((uint)(lParam.ToInt64() & 0xFFFF)) {
                        case W32.WM_MOUSEMOVE: PulseDeepSleepHoverTooltip(true); return 0;
                        case W32.WM_LBUTTONUP or W32.WM_LBUTTONDBLCLK:
                            var now = Environment.TickCount64;
                            if (now - _lastShowClickAt >= 350) { _lastShowClickAt = now; _showWindow(null); }
                            return 0;
                        case W32.NIN_BALLOONUSERCLICK:
                            var targetTab = Interlocked.Exchange(ref _pendingBalloonTab, null);
                            _showWindow(targetTab);
                            return 0;
                        case W32.WM_RBUTTONUP or W32.WM_CONTEXTMENU:
                            PulseDeepSleepHoverTooltip(false); ShowContextMenu();
                            return 0;
                    }
                    break;
            }
        } catch { }
        return W32.DefWindowProcW(hWnd, msg, wParam, lParam);
    }

    private sealed record TrayNodeMenuItem(string Name, string Label, bool IsSelected);
    private sealed record TrayPolicyGroupChoiceItem(string Value, string Label, bool IsSelected);
    private sealed record TrayPolicyGroupMenuSnapshot(
        string Name, string EscapedName, string CurrentOutbound,
        List<TrayPolicyGroupChoiceItem> VisibleChoices, int OverflowCount);
    private sealed record TrayContextMenuSnapshot(
        W32.POINT CursorPos, string Lang, bool Running, int MixedPort, bool TunOn, bool SysProxyOn,
        string Mode, bool ReadinessReady, List<SubscriptionMetadata> Subscriptions, string? ActiveSubId,
        int EnabledCustomNodeCount, string SelectedNode, List<TrayNodeMenuItem> VisibleNodes, int OverflowNodes,
        List<TrayPolicyGroupMenuSnapshot> PolicyGroups);

    private void ShowContextMenu() {
        if (_hwnd == 0 || _menuSession.IsActive) return;
        W32.GetCursorPos(out var pt);
        _menuSession.TryBegin(
            () => CaptureContextMenuSnapshot(pt),
            action => _dispatcher.TryEnqueue(() => action()),
            ShowPreparedContextMenu);
    }

    private TrayContextMenuSnapshot CaptureContextMenuSnapshot(W32.POINT cursorPos) {
        var lang = _controller.Store.CurrentLanguage;
        var running = _controller.Core.IsRunning;
        var mixedPort = _controller.Store.CurrentMixedPort;
        var tunOn = _controller.Store.CurrentEnableTun;
        var sysProxyOn = running && SystemProxyService.IsProxyActiveFor(mixedPort);
        var mode = _controller.Store.CurrentClashMode;
        var readiness = _controller.GetStartReadiness();
        var subs = _controller.Store.ListSubscriptions();
        var activeSubId = _controller.Store.ActiveSubId;
        var customCount = _controller.Store.ListCustomNodes().Count(static c => c.Enabled);
        var selectedNode = _controller.Store.SelectedNode ?? AppConstants.AutoGroup;

        var activeProfile = _controller.GetEffectiveActiveProfile();
        var profileNodes = activeProfile?.Nodes;
        List<TrayNodeMenuItem> visibleNodes = [];
        var overflowNodes = 0;
        if (profileNodes is { Count: > 0 }) {
            var compatNodes = new List<ProxyNode>(profileNodes.Count);
            var seenNames = new HashSet<string>(StringComparer.Ordinal);
            foreach (var n in profileNodes) {
                if (n != null && !string.IsNullOrWhiteSpace(n.Name)
                    && ProxyProtocolCatalog.IsNodeSupported(n, out _) && seenNames.Add(n.Name))
                    compatNodes.Add(n);
            }
            if (compatNodes.Count > 0) {
                var (plannedNodes, overflow) = TrayMenuFormatting.PlanCappedItems(
                    compatNodes, TrayMenuFormatting.MaxTrayNodes,
                    n => string.Equals(n.Name, selectedNode, StringComparison.Ordinal));
                overflowNodes = overflow;
                visibleNodes = new List<TrayNodeMenuItem>(plannedNodes.Count);
                foreach (var node in plannedNodes) {
                    var nodeName = node.Name;
                    var label = TrayMenuFormatting.FormatNodeMenuLabel(nodeName, _controller.GetEffectiveNodeDelay(nodeName));
                    visibleNodes.Add(new(nodeName, label, string.Equals(selectedNode, nodeName, StringComparison.Ordinal)));
                }
            }
        }

        var policyGroups = _controller.GetCachedPolicyGroupsView(activeProfile);
        List<TrayPolicyGroupMenuSnapshot> groupMenus = [];
        foreach (var group in policyGroups) {
            if (!group.Selectable || !string.Equals(group.OverrideMode, "source", StringComparison.OrdinalIgnoreCase)
                || group.Choices.Count == 0) continue;
            var currentOutbound = group.CurrentOutbound;
            var (plannedChoices, overflowChoices) = TrayMenuFormatting.PlanCappedItems(
                group.Choices, TrayMenuFormatting.MaxTrayNodes,
                c => string.Equals(c, currentOutbound, StringComparison.OrdinalIgnoreCase));
            var choices = new List<TrayPolicyGroupChoiceItem>(plannedChoices.Count);
            foreach (var choice in plannedChoices) {
                var displayChoice = choice switch {
                    "direct" => "DIRECT",
                    "reject" => "REJECT",
                    _ => UiKit.CleanStrategyName(choice, lang)
                };
                var label = TrayMenuFormatting.FormatNodeMenuLabel(displayChoice, _controller.GetEffectiveNodeDelay(choice));
                choices.Add(new(choice, label, string.Equals(currentOutbound, choice, StringComparison.OrdinalIgnoreCase)));
            }
            groupMenus.Add(new(group.Name, TrayMenuFormatting.EscapeMenuText(group.Name), currentOutbound, choices, overflowChoices));
        }

        return new(
            cursorPos, lang, running, mixedPort, tunOn, sysProxyOn, mode, readiness.IsReady,
            subs, activeSubId, customCount, selectedNode, visibleNodes, overflowNodes, groupMenus);
    }

    private void ShowPreparedContextMenu(TrayContextMenuSnapshot snap) {
        if (_hwnd == 0) return;
        var hMenu = W32.CreatePopupMenu();
        if (hMenu == 0) return;
        var unattachedSubmenus = new List<nint>();
        var dynamicActions = new Dictionary<nuint, Func<Task>>();
        var nextDynCmd = DynamicCmdBase;
        var lang = snap.Lang;
        nint CreateSubmenu() {
            var sub = W32.CreatePopupMenu();
            if (sub != 0) unattachedSubmenus.Add(sub);
            return sub;
        }
        bool AttachSubmenu(nint parent, nint sub, string text) {
            if (sub == 0) return false;
            var attached = W32.AppendMenuW(parent, W32.MF_POPUP, (nuint)sub, text);
            if (attached) unattachedSubmenus.Remove(sub);
            return attached;
        }
        nuint RegisterAction(Func<Task> action) {
            var id = nextDynCmd++;
            dynamicActions[id] = action;
            return id;
        }
        static void AddItem(nint m, nuint id, string text, bool isChecked = false, bool disabled = false) =>
            W32.AppendMenuW(m, W32.MF_STRING | (isChecked ? W32.MF_CHECKED : 0u) | (disabled ? W32.MF_GRAYED : 0u), id, text);
        static void AddSep(nint m) => W32.AppendMenuW(m, W32.MF_SEPARATOR, 0, null);
        try {
            var toggleDisabled = !snap.Running && !snap.ReadinessReady;
            AddItem(hMenu, 0, TrayMenuFormatting.EscapeMenuText(AppConstants.AppName), disabled: true); AddSep(hMenu);
            AddItem(hMenu, 0, I18n.T(snap.Running ? "tray.running" : (!snap.ReadinessReady ? "tray.setupRequired" : "tray.stopped"), lang), disabled: true);
            AddItem(hMenu, CmdToggleCore, I18n.T(snap.Running ? "power.stop" : "power.start", lang), disabled: toggleDisabled);
            var spDis = (!snap.Running || snap.TunOn) && !snap.SysProxyOn;
            AddItem(hMenu, CmdToggleSysProxy, I18n.T("dash.sysProxy", lang), isChecked: snap.SysProxyOn, disabled: spDis);
            AddItem(hMenu, CmdToggleTun, I18n.T("tray.tunMode", lang), isChecked: snap.TunOn);
            AddSep(hMenu);

            var hModeSub = CreateSubmenu();
            if (hModeSub != 0) {
                foreach (var m in ClashModes) AddItem(hModeSub, m.Cmd, I18n.T(m.Key, lang), isChecked: snap.Mode == m.Mode);
                AttachSubmenu(hMenu, hModeSub, I18n.T("tray.proxyMode", lang));
            }

            var hProfileSub = CreateSubmenu();
            if (hProfileSub != 0) {
                if (snap.EnabledCustomNodeCount > 0) {
                    var label = $"{TrayMenuFormatting.EscapeMenuText(I18n.T("tray.localNodes", lang))} ({snap.EnabledCustomNodeCount})";
                    AddItem(hProfileSub, RegisterAction(async () => {
                        if (string.IsNullOrEmpty(_controller.Store.ActiveSubId)) return;
                        await _controller.DeactivateSubscriptionAsync();
                    }), label, isChecked: string.IsNullOrEmpty(snap.ActiveSubId));
                }
                foreach (var s in snap.Subscriptions) {
                    var subId = s.Id;
                    var label = $"{TrayMenuFormatting.EscapeMenuText(s.Name)} ({s.NodeCount})";
                    AddItem(hProfileSub, RegisterAction(async () => {
                        if (string.Equals(subId, _controller.Store.ActiveSubId, StringComparison.Ordinal)) return;
                        await _controller.ActivateSubscriptionAsync(subId);
                    }), label, isChecked: string.Equals(subId, snap.ActiveSubId, StringComparison.Ordinal));
                }
                if (snap.EnabledCustomNodeCount == 0 && snap.Subscriptions.Count == 0)
                    AddItem(hProfileSub, 0, I18n.T("tray.noProfile", lang), disabled: true);
                AttachSubmenu(hMenu, hProfileSub, I18n.T("tray.profiles", lang));
            }

            var hOutboundSub = CreateSubmenu();
            if (hOutboundSub != 0) {
                foreach (var strategy in OutboundStrategies) {
                    var target = strategy;
                    var label = TrayMenuFormatting.EscapeMenuText(UiKit.CleanStrategyName(target, lang));
                    AddItem(hOutboundSub, RegisterAction(async () => {
                        if (string.Equals(_controller.Store.SelectedNode, target, StringComparison.Ordinal)) return;
                        await _controller.SelectNodeAsync(target);
                    }), label, isChecked: string.Equals(snap.SelectedNode, target, StringComparison.Ordinal));
                }

                if (snap.VisibleNodes.Count > 0) {
                    AddSep(hOutboundSub);
                    foreach (var node in snap.VisibleNodes) {
                        var nodeName = node.Name;
                        AddItem(hOutboundSub, RegisterAction(async () => {
                            if (string.Equals(_controller.Store.SelectedNode, nodeName, StringComparison.Ordinal)) return;
                            await _controller.SelectNodeAsync(nodeName);
                        }), node.Label, isChecked: node.IsSelected);
                    }
                    if (snap.OverflowNodes > 0) {
                        AddItem(hOutboundSub, RegisterAction(() => { _showWindow("nodes"); return Task.CompletedTask; }),
                            TrayMenuFormatting.FormatMoreNodesLabel(I18n.T("tray.moreNodes", lang), snap.OverflowNodes));
                    }
                }

                var addedGroupSep = false;
                foreach (var group in snap.PolicyGroups) {
                    var hGroupSub = CreateSubmenu();
                    if (hGroupSub == 0) continue;
                    var groupName = group.Name;
                    var currentOutbound = group.CurrentOutbound;
                    foreach (var choice in group.VisibleChoices) {
                        var choiceValue = choice.Value;
                        AddItem(hGroupSub, RegisterAction(async () => {
                            if (string.Equals(currentOutbound, choiceValue, StringComparison.OrdinalIgnoreCase)) return;
                            await _controller.SetPolicyGroupOutboundAsync(groupName, choiceValue);
                        }), choice.Label, isChecked: choice.IsSelected);
                    }
                    if (group.OverflowCount > 0) {
                        AddItem(hGroupSub, RegisterAction(() => { _showWindow("nodes"); return Task.CompletedTask; }),
                            TrayMenuFormatting.FormatMoreNodesLabel(I18n.T("tray.moreNodes", lang), group.OverflowCount));
                    }
                    if (!addedGroupSep) { AddSep(hOutboundSub); addedGroupSep = true; }
                    AttachSubmenu(hOutboundSub, hGroupSub, group.EscapedName);
                }

                AttachSubmenu(hMenu, hOutboundSub, I18n.T("tray.outbound", lang));
            }

            var hCopyEnvSub = CreateSubmenu();
            if (hCopyEnvSub != 0) {
                var mixedPort = snap.MixedPort;
                foreach (var item in ProxyEnvShells) {
                    var shell = item.Shell;
                    var toastKey = item.ToastKey;
                    AddItem(hCopyEnvSub, RegisterAction(() => {
                        var cmdText = TrayMenuFormatting.FormatProxyEnvCommand(shell, mixedPort);
                        UiKit.CopyTextWithToast(cmdText, _controller, I18n.T(toastKey, lang));
                        return Task.CompletedTask;
                    }), item.Label);
                }
                AttachSubmenu(hMenu, hCopyEnvSub, I18n.T("tray.copyProxyEnv", lang));
            }

            AddSep(hMenu); AddItem(hMenu, CmdShowWindow, I18n.T("tray.showWindow", lang));
            AddItem(hMenu, CmdQuit, I18n.T("tray.quit", lang));
            ApplyTheme(UiKit.IsDarkTheme);
            W32.SetForegroundWindow(_hwnd);
            const uint tpm = W32.TPM_RIGHTBUTTON | W32.TPM_RETURNCMD | W32.TPM_BOTTOMALIGN;
            var cmd = (nuint)W32.TrackPopupMenuEx(hMenu, tpm, snap.CursorPos.X, snap.CursorPos.Y, _hwnd, 0);
            W32.PostMessageW(_hwnd, 0, 0, 0);
            if (cmd != 0) _ = ExecuteMenuCommandAsync(cmd, snap.SysProxyOn, snap.TunOn, dynamicActions);
        } finally {
            for (var i = unattachedSubmenus.Count - 1; i >= 0; i--) W32.DestroyMenu(unattachedSubmenus[i]);
            W32.DestroyMenu(hMenu);
        }
    }

    private async Task ExecuteMenuCommandAsync(
        nuint cmd, bool menuSysProxyOn, bool menuTunOn, Dictionary<nuint, Func<Task>> dynamicActions) {
        try {
            switch (cmd) {
                case CmdToggleCore:
                    if (!_controller.Core.IsRunning && !_controller.GetStartReadiness().IsReady) {
                        _showWindow(null);
                        break;
                    }
                    if (!_controller.Core.IsRunning && _controller.Store.CurrentEnableTun
                        && !AdminService.IsAdministrator() && !_controller.Core.CanStartTunWithoutElevation())
                        await _toggleCoreWithUiAsync();
                    else if (_controller.Core.IsRunning) await _controller.StopCoreAsync(rememberStopped: true);
                    else await _controller.StartCoreAsync();
                    break;
                case CmdToggleSysProxy: await _controller.SetSystemProxyAsync(!menuSysProxyOn); break;
                case CmdToggleTun: await _controller.SetTunModeAsync(!menuTunOn); break;
                case CmdShowWindow: _showWindow(null); break;
                case CmdQuit: await _quitAsync(); break;
                default:
                    if (dynamicActions.TryGetValue(cmd, out var dynamicAction)) {
                        await dynamicAction();
                        break;
                    }
                    foreach (var m in ClashModes) if (m.Cmd == cmd) { await _controller.SetClashModeAsync(m.Mode); break; }
                    break;
            }
        } catch (OperationSupersededException) { } catch (TunElevationCanceledException ex) { _controller.RaiseToast(ex.Message, false); } catch (Exception ex) { _showWindow(null); _controller.RaiseToast(ex.Message, true); }
    }

    public void Dispose() {
        _controller.StateChanged -= _stateChangedHandler; _controller.TrafficUpdated -= OnTrafficSample;
        if (_added) {
            var nid = new W32.NOTIFYICONDATAW { cbSize = (uint)Unsafe.SizeOf<W32.NOTIFYICONDATAW>(), hWnd = _hwnd, uID = TrayUid };
            W32.Shell_NotifyIconW(W32.NIM_DELETE, ref nid); _added = false;
        }
        DestroyIcons();
        if (_suspendResumeHandle != 0) {
            TryIgnore(() => W32.UnregisterSuspendResumeNotification(_suspendResumeHandle)); _suspendResumeHandle = 0;
        }
        if (_hwnd != 0) {
            ActiveInstances.TryRemove(_hwnd, out _);
            W32.DestroyWindow(_hwnd); _hwnd = 0;
        }
        if (!string.IsNullOrEmpty(_windowClassName)) {
            TryIgnore(() => W32.UnregisterClassW(_windowClassName, W32.GetModuleHandleW(null))); _windowClassName = null;
        }
    }
}
