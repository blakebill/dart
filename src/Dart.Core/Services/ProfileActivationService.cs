using System.Diagnostics;
using System.Text.Json;
using Dart.Core.Converter;
using Dart.Core.Models;
using Dart.Core.Parsers;
using Dart.Core.Runtime;
using Dart.Core.Storage;
using Dart.Core.SystemIntegration;
using static Dart.Core.Models.AppConstants;
using static Dart.Core.Models.Rt;
using Ccb = Dart.Core.Converter.CoreConfigBuilder;

namespace Dart.Core.Services;

public sealed class ProfileActivationService : MutationServiceBase {
    public const string CustomOnlyProfileId = AppConstants.CustomOnlyProfileId;
    private readonly AppStore _store;
    private readonly CoreManager _core;
    private readonly TransactionJournal _transactions;
    private readonly RecoveryCoordinator _recovery;
    private readonly RuntimeService _runtime;
    private readonly ConfigApplyTracker _applyTracker;
    private readonly Action<string, NodeDropDiagnostics?>? _recordProfileDropDiagnostics;

    public ProfileActivationResult? LastActivationResult { get; private set; }

    public ProfileActivationService(
        AppStore store, CoreManager core, TransactionJournal transactions,
        RecoveryCoordinator recovery, RuntimeService runtime, ConfigApplyTracker applyTracker)
        : this(store, core, transactions, recovery, runtime, applyTracker, null, null) { }

    internal ProfileActivationService(
        AppStore store, CoreManager core, TransactionJournal transactions,
        RecoveryCoordinator recovery, RuntimeService runtime, ConfigApplyTracker applyTracker,
        IMutationServiceHost? host, Action<string, NodeDropDiagnostics?>? recordProfileDropDiagnostics = null) : base(host) {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _core = core ?? throw new ArgumentNullException(nameof(core));
        _transactions = transactions ?? throw new ArgumentNullException(nameof(transactions));
        _recovery = recovery ?? throw new ArgumentNullException(nameof(recovery));
        _runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
        _applyTracker = applyTracker ?? throw new ArgumentNullException(nameof(applyTracker));
        _recordProfileDropDiagnostics = recordProfileDropDiagnostics;
    }

    private AppSettings Cfg => _store.GetSettings();

    public string? GetEffectiveActiveProfileId() =>
        _store.ActiveSubId ?? (_store.HasEnabledCustomNodes() ? CustomOnlyProfileId : null);

    public CoreStartReadiness GetStartReadiness(bool bypassBinaryCache = false) {
        var coreInstalled = _core.ResolveBinaryPath(bypassCache: bypassBinaryCache) != null;
        var hasActiveSub = !Blank(_store.ActiveSubId) && _store.GetSubscriptionMetadata(_store.ActiveSubId) != null;
        var hasEnabledCustom = _store.HasEnabledCustomNodes();
        var hasSubscriptions = hasActiveSub || _store.ListSubscriptions().Count > 0;
        return new(coreInstalled, hasActiveSub || hasEnabledCustom, hasSubscriptions, hasEnabledCustom);
    }

