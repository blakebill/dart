using System.Diagnostics;
using System.Runtime;
using Dart.App.Services;
using Dart.Core.Models;
using Dart.Core.Runtime;
using Dart.Core.SystemIntegration;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.Windows.System.Power;

namespace Dart.App;

public partial class App : Application
{
    private readonly bool _cliHidden;
    private readonly EventWaitHandle? _showWindowEvent;
    private readonly string? _initialTab;
    private DispatcherQueue? _dispatcher;
    private SystemTrayIcon? _tray;
    private MainWindow? _mainWindow;
    private DispatcherQueueTimer? _deepSleepTimer;
    private RegisteredWaitHandle? _crossElevationWaitRegistration;
    private bool _powerSubscribed;
    private int _isQuitting;
    private volatile bool _isDisplayOff;
    private volatile bool _isLowPowerState;

    public static App CurrentApp => (App)Current;
    public MainWindow? MainShell => _mainWindow;

    public void RegisterActiveMainWindow(MainWindow window) => _mainWindow = window;

    public DartController Controller { get; }

    /// <summary>
    /// True when the system display is turned off (PDF "Power management", p. 182).
    /// Foreground graphics & telemetry UI updates pause automatically while off.
    /// </summary>
    public bool IsDisplayOff => _isDisplayOff;

    /// <summary>
    /// True when Energy Saver is active or battery is discharging below 25% (PDF p. 181).
    /// Non-critical UI polling intervals back off automatically.
    /// </summary>
    public bool IsLowPowerState => _isLowPowerState;

    public event Action? PowerStateChanged;

