using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Dart.Core.Models;
using static Dart.Core.Runtime.Rt;

namespace Dart.Core.Runtime;

internal static class Rt {
    public const StringComparison IC = StringComparison.OrdinalIgnoreCase, Ord = StringComparison.Ordinal;
    public static readonly StringComparer ScIc = StringComparer.OrdinalIgnoreCase, ScOrd = StringComparer.Ordinal;
    public static readonly UTF8Encoding Utf8NoBom = new(false); public static readonly Encoding Utf8 = Encoding.UTF8;
    public static long NowMs() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    public static bool HasText([NotNullWhen(true)] string? s) => !string.IsNullOrWhiteSpace(s);
    public static bool Blank([NotNullWhen(false)] string? s) => string.IsNullOrWhiteSpace(s);
    public static bool EqIc(string? a, string? b) => string.Equals(a, b, IC);
    public static bool Eq(string? a, string? b) => string.Equals(a, b, Ord);
    public static void Try(Action a) { try { a(); } catch { } }
    public static T Try<T>(Func<T> a, T fb = default!) { try { return a(); } catch { return fb; } }
    public static async Task TryAsync(Func<Task> a) { try { await CA(a()); } catch { } }
    public static async Task<T?> TryAsync<T>(Func<Task<T>> a) { try { return await CA(a()); } catch { return default; } }
    public static ConfiguredTaskAwaitable CA(Task t) => t.ConfigureAwait(false);
    public static ConfiguredTaskAwaitable<T> CA<T>(Task<T> t) => t.ConfigureAwait(false);
    public static ConfiguredValueTaskAwaitable CA(ValueTask t) => t.ConfigureAwait(false);
    public static ConfiguredValueTaskAwaitable<T> CA<T>(ValueTask<T> t) => t.ConfigureAwait(false);
    public static CancellationTokenSource TimeoutCts(int ms, CancellationToken ct = default)
        { var c = CancellationTokenSource.CreateLinkedTokenSource(ct); c.CancelAfter(ms); return c; }
    public static CancellationTokenSource CreateRecoveryCts(int timeoutMs = 15_000) => new(timeoutMs);
}
public enum CoreRuntimeState { Stopped, Starting, Running, Reloading, Restarting, Stopping, Recovering, Faulted }
public enum RuntimeConsistencyState { Synced, Applying, SavedPendingStart, SavedNotApplied, RolledBack, RecoveryRequired, Unknown }
public enum OperationResultStatus { Succeeded, FailedWithoutChange, FailedAndRolledBack, FailedWithRecoveryRequired, Cancelled, Superseded }
public enum OperationErrorCategory {
    None, Validation, Storage, Permission, Network, KernelApi, Timeout, Cancelled, VersionConflict, RollbackFailed, RecoveryFailed
}
public sealed record OperationOutcome<T>(
    long TransactionId, OperationResultStatus Status, bool Persisted, bool Applied,
    OperationErrorCategory ErrorCategory = OperationErrorCategory.None, string? UserMessage = null,
    T? Value = default, Exception? Error = null);
public enum StartupRecoveryDecisionKind {
    CleanTempAndComplete, CompleteVerified, ContinueRollbackToPrevious, KeepPendingApply, KeepRecoveryRequired
}
public sealed record StartupRecoveryObservation(
    string? CurrentActiveSubId,
    bool ActiveProfilePayloadReadable,
    string? CurrentActiveConfigHash,
    bool PreviousProfileExistsAndReadable,
    string? PreviousProfileConfigHash,
    bool CurrentEnableTun,
    bool SystemProxyHealedOk,
    bool HasUnrestoredSystemProxyOwnership,
    bool CoreBinaryValid,
    bool PreviousCoreBinaryAvailable,
    bool GeoDataValid,
    bool PreviousGeoDataAvailable,
    bool LastRunning,
    bool HasEffectiveProfile);
public sealed record StartupRecoveryDecision(
    StartupRecoveryDecisionKind Kind,
    bool ShouldCleanTempFiles,
    bool ShouldCompleteJournal,
    string? RollbackTargetProfileId,
    string? UpdatedJournalPhase,
    string? DiagnosticMessageEn,
    string? DiagnosticMessageZh);

public static class StartupRecoveryEvaluator {
    private static bool SameOpt(string? a, string? b) => (Blank(a) && Blank(b)) || Eq(a, b);
    private static string? PickRev(string? rev, string? fallback) => HasText(rev) ? rev : HasText(fallback) ? fallback : null;
    private static bool TryParseTunValue(string? raw, out bool tun) {
        var t = raw?.Trim();
        if (bool.TryParse(t, out tun)) return true;
        if (EqIc(t, "tun")) { tun = true; return true; }
        if (EqIc(t, "proxy")) { tun = false; return true; }
        tun = false; return false;
    }
    private static StartupRecoveryDecision CleanTemp() =>
        new(StartupRecoveryDecisionKind.CleanTempAndComplete, true, true, null, null, null, null);
    private static StartupRecoveryDecision Verified() =>
        new(StartupRecoveryDecisionKind.CompleteVerified, true, true, null, null, null, null);
    private static StartupRecoveryDecision ContinueRollback(string? targetId, string op) =>
        new(StartupRecoveryDecisionKind.ContinueRollbackToPrevious, true, false, targetId, "RollingBack",
            $"Continuing interrupted rollback for '{op}'.", $"正在继续上次中断的「{op}」回滚。");
    private static StartupRecoveryDecision RecoveryRequired(PendingTransactionRecord rec, string en, string zh) {
        var reason = rec.FailureReason?.Trim();
        var msgEn = HasText(reason) ? $"{en} Reason: {reason}" : en;
        var msgZh = HasText(reason) ? $"{zh} 原因：{reason}" : zh;
        return new(StartupRecoveryDecisionKind.KeepRecoveryRequired, false, false, null, "RecoveryRequired", msgEn, msgZh);
    }

