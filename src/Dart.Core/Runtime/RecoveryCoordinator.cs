using Dart.Core.Models;
using Dart.Core.Storage;
using static Dart.Core.Runtime.Rt;

namespace Dart.Core.Runtime;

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
