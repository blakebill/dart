using System.Diagnostics;
using System.Runtime;
using Dart.App.Dialogs;
using Dart.App.Services;
using Dart.Core.Models;
using Dart.Core.Runtime;
using Dart.Core.Services;
using Dart.Core.SystemIntegration;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.Windows.System.Power;
using static Dart.App.Services.VelopackLifecycle;

namespace Dart.App;

public partial class App : Application {
    private static long _lastCompactedManagedBytes;
    private readonly bool _cliHidden, _uiSelfTestMode;
    private readonly EventWaitHandle? _showWindowEvent;
    private readonly string? _initialTab, _uiSelfTestReportPath;
    private readonly Lock _unhandledLock = new(), _powerLock = new();
    private readonly List<string> _recordedUnhandledExceptions = [];
    private readonly Queue<long> _xamlExceptionTicks = new();
    private DispatcherQueue? _dispatcher;
    private SystemTrayIcon? _tray;
    private MainWindow? _mainWindow;
    private DispatcherQueueTimer? _deepSleepTimer;
    private PeriodicTimer? _deepSleepMaintTimer;
    private long _deepSleepLoopGen;
    private RegisteredWaitHandle? _crossElevationWaitRegistration;
    private int _backgroundReclaimPending, _isQuitting;
    private bool _powerSubscribed;
    private volatile bool _isDisplayOff, _isLowPowerState;

    public static App CurrentApp => (App)Current;
    public MainWindow? MainShell => _mainWindow;
    public DartController Controller { get; }
    public bool IsDisplayOff => _isDisplayOff;
    public bool IsLowPowerState => _isLowPowerState;
    internal bool IsUiSelfTestMode => _uiSelfTestMode;
    internal int SelfTestExitCode { get; private set; } = 1;
    public event Action? PowerStateChanged;
    private bool IsQuitting => Volatile.Read(ref _isQuitting) != 0;
    private bool IsHiddenOrSleeping => Controller.IsBackgroundDeepSleep || _mainWindow is { IsHiddenInTray: true };
    public void RegisterActiveMainWindow(MainWindow window) => _mainWindow = window;
    public void SyncTrayTheme(bool isDark) => _tray?.ApplyTheme(isDark);
    internal List<string> SnapshotUnhandledExceptions() { lock (_unhandledLock) return [.. _recordedUnhandledExceptions]; }

    private void RecordUnhandled(string source, string detail, bool writeLog = false) {
        lock (_unhandledLock) if (_recordedUnhandledExceptions.Count < 32) _recordedUnhandledExceptions.Add($"[{source}] {detail}");
        if (writeLog) TryIgnore(() => File.AppendAllText(
            Path.Combine(Controller.Store.RootDirectory, "ui-crash.log"), $"[{DateTimeOffset.Now:O}] [{source}] {detail}\n"));
    }

    private static bool HasFatalGraphicsOrWinUiError(Exception? ex) {
        for (var cur = ex; cur != null; cur = cur.InnerException)
            if (unchecked((uint)cur.HResult) is 0x887A0005u or 0x887A0006u or 0x887A0007u or 0x80000013u) return true;
        return false;
    }

