using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Dart.Core.Models;
using Dart.Core.Storage;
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

/// <summary>
/// Shared cross-cutting host operations used by extracted mutation services
/// (RuleService, SubscriptionNodeService, ProfileActivationService, BackupRestoreService).
/// All members are invoked strictly outside AppStore._gate and must not re-enter CoreLifecycleLane.
/// </summary>
internal interface IMutationServiceHost {
    bool IsEnglish { get; }
    void MarkSavedPendingStartIfStopped();
    void RaiseStateChanged();
    void Log(string message);
    long BeginTxLog(string operation, string? resourceId = null);
    void EndTxLog(long txId, string operation, OperationResultStatus status, long elapsedMs, string? detail = null);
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
public enum RecoveryEntryPoint { Startup, RuntimeApplySuccess, ManualRetry }
public enum ResourceReadState { NotApplicable, Readable, Missing, ReadError }
public enum RecoveryHealthState { Healthy, RecoveryRequired, Unknown }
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
public sealed record RecoveryObservation(
    IReadOnlySet<string> ActiveInFlightTransactionIds,
    string? CurrentActiveSubId,
    ResourceReadState ActiveProfileReadState,
    string? CurrentActiveConfigHash,
    ResourceReadState TargetProfileReadState,
    string? TargetProfileConfigHash,
    ResourceReadState PreviousProfileReadState,
    string? PreviousProfileConfigHash,
    bool AllProtectedFilesPresent,
    string? MissingProtectedFile,
    bool CurrentEnableTun,
    bool SystemProxyOn,
    bool SystemProxyHealedOk,
    bool HasUnrestoredSystemProxyOwnership,
    bool CoreBinaryValid,
    string? CoreBinaryVersion,
    string? CoreBinarySha256,
    bool PreviousCoreBinaryAvailable,
    bool GeoDataValid,
    string? GeoDataSha256,
    bool PreviousGeoDataAvailable,
    bool IsCoreRunning,
    string? AppliedProfileId,
    string? AppliedConfigHash,
    bool? AppliedEnableTun,
    bool LastRunning,
    bool HasEffectiveProfile,
    string? ActualBackupManifestToken = null,
    bool IsStoreTrulyEmpty = false,
    bool BackupPayloadFilesHealthy = true);
public sealed record RecoveryStateSnapshot(
    RecoveryHealthState State,
    int PendingCount,
    IReadOnlyList<PendingRecoveryItem> Items,
    string? MessageEn,
    string? MessageZh,
    string? JournalError) {
    public static readonly RecoveryStateSnapshot HealthySnapshot =
        new(RecoveryHealthState.Healthy, 0, [], null, null, null);
}
public sealed record StartupRecoveryDecision(
    StartupRecoveryDecisionKind Kind,
    bool ShouldCleanTempFiles,
    bool ShouldCompleteJournal,
    string? RollbackTargetProfileId,
    string? UpdatedJournalPhase,
    string? DiagnosticMessageEn,
    string? DiagnosticMessageZh,
    bool IsInFlight = false,
    bool CanRetry = false);

public static class RecoveryEvaluator {
    private static bool CanMutate(RecoveryEntryPoint ep) => ep is RecoveryEntryPoint.Startup or RecoveryEntryPoint.ManualRetry;
    private static bool SameOpt(string? a, string? b) => (Blank(a) && Blank(b)) || Eq(a, b);
    private static string? PickRev(string? rev, string? fb) => HasText(rev) ? rev.Trim() : HasText(fb) ? fb.Trim() : null;
    private static string? PickConcreteSpec(string? rev, string? val) {
        foreach (var raw in (ReadOnlySpan<string?>)[rev, val]) {
            var t = raw?.Trim();
            if (HasText(t) && !EqIc(t, "updating")) return t;
        }
        return null;
    }
    private static string? StripShaPrefix(string? s) {
        if (Blank(s)) return null;
        var t = s.Trim();
        if (t.StartsWith("sha256:", IC)) t = t[7..].Trim();
        return t.Length > 0 ? t : null;
    }
    private static bool MatchesDigest(string? spec, string? actualSha256) {
        var a = StripShaPrefix(spec); var b = StripShaPrefix(actualSha256);
        return a != null && b != null && EqIc(a, b);
    }
    private static bool MatchesBinaryOrDigest(string? spec, string? actualVersion, string? actualSha256) {
        if (Blank(spec)) return false;
        if (MatchesDigest(spec, actualSha256)) return true;
        if (spec.Trim().StartsWith("sha256:", IC) || Blank(actualVersion)) return false;
        var ns = AppConstants.NormalizeVersionString(spec);
        var na = AppConstants.NormalizeVersionString(actualVersion);
        return ns != null && na != null && EqIc(ns, na);
    }
    internal static bool TryParseTunValue(string? raw, out bool tun) {
        var t = raw?.Trim();
        if (bool.TryParse(t, out tun)) return true;
        if (EqIc(t, "tun")) { tun = true; return true; }
        if (EqIc(t, "proxy")) { tun = false; return true; }
        tun = false; return false;
    }
    private static StartupRecoveryDecision InFlight() =>
        new(StartupRecoveryDecisionKind.KeepPendingApply, false, false, null, null, null, null, IsInFlight: true);
    private static StartupRecoveryDecision CleanTemp(RecoveryEntryPoint ep) =>
        new(StartupRecoveryDecisionKind.CleanTempAndComplete, CanMutate(ep), true, null, null, null, null);
    private static StartupRecoveryDecision Verified(RecoveryEntryPoint ep, string? noteEn = null, string? noteZh = null) =>
        new(StartupRecoveryDecisionKind.CompleteVerified, CanMutate(ep), true, null, null, noteEn, noteZh);
    private static StartupRecoveryDecision ContinueRollbackOrKeep(
        PendingTransactionRecord rec, RecoveryEntryPoint ep, string? targetId, string op, bool canRetry = true) {
        if (CanMutate(ep))
            return new(StartupRecoveryDecisionKind.ContinueRollbackToPrevious, true, false, targetId, "RollingBack",
                $"Continuing interrupted rollback for '{op}'.", $"正在继续上次中断的「{op}」回滚。", CanRetry: canRetry);
        return KeepRecovery(rec,
            $"Interrupted rollback for '{op}' has not completed and requires recovery.",
            $"「{op}」的中断回滚尚未完成，需要恢复。", canRetry);
    }
    private static StartupRecoveryDecision KeepRecovery(
        PendingTransactionRecord rec, string en, string zh, bool canRetry = false) {
        var reason = rec.FailureReason?.Trim();
        var msgEn = HasText(reason) ? $"{en} Reason: {reason}" : en;
        var msgZh = HasText(reason) ? $"{zh} 原因：{reason}" : zh;
        return new(StartupRecoveryDecisionKind.KeepRecoveryRequired, false, false, null, "RecoveryRequired",
            msgEn, msgZh, CanRetry: canRetry);
    }
    private static StartupRecoveryDecision ReadStateFailure(
        PendingTransactionRecord rec, ResourceReadState state, string subjectEn, string subjectZh, string ctxEn, string ctxZh,
        bool canRetry = false) =>
        state == ResourceReadState.ReadError
            ? KeepRecovery(rec, $"{subjectEn} read error while {ctxEn}.", $"{ctxZh}时{subjectZh}读取失败。", canRetry)
            : KeepRecovery(rec, $"{subjectEn} is missing while {ctxEn}.", $"{ctxZh}时{subjectZh}缺失。", canRetry);

    public static StartupRecoveryDecision Evaluate(
        PendingTransactionRecord rec, RecoveryObservation obs, RecoveryEntryPoint entryPoint) {
        ArgumentNullException.ThrowIfNull(rec);
        ArgumentNullException.ThrowIfNull(obs);
        if (obs.ActiveInFlightTransactionIds != null && HasText(rec.TransactionId)
            && obs.ActiveInFlightTransactionIds.Contains(rec.TransactionId))
            return InFlight();

        var phase = (rec.Phase ?? "").Trim();
        var op = (rec.OperationType ?? "").Trim();
        var opLabel = HasText(op) ? op : "Unknown";
        if (!IsSupportedOp(op))
            return KeepRecovery(rec,
                $"Unknown transaction operation '{opLabel}' cannot be automatically recovered.",
                $"未知事务类型「{opLabel}」无法自动恢复。", canRetry: false);

        if (EqIc(phase, "Preparing") || EqIc(phase, "Prepared") || EqIc(phase, "started"))
            return EvaluatePreparing(rec, obs, entryPoint, op, opLabel);
        if (EqIc(phase, "ApplyingExternal") || EqIc(phase, "CommittedIndex") || EqIc(phase, "RecoveryRequired"))
            return EvaluateApplyingCommittedOrRecovery(rec, obs, entryPoint, phase, op, opLabel);
        if (EqIc(phase, "RollingBack"))
            return EvaluateRollingBack(rec, obs, entryPoint, op, opLabel);

        var phaseLabel = HasText(phase) ? phase : "empty";
        return KeepRecovery(rec,
            $"Pending transaction '{opLabel}' has unrecognized phase '{phaseLabel}' and requires manual recovery.",
            $"未完成事务「{opLabel}」处于未知阶段「{phaseLabel}」，需要人工恢复。", canRetry: false);
    }

    private static bool IsSupportedOp(string op) =>
        EqIc(op, "ActivateProfile") || EqIc(op, "RestoreBackup") || EqIc(op, "SaveRawSubscription")
        || EqIc(op, "SwitchTunMode") || EqIc(op, "UpdateCoreBinary") || EqIc(op, "UpdateGeoData");