    public HydratedSubscription? BuildEffectiveProfile(
        HydratedSubscription? baseSub, IReadOnlyList<CustomNodeRecord> enabledCustom) {
        if (enabledCustom.Count == 0) return baseSub;
        var cap = enabledCustom.Count + (baseSub?.Nodes.Count ?? 0);
        HashSet<string> used = new(cap, ScOrd);
        Dictionary<string, int> nextSfx = new(ScOrd);
        List<ProxyNode>? subNodes = null;
        if (baseSub != null) {
            subNodes = new List<ProxyNode>(baseSub.Nodes.Count);
            foreach (var n in baseSub.Nodes) {
                if (n == null) continue;
                var bn = Blank(n.Name) ? "node" : n.Name;
                if (used.Contains(bn) || Ccb.ReservedNodeNamesIgnoreCase.Contains(bn)) {
                    var ren = n.Clone();
                    ren.Name = ProxyProtocolCatalog.AllocateUniqueNodeName(bn, used, nextSfx);
                    subNodes.Add(ren);
                } else {
                    used.Add(bn);
                    nextSfx.TryAdd(bn, 2);
                    subNodes.Add(n);
                }
            }
        }
        var customNodes = new List<ProxyNode>(enabledCustom.Count);
        foreach (var rec in enabledCustom) {
            var cn = rec.Node.Clone();
            cn.CustomNodeId = rec.Id;
            var fb = $"{cn.Type.ToUpperInvariant()} {cn.Server}:{cn.Port}";
            cn.Name = ProxyProtocolCatalog.AllocateUniqueNodeName(Blank(cn.Name) ? fb : cn.Name, used, nextSfx);
            customNodes.Add(cn);
        }
        if (baseSub == null) return new() {
            Id = CustomOnlyProfileId, Name = Msg("Custom Nodes", "自定义节点"), Format = "custom",
            UpdatedAt = enabledCustom.Max(static c => c.UpdatedAt), Nodes = customNodes
        };
        List<ProxyNode> nodes = [.. customNodes, .. subNodes!];
        var merged = new HydratedSubscription {
            Nodes = nodes, PolicyGroups = baseSub.PolicyGroups, ClashRules = baseSub.ClashRules,
            ClashRuleProviders = baseSub.ClashRuleProviders, ClashProxyProviders = baseSub.ClashProxyProviders,
            ClashHosts = baseSub.ClashHosts, ClashDns = baseSub.ClashDns, Raw = baseSub.Raw
        };
        baseSub.CopyMetadataTo(merged);
        return merged;
    }

    public HydratedSubscription? GetEffectiveActiveProfile() {
        var snap = _store.CaptureActiveProfileSnapshot();
        return BuildEffectiveProfile(snap.ActiveSub, snap.EnabledCustomNodes);
    }

    internal static HashSet<string> ResolveEffectiveCustomNodeNames(
        IReadOnlyList<string> baseNodeNames, IReadOnlyList<(string Id, string BaseName)> enabledCustom) {
        var cap = enabledCustom.Count + baseNodeNames.Count;
        HashSet<string> used = new(cap, ScOrd);
        Dictionary<string, int> nextSfx = new(ScOrd);
        foreach (var bn in baseNodeNames) {
            if (used.Contains(bn) || Ccb.ReservedNodeNamesIgnoreCase.Contains(bn))
                _ = ProxyProtocolCatalog.AllocateUniqueNodeName(bn, used, nextSfx);
            else {
                used.Add(bn);
                nextSfx.TryAdd(bn, 2);
            }
        }
        var customNames = new HashSet<string>(enabledCustom.Count, ScOrd);
        foreach (var (id, baseName) in enabledCustom) {
            var effName = ProxyProtocolCatalog.AllocateUniqueNodeName(baseName, used, nextSfx);
            if (HasText(id)) customNames.Add(effName);
        }
        return customNames;
    }

    internal bool IsActiveProfileLocalNodeTakeover(string? selectedNode) {
        if (Blank(selectedNode) || Ccb.ReservedNodeNamesIgnoreCase.Contains(selectedNode!)) return false;
        var (hasRules, subNodeNames, enabledCustom) = _store.CaptureActiveProfileTakeoverInputs();
        if (!hasRules || subNodeNames == null || enabledCustom == null) return false;
        return ResolveEffectiveCustomNodeNames(subNodeNames, enabledCustom).Contains(selectedNode!);
    }

    internal HashSet<string>? GetActiveProfileTakeoverCustomNodeNames() {
        var (hasRules, subNodeNames, enabledCustom) = _store.CaptureActiveProfileTakeoverInputs();
        if (!hasRules || subNodeNames == null || enabledCustom == null) return null;
        return ResolveEffectiveCustomNodeNames(subNodeNames, enabledCustom);
    }