    public App(bool cliHidden, EventWaitHandle? showWindowEvent, string? customDataDir = null,
        string? initialTab = null, bool uiSelfTestMode = false, string? uiSelfTestReportPath = null) {
        (_cliHidden, _showWindowEvent, _initialTab, _uiSelfTestMode, _uiSelfTestReportPath) =
            (cliHidden, showWindowEvent, initialTab, uiSelfTestMode, uiSelfTestReportPath);
        _dispatcher = DispatcherQueue.GetForCurrentThread();
        Controller = new DartController(customDataDir);
        InitializeComponent();
        UnhandledException += (_, e) => {
            var ex = e.Exception;
            var hrHex = $"0x{unchecked((uint)(ex?.HResult ?? 0)):X8}";
            var detail = ex != null ? $"HRESULT={hrHex} {ex}" : $"HRESULT={hrHex} {e.Message}";
            RecordUnhandled("Xaml", detail, writeLog: true);
            Debug.WriteLine($"[Dart UI Exception] {detail}"); Console.Error.WriteLine($"[Dart UI Exception] {detail}");
            Controller.Core.AppendGuiLog($"Unhandled UI exception ({hrHex}): {e.Message}");
            bool isStorm;
            var now = Environment.TickCount64;
            lock (_unhandledLock) {
                _xamlExceptionTicks.Enqueue(now);
                while (_xamlExceptionTicks.Count > 0 && now - _xamlExceptionTicks.Peek() > 10_000)
                    _xamlExceptionTicks.Dequeue();
                isStorm = _xamlExceptionTicks.Count >= 5;
            }
            var fatalHr = HasFatalGraphicsOrWinUiError(ex);
            if ((fatalHr || isStorm) && !_uiSelfTestMode) {
                var reason = fatalHr ? $"fatal WinUI/DXGI error ({hrHex})" : "unhandled UI exception storm (>=5 in 10s)";
                RecordUnhandled("XamlFatal", $"Terminating due to {reason}", writeLog: true);
                Controller.Core.AppendGuiLog($"Fatal UI failure ({reason}); ending session cleanly.");
                Controller.EmergencySessionEnd(isCrash: false);
                e.Handled = false;
                return;
            }
            e.Handled = true;
        };
        AppDomain.CurrentDomain.UnhandledException += (_, e) => {
            if (e.ExceptionObject is Exception ex) RecordUnhandled("AppDomain", ex.ToString(), writeLog: true);
            Controller.EmergencySessionEnd();
        };
        AppDomain.CurrentDomain.ProcessExit += (_, _) => { if (!IsQuitting) Controller.EmergencySessionEnd(isCrash: false); };
        TaskScheduler.UnobservedTaskException += (_, e) => {
            var baseEx = e.Exception.GetBaseException(); RecordUnhandled("TaskScheduler", baseEx.ToString());
            Controller.Core.AppendGuiLog($"Unobserved background task error: {baseEx.Message}"); e.SetObserved();
        };
    }

    private void RunOnUiThread(Action action, bool fallbackDirect = false) {
        if (_dispatcher == null) { if (fallbackDirect) action(); return; }
        if (_dispatcher.HasThreadAccess) action(); else _dispatcher.TryEnqueue(() => action());
    }
    private void DisposeTray() { _tray?.Dispose(); _tray = null; }
    private void EnterControllerDeepSleepCore(bool trimUwpCache) {
        Controller.SetBackgroundDeepSleep(true); _tray?.SetDeepSleepMode(true);
        Controller.Store.TrimMemoryCache(); if (trimUwpCache) Controller.Uwp.TrimCache();
        Controller.Connections.TrimForBackground(); StartDeepSleepMaintenanceLoop();
    }

    protected override async void OnLaunched(LaunchActivatedEventArgs args) {
        _dispatcher = DispatcherQueue.GetForCurrentThread();
        if (_uiSelfTestMode) {
            try {
                ShowMainWindowCore("dashboard");
                SelfTestExitCode = await UiSelfTestRunner.RunAsync(this, _mainWindow!, _uiSelfTestReportPath);
            } catch (Exception ex) { RecordUnhandled("SelfTestRunner", ex.ToString()); SelfTestExitCode = 1; } finally { await QuitApplicationAsync(); }
            return;
        }
        AppNotificationService.SetActivationHandler(tab =>
            ShowMainWindow(string.Equals(tab, AppConstants.ShortName, StringComparison.OrdinalIgnoreCase) ? null : tab));
        Controller.ToastRequested += OnControllerToastForBackgroundNotification;
        Controller.BackgroundSweepCompleted += OnBackgroundSweepCompleted;
        Controller.BackgroundMemoryReclaimRequested += OnBackgroundMemoryReclaimRequested;
        SetPowerManagerSubscriptions(true);
        if (_showWindowEvent != null)
            _crossElevationWaitRegistration = ThreadPool.RegisterWaitForSingleObject(_showWindowEvent,
                (_, timedOut) => { if (!timedOut && !IsQuitting) ShowMainWindow(); }, null, Timeout.Infinite, false);
        string? earlyTab = null;
        var startedHidden = _cliHidden && !Program.TryConsumePendingActivation(out earlyTab);
        if (!startedHidden) ShowMainWindowCore(earlyTab ?? _initialTab);
        _tray = new SystemTrayIcon(Controller, _dispatcher, tab => ShowMainWindow(tab), async () => {
            ShowMainWindow(); if (_mainWindow != null) await _mainWindow.ToggleCoreWithUiAsync();
        }, QuitApplicationAsync);
        _tray.Initialize();
        if (startedHidden && _mainWindow == null && !IsQuitting) {
            Controller.SetBackgroundDeepSleep(true);
            _tray.SetDeepSleepMode(true);
        }
        try { await Controller.InitializeOnStartupAsync(); } catch (Exception ex) {
            Controller.Core.AppendGuiLog($"Startup initialization error: {ex.Message}");
            Controller.RecordStartupIssue(StartupIssueKind.InitializationFailed, ex.Message);
        }
        if (!Controller.IsCustomDataDirectory)
            _ = Task.Run(() => TryIgnore(() => {
                CliEnvironmentService.TryPromotePendingCliBinary();
                CliEnvironmentService.SyncCliBinaryToStablePath();
            }));
        _tray?.RefreshStatus();
        if (startedHidden && _mainWindow == null && !IsQuitting) {
            EnterControllerDeepSleepCore(true);
            _ = Task.Run(() => CompactMemoryFootprint(true));
            ScheduleDebouncedBackgroundCompaction(3000, trimStore: true);
        }
    }

