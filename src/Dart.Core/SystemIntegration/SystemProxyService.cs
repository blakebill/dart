using System.Globalization;
using System.Text.RegularExpressions;
using Dart.Core.Models;
using Dart.Core.Storage;
using Microsoft.Win32;
using static Dart.Core.Models.Rt;
using Ci = System.Globalization.CultureInfo;
using Rvk = Microsoft.Win32.RegistryValueKind;
using W32 = Dart.Core.SystemIntegration.Win32Native;

namespace Dart.Core.SystemIntegration;

public interface ISystemProxyBackend {
    ProxyRegistrySnapshot ReadSnapshot();
    void ApplyProxy(string server, string bypass);
    void RestoreSnapshot(ProxyRegistrySnapshot snapshot);
    void DisableIfServerMatches(string server);
}

public sealed class Win32RegistryProxyBackend : ISystemProxyBackend {
    private const string SubKey = @"Software\Microsoft\Windows\CurrentVersion\Internet Settings";
    public static Win32RegistryProxyBackend Shared { get; } = new();

    private static RegistryKey? OpenKey(bool w, bool create = false) =>
        Registry.CurrentUser.OpenSubKey(SubKey, w) ?? (create ? Registry.CurrentUser.CreateSubKey(SubKey, true) : null);
    private static bool EqI(string? a, string? b) => SystemProxyService.EqTrimI(a, b);
    private static void SetDword(RegistryKey k, int v) => k.SetValue("ProxyEnable", v, Rvk.DWord);
    private static bool TryInt(ProxyRegistryValue v, out int n) => SystemProxyService.TryParseInt(v, out n);
    private static ProxyRegistryValue ReadVal(RegistryKey k, string n) =>
        k.GetValue(n) is { } v ? new() { Exists = true, Value = Convert.ToString(v, Ci.InvariantCulture) } : new();
    private static void WriteRegistry(Action<RegistryKey> write, bool create = false) {
        using var k = OpenKey(true, create)
            ?? throw new UnauthorizedAccessException("Unable to open Windows Internet Settings registry key for writing.");
        write(k); SystemProxyService.NotifyWinInetRefresh();
    }

    public ProxyRegistrySnapshot ReadSnapshot() {
        var s = new ProxyRegistrySnapshot();
        using var k = OpenKey(false);
        if (k != null) (s.Enable, s.Server, s.Override) = (ReadVal(k, "ProxyEnable"), ReadVal(k, "ProxyServer"), ReadVal(k, "ProxyOverride"));
        return s;
    }
    public void ApplyProxy(string server, string bypass) => WriteRegistry(k => {
        SetDword(k, 0); k.SetValue("ProxyServer", server, Rvk.String);
        k.SetValue("ProxyOverride", bypass, Rvk.String); SetDword(k, 1);
    }, create: true);
    public void RestoreSnapshot(ProxyRegistrySnapshot snapshot) => WriteRegistry(k => {
        SetDword(k, 0);
        static void Put(RegistryKey reg, string n, ProxyRegistryValue v) { if (v.Exists && v.Value != null) reg.SetValue(n, v.Value, Rvk.String); else reg.DeleteValue(n, false); }
        Put(k, "ProxyServer", snapshot.Server); Put(k, "ProxyOverride", snapshot.Override);
        if (TryInt(snapshot.Enable, out var en)) SetDword(k, en); else k.DeleteValue("ProxyEnable", false);
    });
    public void DisableIfServerMatches(string server) {
        if (string.IsNullOrWhiteSpace(server)) return;
        WriteRegistry(k => { if (EqI(Convert.ToString(k.GetValue("ProxyServer"), Ci.InvariantCulture), server)) SetDword(k, 0); });
    }
}

public sealed partial class SystemProxyService : IDisposable {
    private sealed record LiveOwnership(string Server, ProxyRegistrySnapshot? Restore);