    public static StartupRecoveryDecision Evaluate(PendingTransactionRecord rec, StartupRecoveryObservation obs) {
        ArgumentNullException.ThrowIfNull(rec);
        ArgumentNullException.ThrowIfNull(obs);
        var phase = (rec.Phase ?? "").Trim();
        var op = (rec.OperationType ?? "").Trim();
        var opLabel = HasText(op) ? op : "Unknown";

        if (EqIc(phase, "RecoveryRequired"))
            return RecoveryRequired(rec,
                $"Pending transaction '{opLabel}' is marked as requiring manual recovery.",
                $"未完成事务「{opLabel}」已标记为需要人工恢复。");

        if (EqIc(phase, "Preparing") || EqIc(phase, "Prepared") || EqIc(phase, "started"))
            return EvaluatePreparing(rec, obs, op, opLabel);

        if (EqIc(phase, "ApplyingExternal") || EqIc(phase, "CommittedIndex"))
            return EvaluateApplyingOrCommitted(rec, obs, phase, op, opLabel);

        if (EqIc(phase, "RollingBack"))
            return EvaluateRollingBack(rec, obs, op, opLabel);

        var phaseLabel = HasText(phase) ? phase : "empty";
        return RecoveryRequired(rec,
            $"Pending transaction '{opLabel}' has unrecognized phase '{phaseLabel}' and requires manual recovery.",
            $"未完成事务「{opLabel}」处于未知阶段「{phaseLabel}」，需要人工恢复。");
    }

    private static StartupRecoveryDecision EvaluatePreparing(
        PendingTransactionRecord rec, StartupRecoveryObservation obs, string op, string opLabel) {
        if (rec.RequiresActiveProfile && Blank(obs.CurrentActiveSubId))
            return RecoveryRequired(rec,
                $"No active profile was found while recovering uncommitted '{opLabel}'.",
                $"恢复未提交的「{opLabel}」时未检测到当前活动配置。");
        if (HasText(obs.CurrentActiveSubId) && !obs.ActiveProfilePayloadReadable)
            return RecoveryRequired(rec,
                $"Active profile payload is unreadable while recovering uncommitted '{opLabel}'.",
                $"恢复未提交的「{opLabel}」时检测到当前配置载荷不可读。");

        if (EqIc(op, "ActivateProfile")) {
            var baselineOk = SameOpt(obs.CurrentActiveSubId, rec.PreviousValue)
                && (Blank(rec.PreviousRevision) || Eq(obs.CurrentActiveConfigHash, rec.PreviousRevision));
            return baselineOk ? CleanTemp() : RecoveryRequired(rec,
                $"Active profile state diverged from expected baseline for uncommitted '{opLabel}'.",
                $"未提交的「{opLabel}」基线状态与当前活动配置不一致。");
        }
        if (EqIc(op, "SaveRawSubscription")) {
            var prevHash = PickRev(rec.PreviousRevision, rec.PreviousValue);
            var baselineOk = HasText(rec.ResourceId) && Eq(obs.CurrentActiveSubId, rec.ResourceId)
                && obs.ActiveProfilePayloadReadable && (Blank(prevHash) || Eq(obs.CurrentActiveConfigHash, prevHash));
            return baselineOk ? CleanTemp() : RecoveryRequired(rec,
                $"Subscription payload hash diverged from baseline for uncommitted '{opLabel}'.",
                $"未提交的「{opLabel}」配置版本哈希与基线不一致。");
        }
        if (EqIc(op, "RestoreBackup")) {
            var baselineOk = (Blank(rec.PreviousValue) || Eq(obs.CurrentActiveSubId, rec.PreviousValue))
                && (Blank(rec.PreviousRevision) || Eq(obs.CurrentActiveConfigHash, rec.PreviousRevision))
                && obs.ActiveProfilePayloadReadable;
            return baselineOk ? CleanTemp() : RecoveryRequired(rec,
                $"Baseline state could not be verified for uncommitted '{opLabel}'.",
                $"无法验证未提交的「{opLabel}」基线状态。");
        }
        if (EqIc(op, "SwitchTunMode")) {
            var proxyOk = obs.SystemProxyHealedOk && !obs.HasUnrestoredSystemProxyOwnership;
            var tunOk = Blank(rec.PreviousValue)
                || (TryParseTunValue(rec.PreviousValue, out var prevTun) && obs.CurrentEnableTun == prevTun);
            return proxyOk && tunOk ? CleanTemp() : RecoveryRequired(rec,
                $"System proxy or TUN baseline could not be verified for uncommitted '{opLabel}'.",
                $"无法验证未提交的「{opLabel}」系统代理或 TUN 基线状态。");
        }
        if (EqIc(op, "UpdateCoreBinary"))
            return obs.CoreBinaryValid ? CleanTemp() : RecoveryRequired(rec,
                $"Core binary failed integrity verification while recovering uncommitted '{opLabel}'.",
                $"恢复未提交的「{opLabel}」时内核文件完整性校验失败。");
        if (EqIc(op, "UpdateGeoData"))
            return obs.GeoDataValid ? CleanTemp() : RecoveryRequired(rec,
                $"GeoData file failed integrity verification while recovering uncommitted '{opLabel}'.",
                $"恢复未提交的「{opLabel}」时 GeoData 文件完整性校验失败。");

        return RecoveryRequired(rec,
            $"Unknown transaction operation '{opLabel}' cannot be automatically recovered.",
            $"未知事务类型「{opLabel}」无法自动恢复。");
    }

