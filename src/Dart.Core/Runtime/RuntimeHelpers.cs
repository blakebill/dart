using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Dart.Core.Converter;
using Dart.Core.Models;
using Dart.Core.Parsers;
using Dart.Core.Storage;
using static Dart.Core.Models.Rt;

namespace Dart.Core.Runtime;

/// <summary>
/// Shared cross-cutting host operations used by extracted mutation services
/// (RuleService, SubscriptionNodeService, ProfileActivationService, BackupRestoreService).
/// All members are invoked strictly outside AppStore._gate and must not re-enter CoreLifecycleLane.
/// </summary>
internal interface IMutationServiceHost {
    bool IsEnglish { get; }
    void MarkSavedPendingStartIfStopped();
    void RefreshRecoverySummary();
    void RaiseStateChanged();
    void Log(string message);
    long BeginTxLog(string operation, string? resourceId = null);
    void EndTxLog(long txId, string operation, OperationResultStatus status, long elapsedMs, string? detail = null);
}

public abstract class MutationServiceBase {
    private readonly IMutationServiceHost? _host;
    internal MutationServiceBase(IMutationServiceHost? host) => _host = host;

    protected bool IsEn => _host?.IsEnglish ?? true;
    protected string Msg(string en, string zh) => IsEn ? en : zh;
    protected void Log(string message) => _host?.Log(message);
    protected void MarkSavedPendingStartIfStopped() => _host?.MarkSavedPendingStartIfStopped();
    protected void RefreshRecoverySummarySnapshot() => _host?.RefreshRecoverySummary();
    protected void RaiseStateChanged() => _host?.RaiseStateChanged();
    protected long BeginTxLog(string operation, string? resourceId = null) => _host?.BeginTxLog(operation, resourceId) ?? 0;
    protected void EndTxLog(
        long txId, string operation, OperationResultStatus status, long elapsedMs, string? detail = null) =>
        _host?.EndTxLog(txId, operation, status, elapsedMs, detail);

    [DoesNotReturn]
    protected static void ThrowRefreshCommitFailure(
        RefreshCommitStatus status, string entityLabel, string lane, CancellationToken ct) =>
        throw status switch {
            RefreshCommitStatus.Deleted or RefreshCommitStatus.Replaced =>
                new KeyNotFoundException($"{entityLabel} was deleted or replaced during update."),
            RefreshCommitStatus.SourceChanged or RefreshCommitStatus.ContentSuperseded =>
                new OperationSupersededException(lane, ct),
            _ => new InvalidOperationException($"{entityLabel} refresh commit failed ({status}).")
        };

    protected async Task<T> RunRefreshWithTxLogAsync<T>(string operation, string resourceId, Func<Task<T>> work) {
        var (txId, sw) = (BeginTxLog(operation, resourceId), Stopwatch.StartNew());
        try {
            var result = await CA(work());
            EndTxLog(txId, operation, OperationResultStatus.Succeeded, sw.ElapsedMilliseconds);
            return result;
        } catch (OperationSupersededException ex) {
            EndTxLog(txId, operation, OperationResultStatus.Superseded, sw.ElapsedMilliseconds, ex.Message);
            throw;
        } catch (OperationCanceledException ex) {
            EndTxLog(txId, operation, OperationResultStatus.Cancelled, sw.ElapsedMilliseconds, ex.Message);
            throw;
        } catch (Exception ex) {
            EndTxLog(txId, operation,
                ex is OperationRecoveryException ore ? ore.Status : OperationResultStatus.FailedWithoutChange,
                sw.ElapsedMilliseconds, ex.Message);
            throw;
        }
    }
}

public enum CoreRuntimeState { Stopped, Starting, Running, Reloading, Restarting, Stopping, Recovering, Faulted }
public enum RuntimeConsistencyState { Synced, Applying, SavedPendingStart, SavedNotApplied, RolledBack, RecoveryRequired, Unknown }
public enum OperationResultStatus { Succeeded, FailedWithoutChange, FailedAndRolledBack, FailedWithRecoveryRequired, Cancelled, Superseded }

internal sealed record DeferredRefreshMutation(
    bool AffectsRuntime,
    Func<bool> TryRollback,
    Func<Task>? OnApplied = null,
    Func<Task>? OnCommittedWithoutReload = null);

public static class TransactionIdGenerator {
    private static long _next;
    public static long Next() => Interlocked.Increment(ref _next);
}

internal sealed class KeyedRefreshCancellationRegistry {
    private readonly Lock _gate = new();
    private readonly Dictionary<string, List<CancellationTokenSource>> _tokens = new(ScOrd);

    public CancellationTokenSource Register(string id, Func<bool> isShuttingDown, CancellationToken ct) {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var cancelNow = false;
        lock (_gate) {
            if (isShuttingDown()) cancelNow = true;
            else {
                if (!_tokens.TryGetValue(id, out var list)) _tokens[id] = list = [];
                list.Add(cts);
            }
        }
        if (cancelNow) Try(cts.Cancel);
        return cts;
    }
    public void Unregister(string id, CancellationTokenSource cts) {
        lock (_gate)
            if (_tokens.TryGetValue(id, out var list) && list.Remove(cts) && list.Count == 0) _tokens.Remove(id);
    }
    public void Cancel(string? id = null) {
        List<CancellationTokenSource>? toCancel = null;
        lock (_gate) {
            if (id != null) {
                if (_tokens.Remove(id, out var list)) toCancel = list;
            } else if (_tokens.Count > 0) {
                toCancel = [];
                foreach (var list in _tokens.Values) toCancel.AddRange(list);
                _tokens.Clear();
            }
        }
        if (toCancel != null) foreach (var cts in toCancel) Try(cts.Cancel);
    }
}

public sealed class ProfileVersionConflictException(string profileId, string message) : InvalidOperationException(message) {
    public string ProfileId { get; } = profileId;
}
public sealed class OperationRecoveryException(
    string message, OperationResultStatus status, Exception primaryException, Exception? recoveryException = null)
    : InvalidOperationException(message, primaryException) {
    public OperationResultStatus Status { get; } = status;
    public Exception? RecoveryException { get; } = recoveryException;
}
public sealed class OperationSupersededException : OperationCanceledException {
    private static string Msg(string lane) => $"Operation on lane '{lane}' was superseded by a newer request.";
    public OperationSupersededException(string lane, CancellationToken token = default) : base(Msg(lane), token) { }
    public OperationSupersededException(string lane, Exception innerException, CancellationToken token = default)
        : base(Msg(lane), innerException, token) { }
}

public sealed class OperationCoordinator : IDisposable {
    internal sealed class CtsSlot : IDisposable {
        private readonly Lock _gate = new();
        private readonly CancellationTokenSource _cts = new();
        private bool _disposed;
        public CancellationToken Token => _cts.Token;
        public bool IsCancellationRequested => _cts.IsCancellationRequested;
        public Task TryCancelAsync() {
            lock (_gate)
                return _disposed || _cts.IsCancellationRequested ? Task.CompletedTask : Try(_cts.CancelAsync, Task.CompletedTask);
        }
        public void TryCancelSync() { lock (_gate) if (!_disposed && !_cts.IsCancellationRequested) Try(_cts.Cancel); }
        public void Dispose() {
            lock (_gate) {
                if (_disposed) return;
                _disposed = true;
                _cts.Dispose();
            }
        }
    }
    internal sealed class LaneState : IDisposable {
        public readonly Lock Gate = new();
        public readonly SemaphoreSlim Semaphore = new(1, 1);
        public readonly List<CtsSlot> ActiveSlots = [];
        public int PendingCount;
        public List<CtsSlot>? DetachAllSlots() {
            lock (Gate) {
                if (ActiveSlots.Count == 0) return null;
                List<CtsSlot> copy = [.. ActiveSlots];
                ActiveSlots.Clear();
                return copy;
            }
        }
        public void Dispose() {
            if (DetachAllSlots() is { } slots) foreach (var s in slots) s.TryCancelSync();
            Semaphore.Dispose();
        }
    }
    public sealed class ExclusiveLaneGuard : IDisposable {
        private readonly LaneState _state;
        internal readonly CtsSlot Slot;
        private readonly CancellationTokenSource _linked;
        private int _released;
        internal ExclusiveLaneGuard(LaneState s, CtsSlot sl, CancellationTokenSource lk) => (_state, Slot, _linked) = (s, sl, lk);
        public CancellationToken Token => _linked.Token;
        public void Dispose() {
            if (Interlocked.Exchange(ref _released, 1) != 0) return;
            Try(() => _state.Semaphore.Release());
            lock (_state.Gate) _state.ActiveSlots.Remove(Slot);
            _linked.Dispose();
            Slot.Dispose();
            Interlocked.Decrement(ref _state.PendingCount);
        }
    }