    private static StartupRecoveryDecision EvaluatePreparing(
        PendingTransactionRecord rec, RecoveryObservation obs, RecoveryEntryPoint ep, string op, string opLabel) {
        if (rec.RequiresActiveProfile && Blank(obs.CurrentActiveSubId))
            return KeepRecovery(rec,
                $"No active profile was found while recovering uncommitted '{opLabel}'.",
                $"恢复未提交的「{opLabel}」时未检测到当前活动配置。");
        if (obs.ActiveProfileReadState is ResourceReadState.ReadError or ResourceReadState.Missing)
            return ReadStateFailure(rec, obs.ActiveProfileReadState, "Active profile payload", "当前配置载荷",
                $"recovering uncommitted '{opLabel}'", $"恢复未提交的「{opLabel}」");
        if (HasText(obs.CurrentActiveSubId) && obs.ActiveProfileReadState != ResourceReadState.Readable)
            return ReadStateFailure(rec, ResourceReadState.ReadError, "Active profile payload", "当前配置载荷",
                $"recovering uncommitted '{opLabel}'", $"恢复未提交的「{opLabel}」");

        if (EqIc(op, "ActivateProfile")) {
            var baselineOk = SameOpt(obs.CurrentActiveSubId, rec.PreviousValue)
                && (Blank(rec.PreviousRevision) || Eq(obs.CurrentActiveConfigHash, rec.PreviousRevision));
            return baselineOk ? CleanTemp(ep) : KeepRecovery(rec,
                $"Active profile state diverged from expected baseline for uncommitted '{opLabel}'.",
                $"未提交的「{opLabel}」基线状态与当前活动配置不一致。", canRetry: HasText(rec.TargetValue));
        }
        if (EqIc(op, "SaveRawSubscription")) {
            var prevHash = PickRev(rec.PreviousRevision, rec.PreviousValue);
            if (Blank(rec.ResourceId))
                return KeepRecovery(rec, $"Missing target profile ID for uncommitted '{opLabel}'.",
                    $"未提交的「{opLabel}」缺少目标配置 ID。");
            if (obs.TargetProfileReadState != ResourceReadState.Readable)
                return ReadStateFailure(rec, obs.TargetProfileReadState, "Target profile payload", "目标配置载荷",
                    $"recovering uncommitted '{opLabel}'", $"恢复未提交的「{opLabel}」");
            var baselineOk = Blank(prevHash) || Eq(obs.TargetProfileConfigHash, prevHash);
            return baselineOk ? CleanTemp(ep) : KeepRecovery(rec,
                $"Subscription payload hash diverged from baseline for uncommitted '{opLabel}'.",
                $"未提交的「{opLabel}」配置版本哈希与基线不一致。");
        }
        if (EqIc(op, "RestoreBackup")) {
            var baselineOk = IsRestoreBackupPreviousBaselineIntact(rec, obs, allowBlankPreviousValueMatchAny: true);
            return baselineOk ? CleanTemp(ep) : KeepRecovery(rec,
                $"Baseline state could not be verified for uncommitted '{opLabel}'.",
                $"无法验证未提交的「{opLabel}」基线状态。");
        }
        if (EqIc(op, "SwitchTunMode")) {
            var proxyOk = obs.SystemProxyHealedOk && !obs.HasUnrestoredSystemProxyOwnership;
            var tunOk = Blank(rec.PreviousValue)
                || (TryParseTunValue(rec.PreviousValue, out var prevTun) && obs.CurrentEnableTun == prevTun);
            return proxyOk && tunOk ? CleanTemp(ep) : KeepRecovery(rec,
                $"System proxy or TUN baseline could not be verified for uncommitted '{opLabel}'.",
                $"无法验证未提交的「{opLabel}」系统代理或 TUN 基线状态。",
                canRetry: TryParseTunValue(rec.TargetValue, out _));
        }
        if (EqIc(op, "UpdateCoreBinary")) {
            var prevSpec = PickConcreteSpec(rec.PreviousRevision, rec.PreviousValue);
            var ok = obs.CoreBinaryValid
                && (prevSpec == null || MatchesBinaryOrDigest(prevSpec, obs.CoreBinaryVersion, obs.CoreBinarySha256));
            return ok ? CleanTemp(ep) : KeepRecovery(rec,
                $"Core binary failed integrity verification while recovering uncommitted '{opLabel}'.",
                $"恢复未提交的「{opLabel}」时内核文件完整性校验失败。", canRetry: true);
        }
        var prevGeoSpec = PickConcreteSpec(rec.PreviousRevision, rec.PreviousValue);
        var geoOk = obs.GeoDataValid && (prevGeoSpec == null || MatchesDigest(prevGeoSpec, obs.GeoDataSha256));
        return geoOk ? CleanTemp(ep) : KeepRecovery(rec,
            $"GeoData file failed integrity verification while recovering uncommitted '{opLabel}'.",
            $"恢复未提交的「{opLabel}」时 GeoData 文件完整性校验失败。", canRetry: true);
    }

    private static StartupRecoveryDecision EvaluateApplyingCommittedOrRecovery(
        PendingTransactionRecord rec, RecoveryObservation obs, RecoveryEntryPoint ep, string phase, string op, string opLabel) {
        if (!obs.SystemProxyHealedOk || obs.HasUnrestoredSystemProxyOwnership)
            return KeepRecovery(rec,
                $"System proxy ownership could not be healed while recovering '{opLabel}' ({phase}).",
                $"恢复「{opLabel}」（{phase}）时系统代理归属未能自动修复。");

        var isRecoveryReq = EqIc(phase, "RecoveryRequired");
        var isApplying = EqIc(phase, "ApplyingExternal");

        if (EqIc(op, "ActivateProfile")) {
            if ((rec.RequiresActiveProfile || HasText(rec.TargetValue)) && Blank(obs.CurrentActiveSubId))
                return KeepRecovery(rec,
                    $"No active profile was found while recovering '{opLabel}' ({phase}).",
                    $"恢复「{opLabel}」（{phase}）时未检测到当前活动配置。", canRetry: HasText(rec.TargetValue));
            if (obs.ActiveProfileReadState is ResourceReadState.ReadError or ResourceReadState.Missing)
                return ReadStateFailure(rec, obs.ActiveProfileReadState, "Active profile payload", "当前配置载荷",
                    $"recovering '{opLabel}' ({phase})", $"恢复「{opLabel}」（{phase}）", HasText(rec.TargetValue));
            var revOk = isRecoveryReq
                ? HasText(rec.TargetRevision) && Eq(obs.CurrentActiveConfigHash, rec.TargetRevision)
                : Blank(rec.TargetRevision) || Eq(obs.CurrentActiveConfigHash, rec.TargetRevision);
            var diskTargetOk = HasText(rec.TargetValue) && Eq(obs.CurrentActiveSubId, rec.TargetValue)
                && obs.ActiveProfileReadState == ResourceReadState.Readable && revOk;
            var needsRt = isRecoveryReq || obs.IsCoreRunning;
            var rtOk = !needsRt || (obs.IsCoreRunning && Eq(obs.AppliedProfileId, rec.TargetValue)
                && (Blank(rec.TargetRevision) || Eq(obs.AppliedConfigHash, rec.TargetRevision)));
            if (diskTargetOk && rtOk) return Verified(ep);
            if (isApplying && !obs.IsCoreRunning) {
                var prevOk = SameOpt(obs.CurrentActiveSubId, rec.PreviousValue)
                    && (Blank(rec.PreviousValue) || obs.ActiveProfileReadState == ResourceReadState.Readable)
                    && (Blank(rec.PreviousRevision) || Eq(obs.CurrentActiveConfigHash, rec.PreviousRevision));
                if (prevOk) return CleanTemp(ep);
            }
            if (diskTargetOk && needsRt && !rtOk)
                return KeepRecovery(rec,
                    $"Target profile '{rec.TargetValue}' is saved on disk but not yet verified in the running core for '{opLabel}' ({phase}).",
                    $"「{opLabel}」（{phase}）的目标配置已保存，但尚未在运行内核中验证生效。", canRetry: true);
            return KeepRecovery(rec,
                $"Active profile ID or version did not match expected state for '{opLabel}' ({phase}).",
                $"「{opLabel}」（{phase}）的当前活动配置或版本与预期不一致。", canRetry: HasText(rec.TargetValue));
        }

        if (EqIc(op, "RestoreBackup"))
            return EvaluateRestoreBackupApplyingCommittedOrRecovery(rec, obs, ep, phase, opLabel, isRecoveryReq, isApplying);

        if (EqIc(op, "SaveRawSubscription")) {
            if (Blank(obs.CurrentActiveSubId) && rec.RequiresActiveProfile)
                return KeepRecovery(rec,
                    $"No active profile was found while recovering '{opLabel}' ({phase}).",
                    $"恢复「{opLabel}」（{phase}）时未检测到当前活动配置。");
            var targetHash = PickRev(rec.TargetRevision, rec.TargetValue);
            var prevHash = PickRev(rec.PreviousRevision, rec.PreviousValue);
            if (Blank(rec.ResourceId) || Blank(targetHash))
                return KeepRecovery(rec,
                    $"Missing target profile ID or expected revision hash for '{opLabel}' ({phase}).",
                    $"「{opLabel}」（{phase}）缺少目标配置 ID 或预期版本哈希。");
            if (obs.TargetProfileReadState is ResourceReadState.ReadError or ResourceReadState.Missing)
                return ReadStateFailure(rec, obs.TargetProfileReadState, "Target profile payload", "目标配置载荷",
                    $"recovering '{opLabel}' ({phase})", $"恢复「{opLabel}」（{phase}）");
            var diskTargetOk = obs.TargetProfileReadState == ResourceReadState.Readable
                && Eq(obs.TargetProfileConfigHash, targetHash);
            var isTargetActive = Eq(obs.CurrentActiveSubId, rec.ResourceId);
            var needsRt = isTargetActive && (obs.IsCoreRunning || (isRecoveryReq && (obs.LastRunning || rec.RequiresActiveProfile)));
            var rtOk = !needsRt || (obs.IsCoreRunning && Eq(obs.AppliedProfileId, rec.ResourceId)
                && Eq(obs.AppliedConfigHash, targetHash));
            if (diskTargetOk && rtOk) return Verified(ep);
            if (isApplying && !obs.IsCoreRunning && obs.TargetProfileReadState == ResourceReadState.Readable
                && HasText(prevHash) && Eq(obs.TargetProfileConfigHash, prevHash))
                return CleanTemp(ep);
            if (diskTargetOk && needsRt && !rtOk)
                return KeepRecovery(rec,
                    $"Saved profile '{rec.ResourceId}' matches disk but is not yet verified in the running core for '{opLabel}' ({phase}).",
                    $"配置「{rec.ResourceId}」已保存，但尚未在运行内核中验证生效。", canRetry: true);
            return KeepRecovery(rec,
                $"Profile version hash did not match expected target or baseline for '{opLabel}' ({phase}).",
                $"「{opLabel}」（{phase}）的配置版本哈希与目标或基线均不匹配。");
        }

        if (EqIc(op, "SwitchTunMode")) {
            if (rec.RequiresActiveProfile && Blank(obs.CurrentActiveSubId))
                return KeepRecovery(rec,
                    $"No active profile was found while recovering '{opLabel}' ({phase}).",
                    $"恢复「{opLabel}」（{phase}）时未检测到当前活动配置。");
            if (obs.ActiveProfileReadState is ResourceReadState.ReadError or ResourceReadState.Missing)
                return ReadStateFailure(rec, obs.ActiveProfileReadState, "Active profile payload", "当前配置载荷",
                    $"recovering '{opLabel}' ({phase})", $"恢复「{opLabel}」（{phase}）");
            if (isRecoveryReq || HasText(rec.TargetValue) || obs.IsCoreRunning) {
                if (!TryParseTunValue(rec.TargetValue, out var targetTun))
                    return KeepRecovery(rec,
                        $"Target TUN mode value is missing or invalid for '{opLabel}' ({phase}).",
                        $"「{opLabel}」（{phase}）缺少或无法解析目标 TUN 模式状态。", canRetry: false);
                var diskTunOk = obs.CurrentEnableTun == targetTun && !(targetTun && obs.SystemProxyOn);
                var needsRt = isRecoveryReq || obs.IsCoreRunning;
                var rtTunOk = !needsRt || (obs.IsCoreRunning && obs.AppliedEnableTun == targetTun);
                if (diskTunOk && rtTunOk) return Verified(ep);
                if (isApplying && !obs.IsCoreRunning && TryParseTunValue(rec.PreviousValue, out var prevTun)
                    && obs.CurrentEnableTun == prevTun && !(prevTun && obs.SystemProxyOn))
                    return CleanTemp(ep);
                return KeepRecovery(rec,
                    $"TUN mode state did not match expected target '{targetTun}' for '{opLabel}' ({phase}).",
                    $"「{opLabel}」（{phase}）的 TUN 模式状态与预期目标不一致。", canRetry: true);
            }
            return Blank(obs.CurrentActiveSubId) || obs.ActiveProfileReadState == ResourceReadState.Readable
                ? CleanTemp(ep)
                : KeepRecovery(rec,
                    $"Active profile payload is unreadable while recovering '{opLabel}' ({phase}).",
                    $"恢复「{opLabel}」（{phase}）时检测到当前配置载荷不可读。");
        }

        if (EqIc(op, "UpdateCoreBinary")) {
            var targetSpec = PickConcreteSpec(rec.TargetRevision, rec.TargetValue);
            var prevSpec = PickConcreteSpec(rec.PreviousRevision, rec.PreviousValue);
            if (isRecoveryReq || targetSpec != null || obs.IsCoreRunning) {
                if (obs.CoreBinaryValid && targetSpec != null
                    && MatchesBinaryOrDigest(targetSpec, obs.CoreBinaryVersion, obs.CoreBinarySha256))
                    return Verified(ep);
                if (isApplying && !obs.IsCoreRunning && obs.CoreBinaryValid && prevSpec != null
                    && MatchesBinaryOrDigest(prevSpec, obs.CoreBinaryVersion, obs.CoreBinarySha256))
                    return CleanTemp(ep);
                return KeepRecovery(rec,
                    $"Core binary did not reach expected target version/digest for '{opLabel}' ({phase}).",
                    $"「{opLabel}」（{phase}）的内核文件未达到预期版本或校验值。", canRetry: true);
            }
            return obs.CoreBinaryValid ? CleanTemp(ep) : KeepRecovery(rec,
                $"Core binary is invalid after interrupted '{opLabel}' ({phase}).",
                $"中断的「{opLabel}」（{phase}）后内核文件校验失败。", canRetry: true);
        }

        var geoTargetSpec = PickConcreteSpec(rec.TargetRevision, rec.TargetValue);
        var geoPrevSpec = PickConcreteSpec(rec.PreviousRevision, rec.PreviousValue);
        if (isRecoveryReq || geoTargetSpec != null || obs.IsCoreRunning) {
            if (obs.GeoDataValid && geoTargetSpec != null && MatchesDigest(geoTargetSpec, obs.GeoDataSha256))
                return Verified(ep);
            if (isApplying && !obs.IsCoreRunning && obs.GeoDataValid && geoPrevSpec != null
                && MatchesDigest(geoPrevSpec, obs.GeoDataSha256))
                return CleanTemp(ep);
            return KeepRecovery(rec,
                $"GeoData file did not reach expected target digest for '{opLabel}' ({phase}).",
                $"「{opLabel}」（{phase}）的 GeoData 文件未达到预期校验值。", canRetry: true);
        }
        return obs.GeoDataValid ? CleanTemp(ep) : KeepRecovery(rec,
            $"GeoData file is invalid after interrupted '{opLabel}' ({phase}).",
            $"中断的「{opLabel}」（{phase}）后 GeoData 文件校验失败。", canRetry: true);
    }

