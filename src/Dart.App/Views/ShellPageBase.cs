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
    protected void OnClickSafe(ButtonBase btn, Func<Task> action, bool disableSelf = true,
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
        Unloaded += (_, _) => { DetachHostScroll(); OnPageUnloaded(); };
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
    protected virtual void OnPageUnloaded() { }
    protected virtual void OnHostScrolled(ScrollViewer sv) { }
    protected virtual Task RefreshCoreAsync(CoreRuntimeStatus? preloadedStatus, bool forceImmediate) => Task.CompletedTask;
}

public abstract partial class LivePollingPageBase : ShellPageBase {
    private readonly LivePollingStateTracker _pollState = new();
    private readonly Button _pollRetryBtn = UiKit.MakeBtn(fontSize: 12);
    private TimeSpan _desiredPollInterval;
    protected DispatcherQueueTimer? PollTimer;
    protected SearchInputDebouncer? SearchDebouncer;
    protected Grid KpiGrid = null!;
    protected TextBlock[] KpiLabels = null!, KpiValues = null!;
    protected AutoSuggestBox SearchBox = null!;
    protected readonly InfoBar PollErrorBar = UiKit.MakeInfoBar(InfoBarSeverity.Warning);
    protected readonly AppBarToggleButton PauseCmd = new() { Icon = new SymbolIcon(Symbol.Pause), AccessKey = "U" };
    protected readonly AppBarButton ResetCmd = UiKit.MakeAppBarBtn(new SymbolIcon(Symbol.ClearSelection), "C", vis: false);
    protected bool SuppressFilterEvents, HasInitialRender;
    protected bool HasPollingError => _pollState.HasFailure;
    protected int ConsecutivePollFailures => _pollState.ConsecutiveFailures;
    protected string? LastPollErrorMessage => _pollState.LastErrorMessage;
    protected DateTimeOffset? LastPollSuccessUtc => _pollState.LastSuccessUtc;
    protected abstract TimeSpan BasePollInterval { get; }
    protected abstract bool HasCachedSnapshot { get; }
    protected override void OnPageUnloaded() { SearchDebouncer?.Cancel(); SetPollingActive(false); }
    public override bool FocusSearchBox() => Initialized && SearchBox.Focus(FocusState.Keyboard);
    protected override void OnViewReady() {
        var lang = Lang;
        ApplyStaticLabels(lang); RenderInitialStateSync(lang);
    }
    protected void SyncPauseCommandLabel(bool en) =>
        PauseCmd.Label = PauseCmd.IsChecked == true ? (en ? "Paused" : "已暂停") : (en ? "Pause" : "暂停");
    private void ApplyPollInterval() {
        if (PollTimer == null) return;
        var baseIv = _desiredPollInterval > TimeSpan.Zero ? _desiredPollInterval : BasePollInterval;
        PollTimer.Interval = _pollState.ComputePollInterval(baseIv, App.CurrentApp.IsLowPowerState);
    }
    protected void AdjustPollInterval(double s) {
        _desiredPollInterval = TimeSpan.FromSeconds(s);
        ApplyPollInterval();
    }
    private void HidePollErrorBar() {
        PollErrorBar.IsOpen = false;
        PollErrorBar.Visibility = Visibility.Collapsed;
    }
    protected void ClearPollingError(bool clearLastSuccess = false) {
        _pollState.ClearFailure(clearLastSuccess);
        _desiredPollInterval = BasePollInterval;
        HidePollErrorBar();
    }
    private void TriggerManualRetry() => _ = TriggerManualRetryAsync();
    private async Task TriggerManualRetryAsync() {
        _pollRetryBtn.IsEnabled = false;
        try { await RefreshLiveAsync(true); } catch { } finally { _pollRetryBtn.IsEnabled = true; }
    }
    protected void SyncPollingErrorUi(bool en) {
        if (!_pollState.HasFailure || !Ctrl.Core.IsRunning) { HidePollErrorBar(); return; }
        var hasCached = HasCachedSnapshot;
        var copy = _pollState.FormatBanner(en, hasCached);
        _pollRetryBtn.Content = copy.RetryLabel;
        UiKit.SetA11y(_pollRetryBtn, copy.RetryLabel);
        if (!hasCached && RenderEmptyPollError(en, _pollState.FormatErrorDetail(en), copy.RetryLabel, TriggerManualRetry)) {
            HidePollErrorBar();
            return;
        }
        PollErrorBar.Severity = hasCached ? InfoBarSeverity.Warning : InfoBarSeverity.Error;
        PollErrorBar.Title = copy.Title;
        PollErrorBar.Message = copy.Message;
        PollErrorBar.IsOpen = true;
        PollErrorBar.Visibility = Visibility.Visible;
    }
    public void SetPollingActive(bool active, bool clearCache = false) {
        if (!Initialized || PollTimer == null) return;
        if (active) {
            PauseCmd.IsChecked = false;
            ApplyPollInterval();
            if (Ctrl.Core.IsRunning && !Shell.IsHiddenInTray) PollTimer.Start();
            else PollTimer.Stop();
            return;
        }
        RefreshSeq++; PollTimer.Stop();
        SearchDebouncer?.Cancel();
        ClearPollingError(clearCache);
        ApplyPollInterval();
        OnPollingStopped(clearCache);
    }
    protected void InitPollingScaffolding(string ph, double searchW, Action onFilter, Action onReset,
        UIElement[]? customKpi = null, double kpiSize = 16, bool kpiSemi = true, string kpiInit = "0") {
        _desiredPollInterval = BasePollInterval;
        (PollTimer = DispatcherQueue.GetForCurrentThread().CreateTimer()).Interval = BasePollInterval;
        PollTimer.Tick += async (_, _) => {
            if (!IsPageActive || PauseCmd.IsChecked == true || App.CurrentApp.IsDisplayOff) return;
            try { await RefreshLiveAsync(false); } catch { }
        };
        PollErrorBar.ActionButton = _pollRetryBtn;
        _pollRetryBtn.Click += async (_, _) => await TriggerManualRetryAsync();
        OnLoc((_, en) => { if (_pollState.HasFailure) SyncPollingErrorUi(en); });
        (KpiGrid, KpiLabels, KpiValues, var applyKpiW) = UiKit.CreateKpiStrip(4, 620, customKpi, kpiSize, kpiSemi, kpiInit);
        OnWidth(applyKpiW); SearchBox = UiKit.CreateSearchBox(ph, searchW);
        SearchDebouncer = new(DispatcherQueue.GetForCurrentThread(), () => {
            if (!SuppressFilterEvents && Initialized && IsPageActive) onFilter();
        });
        SearchBox.TextChanged += (s, a) => { if (!SuppressFilterEvents) SearchDebouncer.HandleTextChanged(s, a); };
        SearchBox.QuerySubmitted += (_, _) => { if (!SuppressFilterEvents) SearchDebouncer.FlushNow(); };
        PauseCmd.Click += async (_, _) => {
            ApplyStaticLabels(Lang);
            if (PauseCmd.IsChecked != true) await RunSafe(() => RefreshLiveAsync(true));
        };
        ResetCmd.Click += (_, _) => {
            SearchDebouncer.Cancel();
            SuppressFilterEvents = true;
            try { SearchBox.Text = ""; onReset(); } finally { SuppressFilterEvents = false; }
            SearchDebouncer.FlushNow();
        };
    }
    protected async Task RefreshLiveAsync(bool forceLive) {
        if (!Initialized || !IsPageActive) return;
        var seq = ++RefreshSeq;
        if (!await WaitEntranceSettleAsync(seq, skip: forceLive || !HasInitialRender)) return;
        var lang = Lang; var en = lang == "en"; ApplyStaticLabels(lang);
        if (!Ctrl.Core.IsRunning) { PollTimer?.Stop(); ClearPollingError(clearLastSuccess: true); ApplyStoppedState(en); return; }
        if (PollTimer != null && !PollTimer.IsRunning && !Shell.IsHiddenInTray && PauseCmd.IsChecked != true) PollTimer.Start();
        if (PauseCmd.IsChecked == true && !forceLive) {
            ReapplyCachedSnapshot(en);
            if (_pollState.HasFailure) SyncPollingErrorUi(en);
            return;
        }
        _desiredPollInterval = BasePollInterval;
        try {
            await FetchAndApplyLiveAsync(seq, en);
        } catch (Exception ex) {
            if (seq != RefreshSeq || !IsPageActive) return;
            if (!Ctrl.Core.IsRunning) { PollTimer?.Stop(); ClearPollingError(clearLastSuccess: true); ApplyStoppedState(en); return; }
            _pollState.RecordFailure(ex);
            ApplyPollInterval();
            SyncPollingErrorUi(en);
            return;
        }
        if (seq != RefreshSeq || !IsPageActive) return;
        _pollState.RecordSuccess(DateTimeOffset.UtcNow);
        ApplyPollInterval();
        HidePollErrorBar();
    }
    protected override void OnPageEntered(NavigationEventArgs e, bool wasInit) {
        if (!HasInitialRender) RenderInitialStateSync(Lang); SetPollingActive(!Shell.IsHiddenInTray);
    }
    protected override void OnPageLeft() { SearchDebouncer?.Cancel(); HasInitialRender = false; SetPollingActive(false); }
    protected override Task RefreshCoreAsync(CoreRuntimeStatus? s, bool f) => RefreshLiveAsync(f);
    protected virtual bool RenderEmptyPollError(bool en, string errorMessage, string retryLabel, Action onRetry) => false;
    protected abstract void ApplyStaticLabels(string lang);
    protected abstract void ApplyStoppedState(bool en);
    protected abstract void ReapplyCachedSnapshot(bool en);
    protected abstract void RenderInitialStateSync(string lang);
    protected abstract Task FetchAndApplyLiveAsync(int seq, bool en);
    protected abstract void OnPollingStopped(bool clearCache);
}