    private readonly ConcurrentDictionary<string, LaneState> _lanes = new(ScOrd);
    private readonly CancellationTokenSource _shutdownCts = new();
    private volatile bool _disposed;
    public CancellationToken ShutdownToken => _shutdownCts.Token;
    public bool IsLaneBusy(string lane) => _lanes.TryGetValue(lane, out var s) && Volatile.Read(ref s.PendingCount) > 0;
    public Task CancelLaneAsync(string lane) =>
        _lanes.TryGetValue(lane, out var s) ? CancelSlotsAsync(s.DetachAllSlots()) : Task.CompletedTask;
    public Task<T> RunLatestAsync<T>(string lane, Func<CancellationToken, Task<T>> work, CancellationToken ct = default) =>
        RunCoreAsync(lane, work, true, true, ct);
    public Task RunLatestAsync(string lane, Func<CancellationToken, Task> work, CancellationToken ct = default) =>
        RunExclusiveAsync(lane, work, true, true, ct);
    public Task RunExclusiveAsync(
        string lane, Func<CancellationToken, Task> work, bool cancelInFlight = false, bool linkShutdown = true,
        CancellationToken ct = default) =>
        RunCoreAsync<int>(lane, async t => {
            await CA(work(t));
            return 0;
        }, cancelInFlight, linkShutdown, ct);
    public Task<ExclusiveLaneGuard?> AcquireCancellableGuardAsync(
        string lane, bool cancelInFlight = false, int timeoutMs = Timeout.Infinite, CancellationToken ct = default) =>
        AcquireGuardCoreAsync(lane, cancelInFlight, true, timeoutMs, false, ct);
    private static async Task CancelSlotsAsync(List<CtsSlot>? slots) {
        if (slots is not { Count: > 0 }) return;
        var tasks = new Task[slots.Count];
        for (var i = slots.Count - 1; i >= 0; i--) tasks[i] = TryAsync(slots[i].TryCancelAsync);
        await CA(Task.WhenAll(tasks));
    }
    private bool IsSuperseded(CtsSlot slot, CancellationToken extCt, bool linkShutdown) =>
        slot.IsCancellationRequested && !extCt.IsCancellationRequested && (!linkShutdown || !_shutdownCts.IsCancellationRequested);
    public async Task BeginShutdownAsync() {
        if (_disposed) return;
        await CA(TryAsync(_shutdownCts.CancelAsync));
        foreach (var s in _lanes.Values) await CA(CancelSlotsAsync(s.DetachAllSlots()));
    }
    private async Task<ExclusiveLaneGuard?> AcquireGuardCoreAsync(
        string lane, bool cancelInFlight, bool linkShutdown, int timeoutMs, bool throwOnSuperseded, CancellationToken ct) {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var state = _lanes.GetOrAdd(lane, static _ => new LaneState());
        Interlocked.Increment(ref state.PendingCount);
        var slot = new CtsSlot();
        CancellationTokenSource? linked = null;
        var acquired = false;
        try {
            List<CtsSlot>? prev = null;
            lock (state.Gate) {
                if (cancelInFlight && state.ActiveSlots.Count > 0) {
                    prev = [.. state.ActiveSlots];
                    state.ActiveSlots.Clear();
                }
                state.ActiveSlots.Add(slot);
            }
            await CA(CancelSlotsAsync(prev));
            linked = linkShutdown
                ? CancellationTokenSource.CreateLinkedTokenSource(slot.Token, ct, _shutdownCts.Token)
                : CancellationTokenSource.CreateLinkedTokenSource(slot.Token, ct);
            try { acquired = await CA(state.Semaphore.WaitAsync(timeoutMs, linked.Token)); } catch (OperationCanceledException ex) when (throwOnSuperseded && IsSuperseded(slot, ct, linkShutdown)) {
                throw new OperationSupersededException(lane, ex, slot.Token);
            }
            return acquired ? new ExclusiveLaneGuard(state, slot, linked) : null;
        } finally {
            if (!acquired) {
                lock (state.Gate) state.ActiveSlots.Remove(slot);
                linked?.Dispose();
                slot.Dispose();
                Interlocked.Decrement(ref state.PendingCount);
            }
        }
    }
    private async Task<T> RunCoreAsync<T>(
        string lane, Func<CancellationToken, Task<T>> work, bool cancelInFlight, bool linkShutdown, CancellationToken ct) {
        using var g = (await CA(AcquireGuardCoreAsync(lane, cancelInFlight, linkShutdown, Timeout.Infinite, true, ct)))!;
        if (g.Slot.IsCancellationRequested) throw new OperationSupersededException(lane, g.Slot.Token);
        try { return await CA(work(g.Token)); } catch (OperationCanceledException ex) when (IsSuperseded(g.Slot, ct, linkShutdown)) {
            throw new OperationSupersededException(lane, ex, g.Slot.Token);
        }
    }
    public void Dispose() {
        if (_disposed) return;
        _disposed = true;
        Try(_shutdownCts.Cancel);
        foreach (var s in _lanes.Values) s.Dispose();
        _lanes.Clear();
        _shutdownCts.Dispose();
    }
}

public sealed class AutoNodeSelector {
    public const int DefaultSwitchToleranceMs = 30;
    public const double DefaultSwitchToleranceRatio = 0.15;
    public const long DefaultSampleTtlMs = 300_000;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, (int? DelayMs, long ObservedAtMs)> _samples = new(ScOrd);
    private int _cursor;

    public void Reset() {
        lock (_gate) { _samples.Clear(); _cursor = 0; }
    }
    public void RecordSamples(IEnumerable<(string Name, int? Delay)> samples, long nowMs) {
        lock (_gate) foreach (var (n, d) in samples) if (HasText(n)) _samples[n] = (d is > 0 ? d : null, nowMs);
    }
    public List<string> BuildProbeBatch(
        IReadOnlyList<string> routableNodes, string? currentNode, string? pinnedNode,
        bool forceAll, int? maxBatchOverride = null) {
        var count = routableNodes.Count;
        if (count == 0) return [];
        var def = forceAll || count <= 16 ? count : Math.Max(16, (count + 9) / 10);
        var size = !forceAll && maxBatchOverride is > 0 ? Math.Min(count, maxBatchOverride.Value) : def;
        var batch = new List<string>(size + 2);
        HashSet<string> seen = new(ScOrd);
        foreach (var p in (ReadOnlySpan<string?>)[currentNode, pinnedNode])
            if (HasText(p) && routableNodes.Contains(p, ScOrd) && seen.Add(p)) batch.Add(p);
        lock (_gate) {
            if (_cursor >= count) _cursor = 0;
            var inspected = 0;
            while (batch.Count < size && inspected < count)
                if (routableNodes[(_cursor + inspected++) % count] is var c && seen.Add(c)) batch.Add(c);
            _cursor = (_cursor + Math.Max(1, inspected)) % count;
        }
        return batch;
    }
    public string? ChooseTargetNode(
        IReadOnlyList<string> routableNodes, string? currentNode, long nowMs,
        int toleranceMs = DefaultSwitchToleranceMs, double toleranceRatio = DefaultSwitchToleranceRatio,
        long sampleTtlMs = DefaultSampleTtlMs) {
        if (routableNodes.Count == 0) return null;
        lock (_gate) {
            string? best = null;
            int bestDelay = int.MaxValue;
            int? curDelay = null;
            foreach (var name in routableNodes) {
                if (!_samples.TryGetValue(name, out var s) || nowMs - s.ObservedAtMs > sampleTtlMs) continue;
                if (!string.IsNullOrEmpty(currentNode) && Eq(name, currentNode)) curDelay = s.DelayMs;
                if (s.DelayMs is > 0 and var d && d < bestDelay) (bestDelay, best) = (d, name);
            }
            return best == null || curDelay is not > 0 || Eq(best, currentNode)
                || bestDelay + Math.Max(toleranceMs, (int)Math.Round(curDelay.Value * toleranceRatio)) <= curDelay.Value
                ? best : currentNode;
        }
    }
}

