using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Dart.App.Services;
using Dart.Core.Models;
using Dart.Core.Services;
using Dart.Core.Storage;
using Dart.Core.SystemIntegration;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.Windows.AppLifecycle;
using Microsoft.Windows.AppNotifications;
using Velopack;
using static Dart.App.Services.VelopackLifecycle;

namespace Dart.App;

public static partial class Program {
    [LibraryImport("ole32.dll")]
    private static partial uint CoWaitForMultipleObjects(
        uint dwFlags, uint dwMilliseconds, uint nHandles, ref nint pHandles, out uint dwIndex);

    private static readonly Lock ActivationGate = new();
    private static readonly SecurityIdentifier BuiltinAdminsSid = new(WellKnownSidType.BuiltinAdministratorsSid, null);

    private static Mutex? _fallbackMutex;
    private static EventWaitHandle? _showWindowEvent;
    private static App? _runningApp;
    private static bool _hasPendingActivation;
    private static string? _pendingActivationTab;
    private static string? _coldNotificationTab;

    internal static bool TryConsumePendingActivation(out string? tab) {
        lock (ActivationGate) {
            if (!_hasPendingActivation) {
                tab = null;
                return false;
            }
            (_hasPendingActivation, tab, _pendingActivationTab) = (false, _pendingActivationTab, null);
            return true;
        }
    }

    private static string? FindCliValue(string[] parts, string flag) =>
        Array.FindIndex(parts, a => a.Equals(flag, StringComparison.OrdinalIgnoreCase)) is >= 0 and var i
        && i + 1 < parts.Length
            ? parts[i + 1].Trim('"')
            : null;