    private static StartupRecoveryDecision EvaluateRollingBack(
        PendingTransactionRecord rec, RecoveryObservation obs, RecoveryEntryPoint ep, string op, string opLabel) {
        if (!obs.SystemProxyHealedOk || obs.HasUnrestoredSystemProxyOwnership)
            return KeepRecovery(rec,
                $"System proxy ownership could not be healed while finalizing rollback for '{opLabel}'.",
                $"完成「{opLabel}」回滚时系统代理归属未能自动修复。");

        if (EqIc(op, "ActivateProfile")) {
            if (SameOpt(obs.CurrentActiveSubId, rec.PreviousValue)) {
                var diskOk = Blank(rec.PreviousValue)
                    ? !rec.RequiresActiveProfile
                    : obs.ActiveProfileReadState == ResourceReadState.Readable
                        && (Blank(rec.PreviousRevision) || Eq(obs.CurrentActiveConfigHash, rec.PreviousRevision));
                var rtOk = !obs.IsCoreRunning || SameOpt(obs.AppliedProfileId, rec.PreviousValue);
                return diskOk && rtOk ? Verified(ep) : KeepRecovery(rec,
                    $"Rolled-back profile could not be verified for '{opLabel}'.",
                    $"无法验证「{opLabel}」回滚后的目标配置。", canRetry: diskOk && !rtOk);
            }
            if (HasText(rec.PreviousValue) && obs.PreviousProfileReadState == ResourceReadState.Readable
                && (Blank(rec.PreviousRevision) || Eq(obs.PreviousProfileConfigHash, rec.PreviousRevision)))
                return ContinueRollbackOrKeep(rec, ep, rec.PreviousValue, opLabel);
            return obs.PreviousProfileReadState == ResourceReadState.ReadError
                ? ReadStateFailure(rec, obs.PreviousProfileReadState, "Previous profile payload", "原配置载荷",
                    $"continuing rollback for '{opLabel}'", $"继续「{opLabel}」回滚")
                : KeepRecovery(rec,
                    $"Previous profile is unavailable or mismatched while continuing rollback for '{opLabel}'.",
                    $"继续「{opLabel}」回滚时原配置不可用或版本不匹配。");
        }
        if (EqIc(op, "SaveRawSubscription")) {
            var prevHash = PickRev(rec.PreviousRevision, rec.PreviousValue);
            var diskPrevOk = HasText(rec.ResourceId) && obs.TargetProfileReadState == ResourceReadState.Readable
                && HasText(prevHash) && Eq(obs.TargetProfileConfigHash, prevHash);
            var rtPrevOk = !obs.IsCoreRunning || !Eq(obs.CurrentActiveSubId, rec.ResourceId)
                || (Eq(obs.AppliedProfileId, rec.ResourceId) && Eq(obs.AppliedConfigHash, prevHash));
            if (diskPrevOk && rtPrevOk) return Verified(ep);
            if (!diskPrevOk && HasText(rec.ResourceId) && obs.PreviousProfileReadState == ResourceReadState.Readable
                && (Blank(prevHash) || Eq(obs.PreviousProfileConfigHash, prevHash)))
                return ContinueRollbackOrKeep(rec, ep, rec.ResourceId, opLabel);
            return KeepRecovery(rec,
                $"Previous profile snapshot is unavailable or mismatched while rolling back '{opLabel}'.",
                $"回滚「{opLabel}」时原配置快照不可用或版本不匹配。", canRetry: diskPrevOk && !rtPrevOk);
        }
        if (EqIc(op, "RestoreBackup")) {
            var prevHasManifest = BackupManifestVerifier.TryParse(rec.PreviousRevision, out _);
            var diskOk = SameOpt(obs.CurrentActiveSubId, rec.PreviousValue)
                && (Blank(rec.PreviousValue)
                    ? (prevHasManifest
                        ? IsRestoreBackupPreviousBaselineIntact(rec, obs, allowBlankPreviousValueMatchAny: false)
                        : !rec.RequiresActiveProfile && Blank(rec.PreviousRevision))
                    : obs.ActiveProfileReadState == ResourceReadState.Readable
                        && IsRestoreBackupPreviousBaselineIntact(rec, obs, allowBlankPreviousValueMatchAny: false));
            var rtOk = !obs.IsCoreRunning || SameOpt(obs.AppliedProfileId, rec.PreviousValue);
            return diskOk && rtOk ? Verified(ep) : KeepRecovery(rec,
                $"Backup rollback for '{opLabel}' is incomplete and requires manual recovery.",
                $"「{opLabel}」的备份回滚未完成，需要人工恢复。", canRetry: diskOk && !rtOk);
        }
        if (EqIc(op, "SwitchTunMode")) {
            if (!TryParseTunValue(rec.PreviousValue, out var prevTun))
                return KeepRecovery(rec,
                    $"Previous TUN mode state is missing or invalid while rolling back '{opLabel}'.",
                    $"回滚「{opLabel}」时缺少或无法解析原 TUN 模式状态。");
            if (obs.CurrentEnableTun == prevTun)
                return !obs.IsCoreRunning || obs.AppliedEnableTun == prevTun ? Verified(ep) : KeepRecovery(rec,
                    $"Rolled-back TUN mode is saved but not yet applied to the running core for '{opLabel}'.",
                    $"「{opLabel}」回滚后的 TUN 模式尚未在运行内核中生效。", canRetry: true);
            return ContinueRollbackOrKeep(rec, ep, null, opLabel);
        }
        if (EqIc(op, "UpdateCoreBinary")) {
            var prevSpec = PickConcreteSpec(rec.PreviousRevision, rec.PreviousValue);
            var ok = obs.CoreBinaryValid
                && (prevSpec == null || MatchesBinaryOrDigest(prevSpec, obs.CoreBinaryVersion, obs.CoreBinarySha256));
            return ok ? Verified(ep) : KeepRecovery(rec,
                $"Core binary is still invalid or mismatched after rollback for '{opLabel}'.",
                $"「{opLabel}」回滚后内核文件仍然无效或版本不匹配。", canRetry: true);
        }
        var prevGeoSpec = PickConcreteSpec(rec.PreviousRevision, rec.PreviousValue);
        var geoOk = obs.GeoDataValid && (prevGeoSpec == null || MatchesDigest(prevGeoSpec, obs.GeoDataSha256));
        return geoOk ? Verified(ep) : KeepRecovery(rec,
            $"GeoData file is still invalid or mismatched after rollback for '{opLabel}'.",
            $"「{opLabel}」回滚后 GeoData 文件仍然无效或校验值不匹配。", canRetry: true);
    }

