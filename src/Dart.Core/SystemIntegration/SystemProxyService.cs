using System.Globalization;
using System.Text.RegularExpressions;
using Dart.Core.Models;
using Dart.Core.Storage;
using Microsoft.Win32;

namespace Dart.Core.SystemIntegration;

public sealed partial class SystemProxyService : IDisposable
{
    private const string InternetSettingsSubKey = @"Software\Microsoft\Windows\CurrentVersion\Internet Settings";

    private sealed record LiveOwnership(string Server, ProxyRegistrySnapshot? Restore);

    private readonly AppStore _store;
    private readonly SemaphoreSlim _queue = new(1, 1);
    private readonly Lock _registryGate = new();
    private volatile bool _shuttingDown;
    private volatile LiveOwnership? _liveOwnership;
    private CancellationTokenSource? _guardCts;

    [GeneratedRegex(@"^127\.0\.0\.1:\d{1,5}$")]
    private static partial Regex LoopbackServerRegex();

    public SystemProxyService(AppStore store)
    {
        _store = store;
    }

    public void BeginShutdown()
    {
        lock (_registryGate)
        {
            _shuttingDown = true;
        }
        StopGuard();
    }

    public async Task HealStaleProxyOnBootAsync()
    {
        var (ownedServer, restore) = _store.GetSystemProxyOwnership();
        if (string.IsNullOrWhiteSpace(ownedServer) || !LoopbackServerRegex().IsMatch(ownedServer.Trim()))
        {
            if (ownedServer != null || restore != null)
                _store.SetSystemProxyOwnership(null, null);
            return;
        }

        try
        {
            await DisableIfOursAsync(ownedServer, restore, restoreInterrupted: true).ConfigureAwait(false);
        }
        catch
        {
            DisableSyncIfOurs(ownedServer);
        }
        finally
        {
            _store.SetSystemProxyOwnership(null, null);
        }
    }

    public async Task<bool> EnableOwnedProxyAsync(int port, CancellationToken ct = default)
    {
        if (_shuttingDown) return false;
        await _queue.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_shuttingDown) return false;
            var server = $"127.0.0.1:{port}";
            var snapshot = ReadSnapshot();