public enum LogWindowSyncKind { Clear, AppendTail, PrependHead, SlideRingBuffer, FullRebind }
public readonly record struct LogWindowSlice(int WindowStart, int VisibleCount, int HiddenEarlierCount);
public readonly record struct LogWindowSyncPlan(
    LogWindowSyncKind Kind, int RemoveFromHeadCount = 0, int PrependCount = 0, int AppendFromOffset = 0);

public static class LogWindowPlanner {
    public static LogWindowSlice ComputeSlice(int totalCount, int visibleLimit) => totalCount <= 0 ? new(0, 0, 0)
        : Math.Max(0, totalCount - Math.Max(1, visibleLimit)) is var st ? new(st, totalCount - st, st) : default;
    public static LogWindowSyncPlan PlanSync(
        IReadOnlyList<long> currentSequences, IReadOnlyList<LogEntry> entries,
        int windowStart, int visibleCount, bool sameFilterAndStyle) {
        if (visibleCount <= 0) return new(LogWindowSyncKind.Clear);
        var n = currentSequences.Count;
        if (!sameFilterAndStyle || n == 0) return new(LogWindowSyncKind.FullRebind);
        long c0 = currentSequences[0], cL = currentSequences[^1];
        long n0 = entries[windowStart].Sequence, nL = entries[windowStart + visibleCount - 1].Sequence;
        if (visibleCount >= n && c0 == n0 && cL == entries[windowStart + n - 1].Sequence)
            return new(LogWindowSyncKind.AppendTail, AppendFromOffset: n);
        if (visibleCount > n && visibleCount - n is var pre && c0 == entries[windowStart + pre].Sequence && cL == nL)
            return new(LogWindowSyncKind.PrependHead, PrependCount: pre);
        if (n0 > c0 && n0 <= cL) {
            for (var sh = 1; sh < n; sh++) {
                if (currentSequences[sh] != n0) continue;
                var ov = n - sh;
                if (ov <= visibleCount && cL == entries[windowStart + ov - 1].Sequence)
                    return new(LogWindowSyncKind.SlideRingBuffer, RemoveFromHeadCount: sh, AppendFromOffset: ov);
                break;
            }
        }
        return new(LogWindowSyncKind.FullRebind);
    }

    public static string FormatEntriesForExport(IReadOnlyList<LogEntry> entries, Func<string?, string>? redact = null) {
        if (entries.Count == 0) return string.Empty;
        var sb = new StringBuilder(entries.Count * 72);
        for (var i = 0; i < entries.Count; i++) {
            if (i > 0) sb.AppendLine();
            var e = entries[i];
            var line = redact != null ? redact(e.Line) : e.Line;
            sb.Append('[').Append(e.Timestamp.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture))
              .Append("] [").Append(e.Level.ToUpperInvariant()).Append("] ").Append(line);
        }
        return sb.ToString();
    }
}

public sealed class RuleDisplayItem(int index, string type, string payload, string target) {
    public int Index { get; } = index;
    public string TypeUpper { get; } = type.ToUpperInvariant();
    public string Payload { get; } = payload;
    public string Target { get; } = target;
    public byte CategoryId { get; } = target.Trim().ToLowerInvariant() switch {
        "direct" => 1,
        "reject" or "reject-drop" or "block" => 2,
        _ => 0
    };
}

public static class LiveRuleLoader {
    public static bool ShouldLoadAuthoritativeLiveRules(string? activeSubTab) =>
        string.Equals(activeSubTab, "live", StringComparison.Ordinal);

    public static RuleDisplayItem ParseRawRuleLine(int index, string raw) {
        if (ProxyProtocolCatalog.TrySplitClashRule(raw, out var type, out var payload, out var target, out _))
            return new(index, type, string.IsNullOrEmpty(payload) ? "-" : payload, target);
        var p = raw.Split(',', StringSplitOptions.TrimEntries);
        return p.Length >= 3 ? new(index, p[0], p[1], p[2]) : p.Length == 2 ? new(index, p[0], "-", p[1]) : new(index, "RULE", raw, "-");
    }

    public static Task<(List<RuleDisplayItem> Items, bool IsLive)> LoadAuthoritativeAsync(
        bool isCoreRunning,
        Func<CancellationToken, Task<List<ClashRuleItem>>> getLiveRulesAsync,
        Func<Task<(HydratedSubscription Profile, BuiltCoreConfig Built)>> buildCurrentConfigAsync,
        CancellationToken ct = default) =>
        Task.Run(async () => {
            ct.ThrowIfCancellationRequested();
            if (isCoreRunning) {
                try {
                    var liveRules = await getLiveRulesAsync(ct).ConfigureAwait(false);
                    ct.ThrowIfCancellationRequested();
                    if (liveRules.Count > 0) {
                        var liveItems = new List<RuleDisplayItem>(liveRules.Count);
                        for (var i = 0; i < liveRules.Count; i++) {
                            if ((i & 255) == 0) ct.ThrowIfCancellationRequested();
                            var r = liveRules[i];
                            liveItems.Add(new(i + 1, r.Type, r.Payload, r.Proxy));
                        }
                        return (liveItems, true);
                    }
                } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
                    throw;
                } catch { }
            }
            ct.ThrowIfCancellationRequested();
            try {
                var (_, built) = await buildCurrentConfigAsync().ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                var builtItems = new List<RuleDisplayItem>(built.Rules.Count);
                for (var i = 0; i < built.Rules.Count; i++) {
                    if ((i & 255) == 0) ct.ThrowIfCancellationRequested();
                    builtItems.Add(ParseRawRuleLine(i + 1, built.Rules[i]));
                }
                return (builtItems, false);
            } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
                throw;
            } catch {
                return (new List<RuleDisplayItem>(), false);
            }
        }, ct);
}