    public void ShowMainWindow(string? requestedTab = null) => RunOnUiThread(() => ShowMainWindowCore(requestedTab));
    private void ShowMainWindowCore(string? requestedTab = null) {
        if (IsQuitting) return;
        CancelDeepSleep();
        Controller.SetBackgroundDeepSleep(false); _tray?.SetDeepSleepMode(false);
        if (_mainWindow == null) (_mainWindow = new(Controller, OnMainWindowCloseRequested, requestedTab ?? _initialTab)).ActivateInitial();
        else _mainWindow.RestoreAndActivate(requestedTab);
    }
    private void OnControllerToastForBackgroundNotification(string message, bool isError) {
        if (IsQuitting || _mainWindow is { IsHiddenInTray: false }) return;
        var s = Controller.Store.GetSettings();
        var isEn = string.Equals(s.Language, "en", StringComparison.OrdinalIgnoreCase);
        var title = isError ? (isEn ? "Dart Network Alert" : "Dart 运行异常提醒") : AppConstants.AppName;
        var targetTab = isError ? "logs" : "dashboard";
        BackgroundNotificationRouter.TryDeliver(
            s.Notifications, title, message, isError, targetTab,
            AppNotificationService.TryShowNotification,
            _tray != null ? _tray.ShowBalloonNotification : null);
    }
    private void SetPowerManagerSubscriptions(bool sub) {
        if (sub == _powerSubscribed) return;
        try {
            if (sub) {
                PowerManager.DisplayStatusChanged += OnPowerChanged; PowerManager.EnergySaverStatusChanged += OnPowerChanged;
                PowerManager.BatteryStatusChanged += OnPowerChanged; PowerManager.PowerSupplyStatusChanged += OnPowerChanged;
                PowerManager.RemainingChargePercentChanged += OnPowerChanged;
                _powerSubscribed = true; EvaluatePowerWorkloads();
            } else {
                PowerManager.DisplayStatusChanged -= OnPowerChanged; PowerManager.EnergySaverStatusChanged -= OnPowerChanged;
                PowerManager.BatteryStatusChanged -= OnPowerChanged; PowerManager.PowerSupplyStatusChanged -= OnPowerChanged;
                PowerManager.RemainingChargePercentChanged -= OnPowerChanged; _powerSubscribed = false;
            }
        } catch { _powerSubscribed = false; }
    }
    private void OnMainWindowCloseRequested() {
        _mainWindow?.HideToTray(); if (IsQuitting) return;
        _ = Task.Run(() => CompactMemoryFootprint(true));
        CancelDeepSleep(); if (_dispatcher == null) return;
        _deepSleepTimer = _dispatcher.CreateTimer();
        (_deepSleepTimer.Interval, _deepSleepTimer.IsRepeating) = (TimeSpan.FromSeconds(20), false);
        _deepSleepTimer.Tick += (_, _) => {
            if (_mainWindow is not { IsHiddenInTray: true } win || IsQuitting || AppDialogs.IsDialogOpen) return;
            win.EnterDeepSleep(); EnterControllerDeepSleepCore(true);
            _ = Task.Run(() => CompactMemoryFootprint(true));
        };
        _deepSleepTimer.Start();
    }
    private void OnBackgroundSweepCompleted() {
        if (!IsQuitting && Controller.IsBackgroundDeepSleep)
            ScheduleDebouncedBackgroundCompaction(1500, trimStore: true);
    }
    private void OnBackgroundMemoryReclaimRequested() => ScheduleDebouncedBackgroundCompaction(1500);
    private void CancelDeepSleep() {
        StopDeepSleepMaintenanceLoop();
        _deepSleepTimer?.Stop(); _deepSleepTimer = null;
    }
    private void OnPowerChanged(object? sender, object e) => EvaluatePowerWorkloads();

