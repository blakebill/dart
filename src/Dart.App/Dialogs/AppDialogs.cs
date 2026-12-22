using System.Globalization;
using System.Text.Json;
using Dart.App.Helpers;
using Dart.Core.Converter;
using Dart.Core.Localization;
using Dart.Core.Models;
using Dart.Core.Parsers;
using Dart.Core.Runtime;
using Dart.Core.Serialization;
using Dart.Core.Storage;
using Dart.Core.SystemIntegration;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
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
    private static bool IsFgdMmapActive(CoreRuntimeStatus? live) => live is { Running: true } && EqI(live.GeodataBackend, "fgd-mmap");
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
    private static DialogGuard Enter(XamlRoot? c, DartController ctrl, out XamlRoot root, out bool en)
        { en = IsEn(ctrl); return Enter(c, out root); }

    private static async Task<(ContentDialogResult Result, bool Shown)> ShowDialogSerializedWithStatusAsync(ContentDialog dlg) {
        if (App.CurrentApp.MainShell is { IsHiddenInTray: true }) return (ContentDialogResult.None, false);
        _currentDialog = dlg;
        try { return (await dlg.ShowAsync(), true); }
        catch (System.Runtime.InteropServices.COMException) { return (ContentDialogResult.None, false); }
        finally { if (ReferenceEquals(_currentDialog, dlg)) _currentDialog = null; }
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
    private sealed partial class DialogAsyncScope : IDisposable {
        private readonly CancellationTokenSource _cts = new();
        private readonly List<Task> _ops = [];
        public CancellationToken Token => _cts.Token;
        public bool Closed { get; private set; }
        public bool Busy { get; private set; }
        public void Track(Task op) => _ops.Add(op);
        public void Dispose() => _cts.Dispose();
        public async Task RunExclusiveAsync(
            Func<CancellationToken, Task> action, Action<bool>? onBusy = null, Action<Exception>? onError = null) {
            if (Busy || Closed) return;
            Busy = true; onBusy?.Invoke(true);
            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); _ops.Add(tcs.Task);
            try { await action(Token); }
            catch (OperationCanceledException) { } catch (Exception ex) { if (!Closed) onError?.Invoke(ex); }
            finally {
                Busy = false; tcs.TrySetResult();
                if (!Closed) onBusy?.Invoke(false);
            }
        }
        public async Task<ContentDialogResult> ShowAsync(ContentDialog dlg, Action? onClosed = null) {
            dlg.Closed += (_, _) => {
                Closed = true; onClosed?.Invoke();
                TryIgnore(_cts.Cancel);
            };
            try { return await ShowDialogSerializedAsync(dlg); }
            finally { TryIgnore(_cts.Cancel); try { await Task.WhenAll(_ops); } catch { } }
        }
    }

    internal static void BindDeferredClick(
        ContentDialog dlg, bool primary, Func<ContentDialogButtonClickEventArgs, Task> action,
        InfoBar? errBar = null, DartController? toastCtrl = null, bool cancelOnError = true) {
        async void Handler(ContentDialog _, ContentDialogButtonClickEventArgs e) {
            var def = e.GetDeferral();
            try { if (errBar != null) SetErrorBar(errBar, null); await action(e); }
            catch (OperationSupersededException) { }
            catch (Exception ex) {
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
        b.HorizontalAlignment = HAlign.Left; b.Click += async (_, _) => await onClick();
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
        var cb = new ComboBox { Header = string.IsNullOrEmpty(header) ? null : header,
            HorizontalAlignment = HAlign.Stretch, IsEditable = editable };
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
        ("proxy", L(en, "Proxy", paren ? "代理 (Proxy)" : "代理")),
        ("direct", L(en, paren ? "Direct (DIRECT)" : "Direct", paren ? "直连 (DIRECT)" : "直连")),
        ("reject", L(en, paren ? "Reject (REJECT)" : "Reject", paren ? "拒绝 (REJECT)" : "拒绝"))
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
        var sv = new ScrollViewer { Content = content, HorizontalScrollMode = ScrollMode.Disabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        if (maxH > 0) sv.MaxHeight = maxH; if (h > 0) sv.Height = h;
        if (w > 0) sv.Width = w; return sv;
    }
    private static void SetErrorBar(InfoBar bar, string? msg) {
        bar.IsOpen = false;
        if (msg == null) bar.Visibility = Collapsed; else (bar.Message, bar.Visibility, bar.IsOpen) = (msg, Visible, true);
    }
    private static void AddKvRows(Panel parent, ReadOnlySpan<(string Key, string Val)> rows, bool compact = false)
        { foreach (var (k, v) in rows) AddKvRow(parent, k, v, compact ? 108 : 152, compact ? 10 : 12); }
    private static void AddKvRow(Panel parent, string key, string value, double keyW = 152, double gap = 12) =>
        parent.Children.Add(Cols($"{keyW},1*", gap, Top(Txt(key, 12, subtle: true)), Top(MakeSelTxt(value, 12, subtle: false))));

    internal static (NavigationView Bar, NavigationViewItem[] Items, Func<int> GetSelectedIndex, Action<int> Select)
        CreateDialogSelectorBar((string Text, string Glyph)[] tabs, Action<int> onSelectionChanged, int initialIndex = 0) {
        var nav = new NavigationView { PaneDisplayMode = NavigationViewPaneDisplayMode.Top,
            IsBackButtonVisible = NavigationViewBackButtonVisible.Collapsed, IsSettingsVisible = false,
            IsPaneToggleButtonVisible = false, AlwaysShowHeader = false, IsTitleBarAutoPaddingEnabled = false,
            VerticalAlignment = VAlign.Top, Margin = new(-4, -6, -4, 0) };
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
    private static void BindRootHeightSync(ContentDialog dlg, XamlRoot root, Action<double> sync) {
        void Apply() { dlg.Resources["ContentDialogMaxHeight"] = Max(756.0, root.Size.Height - 32.0); sync(root.Size.Height); }
        Apply();
        Windows.Foundation.TypedEventHandler<XamlRoot, XamlRootChangedEventArgs> onRoot = (_, _) => Apply();
        root.Changed += onRoot; dlg.Closed += (_, _) => root.Changed -= onRoot;
    }
    private static void AddTabbedFrame(
        Panel body, (string Text, string Glyph)[] tabs, UIElement first, Action<int, Action<UIElement, int, bool>> onSwitch) {
        var (frame, nav) = CreateSubTabFrame(first, 0);
        body.Children.Add(CreateDialogSelectorBar(tabs, idx => onSwitch(idx, nav)).Bar); body.Children.Add(frame);
    }
    private static void BindProgressPrimary(
        ContentDialog dlg, DialogAsyncScope scope, ProgressBar bar, TextBlock msg,
        string startMsg, Func<CancellationToken, Task> work, bool lockSecondary = false, Action? onClick = null) =>
        dlg.PrimaryButtonClick += async (_, e) => {
            e.Cancel = true; onClick?.Invoke();
            await scope.RunExclusiveAsync(ct => {
                (bar.Value, msg.Text) = (0, startMsg); return work(ct);
            }, busy => {
                dlg.IsPrimaryButtonEnabled = !busy;
                if (lockSecondary) dlg.IsSecondaryButtonEnabled = !busy; SetVis(bar, busy);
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

    // ==================== CONFIRM & WHATS NEW ====================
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
        BindRootHeightSync(dlg, root, SyncScrollHeights);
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

    // ==================== RULES, PROFILES, FALLBACK & CUSTOM NODES ====================
    private sealed partial class FallbackAvailRowControl : Button {
        private readonly BadgeSlot _region = new("", "neutral"), _proto = new("", "indigo");
        private readonly TextBlock _name = Txt(size: 12.5, ellipsis: true);
        private FallbackItem _entry;
        private bool _hasEntry;
        public FallbackAvailRowControl(Action<FallbackItem> onAdd) {
            HorizontalAlignment = HorizontalContentAlignment = HAlign.Stretch;
            (Padding, CornerRadius, BorderThickness) = (new(8, 5, 8, 5), new(6), new(0));
            Background = BrushOf(Microsoft.UI.Colors.Transparent);
            var addIcon = FluentIcon("\uE710", 12); addIcon.Foreground = BrushOf(AccessibleAccentColor());
            Content = Cols("Auto,1*,Auto,Auto", 6, _region, _name, _proto, addIcon);
            Click += (_, _) => { if (_hasEntry) onAdd(_entry); };
        }
        public void Bind(FallbackItem e, bool en) {
            (_entry, _hasEntry, _name.Text) = (e, true, e.CleanName);
            _region.Set(e.Region == "ZZ" ? "NET" : e.Region, "neutral");
            _proto.Set(e.Node.Type.ToUpperInvariant(), "indigo");
            SetToolTipIfChanged(this, L(en, $"Add {e.CleanName}", $"添加 {e.CleanName}"));
        }
        public void Clear() => _hasEntry = false;
    }

    private static Grid BuildRunningProcessPicker(
        DartController ctrl, bool en, Action<string> onPick, out Action<bool> loadProcs, out Func<bool> hasItems) {
        string T(string e, string z) => en ? e : z;
        var procCombo = new ComboBox { HorizontalAlignment = HAlign.Stretch,
            PlaceholderText = T("Select running app...", "选择正在运行的程序...") };
        AutomationProperties.SetName(procCombo, T("Running application", "正在运行的应用程序"));
        var procReloadBtn = new Button { Content = FluentIcon("\uE72C", 13), Margin = new(8, 0, 8, 0) };
        SetA11y(procReloadBtn, T("Refresh running processes", "刷新运行中程序列表"));
        var procSeq = 0;
        async Task LoadAsync(bool force) {
            var seq = ++procSeq; procReloadBtn.IsEnabled = false;
            try {
                var apps = await Task.Run(() => ctrl.Processes.ListRunningApps(force)); if (seq != procSeq) return;
                procCombo.Items.Clear();
                foreach (var a in apps)
                    procCombo.Items.Add(new ComboBoxItem { Content = $"{a.Name} · {a.Executable}", Tag = a.Executable });
                if (procCombo.Items.Count > 0) procCombo.SelectedIndex = 0;
            } catch { } finally { if (seq == procSeq) procReloadBtn.IsEnabled = true; }
        }
        procReloadBtn.Click += (_, _) => _ = LoadAsync(true);
        loadProcs = force => _ = LoadAsync(force); hasItems = () => procCombo.Items.Count > 0;
        var row = Cols("1*,Auto,Auto", 0, procCombo, procReloadBtn,
            MakeBtn(T("Add", "添加"), () => { if (procCombo.SelectedItem is ComboBoxItem { Tag: string exe }) onPick(exe); }));
        row.Margin = new(0, 4, 0, 4); return row;
    }

    public static async Task<bool> ShowTunBypassDialogAsync(XamlRoot? xamlRoot, DartController ctrl) {
        using var g = Enter(xamlRoot, ctrl, out var root, out var en); if (!g.Ok) return false;
        string T(string e, string z) => en ? e : z;
        var cur = ctrl.Store.GetSettings();
        var cidrBox = MakeMonoBox(T("Bypass IP / CIDR Subnets (one per line)", "绕过网段 IP / CIDR（每行一条）"),
            string.Join('\n', cur.TunBypassCidrs), "10.20.0.0/16\n192.168.50.0/24\n203.0.113.8", h: 210, wrap: true);
        var procBox = MakeMonoBox(T("Bypass Process Names or Full Paths (one per line)", "绕过进程名或完整路径（每行一条）"),
            string.Join('\n', cur.TunBypassProcesses), "WeChat.exe\nsteam.exe\nC:\\Games\\Game.exe", h: 170, wrap: true);
        var domBox = MakeMonoBox(T("Bypass Domains / Fake-IP Exemptions (one per line)", "绕过域名 / Fake-IP 豁免（每行一条）"),
            string.Join('\n', cur.TunBypassDomains), "+.corp.local\nnas.example.com\n*.stun.*.*", h: 210, wrap: true);
        var procRow = BuildRunningProcessPicker(ctrl, en,
            exe => procBox.Text = AppendLine(procBox.Text, exe), out var loadProcs, out var hasProcs);
        StackPanel Pane(string e, string z, params UIElement[] els) => VStack(8, [Txt(T(e, z), 12, subtle: true, wrap: true), .. els]);
        var cidrPane = Pane("Excludes subnets via Windows OS routes & direct rules (beats TUN even in Global mode; prefix >= /2).",
            "同时注入 Windows 系统路由与最高优先级直连规则（全局模式下也生效，掩码须 >= /2）。", cidrBox);
        var procPane = Pane("Traffic from listed executables or full paths bypasses proxy directly when TUN is enabled.",
            "开启 TUN 时，以下程序或路径发起的连接直接走直连，不经代理转发。", procRow, procBox);
        var domPane = Pane("Domains return real DNS IPs (exempt from Fake-IP) and route directly without proxy.",
            "跳过 Fake-IP 分配（返回真实 DNS 解析 IP）并直连绕过，适合内网、NAS 与联机服务。", domBox);
        var errBar = MakeErrorBar(); var body = new StackPanel { Spacing = 10 };
        AddTabbedFrame(body, [(T("Subnets (IP/CIDR)", "网段 IP/CIDR"), "\uE968"), (T("Processes", "绕过进程"), "\uE756"),
            (T("Domains / Fake-IP", "域名 / Fake-IP"), "\uE774")], cidrPane, (idx, nav) => {
            SetErrorBar(errBar, null); if (idx == 1 && !hasProcs()) loadProcs(false);
            nav(idx switch { 1 => procPane, 2 => domPane, _ => cidrPane }, idx, false);
        });
        body.Children.Add(errBar); var saved = false;
        var dlg = BuildDlg(root, T("Custom TUN Bypass", "自定义 TUN 绕过"), body, pri: T("Save", "保存"),
            sec: T("Clear All", "清空全部"), close: T("Cancel", "取消"), w: DlgW(root, 400, 500), maxW: 560);
        char[] entrySeps = ['\r', '\n', ',', ';'];
        async Task CommitAsync(List<string> cidrs, List<string> procs, List<string> doms) {
            var u = ctrl.Store.UpdateSettings(s => (s.TunBypassCidrs, s.TunBypassProcesses, s.TunBypassDomains) = (cidrs, procs, doms));
            saved = true; await ctrl.ApplySavedSettingsAsync(u.EnableTun);
            if (!IsApplyPending(ctrl)) {
                var tot = u.TunBypassCidrs.Count + u.TunBypassProcesses.Count + u.TunBypassDomains.Count;
                ctrl.RaiseToast(tot == 0 ? T("Cleared custom TUN bypass lists.", "已清空自定义 TUN 绕过列表。")
                    : T($"Saved {tot} TUN bypass item(s).", $"已保存 {tot} 项自定义 TUN 绕过规则。"), false);
            }
        }
        BindDeferredClick(dlg, true, async _ => {
            List<string> cidrs = [];
            foreach (var raw in SplitTrimmed(cidrBox.Text, entrySeps)) {
                if (!AppStore.TryNormalizeTunBypassCidr(raw, out var norm))
                    throw new ArgumentException(T($"Invalid IP or CIDR: '{raw}' (prefix must be >= /2).",
                        $"无效的 IP 或 CIDR 网段：「{raw}」（前缀掩码须 >= /2）。"));
                cidrs.Add(norm);
            }
            await CommitAsync(AppStore.NormalizeTunBypassCidrs(cidrs),
                AppStore.NormalizeTunBypassProcesses(SplitTrimmed(procBox.Text, entrySeps)),
                AppStore.NormalizeTunBypassDomains(SplitTrimmed(domBox.Text, entrySeps)));
        }, errBar: errBar);
        BindDeferredClick(dlg, false, _ => CommitAsync([], [], []), errBar: errBar);
        await ShowDialogSerializedAsync(dlg); return saved;
    }

    public static async Task ShowLocalRuleDialogAsync(XamlRoot? xamlRoot, DartController ctrl, LocalRuleRecord? existing = null) {
        using var g = Enter(xamlRoot, ctrl, out var root, out var en); if (!g.Ok) return;
        var initial = existing != null ? ctrl.Store.ListLocalRules().FirstOrDefault(x => Eq(x.Id, existing.Id)) : null;
        if (existing != null && initial == null) return;
        string T(string e, string z) => en ? e : z;
        var nameBox = MakeBox(T("Rule Name", "规则名称"), initial?.Name, T("e.g. Direct Games / Proxy Apps", "例如：游戏直连 / 指定应用代理"));
        var modeRadios = new RadioButtons { Header = T("Editor Mode", "编辑模式"), MaxColumns = 2,
            SelectedIndex = initial?.Mode == "text" ? 1 : 0,
            Items = { new RadioButton { Content = T("Structured Rule", "结构化向导"), Tag = "structured" },
                      new RadioButton { Content = T("Raw Rule Text", "原生规则文本"), Tag = "text" } } };
        var typeCombo = MakeTagCombo(T("Match Type", "匹配类型"), [
            ("domain_suffix", "DOMAIN-SUFFIX"), ("domain", "DOMAIN"), ("domain_keyword", "DOMAIN-KEYWORD"),
            ("ip_cidr", "IP-CIDR"), ("ip_asn", "IP-ASN"), ("process_name", "PROCESS-NAME")
        ], initial?.MatchType ?? "domain_suffix");
        var targetCombo = CreateRuleTargetCombo(en, initial?.Target ?? "proxy", paren: true);
        var valuesBox = MakeMonoBox(T("Entries (one per line)", "匹配内容（每行一条）"),
            initial != null ? string.Join('\n', initial.Values) : null, h: 160, wrap: true);
        var procRow = BuildRunningProcessPicker(ctrl, en, exe => valuesBox.Text = AppendLine(valuesBox.Text, exe),
            out var loadProcs, out var hasProcs);
        var structuredPanel = VStack(12, typeCombo, targetCombo, procRow, valuesBox);
        var textRulesBox = MakeMonoBox(T("Rule Lines (e.g. DOMAIN-SUFFIX,openai.com,PROXY)",
            "分流规则行（如 DOMAIN-SUFFIX,openai.com,PROXY）"), initial != null ? string.Join('\n', initial.Rules) : null, h: 232);
        void SyncPane() {
            bool isText = (modeRadios.SelectedItem as RadioButton)?.Tag as string == "text",
                isProc = !isText && SelectedComboTag(typeCombo) == "process_name";
            SetVisAll((structuredPanel, !isText), (textRulesBox, isText), (procRow, isProc));
            if (isProc && !hasProcs()) loadProcs(false);
        }
        modeRadios.SelectionChanged += (_, _) => SyncPane();
        typeCombo.SelectionChanged += (_, _) => SyncPane(); SyncPane();
        var errBar = MakeErrorBar();
        var body = VStack(12, nameBox, modeRadios, structuredPanel, textRulesBox, errBar); body.MinWidth = 460;
        var dlg = BuildDlg(root, initial == null ? T("Add Local Rule", "添加本地规则") : T("Edit Local Rule", "编辑本地规则"),
            MakeDialogScroll(body, maxH: 520), pri: T("Save", "保存"), close: T("Close", "关闭"));
        BindDeferredClick(dlg, true, async _ => {
            var vals = SplitTrimmed(valuesBox.Text, ['\r', '\n', ',']);
            var enabled = initial == null || (ctrl.Store.ListLocalRules().FirstOrDefault(x => Eq(x.Id, initial.Id))?.Enabled ?? initial.Enabled);
            await ctrl.SaveLocalRuleAsync(new() { Id = initial?.Id ?? Guid.NewGuid().ToString(), Name = nameBox.Text,
                Mode = (modeRadios.SelectedItem as RadioButton)?.Tag as string ?? "structured",
                MatchType = SelectedComboTag(typeCombo, "domain_suffix"), Target = SelectedComboTag(targetCombo, "proxy"),
                Values = [.. vals], Rules = [.. textRulesBox.Text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)],
                Enabled = enabled });
        }, errBar: errBar);
        await ShowDialogSerializedAsync(dlg);
    }

    public static async Task ShowRemoteRuleDialogAsync(XamlRoot? xamlRoot, DartController ctrl, CustomRuleSetMetadata meta) {
        using var g = Enter(xamlRoot, ctrl, out var root, out var en);
        if (!g.Ok || ctrl.Store.GetCustomRuleSet(meta.Id) is not { } full) return;
        var crsId = full.Id;
        TextBox nameBox = MakeBox(L(en, "Name", "名称"), full.Name), urlBox = MakeBox("URL", full.Url);
        ComboBox targetCombo = CreateRuleTargetCombo(en, full.Target, false),
            autoCombo = MakeAutoUpdateCombo(en, L(en, "Auto-update", "自动更新间隔"), full.AutoUpdateMinutes, false);
        var enabledCheck = MakeCheck(L(en, "Enabled", "启用规则集"), full.Enabled); var errBar = MakeErrorBar();
        var dlg = BuildDlg(root, L(en, "Edit Remote Rule-Set", "编辑远程规则集"),
            VStack(12, nameBox, urlBox, targetCombo, autoCombo, enabledCheck, errBar),
            pri: L(en, "Save", "保存"), sec: L(en, "Refresh Now", "立即刷新"), close: L(en, "Close", "关闭"), minW: 420);
        async Task SaveEditsAsync() {
            var latest = ctrl.Store.GetCustomRuleSet(crsId)
                ?? throw new KeyNotFoundException(L(en, "Remote rule-set no longer exists.", "远程规则集已不存在。"));
            (latest.Name, latest.Url, latest.Target) = (nameBox.Text.Trim(), urlBox.Text.Trim(), SelectedComboTag(targetCombo, "proxy"));
            (latest.AutoUpdateMinutes, latest.Enabled) = (ParseIntTag(autoCombo), enabledCheck.IsChecked == true);
            await ctrl.SaveRemoteRuleSetAsync(latest);
        }
        BindDeferredClick(dlg, true, _ => SaveEditsAsync(), errBar: errBar);
        BindDeferredClick(dlg, false, async _ => {
            await SaveEditsAsync(); await ctrl.RefreshRemoteRuleSetAsync(crsId);
        }, errBar: errBar);
        await ShowDialogSerializedAsync(dlg);
    }

    public static async Task<bool> ShowRawProfileEditorDialogAsync(XamlRoot? xamlRoot, DartController ctrl, string profileId) {
        using var g = Enter(xamlRoot, ctrl, out _, out var en); if (!g.Ok) return false;
        var loaded = await Task.Run(() => (Raw: ctrl.Store.GetSubscriptionNameAndRaw(profileId),
            Meta: ctrl.Store.GetSubscriptionMetadata(profileId)));
        if (loaded.Raw == null || loaded.Meta == null || App.CurrentApp.MainShell is { IsHiddenInTray: true }) return false;
        var (subName, raw) = loaded.Raw.Value; var expectedHash = loaded.Meta.ConfigHash;
        var isActiveAndRunning = ctrl.Core.IsRunning && Eq(ctrl.Store.ActiveSubId, profileId);
        var saveText = isActiveAndRunning ? L(en, "Save & Apply", "保存并应用") : L(en, "Save", "保存");
        var hint = isActiveAndRunning
            ? L(en, "Applied on save · Ctrl+F Find · F3 Next · Ctrl+Z Undo · Ctrl+S Save",
                "保存后立即应用 · Ctrl+F 搜索 · F3 下一处 · Ctrl+Z 撤销 · Ctrl+S 保存")
            : L(en, "Saved to disk; takes effect when core starts or profile is activated · Ctrl+S Save",
                "仅保存到本地，内核启动或启用该配置后生效 · Ctrl+S 保存");
        var ownerHwnd = App.CurrentApp.MainShell is { } sh ? WinRT.Interop.WindowNative.GetWindowHandle(sh) : 0;
        return await RawProfileEditorWindow.ShowModalAsync(ownerHwnd, L(en, $"Edit Content · {subName}", $"编辑配置内容 · {subName}"),
            raw, IsDarkTheme, en, async edited => {
                var willApplyLive = ctrl.Core.IsRunning && Eq(ctrl.Store.ActiveSubId, profileId);
                try {
                    var upd = await ctrl.SaveRawSubscriptionContentAsync(profileId, edited, expectedConfigHash: expectedHash);
                    ctrl.RaiseToast(willApplyLive
                        ? L(en, $"Saved and applied to running core ({upd.NodeCount} nodes)",
                            $"已保存并应用到运行中的内核（{upd.NodeCount} 个节点）")
                        : !ctrl.Core.IsRunning
                            ? L(en, $"Configuration saved ({upd.NodeCount} nodes); core is stopped, takes effect on next start.",
                                $"配置已保存（{upd.NodeCount} 个节点），内核停止中，下次启动后生效。")
                            : L(en, $"Configuration saved ({upd.NodeCount} nodes); takes effect when this profile is activated.",
                                $"配置已保存（{upd.NodeCount} 个节点），启用该配置后生效。"), false);
                    return null;
                } catch (ProfileVersionConflictException ex) {
                    expectedHash = ctrl.Store.GetSubscriptionMetadata(profileId)?.ConfigHash; return ex.Message;
                } catch (OperationSupersededException) {
                    return L(en, "Save was interrupted by another operation. Click Save to try again.",
                        "保存被其他操作中断，请再次点击「保存」重试。");
                } catch (OperationRecoveryException ex) {
                    return L(en, $"Apply failed and recovery is required: {ex.Message}", $"应用配置失败且需要恢复：{ex.Message}");
                } catch (InvalidDataException ex) {
                    return L(en, $"Validation failed (not saved): {ex.Message}", $"配置校验失败（未保存）：{ex.Message}");
                } catch (Exception ex) {
                    if (willApplyLive && ctrl.ConfigApplyState == RuntimeConsistencyState.RolledBack)
                        return L(en, $"Apply failed and rolled back to previous configuration: {ex.Message}",
                            $"应用失败，已自动回滚至原配置：{ex.Message}");
                    return L(en, $"Save failed: {ex.Message}", $"保存失败：{ex.Message}");
                }
            }, saveButtonText: saveText, footerHint: hint);
    }

    public static async Task<bool> ShowProfileMetadataDialogAsync(XamlRoot? xamlRoot, DartController ctrl, SubscriptionMetadata sub) {
        using var g = Enter(xamlRoot, ctrl, out var root, out var en); if (!g.Ok) return false;
        var latest = ctrl.Store.GetSubscriptionMetadata(sub.Id); if (latest == null) return false;
        TextBox nameBox = MakeBox(L(en, "Profile Name", "配置名称"), latest.Name),
            urlBox = MakeBox(L(en, "Subscription URL", "订阅更新地址"), latest.Url);
        var autoCombo = MakeAutoUpdateCombo(en, L(en, "Auto-Update Interval", "自动更新周期"), latest.AutoUpdateMinutes, true);
        var viaProxy = MakeLabeledSwitch(I18n.T("subs.viaProxy", ctrl.Store.CurrentLanguage), latest.UpdateViaProxy, en);
        var errBar = MakeErrorBar();
        var dlg = BuildDlg(root, L(en, "Edit Subscription", "编辑配置属性"),
            VStack(12, nameBox, urlBox, autoCombo, viaProxy, errBar),
            pri: L(en, "Save", "保存"), close: L(en, "Cancel", "取消"), minW: 420);
        var saved = false;
        BindDeferredClick(dlg, true, async _ => {
            var cur = ctrl.Store.GetSubscriptionMetadata(latest.Id)
                ?? throw new KeyNotFoundException(L(en, "Subscription no longer exists.", "订阅配置已不存在。"));
            var nextName = string.IsNullOrWhiteSpace(nameBox.Text) ? cur.Name : nameBox.Text.Trim();
            await ctrl.UpdateSubscriptionMetadataAsync(latest.Id, nextName, urlBox.Text.Trim(), ParseIntTag(autoCombo), viaProxy.IsOn);
            saved = true;
        }, errBar: errBar);
        await ShowDialogSerializedAsync(dlg); return saved;
    }

    public static async Task<bool> ShowFallbackConfigDialogAsync(XamlRoot? xamlRoot, DartController ctrl, string lang) {
        using var g = Enter(xamlRoot, out var root); if (!g.Ok) return false;
        var en = IsEnLang(lang); string T(string e, string z) => en ? e : z;
        var profile = ctrl.GetEffectiveActiveProfile();
        if (profile == null || string.IsNullOrWhiteSpace(ctrl.Store.ActiveSubId)) {
            ctrl.RaiseToast(T("Add and select a subscription profile first.", "请先导入并启用一个订阅配置。"), true); return false;
        }
        var byName = new Dictionary<string, FallbackItem>(StringComparer.Ordinal);
        List<FallbackItem> candidates = [], selectedNodes = [], filtered = [];
        foreach (var n in profile.Nodes) {
            if (n == null || string.IsNullOrWhiteSpace(n.Name) || PolicyGroupNormalizer.IsInfoPseudoNodeName(n.Name)
                || !CoreConfigBuilder.IsNodeSupported(n, out _) || byName.ContainsKey(n.Name)) continue;
            candidates.Add(byName[n.Name] = new(n, StripLeadingFlagRunes(n.Name), NodeRegionDetector.DetectRegion(n)));
        }
        var hadCustom = profile.FallbackNodes is { Count: > 0 };
        foreach (var name in CoreConfigBuilder.ResolveCustomFallbackNames(profile))
            if (byName.TryGetValue(name, out var entry)) selectedNodes.Add(entry);
        var selectedSet = new HashSet<string>(selectedNodes.Select(static s => s.Node.Name), StringComparer.Ordinal);
        TextBlock selHeader = Txt(size: 13, semi: true), selHint = Txt(size: 11.5, subtle: true), availEmpty = Txt(size: 12, subtle: true);
        (availEmpty.Margin, availEmpty.Visibility) = (new(6, 10, 6, 10), Collapsed);
        var selectedStack = new StackPanel { Spacing = 4 };
        var searchBox = CreateCompactTextBox(); searchBox.PlaceholderText = T("Filter by node name or region...", "搜索节点名称或地区...");
        var boundCount = -1; Action? renderSelRef = null, renderAvailRef = null;
        var (availRepeater, availFactory) = CreatePooledRepeater(() => new FallbackAvailRowControl(cand => {
            if (selectedNodes.Count >= 64 || !selectedSet.Add(cand.Node.Name)) return;
            selectedNodes.Add(cand);
            renderSelRef?.Invoke(); renderAvailRef?.Invoke();
        }), (r, i) => { if ((uint)i < (uint)filtered.Count) r.Bind(filtered[i], en); }, r => r.Clear(), spacing: 2, maxPool: 16);
        var errBar = MakeErrorBar();
        var availHeader = Cols("Auto,1*", 8, Txt(T("Add Nodes", "添加主备节点"), 13, semi: true), searchBox);
        availHeader.Margin = new(0, 2, 0, 0);
        var dlg = BuildDlg(root, T("Configure Fallback Priority", "配置 Fallback 主备顺序"), VStack(10,
            Txt(T("Ordered by priority: fails over down the list when primary is unavailable. Leave empty to use all nodes.",
                "按优先级排序：主力节点不可用时自动按顺序切至备用节点；留空则恢复默认（使用全部可用节点）。"), 12, subtle: true, wrap: true),
            Cols("1*,Auto", 8, selHeader, selHint), MakePanel(MakeDialogScroll(selectedStack, maxH: 190), new(6)), availHeader,
            MakePanel(new Grid { Children = { MakeDialogScroll(availRepeater, maxH: 200), availEmpty } }, new(6)), errBar),
            pri: T("Save", "保存"), sec: T("Reset Default", "恢复默认"), close: T("Cancel", "取消"), minW: 460, maxW: 560);
        dlg.Closed += (_, _) => availFactory.TrimPool();
        void RenderAvailable() {
            var q = searchBox.Text.Trim(); filtered.Clear();
            static bool Has(string s, string q) => s.Contains(q, StringComparison.OrdinalIgnoreCase);
            foreach (var c in candidates)
                if (!selectedSet.Contains(c.Node.Name)
                    && (q.Length == 0 || Has(c.Node.Name, q) || Has(c.Region, q) || Has(c.Node.Type, q))) filtered.Add(c);
            availEmpty.Text = selectedSet.Count == candidates.Count && candidates.Count > 0
                ? T("All available nodes have been added.", "全部可用节点均已添加。") : T("No matching nodes.", "没有匹配的节点。");
            SetVisAll((availEmpty, filtered.Count == 0), (availRepeater, filtered.Count > 0));
            SyncRepeater(availRepeater, filtered.Count, ref boundCount,
                (el, i) => { if (el is FallbackAvailRowControl r && (uint)i < (uint)filtered.Count) r.Bind(filtered[i], en); });
        }
        void RenderSelected() {
            dlg.IsSecondaryButtonEnabled = selectedNodes.Count > 0 || hadCustom;
            selHeader.Text = T($"Selected Order ({selectedNodes.Count})", $"已选主备顺序（{selectedNodes.Count}）");
            selHint.Text = selectedNodes.Count == 1 ? T("Tip: add at least 1 backup node", "提示：建议至少再加 1 个备用节点") : "";
            selectedStack.Children.Clear();
            if (selectedNodes.Count == 0) {
                var em = Txt(T("Default mode: all available nodes in subscription order. Click any node below to customize.",
                    "当前为默认模式（按订阅顺序包含全部可用节点），点击下方节点即可开始定制主备顺序。"), 12, subtle: true, wrap: true);
                em.Margin = new(6, 10, 6, 10);
                selectedStack.Children.Add(em); return;
            }
            void Swap(int a, int b) { (selectedNodes[a], selectedNodes[b]) = (selectedNodes[b], selectedNodes[a]); RenderSelected(); }
            for (var i = 0; i < selectedNodes.Count; i++) {
                int idx = i; var item = selectedNodes[i];
                var row = Cols("Auto,Auto,1*,Auto", 6,
                    MakeBadge(idx == 0 ? T("Primary #1", "主力 #1") : T($"Backup #{idx + 1}", $"备用 #{idx + 1}"),
                        idx == 0 ? "pass" : "neutral"),
                    MakeBadge(item.Region == "ZZ" ? "NET" : item.Region, "neutral"),
                    MakeTipTxt(item.CleanName, 12.5, semi: idx == 0),
                    HStack(4, MakeSmallIconBtn("\uE74A", T("Move up", "上移"), idx > 0, () => Swap(idx - 1, idx)),
                        MakeSmallIconBtn("\uE74B", T("Move down", "下移"), idx < selectedNodes.Count - 1, () => Swap(idx, idx + 1)),
                        MakeSmallIconBtn("\uE711", T("Remove", "移除"), true, () => {
                            selectedSet.Remove(selectedNodes[idx].Node.Name); selectedNodes.RemoveAt(idx);
                            RenderSelected(); RenderAvailable();
                        })));
                row.Padding = new(8, 5, 6, 5);
                selectedStack.Children.Add(new Border { CornerRadius = new(6), BorderThickness = new(1), Child = row,
                    Background = idx == 0 ? SelectedSurfaceBrush() : BrushOf(Microsoft.UI.Colors.Transparent),
                    BorderBrush = idx == 0 ? SelectedBorderBrush() : DividerBrush() });
            }
        }
        (renderSelRef, renderAvailRef) = (RenderSelected, RenderAvailable);
        searchBox.TextChanged += (_, _) => RenderAvailable();
        RenderSelected(); RenderAvailable();
        var saved = false;
        async Task CommitAsync(List<FallbackNodeEntry>? entries) {
            var live = await ctrl.SetActiveProfileFallbackNodesAsync(entries);
            saved = true; var n = entries?.Count ?? 0;
            ctrl.RaiseToast(n == 0 ? T("Reset Fallback to default (all available nodes).", "已恢复 Fallback 默认策略（全部可用节点）。")
                : live ? T($"Saved {n} Fallback node(s) and applied.", $"已保存 Fallback 主备顺序（{n} 个节点）并立即生效。")
                       : T($"Saved {n} Fallback node(s); applies when Fallback is active.",
                           $"已保存 Fallback 主备顺序（{n} 个节点），切换至 Fallback 时生效。"), false);
        }
        BindDeferredClick(dlg, true, _ => CommitAsync([.. selectedNodes.Select(static n =>
            new FallbackNodeEntry { Name = n.Node.Name, Fingerprint = Fingerprints.NodeFingerprint(n.Node) })]), errBar: errBar);
        BindDeferredClick(dlg, false, _ => CommitAsync(null), errBar: errBar);
        await ShowDialogSerializedAsync(dlg); return saved;
    }

    private static (string Tag, string Label)[] BuildCustomNodeDialerOptions(
        DartController ctrl, CustomNodeRecord? existing, bool en, string? preserveTag) {
        string T(string e, string z) => en ? e : z;
        List<(string Tag, string Label)> opts = [
            ("", T("None — Connect Directly", "无（直连连接该节点）")),
            (AppConstants.SmartGroup, T($"Smart Routing ({AppConstants.SmartGroup})", $"智能选路（{AppConstants.SmartGroup}）")),
            (AppConstants.AutoGroup, T($"Auto Fastest ({AppConstants.AutoGroup})", $"自动测速（{AppConstants.AutoGroup}）")),
            (AppConstants.FallbackGroup, T($"Fallback ({AppConstants.FallbackGroup})", $"故障转移（{AppConstants.FallbackGroup}）"))];
        HashSet<string> seen = new(opts.Select(static o => o.Tag), StringComparer.Ordinal);
        void Add(string tag, string lbl) { if (seen.Add(tag)) opts.Add((tag, lbl)); }
        if (ctrl.Store.GetSubscription(ctrl.Store.ActiveSubId)?.PolicyGroups is { Count: > 0 } pgs)
            foreach (var pg in pgs) if (!string.IsNullOrWhiteSpace(pg.Name) && !PolicyGroupNormalizer.IsExcludedSourcePick(pg.Name))
                Add(pg.Name, T($"Group · {StripLeadingFlagRunes(pg.Name)}", $"策略组 · {StripLeadingFlagRunes(pg.Name)}"));
        foreach (var nd in ctrl.GetCachedDisplayNodes())
            if (!string.IsNullOrWhiteSpace(nd.Name) && !PolicyGroupNormalizer.IsInfoPseudoNodeName(nd.Name)
                && CoreConfigBuilder.IsNodeSupported(nd, out _) && (existing == null
                    || (!Eq(nd.CustomNodeId, existing.Id) && !Eq(nd.Name, existing.Node.Name))))
                Add(nd.Name, T($"Node · {StripLeadingFlagRunes(nd.Name)}", $"节点 · {StripLeadingFlagRunes(nd.Name)}"));
        if (TrimOrNull(preserveTag) is { } keep && CoreConfigBuilder.NormalizeDialerTargetToken(keep) is var nk)
            Add(nk, T($"Saved · {nk}", $"已保存 · {nk}"));
        return [.. opts];
    }

    public static async Task<bool> ShowCustomNodeDialogAsync(
        XamlRoot? xamlRoot, DartController ctrl, CustomNodeRecord? existing = null) {
        using var g = Enter(xamlRoot, ctrl, out var root, out var en); if (!g.Ok) return false;
        bool isEdit = existing != null, saved = false; string T(string e, string z) => en ? e : z;
        TextBox Box(string e, string z, string? ph = null, string? v = null) => MakeBox(T(e, z), v, ph);
        TextBox nameBox = Box("Node Name", "节点名称"),
            serverBox = Box("Server Address", "服务器地址（IP 或域名）", "1.2.3.4 / node.example.com"),
            portBox = Box("Port", "端口", "1080", "1080"), userBox = Box("Username (optional)", "用户名（可选）"),
            passBox = Box("Password", "密码"), uuidBox = MakeBox("UUID", ph: "xxxxxxxx-xxxx-xxxx-xxxx-xxxxxxxxxxxx"),
            obfsPassBox = Box("Salamander Obfs Password (optional)", "Salamander 混淆密码（可选）"),
            haloPathBox = Box("Disguise Path (optional)", "伪装路径 Path（可选）",
                T("Blank = key-derived polymorphic (Recommended)", "留空按密钥派生多态路径（推荐）")),
            haloHostBox = Box("H2 Host (optional, with path)", "H2 Host（可选，配路径生效）", "cdn.example.com"),
            portHopBox = Box("QUIC Port Hop (s, 0 = off)", "QUIC 端口跳跃（秒，0 关闭）", "45"),
            pathBox = Box("WS Path / gRPC ServiceName", "WS 路径 / gRPC 服务名", "/ws"),
            flowBox = Box("Flow (optional)", "流控 Flow（可选）", "xtls-rprx-vision"),
            realityPkBox = MakeBox("REALITY Public Key (optional)"), realitySidBox = MakeBox("REALITY Short ID (optional)"),
            sniBox = Box("SNI / ServerName (optional)", "SNI 伪装域名（可选）"),
            alpnBox = Box("ALPN (optional, comma-sep)", "ALPN（可选，逗号分隔）");
        var genKeyBtn = MakeBtn(T("Generate Key", "随机生成密钥"), () => passBox.Text = CoreConfigBuilder.GenerateHaloKey());
        (genKeyBtn.Margin, genKeyBtn.VerticalAlignment) = (new(8, 0, 0, 0), VAlign.Bottom);
        var passRow = Cols("1*,Auto", 0, passBox, genKeyBtn);
        ComboBox protoCombo = MakeTagCombo(T("Protocol", "代理协议"), ProtoOptions, "socks5"),
            dialerCombo = MakeTagCombo(T("Transit / Dialer Proxy (Chained, optional)", "前置代理 / 链式跳板（可选，用于落地机 / 住宅 IP）"),
                BuildCustomNodeDialerOptions(ctrl, existing, en, existing?.Node.DialerProxy), ""),
            cipherCombo = MakeTagCombo(T("Encryption Cipher", "加密方式"), SsCipherOptions, "aes-256-gcm", editable: true),
            haloFlowCombo = MakeTagCombo(T("Flow Policy (flow)", "流策略 (flow)"), [
                ("auto", T("Auto (Default)", "自动默认 (auto)")),
                ("halo-splice", T("SPLICE — TCP Splice Fallback (halo-splice)", "SPLICE · TCP 裸拼接兜底 (halo-splice)")),
                ("halo-cdn", T("CDN — Over CDN (halo-cdn)", "CDN · 过 CDN 模式 (halo-cdn)"))], "auto"),
            haloNetCombo = MakeTagCombo(T("Transport Mode (network)", "传输模式 (network)"), [
                ("auto", T("AUTO — Dual-Stack (QUIC + Fallback)", "AUTO · 自动双栈 (auto)")),
                ("quic", T("QUIC — QUIC / H3 Only (quic)", "QUIC · 纯 QUIC (quic)")),
                ("h2", T("H2 — HTTP/2 (h2)", "H2 · HTTP/2 (h2)")),
                ("tcp", T("TCP — TLS 1.3 Splice (tcp)", "TCP · 纯 TCP 裸拼接 (tcp)"))], "auto"),
            haloUdpModeCombo = MakeTagCombo(T("UDP Relay Mode (udp-relay-mode)", "UDP 转发模式 (udp-relay-mode)"), [
                ("auto", T("Auto (Follow Transport)", "自动默认 (auto · 跟随传输模式)")),
                ("stream", T("UDP-STREAM — Stream over H2/TCP (stream)", "UDP-STREAM · 可靠流 (stream)")),
                ("quic", T("UDP-QUIC — Raw QUIC Datagram (quic)", "UDP-QUIC · 原生数据报 (quic)"))], "auto"),
            netCombo = MakeTagCombo(T("Transport", "传输协议"), NetOptions, "tcp"),
            packetEncCombo = MakeTagCombo(T("UDP Packet Encoding", "UDP 包编码（可选）"),
                [("default", T("Default", "默认")), ("xudp", "XUDP (xudp)"), ("none", T("None (none)", "不编码 (none)"))], "default"),
            fpCombo = MakeTagCombo(T("uTLS Fingerprint (optional)", "uTLS 客户端指纹（可选）"),
                [("default", T("Default / Auto (Chrome on Reality)", "默认 / 自动（Reality 默认 Chrome）")), .. FpTail], "default");
        ToggleSwitch tlsSwitch = MakeLabeledSwitch(T("Enable TLS / HTTPS", "启用 TLS / HTTPS"), false, en),
            skipCertSwitch = MakeLabeledSwitch(T("Skip Cert Verify", "跳过证书验证"), false, en, "Yes", "No", "跳过", "严格"),
            udpSwitch = MakeLabeledSwitch(T("UDP Relay", "允许 UDP 转发"), true, en);
        Grid sniAlpnGrid = Cols("1.5*,1*", 8, sniBox, alpnBox), haloModeGrid = Cols("1*,1*", 8, haloNetCombo, haloFlowCombo),
            haloH2Grid = Cols("1.35*,1*", 8, haloPathBox, haloHostBox), quicObfsGrid = Cols("1*,1.15*", 8, portHopBox, obfsPassBox),
            transportGrid = Cols("1*,1.4*", 8, netCombo, pathBox), vlessFlowGrid = Cols("1.35*,1*", 8, flowBox, packetEncCombo),
            realityGrid = Cols("1.6*,1*", 8, realityPkBox, realitySidBox);
        string savedHaloNet = "auto", savedHaloFlow = "auto", savedHaloUdp = "auto";
        bool syncingHalo = false, wasHaloCdn = false, wasNetLockedFlow = false, wasStreamLockedUdp = false, populating = false;
        void SetHaloCombo(ComboBox cb, string tag, bool enabled) {
            var prev = syncingHalo; (syncingHalo, cb.IsEnabled) = (true, enabled);
            SelectComboTag(cb, tag); syncingHalo = prev;
        }
        void SetHaloSpliceAllowed(bool ok) {
            foreach (var it in haloFlowCombo.Items.OfType<ComboBoxItem>())
                if (Eq(it.Tag as string, "halo-splice")) it.IsEnabled = ok;
        }
        void SyncHaloHostEnabled() => haloHostBox.IsEnabled = haloPathBox.Text.Trim() is { Length: > 0 } hp && hp != "/";
        void UpdateVis() {
            if (populating) return;
            string p = SelectedComboTag(protoCombo, "socks5"), net = SelectedComboTag(netCombo, "tcp");
            bool isSH = p is "socks5" or "http", isVless = p == "vless", isHalo = p == "halo",
                hasTr = p is "vless" or "vmess" or "trojan", hasOptTls = p is "http" or "vless" or "vmess",
                showTls = p is "trojan" or "halo" or "hysteria2" or "anytls" or "tuic"
                    || (hasOptTls && tlsSwitch.IsOn) || (isVless && !string.IsNullOrWhiteSpace(realityPkBox.Text));
            string curFlow = "auto", curNet = "auto";
            if (isHalo) {
                (curFlow, curNet) = (SelectedComboTag(haloFlowCombo, "auto"), SelectedComboTag(haloNetCombo, "auto"));
                if (curFlow == "halo-cdn") {
                    if (!wasHaloCdn) { if (haloNetCombo.IsEnabled) savedHaloNet = curNet; wasHaloCdn = true; }
                    SetHaloSpliceAllowed(true); (wasNetLockedFlow, haloFlowCombo.IsEnabled) = (false, true);
                    SetHaloCombo(haloNetCombo, "h2", false); curNet = "h2";
                } else {
                    if (wasHaloCdn) { (wasHaloCdn, curNet) = (false, savedHaloNet); SetHaloCombo(haloNetCombo, curNet, true); }
                    else haloNetCombo.IsEnabled = true;
                    if (curNet is "quic" or "tcp") {
                        if (!wasNetLockedFlow) { if (haloFlowCombo.IsEnabled) savedHaloFlow = curFlow; wasNetLockedFlow = true; }
                        SetHaloSpliceAllowed(true);
                        SetHaloCombo(haloFlowCombo, "auto", false); curFlow = "auto";
                    } else if (curNet == "h2") {
                        wasNetLockedFlow = false; SetHaloSpliceAllowed(false);
                        if (curFlow == "halo-splice") curFlow = "auto";
                        SetHaloCombo(haloFlowCombo, curFlow, true);
                    } else {
                        SetHaloSpliceAllowed(true);
                        if (wasNetLockedFlow) {
                            (wasNetLockedFlow, curFlow) = (false, savedHaloFlow); SetHaloCombo(haloFlowCombo, curFlow, true);
                        } else haloFlowCombo.IsEnabled = true;
                    }
                }
                var lockUdp = curFlow == "halo-cdn" || curNet is "h2" or "tcp";
                if (lockUdp) {
                    if (!wasStreamLockedUdp) {
                        if (haloUdpModeCombo.IsEnabled) savedHaloUdp = SelectedComboTag(haloUdpModeCombo, "auto");
                        wasStreamLockedUdp = true;
                    }
                    SetHaloCombo(haloUdpModeCombo, "auto", false);
                } else if (wasStreamLockedUdp) {
                    wasStreamLockedUdp = false; SetHaloCombo(haloUdpModeCombo, savedHaloUdp, udpSwitch.IsOn);
                } else haloUdpModeCombo.IsEnabled = udpSwitch.IsOn;
            }
            bool haloQuic = isHalo && curFlow != "halo-cdn" && (curNet is not ("h2" or "tcp")
                    || (udpSwitch.IsOn && SelectedComboTag(haloUdpModeCombo, "auto") == "quic")),
                showQuicObfs = p == "hysteria2" || haloQuic, showAlpn = showTls && p != "http";
            (portBox.PlaceholderText, sniBox.PlaceholderText, alpnBox.PlaceholderText) = (isSH ? "1080" : "443",
                isHalo ? T("Blank = use server address", "留空默认取服务器地址") : "example.com",
                p is "halo" or "hysteria2" or "tuic" ? "h3" : "h2, http/1.1");
            passBox.Header = isSH ? T("Password (optional)", "密码（可选）") : T("Password", "密码");
            pathBox.Header = net == "grpc" ? T("gRPC Service Name", "gRPC 服务名")
                : net == "h2" ? T("HTTP/2 Path", "HTTP/2 路径") : T("WebSocket Path", "WebSocket 路径");
            Grid.SetColumnSpan(sniBox, showAlpn ? 1 : 2); Grid.SetColumnSpan(netCombo, net == "tcp" ? 2 : 1);
            Grid.SetColumn(obfsPassBox, haloQuic ? 1 : 0); Grid.SetColumnSpan(obfsPassBox, haloQuic ? 1 : 2);
            SyncHaloHostEnabled();
            SetVisAll((userBox, isSH), (passRow, p is not ("vless" or "vmess")), (genKeyBtn, isHalo),
                (uuidBox, p is "vless" or "vmess" or "tuic"), (cipherCombo, p == "ss"),
                (sniAlpnGrid, showTls), (sniBox, showTls), (alpnBox, showAlpn), (haloModeGrid, isHalo),
                (haloUdpModeCombo, isHalo), (haloH2Grid, isHalo), (quicObfsGrid, showQuicObfs), (portHopBox, haloQuic),
                (obfsPassBox, showQuicObfs), (transportGrid, hasTr), (pathBox, hasTr && net != "tcp"),
                (vlessFlowGrid, isVless), (realityGrid, isVless), (tlsSwitch, hasOptTls),
                (fpCombo, showTls && p is "vless" or "vmess" or "trojan" or "anytls"), (skipCertSwitch, showTls),
                (udpSwitch, p != "http"));
        }
        void PopulateFromNode(ProxyNode n, bool useName) {
            populating = true;
            try {
                if (useName && !string.IsNullOrWhiteSpace(n.Name)) nameBox.Text = n.Name;
                var np = CoreConfigBuilder.NormalizeProxyType(n); SelectComboTag(protoCombo, np);
                (serverBox.Text, portBox.Text, userBox.Text, passBox.Text, uuidBox.Text) =
                    (n.Server ?? "", n.Port > 0 ? n.Port.ToString() : "", n.Username ?? "", n.Password ?? "", n.Uuid ?? "");
                if (!string.IsNullOrWhiteSpace(n.Cipher)) SelectComboTag(cipherCombo, n.Cipher);
                var net = string.IsNullOrWhiteSpace(n.Network) ? "tcp" : n.Network.Trim().ToLowerInvariant();
                SelectComboTag(netCombo, net is "ws" or "grpc" or "h2" ? net : "tcp");
                var hf = CoreConfigBuilder.NormalizeHaloFlow(n.Flow); var hn = CoreConfigBuilder.NormalizeHaloNetwork(n.Network, hf);
                var hu = np == "halo" ? CoreConfigBuilder.ExtractHaloUdpRelayMode(n) : "auto";
                var isCdn = np == "halo" && hf == "halo-cdn";
                var netLocksFlow = np == "halo" && !isCdn && hn is "quic" or "tcp";
                var effFlow = netLocksFlow || (hn == "h2" && hf == "halo-splice") ? "auto" : hf;
                var locksUdp = np == "halo" && (isCdn || hn is "h2" or "tcp");
                (savedHaloNet, savedHaloFlow, savedHaloUdp) =
                    (isCdn ? "auto" : hn, effFlow == "halo-cdn" ? "auto" : effFlow, locksUdp ? "auto" : hu);
                (wasHaloCdn, wasNetLockedFlow, wasStreamLockedUdp) = (isCdn, netLocksFlow, locksUdp);
                SetHaloSpliceAllowed(hn != "h2" || isCdn); SetHaloCombo(haloNetCombo, hn, !isCdn);
                SetHaloCombo(haloFlowCombo, effFlow, !netLocksFlow);
                SetHaloCombo(haloUdpModeCombo, locksUdp ? "auto" : hu, !locksUdp && (n.Udp ?? true));
                var hp = np == "halo" && n.H2Opts?.Path?.Trim() is { Length: > 0 } p0 && p0 != "/" ? p0 : "";
                (haloPathBox.Text, haloHostBox.Text, portHopBox.Text) = (hp,
                    hp.Length > 0 && n.H2Opts?.Host is { Count: > 0 } hh ? string.Join(", ", hh) : "",
                    np == "halo" && n.PortHopInterval is >= 0 and var phi ? phi.ToString(CultureInfo.InvariantCulture) : "");
                (obfsPassBox.Text, flowBox.Text, pathBox.Text) = (n.ObfsPassword ?? "", np == "vless" ? n.Flow ?? "" : "",
                    net == "grpc" ? (n.GrpcOpts?.ServiceName ?? "") : net == "h2" ? (n.H2Opts?.Path ?? "") : (n.WsOpts?.Path ?? ""));
                (packetEncCombo.SelectedIndex, fpCombo.SelectedIndex) = (0, 0);
                SelectComboTag(packetEncCombo, CoreConfigBuilder.NormalizePacketEncodingValue(n.PacketEncoding) ?? "default");
                SelectComboTag(fpCombo, TrimOrNull(n.ClientFingerprint)?.ToLowerInvariant() ?? "default");
                (realityPkBox.Text, realitySidBox.Text, sniBox.Text, alpnBox.Text) = (n.Reality?.PublicKey ?? "",
                    n.Reality?.ShortId ?? "", n.Servername ?? "", n.Alpn is { Count: > 0 } al ? string.Join(", ", al) : "");
                (tlsSwitch.IsOn, skipCertSwitch.IsOn, udpSwitch.IsOn) = (n.Tls == true, n.SkipCertVerify == true, n.Udp ?? true);
                if (CoreConfigBuilder.ExtractDialerProxy(n) is { } dp) {
                    var normDp = CoreConfigBuilder.NormalizeDialerTargetToken(dp);
                    if (!dialerCombo.Items.OfType<ComboBoxItem>().Any(it => Eq(it.Tag as string, normDp)))
                        dialerCombo.Items.Add(new ComboBoxItem { Content = T($"Link · {normDp}", $"链接指定 · {normDp}"), Tag = normDp });
                    SelectComboTag(dialerCombo, normDp);
                } else SelectComboTag(dialerCombo, "");
            } finally { populating = false; }
            UpdateVis();
        }
        protoCombo.SelectionChanged += (_, _) => {
            if (!populating && !isEdit && portBox.Text.Trim() is "" or "1080" or "443")
                portBox.Text = SelectedComboTag(protoCombo, "socks5") is "socks5" or "http" ? "1080" : "443";
            UpdateVis();
        };
        netCombo.SelectionChanged += (_, _) => UpdateVis();
        void BindHaloSel(ComboBox cb, Action<string> save) => cb.SelectionChanged += (_, _) => {
            if (syncingHalo) return;
            if (cb.IsEnabled) save(SelectedComboTag(cb, "auto")); UpdateVis();
        };
        BindHaloSel(haloFlowCombo, f => { if (f != "halo-cdn") savedHaloFlow = f; });
        BindHaloSel(haloNetCombo, n => savedHaloNet = n);
        BindHaloSel(haloUdpModeCombo, u => savedHaloUdp = u);
        haloPathBox.TextChanged += (_, _) => SyncHaloHostEnabled();
        tlsSwitch.Toggled += (_, _) => UpdateVis(); udpSwitch.Toggled += (_, _) => UpdateVis();
        realityPkBox.TextChanged += (_, _) => UpdateVis();
        var errBar = MakeErrorBar();
        var formStack = VStack(10, isEdit ? null : MakeClipBtn(T("Fill from Clipboard", "从剪贴板识别填入"), async () => {
            if (await ReadClipboardTextAsync() is not { Length: > 0 } clip) return;
            if (ShareLinkParser.ParseCustomNodeBatchInput(clip, "socks5") is { Count: > 0 } parsed) {
                SetErrorBar(errBar, null);
                PopulateFromNode(parsed[0], clip.Contains('#') || clip.Contains("name:", StringComparison.OrdinalIgnoreCase));
            } else SetErrorBar(errBar, T("Clipboard does not contain a recognized proxy link or host:port.",
                "剪贴板中未识别到有效的节点链接或代理地址。"));
        }), Cols("1.45*,1*", 8, nameBox, protoCombo), Cols("3*,1.15*", 8, serverBox, portBox), cipherCombo, uuidBox, userBox,
            passRow, sniAlpnGrid, haloModeGrid, haloUdpModeCombo, haloH2Grid, quicObfsGrid, transportGrid, vlessFlowGrid,
            realityGrid, dialerCombo, HStack(16, tlsSwitch, skipCertSwitch, udpSwitch), fpCombo);
        formStack.Padding = new(0, 0, 10, 0); var formScroll = MakeDialogScroll(formStack);
        if (existing?.Node is { } existingNode) PopulateFromNode(existingNode, true); else UpdateVis();
        ComboBox? batchProtoCombo = null, batchDialerCombo = null;
        TextBox? batchBox = null; Grid? batchPane = null;
        var isBatchMode = false; var body = new StackPanel { Spacing = 10 };
        var dlg = BuildDlg(root, isEdit ? T("Edit Local Node", "编辑本地节点") : T("Add Local Node", "添加本地节点"), body,
            pri: isEdit ? T("Save", "保存") : T("Add", "添加"), close: T("Cancel", "取消"), w: DlgW(root, 380, 500), maxW: 560);
        void SyncFormHeights(double rootH) {
            var maxH = formScroll.MaxHeight = Clamp(rootH - (isEdit ? 216.0 : 272.0), 220.0, 560.0);
            if (batchPane != null) batchPane.Height = Clamp(maxH, 260.0, 440.0);
        }
        BindRootHeightSync(dlg, root, SyncFormHeights);
        Grid EnsureBatchPane() {
            if (batchPane != null) return batchPane;
            batchProtoCombo = MakeTagCombo(T("Default protocol for bare host:port lines", "纯 host:port 格式默认协议"),
                [("socks5", "SOCKS5"), ("http", "HTTP")], "socks5");
            batchDialerCombo = MakeTagCombo(T("Transit Proxy for Imported Nodes (optional)", "统一挂载前置代理（可选）"),
                BuildCustomNodeDialerOptions(ctrl, existing, en, null), "");
            batchBox = MakeMonoBox(T("Share Links, Proxy Strings, or YAML proxies:", "分享链接、代理串或 YAML 节点列表（支持省略 proxies:）"),
                null, "halo://...\nvless://...\nss://...\n- name: HALO\n  type: halo\n  server: 1.2.3.4\n  port: 443", autoScroll: true);
            var pasteBtn = MakeClipBtn(T("Paste from Clipboard", "粘贴剪贴板"), async () =>
                { if (await ReadClipboardTextAsync() is { Length: > 0 } clip) batchBox.Text = AppendLine(batchBox.Text, clip.Trim()); });
            batchPane = new Grid { RowSpacing = 10, Children = { Cols("1*,1.15*", 8, batchProtoCombo, batchDialerCombo), pasteBtn, batchBox },
                RowDefinitions = { new() { Height = GridLength.Auto }, new() { Height = GridLength.Auto }, new() { Height = Star() } } };
            Grid.SetRow(pasteBtn, 1); Grid.SetRow(batchBox, 2);
            SyncFormHeights(root.Size.Height); return batchPane;
        }
        if (!isEdit) AddTabbedFrame(body, [(T("Manual Form", "手动填写"), "\uE70F"), (T("Link / Batch Import", "链接 / 批量导入"), "\uE71B")],
            formScroll, (idx, nav) => {
                isBatchMode = idx == 1; nav(isBatchMode ? EnsureBatchPane() : formScroll, idx, false);
                dlg.PrimaryButtonText = isBatchMode ? T("Import", "导入") : T("Add", "添加"); SetErrorBar(errBar, null);
            });
        else body.Children.Add(formScroll);
        body.Children.Add(errBar);
        BindDeferredClick(dlg, true, async _ => {
            if (isBatchMode) {
                var defProto = batchProtoCombo != null ? SelectedComboTag(batchProtoCombo, "socks5") : "socks5";
                var batchDialer = batchDialerCombo != null ? TrimOrNull(SelectedComboTag(batchDialerCombo, "")) : null;
                var imported = await ctrl.ImportCustomNodesAsync(batchBox?.Text ?? "", defProto, batchDialer); saved = true;
                if (!IsApplyPending(ctrl))
                    ctrl.RaiseToast(T($"Imported {imported.Count} local node(s).", $"已导入 {imported.Count} 个本地节点。"), false);
                return;
            }
            string name = RequireTrimmed(nameBox, en, "Please enter a node name.", "请填写节点名称。"),
                p = SelectedComboTag(protoCombo, "socks5"),
                server = RequireTrimmed(serverBox, en, "Please enter a server address.", "请填写服务器地址。");
            if (!int.TryParse(portBox.Text.Trim(), out var port) || port is < 1 or > 65535)
                throw new ArgumentException(T("Port must be between 1 and 65535.", "端口必须在 1 到 65535 之间。"));
            bool isHalo = p == "halo", hasTr = p is "vless" or "vmess" or "trojan";
            string? hFlow = isHalo ? SelectedComboTag(haloFlowCombo, "auto") : null,
                hNet = isHalo ? (hFlow == "halo-cdn" ? "h2" : SelectedComboTag(haloNetCombo, "auto")) : null,
                hUdp = isHalo ? (hFlow == "halo-cdn" || hNet is "h2" or "tcp" ? "auto" : SelectedComboTag(haloUdpModeCombo, "auto")) : null;
            if (isHalo && (hNet is "quic" or "tcp" || (hNet == "h2" && hFlow == "halo-splice"))) hFlow = "auto";
            var haloQuic = isHalo && (hNet is not ("h2" or "tcp") || (udpSwitch.IsOn && hUdp == "quic"));
            int? portHop = null;
            if (haloQuic && TrimOrNull(portHopBox.Text) is { } phiRaw)
                portHop = int.TryParse(phiRaw, NumberStyles.None, CultureInfo.InvariantCulture, out var phiVal) && phiVal >= 0 ? phiVal
                    : throw new ArgumentException(T("Port hop interval must be a non-negative integer (0 to disable).",
                        "端口跳跃间隔必须为非负整数（填 0 关闭）。"));
            string? rpk = p == "vless" ? TrimOrNull(realityPkBox.Text) : null, rsid = p == "vless" ? TrimOrNull(realitySidBox.Text) : null,
                obfs = p == "hysteria2" || haloQuic ? TrimOrNull(obfsPassBox.Text) : null,
                hPath = isHalo && TrimOrNull(haloPathBox.Text) is { } rhp && rhp != "/" ? rhp : null;
            var reality = rpk != null || rsid != null ? new RealityOptions { PublicKey = rpk, ShortId = rsid } : null;
            bool? tls = p is "trojan" or "hysteria2" or "anytls" or "tuic" ? true
                : p is "http" or "vless" or "vmess" ? tlsSwitch.IsOn || reality != null : null;
            var hasTlsOpts = tls == true || isHalo;
            string? net = isHalo ? hNet : hasTr ? SelectedComboTag(netCombo, "tcp") : null; var path = pathBox.Text.Trim();
            var sameEx = existing?.Node is { } ex && CoreConfigBuilder.NormalizeProxyType(ex) == p ? ex : null;
            var node = new ProxyNode {
                Name = name, Type = p, Server = server, Port = port, RawProxy = null,
                Uuid = p is "vless" or "vmess" or "tuic" ? RequireTrimmed(uuidBox, en, "Please enter a UUID.", "请填写 UUID。") : null,
                Username = p is "socks5" or "http" ? TrimOrNull(userBox.Text) : null,
                Password = p switch {
                    "socks5" or "http" => string.IsNullOrWhiteSpace(passBox.Text) ? null : passBox.Text,
                    "ss" => RequireTrimmed(passBox, en, "Please enter the Shadowsocks password.", "请填写 Shadowsocks 密码。"),
                    "trojan" or "halo" or "hysteria2" or "anytls" => RequireTrimmed(passBox, en, "Please enter a password.", "请填写密码。"),
                    "tuic" => passBox.Text.Trim(), _ => null },
                Cipher = p == "ss" ? SelectedComboTag(cipherCombo, "aes-256-gcm") : p == "vmess" ? "auto" : null,
                AlterId = p == "vmess" ? 0 : null, Flow = isHalo ? hFlow : p == "vless" ? TrimOrNull(flowBox.Text) : null,
                PacketEncoding = p == "vless" ? OptTag(packetEncCombo) : null, PortHopInterval = portHop,
                Reality = reality, Obfs = obfs != null ? "salamander" : null, ObfsPassword = obfs,
                Up = p == "hysteria2" ? sameEx?.Up : null, Down = p == "hysteria2" ? sameEx?.Down : null,
                CongestionControl = p == "tuic" ? sameEx?.CongestionControl : null,
                UdpRelayMode = isHalo ? hUdp : p == "tuic" ? sameEx?.UdpRelayMode : null,
                MinIdleSession = p == "anytls" ? sameEx?.MinIdleSession : null,
                IdleCheck = p == "anytls" ? sameEx?.IdleCheck : null, IdleTimeout = p == "anytls" ? sameEx?.IdleTimeout : null,
                Tls = tls, Udp = p != "http" ? udpSwitch.IsOn : null, Network = net,
                WsOpts = net == "ws" ? new() { Path = path.Length == 0 ? "/" : path, Headers = sameEx?.WsOpts?.Headers } : null,
                GrpcOpts = net == "grpc" && path.Length > 0 ? new() { ServiceName = path } : null,
                H2Opts = isHalo ? (hPath != null ? new() { Path = hPath, Host = SplitCsvList(haloHostBox.Text) } : null)
                    : net == "h2" ? new() { Path = path.Length == 0 ? "/" : path, Host = sameEx?.H2Opts?.Host } : null,
                Alpn = hasTlsOpts && p != "http" ? SplitCsvList(alpnBox.Text) : null, Servername = hasTlsOpts ? TrimOrNull(sniBox.Text) : null,
                SkipCertVerify = hasTlsOpts && skipCertSwitch.IsOn ? true : null,
                ClientFingerprint = tls == true && p is "vless" or "vmess" or "trojan" or "anytls" ? OptTag(fpCombo) : null,
                DialerProxy = TrimOrNull(SelectedComboTag(dialerCombo, ""))
            };
            var latestEnabled = existing != null ? ctrl.Store.GetCustomNode(existing.Id)?.Enabled ?? existing.Enabled : true;
            var res = await ctrl.SaveCustomNodeAsync(new() { Id = existing?.Id ?? "", Enabled = latestEnabled, Node = node });
            saved = true;
            if (!IsApplyPending(ctrl))
                ctrl.RaiseToast(isEdit ? T($"Updated local node '{res.Node.Name}'.", $"已更新本地节点「{res.Node.Name}」。")
                    : T($"Added local node '{res.Node.Name}'.", $"已添加本地节点「{res.Node.Name}」。"), false);
        }, errBar: errBar);
        await ShowDialogSerializedAsync(dlg); return saved;
    }

    private static string FgdCats(int gs, int gi, bool asn = false) => $"{gs} GeoSite / {gi} GeoIP{(asn ? " / ASN" : "")}";

    // ==================== CORE, REGIONS, GEODATA & UWP ====================
    public static async Task ShowCoreManageDialogAsync(XamlRoot? xamlRoot, DartController ctrl) {
        using var g = Enter(xamlRoot, ctrl, out var root, out var en); if (!g.Ok) return;
        string T(string e, string z) => en ? e : z;
        var st = await ctrl.GetRuntimeStatusAsync(); var verStr = st.CoreVersion ?? await ctrl.Core.GetCoreVersionAsync();
        TextBlock pathText = MakeSelTxt(), msg = Txt(size: 12, subtle: true, wrap: true);
        BadgeSlot smartBadge = new(), geoBadge = new(); var progress = MakeProgress();
        var openDirBtn = MakeBtn(T("Open Core Folder", "打开内核目录"), () => TryIgnore(() => {
            var dir = Path.GetDirectoryName(ctrl.Core.ResolveBinaryPath()) ?? ctrl.Core.FletchDirectory;
            Directory.CreateDirectory(dir); TryOpenShellTarget(dir);
        }));
        var dlg = BuildDlg(root, T("Manage Fletch Core", "管理 Fletch 内核"),
            VStack(12, pathText, openDirBtn, HStack(8, Txt("Kernel Smart:", 14), smartBadge),
                HStack(8, Txt(T("GeoData Engine:", "GeoData 加速:"), 14), geoBadge), progress, msg),
            pri: T("Download / Update Fletch", "下载 / 更新 Fletch"), sec: T("Restart Core", "重启内核"),
            close: T("Close", "关闭"), minW: 440);
        using var scope = new DialogAsyncScope(); var checkSeq = 0;
        async Task CheckUpdateAsync(string? curVer) {
            var seq = ++checkSeq;
            try {
                var info = await ctrl.Updates.CheckFletchCoreUpdateAsync(
                    curVer, ctrl.Core.IsRunning ? ctrl.Store.CurrentMixedPort : 0, scope.Token);
                ctrl.RecordDetectedCoreUpdate(info.HasUpdate ? info.LatestVersion : null, curVer);
                if (scope.Closed || scope.Busy || seq != checkSeq) return;
                if (info.HasUpdate && !string.IsNullOrWhiteSpace(info.LatestVersion)) {
                    var cur = string.IsNullOrWhiteSpace(curVer) ? T("unknown", "未知") : $"v{curVer}";
                    msg.Text = T($"New Fletch Core v{info.LatestVersion} is available (current {cur}). Click below to update.",
                        $"发现 Fletch 新版本 v{info.LatestVersion}（当前 {cur}），点击下方按钮即可独立更新内核（无需升级主程序）。");
                } else if (!string.IsNullOrWhiteSpace(curVer))
                    msg.Text = T($"Fletch Core v{curVer} is up to date. Core updates are independent from Dart app releases.",
                        $"当前 Fletch 内核（v{curVer}）已是最新版本；内核支持独立在线更新，无需升级主程序。");
            } catch { }
        }
        void ApplyUi(string? ver, string? bin, bool kSmart, CoreRuntimeStatus? live, bool pending = false, bool check = false) {
            (dlg.PrimaryButtonText, dlg.IsPrimaryButtonEnabled) = (pending
                ? T("Download & Install Fletch", "下载安装 Fletch") : T("Download / Update Fletch", "下载 / 更新 Fletch"), !scope.Busy);
            pathText.Text = $"{(ver != null ? $"Fletch v{ver}" : T("Not installed", "未安装"))}\n{bin ?? ctrl.Core.FletchDirectory}";
            smartBadge.Set(pending ? T("Not installed", "尚未安装") : kSmart ? T("Supported", "支持") : T("App-managed", "客户端接管"),
                pending || !kSmart ? "neutral" : "pass");
            var (gTxt, gTone) = IsFgdMmapActive(live)
                ? (T($"Fast Index · {FgdCats(live!.FgdGeositeCategories, live.FgdGeoipCategories)}",
                     $"规则加速已启用 · {FgdCats(live.FgdGeositeCategories, live.FgdGeoipCategories)}"), "teal")
                : live is { Running: true } && !string.IsNullOrEmpty(live.GeodataBackend) ? (T("Standard Mode", "常规模式"), "warn")
                : FileUtils.IsValidFletchGeoFile(ctrl.Core.FletchGeoDataPath) ? (T("fletch.fgd ready", "fletch.fgd 已就绪"), "pass")
                : (T("fletch.fgd missing", "缺少 fletch.fgd"), "neutral");
            geoBadge.Set(gTxt, gTone);
            if (pending) msg.Text = T("Fletch Core is not installed yet. Click below to download and install Fletch Core.",
                "尚未安装 Fletch 内核。点击下方按钮将自动下载安装最新 Fletch 内核（如缺少规则索引将同步拉取）。");
            else if (msg.Text.Length == 0) msg.Text = T(
                "Fletch Core supports independent online updates without upgrading Dart, with mmap fast rule indexing.",
                "Fletch 内核支持独立在线更新（无需升级主程序），已集成 mmap 快速规则索引。");
            if (!pending && check) scope.Track(CheckUpdateAsync(ver));
        }
        if (ctrl.Core.ResolveBinaryPath() == null) ApplyUi(null, null, false, null, pending: true);
        else ApplyUi(verStr, st.CoreBinaryPath, st.KernelSmart, st, check: true);
        BindProgressPrimary(dlg, scope, progress, msg, T("Downloading and verifying SHA-256...", "正在下载并校验 SHA-256..."), async ct => {
            var fresh = ctrl.Core.ResolveBinaryPath() == null;
            var ver = fresh ? (await ctrl.InstallFletchCoreAsync((p, s) =>
                { if (!scope.Closed) (progress.Value, msg.Text) = (Clamp(p * 100, 0, 100), s); }, ct)).Version
                : await ctrl.UpdateFletchCoreSafelyAsync(MakeDialogProgress(scope, progress), ct);
            if (!scope.Closed) {
                var (nextBin, nextSt) = (ctrl.Core.ResolveBinaryPath(bypassCache: true), await ctrl.GetRuntimeStatusAsync(ct: ct));
                msg.Text = fresh ? T($"Downloaded and installed Fletch Core v{ver}.", $"已下载安装 Fletch 内核 v{ver}。")
                                 : T($"Updated Fletch Core to v{ver}.", $"已更新至 Fletch v{ver}。");
                ApplyUi(ver, nextBin, nextSt.KernelSmart || nextBin != null, nextSt);
            }
            ctrl.RaiseStateChanged();
        }, lockSecondary: true, onClick: () => checkSeq++);
        BindDeferredClick(dlg, false, async e => {
            if (scope.Busy || scope.Closed) { e.Cancel = true; return; }
            Exception? fail = null;
            await scope.RunExclusiveAsync(ct => ctrl.Core.IsRunning ? ctrl.RestartCoreIfRunningAsync(ct) : ctrl.StartCoreAsync(ct),
                busy => dlg.IsPrimaryButtonEnabled = dlg.IsSecondaryButtonEnabled = !busy, ex => fail = ex);
            if (fail != null) throw fail;
        }, toastCtrl: ctrl, cancelOnError: false);
        await scope.ShowAsync(dlg);
    }

    public static async Task ShowSmartRegionsDialogAsync(XamlRoot? xamlRoot, DartController ctrl) {
        using var g = Enter(xamlRoot, out var root); if (!g.Ok) return;
        var s = ctrl.Store.GetSettings(); var en = IsEnLang(s.Language);
        var regions = NodeRegionDetector.SummarizeRegions(await ctrl.GetAllDisplayNodesAsync(), s.Language);
        var selected = s.SmartRegions.ToHashSet(StringComparer.Ordinal);
        List<CheckBox> checks = []; var list = new StackPanel { Spacing = 8 };
        if (regions.Count == 0)
            list.Children.Add(Txt(L(en, "No nodes available to classify by region.", "当前配置暂无可识别地区的节点。"), 12, subtle: true));
        foreach (var r in regions) {
            var cb = MakeCheck($"{r.Label} ({r.Count})", selected.Count == 0 || selected.Contains(r.Code));
            cb.Tag = r.Code; checks.Add(cb);
            list.Children.Add(cb);
        }
        var errBar = MakeErrorBar();
        var dlg = BuildDlg(root, L(en, "Smart Candidate Regions", "Smart 候选地区范围"),
            VStack(12, HStack(8, MakeBtn(L(en, "Select All", "全选"), () => checks.ForEach(c => c.IsChecked = true)),
                MakeBtn(L(en, "Clear", "清除"), () => checks.ForEach(c => c.IsChecked = false))),
                MakeDialogScroll(list, maxH: 360), errBar),
            pri: L(en, "Apply", "应用"), close: L(en, "Cancel", "取消"), minW: 400);
        BindDeferredClick(dlg, true, async _ => {
            if (checks.Count == 0) return;
            var picked = checks.Where(c => c.IsChecked == true).Select(c => (string)c.Tag).ToList();
            if (picked.Count == 0) throw new ArgumentException(L(en, "Select at least one region.", "请至少选择一个地区。"));
            ctrl.Store.UpdateSettings(x => x.SmartRegions = picked.Count == checks.Count ? [] : picked);
            await ctrl.ApplySavedSettingsAsync(true);
        }, errBar: errBar);
        await ShowDialogSerializedAsync(dlg);
    }

    public static async Task ShowGeoDataDialogAsync(XamlRoot? xamlRoot, DartController ctrl) {
        using var g = Enter(xamlRoot, ctrl, out var root, out var en); if (!g.Ok) return;
        string T(string e, string z) => en ? e : z;
        var banner = new Border { Visibility = Collapsed }; var list = new StackPanel { Spacing = 8 };
        var progress = MakeProgress(); var status = Txt(size: 12, subtle: true, wrap: true);
        void Render(List<GeoDataFileInfo> items, CoreRuntimeStatus? live) {
            SetVis(banner, live is { Running: true });
            var mmap = IsFgdMmapActive(live);
            if (live is { Running: true }) {
                var cats = $"{live.FgdGeositeCategories} GeoSite · {live.FgdGeoipCategories} GeoIP";
                var title = mmap ? T($"Fletch fast rule index active · {cats}", $"Fletch 快速规则索引已启用 · {cats}")
                    : T("Fletch is in standard rule mode; update fletch.fgd to enable fast rule index",
                        "Fletch 当前为常规规则读取模式，更新 fletch.fgd 即可启用规则加速");
                banner.Child = MakeBadgeRowCard(Txt(title, 12, semi: true, wrap: true),
                    mmap ? T("Fast Index", "规则加速") : T("Standard", "常规模式"), mmap ? "teal" : "warn", sub: true);
            }
            list.Children.Clear();
            foreach (var it in items) {
                var meta = (it.Size > 0 ? I18n.FormatBytes(it.Size) : "-") + (it.GeositeCategories > 0 || it.GeoipCategories > 0
                    ? $" · {FgdCats(it.GeositeCategories, it.GeoipCategories, it.HasAsn)}" : "");
                var (bText, bTone) = it.Status == "compiled" && mmap ? (T("Fast Index", "规则加速"), "teal")
                    : it.Status switch { "compiled" => (T("Ready", "已就绪"), "teal"), "corrupt" => (T("Corrupt", "已损坏"), "fail"),
                        _ => (T("Missing", "未就绪"), "fail") };
                list.Children.Add(MakeBadgeRowCard(Txt($"{it.Name}  ({meta})", 14, ellipsis: true), bText, bTone));
            }
        }
        using var scope = new DialogAsyncScope();
        var dlg = BuildDlg(root, "GeoData", VStack(12, banner, list, progress, status),
            pri: T("Update GeoData", "更新 GeoData"), close: T("Close", "关闭"), minW: 460);
        async Task RefreshAsync() { try {
            var t1 = Task.Run(() => ctrl.Core.GetGeoDataInventory()); var t2 = ctrl.GetRuntimeStatusAsync(ct: scope.Token);
            await Task.WhenAll(t1, t2); if (!scope.Closed) Render(t1.Result, t2.Result);
        } catch { } }
        scope.Track(RefreshAsync());
        BindProgressPrimary(dlg, scope, progress, status,
            T("Downloading & verifying fletch.fgd.zst...", "正在下载并校验 fletch.fgd.zst..."), async ct => {
                await ctrl.UpdateGeoDataSafelyAsync(MakeDialogProgress(scope, progress), ct);
                await RefreshAsync();
                if (!scope.Closed) status.Text = T("fletch.fgd updated successfully.", "fletch.fgd 规则索引更新完成。");
            });
        await scope.ShowAsync(dlg);
    }

    private sealed partial class UwpCheckRowControl : CheckBox {
        private string _sid = "";
        private bool _suppress;
        public UwpCheckRowControl(Action<string, bool> onToggled) {
            HorizontalAlignment = HAlign.Stretch;
            Checked += (_, _) => { if (!_suppress && _sid.Length > 0) onToggled(_sid, true); };
            Unchecked += (_, _) => { if (!_suppress && _sid.Length > 0) onToggled(_sid, false); };
        }
        public void Bind(UwpAppItem it, bool on) { (_suppress, _sid, Content, IsChecked) = (true, it.Sid, it.Name, on); _suppress = false; }
    }

    public static async Task ShowUwpLoopbackDialogAsync(XamlRoot? xamlRoot, DartController ctrl) {
        using var g = Enter(xamlRoot, ctrl, out var root, out var en); if (!g.Ok) return;
        string T(string e, string z) => en ? e : z;
        var searchBox = CreateSearchBox(T("Filter UWP apps...", "搜索 UWP 应用..."));
        var showSys = MakeCheck(T("Include system packages", "显示系统组件"), false);
        var ring = MakeProgressRing(24, true);
        var empty = Txt(T("No matching UWP packages.", "未找到匹配的 UWP 应用。"), 12.5, subtle: true);
        (ring.HorizontalAlignment, empty.HorizontalAlignment, empty.Visibility) = (HAlign.Center, HAlign.Center, Collapsed);
        List<UwpAppItem> allApps = [], filtered = [];
        HashSet<string> initSids = new(StringComparer.OrdinalIgnoreCase), selSids = new(StringComparer.OrdinalIgnoreCase);
        var (repeater, factory) = CreatePooledRepeater(
            () => new UwpCheckRowControl((sid, on) => { if (on) selSids.Add(sid); else selSids.Remove(sid); }),
            (row, i) => { if ((uint)i < (uint)filtered.Count) row.Bind(filtered[i], selSids.Contains(filtered[i].Sid)); },
            spacing: 4, maxPool: 24);
        var boundCount = -1;
        void RenderFiltered() {
            var q = searchBox.Text.Trim(); var incSys = showSys.IsChecked == true;
            filtered = allApps.Where(a => (incSys || !a.IsSystem)
                && (q.Length == 0 || a.Name.Contains(q, StringComparison.OrdinalIgnoreCase))).ToList();
            SyncRepeater(repeater, filtered.Count, ref boundCount,
                (el, i) => { if (el is UwpCheckRowControl r) r.Bind(filtered[i], selSids.Contains(filtered[i].Sid)); });
            SetVis(empty, ring.Visibility == Collapsed && filtered.Count == 0);
        }
        searchBox.TextChanged += (_, _) => RenderFiltered(); searchBox.QuerySubmitted += (_, _) => RenderFiltered();
        showSys.Checked += (_, _) => RenderFiltered(); showSys.Unchecked += (_, _) => RenderFiltered();
        var errBar = MakeErrorBar();
        var body = VStack(10, searchBox, showSys, !AdminService.IsAdministrator()
            ? Txt(T("Modifying exemptions requires Administrator UAC approval and a brief restart.",
                "修改回环豁免需要管理员授权（UAC）并短暂重启应用。"), 11.5, subtle: true, wrap: true) : null,
            new Grid { Height = 340, Children = { MakeDialogScroll(repeater), ring, empty } }, errBar);
        var dlg = BuildDlg(root, T("UWP Loopback Exemptions", "UWP 回环豁免"), body,
            pri: T("Apply", "应用"), close: T("Close", "关闭"), minW: 460);
        dlg.IsPrimaryButtonEnabled = false;
        using var scope = new DialogAsyncScope();
        async Task LoadAsync() {
            try {
                allApps = await Task.Run(() => ctrl.Uwp.ListAppsAsync()); if (scope.Closed) return;
                foreach (var a in allApps) if (a.Exempt) { initSids.Add(a.Sid); selSids.Add(a.Sid); }
                SetSpinnerActive(ring, false);
                dlg.IsPrimaryButtonEnabled = true; RenderFiltered();
            } catch (Exception ex) {
                if (!scope.Closed) { SetSpinnerActive(ring, false); (empty.Text, empty.Visibility) = (ex.Message, Visible); }
            }
        }
        scope.Track(LoadAsync());
        var exitForElevation = false;
        BindDeferredClick(dlg, true, async e => {
            var picked = selSids.ToList();
            if (initSids.SetEquals(picked)) { ctrl.RaiseToast(T("No UWP loopback changes to apply.", "UWP 回环豁免无变动。"), false); return; }
            if (AdminService.IsAdministrator()) {
                await ctrl.Uwp.ApplyExemptionsAsync(picked);
                ctrl.RaiseToast(T("UWP loopback updated.", "UWP 回环豁免已更新。"), false); return;
            }
            ctrl.Store.SetPendingUwpSids(picked);
            if (await ctrl.RelaunchElevatedAndShutdownAsync(forTun: false)) { exitForElevation = true; return; }
            ctrl.Store.SetPendingUwpSids(null);
            throw new InvalidOperationException(T("Administrator authorization was canceled.", "已取消管理员授权，未应用更改。"));
        }, errBar: errBar);
        await scope.ShowAsync(dlg, MakeDialogCleanup(ring, factory.TrimPool));
        if (exitForElevation) App.CurrentApp.ExitAfterControllerShutdown();
    }

    // ==================== CONFIG CHECKER & BACKUP/RESTORE ====================
    private sealed partial class YamlPreviewLineControl : Grid {
        private readonly TextBlock _ln = new() {
            Width = 34, FontSize = 11, FontFamily = MonoFontFamily, Foreground = SubtleTextBrush(),
            TextAlignment = TextAlignment.Right, VerticalAlignment = VAlign.Top, Margin = new(0, 0, 8, 0)
        };
        private readonly TextBlock _code = Txt(size: 11, mono: true, wrap: true);
        public YamlPreviewLineControl() {
            InitCols(this, "Auto,1*", 0, _ln, _code);
            PointerEntered += (_, _) => { if (!_code.IsTextSelectionEnabled) _code.IsTextSelectionEnabled = true; };
        }
        public void Bind(int lineNum, string text) => (_ln.Text, _code.Text) = (lineNum.ToString(), text);
    }

    public static async Task ShowConfigCheckerDialogAsync(XamlRoot? xamlRoot, DartController ctrl) {
        using var g = Enter(xamlRoot, ctrl, out var root, out var en); if (!g.Ok) return;
        string T(string e, string z) => en ? e : z;
        TextBlock sourceTitle = Txt(T("Preparing configuration...", "正在生成配置..."), 13.5, semi: true, ellipsis: true),
            valMsg = MakeSelTxt(T("Validating configuration syntax...", "正在校验配置语法..."));
        var spinner = MakeProgressRing(14, active: true); var statusBadge = new BadgeSlot(T("Checking...", "检查中..."), "accent");
        var metaPanel = new StackPanel { Spacing = 4 }; var compatBar = MakeInfoBar(InfoBarSeverity.Warning);
        var summaryBox = MakeSubPanel(VStack(6, metaPanel, Cols("108,1*", 10, Top(Txt(T("Check Result", "检查结果"), 12, subtle: true)),
            MakeDialogScroll(new Border { Padding = new(0, 0, 14, 0), Child = valMsg }, maxH: 64)), compatBar), new(12, 8, 12, 8), 6);
        string fullYaml = ""; string[] previewLines = [];
        var copyYamlBtn = CreateActionButton("\uE8C8", T("Copy Full YAML", "复制完整 YAML"), out _, out _, out _);
        (copyYamlBtn.HorizontalAlignment, copyYamlBtn.IsEnabled) = (HAlign.Right, false);
        copyYamlBtn.Click += (_, _) =>
            { if (fullYaml.Length > 0) CopyTextWithToast(fullYaml, ctrl, "Copied full YAML to clipboard.", "已复制完整 YAML 到剪贴板。"); };
        var (yamlRepeater, lineFactory) = CreatePooledRepeater(() => new YamlPreviewLineControl(),
            (row, i) => { if ((uint)i < (uint)previewLines.Length) row.Bind(i + 1, previewLines[i]); }, spacing: 2, maxPool: 32);
        yamlRepeater.Margin = new(8, 6, 18, 10);
        using var scope = new DialogAsyncScope();
        var dlg = BuildDlg(root, I18n.T("tools.config", ctrl.Store.CurrentLanguage), VStack(10,
            Cols("1*,Auto,Auto", 8, sourceTitle, spinner, statusBadge), summaryBox,
            Cols("1*,Auto", 8, Txt(T("Config Preview (YAML)", "配置预览（YAML）"), 12.5, semi: true), copyYamlBtn),
            MakeSubPanel(MakeDialogScroll(yamlRepeater, h: Clamp(root.Size.Height - 420, 150, 260)), new(0), 6)),
            close: T("Close", "关闭"), w: DlgW(root, 440, 620), maxW: 700);
        void FinishVal(string badge, string tone, string text, bool danger) {
            SetSpinnerActive(spinner, false); statusBadge.Set(badge, tone);
            (valMsg.Text, valMsg.Foreground) = (text, danger ? BrushOf(AccessibleDangerColor()) : PrimaryTextBrush());
        }
        async Task RunCheckAsync() {
            try {
                var (profile, built, bytes, totalLines, capped) = await Task.Run(async () => {
                    var (p, b) = await ctrl.BuildCurrentConfigInternalAsync();
                    var all = b.Yaml.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
                    var tail = T($"# ... ({all.Length - 1500} additional lines omitted; click Copy Full YAML for full content)",
                        $"# ... 其余 {all.Length - 1500} 行已省略，请点击「复制完整 YAML」获取完整内容");
                    return (p, b, System.Text.Encoding.UTF8.GetByteCount(b.Yaml), all.Length,
                        all.Length <= 1500 ? all : [.. all.Take(1500), tail]);
                }, scope.Token);
                if (scope.Closed) return;
                var tun = ctrl.Store.CurrentEnableTun;
                (fullYaml, copyYamlBtn.IsEnabled, sourceTitle.Text) = (built.Yaml, true, $"{profile.Name} ({profile.Format})");
                metaPanel.Children.Clear();
                AddKvRows(metaPanel, [
                    (T("Core", "运行内核"), T("Fletch Core", "Fletch 专属内核")),
                    (T("Nodes", "节点数量"), T($"{built.GeneratedNodes} / {profile.Nodes.Count} (Dropped: {built.DroppedNodes})",
                        $"可用 {built.GeneratedNodes} / 共 {profile.Nodes.Count}（忽略 {built.DroppedNodes}）")),
                    (T("Rules", "规则条数"), built.GeneratedRules.ToString()),
                    ("DNS / TUN", $"{(tun ? "fake-ip" : "redir-host")} · TUN {(tun ? T("ON", "开") : T("OFF", "关"))}"),
                    (T("Size", "文件大小"), $"{I18n.FormatBytes(bytes)} · {totalLines} {T("lines", "行")}")], compact: true);
                var hasIncompat = built.IncompatibleNodes > 0;
                var reason = hasIncompat ? CoreConfigBuilder.FormatCompatibilityReasonSummary(built.IncompatibleReasons, en) : null;
                SetInfoBar(compatBar, hasIncompat, T("Protocol Compatibility Filter", "协议兼容过滤"), hasIncompat
                    ? T($"Skipped {built.IncompatibleNodes} unsupported node(s) ({reason}).",
                        $"已跳过 {built.IncompatibleNodes} 个暂不支持的节点（{reason}），不影响其余节点正常使用。") : null);
                previewLines = capped; yamlRepeater.ItemsSource = AotItemsVector.FromCount(previewLines.Length);
                if (ctrl.Core.ResolveBinaryPath() == null)
                    { FinishVal(T("Missing Core", "缺少内核"), "missing", T("Fletch Core is not installed.", "尚未安装 Fletch 专属内核。"), false); return; }
                var (ok, output) = await Task.Run(() => ctrl.Core.ValidateConfigYamlAsync(built.Yaml, scope.Token), scope.Token);
                if (scope.Closed) return;
                FinishVal(ok ? T("Passed", "通过") : T("Failed", "未通过"), ok ? "pass" : "fail",
                    !string.IsNullOrWhiteSpace(output) ? output.Trim()
                        : ok ? T("Configuration syntax validation passed.", "配置语法校验通过。")
                             : T("Configuration syntax validation failed.", "配置语法校验未通过。"), !ok);
            } catch (OperationCanceledException) { }
            catch (Exception ex) { if (!scope.Closed) FinishVal(T("Error", "异常"), "fail", ex.Message, true); }
        }
        scope.Track(RunCheckAsync());
        await scope.ShowAsync(dlg, MakeDialogCleanup(spinner, lineFactory.TrimPool));
    }

    public static async Task ShowBackupRestoreDialogAsync(XamlRoot? xamlRoot, Window ownerWindow, DartController ctrl) {
        using var g = Enter(xamlRoot, ctrl, out var root, out var en); if (!g.Ok) return;
        string T(string e, string z) => en ? e : z;
        Button exportBtn = MakeBtn(T("Export Backup", "导出备份"), accent: true, minW: 120),
            selectBtn = MakeBtn(T("Select Backup File...", "选择备份文件..."));
        var summaryPanel = new StackPanel { Spacing = 8 }; BackupSummary? selectedSummary = null;
        var pickerBusy = false;
        var dlg = BuildDlg(root, I18n.T("tools.backup", ctrl.Store.CurrentLanguage),
            VStack(12, HStack(8, exportBtn, selectBtn), summaryPanel), close: T("Close", "关闭"), minW: 460);
        async Task RunPickerAsync(Func<Task> action) {
            if (pickerBusy) return;
            pickerBusy = true; exportBtn.IsEnabled = selectBtn.IsEnabled = false;
            try { await action(); }
            finally { pickerBusy = false; exportBtn.IsEnabled = selectBtn.IsEnabled = true; }
        }
        exportBtn.Click += async (_, _) => await RunPickerAsync(() => RunSafeAsync(ctrl, async () => {
            var path = await PickSaveFileAsync(ownerWindow, $"Dart-backup-{DateTime.Now:yyyyMMdd}.json", ".json", "Dart Backup");
            if (string.IsNullOrEmpty(path)) return;
            await Task.Run(() => ctrl.Backups.ExportBackup(path)); ctrl.RaiseToast(T($"Backup saved: {path}", $"备份已导出：{path}"), false);
        }));
        selectBtn.Click += async (_, _) => await RunPickerAsync(async () => {
            try {
                var path = await PickOpenFileAsync(ownerWindow, ".json"); if (string.IsNullOrEmpty(path)) return;
                summaryPanel.Children.Clear(); selectedSummary = await Task.Run(() => ctrl.Backups.SelectBackupFile(path));
                AddKvRows(summaryPanel, [
                    (T("File", "备份文件"), selectedSummary.FileName), (T("Created", "创建时间"), selectedSummary.CreatedAt),
                    (T("Profiles / Nodes", "配置 / 节点数"), $"{selectedSummary.Configs} / {selectedSummary.Nodes}"),
                    (T("Rules (Local / Remote)", "规则（本地 / 远程）"), $"{selectedSummary.LocalRules} / {selectedSummary.RemoteRules}")
                ]);
                dlg.PrimaryButtonText = T("Restore Backup", "确认恢复");
            } catch (Exception ex) {
                (selectedSummary, dlg.PrimaryButtonText) = (null, ""); ShowPanelError(summaryPanel, ex.Message);
            }
        });
        BindDeferredClick(dlg, true, async e => {
            if (selectedSummary == null) return;
            var token = selectedSummary.Token; var restoredOk = false;
            try {
                var startErr = await ctrl.RestoreSelectedBackupAsync(token);
                (restoredOk, selectedSummary, dlg.PrimaryButtonText) = (true, null, "");
                var r = ctrl.Store.GetSettings(); var rEn = IsEnLang(r.Language);
                if (!ctrl.IsCustomDataDirectory) await AutoLaunchService.ApplyAsync(r.AutoLaunch, r.SilentStart, false, false);
                if (App.CurrentApp.MainShell is { } sh) { sh.ApplyConfiguredTheme(); sh.ApplyLanguageImmediately(r.Language); }
                var (toastMsg, toastErr) = startErr != null
                    ? (rEn ? $"Backup data restored, but core did not start. Check port conflicts and retry. ({startErr})"
                           : $"备份数据已恢复，但内核未启动。请检查端口占用后重试。（{startErr}）", true)
                    : ctrl.Core.IsRunning
                        ? (rEn ? "Backup restored and applied to running core." : "备份数据已恢复并已重新启动内核。", false)
                        : (rEn ? "Backup data restored (core is stopped; takes effect on next start)."
                               : "备份数据已恢复（内核停止中，下次启动后生效）。", false);
                ctrl.RaiseToast(toastMsg, toastErr);
            } catch when (!restoredOk) { e.Cancel = true; throw; }
        }, toastCtrl: ctrl, cancelOnError: false);
        await ShowDialogSerializedAsync(dlg);
    }

    // ==================== DIAGNOSTICS & CONNECTION DETAILS ====================
    public static Task ShowRouteInspectorDialogAsync(XamlRoot? xamlRoot, DartController ctrl) {
        var en = IsEn(ctrl);
        return ShowInputToolDialogAsync(xamlRoot, I18n.T("tools.route", ctrl.Store.CurrentLanguage), "www.google.com",
            L(en, "Domain or IP address", "输入域名或 IP 地址"), L(en, "Target host or IP", "目标域名或 IP"),
            L(en, "Inspect", "检查"), autoRun: false, en, async (target, output, ct) => {
                var r = await ctrl.Toolbox.InspectRouteAsync(target, ct); if (ct.IsCancellationRequested) return;
                var src = r.Source == "live" ? L(en, "Live runtime", "当前运行配置") : L(en, "Generated preview", "静态生成配置");
                var dns = r.DnsSkipped ? L(en, "Skipped (IP literal)", "无需解析") : $"{r.DnsResolver} ({r.DnsDetour})";
                var match = $"{r.MatchedType} {(string.IsNullOrEmpty(r.MatchedPayload) ? "" : "· " + r.MatchedPayload)}";
                AddKvRows(output, [
                    (L(en, "Host", "目标主机"), r.Host),
                    (L(en, "Resolved IPs", "解析地址"), r.Addresses.Count > 0 ? string.Join(", ", r.Addresses) : (r.DnsError ?? "-")),
                    (L(en, "Config Source", "配置来源"), src), (L(en, "Matched Rule", "命中规则"), match),
                    (L(en, "Policy Chain", "策略链路"), string.Join(" → ", r.Chain)),
                    (L(en, "Final Outbound", "最终出站"), r.FinalOutbound),
                    (L(en, "DNS Path", "DNS 路径"), dns), (L(en, "Confidence", "准确度"), r.Confidence)
                ]);
            });
    }

    public static async Task ShowNetworkDiagnosticsDialogAsync(XamlRoot? xamlRoot, Window ownerWindow, DartController ctrl) {
        using var g = Enter(xamlRoot, ctrl, out var root, out var en); if (!g.Ok) return;
        Button runBtn = MakeBtn(L(en, "Run Diagnostics", "开始诊断"), accent: true, minW: 120),
            exportBtn = MakeBtn(L(en, "Export Report", "导出报告"));
        exportBtn.Visibility = Collapsed;
        var list = new StackPanel { Spacing = 8 }; NetworkDiagResult? last = null;
        var spinner = new ProgressRing { IsActive = false, Margin = new(0, 16, 0, 16) };
        using var scope = new DialogAsyncScope();
        Task RunDiagAsync() => scope.RunExclusiveAsync(async ct => {
            list.Children.Clear();
            spinner.IsActive = true; list.Children.Add(spinner);
            var st = await ctrl.GetRuntimeStatusAsync(ct: ct);
            last = await ctrl.Toolbox.RunNetworkDiagnosticsAsync(st.SystemProxyOn, ct); if (scope.Closed) return;
            spinner.IsActive = false; list.Children.Clear();
            var summary = L(en, $"{last.PassCount} pass · {last.WarnCount} warn · {last.FailCount} fail",
                $"{last.PassCount} 通过 · {last.WarnCount} 警告 · {last.FailCount} 失败");
            var tone = last.FailCount > 0 ? "fail" : (last.WarnCount > 0 ? "warn" : "pass");
            list.Children.Add(MakeBadgeRowCard(Txt(L(en, "Engine: Fletch Core", "当前内核：Fletch 专属内核"), 14, semi: true),
                summary, tone, sub: true));
            foreach (var c in last.Checks)
                list.Children.Add(MakeRowCard(Cols("142,1*,Auto", 8, Txt(FormatDiagLabel(c.Id, en), 14, semi: true),
                    MakeTipTxt(c.Detail, subtle: true),
                    MakeBadge(c.DurationMs > 0 ? $"{c.Status} · {c.DurationMs}ms" : c.Status, c.Status))));
            exportBtn.Visibility = Visible;
        }, busy => {
            runBtn.IsEnabled = !busy; if (!busy) spinner.IsActive = false;
        }, ex => ShowPanelError(list, ex.Message));
        runBtn.Click += async (_, _) => await RunDiagAsync();
        exportBtn.Click += async (_, _) => {
            if (last == null) return;
            await RunSafeAsync(ctrl, async () => {
                var path = await PickSaveFileAsync(ownerWindow,
                    $"dart-network-diagnostics-{DateTime.Now:yyyyMMdd-HHmmss}.json", ".json", "JSON Report");
                if (string.IsNullOrEmpty(path)) return;
                var json = JsonSerializer.Serialize(last, DartJsonContext.Default.NetworkDiagResult);
                FileUtils.WriteTextAtomic(path, ctrl.Toolbox.RedactForExport(json)); ctrl.RaiseToast(path, false);
            }, exportBtn);
        };
        _ = RunDiagAsync();
        await scope.ShowAsync(BuildDlg(root, I18n.T("tools.diag", ctrl.Store.CurrentLanguage),
            VStack(10, HStack(8, runBtn, exportBtn), MakeDialogScroll(list, h: 360)),
            close: L(en, "Close", "关闭"), w: DlgW(root), maxW: 640), () => spinner.IsActive = false);
    }

    private static string FormatDiagLabel(string id, bool en) => id switch {
        "coreInstalled" => L(en, "Core Binary", "内核文件"), "coreRunning" => L(en, "Core Process", "内核进程"),
        "mixedPort" => L(en, "Mixed Port", "代理端口"), "apiPort" => L(en, "API Port", "控制端口"),
        "clashApi" => L(en, "Controller API", "控制接口"), "geodataBackend" => L(en, "GeoData Engine", "GeoData 引擎"),
        "systemProxy" => L(en, "System Proxy", "系统代理"), "tun" => L(en, "TUN Adapter", "TUN 虚拟网卡"),
        "dns" => L(en, "System DNS", "系统 DNS"), "directIp" => L(en, "Direct Egress", "直连出口 IP"),
        "proxyIp" => L(en, "Proxy Egress", "代理出口 IP"), "egressCompare" => L(en, "Egress Compare", "出口对比"), _ => id
    };

    public static Task ShowPortInspectorDialogAsync(XamlRoot? xamlRoot, DartController ctrl) {
        var s = ctrl.Store.GetSettings(); var en = IsEnLang(s.Language);
        return ShowInputToolDialogAsync(xamlRoot, I18n.T("tools.port", s.Language), $"{s.MixedPort}, {s.ClashApiPort}", "",
            L(en, "Ports to inspect", "要检查的端口号"), L(en, "Inspect", "检查"), autoRun: true, en, async (portsText, list, ct) => {
                foreach (var r in await ctrl.Toolbox.InspectPortsAsync(portsText, ct)) {
                    if (ct.IsCancellationRequested) return;
                    var owner = !r.Listening ? L(en, "Available", "空闲可用")
                        : r.OwnerName != null ? $"{r.OwnerName} (PID {r.OwnerPid})" : L(en, "Listening", "正在监听");
                    list.Children.Add(MakeBadgeRowCard(Txt($":{r.Port} ({r.Role}) — {owner}", 14), r.Status, r.Status, gap: 0));
                }
            }, useScroll: false);
    }

    public static Task ShowDnsCompareDialogAsync(XamlRoot? xamlRoot, DartController ctrl) {
        var en = IsEn(ctrl);
        return ShowInputToolDialogAsync(xamlRoot, I18n.T("tools.dns", ctrl.Store.CurrentLanguage), "www.google.com", "",
            L(en, "Domain to query", "查询域名"), L(en, "Compare", "对比"), autoRun: false, en, async (host, panel, ct) => {
                var res = await ctrl.Toolbox.CompareDnsAsync(host, ct); if (ct.IsCancellationRequested) return;
                panel.Children.Add(HStack(8, Txt(L(en, "Assessment:", "污染检测："), 14, semi: true),
                    MakeBadge(res.AssessmentResult, res.AssessmentStatus)));
                foreach (var p in res.Results)
                    panel.Children.Add(MakeRowCard(VStack(4, Cols("1*,Auto", 0,
                        Txt($"{p.Id.ToUpperInvariant()} · {p.Address} ({p.Via})", 14, semi: true),
                        MakeBadge($"{p.Status} · {p.DurationMs}ms", p.Status)),
                        MakeSelTxt(p.Answers.Count > 0 ? string.Join(", ", p.Answers) : (p.Error ?? "-")))));
            });
    }

    public static async Task ShowConnectionDetailsDialogAsync(XamlRoot? xamlRoot, ConnectionItem conn, bool isEn) {
        using var g = Enter(xamlRoot, out var root); if (!g.Ok) return;
        var isClosed = conn.ClosedAtUnixMs > 0; var lang = isEn ? "en" : "zh";
        var m = conn.Metadata;
        string procName = ConnectionAnalytics.GetProcessName(conn),
            down = I18n.FormatBytes(conn.Download), up = I18n.FormatBytes(conn.Upload),
            netProto = m.Network.ToUpperInvariant(),
            started = DateTimeOffset.TryParse(conn.Start, out var dto) ? dto.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") : "-",
            dur = ConnectionAnalytics.FormatDuration(ConnectionAnalytics.GetDurationSeconds(conn, DateTimeOffset.UtcNow)),
            closedAt = isClosed
                ? DateTimeOffset.FromUnixTimeMilliseconds(conn.ClosedAtUnixMs).ToLocalTime().ToString("HH:mm:ss") : "",
            status = isClosed ? $"{L(isEn, "Closed", "已关闭")} ({closedAt})" : L(isEn, "Active", "活动中");
        var speed = $"↓ {I18n.FormatRate(conn.DownloadRate)}  ·  ↑ {I18n.FormatRate(conn.UploadRate)}";
        (string En, string Zh, string Val, bool Show, string? CopyKey)[] rows = [
            ("Status", "状态", status, true, "Status"),
            ("Network", "网络协议", string.IsNullOrEmpty(m.Type) ? netProto : $"{netProto} · {m.Type}", true, "Network"),
            ("Host / SNI", "目标域名", m.Host, !string.IsNullOrEmpty(m.Host), "Host"),
            ("Destination", "目标地址", Ep(m.DestinationIp, m.DestinationPort), true, "Destination"),
            ("Source", "来源地址", Ep(m.SourceIp, m.SourcePort), true, "Source"),
            ("Process", "来源进程", procName, !string.IsNullOrEmpty(procName), "Process"),
            ("Process Path", "进程路径", m.ProcessPath, !string.IsNullOrEmpty(m.ProcessPath), null),
            ("Matched Rule", "命中规则", string.IsNullOrEmpty(conn.Rule) ? "-" : conn.Rule, true, "Rule"),
            ("Outbound Chain", "出站链路", conn.Chains.Count > 0
                ? string.Join(" → ", Enumerable.Reverse(conn.Chains).Select(c => CleanStrategyName(c, lang))) : "-", true, "Chain"),
            ("Started / Duration", "建立时间 / 时长", $"{started} ({dur})", true, "Started"),
            ("Live Speed", "实时速率", speed, !isClosed, null),
            ("Total Traffic", "累计流量", $"↓ {down}  ·  ↑ {up}", true, "Traffic"),
            ("Connection ID", "连接 ID", string.IsNullOrEmpty(conn.Id) ? "-" : conn.Id, true, "ID")
        ];
        var panel = new StackPanel { Spacing = 8, Padding = new(0, 0, 12, 0) };
        foreach (var r in rows) if (r.Show) AddKvRow(panel, isEn ? r.En : r.Zh, r.Val);
        var dlg = BuildDlg(root, L(isEn, "Connection Details", "连接详情"), MakeDialogScroll(panel, maxH: 420, w: DlgW(root)),
            pri: L(isEn, "Copy Summary", "复制摘要"), close: L(isEn, "Close", "关闭"), maxW: 640);
        dlg.PrimaryButtonClick += (_, e) => {
            e.Cancel = true;
            CopyText(string.Join("\r\n", rows.Where(r => r.CopyKey != null).Select(r => r.CopyKey switch {
                "Process" => $"Process: {procName} ({m.ProcessPath})", "Rule" => $"Rule: {conn.Rule}",
                "Traffic" => $"Traffic: Down {down} / Up {up}", "ID" => $"ID: {conn.Id}", _ => $"{r.CopyKey}: {r.Val}"
            })));
        };
        await ShowDialogSerializedAsync(dlg);
    }

    // ==================== PENDING RECOVERY DETAILS ====================
    private static string FormatRecoveryOpLabel(string op, bool en) => (op ?? "").Trim() switch {
        var s when EqI(s, "UpdateGeoData") => L(en, "GeoData Update", "规则数据更新"),
        var s when EqI(s, "UpdateCoreBinary") => L(en, "Fletch Core Update", "Fletch 内核更新"),
        var s when EqI(s, "RestoreBackup") => L(en, "Backup Restore", "备份恢复"),
        var s when EqI(s, "ActivateProfile") => L(en, "Profile Switch", "配置切换"),
        var s when EqI(s, "SaveRawSubscription") => L(en, "Profile Save", "配置保存"),
        var s when EqI(s, "SwitchTunMode") => L(en, "TUN Switch", "TUN 切换"),
        var s when s.Length > 0 => s, _ => L(en, "Unknown Operation", "未知操作")
    };

    private static (string Label, string Tone) FormatRecoveryPhase(string phase, bool en) => (phase ?? "").Trim() switch {
        var s when EqI(s, "RecoveryRequired") => (L(en, "Recovery Required", "需恢复"), "fail"),
        var s when EqI(s, "RollingBack") => (L(en, "Rolling Back", "回滚中"), "warn"),
        var s when EqI(s, "ApplyingExternal") => (L(en, "Applying", "应用中"), "warn"),
        var s when EqI(s, "CommittedIndex") => (L(en, "Committed", "已提交"), "accent"),
        var s when EqI(s, "Preparing") || EqI(s, "Prepared") || EqI(s, "started") => (L(en, "Preparing", "准备中"), "neutral"),
        var s when s.Length > 0 => (s, "neutral"), _ => ("-", "neutral")
    };

    public static async Task ShowPendingRecoveryDialogAsync(XamlRoot? xamlRoot, DartController ctrl) {
        using var g = Enter(xamlRoot, ctrl, out var root, out var en); if (!g.Ok) return;
        string T(string e, string z) => en ? e : z;
        var summaryText = Txt(size: 12.5, subtle: true, wrap: true); var stateBadge = new BadgeSlot();
        var journalBar = MakeInfoBar(InfoBarSeverity.Error);
        var journalRecheckBtn = UiKit.MakeBtn(T("Recheck", "重新检查"), fontSize: 12);
        journalBar.ActionButton = journalRecheckBtn;
        var errBar = MakeErrorBar(); var list = new StackPanel { Spacing = 8, Padding = new(0, 0, 12, 0) };
        List<Button> retryButtons = []; using var scope = new DialogAsyncScope();
        var dlg = BuildDlg(root, T("Pending Recovery Tasks", "待恢复任务详情"),
            VStack(10, Cols("1*,Auto", 8, summaryText, stateBadge), journalBar, MakeDialogScroll(list, maxH: 360), errBar),
            pri: T("Recheck", "重新检查"), close: T("Close", "关闭"), w: DlgW(root, 440, 560), maxW: 640,
            def: ContentDialogButton.Close);
        void SetBusy(bool busy) {
            dlg.IsPrimaryButtonEnabled = journalRecheckBtn.IsEnabled = !busy;
            foreach (var b in retryButtons) b.IsEnabled = !busy;
        }
        Action<RecoveryStateSnapshot> render = null!;
        Task RunActionAsync(Func<CancellationToken, Task<RecoveryStateSnapshot>> work) => scope.RunExclusiveAsync(async ct => {
            SetErrorBar(errBar, null);
            var next = await work(ct); if (!scope.Closed) render(next);
        }, SetBusy, ex => {
            SetErrorBar(errBar, ex.Message); render(ctrl.RecoverySummary);
        });
        render = snap => {
            var hasJournalErr = !string.IsNullOrWhiteSpace(snap.JournalError);
            var (badgeTxt, badgeTone, sumTxt) = snap.State switch {
                RecoveryHealthState.Healthy => (T("Healthy", "正常"), "pass",
                    T("All recovery tasks have been resolved.", "所有待恢复任务已处理完成。")),
                RecoveryHealthState.Unknown => (T("Unconfirmed", "状态未知"), "warn",
                    T("Recovery state could not be confirmed. Review the journal error below and recheck.",
                      "恢复状态无法确认，请查看下方事务日志错误并重新检查。")),
                _ => (T("Recovery Pending", "待恢复"), "warn", snap.PendingCount > 0
                    ? T($"{snap.PendingCount} recovery task(s) pending verification or retry.",
                        $"仍有 {snap.PendingCount} 项恢复任务待验证或重试。")
                    : T("System recovery issue requires attention.", "检测到需要处理的系统恢复项。"))
            };
            stateBadge.Set(badgeTxt, badgeTone); summaryText.Text = sumTxt;
            SetInfoBar(journalBar, hasJournalErr, T("Recovery journal error", "恢复日志读写失败"), snap.JournalError);
            list.Children.Clear(); retryButtons.Clear();
            if (snap.Items.Count == 0) {
                if (snap.State == RecoveryHealthState.Healthy)
                    list.Children.Add(MakeSubPanel(Txt(T("No pending recovery tasks.", "当前没有待恢复任务。"),
                        12.5, subtle: true, wrap: true), new(12, 10, 12, 10)));
                else if (!hasJournalErr) {
                    var extMsg = (en ? snap.MessageEn : snap.MessageZh)
                        ?? T("Recovery issue detected. Click Recheck to re-verify.", "检测到未完成的恢复项，请点击「重新检查」重新验证。");
                    list.Children.Add(MakeSubPanel(MakeSelTxt(extMsg, 12.5, subtle: false), new(12, 10, 12, 10)));
                }
                return;
            }
            foreach (var item in snap.Items) {
                var (phLbl, phTone) = FormatRecoveryPhase(item.Phase, en);
                Button? retryBtn = null;
                if (item.CanRetry) {
                    var txId = item.TransactionId;
                    retryBtn = UiKit.MakeBtn(T("Retry", "重试"), fontSize: 12, accent: true, minWidth: 68);
                    retryBtn.IsEnabled = !scope.Busy;
                    retryBtn.Click += async (_, _) => await RunActionAsync(ct => ctrl.RetryPendingRecoveryTransactionAsync(txId, ct));
                    retryButtons.Add(retryBtn);
                }
                var card = VStack(6,
                    Cols("1*,Auto", 8, HStack(8, Txt(FormatRecoveryOpLabel(item.OperationType, en), 13.5, semi: true),
                        MakeBadge(phLbl, phTone)), retryBtn),
                    !string.IsNullOrWhiteSpace(item.ResourceId) ? Txt(T($"Target: {item.ResourceId}",
                        $"目标对象：{item.ResourceId}"), 11.5, subtle: true, mono: true, wrap: true) : null,
                    !string.IsNullOrWhiteSpace(item.Reason) ? MakeSelTxt(item.Reason!, 12, subtle: true) : null,
                    !item.CanRetry ? Txt(T("Not auto-retryable; inspect the cause and click Recheck.",
                        "该项不支持自动重试，请排查原因后点击「重新检查」。"), 11.5, subtle: true, wrap: true) : null);
                list.Children.Add(MakePanel(card, new(12, 10, 12, 10), 8));
            }
        };
        Task ReconcileAsync() => RunActionAsync(ct => ctrl.ReconcilePendingRecoveryAsync(ct));
        journalRecheckBtn.Click += async (_, _) => await ReconcileAsync();
        dlg.PrimaryButtonClick += async (_, e) => {
            e.Cancel = true; await ReconcileAsync();
        };
        render(ctrl.RecoverySummary);
        await scope.ShowAsync(dlg);
    }
}