public static class ConnectionAnalytics {
    private enum SortField { Time, DownRate, UpRate, DownTotal, UpTotal, Duration }
    private static ReadOnlySpan<ConnectionItem> AsSpan(IEnumerable<ConnectionItem> src) => src switch {
        List<ConnectionItem> list => CollectionsMarshal.AsSpan(list),
        ConnectionItem[] arr => arr,
        _ => CollectionsMarshal.AsSpan([.. src])
    };
    public static string GetProcessName(ConnectionItem c) => c.CachedProcessName ??=
        (HasText(c.Metadata.Process) ? c.Metadata.Process : c.Metadata.ProcessPath) is var r && HasText(r)
            ? Path.GetFileName(r.Trim()) : "";
    public static string GetHostOrIp(ConnectionItem c) =>
        c.CachedHostOrIp ??= HasText(c.Metadata.Host) ? c.Metadata.Host.Trim() : c.Metadata.DestinationIp.Trim();
    internal static long EnsureStartTicks(ConnectionItem c) => c.StartTicks != long.MinValue ? c.StartTicks
        : c.StartTicks = HasText(c.Start) && DateTimeOffset.TryParse(c.Start, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var dto) ? dto.UtcTicks : 0L;
    public static long GetDurationSeconds(ConnectionItem c, DateTimeOffset nowUtc) => GetDurationSeconds(c, nowUtc.UtcTicks);
    private static long GetDurationSeconds(ConnectionItem c, long nowTicks) => EnsureStartTicks(c) is <= 0 ? 0 : Math.Max(0,
        ((c.ClosedAtUnixMs > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(c.ClosedAtUnixMs).UtcTicks : nowTicks) - c.StartTicks)
        / TimeSpan.TicksPerSecond);
    public static string FormatDuration(long seconds) => Math.Max(0, seconds) switch {
        < 60 and var s => $"{s}s",
        < 3600 and var s => $"{s / 60}m {s % 60:00}s",
        var s => $"{s / 3600}h {s % 3600 / 60:00}m"
    };
    private static int CompareStart(ConnectionItem a, ConnectionItem b) => EnsureStartTicks(a).CompareTo(EnsureStartTicks(b))
        is not 0 and var c ? c : string.CompareOrdinal(a.Start ?? "", b.Start ?? "");
    private static int CompareTime(ConnectionItem a, ConnectionItem b) => CompareStart(a, b) is not 0 and var c ? c
        : a.ClosedAtUnixMs > 0 && b.ClosedAtUnixMs > 0 ? a.ClosedAtUnixMs.CompareTo(b.ClosedAtUnixMs)
        : a.ClosedAtUnixMs == b.ClosedAtUnixMs ? 0 : a.ClosedAtUnixMs == 0 ? 1 : -1;
    public static string ClassifyRoute(ConnectionItem c) {
        if (c.CachedRoute != null) return c.CachedRoute;
        var chains = CollectionsMarshal.AsSpan(c.Chains);
        for (var i = 0; i <= chains.Length; i++) {
            var tok = i < chains.Length ? chains[i] : c.Rule;
            if (Blank(tok)) continue;
            var t = tok.AsSpan().Trim();
            if (t.Equals("reject", IC) || t.Equals("reject-drop", IC) || t.Equals("block", IC)) return c.CachedRoute = "reject";
            if (t.Equals("direct", IC)) return c.CachedRoute = "direct";
        }
        return c.CachedRoute = "proxy";
    }
    public static string GetPrimaryOutbound(ConnectionItem c) {
        if (c.CachedOutbound != null) return c.CachedOutbound;
        foreach (var ch in CollectionsMarshal.AsSpan(c.Chains)) if (HasText(ch)) return c.CachedOutbound = ch.Trim();
        return c.CachedOutbound = ClassifyRoute(c) switch { "direct" => "DIRECT", "reject" => "REJECT", _ => "-" };
    }
    public static bool MatchesFilters(
        ConnectionItem c, string query, string netFilter, string routeFilter, string outboundFilter) {
        var m = c.Metadata;
        if ((!string.IsNullOrEmpty(netFilter) && !EqIc(m.Network, netFilter))
            || (!string.IsNullOrEmpty(routeFilter) && ClassifyRoute(c) != routeFilter)) return false;
        var chains = CollectionsMarshal.AsSpan(c.Chains);
        if (!string.IsNullOrEmpty(outboundFilter)) {
            var ok = chains.Length == 0 && EqIc(GetPrimaryOutbound(c), outboundFilter);
            for (var i = 0; i < chains.Length && !ok; i++)
                ok = chains[i].AsSpan().Trim().Equals(outboundFilter, IC);
            if (!ok) return false;
        }
        if (string.IsNullOrEmpty(query) || m.Host.Contains(query, IC) || m.DestinationIp.Contains(query, IC)
            || m.DestinationPort.Contains(query, IC) || m.SourceIp.Contains(query, IC) || m.Process.Contains(query, IC)
            || m.ProcessPath.Contains(query, IC) || c.Rule.Contains(query, IC) || c.RulePayload.Contains(query, IC)) return true;
        foreach (var ch in chains) if (ch.Contains(query, IC)) return true;
        return false;
    }
    public static List<ConnectionItem> SortConnections(
        IEnumerable<ConnectionItem> items, string sortBy, bool descending, DateTimeOffset nowUtc) {
        List<ConnectionItem> list = items is List<ConnectionItem> src ? new(src) : [.. items];
        if (list.Count <= 1) return list;
        var span = CollectionsMarshal.AsSpan(list);
        foreach (var item in span) if (item.StartTicks == long.MinValue) EnsureStartTicks(item);
        span.Sort(new ConnectionComparer(sortBy switch {
            "downRate" => SortField.DownRate,
            "upRate" => SortField.UpRate,
            "downTotal" => SortField.DownTotal,
            "upTotal" => SortField.UpTotal,
            "duration" => SortField.Duration,
            _ => SortField.Time
        }, descending, nowUtc.UtcTicks));
        return list;
    }
    public static List<(string Name, int Count)> CollectDistinctOutbounds(IEnumerable<ConnectionItem> items) {
        Dictionary<string, (string Name, int Count)> counts = new(ScIc);
        foreach (var c in AsSpan(items)) {
            var ob = GetPrimaryOutbound(c);
            if (Blank(ob) || ob == "-") continue;
            ref var e = ref CollectionsMarshal.GetValueRefOrAddDefault(counts, ob, out var ex);
            e = ex ? (e.Name, e.Count + 1) : (ob, 1);
        }
        List<(string Name, int Count)> res = [.. counts.Values];
        CollectionsMarshal.AsSpan(res).Sort(static (a, b) =>
            b.Count != a.Count ? b.Count.CompareTo(a.Count) : ScIc.Compare(a.Name, b.Name));
        return res;
    }
    public static (List<ConnectionGroupStat> Groups, int MatchedCount, int TcpCount, int UdpCount) AggregateWithCounts(
        IEnumerable<ConnectionItem> activeRows, IEnumerable<ConnectionItem> closedRows, bool includeClosed,
        string groupBy, string query, string netFilter, string routeFilter, string outboundFilter) {
        var closedSpan = includeClosed ? AsSpan(closedRows) : default;
        var seen = !closedSpan.IsEmpty ? new HashSet<string>(ScOrd) : null;
        Dictionary<string, ConnectionGroupStat> buckets = new(32, ScIc);
        var mode = groupBy switch { "host" => 1, "rule" => 2, "process" => 3, _ => 0 };
        var hasFilter = !string.IsNullOrEmpty(query) || !string.IsNullOrEmpty(netFilter)
            || !string.IsNullOrEmpty(routeFilter) || !string.IsNullOrEmpty(outboundFilter);
        long grand = 0;
        int matched = 0, tcp = 0, udp = 0;
        void Process(ReadOnlySpan<ConnectionItem> rows) {
            foreach (var c in rows) {
                if ((seen != null && !string.IsNullOrEmpty(c.Id) && !seen.Add(c.Id))
                    || (hasFilter && !MatchesFilters(c, query, netFilter, routeFilter, outboundFilter))) continue;
                matched++;
                if (EqIc(c.Metadata.Network, "tcp")) tcp++;
                else if (EqIc(c.Metadata.Network, "udp")) udp++;
                var key = (mode switch {
                    1 => GetHostOrIp(c),
                    2 => c.Rule.Trim(),
                    3 => GetProcessName(c),
                    _ => GetPrimaryOutbound(c)
                }) ?? "";
                ref var st = ref CollectionsMarshal.GetValueRefOrAddDefault(buckets, key, out var ex);
                if (!ex) st = new() { Key = key, DisplayName = key };
                st!.ConnectionCount++;
                if (c.ClosedAtUnixMs == 0) {
                    st.ActiveCount++;
                    st.DownloadRate += c.DownloadRate;
                    st.UploadRate += c.UploadRate;
                }
                st.Download += c.Download;
                st.Upload += c.Upload;
                grand += c.Download + c.Upload;
            }
        }
        Process(AsSpan(activeRows));
        if (!closedSpan.IsEmpty) Process(closedSpan);
        List<ConnectionGroupStat> res = [.. buckets.Values];
        var span = CollectionsMarshal.AsSpan(res);
        span.Sort(static (a, b) => (b.Download + b.Upload).CompareTo(a.Download + a.Upload) is not 0 and var c1 ? c1
            : (b.DownloadRate + b.UploadRate).CompareTo(a.DownloadRate + a.UploadRate) is not 0 and var c2 ? c2
            : b.ConnectionCount.CompareTo(a.ConnectionCount) is not 0 and var c3 ? c3 : ScIc.Compare(a.Key, b.Key));
        foreach (var s in span) s.TrafficShare = grand > 0 ? (double)(s.Download + s.Upload) / grand
            : matched > 0 ? (double)s.ConnectionCount / matched : 0.0;
        return (res, matched, tcp, udp);
    }
    public static ConnectionProjectionResult ProjectSnapshot(
        ConnectionSnapshotView snap, in ConnectionProjectionRequest req, DateTimeOffset nowUtc) {
        if (req.ViewMode == "stats") {
            var (groups, matched, tcp, udp) = AggregateWithCounts(
                snap.Rows, snap.ClosedRows, req.StatsIncludeClosed, req.StatsGroupBy,
                req.Query, req.NetFilter, req.RouteFilter, req.OutboundFilter);
            return new() { Groups = groups, MatchedCount = matched, TcpCount = tcp, UdpCount = udp, RenderUtc = nowUtc };
        }
        var isClosed = req.ViewMode == "closed";
        var src = isClosed ? snap.ClosedRows : snap.Rows;
        IReadOnlyList<ConnectionItem> filtered = src;
        if (req.HasFilter) {
            var list = new List<ConnectionItem>(src.Count);
            foreach (var r in CollectionsMarshal.AsSpan(src))
                if (MatchesFilters(r, req.Query, req.NetFilter, req.RouteFilter, req.OutboundFilter)) list.Add(r);
            filtered = list;
        }
        var effSort = isClosed && req.SortBy is "downRate" or "upRate"
            ? (req.SortBy == "downRate" ? "downTotal" : "upTotal") : req.SortBy;
        var sorted = SortConnections(filtered, effSort, req.SortDesc, nowUtc);
        var rowTcp = 0;
        foreach (var c in CollectionsMarshal.AsSpan(sorted))
            if (EqIc(c.Metadata.Network, "tcp")) rowTcp++;
        return new() {
            Rows = sorted, MatchedCount = sorted.Count, TcpCount = rowTcp,
            UdpCount = sorted.Count - rowTcp, RenderUtc = nowUtc
        };
    }
    private static int CompareStartFast(ConnectionItem a, ConnectionItem b) => a.StartTicks.CompareTo(b.StartTicks)
        is not 0 and var c ? c : a.StartTicks == 0 ? string.CompareOrdinal(a.Start ?? "", b.Start ?? "") : 0;
    private readonly struct ConnectionComparer(SortField field, bool desc, long nowTicks) : IComparer<ConnectionItem> {
        public int Compare(ConnectionItem? a, ConnectionItem? b) {
            if (ReferenceEquals(a, b)) return 0;
            if (a is null || b is null) return a is null ? -1 : 1;
            var cmp = field switch {
                SortField.DownRate => a.DownloadRate.CompareTo(b.DownloadRate),
                SortField.UpRate => a.UploadRate.CompareTo(b.UploadRate),
                SortField.DownTotal => a.Download.CompareTo(b.Download),
                SortField.UpTotal => a.Upload.CompareTo(b.Upload),
                SortField.Duration => GetDurationSeconds(a, nowTicks).CompareTo(GetDurationSeconds(b, nowTicks)),
                _ => CompareStartFast(a, b) is not 0 and var tc0 ? tc0 : CompareTime(a, b)
            };
            if (cmp != 0) return desc ? -cmp : cmp;
            if ((a.Download + a.Upload).CompareTo(b.Download + b.Upload) is not 0 and var tc) return desc ? -tc : tc;
            return CompareStartFast(a, b) is not 0 and var sc ? -sc : string.CompareOrdinal(b.Id, a.Id);
        }
    }
}