    private static StartupRecoveryDecision EvaluateApplyingOrCommitted(
        PendingTransactionRecord rec, StartupRecoveryObservation obs, string phase, string op, string opLabel) {
        if (!obs.SystemProxyHealedOk || obs.HasUnrestoredSystemProxyOwnership)
            return RecoveryRequired(rec,
                $"System proxy ownership could not be healed while recovering '{opLabel}' ({phase}).",
                $"恢复「{opLabel}」（{phase}）时系统代理归属未能自动修复。");

        var isApplying = EqIc(phase, "ApplyingExternal");

        if (EqIc(op, "ActivateProfile")) {
            if ((rec.RequiresActiveProfile || HasText(rec.TargetValue)) && Blank(obs.CurrentActiveSubId))
                return RecoveryRequired(rec,
                    $"No active profile was found while recovering '{opLabel}' ({phase}).",
                    $"恢复「{opLabel}」（{phase}）时未检测到当前活动配置。");
            var targetOk = HasText(rec.TargetValue) && Eq(obs.CurrentActiveSubId, rec.TargetValue)
                && obs.ActiveProfilePayloadReadable
                && (Blank(rec.TargetRevision) || Eq(obs.CurrentActiveConfigHash, rec.TargetRevision));
            if (targetOk) return Verified();
            var prevOk = isApplying && SameOpt(obs.CurrentActiveSubId, rec.PreviousValue)
                && (Blank(rec.PreviousValue) || obs.ActiveProfilePayloadReadable)
                && (Blank(rec.PreviousRevision) || Eq(obs.CurrentActiveConfigHash, rec.PreviousRevision));
            return prevOk ? CleanTemp() : RecoveryRequired(rec,
                $"Active profile ID or version did not match expected state for '{opLabel}' ({phase}).",
                $"「{opLabel}」（{phase}）的当前活动配置或版本与预期不一致。");
        }
        if (EqIc(op, "SaveRawSubscription")) {
            if (Blank(obs.CurrentActiveSubId) && (rec.RequiresActiveProfile || HasText(rec.ResourceId)))
                return RecoveryRequired(rec,
                    $"No active profile was found while recovering '{opLabel}' ({phase}).",
                    $"恢复「{opLabel}」（{phase}）时未检测到当前活动配置。");
            var targetHash = PickRev(rec.TargetRevision, rec.TargetValue);
            var prevHash = PickRev(rec.PreviousRevision, rec.PreviousValue);
            if (HasText(rec.ResourceId) && Eq(obs.CurrentActiveSubId, rec.ResourceId) && obs.ActiveProfilePayloadReadable) {
                if (HasText(targetHash) && Eq(obs.CurrentActiveConfigHash, targetHash)) return Verified();
                if (isApplying && HasText(prevHash) && Eq(obs.CurrentActiveConfigHash, prevHash)) return CleanTemp();
            }
            return RecoveryRequired(rec,
                $"Active profile version hash did not match expected target or baseline for '{opLabel}' ({phase}).",
                $"「{opLabel}」（{phase}）的当前配置版本哈希与目标或基线均不匹配。");
        }
        if (EqIc(op, "RestoreBackup")) {
            if (rec.RequiresActiveProfile && Blank(obs.CurrentActiveSubId))
                return RecoveryRequired(rec,
                    $"No active profile was found while recovering '{opLabel}' ({phase}).",
                    $"恢复「{opLabel}」（{phase}）时未检测到当前活动配置。");
            if (!obs.ActiveProfilePayloadReadable)
                return RecoveryRequired(rec,
                    $"Active profile payload is unreadable while recovering '{opLabel}' ({phase}).",
                    $"恢复「{opLabel}」（{phase}）时检测到当前配置载荷不可读。");
            var targetMatched = (Blank(rec.TargetValue) ? Blank(obs.CurrentActiveSubId) : Eq(obs.CurrentActiveSubId, rec.TargetValue))
                && (Blank(rec.TargetRevision) || Eq(obs.CurrentActiveConfigHash, rec.TargetRevision));
            if (targetMatched) return Verified();
            if (isApplying) {
                var prevIntact = (Blank(rec.PreviousValue) ? Blank(obs.CurrentActiveSubId) : Eq(obs.CurrentActiveSubId, rec.PreviousValue))
                    && (Blank(rec.PreviousRevision) || Eq(obs.CurrentActiveConfigHash, rec.PreviousRevision));
                if (prevIntact) return CleanTemp();
            }
            return RecoveryRequired(rec,
                $"Restored profile ID or version hash did not match expected backup target for '{opLabel}' ({phase}).",
                $"「{opLabel}」（{phase}）恢复后的配置 ID 或版本哈希与目标备份不一致。");
        }
        if (EqIc(op, "SwitchTunMode")) {
            if (rec.RequiresActiveProfile && Blank(obs.CurrentActiveSubId))
                return RecoveryRequired(rec,
                    $"No active profile was found while recovering '{opLabel}' ({phase}).",
                    $"恢复「{opLabel}」（{phase}）时未检测到当前活动配置。");
            return Blank(obs.CurrentActiveSubId) || obs.ActiveProfilePayloadReadable ? CleanTemp() : RecoveryRequired(rec,
                $"Active profile payload is unreadable while recovering '{opLabel}' ({phase}).",
                $"恢复「{opLabel}」（{phase}）时检测到当前配置载荷不可读。");
        }
        if (EqIc(op, "UpdateCoreBinary"))
            return obs.CoreBinaryValid ? CleanTemp() : RecoveryRequired(rec,
                $"Core binary is invalid after interrupted '{opLabel}' ({phase}).",
                $"中断的「{opLabel}」（{phase}）后内核文件校验失败。");
        if (EqIc(op, "UpdateGeoData"))
            return obs.GeoDataValid ? CleanTemp() : RecoveryRequired(rec,
                $"GeoData file is invalid after interrupted '{opLabel}' ({phase}).",
                $"中断的「{opLabel}」（{phase}）后 GeoData 文件校验失败。");

        return RecoveryRequired(rec,
            $"Unknown transaction operation '{opLabel}' cannot be automatically recovered.",
            $"未知事务类型「{opLabel}」无法自动恢复。");
    }