    private enum RestoreBackupRevisionKind { Empty, ManifestV1, EmptyStore, LegacySha256, UnknownOrMalformed }

    private static RestoreBackupRevisionKind ClassifyRestoreBackupRevision(
        string? raw, out BackupManifest? manifest, out string? trimmed) {
        manifest = null;
        trimmed = raw?.Trim();
        if (Blank(trimmed)) return RestoreBackupRevisionKind.Empty;
        if (BackupManifestVerifier.TryParse(trimmed, out manifest)) return RestoreBackupRevisionKind.ManifestV1;
        if (EqIc(trimmed, "empty-store")) return RestoreBackupRevisionKind.EmptyStore;
        if (BackupManifestVerifier.IsExactHex(trimmed.AsSpan(), 64)) return RestoreBackupRevisionKind.LegacySha256;
        return RestoreBackupRevisionKind.UnknownOrMalformed;
    }

    private static bool IsRestoreBackupPreviousBaselineIntact(
        PendingTransactionRecord rec, RecoveryObservation obs, bool allowBlankPreviousValueMatchAny) {
        var idOk = Blank(rec.PreviousValue)
            ? (allowBlankPreviousValueMatchAny || Blank(obs.CurrentActiveSubId))
            : Eq(obs.CurrentActiveSubId, rec.PreviousValue) && obs.ActiveProfileReadState == ResourceReadState.Readable;
        if (!idOk) return false;
        if (Blank(rec.PreviousRevision)) return true;
        if (BackupManifestVerifier.TryParse(rec.PreviousRevision, out var expPrev))
            return obs.BackupPayloadFilesHealthy
                && BackupManifestVerifier.TryParse(obs.ActualBackupManifestToken, out var actPrev)
                && expPrev == actPrev;
        if (EqIc(rec.PreviousRevision.Trim(), "empty-store"))
            return Blank(obs.CurrentActiveSubId) && !obs.HasEffectiveProfile
                && obs.IsStoreTrulyEmpty && obs.BackupPayloadFilesHealthy;
        return HasText(obs.CurrentActiveConfigHash) && EqIc(obs.CurrentActiveConfigHash, rec.PreviousRevision.Trim());
    }

    internal static bool CanRetryRestoreBackupApply(PendingTransactionRecord rec, RecoveryObservation obs) {
        ArgumentNullException.ThrowIfNull(rec);
        ArgumentNullException.ThrowIfNull(obs);
        if (!obs.AllProtectedFilesPresent || !obs.BackupPayloadFilesHealthy) return false;
        if (!HasText(rec.TargetValue) && !obs.HasEffectiveProfile) return false;
        if (rec.RequiresActiveProfile && Blank(obs.CurrentActiveSubId)) return false;
        if (obs.ActiveProfileReadState is ResourceReadState.ReadError or ResourceReadState.Missing) return false;
        var kind = ClassifyRestoreBackupRevision(rec.TargetRevision, out var expectedManifest, out var rev);
        var idOk = Blank(rec.TargetValue)
            ? !rec.RequiresActiveProfile && Blank(obs.CurrentActiveSubId)
            : Eq(obs.CurrentActiveSubId, rec.TargetValue) && obs.ActiveProfileReadState == ResourceReadState.Readable;
        if (!idOk) return false;
        if (kind == RestoreBackupRevisionKind.ManifestV1 && expectedManifest != null)
            return BackupManifestVerifier.TryParse(obs.ActualBackupManifestToken, out var actualManifest)
                && actualManifest != null
                && BackupManifestVerifier.GetMismatchedSections(expectedManifest, actualManifest, obs.BackupPayloadFilesHealthy).Count == 0;
        if (kind == RestoreBackupRevisionKind.LegacySha256 && HasText(rec.TargetValue) && rev != null)
            return HasText(obs.CurrentActiveConfigHash) && EqIc(obs.CurrentActiveConfigHash, rev);
        return false;
    }

    private static StartupRecoveryDecision EvaluateRestoreBackupApplyingCommittedOrRecovery(
        PendingTransactionRecord rec, RecoveryObservation obs, RecoveryEntryPoint ep,
        string phase, string opLabel, bool isRecoveryReq, bool isApplying) {
        if (!obs.AllProtectedFilesPresent)
            return KeepRecovery(rec,
                $"Protected backup file '{obs.MissingProtectedFile ?? "unknown"}' is missing for '{opLabel}' ({phase}).",
                $"「{opLabel}」（{phase}）所需的受保护备份文件「{obs.MissingProtectedFile ?? "未知"}」缺失。");

        var kind = ClassifyRestoreBackupRevision(rec.TargetRevision, out var expectedManifest, out var rev);
        if (kind == RestoreBackupRevisionKind.UnknownOrMalformed
            || (kind == RestoreBackupRevisionKind.LegacySha256 && Blank(rec.TargetValue))) {
            var badTok = HasText(rev) ? rev : "unknown";
            return KeepRecovery(rec,
                $"Unrecognized or invalid backup target revision '{badTok}' for '{opLabel}' ({phase}).",
                $"「{opLabel}」（{phase}）的目标备份校验标记「{badTok}」无效或不受支持。", canRetry: false);
        }

        if (kind == RestoreBackupRevisionKind.Empty) {
            if (isApplying && !obs.IsCoreRunning
                && (HasText(rec.PreviousValue) || HasText(rec.PreviousRevision))
                && IsRestoreBackupPreviousBaselineIntact(rec, obs, allowBlankPreviousValueMatchAny: false))
                return CleanTemp(ep);
            return KeepRecovery(rec,
                $"Legacy backup restore record is missing target revision evidence for '{opLabel}' ({phase}).",
                $"旧版「{opLabel}」（{phase}）记录缺少目标版本校验依据，无法自动确认已完成。", canRetry: false);
        }

        var canFallbackPrev = isApplying && !obs.IsCoreRunning
            && (HasText(rec.PreviousValue) || HasText(rec.PreviousRevision))
            && IsRestoreBackupPreviousBaselineIntact(rec, obs, allowBlankPreviousValueMatchAny: false);

        if (obs.ActiveProfileReadState is ResourceReadState.ReadError or ResourceReadState.Missing)
            return ReadStateFailure(rec, obs.ActiveProfileReadState, "Active profile payload", "当前配置载荷",
                $"recovering '{opLabel}' ({phase})", $"恢复「{opLabel}」（{phase}）");

        var proxyAndTunOk = obs.SystemProxyHealedOk && !obs.HasUnrestoredSystemProxyOwnership
            && !(obs.CurrentEnableTun && obs.SystemProxyOn);

        if (kind == RestoreBackupRevisionKind.EmptyStore) {
            var emptyOk = Blank(rec.TargetValue) && !rec.RequiresActiveProfile
                && Blank(obs.CurrentActiveSubId) && !obs.HasEffectiveProfile
                && obs.IsStoreTrulyEmpty && obs.BackupPayloadFilesHealthy
                && obs.AllProtectedFilesPresent && !obs.IsCoreRunning && proxyAndTunOk;
            if (emptyOk) return Verified(ep);
            if (canFallbackPrev) return CleanTemp(ep);
            if (!obs.BackupPayloadFilesHealthy)
                return KeepRecovery(rec,
                    $"Backup payload files failed integrity verification (files) for '{opLabel}' ({phase}).",
                    $"「{opLabel}」（{phase}）的备份载荷文件完整性校验失败（files）。", canRetry: false);
            if (!obs.IsStoreTrulyEmpty || HasText(obs.CurrentActiveSubId) || obs.HasEffectiveProfile)
                return KeepRecovery(rec,
                    $"Target backup expects an empty store, but store data still exists for '{opLabel}' ({phase}).",
                    $"「{opLabel}」（{phase}）预期为空库，但当前仍存在订阅、节点或规则数据。", canRetry: false);
            if (obs.IsCoreRunning)
                return KeepRecovery(rec,
                    $"Target backup expects an empty store, but the core is still running for '{opLabel}' ({phase}).",
                    $"「{opLabel}」（{phase}）预期为空库，但内核仍在运行。", canRetry: false);
            return KeepRecovery(rec,
                $"Empty-store backup target verification failed for '{opLabel}' ({phase}).",
                $"「{opLabel}」（{phase}）的空库目标状态校验未通过。", canRetry: false);
        }

        if (rec.RequiresActiveProfile && Blank(obs.CurrentActiveSubId)) {
            if (canFallbackPrev) return CleanTemp(ep);
            return KeepRecovery(rec,
                $"No active profile was found while recovering '{opLabel}' ({phase}).",
                $"恢复「{opLabel}」（{phase}）时未检测到当前活动配置。");
        }

        var idOk = Blank(rec.TargetValue)
            ? !rec.RequiresActiveProfile && Blank(obs.CurrentActiveSubId)
            : Eq(obs.CurrentActiveSubId, rec.TargetValue) && obs.ActiveProfileReadState == ResourceReadState.Readable;
        var hasRunnableTarget = HasText(rec.TargetValue) || obs.HasEffectiveProfile;
        var expectedAppliedId = HasText(rec.TargetValue) ? rec.TargetValue : DartController.CustomOnlyProfileId;
        var tunRtOk = !obs.AppliedEnableTun.HasValue || obs.AppliedEnableTun.Value == obs.CurrentEnableTun;

        if (kind == RestoreBackupRevisionKind.ManifestV1 && expectedManifest != null) {
            if (!BackupManifestVerifier.TryParse(obs.ActualBackupManifestToken, out var actualManifest) || actualManifest == null) {
                if (canFallbackPrev) return CleanTemp(ep);
                return KeepRecovery(rec,
                    $"Actual on-disk backup manifest could not be verified (files) for '{opLabel}' ({phase}).",
                    $"无法核验「{opLabel}」（{phase}）的磁盘备份清单（files）。", canRetry: false);
            }
            var mismatched = BackupManifestVerifier.GetMismatchedSections(
                expectedManifest, actualManifest, obs.BackupPayloadFilesHealthy);
            if (!idOk || mismatched.Count > 0) {
                if (canFallbackPrev) return CleanTemp(ep);
                if (mismatched.Count > 0) {
                    var sections = string.Join(", ", mismatched);
                    return KeepRecovery(rec,
                        $"Restored backup manifest mismatch in section(s): {sections} for '{opLabel}' ({phase}).",
                        $"「{opLabel}」（{phase}）恢复后的备份清单校验不匹配，差异项：{sections}。", canRetry: false);
                }
                return KeepRecovery(rec,
                    $"Restored active profile ID did not match expected backup target for '{opLabel}' ({phase}).",
                    $"「{opLabel}」（{phase}）恢复后的活动配置 ID 与目标备份不一致。", canRetry: false);
            }
            if (!proxyAndTunOk)
                return KeepRecovery(rec,
                    $"System proxy and TUN state conflict while verifying '{opLabel}' ({phase}).",
                    $"验证「{opLabel}」（{phase}）时系统代理与 TUN 状态冲突。", canRetry: hasRunnableTarget);
            if (!hasRunnableTarget)
                return !obs.IsCoreRunning ? Verified(ep) : KeepRecovery(rec,
                    $"Restored backup has no runnable profile, but core is still running for '{opLabel}' ({phase}).",
                    $"「{opLabel}」（{phase}）恢复后无活动可运行配置，但内核仍在运行。", canRetry: false);
            var needsRt = isRecoveryReq || obs.IsCoreRunning;
            var hashRtOk = !HasText(rec.TargetValue)
                || (HasText(obs.CurrentActiveConfigHash) && EqIc(obs.AppliedConfigHash, obs.CurrentActiveConfigHash));
            var rtOk = !needsRt || (obs.IsCoreRunning && Eq(obs.AppliedProfileId, expectedAppliedId) && hashRtOk && tunRtOk);
            if (rtOk) return Verified(ep);
            return KeepRecovery(rec,
                $"Restored backup is committed on disk but not yet verified in the running core for '{opLabel}' ({phase}).",
                $"「{opLabel}」（{phase}）已提交到磁盘，但尚未在运行内核中验证生效。", canRetry: true);
        }

        // Legacy 64-hex active-subscription-only record (HasText(rec.TargetValue) guaranteed above)
        var legacyDiskOk = idOk && obs.BackupPayloadFilesHealthy
            && HasText(obs.CurrentActiveConfigHash) && EqIc(obs.CurrentActiveConfigHash, rev);
        if (!legacyDiskOk) {
            if (canFallbackPrev) return CleanTemp(ep);
            if (!obs.BackupPayloadFilesHealthy)
                return KeepRecovery(rec,
                    $"Backup payload files failed integrity verification (files) for legacy '{opLabel}' ({phase}).",
                    $"旧版「{opLabel}」（{phase}）的备份载荷文件完整性校验失败（files）。", canRetry: false);
            return KeepRecovery(rec,
                $"Restored profile ID or legacy active-profile hash did not match target for '{opLabel}' ({phase}).",
                $"「{opLabel}」（{phase}）恢复后的活动配置 ID 或旧版配置哈希与目标不一致。", canRetry: false);
        }
        if (!proxyAndTunOk)
            return KeepRecovery(rec,
                $"System proxy and TUN state conflict while verifying legacy '{opLabel}' ({phase}).",
                $"验证旧版「{opLabel}」（{phase}）时系统代理与 TUN 状态冲突。", canRetry: true);
        var legacyNeedsRt = isRecoveryReq || obs.IsCoreRunning;
        var legacyRtOk = !legacyNeedsRt
            || (obs.IsCoreRunning && Eq(obs.AppliedProfileId, rec.TargetValue)
                && EqIc(obs.AppliedConfigHash, rev) && tunRtOk);
        if (legacyRtOk)
            return Verified(ep,
                "Legacy active-profile hash verified (active subscription only; non-active backup sections were not verified).",
                "已按旧版活动配置哈希完成部分校验（仅核验活动订阅，未核验非活动备份数据）。");
        return KeepRecovery(rec,
            $"Legacy restored active profile is saved on disk but not yet verified in the running core for '{opLabel}' ({phase}).",
            $"旧版「{opLabel}」（{phase}）的活动配置已落盘，但尚未在运行内核中验证生效。", canRetry: true);
    }
}

public static class StartupRecoveryEvaluator {
    private static readonly HashSet<string> EmptyInFlight = new(ScOrd);