    public BuiltCoreConfig BuildConfigCore(
        HydratedSubscription prof, AppSettings s, string? selectedNode,
        IReadOnlyList<LocalRuleRecord> localRules, IReadOnlyList<HydratedCustomRuleSet> enabledRuleSets,
        JsonDocument? preParsedGlobalMergeDoc = null, JsonDocument? preParsedProfileOverrideDoc = null,
        bool strictReferenceValidation = false) {
        var (effectiveProf, mergeOverlay) = Ccb.ApplyProfileMergeLayers(
            prof, s.GlobalProfileMergeYaml, prof.OverrideYaml, EqIc(s.Language, "en"),
            strictReferenceValidation, preParsedGlobalMergeDoc, preParsedProfileOverrideDoc);
        var hasGeo = _core.EnsureAndCheckGeoData();
        if (s.BlockQuic && !hasGeo) Log("BlockQuic skipped because GeoData (fletch.fgd) is missing.");
        var extra = new List<string>(LocalRulesEngine.BuildRuleLines(localRules));
        foreach (var crs in enabledRuleSets) if (crs.Enabled && crs.Rules.Count > 0) extra.AddRange(crs.Rules);
        var (tunInet4, fakeIpRange) = s.EnableTun ? TunAdapterService.ResolveAvailableTunSubnet() : ((string?)null, (string?)null);
        var caps = _runtime.Capabilities;
        var built = Ccb.Build(effectiveProf, new() {
            Settings = s, Selected = selectedNode, ClashApiSecret = _core.ClashApiSecret,
            KernelSmart = true, KernelSmartMode = true, HasGeoData = hasGeo, ExtraRules = extra,
            SupportsTunStrictRoute = caps.TunStrictRoute,
            SupportsTunAutoDetectInterface = caps.TunAutoDetectInterface,
            SupportsProxyIpVersion = caps.ProxyIpVersion,
            TunInet4Cidr = tunInet4, FakeIpRange = fakeIpRange, ProfileMergeOverlay = mergeOverlay
        });
        if (built.IncompatibleNodes > 0) Log($"Fletch compatibility filter skipped {built.IncompatibleNodes} unsupported node(s) "
            + $"({Ccb.FormatCompatibilityReasonSummary(built.IncompatibleReasons, true)}).");
        return built;
    }

    public Task<(HydratedSubscription Profile, BuiltCoreConfig Built)> BuildCurrentConfigInternalAsync() {
        var snap = _store.CaptureConfigBuildSnapshot();
        var prof = BuildEffectiveProfile(snap.ActiveSub, snap.EnabledCustomNodes) ?? throw new InvalidOperationException(Msg(
            "Please import a subscription profile or add a custom node first.", "请先导入订阅配置或添加自定义节点。"));
        return Task.FromResult((prof, BuildConfigCore(
            prof, snap.Settings, snap.SelectedNode, snap.LocalRules, snap.EnabledCustomRuleSets)));
    }

    private ConfigInputSnapshot CaptureCurrentDesiredSnapshot() => _applyTracker.CaptureDesiredSnapshot(_store);
    private Task<bool> ConfirmAppliedTicketAsync(ConfigApplyTicket ticket, bool completePendingRecovery, CancellationToken ct) =>
        _runtime.ConfirmAppliedTicketAsync(ticket, completePendingRecovery, ct);

