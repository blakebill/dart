using System.Runtime.InteropServices.WindowsRuntime;
using Dart.App.Helpers;
using Dart.Core.Models;
using Dart.Core.Parsers;
using Dart.Core.Runtime;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using static System.Math;
using static Dart.App.Helpers.UiKit;
using static Dart.App.Services.VelopackLifecycle;
using static Microsoft.UI.Xaml.Visibility;
using HAlign = Microsoft.UI.Xaml.HorizontalAlignment;
using VAlign = Microsoft.UI.Xaml.VerticalAlignment;

namespace Dart.App.Dialogs;

public static partial class AppDialogs {
    private static bool _dialogActive;
    private static ContentDialog? _currentDialog;

    private readonly record struct FallbackItem(ProxyNode Node, string CleanName, string Region);

    private static readonly (string Tag, string Label)[] ProtoOptions = [
        ("socks5", "SOCKS5"), ("http", "HTTP / HTTPS"), ("ss", "Shadowsocks (SS)"), ("vless", "VLESS"),
        ("vmess", "VMess"), ("trojan", "Trojan"), ("halo", "HALO"), ("hysteria2", "Hysteria2"),
        ("anytls", "AnyTLS"), ("tuic", "TUIC v5")
    ];
    private static readonly (string Tag, string Label)[] SsCipherOptions = Array.ConvertAll([
        "2022-blake3-aes-128-gcm", "2022-blake3-aes-256-gcm", "2022-blake3-chacha20-poly1305",
        "aes-256-gcm", "aes-128-gcm", "chacha20-ietf-poly1305"
    ], static c => (c, c));
    private static readonly (string Tag, string Label)[] NetOptions =
        [("tcp", "TCP"), ("ws", "WebSocket (ws)"), ("grpc", "gRPC"), ("h2", "HTTP/2 (h2)")];
    private static readonly (string Tag, string Label)[] FpTail = [
        ("chrome", "Chrome"), ("firefox", "Firefox"), ("safari", "Safari"), ("ios", "iOS"),
        ("edge", "Edge"), ("random", "Random"), ("randomized", "Randomized")
    ];