    public static StartupRecoveryDecision Evaluate(PendingTransactionRecord rec, StartupRecoveryObservation obs) {
        ArgumentNullException.ThrowIfNull(rec);
        ArgumentNullException.ThrowIfNull(obs);
        var activeRead = Blank(obs.CurrentActiveSubId)
            ? (obs.ActiveProfilePayloadReadable ? ResourceReadState.NotApplicable : ResourceReadState.ReadError)
            : (obs.ActiveProfilePayloadReadable ? ResourceReadState.Readable : ResourceReadState.ReadError);
        var prevRead = obs.PreviousProfileExistsAndReadable ? ResourceReadState.Readable : ResourceReadState.Missing;
        var hasTargetMatch = HasText(rec.ResourceId) && Eq(obs.CurrentActiveSubId, rec.ResourceId);
        var targetRead = hasTargetMatch ? activeRead
            : HasText(rec.ResourceId) ? ResourceReadState.Missing : ResourceReadState.NotApplicable;
        return RecoveryEvaluator.Evaluate(rec, new RecoveryObservation(
            ActiveInFlightTransactionIds: EmptyInFlight,
            CurrentActiveSubId: obs.CurrentActiveSubId,
            ActiveProfileReadState: activeRead,
            CurrentActiveConfigHash: obs.CurrentActiveConfigHash,
            TargetProfileReadState: targetRead,
            TargetProfileConfigHash: hasTargetMatch ? obs.CurrentActiveConfigHash : null,
            PreviousProfileReadState: prevRead,
            PreviousProfileConfigHash: obs.PreviousProfileConfigHash,
            AllProtectedFilesPresent: true,
            MissingProtectedFile: null,
            CurrentEnableTun: obs.CurrentEnableTun,
            SystemProxyOn: false,
            SystemProxyHealedOk: obs.SystemProxyHealedOk,
            HasUnrestoredSystemProxyOwnership: obs.HasUnrestoredSystemProxyOwnership,
            CoreBinaryValid: obs.CoreBinaryValid,
            CoreBinaryVersion: null,
            CoreBinarySha256: null,
            PreviousCoreBinaryAvailable: obs.PreviousCoreBinaryAvailable,
            GeoDataValid: obs.GeoDataValid,
            GeoDataSha256: null,
            PreviousGeoDataAvailable: obs.PreviousGeoDataAvailable,
            IsCoreRunning: false,
            AppliedProfileId: null,
            AppliedConfigHash: null,
            AppliedEnableTun: null,
            LastRunning: obs.LastRunning,
            HasEffectiveProfile: obs.HasEffectiveProfile), RecoveryEntryPoint.Startup);
    }
}

public sealed class RecoveryCoordinator(TransactionJournal transactions) {
    private sealed class InFlightScope(RecoveryCoordinator owner, string txId) : IDisposable {
        private int _disposed;
        public void Dispose() { if (Interlocked.Exchange(ref _disposed, 1) == 0) owner.ReleaseInFlight(txId); }
    }
    private static readonly HashSet<string> EmptySet = new(ScOrd);
    private readonly Lock _inFlightGate = new();
    private readonly Dictionary<string, int> _inFlight = new(ScOrd);
    private volatile RecoveryStateSnapshot _summary = RecoveryStateSnapshot.HealthySnapshot;
    public RecoveryStateSnapshot CurrentSummary => _summary;

    public IDisposable TrackInFlight(string transactionId) {
        if (Blank(transactionId)) return new InFlightScope(this, "");
        lock (_inFlightGate) _inFlight[transactionId] = _inFlight.GetValueOrDefault(transactionId) + 1;
        return new InFlightScope(this, transactionId);
    }
    private void ReleaseInFlight(string txId) {
        if (Blank(txId)) return;
        lock (_inFlightGate) {
            if (!_inFlight.TryGetValue(txId, out var c)) return;
            if (c <= 1) _inFlight.Remove(txId); else _inFlight[txId] = c - 1;
        }
    }
    public IReadOnlySet<string> SnapshotInFlight() {
        lock (_inFlightGate) return _inFlight.Count == 0 ? EmptySet : new HashSet<string>(_inFlight.Keys, ScOrd);
    }

    public RecoveryStateSnapshot RefreshSummary(
        Func<PendingTransactionRecord, RecoveryObservation> observe, bool isEn,
        string? externalIssueEn = null, string? externalIssueZh = null) {
        if (!transactions.TryListPending(out var pending, out var readErr))
            return SetReadErrorSummary(readErr, null, RecoveryEntryPoint.RuntimeApplySuccess);
        return BuildAndPublishSummary(pending, null, observe, RecoveryEntryPoint.RuntimeApplySuccess,
            isEn, null, externalIssueEn, externalIssueZh);
    }