    [STAThread]
    public static int Main(string[] args) {
        FileUtils.UnpinProcessWorkingDirectoryFromInstallRoot();

        if (Dart.Core.Runtime.ElevatedTunHelperServer.IsHelperInvocation(args))
            return Dart.Core.Runtime.ElevatedTunHelperServer.Run(args);
        if (LegacyInstallMigrationService.IsCleanupHelperInvocation(args))
            return LegacyInstallMigrationService.RunCleanupHelper(args);

        var uiSelfTestMode = false;
        var startHidden = false;
        string? reportPath = null;
        var customDataDir = FindCliValue(args, "--data-dir");
        if (!string.IsNullOrWhiteSpace(customDataDir))
            customDataDir = Environment.ExpandEnvironmentVariables(customDataDir);
        var initialTab = FindCliValue(args, "--tab");

        for (var i = 0; i < args.Length; i++) {
            var arg = args[i];
            if (arg.Equals("--ui-selftest", StringComparison.OrdinalIgnoreCase)) {
                uiSelfTestMode = true;
                if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
                    reportPath = args[++i];
            } else if (arg.StartsWith("--ui-selftest=", StringComparison.OrdinalIgnoreCase)) {
                uiSelfTestMode = true;
                reportPath = arg["--ui-selftest=".Length..].Trim('"');
            } else if (arg.Equals("--hidden", StringComparison.OrdinalIgnoreCase)
                || arg.Equals("-hidden", StringComparison.OrdinalIgnoreCase)
                || arg.Equals("/hidden", StringComparison.OrdinalIgnoreCase)
                || arg.Equals("--silent", StringComparison.OrdinalIgnoreCase)
                || arg.Equals("--minimized", StringComparison.OrdinalIgnoreCase)) {
                startHidden = true;
            }
        }

        if (!uiSelfTestMode) {
            try {
                VelopackApp.Build()
                    .SetArgs(args)
                    .OnAfterInstallFastCallback(v => OnAfterInstall(v.ToString()))
                    .OnAfterUpdateFastCallback(v => OnAfterUpdate(v.ToString()))
                    .OnBeforeUninstallFastCallback(v => OnBeforeUninstall(v.ToString()))
                    .OnFirstRun(v => OnFirstRun(v.ToString()))
                    .Run();
            } catch (Exception ex) {
                Log($"Velopack initialization warning: {ex.Message}");
            }
        }
        FileUtils.UnpinProcessWorkingDirectoryFromInstallRoot();

        AdminService.WaitForPreviousInstanceIfRequested(args);
        string? autoSelfTestDir = null;
        if (uiSelfTestMode && string.IsNullOrWhiteSpace(customDataDir)) {
            customDataDir = autoSelfTestDir = Path.Combine(Path.GetTempPath(), $"dart-ui-selftest-{Guid.NewGuid():N}");
            Directory.CreateDirectory(autoSelfTestDir);
        }

        var scopeSuffix = string.IsNullOrWhiteSpace(customDataDir)
            ? ""
            : "_" + FileUtils.Sha256Hex(Path.GetFullPath(customDataDir))[..12];
        WinRT.ComWrappersSupport.InitializeComWrappers();
        _showWindowEvent = CreateOrOpenCrossElevationEvent(AppConstants.ShowWindowEventName + scopeSuffix);
        if (!uiSelfTestMode && DecideRedirection(scopeSuffix, startHidden)) {
            _showWindowEvent?.Dispose();
            return 0;
        }
        if (!uiSelfTestMode) AppNotificationService.InitializeEarly(!string.IsNullOrWhiteSpace(customDataDir));

        var resolvedTab = !string.IsNullOrWhiteSpace(_coldNotificationTab) ? _coldNotificationTab : initialTab;
        var exitCode = 0;
        try {
            Application.Start(_ => {
                var syncCtx = new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread());
                SynchronizationContext.SetSynchronizationContext(syncCtx);
                var app = new App(startHidden, _showWindowEvent, customDataDir, resolvedTab, uiSelfTestMode, reportPath);
                lock (ActivationGate) _runningApp = app;
            });
            lock (ActivationGate) {
                if (uiSelfTestMode && _runningApp != null) exitCode = _runningApp.SelfTestExitCode;
            }
        } finally {
            TryIgnore(() => _fallbackMutex?.ReleaseMutex());
            _fallbackMutex?.Dispose();
            _showWindowEvent?.Dispose();
            if (autoSelfTestDir != null) TryIgnore(() => Directory.Delete(autoSelfTestDir, recursive: true));
        }
        return exitCode;
    }

    private static SecurityIdentifier[] OwnerSids() =>
        Win32Native.TryGetCurrentUserSecurityIdentifier() is { } cur ? [cur, BuiltinAdminsSid] : [BuiltinAdminsSid];

    private static EventWaitHandle? CreateOrOpenCrossElevationEvent(string name) {
        try {
            var sec = new EventWaitHandleSecurity();
            foreach (var sid in OwnerSids())
                sec.AddAccessRule(new(sid, EventWaitHandleRights.FullControl, AccessControlType.Allow));
            sec.AddAccessRule(new(
                new SecurityIdentifier(WellKnownSidType.InteractiveSid, null),
                EventWaitHandleRights.Modify | EventWaitHandleRights.Synchronize,
                AccessControlType.Allow));
            return EventWaitHandleAcl.Create(false, EventResetMode.AutoReset, name, out _, sec);
        } catch (UnauthorizedAccessException) {
            ReadOnlySpan<EventWaitHandleRights> rights = [
                EventWaitHandleRights.Modify | EventWaitHandleRights.Synchronize,
                EventWaitHandleRights.Modify,
            ];
            foreach (var r in rights) {
                try {
                    return EventWaitHandleAcl.OpenExisting(name, r);
                } catch { }
            }
            return null;
        } catch {
            try {
                return new EventWaitHandle(false, EventResetMode.AutoReset, name);
            } catch {
                return null;
            }
        }
    }

    private static bool TryAcquireCrossElevationMutex(string name, out Mutex? mutex) {
        mutex = null;
        static bool Keep(Mutex m, bool created, out Mutex? target) {
            target = created ? m : null;
            if (!created) m.Dispose();
            return created;
        }
        try {
            var sec = new MutexSecurity();
            foreach (var sid in OwnerSids())
                sec.AddAccessRule(new(sid, MutexRights.FullControl, AccessControlType.Allow));
            return Keep(MutexAcl.Create(true, name, out var created, sec), created, out mutex);
        } catch (UnauthorizedAccessException) {
            return false;
        } catch {
            try {
                return Keep(new Mutex(true, name, out var created), created, out mutex);
            } catch (UnauthorizedAccessException) {
                return false;
            } catch {
                return true;
            }
        }
    }

    private static bool TryGetNotificationTab(AppActivationArguments args, out string? tab) {
        if (args.Kind == ExtendedActivationKind.AppNotification
            && args.Data is AppNotificationActivatedEventArgs { Arguments: { } dict }
            && dict.TryGetValue("tab", out var parsed)
            && !string.IsNullOrWhiteSpace(parsed)) {
            tab = parsed;
            return true;
        }
        tab = null;
        return false;
    }

    private static bool AcquireFallbackMutexOrSignal(string mutexName, bool startHidden) {
        if (TryAcquireCrossElevationMutex(mutexName, out _fallbackMutex)) return false;
        if (!startHidden) TryIgnore(() => _showWindowEvent?.Set());
        return true;
    }

    private static bool DecideRedirection(string scopeSuffix, bool startHidden) {
        var key = "DartNetworkControl_Instance" + scopeSuffix;
        var mutexName = AppConstants.SingleInstanceMutexName + scopeSuffix;
        try {
            var activatedArgs = AppInstance.GetCurrent().GetActivatedEventArgs();
            var keyInstance = AppInstance.FindOrRegisterForKey(key);
            if (keyInstance.IsCurrent) {
                if (TryGetNotificationTab(activatedArgs, out var coldTab)) _coldNotificationTab = coldTab;
                keyInstance.Activated += OnAppInstanceActivated;
                return AcquireFallbackMutexOrSignal(mutexName, startHidden);
            }
            if (!startHidden) RedirectActivationTo(activatedArgs, keyInstance);
            return true;
        } catch {
            return AcquireFallbackMutexOrSignal(mutexName, startHidden);
        }
    }

    private static void RedirectActivationTo(AppActivationArguments args, AppInstance keyInstance) {
        var done = new ManualResetEvent(false);
        var refs = 2;
        var redirectedOk = 0;
        void Release() {
            if (Interlocked.Decrement(ref refs) == 0) done.Dispose();
        }
        try {
            TryIgnore(() => Win32Native.AllowSetForegroundWindow((int)keyInstance.ProcessId));
            _ = Task.Run(() => {
                try {
                    if (keyInstance.RedirectActivationToAsync(args).AsTask().Wait(3500))
                        Volatile.Write(ref redirectedOk, 1);
                } catch {
                } finally {
                    TryIgnore(() => done.Set());
                    Release();
                }
            });
            var handle = done.SafeWaitHandle.DangerousGetHandle();
            if (handle != 0) _ = CoWaitForMultipleObjects(0, 4000, 1, ref handle, out _);
            TryIgnore(() => {
                using var proc = Process.GetProcessById((int)keyInstance.ProcessId);
                if (proc.MainWindowHandle != 0) Win32Native.SetForegroundWindow(proc.MainWindowHandle);
            });
            if (Volatile.Read(ref redirectedOk) == 0) TryIgnore(() => _showWindowEvent?.Set());
        } finally {
            Release();
        }
    }

    private static void OnAppInstanceActivated(object? sender, AppActivationArguments args) {
        string? requestedTab = null;
        TryIgnore(() => {
            if (args.Kind == ExtendedActivationKind.Launch
                && args.Data is Windows.ApplicationModel.Activation.ILaunchActivatedEventArgs { Arguments: { Length: > 0 } raw }) {
                requestedTab = FindCliValue(raw.Split(' ', StringSplitOptions.RemoveEmptyEntries), "--tab");
            } else if (TryGetNotificationTab(args, out var parsedTab)) {
                requestedTab = parsedTab;
            }
        });
        App? app;
        lock (ActivationGate) {
            if ((app = _runningApp) == null) {
                _hasPendingActivation = true;
                if (!string.IsNullOrWhiteSpace(requestedTab)) _pendingActivationTab = requestedTab;
                return;
            }
        }
        app.ShowMainWindow(requestedTab);
    }
}
