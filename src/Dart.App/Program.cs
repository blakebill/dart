using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Dart.App.Services;
using Dart.Core.Models;
using Dart.Core.Storage;
using Dart.Core.SystemIntegration;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.Windows.AppLifecycle;
using Microsoft.Windows.AppNotifications;
using Velopack;

namespace Dart.App;

/// <summary>
/// Single-instanced WinUI 3 entry point following windows-apps-develop.pdf
/// ("Create a single-instanced WinUI 3 app with C#", pp. 166-171, and "App notifications", p. 2105).
/// </summary>
public static partial class Program
{
    private const uint CWMO_DEFAULT = 0;

    [LibraryImport("kernel32.dll", EntryPoint = "CreateEventW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial nint CreateEvent(
        nint lpEventAttributes,
        [MarshalAs(UnmanagedType.Bool)] bool bManualReset,
        [MarshalAs(UnmanagedType.Bool)] bool bInitialState,
        string? lpName);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetEvent(nint hEvent);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint hObject);

    [LibraryImport("ole32.dll")]
    private static partial uint CoWaitForMultipleObjects(
        uint dwFlags,
        uint dwMilliseconds,
        uint nHandles,
        ref nint pHandles,
        out uint dwIndex);

    private static readonly Lock ActivationGate = new();
    private static Mutex? _fallbackMutex;
    private static EventWaitHandle? _showWindowEvent;
    private static App? _runningApp;
    private static bool _hasPendingActivation;
    private static string? _pendingActivationTab;
    private static string? _coldNotificationTab;

    internal static bool TryConsumePendingActivation(out string? tab)
    {
        lock (ActivationGate)
        {
            if (!_hasPendingActivation)
            {
                tab = null;
                return false;
            }
            _hasPendingActivation = false;
            tab = _pendingActivationTab;
            _pendingActivationTab = null;
            return true;
        }
    }