    public RecoveryStateSnapshot Reconcile(
        RecoveryEntryPoint entryPoint,
        Func<PendingTransactionRecord, RecoveryObservation> observe,
        Action<PendingTransactionRecord, StartupRecoveryDecision>? executeRollbackAction,
        Action? cleanTempFiles,
        Action? pruneOrphans,
        Action<string>? log,
        bool isEn,
        string? externalIssueEn = null,
        string? externalIssueZh = null) {
        if (!transactions.TryListPending(out var initial, out var readErr))
            return SetReadErrorSummary(readErr, log, entryPoint);

        var canMutate = entryPoint is RecoveryEntryPoint.Startup or RecoveryEntryPoint.ManualRetry;
        var completedAny = false;
        string? ioErrSeen = null;
        Dictionary<string, (StartupRecoveryDecision Decision, string? En, string? Zh)> evalMap = new(ScOrd);

        void TryMarkRecReq(string txId, string? reason) {
            try { transactions.MarkRecoveryRequired(txId, reason); }
            catch (Exception ex) { ioErrSeen ??= TransactionJournal.SanitizeReason(ex.Message) ?? "Journal write failed."; }
        }

        foreach (var rec in initial) {
            var obs = observe(rec);
            if (obs.ActiveInFlightTransactionIds != null && obs.ActiveInFlightTransactionIds.Contains(rec.TransactionId)) continue;

            if (canMutate && !EqIc(rec.Phase, "RecoveryRequired") && rec.RetryCount >= 2) {
                var en = $"Startup recovery stopped retrying transaction '{rec.OperationType}' after reaching retry limit.";
                var zh = $"事务「{rec.OperationType}」已达到启动恢复重试上限，需人工检查。";
                TryMarkRecReq(rec.TransactionId, isEn ? en : zh);
                var decCap = new StartupRecoveryDecision(StartupRecoveryDecisionKind.KeepRecoveryRequired,
                    false, false, null, "RecoveryRequired", en, zh, CanRetry: false);
                evalMap[rec.TransactionId] = (decCap, en, zh);
                log?.Invoke($"Recovery warning ({entryPoint}): {(isEn ? en : zh)}");
                continue;
            }

            var decision = RecoveryEvaluator.Evaluate(rec, obs, entryPoint);
            if (decision.IsInFlight) continue;

            switch (decision.Kind) {
                case StartupRecoveryDecisionKind.CleanTempAndComplete:
                case StartupRecoveryDecisionKind.CompleteVerified:
                    if (decision.ShouldCleanTempFiles) cleanTempFiles?.Invoke();
                    if (transactions.TryCompleteVerified(rec.TransactionId, rec.Phase, rec.TargetValue, rec.TargetRevision,
                        out var changed, out var ioErr)) {
                        completedAny = true;
                        var detail = HasText(decision.DiagnosticMessageEn) ? $" ({decision.DiagnosticMessageEn})" : "";
                        log?.Invoke($"Recovery ({entryPoint}) reconciled {rec.OperationType} ({rec.Phase}) -> {decision.Kind}.{detail}");
                    } else if (HasText(ioErr)) {
                        ioErrSeen ??= ioErr;
                        var en = $"Failed to persist completion for '{rec.OperationType}': {ioErr}";
                        var zh = $"持久化完成「{rec.OperationType}」失败：{ioErr}";
                        evalMap[rec.TransactionId] = (new(StartupRecoveryDecisionKind.KeepRecoveryRequired,
                            false, false, null, rec.Phase, en, zh, CanRetry: decision.CanRetry), en, zh);
                        log?.Invoke($"Recovery journal write error ({entryPoint}): {en}");
                    } else if (changed) {
                        log?.Invoke($"Recovery ({entryPoint}) skipped '{rec.OperationType}' ({rec.TransactionId}): changed concurrently.");
                    }
                    break;
                case StartupRecoveryDecisionKind.ContinueRollbackToPrevious: {
                    var incOk = false;
                    try { incOk = transactions.TryIncrementRetry(rec.TransactionId, 2); }
                    catch (Exception ex) { ioErrSeen ??= TransactionJournal.SanitizeReason(ex.Message) ?? "Journal write failed."; }
                    if (!incOk) {
                        var en = HasText(ioErrSeen) ? $"Failed to update rollback retry counter: {ioErrSeen}"
                            : "Startup rollback exceeded retry limit.";
                        var zh = HasText(ioErrSeen) ? $"更新回滚重试计数失败：{ioErrSeen}" : "启动回滚超过重试上限，需人工检查。";
                        if (ioErrSeen == null) TryMarkRecReq(rec.TransactionId, isEn ? en : zh);
                        evalMap[rec.TransactionId] = (new(StartupRecoveryDecisionKind.KeepRecoveryRequired,
                            false, false, null, "RecoveryRequired", en, zh), en, zh);
                        log?.Invoke($"Recovery warning ({entryPoint}): {(isEn ? en : zh)}");
                        break;
                    }
                    Try(() => executeRollbackAction?.Invoke(rec, decision));
                    var dec2 = RecoveryEvaluator.Evaluate(rec, observe(rec), entryPoint);
                    if (dec2.ShouldCompleteJournal) {
                        if (dec2.ShouldCleanTempFiles) cleanTempFiles?.Invoke();
                        if (transactions.TryCompleteVerified(rec.TransactionId, rec.Phase, rec.TargetValue, rec.TargetRevision,
                            out _, out var ioErr2)) {
                            completedAny = true;
                            log?.Invoke($"Recovery ({entryPoint}) completed rollback for {rec.OperationType}.");
                        } else if (HasText(ioErr2)) {
                            ioErrSeen ??= ioErr2;
                            var en = $"Rollback verified but failed to update journal: {ioErr2}";
                            var zh = $"回滚已验证但更新事务日志失败：{ioErr2}";
                            evalMap[rec.TransactionId] = (new(StartupRecoveryDecisionKind.KeepRecoveryRequired,
                                false, false, null, rec.Phase, en, zh), en, zh);
                        }
                    } else {
                        var rbEn = dec2.DiagnosticMessageEn ?? "Rollback verification failed.";
                        var rbZh = dec2.DiagnosticMessageZh ?? "回滚后校验未通过。";
                        TryMarkRecReq(rec.TransactionId, isEn ? rbEn : rbZh);
                        evalMap[rec.TransactionId] = (dec2, rbEn, rbZh);
                        log?.Invoke($"Recovery warning ({entryPoint}): {(isEn ? rbEn : rbZh)}");
                    }
                    break;
                }
                default: {
                    var en = decision.DiagnosticMessageEn ?? $"Pending transaction '{rec.OperationType}' requires manual recovery.";
                    var zh = decision.DiagnosticMessageZh ?? $"未完成事务「{rec.OperationType}」需要人工恢复。";
                    if (canMutate && !EqIc(rec.Phase, "RecoveryRequired"))
                        TryMarkRecReq(rec.TransactionId, HasText(rec.FailureReason) ? rec.FailureReason : (isEn ? en : zh));
                    evalMap[rec.TransactionId] = (decision, en, zh);
                    if (canMutate) log?.Invoke($"Recovery warning ({entryPoint}): {(isEn ? en : zh)}");
                    break;
                }
            }
        }

        if (completedAny && ioErrSeen == null) pruneOrphans?.Invoke();
        if (!transactions.TryListPending(out var remaining, out var postReadErr))
            return SetReadErrorSummary(postReadErr ?? ioErrSeen, log, entryPoint);
        return BuildAndPublishSummary(remaining, evalMap, observe, entryPoint, isEn, ioErrSeen, externalIssueEn, externalIssueZh);
    }

    public int CompleteSupersededForExplicitOperation(
        string operationType, string? resourceId, string supersedingTxId, string reason, Action<string>? log) {
        if (Blank(operationType)) return 0;
        if (!transactions.TryListPending(out var pending, out var readErr)) {
            if (HasText(readErr)) log?.Invoke($"Could not read journal while superseding '{operationType}': {readErr}");
            return 0;
        }
        var inFlight = SnapshotInFlight();
        var completed = 0;
        foreach (var rec in pending) {
            if (Eq(rec.TransactionId, supersedingTxId) || inFlight.Contains(rec.TransactionId)) continue;
            if (!EqIc(rec.OperationType, operationType) || !EqIc(rec.Phase, "RecoveryRequired")) continue;
            if (HasText(resourceId)) {
                var recRes = HasText(rec.ResourceId) ? rec.ResourceId
                    : EqIc(operationType, "ActivateProfile") ? rec.TargetValue : null;
                if (EqIc(operationType, "ActivateProfile") || EqIc(operationType, "SaveRawSubscription")) {
                    if (!Eq(recRes, resourceId)) continue;
                } else if (HasText(recRes) && !EqIc(recRes, resourceId)) continue;
            }
            if (transactions.TryCompleteVerified(rec.TransactionId, rec.Phase, rec.TargetValue, rec.TargetRevision,
                out _, out var ioErr, supersedingTxId, reason)) {
                completed++;
                log?.Invoke($"Superseded recovery '{rec.OperationType}' ({rec.TransactionId}) by '{supersedingTxId}': {reason}");
            } else if (HasText(ioErr)) {
                log?.Invoke($"Failed to supersede '{rec.OperationType}' ({rec.TransactionId}): {ioErr}");
            }
        }
        return completed;
    }

    private RecoveryStateSnapshot SetReadErrorSummary(string? readErr, Action<string>? log, RecoveryEntryPoint ep) {
        var errText = HasText(readErr) ? readErr : "Transaction journal could not be read.";
        var snap = new RecoveryStateSnapshot(
            RecoveryHealthState.Unknown, 0, [],
            $"Unable to verify pending recovery transactions: {errText}",
            $"无法读取待恢复事务日志：{errText}",
            errText);
        _summary = snap;
        log?.Invoke($"Recovery reconcile journal read error ({ep}): {errText}");
        return snap;
    }