    public async Task<(HydratedSubscription Prof, BuiltCoreConfig Built, ConfigInputSnapshot InputSnapshot)>
        BuildPreparedCandidateConfigAsync(
            HydratedSubscription? candidateActiveSub, AppSettings? candidateSettings = null,
            string? candidateSelectedNode = null, ManagedNodeOverride? candidatePinOverride = null,
            bool useExplicitPin = false, bool validateWithCore = false, bool isPreCommitCandidate = false,
            CancellationToken ct = default, bool clearActiveSub = false,
            JsonDocument? preParsedGlobalMergeDoc = null, JsonDocument? preParsedProfileOverrideDoc = null,
            bool strictReferenceValidation = false) {
        var buildSnap = _store.CaptureConfigBuildSnapshot(
            candidateActiveSub, candidateSettings, candidateSelectedNode, candidatePinOverride, useExplicitPin, clearActiveSub);
        var prof = BuildEffectiveProfile(buildSnap.ActiveSub, buildSnap.EnabledCustomNodes)
            ?? throw new InvalidOperationException(Msg(
                "Please import a subscription profile or add a custom node first.", "请先导入订阅配置或添加自定义节点。"));
        ct.ThrowIfCancellationRequested();
        var miss = ProxyProviderValidator.FindUnavailableProviderFiles(prof.ClashProxyProviders, _core.CoreDataDirectory);
        if (miss.Count > 0)
            throw new FileNotFoundException($"Profile references missing local proxy-provider file(s): {string.Join(", ", miss)}");
        var (s, sel, pin) = (buildSnap.Settings, buildSnap.SelectedNode ?? AutoGroup, buildSnap.NodeOverride);
        var built = BuildConfigCore(prof, s, sel, buildSnap.LocalRules, buildSnap.EnabledCustomRuleSets,
            preParsedGlobalMergeDoc, preParsedProfileOverrideDoc, strictReferenceValidation);
        var rawSnap = ConfigInputSnapshot.Create(
            prof.Id, prof.ConfigHash, prof.FallbackNodes, buildSnap.Stamp.CustomNodesVersion, buildSnap.LocalRulesRevision,
            buildSnap.EnabledRuleSetStamps, s, sel, pin, profileOverrideYaml: prof.OverrideYaml, capabilities: _runtime.Capabilities);
        var noOverrides = !isPreCommitCandidate && !clearActiveSub && candidateActiveSub == null && candidateSettings == null
            && candidateSelectedNode == null && !useExplicitPin;
        ConfigInputSnapshot inputSnap;
        if (noOverrides && _store.GetStateVersionStamp() == buildSnap.Stamp) {
            (inputSnap, _) = _applyTracker.SyncDesired(rawSnap);
        } else {
            var currentDesired = CaptureCurrentDesiredSnapshot();
            if (isPreCommitCandidate) {
                var (_, baseVer) = _applyTracker.SyncDesired(currentDesired);
                inputSnap = rawSnap with { SourceDesiredVersion = baseVer };
            } else if (Eq(rawSnap.Fingerprint, currentDesired.Fingerprint)) {
                (inputSnap, _) = _applyTracker.SyncDesired(rawSnap);
            } else {
                var (_, latestVer) = _applyTracker.SyncDesired(currentDesired);
                inputSnap = rawSnap with { SourceDesiredVersion = latestVer > 1 ? latestVer - 1 : 0 };
            }
        }
        ct.ThrowIfCancellationRequested();
        if (validateWithCore && _core.ResolveBinaryPath() != null) {
            var (ok, output) = await CA(_core.ValidateConfigYamlAsync(built.Yaml, ct));
            if (!ok) throw new InvalidDataException(HasText(output)
                ? $"Core configuration validation failed: {output}" : "Core configuration validation failed.");
        }
        return (prof, built, inputSnap);
    }

    public async Task<(HydratedSubscription Prof, BuiltCoreConfig Built)> BuildValidatedCandidateConfigAsync(
        HydratedSubscription? candidateActiveSub, AppSettings? candidateSettings = null,
        string? candidateSelectedNode = null, bool validateWithCore = false, CancellationToken ct = default) {
        var (prof, built, _) = await CA(BuildPreparedCandidateConfigAsync(
            candidateActiveSub, candidateSettings, candidateSelectedNode,
            validateWithCore: validateWithCore, isPreCommitCandidate: true, ct: ct));
        return (prof, built);
    }

