using System.Globalization;
using System.Text.RegularExpressions;
using Dart.Core.Models;
using Dart.Core.Storage;
using Microsoft.Win32;
using static Dart.Core.Runtime.Rt;
using Ci = System.Globalization.CultureInfo;
using Rvk = Microsoft.Win32.RegistryValueKind;
using W32 = Dart.Core.SystemIntegration.Win32Native;

namespace Dart.Core.SystemIntegration;

public sealed partial class SystemProxyService(AppStore store) : IDisposable {
    private const string SubKey = @"Software\Microsoft\Windows\CurrentVersion\Internet Settings";
    private sealed record LiveOwnership(string Server, ProxyRegistrySnapshot? Restore);

    private readonly SemaphoreSlim _queue = new(1, 1);
    private readonly Lock _gate = new();
    private volatile bool _shuttingDown;
    private volatile LiveOwnership? _live;
    private CancellationTokenSource? _guardCts;

    [GeneratedRegex(@"^127\.0\.0\.1:\d{1,5}$")] private static partial Regex LoopbackServerRegex();
    private static RegistryKey? OpenKey(bool w, bool create = false) =>
        Registry.CurrentUser.OpenSubKey(SubKey, w) ?? (create ? Registry.CurrentUser.CreateSubKey(SubKey, true) : null);
    private static bool EqI(string? a, string? b) => string.Equals(a?.Trim(), b?.Trim(), IC);
    private static void SetDword(RegistryKey k, int v) => k.SetValue("ProxyEnable", v, Rvk.DWord);
    private static bool TryInt(ProxyRegistryValue v, out int n) =>
        (n = 0) == 0 && v.Exists && int.TryParse(v.Value, NumberStyles.Integer, Ci.InvariantCulture, out n);
    private static bool IsEnabled(ProxyRegistryValue v) => TryInt(v, out var n) && n == 1;
    private static bool ValEq(ProxyRegistryValue a, ProxyRegistryValue b) =>
        a.Exists == b.Exists && (!a.Exists || EqI(a.Value, b.Value));
    private static ProxyRegistryValue ReadVal(RegistryKey k, string n) =>
        k.GetValue(n) is { } v ? new() { Exists = true, Value = Convert.ToString(v, Ci.InvariantCulture) } : new();
    private void ClearOwnership() => store.SetSystemProxyOwnership(null, null);
    public void BeginShutdown() { lock (_gate) _shuttingDown = true; StopGuard(); }
    public void StopGuard() { if (Interlocked.Exchange(ref _guardCts, null) is { } o) { o.Cancel(); o.Dispose(); } }
    public void Dispose() { BeginShutdown(); _queue.Dispose(); }
    public static bool IsProxyActiveFor(int port) =>
        ReadSnapshot() is var s && IsEnabled(s.Enable) && s.Server.Exists && EqI(s.Server.Value, $"127.0.0.1:{port}");
    private async Task<T> WithQueueAsync<T>(Func<T> body, CancellationToken ct = default) {
        await CA(_queue.WaitAsync(ct)); try { return body(); } finally { _queue.Release(); }
    }

    public async Task HealStaleProxyOnBootAsync() {
        var (owned, restore) = store.GetSystemProxyOwnership();
        if (string.IsNullOrWhiteSpace(owned) || !LoopbackServerRegex().IsMatch(owned.Trim())) {
            if (owned != null || restore != null) ClearOwnership(); return;
        }
        try { await CA(DisableIfOursAsync(owned, restore, restoreInterrupted: true)); }
        catch { DisableSyncIfOurs(owned); } finally { ClearOwnership(); }
    }

    public Task<bool> EnableOwnedProxyAsync(int port, CancellationToken ct = default) =>
        _shuttingDown ? Task.FromResult(false) : WithQueueAsync(() => {
            if (_shuttingDown) return false;
            var (server, snap) = ($"127.0.0.1:{port}", ReadSnapshot());
            var (exOwned, exRestore) = store.GetSystemProxyOwnership();
            var reuse = exRestore != null && !string.IsNullOrWhiteSpace(exOwned)
                && ((snap.Server.Exists && EqI(snap.Server.Value, exOwned)) || EqI(exOwned, server));
            var restore = reuse ? exRestore! : snap; restore.OwnedServer = server;
            if (!EqI(exOwned, server) || exRestore == null) store.SetSystemProxyOwnership(server, restore);
            try {
                lock (_gate) {
                    if (_shuttingDown) { _live = null; ClearOwnership(); return false; }
                    _live = new(server, restore);
                    WriteRegistry(k => {
                        SetDword(k, 0); k.SetValue("ProxyServer", server, Rvk.String);
                        k.SetValue("ProxyOverride", AppConstants.DefaultProxyBypass, Rvk.String); SetDword(k, 1);
                    }, create: true);
                }
                return true;
            } catch { lock (_gate) { _live = null; Try(() => RestoreSnapshot(restore)); } Try(ClearOwnership); throw; }
        }, ct);

