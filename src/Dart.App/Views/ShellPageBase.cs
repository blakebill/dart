using Dart.App.Helpers;
using Dart.Core.Localization;
using Dart.Core.Models;
using Dart.Core.Runtime;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Navigation;
using static System.Math;

namespace Dart.App.Views;

public abstract partial class ShellPageBase : Page, IShellPage {
    private ScrollViewer? _hookedHostScroll;
    private Action<double>? _widthHooks;
    private Action<string, bool>? _locHooks;
    protected DartController Ctrl = null!;
    protected MainWindow Shell = null!;
    protected bool Initialized, IsPageActive;
    protected long EnteredTick, SubTransitionTick;
    protected double LastViewportWidth, LastViewportHeight = 680;
    protected int RefreshSeq;
    public abstract string TabKey { get; }
    protected virtual bool UseHostScrollHook => false;
    protected string Lang => Ctrl.Store.CurrentLanguage;
    protected bool IsEn => Lang == "en";
    protected string L(string en, string zh) => IsEn ? en : zh;
    protected string T(string key) => I18n.T(key, Lang);
    protected void OnWidth(Action<double> fn) => _widthHooks += fn;
    protected void OnLoc(Action<string, bool> fn) => _locHooks += fn;
    protected void ApplyLoc(string lang) => _locHooks?.Invoke(lang, lang == "en");
    protected Task RunSafe(Func<Task> act, Control? busy = null, ProgressRing? ring = null, UIElement? hide = null) =>
        UiKit.RunSafeAsync(Ctrl, act, busy, ring, hide);
    protected void OnClickSafe(ButtonBase btn, Func<Task> action, bool disableSelf = false,
        ProgressRing? ring = null, UIElement? hideIcon = null) =>
        btn.Click += (_, _) => _ = RunSafe(action, disableSelf ? btn : null, ring, hideIcon);
    protected void Toast(string en, string zh, bool error = false) => Ctrl.RaiseToast(L(en, zh), error);
    protected void CopyWithToast(string text, string en, string zh) => UiKit.CopyTextWithToast(text, Ctrl, en, zh);
    protected bool IsInEntranceSettle => !App.CurrentApp.IsUiSelfTestMode && UiKit.AreAnimationsEnabled()
        && Environment.TickCount64 - Max(EnteredTick, SubTransitionTick) < UiKit.EntranceSettleWindowMs;
    protected ShellPageBase() {
        SizeChanged += (_, e) => {
            if (!Initialized || e.NewSize.Width <= 0) return;
            if (LastViewportWidth > 0 && IsInEntranceSettle && Abs(e.NewSize.Width - LastViewportWidth) <= 20) return;
            LastViewportWidth = e.NewSize.Width; DispatchWidth(e.NewSize.Width, false);
        };
        Unloaded += (_, _) => DetachHostScroll();
    }
    private void DispatchWidth(double width, bool force) { _widthHooks?.Invoke(width); OnResponsiveWidthChanged(width, force); }
    protected override void OnNavigatedTo(NavigationEventArgs e) {
        base.OnNavigatedTo(e);
        (IsPageActive, EnteredTick, SubTransitionTick) = (true, Environment.TickCount64, Environment.TickCount64);
        var wasInit = Initialized; EnsureBuilt();
        if (UseHostScrollHook && _hookedHostScroll == null && Shell?.HostScrollViewer is { } sv)
            (_hookedHostScroll = sv).ViewChanged += OnHostScrollChanged;
        OnPageEntered(e, wasInit);
    }
    protected override void OnNavigatedFrom(NavigationEventArgs e) {
        base.OnNavigatedFrom(e); (IsPageActive, RefreshSeq) = (false, RefreshSeq + 1);
        DetachHostScroll(); OnPageLeft();
    }
    public Task RefreshPageAsync(CoreRuntimeStatus? s = null) => RefreshPageAsync(s, false);
    public Task RefreshPageAsync(CoreRuntimeStatus? s, bool force) { EnsureBuilt(); return RefreshCoreAsync(s, force); }
    public virtual bool FocusSearchBox() => false;
    public void OnHostMetricsChanged(double w, double h, bool forceRelayout = false) {
        EnsureBuilt();
        if (w > 0) { LastViewportWidth = w; DispatchWidth(w, forceRelayout); }
        if (h > 0) { LastViewportHeight = h; OnViewportHeightChanged(h); }
    }
    protected void SyncWidthIfChanged() {
        if (ActualWidth > 0 && Abs(ActualWidth - LastViewportWidth) > 0.5) {
            LastViewportWidth = ActualWidth; DispatchWidth(ActualWidth, false);
        }
    }
    protected void EnsureBuilt() {
        if (Initialized) return;
        (Ctrl, Shell, Initialized) = (Ctrl ?? App.CurrentApp.Controller, Shell ?? App.CurrentApp.MainShell!, true);
        var (w, h) = Shell.CurrentContentViewportMetrics;
        (LastViewportHeight, LastViewportWidth) = (h > 0 ? h : LastViewportHeight, ActualWidth > 0 ? ActualWidth : (w > 0 ? w : 780));
        BuildView(); DispatchWidth(LastViewportWidth, true);
        OnViewportHeightChanged(LastViewportHeight); OnViewReady();
    }
    protected async Task<bool> WaitEntranceSettleAsync(int seq, bool skip = false) {
        if (!skip && !App.CurrentApp.IsUiSelfTestMode && UiKit.AreAnimationsEnabled()
            && UiKit.EntranceSettleWindowMs - (Environment.TickCount64 - Max(EnteredTick, SubTransitionTick)) is > 0 and var rem)
            await Task.Delay((int)rem);
        return seq == RefreshSeq && IsPageActive;
    }
    protected void DetachHostScroll() {
        if (_hookedHostScroll is not { } sv) return;
        sv.ViewChanged -= OnHostScrollChanged; _hookedHostScroll = null;
    }
    private void OnHostScrollChanged(object? s, ScrollViewerViewChangedEventArgs e) {
        if (IsPageActive && s is ScrollViewer sv) OnHostScrolled(sv);
    }
    protected abstract void BuildView();
    protected virtual void OnViewReady() { }
    protected virtual void OnResponsiveWidthChanged(double width, bool force) { }
    protected virtual void OnViewportHeightChanged(double height) { }
    protected virtual void OnPageEntered(NavigationEventArgs e, bool wasInitialized) { }
    protected virtual void OnPageLeft() { }
    protected virtual void OnHostScrolled(ScrollViewer sv) { }
    protected virtual Task RefreshCoreAsync(CoreRuntimeStatus? preloadedStatus, bool forceImmediate) => Task.CompletedTask;
}