    [STAThread]
    public static int Main(string[] args)
    {
        if (Dart.Core.Runtime.ElevatedTunHelperServer.IsHelperInvocation(args))
            return Dart.Core.Runtime.ElevatedTunHelperServer.Run(args);

        if (LegacyInstallMigrationService.IsCleanupHelperInvocation(args))
            return LegacyInstallMigrationService.RunCleanupHelper(args);

        string? uiSelfTestReportPath = null;
        var uiSelfTestMode = false;
        for (var i = 0; i < args.Length; i++)
        {
            if (string.Equals(args[i], "--ui-selftest", StringComparison.OrdinalIgnoreCase))
            {
                uiSelfTestMode = true;
                if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
                    uiSelfTestReportPath = args[i + 1];
            }
            else if (args[i].StartsWith("--ui-selftest=", StringComparison.OrdinalIgnoreCase))
            {
                uiSelfTestMode = true;
                uiSelfTestReportPath = args[i]["--ui-selftest=".Length..].Trim('"');
            }
        }

        if (!uiSelfTestMode)
        {
            try
            {
                VelopackApp.Build()
                    .SetArgs(args)
                    .OnAfterInstallFastCallback(v => VelopackLifecycle.OnAfterInstall(v.ToString()))
                    .OnAfterUpdateFastCallback(v => VelopackLifecycle.OnAfterUpdate(v.ToString()))
                    .OnBeforeUninstallFastCallback(v => VelopackLifecycle.OnBeforeUninstall(v.ToString()))
                    .OnFirstRun(v => VelopackLifecycle.OnFirstRun(v.ToString()))
                    .Run();
            }
            catch (Exception ex)
            {
                VelopackLifecycle.LogWarning($"Velopack initialization warning: {ex.Message}");
            }
        }

        AdminService.WaitForPreviousInstanceIfRequested(args);

        var startHidden = args.Any(a => string.Equals(a, "--hidden", StringComparison.OrdinalIgnoreCase));
        string? customDataDir = null;
        string? initialTab = null;

        for (var i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], "--data-dir", StringComparison.OrdinalIgnoreCase))
                customDataDir = args[i + 1];
            else if (string.Equals(args[i], "--tab", StringComparison.OrdinalIgnoreCase))
                initialTab = args[i + 1];
        }

        string? autoSelfTestDataDir = null;
        if (uiSelfTestMode && string.IsNullOrWhiteSpace(customDataDir))
        {
            autoSelfTestDataDir = Path.Combine(Path.GetTempPath(), $"dart-ui-selftest-{Guid.NewGuid():N}");
            Directory.CreateDirectory(autoSelfTestDataDir);
            customDataDir = autoSelfTestDataDir;
        }

        var scopeSuffix = string.IsNullOrWhiteSpace(customDataDir)
            ? ""
            : "_" + FileUtils.Sha256Hex(Path.GetFullPath(customDataDir))[..12];

        WinRT.ComWrappersSupport.InitializeComWrappers();

        _showWindowEvent = CreateOrOpenCrossElevationEvent(AppConstants.ShowWindowEventName + scopeSuffix);

        if (!uiSelfTestMode && DecideRedirection(scopeSuffix, startHidden))
        {
            _showWindowEvent?.Dispose();
            return 0;
        }

        // Register unpackaged AppNotificationManager ONLY in the surviving primary instance so short-lived
        // secondary processes never unregister or overwrite the primary instance's COM notification handler.
        if (!uiSelfTestMode)
            AppNotificationService.InitializeEarly(isCustomDataDir: !string.IsNullOrWhiteSpace(customDataDir));

        var resolvedInitialTab = !string.IsNullOrWhiteSpace(_coldNotificationTab) ? _coldNotificationTab : initialTab;
        var exitCode = 0;

        try
        {
            Application.Start(_ =>
            {
                var context = new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread());
                SynchronizationContext.SetSynchronizationContext(context);
                var app = new App(startHidden, _showWindowEvent, customDataDir, resolvedInitialTab, uiSelfTestMode, uiSelfTestReportPath);
                lock (ActivationGate)
                {
                    _runningApp = app;
                }
            });

            lock (ActivationGate)
            {
                if (uiSelfTestMode && _runningApp != null)
                    exitCode = _runningApp.SelfTestExitCode;
            }
        }
        finally
        {
            try { _fallbackMutex?.ReleaseMutex(); } catch { }
            _fallbackMutex?.Dispose();
            _showWindowEvent?.Dispose();
            if (autoSelfTestDataDir != null)
            {
                try { Directory.Delete(autoSelfTestDataDir, recursive: true); } catch { }
            }
        }
        return exitCode;
    }

    private static EventWaitHandle? CreateOrOpenCrossElevationEvent(string name)
    {
        try
        {
            var security = new EventWaitHandleSecurity();
            var curUser = WindowsIdentity.GetCurrent().User;
            if (curUser != null)
                security.AddAccessRule(new EventWaitHandleAccessRule(curUser, EventWaitHandleRights.FullControl, AccessControlType.Allow));
            security.AddAccessRule(new EventWaitHandleAccessRule(
                new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
                EventWaitHandleRights.FullControl,
                AccessControlType.Allow));
            // Allow interactive desktop users in the same session to signal wakeup across Over-the-Shoulder UAC
            security.AddAccessRule(new EventWaitHandleAccessRule(
                new SecurityIdentifier(WellKnownSidType.InteractiveSid, null),
                EventWaitHandleRights.Modify | EventWaitHandleRights.Synchronize,
                AccessControlType.Allow));
            return EventWaitHandleAcl.Create(false, EventResetMode.AutoReset, name, out _, security);
        }
        catch (UnauthorizedAccessException)
        {
            try { return EventWaitHandleAcl.OpenExisting(name, EventWaitHandleRights.Modify | EventWaitHandleRights.Synchronize); }
            catch
            {
                try { return EventWaitHandleAcl.OpenExisting(name, EventWaitHandleRights.Modify); }
                catch { return null; }
            }
        }
        catch
        {
            try { return new EventWaitHandle(false, EventResetMode.AutoReset, name); }
            catch { return null; }
        }
    }

    private static bool TryAcquireCrossElevationMutex(string name, out Mutex? mutex)
    {
        mutex = null;
        try
        {
            var security = new MutexSecurity();
            var curUser = WindowsIdentity.GetCurrent().User;
            if (curUser != null)
                security.AddAccessRule(new MutexAccessRule(curUser, MutexRights.FullControl, AccessControlType.Allow));
            security.AddAccessRule(new MutexAccessRule(
                new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
                MutexRights.FullControl,
                AccessControlType.Allow));
            mutex = MutexAcl.Create(initiallyOwned: true, name, out var createdNew, security);
            if (!createdNew)
            {
                mutex.Dispose();
                mutex = null;
                return false;
            }
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            // Mutex already exists and is owned by an elevated (Admin) primary instance
            return false;
        }
        catch
        {
            try
            {
                mutex = new Mutex(initiallyOwned: true, name, out var createdNew);
                if (!createdNew)
                {
                    mutex.Dispose();
                    mutex = null;
                    return false;
                }
                return true;
            }
            catch (UnauthorizedAccessException)
            {
                return false;
            }
            catch
            {
                return true;
            }
        }
    }

    private static bool DecideRedirection(string scopeSuffix, bool startHidden)
    {
        var key = "DartNetworkControl_Instance" + scopeSuffix;
        var mutexName = AppConstants.SingleInstanceMutexName + scopeSuffix;
        try
        {
            var activatedArgs = AppInstance.GetCurrent().GetActivatedEventArgs();
            var keyInstance = AppInstance.FindOrRegisterForKey(key);
            if (keyInstance.IsCurrent)
            {
                if (activatedArgs.Kind == ExtendedActivationKind.AppNotification &&
                    activatedArgs.Data is AppNotificationActivatedEventArgs coldNotif &&
                    coldNotif.Arguments != null &&
                    coldNotif.Arguments.TryGetValue("tab", out var parsedColdTab) &&
                    !string.IsNullOrWhiteSpace(parsedColdTab))
                {
                    _coldNotificationTab = parsedColdTab;
                }

                keyInstance.Activated += OnAppInstanceActivated;
                // Also acquire cross-IL mutex so non-admin -> admin TUN launches detect the running elevated instance
                if (!TryAcquireCrossElevationMutex(mutexName, out _fallbackMutex))
                {
                    if (!startHidden)
                    {
                        try { _showWindowEvent?.Set(); } catch { }
                    }
                    return true;
                }
                return false;
            }

            if (!startHidden)
                RedirectActivationTo(activatedArgs, keyInstance);
            return true;
        }
        catch
        {
            if (!TryAcquireCrossElevationMutex(mutexName, out _fallbackMutex))
            {
                if (!startHidden)
                {
                    try { _showWindowEvent?.Set(); } catch { }
                }
                return true;
            }
            return false;
        }
    }

    private static void RedirectActivationTo(AppActivationArguments args, AppInstance keyInstance)
    {
        var redirectEventHandle = CreateEvent(0, true, false, null);
        var handleRefs = redirectEventHandle != 0 ? 2 : 0;
        var redirectedOk = 0;

        void ReleaseHandle()
        {
            if (redirectEventHandle != 0 && Interlocked.Decrement(ref handleRefs) == 0)
                CloseHandle(redirectEventHandle);
        }

        try
        {
            // Grant the existing primary process permission to take foreground focus even when hidden in tray
            try { Win32Native.AllowSetForegroundWindow((int)keyInstance.ProcessId); } catch { }

            _ = Task.Run(() =>
            {
                try
                {
                    if (keyInstance.RedirectActivationToAsync(args).AsTask().Wait(3500))
                        Volatile.Write(ref redirectedOk, 1);
                }
                catch { }
                finally
                {
                    if (redirectEventHandle != 0)
                        SetEvent(redirectEventHandle);
                    ReleaseHandle();
                }
            });

            if (redirectEventHandle != 0)
            {
                var waitHandle = redirectEventHandle;
                _ = CoWaitForMultipleObjects(CWMO_DEFAULT, 4000, 1, ref waitHandle, out _);
            }

            try
            {
                using var process = Process.GetProcessById((int)keyInstance.ProcessId);
                if (process.MainWindowHandle != 0)
                    Win32Native.SetForegroundWindow(process.MainWindowHandle);
            }
            catch { }

            // Only signal the fallback ShowWindow event when WinAppSDK redirection failed or timed out
            if (Volatile.Read(ref redirectedOk) == 0)
            {
                try { _showWindowEvent?.Set(); } catch { }
            }
        }
        finally
        {
            ReleaseHandle();
        }
    }

    private static void OnAppInstanceActivated(object? sender, AppActivationArguments args)
    {
        string? requestedTab = null;
        try
        {
            if (args.Kind == ExtendedActivationKind.Launch &&
                args.Data is Windows.ApplicationModel.Activation.ILaunchActivatedEventArgs launchArgs &&
                !string.IsNullOrWhiteSpace(launchArgs.Arguments))
            {
                var parts = launchArgs.Arguments.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                for (var i = 0; i < parts.Length - 1; i++)
                {
                    if (string.Equals(parts[i], "--tab", StringComparison.OrdinalIgnoreCase))
                        requestedTab = parts[i + 1].Trim('"');
                }
            }
            else if (args.Kind == ExtendedActivationKind.AppNotification &&
                     args.Data is AppNotificationActivatedEventArgs notifArgs &&
                     notifArgs.Arguments != null &&
                     notifArgs.Arguments.TryGetValue("tab", out var parsedTab) &&
                     !string.IsNullOrWhiteSpace(parsedTab))
            {
                requestedTab = parsedTab;
            }
        }
        catch { }

        App? app;
        lock (ActivationGate)
        {
            app = _runningApp;
            if (app == null)
            {
                _hasPendingActivation = true;
                if (!string.IsNullOrWhiteSpace(requestedTab))
                    _pendingActivationTab = requestedTab;
                return;
            }
        }

        app.ShowMainWindow(requestedTab);
    }
}