    private static bool IsEnLang(string? lang) => string.Equals(lang, "en", StringComparison.OrdinalIgnoreCase);
    private static bool IsEn(DartController c) => IsEnLang(c.Store.CurrentLanguage);
    private static string L(bool en, string e, string z) => en ? e : z;
    private static double DlgW(XamlRoot r, double min = 440, double max = 560) => Clamp(r.Size.Width - 120, min, max);
    private static int ParseIntTag(ComboBox cb, int fb = 0) => int.TryParse(SelectedComboTag(cb, fb.ToString()), out var v) ? v : fb;
    private static string? OptTag(ComboBox cb) => SelectedComboTag(cb, "default") is not ("default" or "") and var v ? v : null;
    private static string? TrimOrNull(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
    private static string AppendLine(string cur, string line) => string.IsNullOrWhiteSpace(cur) ? line : $"{cur.TrimEnd()}\n{line}";
    private static string Ep(string ip, string p) => string.IsNullOrEmpty(ip) ? "-" : string.IsNullOrEmpty(p) ? ip : $"{ip}:{p}";
    private static bool IsFgdMmapActive(CoreRuntimeStatus? live) =>
        live is { Running: true } && (EqI(live.GeodataBackend, "fgd-mmap") || EqI(live.GeodataBackend, "fgd-mem"));
    private static T Top<T>(T el) where T : FrameworkElement { el.VerticalAlignment = VAlign.Top; return el; }
    private static void SetVisAll(params (UIElement El, bool Vis)[] items) { foreach (var (el, v) in items) SetVis(el, v); }
    private static string[] SplitTrimmed(string? raw, char[] seps) => string.IsNullOrWhiteSpace(raw) ? []
        : raw.Split(seps, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    private static List<string>? SplitCsvList(string? raw) => SplitTrimmed(raw, [',']) is { Length: > 0 } l ? [.. l] : null;
    private static string RequireTrimmed(TextBox b, bool en, string e, string z) =>
        b.Text.Trim() is { Length: > 0 } v ? v : throw new ArgumentException(L(en, e, z));
    private static bool IsApplyPending(DartController c) =>
        c.ConfigApplyState is RuntimeConsistencyState.SavedNotApplied or RuntimeConsistencyState.Unknown;

    public static bool IsDialogOpen => _dialogActive || _currentDialog != null || RawProfileEditorWindow.HasActiveWindow;
    public static void DismissActiveDialog() { if (_currentDialog is { } d) TryIgnore(d.Hide); RawProfileEditorWindow.DismissActive(); }
    private readonly struct DialogGuard(bool ok) : IDisposable {
        public bool Ok => ok;
        public void Dispose() { if (ok) _dialogActive = false; }
    }
    private static DialogGuard Enter(XamlRoot? c, out XamlRoot root) =>
        (root = (c ?? App.CurrentApp.MainShell?.Content?.XamlRoot)!) != null && !_dialogActive ? new(_dialogActive = true) : default;
    private static DialogGuard Enter(XamlRoot? c, DartController ctrl, out XamlRoot root, out bool en) { en = IsEn(ctrl); return Enter(c, out root); }

    private static async Task<(ContentDialogResult Result, bool Shown)> ShowDialogSerializedWithStatusAsync(ContentDialog dlg) {
        if (App.CurrentApp.MainShell is { IsHiddenInTray: true }) return (ContentDialogResult.None, false);
        _currentDialog = dlg;
        try { return (await dlg.ShowAsync(), true); } catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException
                                                          or InvalidOperationException or ArgumentException) {
            App.CurrentApp.Controller.Core.AppendGuiLog(
                $"Dialog show skipped ({ex.GetType().Name} 0x{unchecked((uint)ex.HResult):X8}): {ex.Message}");
            return (ContentDialogResult.None, false);
        } finally {
            if (ReferenceEquals(_currentDialog, dlg)) _currentDialog = null;
            _dialogActive = false;
        }
    }
    private static async Task<ContentDialogResult> ShowDialogSerializedAsync(ContentDialog dlg) =>
        (await ShowDialogSerializedWithStatusAsync(dlg)).Result;
    private static ContentDialog BuildDlg(
        XamlRoot root, string title, UIElement body, string? pri = null, string? close = null, string? sec = null,
        double minW = 0, double w = 0, double maxW = 0, ContentDialogButton def = ContentDialogButton.None) {
        if (body is FrameworkElement fe) { if (minW > 0) fe.MinWidth = minW; if (w > 0) fe.Width = w; }
        var dlg = CreateDialog(root, title);
        if (maxW > 0) dlg.Resources["ContentDialogMaxWidth"] = maxW;
        (dlg.Content, dlg.PrimaryButtonText, dlg.SecondaryButtonText, dlg.CloseButtonText) = (body, pri ?? "", sec ?? "", close ?? "");
        dlg.DefaultButton = def == ContentDialogButton.None && pri != null ? ContentDialogButton.Primary : def;
        return dlg;
    }
    private static async Task<(bool Cancelled, Exception? Error)> AwaitDialogTaskAsync(Task task) {
        await task.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
        if (task.IsCanceled) return (true, null);
        if (task.Exception?.GetBaseException() is { } ex)
            return ex is OperationCanceledException ? (true, null) : (false, ex);
        return (false, null);
    }
    private static async Task<(bool Cancelled, T? Value, Exception? Error)> AwaitDialogTaskAsync<T>(Task<T> task) {
        var (cancelled, err) = await AwaitDialogTaskAsync((Task)task);
        return cancelled || err != null ? (cancelled, default, err) : (false, task.Result, null);
    }
    private sealed partial class DialogAsyncScope : IDisposable {
        private readonly CancellationTokenSource _cts = new();
        private readonly List<Task> _ops = [];
        private int _ctsDisposed;
        private bool _deferCtsDispose;
        public CancellationToken Token => _cts.Token;
        public bool Closed { get; private set; }
        public bool Busy { get; private set; }
        public void Track(Task op) => _ops.Add(op);
        private void DisposeCtsOnce() { if (Interlocked.Exchange(ref _ctsDisposed, 1) == 0) TryIgnore(_cts.Dispose); }
        public void Dispose() { if (!_deferCtsDispose) DisposeCtsOnce(); }
        public async Task RunExclusiveAsync(
            Func<CancellationToken, Task> action, Action<bool>? onBusy = null, Action<Exception>? onError = null) {
            if (Busy || Closed) return;
            Busy = true; onBusy?.Invoke(true);
            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); _ops.Add(tcs.Task);
            try {
                var (cancelled, err) = await AwaitDialogTaskAsync(action(Token));
                if (!cancelled && err != null && !Closed) onError?.Invoke(err);
            } catch (OperationCanceledException) { } catch (Exception ex) { if (!Closed) onError?.Invoke(ex); } finally {
                Busy = false; tcs.TrySetResult();
                if (!Closed) onBusy?.Invoke(false);
            }
        }
        public async Task<ContentDialogResult> ShowAsync(ContentDialog dlg, Action? onClosed = null) {
            dlg.Closed += (_, _) => {
                Closed = true; onClosed?.Invoke();
                TryIgnore(_cts.Cancel);
            };
            try { return await ShowDialogSerializedAsync(dlg); } finally {
                Closed = true; TryIgnore(_cts.Cancel);
                if (_ops.Count > 0) {
                    var allOps = Task.WhenAll(_ops);
                    if (!allOps.IsCompleted) {
                        using var delayCts = new CancellationTokenSource();
                        await Task.WhenAny(allOps, Task.Delay(1500, delayCts.Token));
                        delayCts.Cancel();
                    }
                    if (allOps.IsCompleted) { _ = allOps.Exception; } else {
                        _deferCtsDispose = true;
                        _ = allOps.ContinueWith(static (t, state) => {
                            _ = t.Exception; ((DialogAsyncScope)state!).DisposeCtsOnce();
                        }, this, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                    }
                }
            }
        }
    }

    internal static void BindDeferredClick(
        ContentDialog dlg, bool primary, Func<ContentDialogButtonClickEventArgs, Task> action,
        InfoBar? errBar = null, DartController? toastCtrl = null, bool cancelOnError = true) {
        async void Handler(ContentDialog _, ContentDialogButtonClickEventArgs e) {
            var def = e.GetDeferral();
            try { if (errBar != null) SetErrorBar(errBar, null); await action(e); } catch (OperationSupersededException) { } catch (Exception ex) {
                if (cancelOnError) e.Cancel = true;
                if (errBar != null) SetErrorBar(errBar, ex.Message); else toastCtrl?.RaiseToast(ex.Message, true);
            } finally { def.Complete(); }
        }
        if (primary) dlg.PrimaryButtonClick += Handler; else dlg.SecondaryButtonClick += Handler;
    }
    internal static TextBox MakeBox(string? header, string? val = null, string? ph = null, bool multiline = false) => new() {
        Header = string.IsNullOrEmpty(header) ? null : header, PlaceholderText = ph ?? "", AcceptsReturn = multiline,
        Text = val ?? "", IsSpellCheckEnabled = false, IsTextPredictionEnabled = false, HorizontalAlignment = HAlign.Stretch
    };
    private static TextBox MakeMonoBox(
        string hdr, string? val, string? ph = null, double h = 0, bool wrap = false, bool autoScroll = false) {
        var tb = MakeBox(hdr, val, ph, multiline: true);
        (tb.FontFamily, tb.TextWrapping) = (MonoFontFamily, wrap ? TextWrapping.Wrap : TextWrapping.NoWrap);
        if (h > 0) tb.Height = h;
        if (!autoScroll) return tb;
        (tb.MinHeight, tb.VerticalAlignment, tb.FontSize) = (180, VAlign.Stretch, 12);
        ScrollViewer.SetHorizontalScrollBarVisibility(tb, ScrollBarVisibility.Auto);
        ScrollViewer.SetVerticalScrollBarVisibility(tb, ScrollBarVisibility.Auto);
        return tb;
    }

    private static ToggleSwitch MakeLabeledSwitch(
        string hdr, bool isOn, bool en, string onEn = "On", string offEn = "Off", string onZh = "开启", string offZh = "关闭") =>
        new() { Header = hdr, IsOn = isOn, OnContent = L(en, onEn, onZh), OffContent = L(en, offEn, offZh), MinWidth = 0 };
    private static CheckBox MakeCheck(string label, bool isChecked) => new() { Content = label, IsChecked = isChecked };
    private static ProgressBar MakeProgress() => new() { Minimum = 0, Maximum = 100, Visibility = Collapsed };
    private static InfoBar MakeErrorBar() => new() { Severity = InfoBarSeverity.Error, IsClosable = false, Visibility = Collapsed };
    private static Border MakeRowCard(UIElement c, bool sub = false) =>
        sub ? MakeSubPanel(c, new(12, 8, 12, 8), 8) : MakePanel(c, new(12, 8, 12, 8), 8);
    private static Border MakeBadgeRowCard(FrameworkElement left, string badgeText, string badgeTone, bool sub = false, double gap = 8) =>
        MakeRowCard(Cols("1*,Auto", gap, left, MakeBadge(badgeText, badgeTone)), sub);
    private static Button MakeBtn(string text, Action? onClick = null, bool accent = false, double minW = 0) {
        var b = UiKit.MakeBtn(text, fontSize: 14, accent: accent, minWidth: minW);
        if (onClick != null) b.Click += (_, _) => onClick(); return b;
    }
    private static Button MakeSmallIconBtn(string glyph, string tip, bool enabled, Action onClick) {
        var b = MakeIconButton(glyph, out _, iconSize: 11, boxSize: 26);
        (b.Width, b.CornerRadius, b.IsEnabled) = (28, new(4), enabled);
        ToolTipService.SetToolTip(b, tip); b.Click += (_, _) => onClick();
        return b;
    }
    private static Button MakeClipBtn(string label, Func<Task> onClick) {
        var b = CreateActionButton("\uE77F", label, out _, out _, out _, fontSize: 12);
        b.HorizontalAlignment = HAlign.Left;
        b.Click += async (_, _) => { try { await onClick(); } catch { } };
        return b;
    }
    private static TextBlock MakeErrText(string msg) =>
        new() { Text = msg, FontSize = 14, TextWrapping = TextWrapping.Wrap, Foreground = BrushOf(AccessibleDangerColor()) };
    private static void ShowPanelError(Panel panel, string msg) { panel.Children.Clear(); panel.Children.Add(MakeErrText(msg)); }
    private static TextBlock MakeSelTxt(string text = "", double size = 12, bool subtle = true) {
        var tb = Txt(text, size, subtle: subtle, wrap: true);
        tb.IsTextSelectionEnabled = true; return tb;
    }
    private static TextBlock MakeTipTxt(string text, double size = 12, bool subtle = false, bool semi = false) {
        var tb = Txt(text, size, semi: semi, subtle: subtle, ellipsis: true);
        ToolTipService.SetToolTip(tb, text); return tb;
    }
    private static void SetSpinnerActive(ProgressRing ring, bool active) =>
        (ring.IsActive, ring.Visibility) = (active, active ? Visible : Collapsed);
    private static void SetInfoBar(InfoBar bar, bool show, string? title = null, string? message = null) {
        if (show) (bar.Title, bar.Message) = (title ?? "", message ?? "");
        bar.IsOpen = show; SetVis(bar, show);
    }
    private static IProgress<double> MakeDialogProgress(DialogAsyncScope scope, ProgressBar bar) =>
        new Progress<double>(p => { if (!scope.Closed) bar.Value = Clamp(p * 100, 0, 100); });
    private static Action MakeDialogCleanup(ProgressRing ring, Action trim) => () => {
        ring.IsActive = false; trim();
    };

    internal static ComboBox MakeTagCombo(
        string? header, ReadOnlySpan<(string Tag, string Label)> opts, string? initTag, bool editable = false) {
        var cb = new ComboBox {
            Header = string.IsNullOrEmpty(header) ? null : header,
            HorizontalAlignment = HAlign.Stretch, IsEditable = editable
        };
        foreach (var (tag, label) in opts) cb.Items.Add(new ComboBoxItem { Tag = tag, Content = label });
        SelectComboTag(cb, initTag);
        if (cb.SelectedItem == null && !(editable && !string.IsNullOrWhiteSpace(initTag)) && cb.Items.Count > 0) cb.SelectedIndex = 0;
        return cb;
    }
    internal static string SelectedComboTag(ComboBox cb, string fallback = "") =>
        cb.SelectedItem is ComboBoxItem { Tag: string t } ? t : (!string.IsNullOrWhiteSpace(cb.Text) ? cb.Text.Trim() : fallback);
    internal static void SelectComboTag(ComboBox cb, string? tag) {
        if (string.IsNullOrEmpty(tag)) return;
        foreach (var obj in cb.Items)
            if (obj is ComboBoxItem { Tag: string t } it && string.Equals(t, tag, StringComparison.OrdinalIgnoreCase)) {
                cb.SelectedItem = it; return;
            }
        if (cb.IsEditable && !string.IsNullOrWhiteSpace(tag)) cb.Text = tag;
    }

    private static ComboBox CreateRuleTargetCombo(bool en, string current, bool paren) => MakeTagCombo(L(en, "Target", "目标策略"), [
        ("proxy", L(en, RuleTargetOptions[0].En, paren ? "代理 (Proxy)" : RuleTargetOptions[0].Zh)),
        ("direct", L(en, paren ? "Direct (DIRECT)" : RuleTargetOptions[1].En, paren ? "直连 (DIRECT)" : RuleTargetOptions[1].Zh)),
        ("reject", L(en, paren ? "Reject (REJECT)" : RuleTargetOptions[2].En, paren ? "拒绝 (REJECT)" : RuleTargetOptions[2].Zh))
    ], current);
    private static ComboBox MakeAutoUpdateCombo(bool en, string hdr, int mins, bool sub) {
        (int M, string En, string Zh)[] defs = sub
            ? [(0, "Off", "关闭"), (30, "30 min", "30 分钟"), (60, "1 h", "1 小时"), (180, "3 h", "3 小时"),
               (360, "6 h", "6 小时"), (720, "12 h", "12 小时"), (1440, "24 h", "24 小时")]
            : [(0, "Off", "关闭"), (60, "1 h", "1 小时"), (360, "6 h", "6 小时"), (720, "12 h", "12 小时"),
               (1440, "24 h", "24 小时"), (4320, "3 d", "3 天"), (10080, "7 d", "7 天")];
        return MakeTagCombo(hdr, Array.ConvertAll(defs, d => (d.M.ToString(), L(en, d.En, d.Zh))), mins.ToString());
    }

    private static ScrollViewer MakeDialogScroll(UIElement content, double maxH = 0, double h = 0, double w = 0) {
        var sv = new ScrollViewer {
            Content = content, HorizontalScrollMode = ScrollMode.Disabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        };
        if (maxH > 0) sv.MaxHeight = maxH; if (h > 0) sv.Height = h;
        if (w > 0) sv.Width = w; return sv;
    }
    private static void SetErrorBar(InfoBar bar, string? msg) {
        bar.IsOpen = false;
        if (msg == null) bar.Visibility = Collapsed; else (bar.Message, bar.Visibility, bar.IsOpen) = (msg, Visible, true);
    }
    private static (InfoBar Bar, Action<string?, bool> Show, Action Stop) CreateDialogNoticeBar() {
        var bar = MakeInfoBar(closable: true);
        Microsoft.UI.Dispatching.DispatcherQueueTimer? timer = null;
        bar.RegisterPropertyChangedCallback(InfoBar.IsOpenProperty,
            static (s, _) => { if (s is InfoBar b && !b.IsOpen) b.Visibility = Collapsed; });
        void Stop() => timer?.Stop();
        void Show(string? msg, bool isError) {
            timer?.Stop(); bar.IsOpen = false;
            if (string.IsNullOrWhiteSpace(msg)) { bar.Visibility = Collapsed; return; }
            (bar.Severity, bar.Message, bar.Visibility, bar.IsOpen) =
                (isError ? InfoBarSeverity.Error : InfoBarSeverity.Success, msg, Visible, true);
            if (!isError && Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread() is { } dq) {
                if (timer == null) {
                    (timer = dq.CreateTimer()).IsRepeating = false;
                    timer.Tick += (_, _) => { bar.IsOpen = false; bar.Visibility = Collapsed; };
                }
                timer.Interval = TimeSpan.FromSeconds(3.2); timer.Start();
            }
        }
        return (bar, Show, Stop);
    }
    private static void AddKvRows(Panel parent, ReadOnlySpan<(string Key, string Val)> rows, bool compact = false) { foreach (var (k, v) in rows) AddKvRow(parent, k, v, compact ? 108 : 152, compact ? 10 : 12); }
    private static void AddKvRow(Panel parent, string key, string value, double keyW = 152, double gap = 12) =>
        parent.Children.Add(Cols($"{keyW},1*", gap, Top(Txt(key, 12, subtle: true)), Top(MakeSelTxt(value, 12, subtle: false))));

    internal static (NavigationView Bar, NavigationViewItem[] Items, Func<int> GetSelectedIndex, Action<int> Select)
        CreateDialogSelectorBar((string Text, string Glyph)[] tabs, Action<int> onSelectionChanged, int initialIndex = 0) {
        var nav = new NavigationView {
            PaneDisplayMode = NavigationViewPaneDisplayMode.Top,
            IsBackButtonVisible = NavigationViewBackButtonVisible.Collapsed, IsSettingsVisible = false,
            IsPaneToggleButtonVisible = false, AlwaysShowHeader = false, IsTitleBarAutoPaddingEnabled = false,
            VerticalAlignment = VAlign.Top, Margin = new(-4, -6, -4, 0)
        };
        var items = new NavigationViewItem[tabs.Length]; int active = initialIndex;
        var suppress = true;
        for (var i = 0; i < tabs.Length; i++)
            nav.MenuItems.Add(items[i] = new() { Content = tabs[i].Text, Icon = FluentIcon(tabs[i].Glyph, 14), Tag = i });
        if ((uint)initialIndex < (uint)items.Length) nav.SelectedItem = items[initialIndex];
        nav.SelectionChanged += (_, a) => {
            if (suppress || a.SelectedItem is not NavigationViewItem { Tag: int idx } || idx == active) return;
            active = idx; onSelectionChanged(idx);
        };
        suppress = false;
        return (nav, items, () => active, i => { if ((uint)i < (uint)items.Length && i != active) nav.SelectedItem = items[i]; });
    }
    private sealed partial class RootHeightSyncLease(
        XamlRoot root, Windows.Foundation.TypedEventHandler<XamlRoot, XamlRootChangedEventArgs> handler) : IDisposable {
        private int _disposed;
        public void Dispose() { if (Interlocked.Exchange(ref _disposed, 1) == 0) TryIgnore(() => root.Changed -= handler); }
    }
    private static IDisposable BindRootHeightSync(ContentDialog dlg, XamlRoot root, Action<double> sync) {
        void Apply() { dlg.Resources["ContentDialogMaxHeight"] = Max(756.0, root.Size.Height - 32.0); sync(root.Size.Height); }
        Apply();
        Windows.Foundation.TypedEventHandler<XamlRoot, XamlRootChangedEventArgs> onRoot = (_, _) => Apply();
        root.Changed += onRoot;
        var lease = new RootHeightSyncLease(root, onRoot);
        dlg.Closed += (_, _) => lease.Dispose();
        return lease;
    }
    private static void AddTabbedFrame(
        Panel body, (string Text, string Glyph)[] tabs, UIElement first, Action<int, Action<UIElement, int, bool>> onSwitch) {
        var (frame, nav) = CreateSubTabFrame(first, 0);
        body.Children.Add(CreateDialogSelectorBar(tabs, idx => onSwitch(idx, nav)).Bar); body.Children.Add(frame);
    }
    private static void BindProgressPrimary(
        ContentDialog dlg, DialogAsyncScope scope, ProgressBar bar, TextBlock msg,
        string startMsg, Func<CancellationToken, Task> work, bool lockSecondary = false, Action? onClick = null,
        Func<bool>? canEnableSecondary = null) =>
        dlg.PrimaryButtonClick += async (_, e) => {
            e.Cancel = true; onClick?.Invoke();
            await scope.RunExclusiveAsync(ct => {
                (bar.Value, msg.Text) = (0, startMsg); return work(ct);
            }, busy => {
                dlg.IsPrimaryButtonEnabled = !busy;
                if (lockSecondary) dlg.IsSecondaryButtonEnabled = !busy && (canEnableSecondary?.Invoke() ?? true);
                SetVis(bar, busy);
            }, ex => msg.Text = ex.Message);
        };

    private static async Task ShowInputToolDialogAsync(
        XamlRoot? xamlRoot, string title, string initText, string ph, string a11yName, string runLabel,
        bool autoRun, bool en, Func<string, StackPanel, CancellationToken, Task> runAsync, bool useScroll = true) {
        using var g = Enter(xamlRoot, out var root); if (!g.Ok) return;
        var input = MakeBox(null, initText, ph); AutomationProperties.SetName(input, a11yName);
        var runBtn = MakeBtn(runLabel, accent: true, minW: 100);
        var output = new StackPanel { Spacing = 8, Padding = useScroll ? new(0, 0, 14, 0) : new(0) };
        UIElement host = useScroll ? MakeDialogScroll(output, maxH: 360) : output;
        if (useScroll && !autoRun) host.Visibility = Collapsed;
        using var scope = new DialogAsyncScope();
        Task Run() => scope.RunExclusiveAsync(ct => {
            output.Children.Clear(); host.Visibility = Visible;
            return runAsync(input.Text, output, ct);
        }, busy => runBtn.IsEnabled = !busy, ex => output.Children.Add(MakeErrText(ex.Message)));
        runBtn.Click += async (_, _) => await Run(); if (autoRun) _ = Run();
        await scope.ShowAsync(BuildDlg(root, title, VStack(12, Cols("1*,Auto", 8, input, runBtn), host),
            close: L(en, "Close", "关闭"), minW: useScroll ? 0 : 460, w: useScroll ? DlgW(root) : 0, maxW: useScroll ? 640 : 0));
    }

    // ==================== CONFIRM, QR CODE & WHATS NEW ====================
    public static async Task ShowNodeQrCodeDialogAsync(XamlRoot? xamlRoot, DartController ctrl, ProxyNode node) {
        using var g = Enter(xamlRoot, ctrl, out var root, out var en); if (!g.Ok) return;
        if (!ShareLinkParser.TryBuildShareLink(node, out var link)) {
            ctrl.RaiseToast(L(en, "This node protocol does not support share links or QR codes.",
                "该节点协议暂不支持生成分享链接或二维码。"), true);
            return;
        }
        if (!QrCodeCodec.TryEncodeBgra(link, out var qrBuf, out var err, pixelsPerModule: 6, borderModules: 4)) {
            ctrl.RaiseToast(L(en, $"Failed to generate QR code: {err}", $"生成二维码失败：{err}"), true);
            return;
        }

        var bitmap = new WriteableBitmap(qrBuf.Width, qrBuf.Height);
        using (var stream = bitmap.PixelBuffer.AsStream()) {
            stream.Write(qrBuf.Pixels, 0, qrBuf.Pixels.Length);
        }
        bitmap.Invalidate();

        var qrImage = new Image {
            Source = bitmap, Width = 248, Height = 248, Stretch = Stretch.Uniform,
            HorizontalAlignment = HAlign.Center, VerticalAlignment = VAlign.Center
        };
        var qrFrame = new Border {
            Background = BrushOf(Microsoft.UI.Colors.White),
            BorderBrush = BrushOf(Microsoft.UI.Colors.LightGray),
            BorderThickness = new(1), CornerRadius = new(8), Padding = new(12),
            HorizontalAlignment = HAlign.Center, Child = qrImage
        };
        var metaRow = HStack(6,
            MakeBadge(node.Type.ToUpperInvariant(), "indigo"),
            Txt($"{node.Server}:{node.Port}", 12, subtle: true, mono: true, ellipsis: true));
        metaRow.HorizontalAlignment = HAlign.Center;
        var linkBox = MakeMonoBox(L(en, "Share Link", "分享链接"), link, h: 72, wrap: true);
        linkBox.IsReadOnly = true;

        var body = VStack(12, qrFrame, metaRow, linkBox);
        var dlg = BuildDlg(root,
            L(en, $"QR Code · {StripLeadingFlagRunes(node.Name)}", $"二维码 · {StripLeadingFlagRunes(node.Name)}"),
            body, pri: L(en, "Copy Share Link", "复制分享链接"), close: L(en, "Close", "关闭"),
            w: DlgW(root, 360, 440), maxW: 480);
        if (await ShowDialogSerializedAsync(dlg) == ContentDialogResult.Primary)
            CopyTextWithToast(link, ctrl, "Copied share link to clipboard.", "已复制节点分享链接到剪贴板。");
    }

    public static async Task<bool> ShowDeleteConfirmDialogAsync(
        XamlRoot? xamlRoot, string title, string message, string confirmVerb, string cancelText) {
        using var g = Enter(xamlRoot, out var root); if (!g.Ok) return false;
        return await ShowDialogSerializedAsync(BuildDlg(root, title, Txt(message, 13.5, wrap: true),
            pri: confirmVerb, close: cancelText, def: ContentDialogButton.Close)) == ContentDialogResult.Primary;
    }

    public static async Task<bool> ShowWhatsNewAsync(XamlRoot? xamlRoot, ReleaseNotesEntry entry, string lang) {
        using var g = Enter(xamlRoot, out var root); if (!g.Ok) return false;
        var en = IsEnLang(lang); var recent = ReleaseNotesCatalog.GetRecentEntries(entry.Version);
        var activeVer = entry.Version; var body = new StackPanel { Spacing = 10 };
        var dlg = BuildDlg(root, en ? entry.TitleEn : entry.TitleZh, body, pri: L(en, "Got it", "知道了"),
            sec: L(en, "Full Release Notes", "完整发行说明"), w: DlgW(root, 420, 540), maxW: 620);
        (StackPanel Pane, ScrollViewer Scroll, bool Single) BuildPane(IReadOnlyList<ReleaseNotesEntry> items, string tone) {
            var host = new StackPanel { Spacing = 10, Padding = new(0, 0, 12, 4) };
            Grid Head(ReleaseNotesEntry e) => Cols("Auto,*", 8, new BadgeSlot($"v{e.Version}", tone),
                Txt(en ? e.SubtitleEn : e.SubtitleZh, 12.5, subtle: true, wrap: true));
            var single = items.Count == 1;
            foreach (var r in items) {
                if (!single) {
                    var h = Head(r);
                    if (host.Children.Count > 0) h.Margin = new(0, 6, 0, 0); host.Children.Add(h);
                }
                foreach (var sec in r.Sections) {
                    var icon = FluentIcon(sec.Glyph, 14); icon.Foreground = BrushOf(AccessibleAccentColor());
                    var card = VStack(8, HStack(8, icon, Txt(en ? sec.HeadingEn : sec.HeadingZh, 13.5, semi: true)));
                    foreach (var item in en ? sec.ItemsEn : sec.ItemsZh) {
                        var b = Top(Txt("•", 13, subtle: true)); b.Margin = new(2, 0, 0, 0);
                        card.Children.Add(Cols("Auto,1*", 8, b, Top(Txt(item, 12.5, wrap: true))));
                    }
                    host.Children.Add(MakePanel(card, new(12, 10, 12, 10)));
                }
            }
            var sv = MakeDialogScroll(host); return (single ? VStack(10, Head(items[0]), sv) : VStack(0, sv), sv, single);
        }
        var thisPane = BuildPane(new[] { entry }, "accent");
        (StackPanel Pane, ScrollViewer Scroll, bool Single)? recentPane = null;
        void SyncScrollHeights(double rootH) {
            thisPane.Scroll.MaxHeight = Clamp(rootH - 372.0, 160.0, 640.0);
            if (recentPane is { } rp) rp.Scroll.MaxHeight = Clamp(rootH - (rp.Single ? 372.0 : 300.0), 160.0, 640.0);
        }
        using var heightSync = BindRootHeightSync(dlg, root, SyncScrollHeights);
        if (recent.Count > 0) AddTabbedFrame(body, [
            (L(en, $"This Release (v{entry.Version})", $"本次更新 (v{entry.Version})"), "\uE946"),
            (L(en, "Recent Updates", "近期更新"), "\uE81C")
        ], thisPane.Pane, (idx, nav) => {
            activeVer = idx == 1 ? recent[0].Version : entry.Version;
            if (idx == 1 && recentPane == null) { recentPane = BuildPane(recent, "teal"); SyncScrollHeights(root.Size.Height); }
            var t = idx == 1 ? recentPane!.Value : thisPane;
            t.Scroll.ChangeView(null, 0, null, disableAnimation: true); nav(t.Pane, idx, false);
        });
        else body.Children.Add(thisPane.Pane);
        var (res, shown) = await ShowDialogSerializedWithStatusAsync(dlg);
        if (shown && res == ContentDialogResult.Secondary)
            TryOpenShellTarget($"https://github.com/{AppConstants.GitHubRepo}/releases/tag/v{activeVer}");
        return shown;
    }
}