    private readonly AppStore _store; private readonly ISystemProxyBackend _backend;
    private readonly SemaphoreSlim _queue = new(1, 1); private readonly Lock _gate = new();
    private volatile bool _shuttingDown; private volatile LiveOwnership? _live; private CancellationTokenSource? _guardCts;

    public SystemProxyService(AppStore store) : this(store, null) { }
    internal SystemProxyService(AppStore store, ISystemProxyBackend? backend) { _store = store; _backend = backend ?? Win32RegistryProxyBackend.Shared; }

    public bool HasPendingUnrestoredOwnership => !string.IsNullOrWhiteSpace(_store.GetSystemProxyOwnership().Server);
    public bool HasActiveLiveOwnership =>
        !_shuttingDown && _live is { } lv && EqTrimI(lv.Server, _store.GetSystemProxyOwnership().Server);
    internal TimeSpan GuardIntervalForTest { get; set; } = TimeSpan.FromSeconds(30);
    public string GetEffectiveBypass() => ModelNormalizers.BuildEffectiveSystemProxyBypass(_store.GetSettings());
    [GeneratedRegex(@"^127\.0\.0\.1:\d{1,5}$")] private static partial Regex LoopbackServerRegex();
    internal static bool EqTrimI(string? a, string? b) => string.Equals(a?.Trim(), b?.Trim(), IC);
    internal static bool TryParseInt(ProxyRegistryValue v, out int n) =>
        (n = 0) == 0 && v.Exists && int.TryParse(v.Value, NumberStyles.Integer, Ci.InvariantCulture, out n);
    private static bool IsEnabled(ProxyRegistryValue v) => TryParseInt(v, out var n) && n == 1;
    private static bool ValEq(ProxyRegistryValue a, ProxyRegistryValue b) => a.Exists == b.Exists && (!a.Exists || EqTrimI(a.Value, b.Value));
    private static bool OverrideMatches(ProxyRegistryValue actual, string expectedBypass) {
        var expected = expectedBypass.Trim();
        if (expected.Length == 0) return !actual.Exists || string.IsNullOrWhiteSpace(actual.Value);
        return actual.Exists && EqTrimI(actual.Value, expected);
    }
    private static bool IsProxyActiveForServer(ProxyRegistrySnapshot s, string server) =>
        IsEnabled(s.Enable) && s.Server.Exists && EqTrimI(s.Server.Value, server);
    private static bool IsProxyActiveForSnapshot(ProxyRegistrySnapshot s, int port, string? expectedBypass = null) =>
        IsProxyActiveForServer(s, $"127.0.0.1:{port}")
        && (expectedBypass == null || OverrideMatches(s.Override, expectedBypass));
    private void ClearOwnership() => _store.SetSystemProxyOwnership(null, null);
    public void BeginShutdown() { lock (_gate) _shuttingDown = true; StopGuard(); }
    public void StopGuard() { if (Interlocked.Exchange(ref _guardCts, null) is { } o) { o.Cancel(); o.Dispose(); } }
    public void Dispose() { BeginShutdown(); _queue.Dispose(); }
    public static bool IsProxyActiveFor(int port) => IsProxyActiveForSnapshot(ReadSnapshot(), port);
    private async Task<T> WithQueueAsync<T>(Func<T> body, CancellationToken ct = default) { await CA(_queue.WaitAsync(ct)); try { return body(); } finally { _queue.Release(); } }