    public async Task<PreparedKernelApply> BuildPreparedApplyAsync(
        HydratedSubscription? candidateActiveSub, AppSettings? candidateSettings = null,
        string? candidateSelectedNode = null, ManagedNodeOverride? candidatePinOverride = null,
        bool useExplicitPin = false, bool validateWithCore = false, bool isPreCommitCandidate = false,
        CancellationToken ct = default, bool clearActiveSub = false,
        JsonDocument? preParsedGlobalMergeDoc = null, JsonDocument? preParsedProfileOverrideDoc = null,
        bool strictReferenceValidation = false) {
        var (prof, built, snap) = await CA(BuildPreparedCandidateConfigAsync(
            candidateActiveSub, candidateSettings, candidateSelectedNode, candidatePinOverride,
            useExplicitPin, validateWithCore, isPreCommitCandidate, ct, clearActiveSub,
            preParsedGlobalMergeDoc, preParsedProfileOverrideDoc, strictReferenceValidation));
        return new(prof, snap.SettingsSnapshot, built, snap, candidatePinOverride, useExplicitPin);
    }

    public Task<PreparedKernelApply> BuildPreparedConfigAsync(CancellationToken ct = default) =>
        BuildPreparedApplyAsync(null, ct: ct);

    public async Task CompensateActiveKernelUnlockedAsync(
        HydratedSubscription? fallbackSub, AppSettings s, bool wasSys, Exception primaryEx, string? jTxId,
        ManagedNodeOverride? pinOverride = null, bool useExplicitPin = false, Action? releaseInFlight = null) {
        Exception? recEx = null;
        using var recCts = CreateRecoveryCts(15_000);
        try {
            var hasEffective = fallbackSub != null
                || (_store.CaptureDesiredStateInputs() is var d && (d.ActiveSubMetadata != null || d.HasEnabledCustomNodes));
            if (!hasEffective) {
                if (_runtime.IsCoreRunning) await CA(_runtime.StopUnlockedAsync(true));
                _applyTracker.MarkRolledBack(Msg("Change failed; core stopped because no active profile remains.",
                    "变更失败，因当前无有效配置已停止内核。"));
                if (jTxId != null) await CA(TryAsync(() => _transactions.CompleteAsync(jTxId)));
                releaseInFlight?.Invoke();
                RefreshRecoverySummarySnapshot();
                RaiseStateChanged();
                return;
            }
            var prepPrev = await CA(BuildPreparedApplyAsync(
                fallbackSub, s, candidatePinOverride: pinOverride, useExplicitPin: useExplicitPin,
                validateWithCore: false, ct: recCts.Token));
            await CA(_runtime.ReloadOrRestartCandidateUnlockedAsync(
                prepPrev, recCts.Token, wasSys, closeConns: true, allowHotReloadWithPreserve: true,
                completePendingRecovery: false));
            _applyTracker.MarkRolledBack(Msg("Change failed and was rolled back to the previous configuration.",
                "变更应用失败，已回滚至原配置。"));
            if (jTxId != null) await CA(TryAsync(() => _transactions.CompleteAsync(jTxId)));
            releaseInFlight?.Invoke();
            RefreshRecoverySummarySnapshot();
        } catch (Exception ex) { recEx = ex; }
        if (recEx != null) {
            if (jTxId != null) await CA(TryAsync(() => _transactions.MarkRecoveryRequiredAsync(jTxId, recEx.Message)));
            _runtime.RuntimeState = CoreRuntimeState.Faulted;
            var errMsg = Msg(
                $"Change failed and restoring the previous configuration also failed: {recEx.Message}",
                $"变更失败，且恢复原配置时也失败：{recEx.Message}");
            _applyTracker.SetState(
                jTxId != null ? RuntimeConsistencyState.Unknown : RuntimeConsistencyState.RecoveryRequired, errMsg);
            releaseInFlight?.Invoke();
            RefreshRecoverySummarySnapshot();
            RaiseStateChanged();
            throw new OperationRecoveryException(errMsg, OperationResultStatus.FailedWithRecoveryRequired, primaryEx, recEx);
        }
        RaiseStateChanged();
    }

