using System.Diagnostics;
using Dart.Core.Runtime;
using Dart.Core.Storage;
using static Dart.Core.Models.Rt;

namespace Dart.Core.Services;

/// <summary>
/// Host callbacks for <see cref="BackupRestoreService"/> (configured by DartController or standalone tests).
/// Invoked strictly inside CoreLifecycleLane (acquired once by RestoreSelectedBackupAsync) and outside AppStore._gate;
/// StartCoreUnlockedAsync must run unlocked without re-entering CoreLifecycleLane.
/// Caller CancellationTokens propagate to preparation and post-commit core start, while store commit runs uncancelled
/// and rollback restart uses a bounded recovery CTS. Pre-commit exceptions rethrow without store mutation; post-commit
/// start failures mark RecoveryRequired and return the diagnostic message without duplicate compensation.
/// </summary>
public sealed class BackupRestoreServiceHooks {
    internal IMutationServiceHost? Host { get; init; }
    public Func<CancellationToken, bool?, Task> StartCoreUnlockedAsync { get; init; } = static (_, _) => Task.CompletedTask;
    public Action? ResetCachesAfterRestore { get; init; }
    public Action<string>? SetSmartMode { get; init; }
}

public sealed class BackupRestoreService(
    AppStore store, BackupService backups, TransactionJournal transactions,
    RecoveryCoordinator recovery, RuntimeService runtime, ConfigApplyTracker applyTracker,
    ProfileActivationService activation, SubscriptionNodeService subNodes, RuleService rules,
    BackupRestoreServiceHooks? hooks = null) {
    private readonly AppStore _store = store ?? throw new ArgumentNullException(nameof(store));
    private readonly BackupService _backups = backups ?? throw new ArgumentNullException(nameof(backups));
    private readonly TransactionJournal _transactions = transactions ?? throw new ArgumentNullException(nameof(transactions));
    private readonly RecoveryCoordinator _recovery = recovery ?? throw new ArgumentNullException(nameof(recovery));
    private readonly RuntimeService _runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
    private readonly ConfigApplyTracker _applyTracker = applyTracker ?? throw new ArgumentNullException(nameof(applyTracker));
    private readonly ProfileActivationService _activation = activation ?? throw new ArgumentNullException(nameof(activation));
    private readonly SubscriptionNodeService _subNodes = subNodes ?? throw new ArgumentNullException(nameof(subNodes));
    private readonly RuleService _rules = rules ?? throw new ArgumentNullException(nameof(rules));
    private readonly BackupRestoreServiceHooks _hooks = hooks ?? new();

    private bool IsEn => _hooks.Host?.IsEnglish ?? true;
    private string Msg(string en, string zh) => IsEn ? en : zh;
    private bool IsCoreProcessRunning => _runtime.IsCoreProcessRunning;
    private bool HasEffectiveActiveProfile => _activation.GetEffectiveActiveProfileId() != null;
    private void Log(string msg) => _hooks.Host?.Log(msg);
    private void MarkSavedPendingStartIfStopped() => _hooks.Host?.MarkSavedPendingStartIfStopped();
    private void RefreshRecoverySummarySnapshot() => _hooks.Host?.RefreshRecoverySummary();
    private void RaiseStateChanged() => _hooks.Host?.RaiseStateChanged();
    private long BeginTxLog(string op, string? resourceId = null) => _hooks.Host?.BeginTxLog(op, resourceId) ?? 0;
    private void EndTxLog(long txId, string op, OperationResultStatus status, long elapsedMs, string? detail = null) =>
        _hooks.Host?.EndTxLog(txId, op, status, elapsedMs, detail);

    public Task<string?> RestoreSelectedBackupAsync(string token, CancellationToken ct = default) => _runtime.RunLifecycleAsync(async opCt => {
        var logTxId = BeginTxLog("RestoreBackup"); var sw = Stopwatch.StartNew(); var txLogged = false;
        try {
            var prepared = await CA(Task.Run(() => _backups.PrepareRestore(token), opCt));
            var (wasRun, wasSys, prevActive) = (_runtime.ActiveOrIntended, _runtime.HasSystemProxy, _store.ActiveSubId);
            _subNodes.CancelSubscriptionRefreshes();
            _rules.CancelCrsRefreshes();
            await CA(_runtime.CancelAuxLanesAsync());
            var expectedTargetActive = prepared.Document.Data.ActiveSub is { Length: > 0 } a
                && prepared.Document.Data.Subscriptions.Any(s => s?.Id == a)
                ? a : prepared.Document.Data.Subscriptions.FirstOrDefault()?.Id;
            var expectedTargetManifest = BackupManifestVerifier.ComputeExpectedForSnapshot(prepared.Document.Data).ToToken();
            var prevManifest = BackupManifestVerifier.ComputeFromStore(_store).ManifestToken;
            var protectedFiles = _store.GetReferencedPayloadFiles();
            var jRec = _transactions.Begin("RestoreBackup", expectedTargetActive, prevActive, expectedTargetActive,
                "ApplyingExternal", protectedFiles: protectedFiles, previousRevision: prevManifest, targetRevision: expectedTargetManifest,
                requiresActiveProfile: expectedTargetActive != null);
            using var txScope = _recovery.TrackInFlight(jRec.TransactionId);
            try {
                if (wasRun) await CA(_runtime.StopUnlockedAsync(false));
                try {
                    await CA(Task.Run(() => _backups.CommitPreparedRestore(prepared), CancellationToken.None));
                    Try(() => _transactions.UpdatePhase(jRec.TransactionId, "CommittedIndex"));
                } catch (Exception commitEx) {
                    Try(() => _transactions.UpdatePhase(jRec.TransactionId, "RollingBack"));
                    Exception? recEx = null;
                    if (wasRun && !IsCoreProcessRunning && !_runtime.ShuttingDown) {
                        using var recCts = CreateRecoveryCts(15_000);
                        try { await CA(_hooks.StartCoreUnlockedAsync(recCts.Token, wasSys)); }
                        catch (Exception ex) { recEx = ex; }
                    }
                    if (recEx != null) {
                        Try(() => _transactions.MarkRecoveryRequired(jRec.TransactionId, recEx.Message));
                        _runtime.RuntimeState = CoreRuntimeState.Faulted;
                        var errMsg = Msg(
                            $"Backup restore failed and restarting the previous core also failed: {recEx.Message}",
                            $"备份恢复失败，且重新启动原内核也失败：{recEx.Message}");
                        _applyTracker.SetState(RuntimeConsistencyState.Unknown, errMsg);
                        txScope.Dispose();
                        RefreshRecoverySummarySnapshot();
                        RaiseStateChanged();
                        EndTxLog(logTxId, "RestoreBackup",
                            OperationResultStatus.FailedWithRecoveryRequired, sw.ElapsedMilliseconds, recEx.Message);
                        txLogged = true;
                        throw new OperationRecoveryException(
                            errMsg, OperationResultStatus.FailedWithRecoveryRequired, commitEx, recEx);
                    }
                    if (wasRun)
                        _applyTracker.MarkRolledBack(Msg("Backup restore failed; previous session restored.", "备份恢复失败，已恢复原运行状态。"));
                    Try(() => _transactions.Complete(jRec.TransactionId));
                    txScope.Dispose();
                    RefreshRecoverySummarySnapshot();
                    RaiseStateChanged();
                    EndTxLog(logTxId, "RestoreBackup",
                        OperationResultStatus.FailedAndRolledBack, sw.ElapsedMilliseconds, commitEx.Message);
                    txLogged = true;
                    throw;
                }
                _hooks.ResetCachesAfterRestore?.Invoke();
                var r = _store.GetSettings();
                _hooks.SetSmartMode?.Invoke(r.SmartMode);
                string? startErr = null;
                if (wasRun) {
                    if (HasEffectiveActiveProfile) {
                        try { await CA(_hooks.StartCoreUnlockedAsync(opCt, !r.EnableTun && r.AutoSetSystemProxy)); }
                        catch (Exception sx) {
                            if (!IsCoreProcessRunning) { _runtime.CoreIntended = false; _runtime.RuntimeState = CoreRuntimeState.Faulted; }
                            startErr = HasText(sx.Message) ? sx.Message : "Core failed to start after backup restore.";
                            _applyTracker.SetState(RuntimeConsistencyState.SavedNotApplied, startErr);
                        }
                    } else {
                        _runtime.CoreIntended = false;
                        if (_store.LastRunning) _store.LastRunning = false;
                        _runtime.RuntimeState = CoreRuntimeState.Stopped;
                        _applyTracker.SetState(RuntimeConsistencyState.Synced, null);
                    }
                } else MarkSavedPendingStartIfStopped();
                if (startErr != null) {
                    Try(() => _transactions.MarkRecoveryRequired(jRec.TransactionId, startErr));
                    txScope.Dispose();
                    RefreshRecoverySummarySnapshot();
                } else {
                    Try(() => _transactions.Complete(jRec.TransactionId));
                    txScope.Dispose();
                    _recovery.CompleteSupersededForExplicitOperation(
                        "RestoreBackup", null, jRec.TransactionId, "Superseded by verified backup restore.", Log);
                    Try(_store.PruneOrphanPayloads);
                    RefreshRecoverySummarySnapshot();
                }
                RaiseStateChanged();
                EndTxLog(logTxId, "RestoreBackup",
                    startErr == null ? OperationResultStatus.Succeeded : OperationResultStatus.FailedWithRecoveryRequired,
                    sw.ElapsedMilliseconds, startErr);
                txLogged = true;
                return startErr;
            } finally { txScope.Dispose(); }
        } catch (OperationRecoveryException) { throw; }
        catch (Exception ex) {
            if (!txLogged) EndTxLog(logTxId, "RestoreBackup",
                ex is OperationCanceledException ? OperationResultStatus.Cancelled : OperationResultStatus.FailedWithoutChange,
                sw.ElapsedMilliseconds, ex.Message);
            throw;
        }
    }, ct);
}