public readonly record struct ConnectionProjectionRequest(
    string ViewMode,
    string Query,
    string NetFilter,
    string RouteFilter,
    string OutboundFilter,
    string SortBy,
    bool SortDesc,
    string StatsGroupBy,
    bool StatsIncludeClosed) {
    public bool HasFilter => Query.Length > 0 || NetFilter.Length > 0 || RouteFilter.Length > 0 || OutboundFilter.Length > 0;
}

public sealed class ConnectionProjectionResult {
    public List<ConnectionItem> Rows { get; init; } = [];
    public List<ConnectionGroupStat> Groups { get; init; } = [];
    public int MatchedCount { get; init; }
    public int TcpCount { get; init; }
    public int UdpCount { get; init; }
    public DateTimeOffset RenderUtc { get; init; }
}

public static class CountVectorOps {
    private static readonly object[] BoxedIndices = CreateBoxedIndices(512);
    private static object[] CreateBoxedIndices(int n) {
        var arr = new object[n];
        for (var i = 0; i < n; i++) arr[i] = i;
        return arr;
    }
    public static object BoxIndex(int index) => (uint)index < (uint)BoxedIndices.Length ? BoxedIndices[index] : index;
    public static bool ApplyTailDelta(ref int count, int newCount, Action<int>? onInserted, Action<int>? onRemoved) {
        var target = Math.Max(0, newCount);
        if (target == count) return false;
        while (count < target) {
            var idx = count++;
            onInserted?.Invoke(idx);
        }
        while (count > target) {
            var idx = --count;
            onRemoved?.Invoke(idx);
        }
        return true;
    }
}

public sealed class RealizedElementTracker<TElement> where TElement : class {
    private readonly Dictionary<TElement, int> _realized = new(ReferenceEqualityComparer.Instance);
    private readonly List<(TElement Element, int Index)> _scratch = [];
    public int RealizedCount => _realized.Count;
    public void OnPrepared(TElement element, int index) => _realized[element] = index;
    public void OnClearing(TElement element) => _realized.Remove(element);
    public void OnIndexChanged(TElement element, int newIndex) => _realized[element] = newIndex;
    public void Clear() { _realized.Clear(); _scratch.Clear(); }
    public int BindRealizedInRange(int count, Action<TElement, int> bind) {
        if (count <= 0 || _realized.Count == 0) return 0;
        _scratch.Clear();
        foreach (var (el, idx) in _realized)
            if ((uint)idx < (uint)count) _scratch.Add((el, idx));
        var bound = _scratch.Count;
        for (var i = 0; i < bound; i++) {
            var (el, idx) = _scratch[i];
            bind(el, idx);
        }
        _scratch.Clear();
        return bound;
    }
}

public readonly record struct LivePollingBannerCopy(string Title, string Message, string RetryLabel);

public sealed class LivePollingStateTracker {
    public static readonly TimeSpan DefaultMaxBackoff = TimeSpan.FromSeconds(15);
    private enum ErrorKind : byte { None, Timeout, HttpStatus, HttpTransport, Generic }
    private ErrorKind _errorKind;
    private int? _httpStatusCode;
    private string _rawErrorMessage = "";

    public int ConsecutiveFailures { get; private set; }
    public string? LastErrorMessage => _errorKind == ErrorKind.None ? null : FormatErrorDetail(en: true);
    public DateTimeOffset? LastSuccessUtc { get; private set; }
    public bool HasFailure => ConsecutiveFailures > 0;