    private static StartupRecoveryDecision EvaluateRollingBack(
        PendingTransactionRecord rec, StartupRecoveryObservation obs, string op, string opLabel) {
        if (!obs.SystemProxyHealedOk || obs.HasUnrestoredSystemProxyOwnership)
            return RecoveryRequired(rec,
                $"System proxy ownership could not be healed while finalizing rollback for '{opLabel}'.",
                $"完成「{opLabel}」回滚时系统代理归属未能自动修复。");

        if (EqIc(op, "ActivateProfile")) {
            if (SameOpt(obs.CurrentActiveSubId, rec.PreviousValue)) {
                var verified = Blank(rec.PreviousValue)
                    ? !rec.RequiresActiveProfile
                    : obs.ActiveProfilePayloadReadable
                        && (Blank(rec.PreviousRevision) || Eq(obs.CurrentActiveConfigHash, rec.PreviousRevision));
                return verified ? Verified() : RecoveryRequired(rec,
                    $"Rolled-back profile could not be verified for '{opLabel}'.",
                    $"无法验证「{opLabel}」回滚后的目标配置。");
            }
            if (HasText(rec.PreviousValue) && obs.PreviousProfileExistsAndReadable
                && (Blank(rec.PreviousRevision) || Eq(obs.PreviousProfileConfigHash, rec.PreviousRevision)))
                return ContinueRollback(rec.PreviousValue, opLabel);
            return RecoveryRequired(rec,
                $"Previous profile is unavailable or mismatched while continuing rollback for '{opLabel}'.",
                $"继续「{opLabel}」回滚时原配置不可用或版本不匹配。");
        }
        if (EqIc(op, "SaveRawSubscription")) {
            var prevHash = PickRev(rec.PreviousRevision, rec.PreviousValue);
            if (HasText(rec.ResourceId) && Eq(obs.CurrentActiveSubId, rec.ResourceId)
                && obs.ActiveProfilePayloadReadable && HasText(prevHash) && Eq(obs.CurrentActiveConfigHash, prevHash))
                return Verified();
            if (HasText(rec.ResourceId) && obs.PreviousProfileExistsAndReadable
                && (Blank(prevHash) || Eq(obs.PreviousProfileConfigHash, prevHash)))
                return ContinueRollback(rec.ResourceId, opLabel);
            return RecoveryRequired(rec,
                $"Previous profile snapshot is unavailable or mismatched while rolling back '{opLabel}'.",
                $"回滚「{opLabel}」时原配置快照不可用或版本不匹配。");
        }
        if (EqIc(op, "RestoreBackup")) {
            var verified = SameOpt(obs.CurrentActiveSubId, rec.PreviousValue)
                && (Blank(rec.PreviousValue)
                    ? !rec.RequiresActiveProfile
                    : obs.ActiveProfilePayloadReadable
                        && (Blank(rec.PreviousRevision) || Eq(obs.CurrentActiveConfigHash, rec.PreviousRevision)));
            return verified ? Verified() : RecoveryRequired(rec,
                $"Backup rollback for '{opLabel}' is incomplete and requires manual recovery.",
                $"「{opLabel}」的备份回滚未完成，需要人工恢复。");
        }
        if (EqIc(op, "SwitchTunMode")) {
            if (!TryParseTunValue(rec.PreviousValue, out var prevTun))
                return RecoveryRequired(rec,
                    $"Previous TUN mode state is missing or invalid while rolling back '{opLabel}'.",
                    $"回滚「{opLabel}」时缺少或无法解析原 TUN 模式状态。");
            return obs.CurrentEnableTun == prevTun ? Verified() : ContinueRollback(null, opLabel);
        }
        if (EqIc(op, "UpdateCoreBinary"))
            return obs.CoreBinaryValid ? Verified() : RecoveryRequired(rec,
                $"Core binary is still invalid after rollback for '{opLabel}'.",
                $"「{opLabel}」回滚后内核文件仍然无效。");
        if (EqIc(op, "UpdateGeoData"))
            return obs.GeoDataValid ? Verified() : RecoveryRequired(rec,
                $"GeoData file is still invalid after rollback for '{opLabel}'.",
                $"「{opLabel}」回滚后 GeoData 文件仍然无效。");

        return RecoveryRequired(rec,
            $"Unknown transaction operation '{opLabel}' cannot complete rollback automatically.",
            $"未知事务类型「{opLabel}」无法自动完成回滚。");
    }
}