    private async Task ExecuteActivationTransactionUnlockedAsync(
        long txId, Stopwatch sw, string resourceId, string? prevId, string? nextId, string? prevHash, string? targetHash,
        bool requiresActiveProfile, ManagedNodeOverride? prevPin, bool wasSys, PreparedKernelApply prep,
        string supersedeReason, Action commitStore, Action rollbackStore, CancellationToken opCt) {
        var reqSeq = _applyTracker.NextRequestSeq();
        var jRec = await CA(_transactions.BeginAsync("ActivateProfile", resourceId, prevId, nextId, "ApplyingExternal",
            previousRevision: prevHash, targetRevision: targetHash, requiresActiveProfile: requiresActiveProfile, ct: opCt));
        using var txScope = _recovery.TrackInFlight(jRec.TransactionId);
        var storeCommitted = false;
        try {
            await CA(_runtime.CancelAuxLanesAsync());
            var appliedTicket = await CA(_runtime.ReloadOrRestartCandidateUnlockedAsync(
                prep, opCt, null, closeConns: true, reqSeq: reqSeq, confirmApplied: false));
            opCt.ThrowIfCancellationRequested();
            commitStore();
            storeCommitted = true;
            await CA(TryAsync(() => _transactions.CompleteAsync(jRec.TransactionId)));
            txScope.Dispose();
            _recovery.CompleteSupersededForExplicitOperation("ActivateProfile", resourceId, jRec.TransactionId,
                supersedeReason, Log);
            await CA(ConfirmAppliedTicketAsync(appliedTicket, completePendingRecovery: true, opCt));
            RaiseStateChanged();
            EndTxLog(txId, "ActivateProfile", OperationResultStatus.Succeeded, sw.ElapsedMilliseconds);
        } catch (Exception primaryEx) {
            if (_runtime.ShuttingDown) { await CA(TryAsync(() => _transactions.CompleteAsync(jRec.TransactionId))); throw; }
            await CA(TryAsync(() => _transactions.UpdatePhaseAsync(jRec.TransactionId, "RollingBack")));
            if (storeCommitted) Try(rollbackStore);
            var curA = prevId != null ? _store.GetSubscription(prevId) : null;
            try {
                await CA(CompensateActiveKernelUnlockedAsync(
                    curA, Cfg, wasSys, primaryEx, jRec.TransactionId, pinOverride: prevPin, useExplicitPin: true,
                    releaseInFlight: txScope.Dispose));
            } catch (OperationRecoveryException ore) {
                EndTxLog(txId, "ActivateProfile", ore.Status, sw.ElapsedMilliseconds, ore.Message);
                throw;
            }
            EndTxLog(txId, "ActivateProfile",
                primaryEx is OperationCanceledException ? OperationResultStatus.Cancelled : OperationResultStatus.FailedAndRolledBack,
                sw.ElapsedMilliseconds, primaryEx.Message);
            throw;
        } finally { txScope.Dispose(); }
    }

    public Task ActivateSubscriptionAsync(string id, CancellationToken ct = default) =>
        ActivateSubscriptionWithResultAsync(id, ct);

    private ProfileActivationResult InspectProfileCompatibilitySafe(string id) {
        try {
            var snap = _store.CaptureConfigBuildSnapshot();
            var target = Eq(snap.ActiveSub?.Id, id) ? snap.ActiveSub : _store.GetSubscription(id);
            if (target == null) return new() { ProfileId = id };
            var eff = BuildEffectiveProfile(target, snap.EnabledCustomNodes);
            if (eff == null) return new() { ProfileId = id };
            var built = BuildConfigCore(eff, snap.Settings, snap.SelectedNode, snap.LocalRules, snap.EnabledCustomRuleSets);
            return built.ToActivationResult(id);
        } catch {
            return new() { ProfileId = id };
        }
    }