    private void ScheduleDebouncedBackgroundCompaction(int delayMs, bool trimStore = false) {
        if (IsQuitting || Interlocked.CompareExchange(ref _backgroundReclaimPending, 1, 0) != 0) return;
        _ = Task.Run(async () => {
            try {
                if (delayMs > 0) await Task.Delay(delayMs).ConfigureAwait(false);
                if (!IsQuitting && IsHiddenOrSleeping) {
                    if (trimStore) Controller.Store.TrimMemoryCache();
                    CompactMemoryFootprint(emptyWorkingSet: true);
                }
            } catch { } finally { Volatile.Write(ref _backgroundReclaimPending, 0); }
        });
    }
    private async Task<bool> WaitDeepSleepStageAsync(TimeSpan delay, long gen) {
        if (IsQuitting || Volatile.Read(ref _deepSleepLoopGen) != gen) return false;
        using var t = new PeriodicTimer(delay);
        Volatile.Write(ref _deepSleepMaintTimer, t);
        if (IsQuitting || Volatile.Read(ref _deepSleepLoopGen) != gen) {
            Interlocked.CompareExchange(ref _deepSleepMaintTimer, null, t);
            return false;
        }
        try {
            return await t.WaitForNextTickAsync().ConfigureAwait(false)
                && !IsQuitting && Volatile.Read(ref _deepSleepLoopGen) == gen;
        } finally { Interlocked.CompareExchange(ref _deepSleepMaintTimer, null, t); }
    }
    private void StartDeepSleepMaintenanceLoop() {
        StopDeepSleepMaintenanceLoop(); if (IsQuitting) return;
        var gen = Interlocked.Increment(ref _deepSleepLoopGen);
        _ = Task.Run(async () => {
            try {
                if (!await WaitDeepSleepStageAsync(TimeSpan.FromSeconds(18), gen).ConfigureAwait(false)) return;
                if (Controller.IsBackgroundDeepSleep && Environment.WorkingSet > 14L * 1024 * 1024) {
                    Controller.Store.TrimMemoryCache();
                    CompactMemoryFootprint(emptyWorkingSet: true);
                }
                if (!await WaitDeepSleepStageAsync(TimeSpan.FromSeconds(52), gen).ConfigureAwait(false)) return;
                if (Controller.IsBackgroundDeepSleep) {
                    Controller.Store.TrimMemoryCache();
                    CompactMemoryFootprint(emptyWorkingSet: true);
                }
                using var timer = new PeriodicTimer(TimeSpan.FromMinutes(2));
                Volatile.Write(ref _deepSleepMaintTimer, timer);
                if (IsQuitting || Volatile.Read(ref _deepSleepLoopGen) != gen) return;
                try {
                    while (await timer.WaitForNextTickAsync().ConfigureAwait(false)) {
                        if (IsQuitting || Volatile.Read(ref _deepSleepLoopGen) != gen || !Controller.IsBackgroundDeepSleep) break;
                        if (Environment.WorkingSet <= 16L * 1024 * 1024) continue;
                        if (GC.GetTotalMemory(false) - Volatile.Read(ref _lastCompactedManagedBytes) >= 2L * 1024 * 1024)
                            CompactMemoryFootprint(emptyWorkingSet: true);
                        else TryIgnore(() => Win32Native.SetProcessWorkingSetSize(Win32Native.GetCurrentProcess(), -1, -1));
                    }
                } finally { Interlocked.CompareExchange(ref _deepSleepMaintTimer, null, timer); }
            } catch { }
        });
    }
    private void StopDeepSleepMaintenanceLoop() {
        Interlocked.Increment(ref _deepSleepLoopGen);
        if (Interlocked.Exchange(ref _deepSleepMaintTimer, null) is { } old) TryIgnore(old.Dispose);
    }
    public static void CompactMemoryFootprint(bool emptyWorkingSet) => TryIgnore(() => {
        GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        if (Current is not App app || app._dispatcher == null || !app._dispatcher.HasThreadAccess) {
            GC.WaitForPendingFinalizers();
            GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        }
        Volatile.Write(ref _lastCompactedManagedBytes, GC.GetTotalMemory(false));
        if (emptyWorkingSet) Win32Native.SetProcessWorkingSetSize(Win32Native.GetCurrentProcess(), -1, -1);
    });
    public void ReevaluateDisplayState(bool sessionActive = false) => EvaluatePowerWorkloads(sessionActive);
    private void EvaluatePowerWorkloads(bool sessionActive = false) => TryIgnore(() => {
        bool displayOff = false, lowPower = false;
        TryIgnore(() => {
            displayOff = PowerManager.DisplayStatus == DisplayStatus.Off;
            lowPower = PowerManager.EnergySaverStatus == EnergySaverStatus.On
                || (PowerManager.PowerSourceKind == PowerSourceKind.DC
                    && PowerManager.BatteryStatus == BatteryStatus.Discharging
                    && PowerManager.RemainingChargePercent < 25);
        });
        var win = _mainWindow;
        var isRemote = Win32Native.GetSystemMetrics(Win32Native.SM_REMOTESESSION) != 0;
        var connected = win == null ? sessionActive : !win.IsSessionDisconnectedOrLocked;
        var windowVisible = win is { IsHiddenInTray: false };
        if (displayOff && windowVisible && connected && (sessionActive || isRemote || win!.IsWindowActivated))
            displayOff = false;
        bool changed, compactNow;
        lock (_powerLock) {
            var wasOff = _isDisplayOff;
            Controller.SetPowerSavingState(displayOff, lowPower);
            changed = displayOff != _isDisplayOff || lowPower != _isLowPowerState;
            if (changed) (_isDisplayOff, _isLowPowerState) = (displayOff, lowPower);
            compactNow = displayOff && !wasOff && !IsQuitting && IsHiddenOrSleeping;
        }
        if (changed) _dispatcher?.TryEnqueue(() => PowerStateChanged?.Invoke());
        if (compactNow) ScheduleDebouncedBackgroundCompaction(2500);
    });
    private async Task<bool> TryBeginShutdownAsync(string logPrefix, bool disposeTrayEarly) {
        if (Interlocked.Exchange(ref _isQuitting, 1) != 0) return false;
        RunOnUiThread(() => {
            AppDialogs.DismissActiveDialog(); ShellFileDialogCom.DismissActiveDialog();
            if (disposeTrayEarly) DisposeTray();
        }, fallbackDirect: true);
        CleanupNonUiServicesBeforeExit();
        try { await Controller.ShutdownAsync(); } catch (Exception ex) { Controller.Core.AppendGuiLog($"{logPrefix}: {ex.Message}"); }
        return true;
    }
    public async Task QuitApplicationAsync() { if (await TryBeginShutdownAsync("Shutdown error", true)) CloseShellAndExit(); }
    public Task<bool> PrepareForUpdateExitAsync() => TryBeginShutdownAsync("Pre-update shutdown warning", false);
    public void FinishExitAfterUpdatePrepared() => CloseShellAndExit();
    public void ExitAfterControllerShutdown() {
        if (Interlocked.Exchange(ref _isQuitting, 1) != 0) return;
        CleanupNonUiServicesBeforeExit(); CloseShellAndExit();
    }
    private void CleanupNonUiServicesBeforeExit() {
        TryIgnore(() => _crossElevationWaitRegistration?.Unregister(null)); _crossElevationWaitRegistration = null;
        SetPowerManagerSubscriptions(false); StopDeepSleepMaintenanceLoop();
        Controller.ToastRequested -= OnControllerToastForBackgroundNotification;
        Controller.BackgroundSweepCompleted -= OnBackgroundSweepCompleted;
        Controller.BackgroundMemoryReclaimRequested -= OnBackgroundMemoryReclaimRequested;
    }
    private void CloseShellAndExit() => RunOnUiThread(() => {
        CancelDeepSleep(); if (!_uiSelfTestMode) AppNotificationService.Unregister();
        DisposeTray(); _mainWindow?.DestroyForShutdown();
        _mainWindow = null; Exit();
    }, fallbackDirect: true);
}