public static class TransactionIdGenerator {
    private static long _next;
    public static long Next() => Interlocked.Increment(ref _next);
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
        private readonly Lock _gate = new(); private readonly CancellationTokenSource _cts = new(); private bool _disposed;
        public CancellationToken Token => _cts.Token; public bool IsCancellationRequested => _cts.IsCancellationRequested;
        public Task TryCancelAsync() { lock (_gate) return _disposed || _cts.IsCancellationRequested
            ? Task.CompletedTask : Try(_cts.CancelAsync, Task.CompletedTask); }
        public void TryCancelSync() { lock (_gate) if (!_disposed && !_cts.IsCancellationRequested) Try(_cts.Cancel); }
        public void Dispose() { lock (_gate) { if (_disposed) return; _disposed = true; _cts.Dispose(); } }
    }
    internal sealed class LaneState : IDisposable {
        public readonly Lock Gate = new(); public readonly SemaphoreSlim Semaphore = new(1, 1);
        public readonly List<CtsSlot> ActiveSlots = []; public int PendingCount;
        public List<CtsSlot>? DetachAllSlots()
            { lock (Gate) { if (ActiveSlots.Count == 0) return null; List<CtsSlot> c = [.. ActiveSlots]; ActiveSlots.Clear(); return c; } }
        public void Dispose() { if (DetachAllSlots() is { } s) foreach (var x in s) x.TryCancelSync(); Semaphore.Dispose(); }
    }
    public sealed class ExclusiveLaneGuard : IDisposable {
        private readonly LaneState _state; internal readonly CtsSlot Slot;
        private readonly CancellationTokenSource _linked; private int _released;
        internal ExclusiveLaneGuard(LaneState s, CtsSlot sl, CancellationTokenSource lk) => (_state, Slot, _linked) = (s, sl, lk);
        public CancellationToken Token => _linked.Token;
        public void Dispose() {
            if (Interlocked.Exchange(ref _released, 1) != 0) return;
            Try(() => _state.Semaphore.Release()); lock (_state.Gate) _state.ActiveSlots.Remove(Slot);
            _linked.Dispose(); Slot.Dispose(); Interlocked.Decrement(ref _state.PendingCount);
        }
    }
    private readonly ConcurrentDictionary<string, LaneState> _lanes = new(ScOrd);
    private readonly CancellationTokenSource _shutdownCts = new(); private volatile bool _disposed;
    public CancellationToken ShutdownToken => _shutdownCts.Token;
    public bool IsLaneBusy(string lane) => _lanes.TryGetValue(lane, out var s) && Volatile.Read(ref s.PendingCount) > 0;
    public Task CancelLaneAsync(string lane) =>
        _lanes.TryGetValue(lane, out var s) ? CancelSlotsAsync(s.DetachAllSlots()) : Task.CompletedTask;
    public Task<T> RunLatestAsync<T>(string lane, Func<CancellationToken, Task<T>> work, CancellationToken ct = default) =>
        RunCoreAsync(lane, work, true, true, ct);
    public Task RunLatestAsync(string lane, Func<CancellationToken, Task> work, CancellationToken ct = default) =>
        RunExclusiveAsync(lane, work, true, true, ct);
    public Task RunExclusiveAsync(string lane, Func<CancellationToken, Task> work, bool cancelInFlight = false, bool linkShutdown = true,
        CancellationToken ct = default) => RunCoreAsync<int>(lane, async t => { await CA(work(t)); return 0; }, cancelInFlight, linkShutdown, ct);
    public async Task<IDisposable?> AcquireExclusiveGuardAsync(string lane, bool cancelInFlight = false, int timeoutMs = Timeout.Infinite,
        CancellationToken ct = default) => await CA(AcquireCancellableGuardAsync(lane, cancelInFlight, timeoutMs, ct));
    public Task<ExclusiveLaneGuard?> AcquireCancellableGuardAsync(string lane, bool cancelInFlight = false, int timeoutMs = Timeout.Infinite,
        CancellationToken ct = default) => AcquireGuardCoreAsync(lane, cancelInFlight, true, timeoutMs, false, ct);
    private static async Task CancelSlotsAsync(List<CtsSlot>? slots) { if (slots != null) foreach (var s in slots) await CA(s.TryCancelAsync()); }
    private bool IsSuperseded(CtsSlot slot, CancellationToken extCt, bool linkShutdown) =>
        slot.IsCancellationRequested && !extCt.IsCancellationRequested && (!linkShutdown || !_shutdownCts.IsCancellationRequested);
    public async Task BeginShutdownAsync() {
        if (_disposed) return; await CA(TryAsync(_shutdownCts.CancelAsync));
        foreach (var s in _lanes.Values) await CA(CancelSlotsAsync(s.DetachAllSlots()));
    }
    private async Task<ExclusiveLaneGuard?> AcquireGuardCoreAsync(
        string lane, bool cancelInFlight, bool linkShutdown, int timeoutMs, bool throwOnSuperseded, CancellationToken ct) {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var state = _lanes.GetOrAdd(lane, static _ => new LaneState()); Interlocked.Increment(ref state.PendingCount);
        var slot = new CtsSlot(); CancellationTokenSource? linked = null; var acquired = false;
        try {
            List<CtsSlot>? prev = null;
            lock (state.Gate) {
                if (cancelInFlight && state.ActiveSlots.Count > 0) { prev = [.. state.ActiveSlots]; state.ActiveSlots.Clear(); }
                state.ActiveSlots.Add(slot);
            }
            await CA(CancelSlotsAsync(prev));
            linked = linkShutdown ? CancellationTokenSource.CreateLinkedTokenSource(slot.Token, ct, _shutdownCts.Token)
                : CancellationTokenSource.CreateLinkedTokenSource(slot.Token, ct);
            try { acquired = await CA(state.Semaphore.WaitAsync(timeoutMs, linked.Token)); }
            catch (OperationCanceledException ex) when (throwOnSuperseded && IsSuperseded(slot, ct, linkShutdown))
                { throw new OperationSupersededException(lane, ex, slot.Token); }
            return acquired ? new ExclusiveLaneGuard(state, slot, linked) : null;
        } finally {
            if (!acquired) {
                lock (state.Gate) state.ActiveSlots.Remove(slot);
                linked?.Dispose(); slot.Dispose(); Interlocked.Decrement(ref state.PendingCount);
            }
        }
    }
    private async Task<T> RunCoreAsync<T>(
        string lane, Func<CancellationToken, Task<T>> work, bool cancelInFlight, bool linkShutdown, CancellationToken ct) {
        using var g = (await CA(AcquireGuardCoreAsync(lane, cancelInFlight, linkShutdown, Timeout.Infinite, true, ct)))!;
        if (g.Slot.IsCancellationRequested) throw new OperationSupersededException(lane, g.Slot.Token);
        try { return await CA(work(g.Token)); }
        catch (OperationCanceledException ex) when (IsSuperseded(g.Slot, ct, linkShutdown))
            { throw new OperationSupersededException(lane, ex, g.Slot.Token); }
    }
    public void Dispose() {
        if (_disposed) return; _disposed = true; Try(_shutdownCts.Cancel);
        foreach (var s in _lanes.Values) s.Dispose(); _lanes.Clear(); _shutdownCts.Dispose();
    }
}