    public void RecordSuccess(DateTimeOffset nowUtc) {
        ConsecutiveFailures = 0;
        _errorKind = ErrorKind.None;
        _httpStatusCode = null;
        _rawErrorMessage = "";
        LastSuccessUtc = nowUtc;
    }

    public void RecordFailure(Exception ex) {
        ArgumentNullException.ThrowIfNull(ex);
        ConsecutiveFailures++;
        if (ex is TimeoutException) {
            (_errorKind, _httpStatusCode, _rawErrorMessage) = (ErrorKind.Timeout, null, "");
        } else if (ex is HttpRequestException hre) {
            _httpStatusCode = hre.StatusCode is { } sc ? (int)sc : null;
            _errorKind = _httpStatusCode.HasValue ? ErrorKind.HttpStatus : ErrorKind.HttpTransport;
            _rawErrorMessage = "";
        } else {
            (_errorKind, _httpStatusCode, _rawErrorMessage) = (ErrorKind.Generic, null, SanitizeMessage(ex.Message));
        }
    }

    public void ClearFailure(bool clearLastSuccess = false) {
        ConsecutiveFailures = 0;
        _errorKind = ErrorKind.None;
        _httpStatusCode = null;
        _rawErrorMessage = "";
        if (clearLastSuccess) LastSuccessUtc = null;
    }

    public TimeSpan ComputePollInterval(TimeSpan baseInterval, bool isLowPower, TimeSpan? maxBackoff = null) {
        var floor = baseInterval > TimeSpan.Zero ? baseInterval : TimeSpan.FromSeconds(1);
        var effectiveBase = isLowPower ? TimeSpan.FromTicks(floor.Ticks * 2) : floor;
        if (ConsecutiveFailures <= 0) return effectiveBase;
        var cap = maxBackoff is { } mb && mb > TimeSpan.Zero ? mb : DefaultMaxBackoff;
        var upper = cap > effectiveBase ? cap : effectiveBase;
        var shift = Math.Min(ConsecutiveFailures, 6);
        var scaledMs = effectiveBase.TotalMilliseconds * (1 << shift);
        return TimeSpan.FromMilliseconds(Math.Min(scaledMs, upper.TotalMilliseconds));
    }

    public string FormatErrorDetail(bool en) => _errorKind switch {
        ErrorKind.Timeout => en ? "Local controller API timed out." : "本地内核接口请求超时。",
        ErrorKind.HttpStatus when _httpStatusCode is { } sc =>
            en ? $"Local controller API returned HTTP {sc}." : $"本地内核接口返回 HTTP {sc}。",
        ErrorKind.HttpTransport => en ? "Unable to reach the local controller API." : "无法连接到本地内核接口。",
        ErrorKind.Generic when _rawErrorMessage.Length > 0 => _rawErrorMessage,
        _ => en ? "Failed to refresh live data." : "刷新实时数据失败。"
    };

    public LivePollingBannerCopy FormatBanner(bool en, bool hasCachedData, TimeZoneInfo? timeZone = null) {
        var detail = FormatErrorDetail(en);
        var retry = en ? "Retry" : "重试";
        if (!hasCachedData)
            return new(en ? "Live updates unavailable" : "无法获取实时数据", detail, retry);
        var title = en ? "Live updates interrupted" : "实时刷新中断";
        if (LastSuccessUtc is { } lastUtc) {
            var local = timeZone != null ? TimeZoneInfo.ConvertTime(lastUtc, timeZone) : lastUtc.ToLocalTime();
            var stamp = local.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
            var msg = en ? $"{detail} Showing cached data (last updated {stamp})."
                         : $"{detail} 当前显示缓存数据（上次更新 {stamp}）。";
            return new(title, msg, retry);
        }
        return new(title, en ? $"{detail} Showing cached data." : $"{detail} 当前显示缓存数据。", retry);
    }

    private static string SanitizeMessage(string? message) {
        if (string.IsNullOrWhiteSpace(message)) return "";
        var span = message.AsSpan().Trim();
        var nl = span.IndexOfAny('\r', '\n');
        if (nl >= 0) span = span[..nl].Trim();
        if (span.Length > 140) return string.Concat(span[..137].TrimEnd(), "...");
        return span.ToString();
    }
}

public sealed class SearchDebounceGate {
    public const int DefaultDelayMs = 150;
    private readonly Action _callback;
    private readonly Action _startTimer;
    private readonly Action _stopTimer;
    private int _generation;
    private bool _isPending;

    public SearchDebounceGate(Action callback, Action startTimer, Action stopTimer) {
        ArgumentNullException.ThrowIfNull(callback);
        ArgumentNullException.ThrowIfNull(startTimer);
        ArgumentNullException.ThrowIfNull(stopTimer);
        (_callback, _startTimer, _stopTimer) = (callback, startTimer, stopTimer);
    }

    public bool IsPending => _isPending;

    public void Schedule() {
        _generation++;
        _isPending = true;
        _stopTimer();
        _startTimer();
    }

    public void FlushNow() {
        _generation++;
        _isPending = false;
        _stopTimer();
        _callback();
    }

    public void Cancel() {
        _generation++;
        _isPending = false;
        _stopTimer();
    }

    public void OnTimerTick() {
        if (!_isPending) return;
        var gen = _generation;
        _isPending = false;
        _stopTimer();
        if (gen == _generation) _callback();
    }
}

public sealed class BackgroundWorkSlot {
    private CancellationTokenSource? _cts;
    public int Seq { get; private set; }
    public string InFlightKey { get; private set; } = "";
    public bool IsActive => _cts is { IsCancellationRequested: false };
    public bool IsRunning(string key) => Eq(InFlightKey, key) && IsActive;

    public (int Seq, CancellationTokenSource Cts) Begin(string key = "") {
        Cancel();
        var cts = new CancellationTokenSource();
        (_cts, InFlightKey) = (cts, key);
        return (++Seq, cts);
    }

    public void Cancel() {
        Seq++;
        InFlightKey = "";
        if (_cts is { } cts) {
            _cts = null;
            try { cts.Cancel(); } catch { }
        }
    }

    public bool Complete(CancellationTokenSource cts) {
        var owned = ReferenceEquals(_cts, cts);
        if (owned) (_cts, InFlightKey) = (null, "");
        try { cts.Dispose(); } catch { }
        return owned;
    }
}

public static class LiveRuleFilter {
    public const int AsyncOffloadThreshold = 500;

    public static bool MatchesQuery(RuleDisplayItem r, string q) =>
        r.Payload.Contains(q, StringComparison.OrdinalIgnoreCase) ||
        r.TypeUpper.Contains(q, StringComparison.OrdinalIgnoreCase) ||
        r.Target.Contains(q, StringComparison.OrdinalIgnoreCase);

    public static bool ShouldOffloadFullScan(int totalRuleCount, bool isPrefixNarrowing) =>
        totalRuleCount > AsyncOffloadThreshold && !isPrefixNarrowing;

    public static List<RuleDisplayItem> FilterRules(
        IReadOnlyList<RuleDisplayItem> rules, byte catId, string query, CancellationToken ct = default) {
        bool hasCat = catId != 255, hasQ = query.Length > 0;
        var results = new List<RuleDisplayItem>(Math.Min(rules.Count, 256));
        for (var i = 0; i < rules.Count; i++) {
            if ((i & 255) == 0) ct.ThrowIfCancellationRequested();
            var r = rules[i];
            if ((!hasCat || r.CategoryId == catId) && (!hasQ || MatchesQuery(r, query)))
                results.Add(r);
        }
        return results;
    }
}

public static class PolicyGroupRenderHelper {
    public static bool CanExpand(PolicyGroupViewItem group) =>
        group.Selectable && string.Equals(group.OverrideMode, "source", StringComparison.Ordinal) && group.Choices.Count > 0;