    public async Task<ProfileActivationResult> ActivateSubscriptionWithResultAsync(string id, CancellationToken ct = default) {
        _ = _store.GetSubscriptionMetadata(id) ?? throw new KeyNotFoundException("Subscription not found.");
        ProfileActivationResult result = new() { ProfileId = id };
        await CA(_runtime.RunLifecycleAsync(async opCt => {
            var (txId, sw) = (BeginTxLog("ActivateProfile", id), Stopwatch.StartNew());
            _ = _store.GetSubscriptionMetadata(id) ?? throw new KeyNotFoundException("Subscription not found.");
            var (prevId, prevPin, wasRun, wasSys) = (
                _store.ActiveSubId, _store.GetNodeOverride(), _runtime.ActiveOrIntended, _runtime.HasSystemProxy);
            if (Eq(prevId, id)) {
                result = InspectProfileCompatibilitySafe(id);
                LastActivationResult = result;
                if (result.HasDrops) _recordProfileDropDiagnostics?.Invoke(id, result.DropDiagnostics);
                EndTxLog(txId, "ActivateProfile", OperationResultStatus.Succeeded, sw.ElapsedMilliseconds);
                return;
            }
            if (!wasRun) {
                _store.CommitProfileActivation(id);
                await CA(_runtime.CancelAuxLanesAsync());
                result = InspectProfileCompatibilitySafe(id);
                LastActivationResult = result;
                if (result.HasDrops) _recordProfileDropDiagnostics?.Invoke(id, result.DropDiagnostics);
                MarkSavedPendingStartIfStopped();
                RaiseStateChanged();
                EndTxLog(txId, "ActivateProfile", OperationResultStatus.Succeeded, sw.ElapsedMilliseconds);
                return;
            }
            PreparedKernelApply prepB;
            var pinForB = prevPin != null && HasText(prevPin.ProfileId) && Eq(prevPin.ProfileId, id) ? prevPin : null;
            try {
                var subB = _store.GetSubscription(id) ?? throw new KeyNotFoundException("Subscription not found.");
                prepB = await CA(BuildPreparedApplyAsync(
                    subB, Cfg, candidatePinOverride: pinForB, useExplicitPin: true,
                    validateWithCore: _core.ResolveBinaryPath() != null, isPreCommitCandidate: true, ct: opCt));
            } catch (Exception ex) {
                EndTxLog(txId, "ActivateProfile",
                    ex is OperationCanceledException ? OperationResultStatus.Cancelled : OperationResultStatus.FailedWithoutChange,
                    sw.ElapsedMilliseconds, ex.Message);
                throw;
            }
            var prevHash = prevId != null ? _store.GetSubscriptionMetadata(prevId)?.ConfigHash : null;
            await CA(ExecuteActivationTransactionUnlockedAsync(
                txId, sw, id, prevId, id, prevHash, prepB.Profile.ConfigHash, true, prevPin, wasSys, prepB,
                $"Superseded by verified activation of '{id}'.",
                () => _store.CommitProfileActivation(id),
                () => {
                    if (prevId == null || _store.GetSubscriptionMetadata(prevId) != null)
                        _store.CommitProfileActivation(prevId, clearIncompatibleOverride: false);
                    _store.SetNodeOverride(prevPin);
                },
                opCt));
            result = prepB.Built.ToActivationResult(id);
            LastActivationResult = result;
            if (result.HasDrops) _recordProfileDropDiagnostics?.Invoke(id, result.DropDiagnostics);
        }, ct));
        return result;
    }

