using System.Diagnostics;
using Dart.Core.Runtime;
using Dart.Core.Storage;
using static Dart.Core.Models.Rt;

namespace Dart.Core.Services;

public sealed class BackupRestoreServiceHooks {
    internal IMutationServiceHost? Host { get; init; }
    public Action? ResetCachesAfterRestore { get; init; }
}

public sealed class BackupRestoreService(
    AppStore store, BackupService backups, TransactionJournal transactions,
    RecoveryCoordinator recovery, RuntimeService runtime, ConfigApplyTracker applyTracker,
    ProfileActivationService activation, SubscriptionNodeService subNodes, RuleService rules,
    BackupRestoreServiceHooks? hooks = null) : MutationServiceBase(hooks?.Host) {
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

    private bool IsCoreProcessRunning => _runtime.IsCoreProcessRunning;
    private bool HasEffectiveActiveProfile => _activation.GetEffectiveActiveProfileId() != null;
    private async Task StartCoreUnlockedAsync(CancellationToken ct, bool? preserveSysProxy) {
        if (_runtime.ShuttingDown) return;
        ct.ThrowIfCancellationRequested();
        var prepared = await CA(_activation.BuildPreparedConfigAsync(ct));
        await CA(_runtime.StartCandidateUnlockedAsync(prepared, ct, preserveSysProxy));
    }

    public Task<string?> RestoreSelectedBackupAsync(string token, CancellationToken ct = default) => _runtime.RunLifecycleAsync(async opCt => {
        var (logTxId, sw, txLogged) = (BeginTxLog("RestoreBackup"), Stopwatch.StartNew(), false);
        try {
            var prepared = await CA(Task.Run(() => _backups.PrepareRestore(token), opCt));
            var (wasRun, wasSys, prevActive) = (_runtime.ActiveOrIntended, _runtime.HasSystemProxy, _store.ActiveSubId);
            _subNodes.CancelSubscriptionRefreshes();
            _rules.CancelCrsRefreshes();
            await CA(_runtime.CancelAuxLanesAsync());
            var expectedTargetActive = AppStore.ResolveRestoredActiveSubId(prepared.Document.Data);
            var expectedTargetManifest = BackupManifestVerifier.ComputeExpectedForSnapshot(prepared.Document.Data).ToToken();
            var prevManifest = BackupManifestVerifier.ComputeFromStore(_store).ManifestToken;
            var protectedFiles = _store.GetReferencedPayloadFiles();
            var jRec = await CA(_transactions.BeginAsync("RestoreBackup", expectedTargetActive, prevActive, expectedTargetActive,
                "ApplyingExternal", protectedFiles: protectedFiles, previousRevision: prevManifest, targetRevision: expectedTargetManifest,
                requiresActiveProfile: expectedTargetActive != null, ct: opCt));
            using var txScope = _recovery.TrackInFlight(jRec.TransactionId);
            try {
                if (wasRun) await CA(_runtime.StopUnlockedAsync(false));
                try {
                    await CA(Task.Run(() => _backups.CommitPreparedRestore(prepared), CancellationToken.None));
                    await CA(TryAsync(() => _transactions.UpdatePhaseAsync(jRec.TransactionId, "CommittedIndex")));
                } catch (Exception commitEx) {
                    await CA(TryAsync(() => _transactions.UpdatePhaseAsync(jRec.TransactionId, "RollingBack")));
                    Exception? recEx = null;
                    if (wasRun && !IsCoreProcessRunning && !_runtime.ShuttingDown) {
                        using var recCts = CreateRecoveryCts(15_000);
                        try { await CA(StartCoreUnlockedAsync(recCts.Token, wasSys)); } catch (Exception ex) { recEx = ex; }
                    }
                    if (recEx != null) {
                        await CA(TryAsync(() => _transactions.MarkRecoveryRequiredAsync(jRec.TransactionId, recEx.Message)));
                        _runtime.RuntimeState = CoreRuntimeState.Faulted;
                        var errMsg = Msg($"Backup restore failed and restarting the previous core also failed: {recEx.Message}",
                            $"备份恢复失败，且重新启动原内核也失败：{recEx.Message}");
                        _applyTracker.SetState(RuntimeConsistencyState.Unknown, errMsg);
                        txScope.Dispose();
                        RefreshRecoverySummarySnapshot();
                        RaiseStateChanged();
                        EndTxLog(logTxId, "RestoreBackup",
                            OperationResultStatus.FailedWithRecoveryRequired, sw.ElapsedMilliseconds, recEx.Message);
                        txLogged = true;
                        throw new OperationRecoveryException(errMsg, OperationResultStatus.FailedWithRecoveryRequired, commitEx, recEx);
                    }
                    if (wasRun) _applyTracker.MarkRolledBack(
                        Msg("Backup restore failed; previous session restored.", "备份恢复失败，已恢复原运行状态。"));
                    await CA(TryAsync(() => _transactions.CompleteAsync(jRec.TransactionId)));
                    txScope.Dispose();
                    RefreshRecoverySummarySnapshot();
                    RaiseStateChanged();
                    EndTxLog(logTxId, "RestoreBackup", OperationResultStatus.FailedAndRolledBack, sw.ElapsedMilliseconds, commitEx.Message);
                    txLogged = true;
                    throw;
                }
                _hooks.ResetCachesAfterRestore?.Invoke();
                var r = _store.GetSettings();
                string? startErr = null;
                if (wasRun) {
                    if (HasEffectiveActiveProfile) {
                        try { await CA(StartCoreUnlockedAsync(opCt, !r.EnableTun && r.AutoSetSystemProxy)); } catch (Exception sx) {
                            if (!IsCoreProcessRunning) {
                                _runtime.CoreIntended = false;
                                _runtime.RuntimeState = CoreRuntimeState.Faulted;
                            }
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
                    await CA(TryAsync(() => _transactions.MarkRecoveryRequiredAsync(jRec.TransactionId, startErr)));
                    txScope.Dispose();
                    RefreshRecoverySummarySnapshot();
                } else {
                    await CA(TryAsync(() => _transactions.CompleteAsync(jRec.TransactionId)));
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
        } catch (OperationRecoveryException) { throw; } catch (Exception ex) {
            if (!txLogged) EndTxLog(logTxId, "RestoreBackup",
                ex is OperationCanceledException ? OperationResultStatus.Cancelled : OperationResultStatus.FailedWithoutChange,
                sw.ElapsedMilliseconds, ex.Message);
            throw;
        }
    }, ct);
}