public abstract partial class LivePollingPageBase : ShellPageBase {
    protected DispatcherQueueTimer? PollTimer;
    protected Grid KpiGrid = null!;
    protected TextBlock[] KpiLabels = null!, KpiValues = null!;
    protected AutoSuggestBox SearchBox = null!;
    protected readonly AppBarToggleButton PauseCmd = new() { Icon = new SymbolIcon(Symbol.Pause), AccessKey = "U" };
    protected readonly AppBarButton ResetCmd = UiKit.MakeAppBarBtn(new SymbolIcon(Symbol.ClearSelection), "C", vis: false);
    protected bool SuppressFilterEvents, HasInitialRender;
    protected abstract TimeSpan BasePollInterval { get; }
    protected LivePollingPageBase() => Unloaded += (_, _) => SetPollingActive(false);
    public override bool FocusSearchBox() => Initialized && SearchBox.Focus(FocusState.Keyboard);
    protected override void OnViewReady() {
        var lang = Lang;
        ApplyStaticLabels(lang); RenderInitialStateSync(lang);
    }
    protected void SyncPauseCommandLabel(bool en) =>
        PauseCmd.Label = PauseCmd.IsChecked == true ? (en ? "Paused" : "已暂停") : (en ? "Pause" : "暂停");
    protected void AdjustPollInterval(double s) {
        if (PollTimer != null) PollTimer.Interval = TimeSpan.FromSeconds(App.CurrentApp.IsLowPowerState ? s * 2.0 : s);
    }
    public void SetPollingActive(bool active, bool clearCache = false) {
        if (!Initialized || PollTimer == null) return;
        if (active) {
            PauseCmd.IsChecked = false;
            if (Ctrl.Core.IsRunning && !Shell.IsHiddenInTray) PollTimer.Start();
            else PollTimer.Stop();
            return;
        }
        RefreshSeq++; PollTimer.Stop();
        OnPollingStopped(clearCache);
    }
    protected void InitPollingScaffolding(string ph, double searchW, Action onFilter, Action onReset,
        UIElement[]? customKpi = null, double kpiSize = 16, bool kpiSemi = true, string kpiInit = "0") {
        (PollTimer = DispatcherQueue.GetForCurrentThread().CreateTimer()).Interval = BasePollInterval;
        PollTimer.Tick += async (_, _) => {
            if (!IsPageActive || PauseCmd.IsChecked == true || App.CurrentApp.IsDisplayOff) return;
            try { await RefreshLiveAsync(false); } catch { }
        };
        (KpiGrid, KpiLabels, KpiValues, var applyKpiW) = UiKit.CreateKpiStrip(4, 620, customKpi, kpiSize, kpiSemi, kpiInit);
        OnWidth(applyKpiW); SearchBox = UiKit.CreateSearchBox(ph, searchW);
        SearchBox.TextChanged += (_, _) => { if (!SuppressFilterEvents) onFilter(); };
        SearchBox.QuerySubmitted += (_, _) => { if (!SuppressFilterEvents) onFilter(); };
        PauseCmd.Click += async (_, _) => {
            ApplyStaticLabels(Lang);
            if (PauseCmd.IsChecked != true) await RunSafe(() => RefreshLiveAsync(true));
        };
        ResetCmd.Click += (_, _) => {
            SuppressFilterEvents = true;
            try { SearchBox.Text = ""; onReset(); } finally { SuppressFilterEvents = false; }
            onFilter();
        };
    }
    protected async Task RefreshLiveAsync(bool forceLive) {
        if (!Initialized || !IsPageActive) return;
        var seq = ++RefreshSeq;
        if (!await WaitEntranceSettleAsync(seq, skip: forceLive || !HasInitialRender)) return;
        var lang = Lang; ApplyStaticLabels(lang);
        if (!Ctrl.Core.IsRunning) { PollTimer?.Stop(); ApplyStoppedState(lang == "en"); return; }
        if (PollTimer != null && !PollTimer.IsRunning && !Shell.IsHiddenInTray && PauseCmd.IsChecked != true) PollTimer.Start();
        if (PauseCmd.IsChecked == true && !forceLive) { ReapplyCachedSnapshot(lang == "en"); return; }
        await FetchAndApplyLiveAsync(seq, lang == "en");
    }
    protected override void OnPageEntered(NavigationEventArgs e, bool wasInit) {
        if (!HasInitialRender) RenderInitialStateSync(Lang); SetPollingActive(!Shell.IsHiddenInTray);
    }
    protected override void OnPageLeft() { HasInitialRender = false; SetPollingActive(false); }
    protected override Task RefreshCoreAsync(CoreRuntimeStatus? s, bool f) => RefreshLiveAsync(f);
    protected abstract void ApplyStaticLabels(string lang);
    protected abstract void ApplyStoppedState(bool en);
    protected abstract void ReapplyCachedSnapshot(bool en);
    protected abstract void RenderInitialStateSync(string lang);
    protected abstract Task FetchAndApplyLiveAsync(int seq, bool en);
    protected abstract void OnPollingStopped(bool clearCache);
}