    public async Task DeactivateSubscriptionAsync(CancellationToken ct = default) {
        await CA(_runtime.RunLifecycleAsync(async opCt => {
            var (txId, sw) = (BeginTxLog("ActivateProfile", CustomOnlyProfileId), Stopwatch.StartNew());
            var (prevId, prevSel, prevPin, wasRun, wasSys) = (
                _store.ActiveSubId, _store.SelectedNode, _store.GetNodeOverride(), _runtime.ActiveOrIntended, _runtime.HasSystemProxy);
            if (Blank(prevId)) {
                EndTxLog(txId, "ActivateProfile", OperationResultStatus.Succeeded, sw.ElapsedMilliseconds);
                return;
            }
            string? SanitizeSelForCustomNodes() {
                if (Blank(prevSel) || prevSel is AutoGroup or SmartGroup or FallbackGroup || EqIc(prevSel, "direct")) return prevSel;
                var enabled = _store.ListCustomNodes().Where(static c => c.Enabled).ToList();
                var customProf = enabled.Count > 0 ? BuildEffectiveProfile(null, enabled) : null;
                return customProf?.Nodes.Any(n => Eq(n.Name, prevSel)) == true ? prevSel : AutoGroup;
            }
            var hasCustom = _store.HasEnabledCustomNodes();
            var nextSel = hasCustom ? SanitizeSelForCustomNodes() : AutoGroup;
            var pinForCustom = hasCustom && prevPin != null && Eq(prevPin.ProfileId, CustomOnlyProfileId) ? prevPin : null;
            if (!wasRun) {
                _store.CommitProfileActivation(null);
                if (!Eq(nextSel, _store.SelectedNode)) _store.CommitRoutingSelection(nextSel, pinForCustom, updateOverride: true);
                await CA(_runtime.CancelAuxLanesAsync());
                if (hasCustom) MarkSavedPendingStartIfStopped();
                else _applyTracker.ClearApplied();
                RaiseStateChanged();
                EndTxLog(txId, "ActivateProfile", OperationResultStatus.Succeeded, sw.ElapsedMilliseconds);
                return;
            }
            if (!hasCustom) {
                await CA(_runtime.CancelAuxLanesAsync());
                await CA(_runtime.StopUnlockedAsync(true));
                _store.CommitProfileActivation(null);
                _applyTracker.ClearApplied();
                RaiseStateChanged();
                EndTxLog(txId, "ActivateProfile", OperationResultStatus.Succeeded, sw.ElapsedMilliseconds);
                return;
            }
            PreparedKernelApply prepCustom;
            try {
                prepCustom = await CA(BuildPreparedApplyAsync(
                    null, Cfg, candidateSelectedNode: nextSel, candidatePinOverride: pinForCustom, useExplicitPin: true,
                    validateWithCore: _core.ResolveBinaryPath() != null, isPreCommitCandidate: true, ct: opCt, clearActiveSub: true));
            } catch (Exception ex) {
                EndTxLog(txId, "ActivateProfile",
                    ex is OperationCanceledException ? OperationResultStatus.Cancelled : OperationResultStatus.FailedWithoutChange,
                    sw.ElapsedMilliseconds, ex.Message);
                throw;
            }
            var prevHash = _store.GetSubscriptionMetadata(prevId)?.ConfigHash;
            await CA(ExecuteActivationTransactionUnlockedAsync(
                txId, sw, CustomOnlyProfileId, prevId, null, prevHash, null, false, prevPin, wasSys, prepCustom,
                "Superseded by verified deactivation to local nodes.",
                () => {
                    _store.CommitProfileActivation(null);
                    if (!Eq(nextSel, _store.SelectedNode)) _store.CommitRoutingSelection(nextSel, pinForCustom, updateOverride: true);
                },
                () => {
                    if (_store.GetSubscriptionMetadata(prevId) != null)
                        _store.CommitProfileActivation(prevId, clearIncompatibleOverride: false);
                    _store.CommitRoutingSelection(prevSel, prevPin, updateOverride: true);
                },
                opCt));
        }, ct));
    }
}