    public static int ComputeStructuralHash(IReadOnlyList<PolicyGroupViewItem> groups, bool en, int themeKey) {
        var hc = new HashCode();
        hc.Add(HashCode.Combine(en, themeKey, groups.Count));
        for (var i = 0; i < groups.Count; i++) {
            var g = groups[i];
            var choices = g.Choices;
            hc.Add(HashCode.Combine(g.Name, g.Type, g.Selectable, choices.Count));
            for (var j = 0; j < choices.Count; j++) hc.Add(choices[j]);
        }
        return hc.ToHashCode();
    }
}

public readonly record struct CardListRenderStamp(string Lang, int ThemeKey, long StoreEpoch, long Revision);

public readonly record struct CardReconcileResult(
    int Created, int Updated, int Removed, int Moved, bool FullRebuild, bool Skipped);

public static class RuleCardRenderHelper {
    public const int LocalTextPreviewLimit = 3;
    public const int LocalValuePreviewLimit = 4;

    public static bool ShouldForceFullRebuild(CardListRenderStamp? lastStamp, CardListRenderStamp currentStamp) =>
        !lastStamp.HasValue
        || !string.Equals(lastStamp.Value.Lang, currentStamp.Lang, StringComparison.Ordinal)
        || lastStamp.Value.ThemeKey != currentStamp.ThemeKey;

    public static int ComputeLocalRuleCardFingerprint(LocalRuleRecord rule) {
        var isText = string.Equals(rule.Mode, "text", StringComparison.Ordinal);
        var entries = isText ? rule.Rules : rule.Values;
        var count = entries.Count;
        var previewLimit = Math.Min(count, isText ? LocalTextPreviewLimit : LocalValuePreviewLimit);
        var hc = new HashCode();
        hc.Add(HashCode.Combine(rule.Name, rule.Enabled, rule.Mode, rule.MatchType, rule.Target, count));
        for (var i = 0; i < previewLimit; i++) hc.Add(entries[i]);
        return hc.ToHashCode();
    }

    public static int ComputeRemoteRuleSetCardFingerprint(CustomRuleSetMetadata ruleSet) {
        var hc = new HashCode();
        hc.Add(HashCode.Combine(ruleSet.Name, ruleSet.Enabled, ruleSet.Target, ruleSet.Count, ruleSet.Url, ruleSet.Error));
        hc.Add(HashCode.Combine(ruleSet.AutoUpdateMinutes, ruleSet.MetadataRevision, ruleSet.ContentRevision, ruleSet.UpdatedAt));
        return hc.ToHashCode();
    }
}

public sealed class KeyedCardReconciler<TCard> {
    private readonly record struct CardEntry(int Fingerprint, TCard Card);

    private readonly Dictionary<string, CardEntry> _entries = new(ScOrd);
    private readonly List<string> _orderedIds = [];
    private CardListRenderStamp? _lastStamp;
    private bool _showingEmpty;

    public int Count => _orderedIds.Count;
    public bool ShowingEmpty => _showingEmpty;
    public CardListRenderStamp? LastStamp => _lastStamp;

    public bool ShouldSkip(CardListRenderStamp stamp, int currentChildCount) =>
        _lastStamp.HasValue && _lastStamp.Value == stamp && currentChildCount > 0;

    public TCard? GetCardAt(int index) =>
        (uint)index < (uint)_orderedIds.Count ? _entries[_orderedIds[index]].Card : default;

    public bool TryGetCard(string id, out TCard card) {
        if (_entries.TryGetValue(id, out var entry)) {
            card = entry.Card;
            return true;
        }
        card = default!;
        return false;
    }

    public CardReconcileResult Reconcile<TItem>(
        IReadOnlyList<TItem> items,
        CardListRenderStamp stamp,
        Func<TItem, string> getId,
        Func<TItem, int> getFingerprint,
        Func<TItem, TCard> createCard,
        Action<TCard, TItem> updateCard,
        Action<int, TCard> insertChild,
        Action<int> removeChildAt,
        Action<int, int> moveChild,
        Action clearChildren,
        Action showEmpty,
        Func<int> getChildCount) {
        if (ShouldSkip(stamp, getChildCount()))
            return new(0, 0, 0, 0, FullRebuild: false, Skipped: true);

        var forceFullRebuild = RuleCardRenderHelper.ShouldForceFullRebuild(_lastStamp, stamp);

        if (items.Count == 0) {
            var needsEmptyRender = !_showingEmpty || forceFullRebuild || _orderedIds.Count > 0 || getChildCount() == 0;
            var removedCount = _orderedIds.Count;
            if (needsEmptyRender) {
                clearChildren();
                _entries.Clear();
                _orderedIds.Clear();
                showEmpty();
                _showingEmpty = true;
            }
            _lastStamp = stamp;
            return new(0, 0, removedCount, 0, FullRebuild: forceFullRebuild && needsEmptyRender, Skipped: false);
        }

        if (forceFullRebuild) {
            clearChildren();
            _entries.Clear();
            _orderedIds.Clear();
            _showingEmpty = false;
            var created = 0;
            for (var i = 0; i < items.Count; i++) {
                var item = items[i];
                var id = getId(item);
                if (_entries.ContainsKey(id)) continue;
                var fp = getFingerprint(item);
                var card = createCard(item);
                insertChild(_orderedIds.Count, card);
                _entries[id] = new(fp, card);
                _orderedIds.Add(id);
                created++;
            }
            _lastStamp = stamp;
            return new(created, 0, 0, 0, FullRebuild: true, Skipped: false);
        }

        if (_showingEmpty) {
            clearChildren();
            _showingEmpty = false;
        }

        // Fast path: identical ID sequence (common case for single-item toggle, edit, or sync) — zero allocations.
        if (_orderedIds.Count == items.Count) {
            var sameOrder = true;
            for (var i = 0; i < items.Count; i++) {
                if (!Eq(_orderedIds[i], getId(items[i]))) { sameOrder = false; break; }
            }
            if (sameOrder) {
                var fastUpdated = 0;
                for (var i = 0; i < items.Count; i++) {
                    var id = _orderedIds[i];
                    var item = items[i];
                    var fp = getFingerprint(item);
                    var entry = _entries[id];
                    if (entry.Fingerprint != fp) {
                        updateCard(entry.Card, item);
                        _entries[id] = entry with { Fingerprint = fp };
                        fastUpdated++;
                    }
                }
                _lastStamp = stamp;
                return new(0, fastUpdated, 0, 0, FullRebuild: false, Skipped: false);
            }
        }

        // General path: inserts, deletes, and/or reorders.
        var desiredIds = new HashSet<string>(items.Count, ScOrd);
        for (var i = 0; i < items.Count; i++) desiredIds.Add(getId(items[i]));

        int createdCount = 0, updatedCount = 0, removedCount2 = 0, movedCount = 0;
        for (var i = _orderedIds.Count - 1; i >= 0; i--) {
            var existingId = _orderedIds[i];
            if (!desiredIds.Contains(existingId)) {
                removeChildAt(i);
                _entries.Remove(existingId);
                _orderedIds.RemoveAt(i);
                removedCount2++;
            }
        }

        var seenInPass = desiredIds.Count < items.Count ? new HashSet<string>(items.Count, ScOrd) : null;
        var targetIdx = 0;
        for (var i = 0; i < items.Count; i++) {
            var item = items[i];
            var id = getId(item);
            if (seenInPass != null && !seenInPass.Add(id)) continue;
            var fp = getFingerprint(item);
            if (_entries.TryGetValue(id, out var existing)) {
                if (existing.Fingerprint != fp) {
                    updateCard(existing.Card, item);
                    _entries[id] = existing with { Fingerprint = fp };
                    updatedCount++;
                }
                if (!Eq(_orderedIds[targetIdx], id)) {
                    var curIdx = _orderedIds.IndexOf(id, targetIdx + 1);
                    if (curIdx > targetIdx) {
                        _orderedIds.RemoveAt(curIdx);
                        _orderedIds.Insert(targetIdx, id);
                        moveChild(curIdx, targetIdx);
                        movedCount++;
                    }
                }
            } else {
                var card = createCard(item);
                insertChild(targetIdx, card);
                _orderedIds.Insert(targetIdx, id);
                _entries[id] = new(fp, card);
                createdCount++;
            }
            targetIdx++;
        }

        _lastStamp = stamp;
        return new(createdCount, updatedCount, removedCount2, movedCount, FullRebuild: false, Skipped: false);
    }
}