            var (existingOwned, existingRestore) = _store.GetSystemProxyOwnership();
            ProxyRegistrySnapshot restoreSnapshot;
            if (existingRestore != null &&
                !string.IsNullOrWhiteSpace(existingOwned) &&
                snapshot.Server.Exists &&
                string.Equals(snapshot.Server.Value?.Trim(), existingOwned.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                // Preserve original pre-Dart user proxy snapshot when MixedPort changes while owned
                restoreSnapshot = existingRestore;
                restoreSnapshot.OwnedServer = server;
                if (!string.Equals(existingOwned, server, StringComparison.OrdinalIgnoreCase))
                    _store.SetSystemProxyOwnership(server, restoreSnapshot);
            }
            else if (!string.Equals(existingOwned, server, StringComparison.OrdinalIgnoreCase) || existingRestore == null)
            {
                snapshot.OwnedServer = server;
                restoreSnapshot = snapshot;
                _store.SetSystemProxyOwnership(server, restoreSnapshot);
            }
            else
            {
                restoreSnapshot = existingRestore;
            }

            try
            {
                // Atomic registry transition guarded against concurrent WM_ENDSESSION / BeginShutdown
                lock (_registryGate)
                {
                    if (_shuttingDown)
                    {
                        _liveOwnership = null;
                        _store.SetSystemProxyOwnership(null, null);
                        return false;
                    }

                    // Publish live ownership BEFORE touching registry so emergency shutdown can never miss it
                    _liveOwnership = new LiveOwnership(server, restoreSnapshot);

                    using var key = Registry.CurrentUser.OpenSubKey(InternetSettingsSubKey, writable: true)
                        ?? Registry.CurrentUser.CreateSubKey(InternetSettingsSubKey, writable: true);

                    key.SetValue("ProxyEnable", 0, RegistryValueKind.DWord);
                    key.SetValue("ProxyServer", server, RegistryValueKind.String);
                    key.SetValue("ProxyOverride", AppConstants.DefaultProxyBypass, RegistryValueKind.String);
                    key.SetValue("ProxyEnable", 1, RegistryValueKind.DWord);
                    RefreshWinInet();
                }
                return true;
            }
            catch
            {
                lock (_registryGate)
                {
                    _liveOwnership = null;
                    try { RestoreSnapshotInternal(restoreSnapshot); } catch { }
                }
                try { _store.SetSystemProxyOwnership(null, null); } catch { }
                throw;
            }
        }
        finally
        {
            _queue.Release();
        }
    }

    public async Task DisableOwnedProxyAsync()
    {
        await _queue.WaitAsync().ConfigureAwait(false);
        try
        {
            var (ownedServer, restore) = _store.GetSystemProxyOwnership();
            lock (_registryGate)
            {
                _liveOwnership = null;
                if (!string.IsNullOrWhiteSpace(ownedServer))
                    DisableIfOursCore(ownedServer, restore, restoreInterrupted: false);
            }
            if (!string.IsNullOrWhiteSpace(ownedServer))
                _store.SetSystemProxyOwnership(null, null);
        }
        finally
        {
            _queue.Release();
        }
    }

    public async Task<bool> DisableIfOursAsync(string server, ProxyRegistrySnapshot? restore, bool restoreInterrupted)
    {
        await _queue.WaitAsync().ConfigureAwait(false);
        try
        {
            return DisableIfOursCore(server, restore, restoreInterrupted);
        }
        finally
        {
            _queue.Release();
        }
    }

    private static bool DisableIfOursCore(string server, ProxyRegistrySnapshot? restore, bool restoreInterrupted)
    {
        var current = ReadSnapshot();
        var owned = current.Server.Exists &&
                    string.Equals(current.Server.Value?.Trim(), server.Trim(), StringComparison.OrdinalIgnoreCase);

        var interrupted = restoreInterrupted &&
                          restore != null &&
                          !IsDwordEnabled(current.Enable) &&
                          ValuesEqual(current.Server, restore.Server) &&
                          ValuesEqual(current.Override, restore.Override);

        if (!owned && !interrupted)
            return false;

        if (restore != null)
        {
            RestoreSnapshotInternal(restore);
        }
        else if (IsDwordEnabled(current.Enable))
        {
            using var key = Registry.CurrentUser.OpenSubKey(InternetSettingsSubKey, writable: true);
            key?.SetValue("ProxyEnable", 0, RegistryValueKind.DWord);
            RefreshWinInet();
        }
        return true;
    }

    /// <summary>
    /// Synchronized emergency restoration invoked from WM_ENDSESSION / AppDomain.UnhandledException.
    /// Restores full pre-Dart ProxyEnable, ProxyServer, and ProxyOverride without racing with EnableOwnedProxyAsync.
    /// </summary>
    public void RestoreSyncIfOursEmergency(bool clearStoreOwnership = false)
    {
        LiveOwnership? live;
        lock (_registryGate)
        {
            _shuttingDown = true;
            live = Interlocked.Exchange(ref _liveOwnership, null);
            if (live != null && !string.IsNullOrWhiteSpace(live.Server))
            {
                try
                {
                    DisableIfOursCore(live.Server, live.Restore, restoreInterrupted: true);
                }
                catch
                {
                    DisableSyncIfOurs(live.Server);
                }
            }
        }

        // On orderly WM_ENDSESSION logoff, clear persisted ownership so next-boot HealStaleProxyOnBootAsync
        // does not misidentify a pre-Dart enterprise proxy (manually disabled later) as an interrupted Dart state.
        if (clearStoreOwnership && live != null)
        {
            try { _store.SetSystemProxyOwnership(null, null); } catch { }
        }
    }

    public static void DisableSyncIfOurs(string? server)
    {
        if (string.IsNullOrWhiteSpace(server)) return;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(InternetSettingsSubKey, writable: true);
            if (key == null) return;
            var currentServer = Convert.ToString(key.GetValue("ProxyServer"), CultureInfo.InvariantCulture)?.Trim();
            if (string.Equals(currentServer, server.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                key.SetValue("ProxyEnable", 0, RegistryValueKind.DWord);
                RefreshWinInet();
            }
        }
        catch
        {
            // Emergency shutdown best-effort
        }
    }

    public static bool IsProxyActiveFor(int port)
    {
        var snap = ReadSnapshot();
        return IsDwordEnabled(snap.Enable) &&
               snap.Server.Exists &&
               string.Equals(snap.Server.Value?.Trim(), $"127.0.0.1:{port}", StringComparison.OrdinalIgnoreCase);
    }

    public static ProxyRegistrySnapshot ReadSnapshot()
    {
        var snap = new ProxyRegistrySnapshot();
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(InternetSettingsSubKey, writable: false);
            if (key == null) return snap;

            snap.Enable = ReadRegValue(key, "ProxyEnable");
            snap.Server = ReadRegValue(key, "ProxyServer");
            snap.Override = ReadRegValue(key, "ProxyOverride");
        }
        catch
        {
            // Ignore read failure
        }
        return snap;
    }

    public void StartGuard(Func<(bool ShouldGuard, int Port)> stateProvider)
    {
        StopGuard();
        var cts = new CancellationTokenSource();
        var token = cts.Token;
        _guardCts = cts;
        _ = Task.Run(async () =>
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
            while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
            {
                if (_shuttingDown) break;
                var (shouldGuard, port) = stateProvider();
                if (!shouldGuard) continue;

                if (!IsProxyActiveFor(port))
                {
                    try
                    {
                        await EnableOwnedProxyAsync(port, token).ConfigureAwait(false);
                        if (!stateProvider().ShouldGuard)
                            await DisableOwnedProxyAsync().ConfigureAwait(false);
                    }
                    catch
                    {
                        // Retry on next guard tick
                    }
                }
            }
        }, token);
    }

    public void StopGuard()
    {
        var old = Interlocked.Exchange(ref _guardCts, null);
        if (old != null)
        {
            old.Cancel();
            old.Dispose();
        }
    }

    private static void RestoreSnapshotInternal(ProxyRegistrySnapshot restore)
    {
        using var key = Registry.CurrentUser.OpenSubKey(InternetSettingsSubKey, writable: true);
        if (key == null) return;

        key.SetValue("ProxyEnable", 0, RegistryValueKind.DWord);

        if (restore.Server.Exists && restore.Server.Value != null)
            key.SetValue("ProxyServer", restore.Server.Value, RegistryValueKind.String);
        else
            key.DeleteValue("ProxyServer", throwOnMissingValue: false);

        if (restore.Override.Exists && restore.Override.Value != null)
            key.SetValue("ProxyOverride", restore.Override.Value, RegistryValueKind.String);
        else
            key.DeleteValue("ProxyOverride", throwOnMissingValue: false);

        if (restore.Enable.Exists && int.TryParse(restore.Enable.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var en))
            key.SetValue("ProxyEnable", en, RegistryValueKind.DWord);
        else
            key.DeleteValue("ProxyEnable", throwOnMissingValue: false);

        RefreshWinInet();
    }

    private static ProxyRegistryValue ReadRegValue(RegistryKey key, string name)
    {
        var val = key.GetValue(name);
        return val == null
            ? new ProxyRegistryValue { Exists = false, Value = null }
            : new ProxyRegistryValue { Exists = true, Value = Convert.ToString(val, CultureInfo.InvariantCulture) };
    }

    private static bool IsDwordEnabled(ProxyRegistryValue v) =>
        v.Exists && int.TryParse(v.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) && n == 1;

    private static bool ValuesEqual(ProxyRegistryValue a, ProxyRegistryValue b) =>
        a.Exists == b.Exists &&
        (!a.Exists || string.Equals(a.Value?.Trim(), b.Value?.Trim(), StringComparison.OrdinalIgnoreCase));

    private static void RefreshWinInet()
    {
        try
        {
            Win32Native.InternetSetOptionW(0, Win32Native.INTERNET_OPTION_SETTINGS_CHANGED, 0, 0);
            Win32Native.InternetSetOptionW(0, Win32Native.INTERNET_OPTION_REFRESH, 0, 0);
        }
        catch
        {
            // Ignore WinINet notification errors
        }
    }

    public void Dispose()
    {
        BeginShutdown();
        _queue.Dispose();
    }
}
