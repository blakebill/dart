using Dart.Core.Models;
using Dart.Core.Storage;
using static Dart.Core.Models.Rt;

namespace Dart.Core.Runtime;

public enum StartupRecoveryDecisionKind {
    CleanTempAndComplete, CompleteVerified, ContinueRollbackToPrevious, KeepPendingApply, KeepRecoveryRequired
}
public enum RecoveryEntryPoint { Startup, RuntimeApplySuccess, ManualRetry }
public enum ResourceReadState { NotApplicable, Readable, Missing, ReadError }
public enum RecoveryHealthState { Healthy, RecoveryRequired, Unknown }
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
            if (HasText(rec.TargetValue) && obs.ActiveProfileReadState is ResourceReadState.ReadError or ResourceReadState.Missing)
                return ReadStateFailure(rec, obs.ActiveProfileReadState, "Active profile payload", "当前配置载荷",
                    $"recovering '{opLabel}' ({phase})", $"恢复「{opLabel}」（{phase}）", HasText(rec.TargetValue));
            var revOk = isRecoveryReq
                ? HasText(rec.TargetRevision) && Eq(obs.CurrentActiveConfigHash, rec.TargetRevision)
                : Blank(rec.TargetRevision) || Eq(obs.CurrentActiveConfigHash, rec.TargetRevision);
            var diskTargetOk = HasText(rec.TargetValue)
                ? Eq(obs.CurrentActiveSubId, rec.TargetValue)
                    && obs.ActiveProfileReadState == ResourceReadState.Readable && revOk
                : !rec.RequiresActiveProfile && Blank(obs.CurrentActiveSubId);
            var needsRt = isRecoveryReq || obs.IsCoreRunning;
            var expectedApplied = HasText(rec.TargetValue) ? rec.TargetValue : AppConstants.CustomOnlyProfileId;
            var rtOk = !needsRt || (obs.IsCoreRunning && Eq(obs.AppliedProfileId, expectedApplied)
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
            if (ok) return Verified(ep);
            if (!obs.IsCoreRunning && obs.PreviousCoreBinaryAvailable)
                return ContinueRollbackOrKeep(rec, ep, null, opLabel);
            return KeepRecovery(rec,
                $"Core binary is still invalid or mismatched after rollback for '{opLabel}'.",
                $"「{opLabel}」回滚后内核文件仍然无效或版本不匹配。", canRetry: true);
        }
        var prevGeoSpec = PickConcreteSpec(rec.PreviousRevision, rec.PreviousValue);
        var geoOk = obs.GeoDataValid && (prevGeoSpec == null || MatchesDigest(prevGeoSpec, obs.GeoDataSha256));
        if (geoOk) return Verified(ep);
        if (!obs.IsCoreRunning && obs.PreviousGeoDataAvailable)
            return ContinueRollbackOrKeep(rec, ep, null, opLabel);
        return KeepRecovery(rec,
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
        var expectedAppliedId = HasText(rec.TargetValue) ? rec.TargetValue : AppConstants.CustomOnlyProfileId;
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