public sealed class AutoNodeSelector {
    public const int DefaultSwitchToleranceMs = 30; public const double DefaultSwitchToleranceRatio = 0.15;
    public const long DefaultSampleTtlMs = 300_000;
    private readonly Lock _gate = new(); private int _cursor;
    private readonly Dictionary<string, (int? DelayMs, long ObservedAtMs)> _samples = new(ScOrd);
    public void Reset() { lock (_gate) { _samples.Clear(); _cursor = 0; } }
    public void RecordSamples(IEnumerable<(string Name, int? Delay)> samples, long nowMs)
        { lock (_gate) foreach (var (n, d) in samples) if (HasText(n)) _samples[n] = (d is > 0 ? d : null, nowMs); }
    public List<string> BuildProbeBatch(IReadOnlyList<string> routableNodes, string? currentNode, string? pinnedNode,
        bool forceAll, int? maxBatchOverride = null) {
        var count = routableNodes.Count; if (count == 0) return [];
        var def = forceAll || count <= 16 ? count : Math.Max(16, (count + 9) / 10);
        var size = !forceAll && maxBatchOverride is > 0 ? Math.Min(count, maxBatchOverride.Value) : def;
        var batch = new List<string>(size + 2); HashSet<string> seen = new(ScOrd);
        foreach (var p in (ReadOnlySpan<string?>)[currentNode, pinnedNode])
            if (HasText(p) && routableNodes.Contains(p, ScOrd) && seen.Add(p)) batch.Add(p);
        lock (_gate) {
            if (_cursor >= count) _cursor = 0; var inspected = 0;
            while (batch.Count < size && inspected < count)
                if (routableNodes[(_cursor + inspected++) % count] is var c && seen.Add(c)) batch.Add(c);
            _cursor = (_cursor + Math.Max(1, inspected)) % count;
        }
        return batch;
    }
    public string? ChooseTargetNode(IReadOnlyList<string> routableNodes, string? currentNode, long nowMs,
        int toleranceMs = DefaultSwitchToleranceMs, double toleranceRatio = DefaultSwitchToleranceRatio,
        long sampleTtlMs = DefaultSampleTtlMs) {
        if (routableNodes.Count == 0) return null;
        lock (_gate) {
            string? best = null; int bestDelay = int.MaxValue; int? curDelay = null;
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
    public static LogWindowSyncPlan PlanSync(IReadOnlyList<long> currentSequences, IReadOnlyList<LogEntry> entries,
        int windowStart, int visibleCount, bool sameFilterAndStyle) {
        if (visibleCount <= 0) return new(LogWindowSyncKind.Clear);
        var n = currentSequences.Count; if (!sameFilterAndStyle || n == 0) return new(LogWindowSyncKind.FullRebind);
        long c0 = currentSequences[0], cL = currentSequences[^1];
        long n0 = entries[windowStart].Sequence, nL = entries[windowStart + visibleCount - 1].Sequence;
        if (visibleCount >= n && c0 == n0 && cL == entries[windowStart + n - 1].Sequence)
            return new(LogWindowSyncKind.AppendTail, AppendFromOffset: n);
        if (visibleCount > n && visibleCount - n is var pre && c0 == entries[windowStart + pre].Sequence && cL == nL)
            return new(LogWindowSyncKind.PrependHead, PrependCount: pre);
        if (n0 > c0 && n0 <= cL)
            for (var sh = 1; sh < n; sh++) {
                if (currentSequences[sh] != n0) continue; var ov = n - sh;
                if (ov <= visibleCount && cL == entries[windowStart + ov - 1].Sequence)
                    return new(LogWindowSyncKind.SlideRingBuffer, RemoveFromHeadCount: sh, AppendFromOffset: ov);
                break;
            }
        return new(LogWindowSyncKind.FullRebind);
    }
}
public static class ConnectionAnalytics {
    private enum SortField { Time, DownRate, UpRate, DownTotal, UpTotal, Duration }
    private static ReadOnlySpan<ConnectionItem> AsSpan(IEnumerable<ConnectionItem> src) => src switch {
        List<ConnectionItem> list => CollectionsMarshal.AsSpan(list),
        ConnectionItem[] arr => arr, _ => CollectionsMarshal.AsSpan([.. src])
    };
    public static string GetProcessName(ConnectionItem c) => c.CachedProcessName ??=
        (HasText(c.Metadata.Process) ? c.Metadata.Process : c.Metadata.ProcessPath) is var r && HasText(r)
            ? Path.GetFileName(r.Trim()) : "";
    public static string GetHostOrIp(ConnectionItem c) =>
        c.CachedHostOrIp ??= HasText(c.Metadata.Host) ? c.Metadata.Host.Trim() : c.Metadata.DestinationIp.Trim();
    internal static long EnsureStartTicks(ConnectionItem c) => c.StartTicks != long.MinValue ? c.StartTicks : c.StartTicks =
        HasText(c.Start) && DateTimeOffset.TryParse(c.Start, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var dto) ? dto.UtcTicks : 0L;
    public static long GetDurationSeconds(ConnectionItem c, DateTimeOffset nowUtc) => GetDurationSeconds(c, nowUtc.UtcTicks);
    private static long GetDurationSeconds(ConnectionItem c, long nowTicks) => EnsureStartTicks(c) is <= 0 ? 0 : Math.Max(0,
        ((c.ClosedAtUnixMs > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(c.ClosedAtUnixMs).UtcTicks : nowTicks) - c.StartTicks)
        / TimeSpan.TicksPerSecond);
    public static string FormatDuration(long seconds) => Math.Max(0, seconds) switch {
        < 60 and var s => $"{s}s", < 3600 and var s => $"{s / 60}m {s % 60:00}s", var s => $"{s / 3600}h {s % 3600 / 60:00}m"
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
            var tok = i < chains.Length ? chains[i] : c.Rule; if (Blank(tok)) continue; var t = tok.AsSpan().Trim();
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
    public static bool IsDomainHost(string? host, out string normalizedDomain) {
        var t = (host ?? "").AsSpan().Trim().Trim("[]").Trim('.');
        normalizedDomain = t.IsEmpty || IPAddress.TryParse(t, out _) ? "" : t.ToString(); return normalizedDomain.Length > 0;
    }
    public static bool TryNormalizeIp(string? rawIp, out IPAddress? parsed) {
        var c = (rawIp ?? "").AsSpan().Trim().Trim("[]"); if (c.IndexOf('%') is > 0 and var z) c = c[..z];
        return IPAddress.TryParse(c, out parsed);
    }
    public static bool MatchesFilters(
        ConnectionItem c, string query, string netFilter, string routeFilter, string outboundFilter) {
        var m = c.Metadata;
        if ((!string.IsNullOrEmpty(netFilter) && !EqIc(m.Network, netFilter))
            || (!string.IsNullOrEmpty(routeFilter) && ClassifyRoute(c) != routeFilter)) return false;
        var chains = CollectionsMarshal.AsSpan(c.Chains);
        if (!string.IsNullOrEmpty(outboundFilter)) {
            var ok = chains.Length == 0 && EqIc(GetPrimaryOutbound(c), outboundFilter);
            for (var i = 0; i < chains.Length && !ok; i++) ok = chains[i].AsSpan().Trim().Equals(outboundFilter, IC);
            if (!ok) return false;
        }
        if (string.IsNullOrEmpty(query) || m.Host.Contains(query, IC) || m.DestinationIp.Contains(query, IC)
            || m.DestinationPort.Contains(query, IC) || m.SourceIp.Contains(query, IC) || m.Process.Contains(query, IC)
            || m.ProcessPath.Contains(query, IC) || c.Rule.Contains(query, IC) || c.RulePayload.Contains(query, IC)) return true;
        foreach (var ch in chains) if (ch.Contains(query, IC)) return true; return false;
    }
    public static List<ConnectionItem> SortConnections(
        IEnumerable<ConnectionItem> items, string sortBy, bool descending, DateTimeOffset nowUtc) {
        List<ConnectionItem> list = items is List<ConnectionItem> src ? new(src) : [.. items];
        if (list.Count <= 1) return list;
        var span = CollectionsMarshal.AsSpan(list);
        foreach (var item in span) if (item.StartTicks == long.MinValue) EnsureStartTicks(item);
        span.Sort(new ConnectionComparer(sortBy switch {
            "downRate" => SortField.DownRate, "upRate" => SortField.UpRate, "downTotal" => SortField.DownTotal,
            "upTotal" => SortField.UpTotal, "duration" => SortField.Duration, _ => SortField.Time
        }, descending, nowUtc.UtcTicks)); return list;
    }
    public static List<(string Name, int Count)> CollectDistinctOutbounds(IEnumerable<ConnectionItem> items) {
        Dictionary<string, (string Name, int Count)> counts = new(ScIc);
        foreach (var c in AsSpan(items)) {
            var ob = GetPrimaryOutbound(c); if (Blank(ob) || ob == "-") continue;
            ref var e = ref CollectionsMarshal.GetValueRefOrAddDefault(counts, ob, out var ex);
            e = ex ? (e.Name, e.Count + 1) : (ob, 1);
        }
        List<(string Name, int Count)> res = [.. counts.Values];
        CollectionsMarshal.AsSpan(res).Sort(static (a, b) =>
            b.Count != a.Count ? b.Count.CompareTo(a.Count) : ScIc.Compare(a.Name, b.Name)); return res;
    }
    public static List<ConnectionGroupStat> Aggregate(IEnumerable<ConnectionItem> activeRows, IEnumerable<ConnectionItem> closedRows,
        bool includeClosed, string groupBy, string query, string netFilter, string routeFilter, string outboundFilter) =>
        AggregateWithCounts(activeRows, closedRows, includeClosed, groupBy, query, netFilter, routeFilter, outboundFilter).Groups;
    public static (List<ConnectionGroupStat> Groups, int MatchedCount, int TcpCount, int UdpCount) AggregateWithCounts(
        IEnumerable<ConnectionItem> activeRows, IEnumerable<ConnectionItem> closedRows, bool includeClosed,
        string groupBy, string query, string netFilter, string routeFilter, string outboundFilter) {
        var closedSpan = includeClosed ? AsSpan(closedRows) : default;
        var seen = !closedSpan.IsEmpty ? new HashSet<string>(ScOrd) : null;
        Dictionary<string, ConnectionGroupStat> buckets = new(32, ScIc);
        var mode = groupBy switch { "host" => 1, "rule" => 2, "process" => 3, _ => 0 };
        var hasFilter = !string.IsNullOrEmpty(query) || !string.IsNullOrEmpty(netFilter)
            || !string.IsNullOrEmpty(routeFilter) || !string.IsNullOrEmpty(outboundFilter);
        long grand = 0; int matched = 0, tcp = 0, udp = 0;
        void Process(ReadOnlySpan<ConnectionItem> rows) {
            foreach (var c in rows) {
                if ((seen != null && !string.IsNullOrEmpty(c.Id) && !seen.Add(c.Id))
                    || (hasFilter && !MatchesFilters(c, query, netFilter, routeFilter, outboundFilter))) continue;
                matched++; if (EqIc(c.Metadata.Network, "tcp")) tcp++; else if (EqIc(c.Metadata.Network, "udp")) udp++;
                var key = (mode switch { 1 => GetHostOrIp(c), 2 => c.Rule.Trim(), 3 => GetProcessName(c),
                    _ => GetPrimaryOutbound(c) }) ?? "";
                ref var st = ref CollectionsMarshal.GetValueRefOrAddDefault(buckets, key, out var ex);
                if (!ex) st = new() { Key = key, DisplayName = key }; st!.ConnectionCount++;
                if (c.ClosedAtUnixMs == 0) { st.ActiveCount++; st.DownloadRate += c.DownloadRate; st.UploadRate += c.UploadRate; }
                st.Download += c.Download; st.Upload += c.Upload; grand += c.Download + c.Upload;
            }
        }
        Process(AsSpan(activeRows)); if (!closedSpan.IsEmpty) Process(closedSpan);
        List<ConnectionGroupStat> res = [.. buckets.Values]; var span = CollectionsMarshal.AsSpan(res);
        span.Sort(static (a, b) => (b.Download + b.Upload).CompareTo(a.Download + a.Upload) is not 0 and var c1 ? c1
            : (b.DownloadRate + b.UploadRate).CompareTo(a.DownloadRate + a.UploadRate) is not 0 and var c2 ? c2
            : b.ConnectionCount.CompareTo(a.ConnectionCount) is not 0 and var c3 ? c3 : ScIc.Compare(a.Key, b.Key));
        foreach (var s in span) s.TrafficShare = grand > 0 ? (double)(s.Download + s.Upload) / grand
            : matched > 0 ? (double)s.ConnectionCount / matched : 0.0;
        return (res, matched, tcp, udp);
    }
    private static int CompareStartFast(ConnectionItem a, ConnectionItem b) => a.StartTicks.CompareTo(b.StartTicks)
        is not 0 and var c ? c : a.StartTicks == 0 ? string.CompareOrdinal(a.Start ?? "", b.Start ?? "") : 0;
    private readonly struct ConnectionComparer(SortField field, bool desc, long nowTicks) : IComparer<ConnectionItem> {
        public int Compare(ConnectionItem? a, ConnectionItem? b) {
            if (ReferenceEquals(a, b)) return 0; if (a is null || b is null) return a is null ? -1 : 1;
            var cmp = field switch {
                SortField.DownRate => a.DownloadRate.CompareTo(b.DownloadRate),
                SortField.UpRate => a.UploadRate.CompareTo(b.UploadRate), SortField.DownTotal => a.Download.CompareTo(b.Download),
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