    public Task DisableOwnedProxyAsync() => WithQueueAsync(() => {
        var (owned, restore) = store.GetSystemProxyOwnership(); DisableLocked(owned, restore, false);
        if (!string.IsNullOrWhiteSpace(owned)) ClearOwnership(); return 0;
    });
    public Task<bool> DisableIfOursAsync(string server, ProxyRegistrySnapshot? restore, bool restoreInterrupted) =>
        WithQueueAsync(() => DisableLocked(server, restore, restoreInterrupted));
    private bool DisableLocked(string? server, ProxyRegistrySnapshot? restore, bool interrupted) {
        lock (_gate) { _live = null; return !string.IsNullOrWhiteSpace(server) && DisableCore(server, restore, interrupted); }
    }

    private static bool DisableCore(string server, ProxyRegistrySnapshot? restore, bool restoreInterrupted) {
        var cur = ReadSnapshot();
        var hit = (cur.Server.Exists && EqI(cur.Server.Value, server)) || (restoreInterrupted && restore != null
            && !IsEnabled(cur.Enable) && ValEq(cur.Server, restore.Server) && ValEq(cur.Override, restore.Override));
        if (!hit) return false;
        if (restore != null) RestoreSnapshot(restore); else if (IsEnabled(cur.Enable)) WriteRegistry(static k => SetDword(k, 0));
        return true;
    }

    public void RestoreSyncIfOursEmergency(bool clearStoreOwnership = false) {
        LiveOwnership? live;
        lock (_gate) {
            _shuttingDown = true; live = Interlocked.Exchange(ref _live, null);
            if (live != null && !string.IsNullOrWhiteSpace(live.Server))
                try { DisableCore(live.Server, live.Restore, true); } catch { DisableSyncIfOurs(live.Server); }
        }
        if (clearStoreOwnership && live != null) Try(ClearOwnership);
    }

    public static void DisableSyncIfOurs(string? server) {
        if (string.IsNullOrWhiteSpace(server)) return;
        Try(() => WriteRegistry(k => {
            if (EqI(Convert.ToString(k.GetValue("ProxyServer"), Ci.InvariantCulture), server)) SetDword(k, 0);
        }));
    }

    public static ProxyRegistrySnapshot ReadSnapshot() {
        var s = new ProxyRegistrySnapshot();
        Try(() => {
            using var k = OpenKey(false);
            if (k != null) {
                s.Enable = ReadVal(k, "ProxyEnable"); s.Server = ReadVal(k, "ProxyServer"); s.Override = ReadVal(k, "ProxyOverride");
            }
        });
        return s;
    }

    public void StartGuard(Func<(bool ShouldGuard, int Port)> stateProvider) {
        StopGuard(); var tok = (_guardCts = new CancellationTokenSource()).Token;
        _ = Task.Run(async () => {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
            while (await timer.WaitForNextTickAsync(tok) && !_shuttingDown) {
                var (shouldGuard, port) = stateProvider();
                if (!shouldGuard || IsProxyActiveFor(port)) continue;
                await TryAsync(async () => {
                    await EnableOwnedProxyAsync(port, tok); if (!stateProvider().ShouldGuard) await DisableOwnedProxyAsync();
                });
            }
        }, tok);
    }

    public static void NotifyWinInetRefresh() => Try(static () => {
        W32.InternetSetOptionW(0, W32.INTERNET_OPTION_SETTINGS_CHANGED, 0, 0);
        W32.InternetSetOptionW(0, W32.INTERNET_OPTION_REFRESH, 0, 0);
    });

    private static void WriteRegistry(Action<RegistryKey> write, bool create = false) {
        using var k = OpenKey(true, create); if (k == null) return;
        write(k); NotifyWinInetRefresh();
    }

    private static void RestoreSnapshot(ProxyRegistrySnapshot r) => WriteRegistry(k => {
        SetDword(k, 0);
        static void Put(RegistryKey reg, string n, ProxyRegistryValue v) {
            if (v.Exists && v.Value != null) reg.SetValue(n, v.Value, Rvk.String); else reg.DeleteValue(n, false);
        }
        Put(k, "ProxyServer", r.Server); Put(k, "ProxyOverride", r.Override);
        if (TryInt(r.Enable, out var en)) SetDword(k, en); else k.DeleteValue("ProxyEnable", false);
    });
}
