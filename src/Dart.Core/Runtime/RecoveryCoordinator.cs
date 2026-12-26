using System.Diagnostics;
using Dart.Core.Models;
using Dart.Core.Serialization;
using Dart.Core.Storage;
using Dart.Core.SystemIntegration;
using static Dart.Core.Models.Rt;
using Fu = Dart.Core.Storage.FileUtils;

namespace Dart.Core.Runtime;

internal sealed record RecoveryHostCallbacks(
    AppStore Store,
    ProfileHistoryStore History,
    CoreManager Core,
    SystemProxyService SystemProxy,
    RuntimeService Runtime,
    ConfigApplyTracker ApplyTracker,
    IMutationServiceHost Host,
    Func<bool> HasStaleUnrestoredSystemProxy,
    Func<bool> HasEffectiveProfile,
    Func<string?> GetLastConsistencyMessage,
    Func<CancellationToken, Task> UpdateGeoDataAsync,
    Func<CancellationToken, Task<string>> UpdateCoreBinaryAsync,
    Func<bool, CancellationToken, Task<bool>> SetTunModeAsync,
    Func<string, CancellationToken, Task> ActivateSubscriptionAsync,
    Func<CancellationToken, Task> DeactivateSubscriptionAsync,
    Func<CancellationToken, Task> RetryApplyPendingConfigAsync);

public sealed class RecoveryCoordinator(TransactionJournal transactions) {
    private sealed class InFlightScope(RecoveryCoordinator owner, string txId) : IDisposable {
        private int _disposed;
        public void Dispose() { if (Interlocked.Exchange(ref _disposed, 1) == 0) owner.ReleaseInFlight(txId); }
    }