    private RecoveryStateSnapshot BuildAndPublishSummary(
        List<PendingTransactionRecord> remaining,
        Dictionary<string, (StartupRecoveryDecision Decision, string? En, string? Zh)>? evalMap,
        Func<PendingTransactionRecord, RecoveryObservation> observe,
        RecoveryEntryPoint entryPoint, bool isEn, string? ioErrSeen, string? extEn, string? extZh) {
        var inFlight = SnapshotInFlight();
        List<PendingRecoveryItem> items = [];
        List<string> msgsEn = [], msgsZh = [];
        if (HasText(extEn)) msgsEn.Add(extEn);
        if (HasText(extZh)) msgsZh.Add(extZh);
        if (HasText(ioErrSeen)) {
            msgsEn.Add($"Failed to update pending transaction journal: {ioErrSeen}");
            msgsZh.Add($"更新待恢复事务日志失败：{ioErrSeen}");
        }
        foreach (var rec in remaining) {
            if (inFlight.Contains(rec.TransactionId)) continue;
            StartupRecoveryDecision dec; string? en, zh;
            if (evalMap != null && evalMap.TryGetValue(rec.TransactionId, out var cached))
                (dec, en, zh) = cached;
            else {
                dec = RecoveryEvaluator.Evaluate(rec, observe(rec), entryPoint);
                if (dec.IsInFlight) continue;
                (en, zh) = (dec.DiagnosticMessageEn, dec.DiagnosticMessageZh);
            }
            en ??= HasText(rec.FailureReason) ? rec.FailureReason : $"Pending transaction '{rec.OperationType}' requires recovery.";
            zh ??= HasText(rec.FailureReason) ? rec.FailureReason : $"未完成事务「{rec.OperationType}」需要恢复。";
            items.Add(new() {
                TransactionId = rec.TransactionId, OperationType = rec.OperationType, Phase = rec.Phase,
                ResourceId = rec.ResourceId, Reason = isEn ? en : zh, CanRetry = dec.CanRetry
            });
            msgsEn.Add(en); msgsZh.Add(zh);
        }
        var state = HasText(ioErrSeen) ? RecoveryHealthState.Unknown
            : (items.Count > 0 || HasText(extEn) || HasText(extZh))
                ? RecoveryHealthState.RecoveryRequired : RecoveryHealthState.Healthy;
        var snap = state == RecoveryHealthState.Healthy
            ? RecoveryStateSnapshot.HealthySnapshot
            : new RecoveryStateSnapshot(state, items.Count, items,
                msgsEn.Count > 0 ? string.Join(" ", msgsEn) : null,
                msgsZh.Count > 0 ? string.Join(" ", msgsZh) : null,
                ioErrSeen);
        _summary = snap;
        return snap;
    }
}

public sealed record EnabledRuleSetStamp(string Id, long ObjectGeneration, long ContentRevision, string Target);
public sealed record ConfigInputSnapshot(
    string? EffectiveProfileId,
    string? ProfileConfigHash,
    long ProfileObjectGeneration,
    long ProfileContentRevision,
    IReadOnlyList<FallbackNodeEntry> FallbackNodes,
    long CustomNodesVersion,
    long LocalRulesRevision,
    IReadOnlyList<EnabledRuleSetStamp> EnabledRuleSets,
    AppSettings SettingsSnapshot,
    string SelectedNode,
    ManagedNodeOverride? NodeOverride,
    string Fingerprint,
    long SourceDesiredVersion = 0) {
    public static ConfigInputSnapshot Create(
        string? effectiveProfileId,
        string? profileConfigHash,
        long profileObjectGeneration,
        long profileContentRevision,
        IReadOnlyList<FallbackNodeEntry>? fallbackNodes,
        long customNodesVersion,
        long localRulesRevision,
        IReadOnlyList<EnabledRuleSetStamp>? enabledRuleSets,
        AppSettings settingsSnapshot,
        string? selectedNode,
        ManagedNodeOverride? nodeOverride,
        long sourceDesiredVersion = 0) {
        var s = (settingsSnapshot ?? new AppSettings()).Clone();
        var pin = nodeOverride?.Clone();
        var sel = selectedNode ?? AppConstants.AutoGroup;
        FallbackNodeEntry[] fb = fallbackNodes is { Count: > 0 }
            ? [.. fallbackNodes.Where(static f => f != null && HasText(f.Name)).Select(static f => f.Clone())] : [];
        EnabledRuleSetStamp[] crs = enabledRuleSets is { Count: > 0 }
            ? [.. enabledRuleSets.Where(static c => c != null)] : [];
        var fp = ComputeFingerprint(
            effectiveProfileId, profileConfigHash, fb, customNodesVersion, localRulesRevision, crs, s, sel, pin);
        return new(
            effectiveProfileId, profileConfigHash, profileObjectGeneration, profileContentRevision,
            fb, customNodesVersion, localRulesRevision, crs, s, sel, pin, fp, sourceDesiredVersion);
    }

    public ConfigInputSnapshot WithMutatedFields(
        Func<AppSettings, AppSettings>? mutateSettings = null,
        string? selectedNode = null,
        ManagedNodeOverride? nodeOverride = null,
        bool replaceNodeOverride = false) {
        var s0 = SettingsSnapshot.Clone();
        var nextSettings = mutateSettings != null ? (mutateSettings(s0) ?? s0) : s0;
        var nextSel = selectedNode ?? SelectedNode;
        var nextPin = replaceNodeOverride ? nodeOverride : NodeOverride;
        return Create(
            EffectiveProfileId, ProfileConfigHash, ProfileObjectGeneration, ProfileContentRevision,
            FallbackNodes, CustomNodesVersion, LocalRulesRevision, EnabledRuleSets,
            nextSettings, nextSel, nextPin, SourceDesiredVersion);
    }

    private static string ComputeFingerprint(
        string? effProfId, string? effProfHash, IReadOnlyList<FallbackNodeEntry> fallbackNodes,
        long customNodesVersion, long localRulesRevision, IReadOnlyList<EnabledRuleSetStamp> enabledRuleSets,
        AppSettings s, string selectedNode, ManagedNodeOverride? pin) {
        var sb = new StringBuilder(512);
        sb.Append(effProfId ?? "").Append('|').Append(effProfHash ?? "").Append('|');
        foreach (var f in fallbackNodes) sb.Append(f.Name).Append(',');
        sb.Append('|').Append(customNodesVersion).Append('|').Append(localRulesRevision).Append('|');
        foreach (var c in enabledRuleSets)
            sb.Append(c.Id).Append(':').Append(c.ObjectGeneration).Append(':')
                .Append(c.ContentRevision).Append(':').Append(c.Target).Append(';');
        sb.Append('|').Append(selectedNode).Append('|')
            .Append(pin?.ProfileId ?? "").Append(':').Append(pin?.Group ?? "").Append(':').Append(pin?.Name ?? "");
        sb.Append('|').Append(s.MixedPort).Append('|').Append(s.ClashApiPort).Append('|').Append(s.EnableTun)
            .Append('|').Append(AppConstants.NormalizeTunStack(s.TunStack))
            .Append('|').Append(AppConstants.NormalizeTunMtu(s.TunMtu))
            .Append('|').Append(s.TunStrictRoute).Append('|').Append(s.TunAutoRoute)
            .Append('|').Append(s.TunAutoDetectInterface).Append('|').Append(s.TunDnsHijack)
            .Append('|').Append(AppConstants.NormalizeTunDnsMode(s.TunDnsMode)).Append('|').Append(s.TunBypassLan)
            .Append('|').Append(string.Join(',', s.TunBypassCidrs))
            .Append('|').Append(string.Join(',', s.TunBypassProcesses))
            .Append('|').Append(string.Join(',', s.TunBypassDomains))
            .Append('|').Append(s.UseProfileDns).Append('|').Append(s.EnableDnsOverride)
            .Append('|').Append(s.DnsRemote).Append('|').Append(s.DnsLocal).Append('|').Append(s.DnsStrategy)
            .Append('|').Append(s.BlockQuic).Append('|').Append(s.EnableIpv6)
            .Append('|').Append(AppConstants.NormalizeLogLevel(s.LogLevel)).Append('|').Append(s.ClashMode)
            .Append('|').Append(s.UseBuiltinRules).Append('|').Append(s.SmartMode)
            .Append('|').Append(string.Join(',', s.SmartRegions)).Append('|').Append(s.TestUrl).Append('|');
        foreach (var kv in s.RuleOverrides.OrderBy(static k => k.Key, ScOrd))
            sb.Append(kv.Key).Append('=').Append(kv.Value).Append(';');
        sb.Append('|');
        foreach (var kv in s.RuleGroupSelections.OrderBy(static k => k.Key, ScOrd))
            sb.Append(kv.Key).Append('=').Append(kv.Value).Append(';');
        return FileUtils.Sha256Hex(sb.ToString());
    }
}
public sealed record ConfigApplyTicket(
    long RequestSeq, long TargetCoreGeneration, ConfigInputSnapshot InputSnapshot, HydratedSubscription? EffectiveProfile);
public sealed record ConfigApplyStatusSnapshot(
    RuntimeConsistencyState State,
    string? Message,
    long DesiredVersion,
    long AppliedVersion,
    bool HasUnappliedChanges,
    string? AppliedProfileId,
    string? AppliedConfigHash,
    string? AppliedClashMode,
    string? AppliedSelectedNode,
    bool? AppliedEnableTun);

public sealed class ConfigApplyTracker {
    private const string PendingChangesEn = "Saved, not yet applied: newer configuration changes are pending.";
    private const string PendingChangesZh = "已保存，未生效：存在更新的配置变更待应用。";

    private readonly Lock _gate = new();
    private readonly Action<RuntimeConsistencyState, string?>? _onStateUpdated;
    private string _lastDesiredFingerprint;
    private long _desiredConfigVersion = 1;
    private ConfigInputSnapshot? _appliedSnapshot;
    private long _appliedConfigVersion;
    private long _applyReqSeq;
    private long _lastConfirmedApplySeq;
    private RuntimeConsistencyState _state = RuntimeConsistencyState.Synced;
    private string? _message;
    private string? _appliedProfileId, _appliedConfigHash, _appliedClashMode, _appliedSelectedNode;
    private bool? _appliedEnableTun;

    public ConfigApplyTracker(ConfigInputSnapshot initialDesired) : this(initialDesired, null) { }
    internal ConfigApplyTracker(ConfigInputSnapshot initialDesired, Action<RuntimeConsistencyState, string?>? onStateUpdated) {
        ArgumentNullException.ThrowIfNull(initialDesired);
        _lastDesiredFingerprint = initialDesired.Fingerprint;
        _onStateUpdated = onStateUpdated;
    }

    public RuntimeConsistencyState State { get { lock (_gate) return _state; } }
    public string? Message { get { lock (_gate) return _message; } }
    public long DesiredConfigVersion { get { lock (_gate) return _desiredConfigVersion; } }
    public long AppliedConfigVersion { get { lock (_gate) return _appliedConfigVersion; } }
    public long LastConfirmedApplySeq { get { lock (_gate) return _lastConfirmedApplySeq; } }
    public ConfigInputSnapshot? AppliedSnapshot { get { lock (_gate) return _appliedSnapshot; } }
    public string? AppliedProfileId { get { lock (_gate) return _appliedProfileId; } }
    public string? AppliedConfigHash { get { lock (_gate) return _appliedConfigHash; } }
    public string? AppliedClashMode { get { lock (_gate) return _appliedClashMode; } }
    public string? AppliedSelectedNode { get { lock (_gate) return _appliedSelectedNode; } }
    public bool? AppliedEnableTun { get { lock (_gate) return _appliedEnableTun; } }