    public App(bool cliHidden, EventWaitHandle? showWindowEvent, string? customDataDir = null, string? initialTab = null)
    {
        _cliHidden = cliHidden;
        _showWindowEvent = showWindowEvent;
        _initialTab = initialTab;
        _dispatcher = DispatcherQueue.GetForCurrentThread();
        Controller = new DartController(customDataDir);
        InitializeComponent();

        UnhandledException += (_, e) =>
        {
            var detail = e.Exception?.ToString() ?? e.Message;
            Debug.WriteLine($"[Dart UI Exception] {detail}");
            Console.Error.WriteLine($"[Dart UI Exception] {detail}");
            Controller.Core.AppendGuiLog($"Unhandled UI exception: {e.Message}");
            try
            {
                File.AppendAllText(Path.Combine(Controller.Store.RootDirectory, "ui-crash.log"),
                    $"[{DateTimeOffset.Now:O}] {detail}\n");
            }
            catch { }
            e.Handled = true;
        };
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            try
            {
                if (e.ExceptionObject is Exception ex)
                {
                    File.AppendAllText(Path.Combine(Controller.Store.RootDirectory, "ui-crash.log"),
                        $"[{DateTimeOffset.Now:O}] [AppDomain] {ex}\n");
                }
            }
            catch { }
            Controller.EmergencySessionEnd();
        };
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            if (Volatile.Read(ref _isQuitting) == 0)
                Controller.EmergencySessionEnd(isCrash: false);
        };
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            Controller.Core.AppendGuiLog($"Unobserved background task error: {e.Exception.GetBaseException().Message}");
            e.SetObserved();
        };
    }

    public void SyncTrayTheme(bool isDark)
    {
        _tray?.ApplyTheme(isDark);
    }

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        _dispatcher = DispatcherQueue.GetForCurrentThread();

        AppNotificationService.SetActivationHandler(tab =>
        {
            var navTab = string.Equals(tab, AppConstants.ShortName, StringComparison.OrdinalIgnoreCase) ? null : tab;
            ShowMainWindow(navTab);
        });

        Controller.ToastRequested += OnControllerToastForBackgroundNotification;

        RegisterPowerManagerCallbacks();
        RegisterZeroPollingActivationWait();

        _tray = new SystemTrayIcon(
            Controller,
            _dispatcher,
            () => ShowMainWindow(),
            async () =>
            {
                ShowMainWindow();
                if (_mainWindow != null)
                    await _mainWindow.ToggleCoreWithUiAsync();
            },
            QuitApplicationAsync);
        _tray.Initialize();

        // Only start hidden when explicitly launched with --hidden (Windows login auto-start with SilentStart enabled).
        // Manual launches or early redirected secondary activations open the main window normally.
        var hasEarlyWakeup = Program.TryConsumePendingActivation(out var earlyTab);
        if (!_cliHidden || hasEarlyWakeup)
            ShowMainWindowCore(earlyTab ?? _initialTab);

        try
        {
            await Controller.InitializeOnStartupAsync();
        }
        catch (Exception ex)
        {
            Controller.Core.AppendGuiLog($"Startup initialization error: {ex.Message}");
        }
        _tray?.RefreshStatus();

        // Gently compact startup JIT/loader allocations after initial UI settle
        _ = Task.Run(async () =>
        {
            await Task.Delay(2500).ConfigureAwait(false);
            if (Volatile.Read(ref _isQuitting) == 0)
                CompactMemoryFootprint(emptyWorkingSet: true);
        });
    }

    public void ShowMainWindow(string? requestedTab = null)
    {
        if (_dispatcher == null) return;
        if (_dispatcher.HasThreadAccess)
            ShowMainWindowCore(requestedTab);
        else
            _dispatcher.TryEnqueue(() => ShowMainWindowCore(requestedTab));
    }

    private void ShowMainWindowCore(string? requestedTab = null)
    {
        if (Volatile.Read(ref _isQuitting) != 0) return;
        CancelDeepSleep();
        if (_mainWindow == null)
        {
            _mainWindow = new MainWindow(Controller, OnMainWindowCloseRequested, requestedTab ?? _initialTab);
            _mainWindow.ActivateInitial();
            return;
        }
        _mainWindow.RestoreAndActivate(requestedTab);
    }

    private void OnControllerToastForBackgroundNotification(string message, bool isError)
    {
        // When window is hidden in tray or in deep sleep and notifications are enabled, surface native Windows AppNotification
        if (Volatile.Read(ref _isQuitting) != 0) return;
        var winVisible = _mainWindow is { IsHiddenInTray: false };
        if (winVisible) return;

        var settings = Controller.Store.GetSettings();
        if (!settings.Notifications) return;

        var isEn = string.Equals(settings.Language, "en", StringComparison.OrdinalIgnoreCase);
        var title = isError
            ? (isEn ? "Dart Network Alert" : "Dart 运行异常提醒")
            : AppConstants.AppName;
        AppNotificationService.TryShowNotification(title, message, isError ? "logs" : "dashboard");
    }

    private void RegisterPowerManagerCallbacks()
    {
        try
        {
            PowerManager.DisplayStatusChanged += OnPowerManagerStateChanged;
            PowerManager.EnergySaverStatusChanged += OnPowerManagerStateChanged;
            PowerManager.BatteryStatusChanged += OnPowerManagerStateChanged;
            PowerManager.PowerSupplyStatusChanged += OnPowerManagerStateChanged;
            PowerManager.RemainingChargePercentChanged += OnPowerManagerStateChanged;
            _powerSubscribed = true;
            EvaluatePowerWorkloads();
        }
        catch
        {
            _powerSubscribed = false;
        }
    }

    private void UnregisterPowerManagerCallbacks()
    {
        if (!_powerSubscribed) return;
        try
        {
            PowerManager.DisplayStatusChanged -= OnPowerManagerStateChanged;
            PowerManager.EnergySaverStatusChanged -= OnPowerManagerStateChanged;
            PowerManager.BatteryStatusChanged -= OnPowerManagerStateChanged;
            PowerManager.PowerSupplyStatusChanged -= OnPowerManagerStateChanged;
            PowerManager.RemainingChargePercentChanged -= OnPowerManagerStateChanged;
        }
        catch { }
        finally
        {
            _powerSubscribed = false;
        }
    }

    private void OnPowerManagerStateChanged(object? sender, object e)
    {
        EvaluatePowerWorkloads();
    }

    private void EvaluatePowerWorkloads()
    {
        try
        {
            var displayOff = PowerManager.DisplayStatus == DisplayStatus.Off;
            var energySaver = PowerManager.EnergySaverStatus == EnergySaverStatus.On;
            var lowBattery = PowerManager.PowerSourceKind == PowerSourceKind.DC &&
                             PowerManager.BatteryStatus == BatteryStatus.Discharging &&
                             PowerManager.RemainingChargePercent < 25;
            var lowPower = energySaver || lowBattery;

            if (displayOff != _isDisplayOff || lowPower != _isLowPowerState)
            {
                _isDisplayOff = displayOff;
                _isLowPowerState = lowPower;
                _dispatcher?.TryEnqueue(() => PowerStateChanged?.Invoke());
            }
        }
        catch { }
    }

    private void RegisterZeroPollingActivationWait()
    {
        if (_showWindowEvent == null) return;
        // Kernel wait registration (0 polling threads, 0 idle CPU wakeups)
        _crossElevationWaitRegistration = ThreadPool.RegisterWaitForSingleObject(
            _showWindowEvent,
            (_, timedOut) =>
            {
                if (!timedOut && Volatile.Read(ref _isQuitting) == 0)
                    ShowMainWindow();
            },
            null,
            Timeout.Infinite,
            executeOnlyOnce: false);
    }

    private void OnMainWindowCloseRequested()
    {
        if (Volatile.Read(ref _isQuitting) != 0) return;
        _mainWindow?.HideToTray();
        _ = Task.Run(() => CompactMemoryFootprint(emptyWorkingSet: true));
        ScheduleDeepSleepRelease();
    }

    private void ScheduleDeepSleepRelease()
    {
        CancelDeepSleep();
        if (_dispatcher == null) return;
        _deepSleepTimer = _dispatcher.CreateTimer();
        _deepSleepTimer.Interval = TimeSpan.FromSeconds(20);
        _deepSleepTimer.IsRepeating = false;
        _deepSleepTimer.Tick += (_, _) =>
        {
            if (_mainWindow is { IsHiddenInTray: true } win && Volatile.Read(ref _isQuitting) == 0)
            {
                win.EnterDeepSleep();
                Controller.Store.TrimMemoryCache();
                Controller.Uwp.TrimCache();
                if (!Controller.Core.IsRunning)
                    Controller.Connections.ClearLastSnapshot();
                _ = Task.Run(() => CompactMemoryFootprint(emptyWorkingSet: true));
            }
        };
        _deepSleepTimer.Start();
    }

    public static void CompactMemoryFootprint(bool emptyWorkingSet)
    {
        try
        {
            GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
            // .NET 8+ requires blocking: true when using GCCollectionMode.Aggressive
            GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            if (emptyWorkingSet)
                Win32Native.SetProcessWorkingSetSize(Win32Native.GetCurrentProcess(), -1, -1);
        }
        catch { }
    }

    private void CancelDeepSleep()
    {
        if (_deepSleepTimer != null)
        {
            _deepSleepTimer.Stop();
            _deepSleepTimer = null;
        }
    }

    public async Task QuitApplicationAsync()
    {
        if (Interlocked.Exchange(ref _isQuitting, 1) != 0) return;
        CleanupNonUiServicesBeforeExit();
        // Tear down tray immediately so late tray clicks cannot fire while awaiting ShutdownAsync
        void DisposeTrayNow()
        {
            _tray?.Dispose();
            _tray = null;
        }
        if (_dispatcher == null || _dispatcher.HasThreadAccess)
            DisposeTrayNow();
        else
            _dispatcher.TryEnqueue(DisposeTrayNow);

        try
        {
            await Controller.ShutdownAsync();
        }
        catch (Exception ex)
        {
            Controller.Core.AppendGuiLog($"Shutdown error: {ex.Message}");
        }
        finally
        {
            CloseShellAndExit();
        }
    }

    public void ExitAfterControllerShutdown()
    {
        if (Interlocked.Exchange(ref _isQuitting, 1) != 0) return;
        CleanupNonUiServicesBeforeExit();
        CloseShellAndExit();
    }

    public async Task<bool> PrepareForUpdateExitAsync()
    {
        if (Interlocked.Exchange(ref _isQuitting, 1) != 0) return false;
        CleanupNonUiServicesBeforeExit();
        try
        {
            await Controller.ShutdownAsync();
        }
        catch (Exception ex)
        {
            Controller.Core.AppendGuiLog($"Pre-update shutdown warning: {ex.Message}");
        }
        return true;
    }

    public void FinishExitAfterUpdatePrepared() => CloseShellAndExit();

    private void CleanupNonUiServicesBeforeExit()
    {
        try { _crossElevationWaitRegistration?.Unregister(null); } catch { }
        _crossElevationWaitRegistration = null;

        UnregisterPowerManagerCallbacks();
        Controller.ToastRequested -= OnControllerToastForBackgroundNotification;
    }

    private void CloseShellAndExit()
    {
        void DoExit()
        {
            CancelDeepSleep();
            AppNotificationService.Unregister();
            _tray?.Dispose();
            _tray = null;
            _mainWindow?.DestroyForShutdown();
            _mainWindow = null;
            Exit();
        }

        if (_dispatcher == null || _dispatcher.HasThreadAccess)
            DoExit();
        else
            _dispatcher.TryEnqueue(DoExit);
    }
}