    public Task HealStaleProxyOnBootAsync() => TryHealStaleProxyOnBootAsync();
    public async Task<bool> TryHealStaleProxyOnBootAsync() {
        var (owned, restore) = _store.GetSystemProxyOwnership();
        if (string.IsNullOrWhiteSpace(owned) || !LoopbackServerRegex().IsMatch(owned.Trim())) { if (owned != null || restore != null) ClearOwnership(); return true; }
        try { return await CA(DisableIfOursAsync(owned, restore, restoreInterrupted: true)); } catch { Try(() => _backend.DisableIfServerMatches(owned)); return false; }
    }
    public Task<bool> EnableOwnedProxyAsync(int port, CancellationToken ct = default) =>
        EnableOwnedProxyAsync(port, null, ct);
    public Task<bool> EnableOwnedProxyAsync(int port, string? bypassOverride, CancellationToken ct = default) =>
        _shuttingDown ? Task.FromResult(false) : WithQueueAsync(() => {
            if (_shuttingDown) return false;
            var (server, snap) = ($"127.0.0.1:{port}", _backend.ReadSnapshot());
            var bypass = bypassOverride ?? GetEffectiveBypass();
            var (exOwned, exRestore) = _store.GetSystemProxyOwnership();
            var reuse = exRestore != null && !string.IsNullOrWhiteSpace(exOwned)
                && ((snap.Server.Exists && EqTrimI(snap.Server.Value, exOwned)) || EqTrimI(exOwned, server));
            var restore = reuse ? exRestore! : snap; restore.OwnedServer = server;
            if (!EqTrimI(exOwned, server) || exRestore == null) _store.SetSystemProxyOwnership(server, restore);
            try {
                var aborted = false;
                lock (_gate) {
                    if (_shuttingDown) { _live = null; aborted = true; } else {
                        _live = new(server, restore);
                        _backend.ApplyProxy(server, bypass);
                        var after = _backend.ReadSnapshot();
                        if (!IsProxyActiveForSnapshot(after, port, bypass))
                            throw new InvalidOperationException($"System proxy verification failed for {server}.");
                    }
                }
                if (aborted) { ReconcileOwnershipAfterEnableAbort(server, restore, exOwned, exRestore); return false; }
                return true;
            } catch {
                lock (_gate) { _live = null; Try(() => _backend.RestoreSnapshot(restore)); }
                ReconcileOwnershipAfterEnableAbort(server, restore, exOwned, exRestore);
                throw;
            }
        }, ct);
    private void ReconcileOwnershipAfterEnableAbort(
        string server, ProxyRegistrySnapshot restore, string? exOwned, ProxyRegistrySnapshot? exRestore) => Try(() => {
            var cur = _backend.ReadSnapshot();
            if (IsProxyActiveForServer(cur, server)
                || (cur.Server.Exists && EqTrimI(cur.Server.Value, server) && !ValEq(cur.Server, restore.Server))) return;
            if (!string.IsNullOrWhiteSpace(exOwned) && !EqTrimI(exOwned, server) && (IsProxyActiveForServer(cur, exOwned)
                || (cur.Server.Exists && EqTrimI(cur.Server.Value, exOwned) && (exRestore == null || !ValEq(cur.Server, exRestore.Server))))) {
                if (exRestore != null) exRestore.OwnedServer = exOwned;
                _store.SetSystemProxyOwnership(exOwned, exRestore); return;
            }
            ClearOwnership();
        });
    public Task DisableOwnedProxyAsync() => WithQueueAsync(() => {
        var (owned, restore) = _store.GetSystemProxyOwnership();
        if (string.IsNullOrWhiteSpace(owned)) { lock (_gate) _live = null; return 0; }
        if (!DisableLocked(owned, restore, false))
            throw new InvalidOperationException($"System proxy verification failed while disabling {owned}.");
        ClearOwnership(); return 0;
    });
    public async Task<bool> TryDisableOwnedProxyAsync() {
        try { await CA(DisableOwnedProxyAsync()); return true; } catch { return false; }
    }
    public Task<bool> DisableIfOursAsync(string server, ProxyRegistrySnapshot? restore, bool restoreInterrupted) =>
        WithQueueAsync(() => {
            if (string.IsNullOrWhiteSpace(server)) return false;
            var ok = DisableLocked(server, restore, restoreInterrupted);
            if (ok && EqTrimI(_store.GetSystemProxyOwnership().Server, server)) ClearOwnership();
            return ok;
        });
    private bool DisableLocked(string? server, ProxyRegistrySnapshot? restore, bool interrupted) {
        lock (_gate) {
            if (string.IsNullOrWhiteSpace(server)) { _live = null; return true; }
            _live = null;
            return DisableCore(server, restore, interrupted);
        }
    }
    private bool DisableCore(string server, ProxyRegistrySnapshot? restore, bool restoreInterrupted) {
        var cur = _backend.ReadSnapshot();
        var isOurs = cur.Server.Exists && EqTrimI(cur.Server.Value, server);
        var interruptedMatch = restoreInterrupted && restore != null && !IsEnabled(cur.Enable)
            && ValEq(cur.Server, restore.Server) && ValEq(cur.Override, restore.Override);
        if (!isOurs && !interruptedMatch) return true;
        if (interruptedMatch && !isOurs && ValEq(cur.Enable, restore!.Enable)) return !IsProxyActiveForServer(cur, server);
        if (isOurs && !IsEnabled(cur.Enable) && !restoreInterrupted) {
            if (restore != null) _backend.RestoreSnapshot(new ProxyRegistrySnapshot {
                OwnedServer = restore.OwnedServer, Enable = new() { Exists = true, Value = "0" },
                Server = new() { Exists = restore.Server.Exists, Value = restore.Server.Value },
                Override = new() { Exists = restore.Override.Exists, Value = restore.Override.Value }
            });
        } else if (restore != null) _backend.RestoreSnapshot(restore);
        else if (IsEnabled(cur.Enable)) _backend.DisableIfServerMatches(server);
        var after = _backend.ReadSnapshot();
        return !IsProxyActiveForServer(after, server);
    }
    public void RestoreSyncIfOursEmergency(bool clearStoreOwnership = false) {
        string? server; var verified = false;
        lock (_gate) {
            _shuttingDown = true;
            var live = _live; ProxyRegistrySnapshot? restore = live?.Restore; server = live?.Server;
            if (string.IsNullOrWhiteSpace(server)) {
                var persisted = Try(_store.GetSystemProxyOwnership); (server, restore) = (persisted.Server, persisted.Restore);
            }
            if (!string.IsNullOrWhiteSpace(server)) {
                try { if (verified = DisableCore(server, restore, true)) _live = null; } catch { Try(() => _backend.DisableIfServerMatches(server)); verified = false; }
            }
        }
        if (clearStoreOwnership && verified && !string.IsNullOrWhiteSpace(server)) Try(ClearOwnership);
    }
    public static ProxyRegistrySnapshot ReadSnapshot() => Try(static () => Win32RegistryProxyBackend.Shared.ReadSnapshot(), new());
    public void StartGuard(Func<(bool ShouldGuard, int Port)> stateProvider) {
        CancellationToken tok;
        lock (_gate) {
            if (_shuttingDown) return;
            StopGuard();
            tok = (_guardCts = new CancellationTokenSource()).Token;
        }
        _ = Task.Run(async () => {
            try {
                using var timer = new PeriodicTimer(GuardIntervalForTest);
                while (await timer.WaitForNextTickAsync(tok) && !_shuttingDown) {
                    var (shouldGuard, port) = stateProvider();
                    if (!shouldGuard || Try(() => IsProxyActiveForSnapshot(_backend.ReadSnapshot(), port, GetEffectiveBypass()), false)) continue;
                    await TryAsync(async () => {
                        await CA(EnableOwnedProxyAsync(port, tok));
                        if (!stateProvider().ShouldGuard) await CA(TryDisableOwnedProxyAsync());
                    });
                }
            } catch (OperationCanceledException) { }
        }, tok);
    }
    public static void NotifyWinInetRefresh() => Try(static () => {
        W32.InternetSetOptionW(0, W32.INTERNET_OPTION_SETTINGS_CHANGED, 0, 0);
        W32.InternetSetOptionW(0, W32.INTERNET_OPTION_REFRESH, 0, 0);
    });
}