    public long NextRequestSeq() => Interlocked.Increment(ref _applyReqSeq);

    public (ConfigInputSnapshot Snapshot, long Version) SyncDesired(ConfigInputSnapshot currentDesired) {
        ArgumentNullException.ThrowIfNull(currentDesired);
        lock (_gate) {
            var ver = SyncDesiredLocked(currentDesired.Fingerprint);
            return (currentDesired with { SourceDesiredVersion = ver }, ver);
        }
    }

    public ConfigApplyTicket CreateTicket(
        ConfigInputSnapshot builtInput, HydratedSubscription? effProf, long targetCoreGen, long? existingReqSeq = null) {
        ArgumentNullException.ThrowIfNull(builtInput);
        ConfigInputSnapshot stamped;
        lock (_gate) {
            var ver = builtInput.SourceDesiredVersion > 0
                ? builtInput.SourceDesiredVersion
                : SyncDesiredLocked(builtInput.Fingerprint);
            stamped = builtInput.SourceDesiredVersion == ver ? builtInput : builtInput with { SourceDesiredVersion = ver };
        }
        return new(existingReqSeq ?? NextRequestSeq(), targetCoreGen, stamped, effProf);
    }

    public bool TryConfirmApplied(
        ConfigApplyTicket ticket, long currentCoreGen, ConfigInputSnapshot latestStoreDesired,
        bool isEn, out ConfigApplyStatusSnapshot status, out bool matchesDesired) {
        ArgumentNullException.ThrowIfNull(ticket);
        ArgumentNullException.ThrowIfNull(latestStoreDesired);
        lock (_gate) {
            if (ticket.TargetCoreGeneration > 0 && ticket.TargetCoreGeneration != currentCoreGen) {
                matchesDesired = false;
                status = CaptureSnapshotLocked(latestStoreDesired, currentCoreGen > 0);
                return false;
            }
            if (ticket.RequestSeq < _lastConfirmedApplySeq) {
                matchesDesired = false;
                status = CaptureSnapshotLocked(latestStoreDesired, currentCoreGen > 0);
                return false;
            }
            _lastConfirmedApplySeq = ticket.RequestSeq;
            var latestVer = SyncDesiredLocked(latestStoreDesired.Fingerprint);
            var snap = ticket.InputSnapshot;
            _appliedProfileId = snap.EffectiveProfileId;
            _appliedConfigHash = snap.ProfileConfigHash;
            _appliedClashMode = snap.SettingsSnapshot.ClashMode;
            _appliedSelectedNode = snap.SelectedNode;
            _appliedEnableTun = snap.SettingsSnapshot.EnableTun;
            matchesDesired = Eq(snap.Fingerprint, latestStoreDesired.Fingerprint);
            if (matchesDesired) {
                _appliedSnapshot = snap with { SourceDesiredVersion = latestVer };
                _appliedConfigVersion = latestVer;
                SetStateLocked(RuntimeConsistencyState.Synced, null);
            } else {
                var appliedVer = snap.SourceDesiredVersion;
                if (appliedVer <= 0 || appliedVer >= latestVer) appliedVer = latestVer > 1 ? latestVer - 1 : 0;
                _appliedSnapshot = snap with { SourceDesiredVersion = appliedVer };
                _appliedConfigVersion = appliedVer;
                if (_state != RuntimeConsistencyState.RecoveryRequired)
                    SetStateLocked(RuntimeConsistencyState.SavedNotApplied, isEn ? PendingChangesEn : PendingChangesZh);
            }
            status = CaptureSnapshotLocked(latestStoreDesired, isCoreRunning: true);
            return true;
        }
    }

    public bool TryConfirmLivePatch(
        long expectedCoreGen, long currentCoreGen, Func<ConfigInputSnapshot, ConfigInputSnapshot> mutateSingleField,
        ConfigInputSnapshot latestStoreDesired, bool isEn, out ConfigApplyStatusSnapshot status) {
        ArgumentNullException.ThrowIfNull(mutateSingleField);
        ArgumentNullException.ThrowIfNull(latestStoreDesired);
        lock (_gate) {
            if (expectedCoreGen != currentCoreGen || _appliedSnapshot == null) {
                status = CaptureSnapshotLocked(latestStoreDesired, currentCoreGen > 0);
                return false;
            }
            var latestVer = SyncDesiredLocked(latestStoreDesired.Fingerprint);
            var patched = mutateSingleField(_appliedSnapshot);
            _appliedClashMode = patched.SettingsSnapshot.ClashMode;
            _appliedSelectedNode = patched.SelectedNode;
            _appliedEnableTun = patched.SettingsSnapshot.EnableTun;
            if (Eq(patched.Fingerprint, latestStoreDesired.Fingerprint)) {
                _lastConfirmedApplySeq = NextRequestSeq();
                _appliedSnapshot = patched with { SourceDesiredVersion = latestVer };
                _appliedConfigVersion = latestVer;
                SetStateLocked(RuntimeConsistencyState.Synced, null);
            } else {
                _appliedSnapshot = patched;
                if (_state != RuntimeConsistencyState.RecoveryRequired && _state != RuntimeConsistencyState.Unknown) {
                    var msg = _state == RuntimeConsistencyState.SavedNotApplied && HasText(_message)
                        ? _message : (isEn ? PendingChangesEn : PendingChangesZh);
                    SetStateLocked(RuntimeConsistencyState.SavedNotApplied, msg);
                }
            }
            status = CaptureSnapshotLocked(latestStoreDesired, isCoreRunning: true);
            return true;
        }
    }

    public bool TryRecordFailure(
        long reqSeq, long expectedCoreGen, long currentCoreGen, bool isCoreRunning, bool isUnknown,
        string errorMessage, ConfigInputSnapshot latestStoreDesired, bool isEn) {
        ArgumentNullException.ThrowIfNull(latestStoreDesired);
        lock (_gate) {
            SyncDesiredLocked(latestStoreDesired.Fingerprint);
            if (reqSeq < _lastConfirmedApplySeq) return false;
            if (expectedCoreGen > 0 && currentCoreGen != expectedCoreGen && currentCoreGen > expectedCoreGen) return false;
            if (_state == RuntimeConsistencyState.RecoveryRequired) return false;
            if (isCoreRunning && _appliedSnapshot != null && Eq(_appliedSnapshot.Fingerprint, latestStoreDesired.Fingerprint)
                && !isUnknown)
                return false;
            var msg = isUnknown
                ? (isEn ? $"Saved, runtime state unknown: {errorMessage}" : $"已保存，运行状态未知：{errorMessage}")
                : (isEn ? $"Saved, not yet applied: {errorMessage}" : $"已保存，未生效：{errorMessage}");
            SetStateLocked(isUnknown ? RuntimeConsistencyState.Unknown : RuntimeConsistencyState.SavedNotApplied, msg);
            return true;
        }
    }

    public void ClearApplied() {
        lock (_gate) {
            _appliedSnapshot = null;
            _appliedConfigVersion = 0;
            _appliedProfileId = _appliedConfigHash = _appliedClashMode = _appliedSelectedNode = null;
            _appliedEnableTun = null;
        }
    }

    public void MarkApplying() { lock (_gate) SetStateLocked(RuntimeConsistencyState.Applying, _message); }

    public void RestoreFromApplying(RuntimeConsistencyState prev) {
        lock (_gate) {
            if (_state != RuntimeConsistencyState.Applying) return;
            SetStateLocked(prev == RuntimeConsistencyState.Applying ? RuntimeConsistencyState.Unknown : prev, _message);
        }
    }

    public void MarkSavedPendingStart(ConfigInputSnapshot latestStoreDesired) {
        ArgumentNullException.ThrowIfNull(latestStoreDesired);
        lock (_gate) {
            SyncDesiredLocked(latestStoreDesired.Fingerprint);
            if (_state != RuntimeConsistencyState.RecoveryRequired)
                SetStateLocked(RuntimeConsistencyState.SavedPendingStart, null);
        }
    }

    public void MarkRolledBack(string? msg) { lock (_gate) SetStateLocked(RuntimeConsistencyState.RolledBack, msg); }
    public void SetState(RuntimeConsistencyState state, string? msg) { lock (_gate) SetStateLocked(state, msg); }

    public ConfigApplyStatusSnapshot CaptureSnapshot(ConfigInputSnapshot latestStoreDesired, bool isCoreRunning) {
        ArgumentNullException.ThrowIfNull(latestStoreDesired);
        lock (_gate) return CaptureSnapshotLocked(latestStoreDesired, isCoreRunning);
    }

    internal void ReconcileExternalOverride(Func<(bool Changed, RuntimeConsistencyState State, string? Message)> check) {
        lock (_gate) {
            var (changed, st, msg) = check();
            if (changed) SetStateLocked(st, msg);
        }
    }

    private long SyncDesiredLocked(string fingerprint) {
        if (!Eq(_lastDesiredFingerprint, fingerprint)) {
            _lastDesiredFingerprint = fingerprint;
            _desiredConfigVersion++;
        }
        return _desiredConfigVersion;
    }

    private void SetStateLocked(RuntimeConsistencyState state, string? msg) {
        _state = state;
        _message = msg;
        _onStateUpdated?.Invoke(state, msg);
    }

    private ConfigApplyStatusSnapshot CaptureSnapshotLocked(ConfigInputSnapshot latestStoreDesired, bool isCoreRunning) {
        var desiredVer = SyncDesiredLocked(latestStoreDesired.Fingerprint);
        var hasUnapplied = _state is RuntimeConsistencyState.SavedNotApplied
            or RuntimeConsistencyState.SavedPendingStart or RuntimeConsistencyState.Unknown
            || (isCoreRunning && (_appliedSnapshot == null || !Eq(_appliedSnapshot.Fingerprint, latestStoreDesired.Fingerprint)));
        return new(
            _state, _message, desiredVer, _appliedConfigVersion, hasUnapplied,
            _appliedProfileId, _appliedConfigHash, _appliedClashMode, _appliedSelectedNode, _appliedEnableTun);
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