    private const string StaleProxyIssueEn = "Previous system proxy setting could not be restored automatically.";
    private const string StaleProxyIssueZh = "上次异常退出残留的系统代理未能自动恢复。";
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
            if (c <= 1) _inFlight.Remove(txId);
            else _inFlight[txId] = c - 1;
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
            try { transactions.MarkRecoveryRequired(txId, reason); } catch (Exception ex) { ioErrSeen ??= TransactionJournal.SanitizeReason(ex.Message) ?? "Journal write failed."; }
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
                        try { incOk = transactions.TryIncrementRetry(rec.TransactionId, 2); } catch (Exception ex) { ioErrSeen ??= TransactionJournal.SanitizeReason(ex.Message) ?? "Journal write failed."; }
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
        var (inFlight, completed) = (SnapshotInFlight(), 0);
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
                out _, out var ioErr)) {
                completed++;
                log?.Invoke($"Superseded recovery '{rec.OperationType}' ({rec.TransactionId}) by '{supersedingTxId}': {reason}");
            } else if (HasText(ioErr)) {
                log?.Invoke($"Failed to supersede '{rec.OperationType}' ({rec.TransactionId}): {ioErr}");
            }
        }
        return completed;
    }

    internal static void CleanStagedTempFiles(RecoveryHostCallbacks host) {
        static bool IsTransientTemp(string name) =>
            name.Contains(".tmp-", IC) || name.Contains(".part-", IC) || name.Contains(".check-", IC);
        ReadOnlySpan<string> dirs = [
            host.Store.RootDirectory, host.Store.ProfilesDirectory, host.Store.RemoteRulesDirectory,
            host.Core.CoreDataDirectory, host.Core.FletchDirectory
        ];
        foreach (var dir in dirs) {
            if (!Directory.Exists(dir)) continue;
            Try(() => {
                foreach (var p in Directory.EnumerateFiles(dir))
                    if (IsTransientTemp(Path.GetFileName(p))) Fu.TryDelete(p);
            });
        }
        var fgdStage = Path.Combine(host.Core.CoreDataDirectory, "fletch.fgd.stage");
        if (File.Exists(fgdStage) && Fu.IsValidFletchGeoFile(host.Core.FletchGeoDataPath)) Fu.TryDelete(fgdStage);
    }

    private static ResourceReadState ObserveProfileReadState(AppStore store, string? subId, out string? configHash) {
        configHash = null;
        if (Blank(subId)) return ResourceReadState.NotApplicable;
        if (store.GetSubscriptionMetadata(subId) is not { } meta) return ResourceReadState.Missing;
        configHash = meta.ConfigHash;
        HydratedSubscription? sub;
        try { sub = store.GetSubscription(subId); } catch { return ResourceReadState.ReadError; }
        if (sub == null) return ResourceReadState.Missing;
        var ok = (meta.NodeCount == 0 && meta.ProviderCount == 0)
            || sub.Nodes.Count > 0 || sub.ClashProxyProviders.Count > 0;
        return ok ? ResourceReadState.Readable : ResourceReadState.ReadError;
    }

    internal RecoveryObservation ObserveTransactionForRecovery(
        PendingTransactionRecord rec, bool proxyOk, RecoveryHostCallbacks host) {
        var (op, activeId) = ((rec.OperationType ?? "").Trim(), host.Store.ActiveSubId);
        var activeRead = ObserveProfileReadState(host.Store, activeId, out var activeHash);
        ResourceReadState targetRead = ResourceReadState.NotApplicable, prevRead = ResourceReadState.NotApplicable;
        string? targetHash = null, prevHash = null;
        if (EqIc(op, "SaveRawSubscription") && HasText(rec.ResourceId)) {
            targetRead = Eq(rec.ResourceId, activeId)
                ? activeRead : ObserveProfileReadState(host.Store, rec.ResourceId, out targetHash);
            if (Eq(rec.ResourceId, activeId)) targetHash = activeHash;
            if (host.History.Load(rec.ResourceId) is { } hist) {
                var hOk = (hist.NodeCount == 0 && hist.ProviderCount == 0)
                    || hist.Nodes.Count > 0 || hist.ClashProxyProviders.Count > 0;
                prevRead = hOk ? ResourceReadState.Readable : ResourceReadState.ReadError;
                prevHash = HasText(hist.ConfigHash) ? hist.ConfigHash : ModelFingerprints.ConfigFingerprint(hist);
            } else prevRead = ResourceReadState.Missing;
        } else if (EqIc(op, "ActivateProfile") || EqIc(op, "RestoreBackup")) {
            if (HasText(rec.PreviousValue)) {
                prevRead = Eq(rec.PreviousValue, activeId)
                    ? activeRead : ObserveProfileReadState(host.Store, rec.PreviousValue, out prevHash);
                if (Eq(rec.PreviousValue, activeId)) prevHash = activeHash;
            }
            if (HasText(rec.TargetValue)) {
                targetRead = Eq(rec.TargetValue, activeId)
                    ? activeRead : ObserveProfileReadState(host.Store, rec.TargetValue, out targetHash);
                if (Eq(rec.TargetValue, activeId)) targetHash = activeHash;
            }
        }
        var allProtected = true;
        string? missingProtected = null;
        if (rec.ProtectedFiles is { Count: > 0 }) {
            foreach (var f in rec.ProtectedFiles) {
                if (Blank(f)) continue;
                var found = File.Exists(Path.Combine(host.Store.ProfilesDirectory, f))
                    || File.Exists(Path.Combine(host.Store.RemoteRulesDirectory, f))
                    || File.Exists(Path.Combine(host.Core.CoreDataDirectory, f))
                    || File.Exists(Path.Combine(host.Core.FletchDirectory, f))
                    || File.Exists(Path.Combine(host.Store.RootDirectory, f));
                if (!found) {
                    (allProtected, missingProtected) = (false, f);
                    break;
                }
            }
        }
        bool coreBinOk = false, prevCoreOk = false, geoOk = false, prevGeoOk = false;
        string? coreBinVer = null, coreBinSha = null, geoSha = null;
        if (EqIc(op, "UpdateCoreBinary")) {
            var bp = host.Core.ResolveBinaryPath();
            coreBinOk = bp is { Length: > 0 } && Fu.IsValidPeExecutable(bp, 512 * 1024);
            if (coreBinOk && bp != null) {
                coreBinVer = host.Core.GetCachedVersion()
                    ?? (File.Exists(host.Core.FletchVersionMarkerPath)
                        ? Try(() => File.ReadAllText(host.Core.FletchVersionMarkerPath).Trim()) : null);
                coreBinSha = Try(() => Fu.Sha256File(bp));
            }
            prevCoreOk = File.Exists(host.Core.FletchPreviousBinaryPath)
                && Fu.IsValidPeExecutable(host.Core.FletchPreviousBinaryPath, 512 * 1024);
        } else if (EqIc(op, "UpdateGeoData")) {
            geoOk = Fu.IsValidFletchGeoFile(host.Core.FletchGeoDataPath);
            if (geoOk) geoSha = Try(() => Fu.Sha256File(host.Core.FletchGeoDataPath));
            prevGeoOk = File.Exists(host.Core.FletchPreviousGeoDataPath)
                && Fu.IsValidFletchGeoFile(host.Core.FletchPreviousGeoDataPath);
        }
        string? actualBackupManifest = null;
        bool isStoreTrulyEmpty = false, backupFilesHealthy = true;
        if (EqIc(op, "RestoreBackup")) {
            var bSnap = BackupManifestVerifier.ComputeFromStore(host.Store);
            (actualBackupManifest, isStoreTrulyEmpty, backupFilesHealthy) =
                (bSnap.ManifestToken, bSnap.IsStoreTrulyEmpty, bSnap.PayloadFilesHealthy);
        }
        var isRunning = host.Runtime.IsCoreRunning;
        bool? appliedTun = !isRunning ? null : host.ApplyTracker.AppliedEnableTun ?? host.Runtime.RunningTopology?.Tun;
        return new(
            ActiveInFlightTransactionIds: SnapshotInFlight(), CurrentActiveSubId: activeId,
            ActiveProfileReadState: activeRead, CurrentActiveConfigHash: activeHash,
            TargetProfileReadState: targetRead, TargetProfileConfigHash: targetHash,
            PreviousProfileReadState: prevRead, PreviousProfileConfigHash: prevHash,
            AllProtectedFilesPresent: allProtected, MissingProtectedFile: missingProtected,
            CurrentEnableTun: host.Store.GetSettings().EnableTun, SystemProxyOn: host.Runtime.SystemProxyOn,
            SystemProxyHealedOk: proxyOk, HasUnrestoredSystemProxyOwnership: host.HasStaleUnrestoredSystemProxy(),
            CoreBinaryValid: coreBinOk, CoreBinaryVersion: coreBinVer, CoreBinarySha256: coreBinSha,
            PreviousCoreBinaryAvailable: prevCoreOk, GeoDataValid: geoOk, GeoDataSha256: geoSha,
            PreviousGeoDataAvailable: prevGeoOk, IsCoreRunning: isRunning,
            AppliedProfileId: host.ApplyTracker.AppliedProfileId, AppliedConfigHash: host.ApplyTracker.AppliedConfigHash,
            AppliedEnableTun: appliedTun, LastRunning: host.Store.LastRunning,
            HasEffectiveProfile: host.HasEffectiveProfile(), ActualBackupManifestToken: actualBackupManifest,
            IsStoreTrulyEmpty: isStoreTrulyEmpty, BackupPayloadFilesHealthy: backupFilesHealthy);
    }

    internal static void ExecuteStartupRollbackAction(
        PendingTransactionRecord rec, StartupRecoveryDecision decision, RecoveryHostCallbacks host) {
        if (EqIc(rec.OperationType, "ActivateProfile")) {
            var rbId = decision.RollbackTargetProfileId;
            if (HasText(rbId) && host.Store.GetSubscriptionMetadata(rbId) != null)
                host.Store.CommitProfileActivation(rbId, clearIncompatibleOverride: false);
        } else if (EqIc(rec.OperationType, "SwitchTunMode")) {
            if (RecoveryEvaluator.TryParseTunValue(rec.PreviousValue, out var prevTun)
                && host.Store.GetSettings().EnableTun != prevTun)
                host.Store.UpdateSettings(s => s.EnableTun = prevTun);
        } else if (EqIc(rec.OperationType, "SaveRawSubscription")
            && HasText(rec.ResourceId) && host.History.Load(rec.ResourceId) is { } hist) {
            var expPrev = HasText(rec.PreviousRevision) ? rec.PreviousRevision : rec.PreviousValue;
            var histHash = HasText(hist.ConfigHash) ? hist.ConfigHash : ModelFingerprints.ConfigFingerprint(hist);
            if (Blank(expPrev) || Eq(histHash, expPrev))
                host.Store.TryRestoreSubscriptionContent(rec.ResourceId, hist, out _, out _, replaceUserInfo: false);
        } else if (EqIc(rec.OperationType, "UpdateCoreBinary")) {
            if (!host.Runtime.IsCoreRunning && host.Core.RestorePreviousCoreBinary(force: true))
                host.Host.Log("Startup recovery rolled back Fletch core binary from transaction journal.");
        } else if (EqIc(rec.OperationType, "UpdateGeoData")) {
            if (!host.Runtime.IsCoreRunning && host.Core.RestorePreviousGeoData(force: true))
                host.Host.Log("Startup recovery rolled back Fletch GeoData (fletch.fgd) from transaction journal.");
        }
    }

    internal void ReconcileOnApplySuccess(RecoveryHostCallbacks host) {
        var proxyOk = !host.HasStaleUnrestoredSystemProxy();
        Reconcile(
            RecoveryEntryPoint.RuntimeApplySuccess,
            rec => ObserveTransactionForRecovery(rec, proxyOk, host),
            executeRollbackAction: null, cleanTempFiles: null,
            pruneOrphans: () => Try(host.Store.PruneOrphanPayloads),
            log: host.Host.Log, isEn: host.Host.IsEnglish,
            externalIssueEn: proxyOk ? null : StaleProxyIssueEn,
            externalIssueZh: proxyOk ? null : StaleProxyIssueZh);
    }

    internal void RefreshSummaryForHost(
        RecoveryHostCallbacks host, string? externalIssueEn = null, string? externalIssueZh = null) {
        var proxyOk = !host.HasStaleUnrestoredSystemProxy();
        RefreshSummary(
            rec => ObserveTransactionForRecovery(rec, proxyOk, host), host.Host.IsEnglish,
            externalIssueEn: externalIssueEn ?? (proxyOk ? null : StaleProxyIssueEn),
            externalIssueZh: externalIssueZh ?? (proxyOk ? null : StaleProxyIssueZh));
    }

    internal async Task ReconcileStartupConsistencyAsync(RecoveryHostCallbacks host) {
        var (txId, sw, prevRt) = (host.Host.BeginTxLog("StartupReconcile"), Stopwatch.StartNew(), host.Runtime.RuntimeState);
        host.Runtime.RuntimeState = CoreRuntimeState.Recovering;
        var proxyOk = await CA(host.SystemProxy.TryHealStaleProxyOnBootAsync());
        string? proxyErrEn = null, proxyErrZh = null;
        if (!proxyOk || host.HasStaleUnrestoredSystemProxy()) {
            (proxyErrEn, proxyErrZh) = (StaleProxyIssueEn, StaleProxyIssueZh);
            host.Host.Log($"Startup recovery warning: {(host.Host.IsEnglish ? proxyErrEn : proxyErrZh)}");
        }
        // Reconcile the TransactionJournal FIRST so pending UpdateCoreBinary/UpdateGeoData rollbacks
        // can observe and restore .prev files before unjournaled broken-file healing prunes stale .prev backups.
        var summary = Reconcile(
            RecoveryEntryPoint.Startup,
            rec => ObserveTransactionForRecovery(rec, proxyOk, host),
            (rec, dec) => ExecuteStartupRollbackAction(rec, dec, host),
            () => CleanStagedTempFiles(host),
            () => Try(host.Store.PruneOrphanPayloads),
            host.Host.Log, host.Host.IsEnglish, proxyErrEn, proxyErrZh);
        if (host.Core.RestorePreviousCoreBinaryIfBroken())
            host.Host.Log("Startup recovery restored previous valid Fletch core binary.");
        if (host.Core.RestorePreviousGeoDataIfBroken())
            host.Host.Log("Startup recovery restored previous valid Fletch GeoData (fletch.fgd).");
        host.Runtime.RuntimeState = host.Runtime.IsCoreRunning
            ? (prevRt == CoreRuntimeState.Recovering ? CoreRuntimeState.Running : prevRt) : CoreRuntimeState.Stopped;
        if (summary.State != RecoveryHealthState.Healthy) {
            host.Host.EndTxLog(txId, "StartupReconcile", OperationResultStatus.FailedWithRecoveryRequired,
                sw.ElapsedMilliseconds, host.GetLastConsistencyMessage());
        } else {
            if (!host.Runtime.IsCoreRunning) host.ApplyTracker.SetState(RuntimeConsistencyState.Synced, null);
            host.Host.EndTxLog(txId, "StartupReconcile", OperationResultStatus.Succeeded, sw.ElapsedMilliseconds);
        }
    }

    internal Task<RecoveryStateSnapshot> ReconcilePendingRecoveryAsync(
        RecoveryHostCallbacks host, CancellationToken ct = default) =>
        host.Runtime.ShuttingDown ? Task.FromResult(CurrentSummary) : host.Runtime.RunLifecycleAsync(async opCt => {
            opCt.ThrowIfCancellationRequested();
            var proxyOk = !host.HasStaleUnrestoredSystemProxy() || await CA(host.SystemProxy.TryHealStaleProxyOnBootAsync());
            var hasStaleProxy = !proxyOk || host.HasStaleUnrestoredSystemProxy();
            var summary = Reconcile(
                RecoveryEntryPoint.ManualRetry,
                rec => ObserveTransactionForRecovery(rec, proxyOk, host),
                (rec, dec) => ExecuteStartupRollbackAction(rec, dec, host),
                () => CleanStagedTempFiles(host),
                () => Try(host.Store.PruneOrphanPayloads),
                host.Host.Log, host.Host.IsEnglish,
                hasStaleProxy ? StaleProxyIssueEn : null, hasStaleProxy ? StaleProxyIssueZh : null);
            if (!host.Runtime.IsCoreRunning) {
                if (host.Core.RestorePreviousCoreBinaryIfBroken())
                    host.Host.Log("Manual recovery restored previous valid Fletch core binary.");
                if (host.Core.RestorePreviousGeoDataIfBroken())
                    host.Host.Log("Manual recovery restored previous valid Fletch GeoData (fletch.fgd).");
            }
            if (summary.State == RecoveryHealthState.Healthy && !host.Runtime.IsCoreRunning
                && host.ApplyTracker.State == RuntimeConsistencyState.RecoveryRequired)
                host.ApplyTracker.SetState(RuntimeConsistencyState.Synced, null);
            host.Host.RaiseStateChanged();
            return summary;
        }, ct);

    internal async Task<RecoveryStateSnapshot> RetryPendingRecoveryTransactionAsync(
        RecoveryHostCallbacks host, string? transactionId = null, CancellationToken ct = default) {
        if (host.Runtime.ShuttingDown) return CurrentSummary;
        if (!transactions.TryListPending(out var pending, out _)) return await CA(ReconcilePendingRecoveryAsync(host, ct));
        var inFlight = SnapshotInFlight();
        PendingTransactionRecord? target = null;
        if (HasText(transactionId)) {
            target = pending.FirstOrDefault(r => Eq(r.TransactionId, transactionId) && !inFlight.Contains(r.TransactionId));
        } else {
            var proxyOk = !host.HasStaleUnrestoredSystemProxy();
            foreach (var rec in pending) {
                if (inFlight.Contains(rec.TransactionId)) continue;
                var dec = RecoveryEvaluator.Evaluate(
                    rec, ObserveTransactionForRecovery(rec, proxyOk, host), RecoveryEntryPoint.ManualRetry);
                if (dec.CanRetry) { target = rec; break; }
                target ??= rec;
            }
        }
        if (target == null) return await CA(ReconcilePendingRecoveryAsync(host, ct));
        var op = (target.OperationType ?? "").Trim();
        if (EqIc(op, "UpdateGeoData")) {
            await CA(host.UpdateGeoDataAsync(ct));
        } else if (EqIc(op, "UpdateCoreBinary")) {
            await CA(host.UpdateCoreBinaryAsync(ct));
        } else if (EqIc(op, "SwitchTunMode")) {
            if (RecoveryEvaluator.TryParseTunValue(target.TargetValue, out var targetTun)) {
                if (host.Store.GetSettings().EnableTun != targetTun) await CA(host.SetTunModeAsync(targetTun, ct));
                else await CA(host.RetryApplyPendingConfigAsync(ct));
            }
        } else if (EqIc(op, "ActivateProfile")) {
            if (HasText(target.TargetValue) && host.Store.GetSubscriptionMetadata(target.TargetValue) != null) {
                if (!Eq(host.Store.ActiveSubId, target.TargetValue)) await CA(host.ActivateSubscriptionAsync(target.TargetValue, ct));
                else await CA(host.RetryApplyPendingConfigAsync(ct));
            } else if (!target.RequiresActiveProfile && Blank(target.TargetValue) && host.Store.HasEnabledCustomNodes()) {
                if (HasText(host.Store.ActiveSubId)) await CA(host.DeactivateSubscriptionAsync(ct));
                else await CA(host.RetryApplyPendingConfigAsync(ct));
            }
        } else if (EqIc(op, "SaveRawSubscription")) {
            var expHash = HasText(target.TargetRevision) ? target.TargetRevision : target.TargetValue;
            if (HasText(target.ResourceId) && Eq(host.Store.ActiveSubId, target.ResourceId)
                && HasText(expHash) && Eq(host.Store.GetSubscriptionMetadata(target.ResourceId)?.ConfigHash, expHash))
                await CA(host.RetryApplyPendingConfigAsync(ct));
        } else if (EqIc(op, "RestoreBackup")) {
            var obs = ObserveTransactionForRecovery(target, !host.HasStaleUnrestoredSystemProxy(), host);
            if (RecoveryEvaluator.CanRetryRestoreBackupApply(target, obs)) await CA(host.RetryApplyPendingConfigAsync(ct));
        }
        return await CA(ReconcilePendingRecoveryAsync(host, ct));
    }

    private RecoveryStateSnapshot SetReadErrorSummary(string? readErr, Action<string>? log, RecoveryEntryPoint ep) {
        var errText = HasText(readErr) ? readErr : "Transaction journal could not be read.";
        var snap = new RecoveryStateSnapshot(
            RecoveryHealthState.Unknown, 0, [],
            $"Unable to verify pending recovery transactions: {errText}",
            $"无法读取待恢复事务日志：{errText}", errText);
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
            StartupRecoveryDecision dec;
            string? en, zh;
            if (evalMap != null && evalMap.TryGetValue(rec.TransactionId, out var cached)) (dec, en, zh) = cached;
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
            msgsEn.Add(en);
            msgsZh.Add(zh);
        }
        var state = HasText(ioErrSeen) ? RecoveryHealthState.Unknown
            : (items.Count > 0 || HasText(extEn) || HasText(extZh))
                ? RecoveryHealthState.RecoveryRequired : RecoveryHealthState.Healthy;
        var snap = state == RecoveryHealthState.Healthy
            ? RecoveryStateSnapshot.HealthySnapshot
            : new RecoveryStateSnapshot(state, items.Count, items,
                msgsEn.Count > 0 ? string.Join(" ", msgsEn) : null,
                msgsZh.Count > 0 ? string.Join(" ", msgsZh) : null, ioErrSeen);
        _summary = snap;
        return snap;
    }
}