public static class ProfilesRenderHelper {
    public static int ComputeSubscriptionsStructuralHash(
        IReadOnlyList<SubscriptionMetadata> subs, string lang, int themeKey) {
        var hc = new HashCode();
        hc.Add(HashCode.Combine(lang, themeKey, subs.Count));
        for (var i = 0; i < subs.Count; i++) hc.Add(subs[i].Id);
        return hc.ToHashCode();
    }

    public static int ComputeSubscriptionStateHash(
        SubscriptionMetadata sub, bool isActive, bool isUpdating, NodeDropDiagnostics? dropDiag) {
        var hc = new HashCode();
        hc.Add(HashCode.Combine(isActive, isUpdating, sub.Id, sub.Name, sub.Url, sub.NodeCount, sub.ProviderCount, sub.AutoUpdateMinutes));
        hc.Add(HashCode.Combine(sub.UpdatedAt, sub.CanRollback, sub.MetadataRevision, sub.ContentRevision,
            sub.UpdateViaProxy, sub.ConfigHash, !string.IsNullOrWhiteSpace(sub.OverrideYaml), sub.WebPageUrl));
        var ui = sub.UserInfo;
        var reasonSig = 0;
        if (dropDiag is { ReasonCounts.Count: > 0 }) {
            foreach (var (k, v) in dropDiag.ReasonCounts)
                reasonSig ^= HashCode.Combine(k, v);
        }
        hc.Add(HashCode.Combine(ui?.Upload, ui?.Download, ui?.Total, ui?.Expire,
            dropDiag?.SkippedCount ?? 0, dropDiag?.Source ?? "", reasonSig));
        return hc.ToHashCode();
    }

    public static int ComputeLocalNodeContentHash(ProxyNode n) {
        var hc = new HashCode();
        hc.Add(n.Name);
        hc.Add(n.Type);
        hc.Add(n.Server);
        hc.Add(n.Port);
        var flags = (n.Tls.HasValue ? (n.Tls.Value ? 2 : 1) : 0)
            | ((n.Udp.HasValue ? (n.Udp.Value ? 2 : 1) : 0) << 2)
            | ((n.SkipCertVerify.HasValue ? (n.SkipCertVerify.Value ? 2 : 1) : 0) << 4);
        hc.Add(flags);
        if (n.AlterId.HasValue) { hc.Add(1); hc.Add(n.AlterId.Value); }
        if (n.MinIdleSession.HasValue) { hc.Add(2); hc.Add(n.MinIdleSession.Value); }
        if (n.PortHopInterval.HasValue) { hc.Add(3); hc.Add(n.PortHopInterval.Value); }
        if (n.ProviderName is not null) { hc.Add(4); hc.Add(n.ProviderName); }
        if (n.Cipher is not null) { hc.Add(5); hc.Add(n.Cipher); }
        if (n.Password is not null) { hc.Add(6); hc.Add(n.Password); }
        if (n.Uuid is not null) { hc.Add(7); hc.Add(n.Uuid); }
        if (n.Username is not null) { hc.Add(8); hc.Add(n.Username); }
        if (n.AuthStr is not null) { hc.Add(9); hc.Add(n.AuthStr); }
        if (n.Flow is not null) { hc.Add(10); hc.Add(n.Flow); }
        if (n.Network is not null) { hc.Add(11); hc.Add(n.Network); }
        if (n.Plugin is not null) { hc.Add(12); hc.Add(n.Plugin); }
        if (n.Obfs is not null) { hc.Add(13); hc.Add(n.Obfs); }
        if (n.Up is not null) { hc.Add(14); hc.Add(n.Up); }
        if (n.Down is not null) { hc.Add(15); hc.Add(n.Down); }
        if (n.IdleCheck is not null) { hc.Add(16); hc.Add(n.IdleCheck); }
        if (n.PacketEncoding is not null) { hc.Add(17); hc.Add(n.PacketEncoding); }
        if (n.Servername is not null) { hc.Add(18); hc.Add(n.Servername); }
        if (n.ClientFingerprint is not null) { hc.Add(19); hc.Add(n.ClientFingerprint); }
        if (n.ObfsPassword is not null) { hc.Add(20); hc.Add(n.ObfsPassword); }
        if (n.CongestionControl is not null) { hc.Add(21); hc.Add(n.CongestionControl); }
        if (n.UdpRelayMode is not null) { hc.Add(22); hc.Add(n.UdpRelayMode); }
        if (n.IdleTimeout is not null) { hc.Add(23); hc.Add(n.IdleTimeout); }
        if (n.DialerProxy is not null) { hc.Add(24); hc.Add(n.DialerProxy); }
        if (n.GrpcOpts is { ServiceName: not null } grpc) { hc.Add(25); hc.Add(grpc.ServiceName); }
        if (n.Reality is { } reality) {
            if (reality.PublicKey is not null) { hc.Add(26); hc.Add(reality.PublicKey); }
            if (reality.ShortId is not null) { hc.Add(27); hc.Add(reality.ShortId); }
        }
        if (n.WsOpts is { } ws) {
            if (ws.Path is not null) { hc.Add(28); hc.Add(ws.Path); }
            if (ws.Headers is not null) { hc.Add(29); AddStringDict(ref hc, ws.Headers); }
        }
        if (n.H2Opts is { } h2) {
            if (h2.Path is not null) { hc.Add(30); hc.Add(h2.Path); }
            if (h2.Host is not null) { hc.Add(31); AddStringList(ref hc, h2.Host); }
        }
        if (n.Alpn is not null) { hc.Add(32); AddStringList(ref hc, n.Alpn); }
        if (n.PluginOpts is not null) { hc.Add(33); AddJsonDict(ref hc, n.PluginOpts); }
        if (n.RawProxy is not null) { hc.Add(34); AddJsonDict(ref hc, n.RawProxy); }
        return hc.ToHashCode();
    }

    public static int ComputeLocalNodeStateHash(CustomNodeRecord rec, int contentHash) =>
        HashCode.Combine(rec.Id, rec.Enabled, contentHash);

    public static int ComputeLocalNodeStateHash(CustomNodeRecord rec) =>
        ComputeLocalNodeStateHash(rec, ComputeLocalNodeContentHash(rec.Node));

    private static void AddStringList(ref HashCode hc, List<string>? list) {
        if (list == null) { hc.Add(-1); return; }
        hc.Add(list.Count);
        for (var i = 0; i < list.Count; i++) hc.Add(list[i]);
    }

    private static void AddStringDict(ref HashCode hc, Dictionary<string, string>? dict) {
        if (dict == null) { hc.Add(-1); return; }
        var sig = 0;
        foreach (var (k, v) in dict) sig ^= HashCode.Combine(k, v);
        hc.Add(HashCode.Combine(dict.Count, sig));
    }

    private static void AddJsonDict(ref HashCode hc, Dictionary<string, JsonElement>? dict) {
        if (dict == null) { hc.Add(-1); return; }
        var sig = 0;
        foreach (var (k, v) in dict) sig ^= HashCode.Combine(k, v.ValueKind, v.GetRawText());
        hc.Add(HashCode.Combine(dict.Count, sig));
    }
}
