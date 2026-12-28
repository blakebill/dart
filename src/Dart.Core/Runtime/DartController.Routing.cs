using System.Diagnostics;
using System.Net.NetworkInformation;
using Dart.Core.Converter;
using Dart.Core.Models;
using Dart.Core.Parsers;
using Dart.Core.Serialization;
using Dart.Core.Services;
using Dart.Core.Smart;
using Dart.Core.Storage;
using Dart.Core.SystemIntegration;
using static Dart.Core.Models.AppConstants;
using static Dart.Core.Models.Rt;
using Ccb = Dart.Core.Converter.CoreConfigBuilder;
using Fu = Dart.Core.Storage.FileUtils;
using Pgn = Dart.Core.Parsers.PolicyGroupNormalizer;

namespace Dart.Core.Runtime;

public sealed partial class DartController {
    public bool HasCustomMainConfig => HasText(Cfg.MainConfigYaml);
    public string GetMainConfigEditorContent() => Ccb.BuildMainConfigEditorText(Cfg);

    private static void CopyMainConfigSettings(AppSettings src, AppSettings dst) {
        dst.MainConfigYaml = src.MainConfigYaml;
        dst.MixedPort = src.MixedPort;
        dst.AllowLan = src.AllowLan;
        dst.BindAddress = src.BindAddress;
        dst.ClashMode = src.ClashMode;
        dst.LogLevel = src.LogLevel;
        dst.EnableIpv6 = src.EnableIpv6;
        dst.EnableTun = src.EnableTun;
        dst.TunStack = src.TunStack;
        dst.TunMtu = src.TunMtu;
        dst.TunAutoRoute = src.TunAutoRoute;
        dst.TunStrictRoute = src.TunStrictRoute;
        dst.TunAutoDetectInterface = src.TunAutoDetectInterface;
        dst.TunDnsHijack = src.TunDnsHijack;
    }

    private static HydratedSubscription CreateSyntheticMainConfigValidationProfile() => new() {
        Id = "__main_config_validate__", Name = "MainConfigValidation", Format = "clash",
        Nodes = [new ProxyNode { Name = "validate-node", Type = "socks5", Server = "127.0.0.1", Port = 1080 }]
    };

    public Task SaveMainConfigYamlAsync(string rawYaml, CancellationToken ct = default) {
        var preCheck = Cfg.Clone();
        Ccb.ValidateAndApplyMainConfigToSettings(rawYaml, preCheck, IsEn);
        try { AppStore.ValidateSettingsCandidate(preCheck); } catch (ArgumentException ex) { throw new InvalidDataException(ex.Message, ex); }
        return RunLifecycleAsync(async opCt => {
            var prevS = Cfg;
            var candSettings = prevS.Clone();
            Ccb.ValidateAndApplyMainConfigToSettings(rawYaml, candSettings, IsEn);
            try { AppStore.ValidateSettingsCandidate(candSettings); } catch (ArgumentException ex) { throw new InvalidDataException(ex.Message, ex); }
            if (ActiveOrIntended) await CA(_runtime.CancelAuxLanesAsync());
            PreparedKernelApply? prepCand = null;
            string candidateYaml;
            if (GetEffectiveActiveProfileId() != null) {
                prepCand = await CA(BuildPreparedApplyAsync(
                    null, candSettings, validateWithCore: false, isPreCommitCandidate: true, ct: opCt));
                candidateYaml = prepCand.Built.Yaml;
            } else {
                candidateYaml = _activation.BuildConfigCore(
                    CreateSyntheticMainConfigValidationProfile(), candSettings, null, [], []).Yaml;
            }
            if (!ElevatedTunHelperServer.ValidateSafeServiceConfigYaml(candidateYaml, out _, out var svcErr))
                throw new InvalidDataException(Msg(
                    $"Main configuration safety check failed: {svcErr}",
                    $"主配置安全校验失败：{svcErr}"));
            if (Core.ResolveBinaryPath() != null) {
                var (ok, output) = await CA(Core.ValidateConfigYamlAsync(candidateYaml, opCt));
                if (!ok) {
                    var det = HasText(output) ? output.Trim() : Msg("Core rejected configuration.", "内核拒绝了该配置。");
                    throw new InvalidDataException(Msg(
                        $"Core configuration validation failed: {det}",
                        $"内核配置校验失败：{det}"));
                }
            }
            await CA(CommitAndApplyMainConfigUnlockedAsync(prevS, candSettings, prepCand, copyAllMainFields: true, opCt));
        }, ct);
    }

    public Task ResetMainConfigYamlAsync(CancellationToken ct = default) => RunLifecycleAsync(async opCt => {
        var prevS = Cfg;
        if (Blank(prevS.MainConfigYaml)) return;
        var candSettings = prevS.Clone();
        candSettings.MainConfigYaml = null;
        if (ActiveOrIntended) await CA(_runtime.CancelAuxLanesAsync());
        PreparedKernelApply? prepCand = ActiveOrIntended && GetEffectiveActiveProfileId() != null
            ? await CA(BuildPreparedApplyAsync(null, candSettings, validateWithCore: false, isPreCommitCandidate: true, ct: opCt))
            : null;
        await CA(CommitAndApplyMainConfigUnlockedAsync(prevS, candSettings, prepCand, copyAllMainFields: false, opCt));
    }, ct);

    public bool HasGlobalProfileMerge => HasText(Cfg.GlobalProfileMergeYaml);

    public string GetGlobalProfileMergeEditorContent() =>
        HasText(Cfg.GlobalProfileMergeYaml) ? Cfg.GlobalProfileMergeYaml! : Ccb.BuildProfileOverrideTemplate(IsEn, isGlobal: true);

    public string GetProfileOverrideEditorContent(string profileId) {
        var meta = Store.GetSubscriptionMetadata(profileId);
        return HasText(meta?.OverrideYaml) ? meta!.OverrideYaml! : Ccb.BuildProfileOverrideTemplate(IsEn, isGlobal: false);
    }

    public Task SaveGlobalProfileMergeYamlAsync(string rawYaml, CancellationToken ct = default) {
        var normalized = Ccb.ValidateProfileMergeYaml(rawYaml, IsEn);
        var preCheck = Cfg.Clone();
        preCheck.GlobalProfileMergeYaml = normalized;
        try { AppStore.ValidateSettingsCandidate(preCheck); } catch (ArgumentException ex) { throw new InvalidDataException(ex.Message, ex); }
        return RunLifecycleAsync(async opCt => {
            var prevS = Cfg;
            var candSettings = prevS.Clone();
            candSettings.GlobalProfileMergeYaml = normalized;
            try { AppStore.ValidateSettingsCandidate(candSettings); } catch (ArgumentException ex) { throw new InvalidDataException(ex.Message, ex); }
            if (ActiveOrIntended) await CA(_runtime.CancelAuxLanesAsync());
            PreparedKernelApply? prepCand = null;
            string candidateYaml;
            if (GetEffectiveActiveProfileId() != null) {
                var effProf = GetEffectiveActiveProfile();
                if (effProf != null)
                    _ = Ccb.ApplyProfileMergeLayers(effProf, normalized, effProf.OverrideYaml, IsEn, strictReferenceValidation: true);
                prepCand = await CA(BuildPreparedApplyAsync(
                    null, candSettings, validateWithCore: Core.ResolveBinaryPath() != null, isPreCommitCandidate: true, ct: opCt));
                candidateYaml = prepCand.Built.Yaml;
            } else {
                var synthetic = CreateSyntheticMainConfigValidationProfile();
                _ = Ccb.ApplyProfileMergeLayers(synthetic, normalized, null, IsEn, strictReferenceValidation: true);
                candidateYaml = _activation.BuildConfigCore(synthetic, candSettings, null, [], []).Yaml;
                if (Core.ResolveBinaryPath() != null) {
                    var (ok, output) = await CA(Core.ValidateConfigYamlAsync(candidateYaml, opCt));
                    if (!ok) {
                        var det = HasText(output) ? output.Trim() : Msg("Core rejected configuration.", "内核拒绝了该配置。");
                        throw new InvalidDataException(Msg(
                            $"Core configuration validation failed: {det}",
                            $"内核配置校验失败：{det}"));
                    }
                }
            }
            if (!ElevatedTunHelperServer.ValidateSafeServiceConfigYaml(candidateYaml, out _, out var svcErr))
                throw new InvalidDataException(Msg(
                    $"Global profile merge safety check failed: {svcErr}",
                    $"全局配置覆写安全校验失败：{svcErr}"));
            if (!ActiveOrIntended || prepCand == null) {
                Store.UpdateSettings(x => x.GlobalProfileMergeYaml = normalized);
                NotifySavedPendingStart();
                return;
            }
            var (wasRun, wasSys) = (ActiveOrIntended, HasSysProxy);
            await CA(ApplyCandidateSettingsUnlockedAsync(
                prepCand, wasRun, wasSys, preserveSys: null, closeConns: false,
                () => { Store.UpdateSettings(x => x.GlobalProfileMergeYaml = normalized); return true; },
                () => IsCoreRunning || wasRun || _runtime.LastHotReloadOutcomeUnknown,
                () => Store.UpdateSettings(x => x.GlobalProfileMergeYaml = prevS.GlobalProfileMergeYaml),
                () => prevS,
                "Global profile merge rollback failed", "全局配置覆写回滚失败",
                "Global profile merge apply failed and was rolled back.", "全局配置覆写应用失败，已自动回滚。",
                opCt));
        }, ct);
    }

    public Task ResetGlobalProfileMergeYamlAsync(CancellationToken ct = default) => RunLifecycleAsync(async opCt => {
        var prevS = Cfg;
        if (Blank(prevS.GlobalProfileMergeYaml)) return;
        var candSettings = prevS.Clone();
        candSettings.GlobalProfileMergeYaml = null;
        if (ActiveOrIntended) await CA(_runtime.CancelAuxLanesAsync());
        PreparedKernelApply? prepCand = ActiveOrIntended && GetEffectiveActiveProfileId() != null
            ? await CA(BuildPreparedApplyAsync(null, candSettings, validateWithCore: false, isPreCommitCandidate: true, ct: opCt))
            : null;
        if (!ActiveOrIntended || prepCand == null) {
            Store.UpdateSettings(x => x.GlobalProfileMergeYaml = null);
            NotifySavedPendingStart();
            return;
        }
        var (wasRun, wasSys) = (ActiveOrIntended, HasSysProxy);
        await CA(ApplyCandidateSettingsUnlockedAsync(
            prepCand, wasRun, wasSys, preserveSys: null, closeConns: false,
            () => { Store.UpdateSettings(x => x.GlobalProfileMergeYaml = null); return true; },
            () => IsCoreRunning || wasRun || _runtime.LastHotReloadOutcomeUnknown,
            () => Store.UpdateSettings(x => x.GlobalProfileMergeYaml = prevS.GlobalProfileMergeYaml),
            () => prevS,
            "Global profile merge reset rollback failed", "重置全局配置覆写回滚失败",
            "Global profile merge reset failed and was rolled back.", "重置全局配置覆写失败，已自动回滚。",
            opCt));
    }, ct);

    public Task SaveProfileOverrideYamlAsync(string profileId, string rawYaml, CancellationToken ct = default) {
        var normalized = Ccb.ValidateProfileMergeYaml(rawYaml, IsEn);
        return RunLifecycleAsync(async opCt => {
            var sub = Store.GetSubscription(profileId) ?? throw new KeyNotFoundException("Subscription not found.");
            var curSettings = Cfg;
            var cand = sub.Clone(includeRaw: false);
            cand.OverrideYaml = normalized;
            _ = Ccb.ApplyProfileMergeLayers(cand, curSettings.GlobalProfileMergeYaml, normalized, IsEn, strictReferenceValidation: true);
            var prepCand = await CA(BuildPreparedApplyAsync(
                cand, curSettings, validateWithCore: Core.ResolveBinaryPath() != null, isPreCommitCandidate: true, ct: opCt));
            if (!ElevatedTunHelperServer.ValidateSafeServiceConfigYaml(prepCand.Built.Yaml, out _, out var svcErr))
                throw new InvalidDataException(Msg(
                    $"Profile override safety check failed: {svcErr}",
                    $"配置覆写安全校验失败：{svcErr}"));

            var isActiveAndRunning = Eq(Store.ActiveSubId, profileId) && ActiveOrIntended;
            if (!isActiveAndRunning) {
                Store.SetSubscriptionOverrideYaml(profileId, normalized);
                NotifySavedPendingStart();
                return;
            }
            var (wasSys, reqSeq) = (HasSysProxy, _applyTracker.NextRequestSeq());
            var prevOverride = sub.OverrideYaml;
            var storeUpdated = false;
            try {
                await CA(_runtime.CancelAuxLanesAsync());
                var appliedTicket = await CA(_runtime.ReloadOrRestartCandidateUnlockedAsync(
                    prepCand, opCt, null, closeConns: false, reqSeq: reqSeq, confirmApplied: false));
                opCt.ThrowIfCancellationRequested();
                Store.SetSubscriptionOverrideYaml(profileId, normalized);
                storeUpdated = true;
                await CA(ConfirmAppliedTicketAsync(appliedTicket, completePendingRecovery: true, opCt));
                RaiseStateChanged();
            } catch (Exception primaryEx) {
                if (_runtime.ShuttingDown) throw;
                if (storeUpdated) Try(() => Store.SetSubscriptionOverrideYaml(profileId, prevOverride));
                await CA(_activation.CompensateActiveKernelUnlockedAsync(
                    null, curSettings, wasSys, primaryEx, jTxId: null));
                throw;
            }
        }, ct);
    }

    private async Task ApplyCandidateSettingsUnlockedAsync(
        PreparedKernelApply prepCand, bool wasRun, bool wasSys, bool? preserveSys, bool closeConns,
        Func<bool> applyStore, Func<bool> needsKernelRollback, Action rollbackStore,
        Func<AppSettings> buildPrevSettings, string rollbackFailEn, string rollbackFailZh,
        string rolledBackEn, string rolledBackZh, CancellationToken opCt) {
        var reqSeq = _applyTracker.NextRequestSeq();
        var (kernelSwitched, storeUpdated) = (false, false);
        try {
            var appliedTicket = await CA(_runtime.ReloadOrRestartCandidateUnlockedAsync(
                prepCand, opCt, preserveSys, closeConns: closeConns, reqSeq: reqSeq, confirmApplied: false));
            kernelSwitched = true;
            opCt.ThrowIfCancellationRequested();
            storeUpdated = applyStore();
            await CA(ConfirmAppliedTicketAsync(appliedTicket, completePendingRecovery: true, opCt));
            RaiseStateChanged();
        } catch (Exception primaryEx) {
            if (_runtime.ShuttingDown) throw;
            Exception? recEx = null;
            if (storeUpdated) {
                try { rollbackStore(); } catch (Exception ex) { recEx = ex; }
            }
            var rolledKernel = false;
            if (recEx == null && (kernelSwitched || needsKernelRollback())) {
                using var recCts = CreateRecoveryCts(15_000);
                try {
                    var prepPrev = await CA(BuildPreparedApplyAsync(null, buildPrevSettings(), ct: recCts.Token));
                    if (IsCoreRunning) {
                        await CA(_runtime.ReloadOrRestartCandidateUnlockedAsync(
                            prepPrev, recCts.Token, wasSys, allowHotReloadWithPreserve: true, completePendingRecovery: false));
                    } else if (wasRun) {
                        await CA(_runtime.StartCandidateUnlockedAsync(prepPrev, recCts.Token, wasSys, completePendingRecovery: false));
                    }
                    rolledKernel = true;
                } catch (Exception ex) { recEx = ex; }
            }
            if (recEx != null) {
                var errMsg = Msg($"{rollbackFailEn}: {recEx.Message}", $"{rollbackFailZh}：{recEx.Message}");
                throw FailWithRecoveryRequired(RuntimeConsistencyState.RecoveryRequired, errMsg, primaryEx, recEx);
            }
            if (rolledKernel) _applyTracker.MarkRolledBack(Msg(rolledBackEn, rolledBackZh));
            RaiseStateChanged();
            throw;
        }
    }

    private async Task CommitAndApplyMainConfigUnlockedAsync(
        AppSettings prevS, AppSettings candSettings, PreparedKernelApply? prepCand,
        bool copyAllMainFields, CancellationToken opCt) {
        void ApplyStore(AppSettings src) => Store.UpdateSettings(x => {
            if (copyAllMainFields) CopyMainConfigSettings(src, x);
            else x.MainConfigYaml = src.MainConfigYaml;
        });
        if (!ActiveOrIntended || prepCand == null) {
            ApplyStore(candSettings);
            NotifySavedPendingStart();
            return;
        }
        var (wasRun, wasSys) = (ActiveOrIntended, HasSysProxy);
        if (candSettings.EnableTun && !prevS.EnableTun) {
            await CA(Core.EnsureElevatedTunHelperAsync(candSettings.Language, opCt));
            opCt.ThrowIfCancellationRequested();
        }
        bool? preserveSys = prevS.EnableTun && !candSettings.EnableTun ? candSettings.AutoSetSystemProxy : null;
        await CA(ApplyCandidateSettingsUnlockedAsync(
            prepCand, wasRun, wasSys, preserveSys, closeConns: false,
            () => { ApplyStore(candSettings); return true; },
            () => IsCoreRunning || wasRun || _runtime.LastHotReloadOutcomeUnknown,
            () => ApplyStore(prevS),
            () => prevS,
            "Main configuration rollback failed", "主配置回滚失败",
            "Main configuration apply failed and was rolled back.", "主配置应用失败，已自动回滚。",
            opCt));
    }
    private async Task RecoverRunningCoreAfterRollbackAsync(Exception primaryEx, string label) {
        Exception? recEx = null;
        if (!_runtime.ShuttingDown && ActiveOrIntended) {
            using var recCts = CreateRecoveryCts(15_000);
            try {
                if (IsCoreRunning) await CA(RestartCoreIfRunningAsync(recCts.Token));
                else await CA(StartCoreAsync(recCts.Token));
            } catch (Exception ex) { recEx = ex; }
        }
        if (recEx != null) {
            var errMsg = Msg($"Failed to restore core after rolling back {label}: {recEx.Message}",
                $"回滚{label}后恢复内核运行失败：{recEx.Message}");
            throw FailWithRecoveryRequired(RuntimeConsistencyState.RecoveryRequired, errMsg, primaryEx, recEx);
        }
        _applyTracker.MarkRolledBack(null);
        RaiseStateChanged();
    }


    private async Task<LiveRoutingCommitResult> ApplyLiveRoutingWithRollbackAsync(
        Func<long> readRevision, Func<CancellationToken, Task<bool>> applyLiveApiAsync, Action commitStore,
        Func<CancellationToken, Task> rollbackLiveApiAsync, Func<ConfigInputSnapshot, ConfigInputSnapshot> mutateAppliedSnapshot,
        CancellationToken opCt, Action? afterConfirm = null) {
        var (gen, revBefore) = (CurrentCoreGeneration, readRevision());
        var applied = await CA(applyLiveApiAsync(opCt));
        opCt.ThrowIfCancellationRequested();
        if (!applied) return LiveRoutingCommitResult.NotApplied;
        if (!IsSameRunningGeneration(gen)) return LiveRoutingCommitResult.StaleGeneration;
        try {
            commitStore();
        } catch {
            if (!opCt.IsCancellationRequested && readRevision() == revBefore && IsSameRunningGeneration(gen)) {
                using var recCts = CreateRecoveryCts(5_000);
                await CA(rollbackLiveApiAsync(recCts.Token));
            }
            throw;
        }
        ConfirmLivePatch(gen, mutateAppliedSnapshot);
        afterConfirm?.Invoke();
        RaiseStateChanged();
        return LiveRoutingCommitResult.Committed;
    }

    public async Task SetClashModeAsync(string nextMode, CancellationToken ct = default) {
        void SetMode(string m) => SetCfg(s => s.ClashMode = m);
        if (!Store.CurrentClashMode.Equals("block", IC) && !nextMode.Equals("block", IC)) {
            var escalate = await CA(_runtime.RunRoutingAsync(async opCt => {
                var prev = Store.CurrentClashMode;
                if (prev.Equals(nextMode, IC)) return false;
                if (prev.Equals("block", IC)) return true;
                if (!IsCoreRunning) {
                    SetMode(nextMode);
                    NotifySavedPendingStart();
                    return false;
                }
                try {
                    await CA(ApplyLiveRoutingWithRollbackAsync(
                        () => Store.SettingsRevision,
                        async t => { await CA(_runtime.PatchModeAsync(nextMode, t, selectGlobalProxy: true)); return true; },
                        () => SetMode(nextMode),
                        t => TryAsync(() => _runtime.PatchModeAsync(prev, t)),
                        MutateSettingsSnap(s => s.ClashMode = nextMode), opCt));
                    return false;
                } catch (OperationCanceledException) { throw; } catch { RaiseStateChanged(); throw; }
            }, ct));
            if (!escalate) return;
        }
        await CA(RunLifecycleAsync(async opCt => {
            await CA(_runtime.CancelRoutingLaneAsync());
            var prev = Store.CurrentClashMode;
            if (prev.Equals(nextMode, IC)) return;
            var (wasRun, wasSys) = (ActiveOrIntended, HasSysProxy);
            if (!wasRun) {
                SetMode(nextMode);
                NotifySavedPendingStart();
                return;
            }
            var candS = Cfg;
            candS.ClashMode = nextMode;
            var prepCand = await CA(BuildPreparedApplyAsync(null, candS, isPreCommitCandidate: true, ct: opCt));
            await CA(ApplyCandidateSettingsUnlockedAsync(
                prepCand, wasRun, wasSys, preserveSys: null, closeConns: nextMode.Equals("block", IC),
                () => { SetMode(nextMode); return true; },
                () => Core.IsRunning || !EqIc(AppliedClashMode, prev) || _runtime.LastHotReloadOutcomeUnknown,
                () => { if (!EqIc(Store.CurrentClashMode, prev)) SetMode(prev); },
                () => { var prevS = Cfg; prevS.ClashMode = prev; return prevS; },
                "Clash mode switch rollback failed", "模式切换回滚失败",
                "Clash mode switch failed and was rolled back.", "代理模式切换失败，已自动回滚。",
                opCt));
        }, ct));
    }

    private static bool IsCustomNodeSelection(HydratedSubscription? prof, string? sel) =>
        HasText(sel) && prof?.Nodes.Any(n => n != null && HasText(n.CustomNodeId) && Eq(n.Name, sel)) == true;
    public bool IsLocalNodeTakeoverActive() =>
        !Store.CurrentUseBuiltinRules && _activation.IsActiveProfileLocalNodeTakeover(Store.SelectedNode);

    public Task SelectNodeAsync(string nodeOrGroupName, CancellationToken ct = default) => RunRoutingOrRestartAsync(async opCt => {
        opCt.ThrowIfCancellationRequested();
        var prevPin = Store.GetNodeOverride();
        var nextPin = prevPin != null && nodeOrGroupName is GAuto or GSmart && prevPin.Group != nodeOrGroupName
            ? new ManagedNodeOverride { Name = prevPin.Name, Group = nodeOrGroupName, ProfileId = prevPin.ProfileId } : prevPin;
        var updatePin = !ReferenceEquals(nextPin, prevPin);
        var takeoverChanged = false;
        if (!Store.CurrentUseBuiltinRules && !Eq(Store.SelectedNode, nodeOrGroupName)
            && _activation.GetActiveProfileTakeoverCustomNodeNames() is { } customNames) {
            var curIsCustom = HasText(Store.SelectedNode) && customNames.Contains(Store.SelectedNode!);
            var nextIsCustom = HasText(nodeOrGroupName) && customNames.Contains(nodeOrGroupName);
            takeoverChanged = curIsCustom != nextIsCustom;
        }
        if (!IsCoreRunning) {
            Store.CommitRoutingSelection(nodeOrGroupName, nextPin, updatePin);
            SignalWake(ref _sweepWake);
            if (ActiveOrIntended && ((nodeOrGroupName == GFallback && _runtime.FallbackDirty) || takeoverChanged)) return true;
            MarkSavedPendingStartIfStopped();
            RaiseStateChanged();
            return false;
        }
        if ((ActiveOrIntended && nodeOrGroupName == GFallback && _runtime.FallbackDirty) || takeoverChanged) {
            Store.CommitRoutingSelection(nodeOrGroupName, nextPin, updatePin);
            SignalWake(ref _sweepWake);
            return true;
        }
        var prevSel = Store.SelectedNode;
        await CA(ApplyLiveRoutingWithRollbackAsync(
            () => Store.SelectionRevision,
            async t => {
                if (updatePin && nextPin != null) await CA(SelectProxySafeAsync(nextPin.Group, nextPin.Name, t, true));
                await CA(SelectProxySafeAsync(GProxy, nodeOrGroupName, t));
                return true;
            },
            () => Store.CommitRoutingSelection(nodeOrGroupName, nextPin, updatePin),
            async t => {
                if (HasText(prevSel)) await CA(TryAsync(() => SelectProxySafeAsync(GProxy, prevSel, t, true)));
                if (updatePin && prevPin != null) await CA(TryAsync(() => SelectProxySafeAsync(prevPin.Group, prevPin.Name, t, true)));
            },
            snap => snap.WithMutatedFields(selectedNode: nodeOrGroupName, nodeOverride: nextPin, replaceNodeOverride: updatePin),
            opCt,
            afterConfirm: () => {
                SignalWake(ref _sweepWake);
                var lct = LoopCt;
                if (nodeOrGroupName == GAuto) _ = Task.Run(() => RunAutoSweepAsync(false, lct), lct);
                else if (nodeOrGroupName == GSmart) _ = Task.Run(() => TryAsync(() => GetSmartInspectAsync(32, lct)), lct);
            }));
        return false;
    }, ct, true);

    public async Task<bool> SetActiveProfileFallbackNodesAsync(
        IReadOnlyList<FallbackNodeEntry>? entries, CancellationToken ct = default) {
        if (Blank(Store.ActiveSubId)) return false;
        Store.SetSubscriptionFallbackNodes(Store.ActiveSubId, entries);
        if (Core.IsRunning) {
            if (Eq(Store.SelectedNode, GFallback)) { await CA(RestartCoreIfRunningAsync(ct)); return true; }
            _runtime.FallbackDirty = true;
        } else MarkSavedPendingStartIfStopped();
        RaiseStateChanged();
        return false;
    }
    private Task<bool> MutateFallbackAsync(ProxyNode node, Action<List<FallbackNodeEntry>, string> mutate, CancellationToken ct) {
        List<FallbackNodeEntry> list = [];
        if (GetEffectiveActiveProfile() is { } prof) {
            var byName = new Dictionary<string, ProxyNode>(ScOrd);
            foreach (var n in prof.Nodes) byName.TryAdd(n.Name, n);
            foreach (var name in Ccb.ResolveCustomFallbackNames(prof)) {
                list.Add(new() {
                    Name = name, Fingerprint = byName.TryGetValue(name, out var m) ? ModelFingerprints.NodeFingerprint(m) : null
                });
            }
        }
        mutate(list, ModelFingerprints.NodeFingerprint(node));
        return SetActiveProfileFallbackNodesAsync(list, ct);
    }
    private static bool MatchesFb(FallbackNodeEntry e, ProxyNode n, string fp) =>
        Eq(e.Name, n.Name) || (fp.Length > 0 && Eq(e.Fingerprint, fp));
    public Task<bool> SetFallbackPrimaryNodeAsync(ProxyNode node, CancellationToken ct = default) => MutateFallbackAsync(node,
        (l, fp) => {
            l.RemoveAll(e => MatchesFb(e, node, fp));
            l.Insert(0, new() { Name = node.Name, Fingerprint = fp });
        }, ct);
    public Task<bool> AddFallbackBackupNodeAsync(ProxyNode node, CancellationToken ct = default) => MutateFallbackAsync(node,
        (l, fp) => { if (!l.Any(e => MatchesFb(e, node, fp))) l.Add(new() { Name = node.Name, Fingerprint = fp }); }, ct);
    public Task<bool> RemoveFallbackNodeAsync(ProxyNode node, CancellationToken ct = default) =>
        MutateFallbackAsync(node, (l, fp) => l.RemoveAll(e => MatchesFb(e, node, fp)), ct);

    public Task SetNodeOverrideAsync(string nodeName, CancellationToken ct = default) => RunRoutingOrRestartAsync(async opCt => {
        opCt.ThrowIfCancellationRequested();
        var (outer, prevPin) = (Store.SelectedNode, Store.GetNodeOverride());
        var grp = outer == GAuto ? GAuto : GSmart;
        var nextPin = new ManagedNodeOverride { Name = nodeName, Group = grp, ProfileId = GetEffectiveActiveProfileId() ?? "" };
        var changedOuter = outer is not (GAuto or GSmart);
        var leavingLocal = changedOuter && !Store.CurrentUseBuiltinRules
            && _activation.IsActiveProfileLocalNodeTakeover(outer);
        if (!IsCoreRunning) {
            Store.SetNodeOverride(nextPin);
            _overrideFailStreak = 0;
            MarkSavedPendingStartIfStopped();
            RaiseStateChanged();
            return false;
        }
        if (leavingLocal) {
            Store.CommitRoutingSelection(grp, nextPin, updateOverride: true);
            _overrideFailStreak = 0;
            return true;
        }
        await CA(ApplyLiveRoutingWithRollbackAsync(
            () => Store.SelectionRevision,
            async t => {
                if (changedOuter) await CA(SelectProxySafeAsync(GProxy, grp, t));
                await CA(SelectProxySafeAsync(grp, nodeName, t));
                return true;
            },
            () => Store.CommitRoutingSelection(changedOuter ? grp : outer, nextPin, updateOverride: true),
            async t => {
                if (changedOuter && HasText(outer)) await CA(TryAsync(() => SelectProxySafeAsync(GProxy, outer, t, true)));
                if (prevPin != null) await CA(TryAsync(() => SelectProxySafeAsync(prevPin.Group, prevPin.Name, t, true)));
                else if (grp == GSmart) await CA(TryAsync(() => Api.UnpinSmartGroupAsync(GSmart, t)));
            },
            snap => snap.WithMutatedFields(selectedNode: changedOuter ? grp : null, nodeOverride: nextPin, replaceNodeOverride: true),
            opCt,
            afterConfirm: () => {
                _overrideFailStreak = 0;
                if (grp == GSmart) {
                    var lct = LoopCt;
                    _ = Task.Run(() => TryAsync(() => GetSmartInspectAsync(32, lct, forceRefresh: true)), lct);
                }
            }));
        return false;
    }, ct);
    public Task ClearNodeOverrideAsync(CancellationToken ct = default) => RunRoutingAsync(async opCt => {
        opCt.ThrowIfCancellationRequested();
        var gen = CurrentCoreGeneration;
        var prev = Store.GetNodeOverride();
        Store.SetNodeOverride(null);
        _overrideFailStreak = 0;
        if (!IsCoreRunning) { NotifySavedPendingStart(); return; }
        if (prev != null) {
            if (prev.Group == GAuto) await CA(RunAutoSweepAsync(true, opCt));
            else {
                await CA(TryAsync(() => Api.UnpinSmartGroupAsync(GSmart, opCt)));
                await CA(TryAsync(() => GetSmartInspectAsync(32, opCt, forceRefresh: true)));
            }
        }
        ConfirmLivePatch(gen, static snap => snap.WithMutatedFields(nodeOverride: null, replaceNodeOverride: true));
        RaiseStateChanged();
    }, ct);


    public Task<List<ProxyNode>> GetAllDisplayNodesAsync(CancellationToken ct = default) =>
        LoadDisplayNodesCoreAsync(null, swallowMergeError: false, ct);
    public Task<CustomNodeRecord> SaveCustomNodeAsync(CustomNodeRecord record, CancellationToken ct = default) =>
        _subNodes.SaveCustomNodeAsync(record, ct);
    public Task<List<CustomNodeRecord>> ImportCustomNodesAsync(
        string rawText, string defaultHostPortProto = "socks5", string? dialerProxy = null, CancellationToken ct = default) =>
        _subNodes.ImportCustomNodesAsync(rawText, defaultHostPortProto, dialerProxy, ct);
    public Task<CustomNodeImportResult> ImportCustomNodesWithDiagnosticsAsync(
        string rawText, string defaultHostPortProto = "socks5", string? dialerProxy = null, CancellationToken ct = default) =>
        _subNodes.ImportCustomNodesWithDiagnosticsAsync(rawText, defaultHostPortProto, dialerProxy, ct);
    public Task<bool> RemoveCustomNodeAsync(string id, CancellationToken ct = default) =>
        _subNodes.RemoveCustomNodeAsync(id, ct);
    public static string GenerateRandomProfileName(IReadOnlyCollection<string>? existingNames = null) =>
        SubscriptionNodeService.GenerateRandomProfileName(existingNames);
    public Task<HydratedSubscription> AddSubscriptionAsync(
        string? customName, string inputUrlOrText, CancellationToken ct = default, bool autoStartIfReady = false) =>
        _subNodes.AddSubscriptionAsync(customName, inputUrlOrText, ct, autoStartIfReady);
    public Task UpdateSubscriptionMetadataAsync(
        string id, string name, string url, int autoUpdateMinutes, bool updateViaProxy, CancellationToken ct = default) =>
        _subNodes.UpdateSubscriptionMetadataAsync(id, name, url, autoUpdateMinutes, updateViaProxy, ct);
    public Task<bool> RemoveSubscriptionAsync(string id, CancellationToken ct = default) =>
        _subNodes.RemoveSubscriptionAsync(id, ct);
    public Task<ProfileUpdateSummary> RefreshSubscriptionAsync(string id, CancellationToken ct = default) =>
        _subNodes.RefreshSubscriptionAsync(id, ct);
    public Task<HydratedSubscription> SaveRawSubscriptionContentAsync(
        string id, string rawContent, CancellationToken ct = default,
        string? expectedConfigHash = null, bool applyToRuntime = true) =>
        _subNodes.SaveRawSubscriptionContentAsync(id, rawContent, ct, expectedConfigHash, applyToRuntime);
    public Task RollbackSubscriptionAsync(string id, CancellationToken ct = default) =>
        _subNodes.RollbackSubscriptionAsync(id, ct);
    public Task<string?> RestoreSelectedBackupAsync(string token, CancellationToken ct = default) =>
        _backupRestore.RestoreSelectedBackupAsync(token, ct);
    public Task ActivateSubscriptionAsync(string id, CancellationToken ct = default) =>
        _activation.ActivateSubscriptionAsync(id, ct);
    public Task<ProfileActivationResult> ActivateSubscriptionWithResultAsync(string id, CancellationToken ct = default) =>
        _activation.ActivateSubscriptionWithResultAsync(id, ct);
    public Task DeactivateSubscriptionAsync(CancellationToken ct = default) =>
        _activation.DeactivateSubscriptionAsync(ct);

    private bool IsCoreRunningForPolicyView => IsCoreRunningOverrideForTest?.Invoke() ?? Core.IsRunning;
    private PolicyGroupsViewCacheKey CapturePolicyGroupsViewCacheKey(
        bool isRunning, IReadOnlyDictionary<string, ClashProxyState>? proxyStates) =>
        new(Store.GetStateVersionStamp(), Store.SettingsRevision, Store.CurrentUseBuiltinRules, isRunning, Store.SelectedNode, proxyStates);
    private static (List<PolicyGroup> Prep, List<PolicyGroup> Exp, Dictionary<string, string> Inferred) BuildPreparedGroups(
        HydratedSubscription sub, AppSettings s) {
        var names = sub.Nodes.Where(IsCompat).Select(static n => n.Name).ToList();
        var prep = Pgn.PrepareSourcePolicyGroups(sub.PolicyGroups, names, [.. sub.ClashProxyProviders.Keys]);
        var inf = Pgn.InferRuleGroupModes(prep, sub.ClashRules, sub.Name);
        return (prep, Pgn.ApplySourceGroupSelections(prep, names, s.RuleGroupSelections, inferredModes: inf), inf);
    }
    public List<PolicyGroupViewItem> GetCachedPolicyGroupsView() =>
        GetCachedPolicyGroupsViewCore(hasPreloadedProfile: false, preloadedProfile: null);
    internal List<PolicyGroupViewItem> GetCachedPolicyGroupsView(HydratedSubscription? preloadedProfile) =>
        GetCachedPolicyGroupsViewCore(hasPreloadedProfile: true, preloadedProfile: preloadedProfile);
    private List<PolicyGroupViewItem> GetCachedPolicyGroupsViewCore(
        bool hasPreloadedProfile, HydratedSubscription? preloadedProfile) {
        var isRunning = IsCoreRunningForPolicyView;
        var proxyStates = isRunning ? _lastProxyStates : null;
        var key = CapturePolicyGroupsViewCacheKey(isRunning, proxyStates);
        lock (_nodeCacheLock) {
            if (_cachedPolicyGroupsView != null && _cachedPolicyGroupsViewKey == key)
                return _cachedPolicyGroupsView;
        }
        List<PolicyGroupViewItem> built;
        if (key.UseBuiltinRules) {
            built = [];
        } else {
            var sub = hasPreloadedProfile ? preloadedProfile : GetEffectiveActiveProfile();
            var s = Cfg;
            built = sub != null && !s.UseBuiltinRules
                ? BuildPolicyGroupsViewCore(sub, s, BuildPreparedGroups(sub, s), proxyStates, isRunning)
                : [];
        }
        var postIsRunning = IsCoreRunningForPolicyView;
        var postProxyStates = postIsRunning ? _lastProxyStates : null;
        if (CapturePolicyGroupsViewCacheKey(postIsRunning, postProxyStates) == key) {
            lock (_nodeCacheLock) {
                _cachedPolicyGroupsView = built;
                _cachedPolicyGroupsViewKey = key;
            }
        }
        return built;
    }
    public async Task<List<PolicyGroupViewItem>> GetPolicyGroupsViewAsync(CancellationToken ct = default) {
        if (GetEffectiveActiveProfile() is not { } sub || Cfg is not { UseBuiltinRules: false } s) return [];
        var grp = BuildPreparedGroups(sub, s);
        IReadOnlyDictionary<string, ClashProxyState>? all = null;
        if (Core.IsRunning && grp.Exp.Count > 0) {
            if (await CA(Api.GetAllProxyStatesAsync(ct)) is { } fetched) all = _lastProxyStates = fetched;
            else {
                var eff = Ccb.BuildEffectiveOverrides(grp.Prep, s.RuleOverrides, sub.ClashRules, sub.Name, grp.Inferred);
                var map = new Dictionary<string, ClashProxyState>(grp.Exp.Count, ScOrd);
                foreach (var g in grp.Exp)
                    if (eff.GetValueOrDefault(g.Name, "source") == "source"
                        && await CA(Api.GetProxyGroupAsync(g.Name, ct)) is { } live) map[g.Name] = live;
                all = map;
            }
        }
        return BuildPolicyGroupsViewCore(sub, s, grp, all, IsCoreRunningForPolicyView);
    }
    private List<PolicyGroupViewItem> BuildPolicyGroupsViewCore(
        HydratedSubscription sub, AppSettings s,
        (List<PolicyGroup> Prep, List<PolicyGroup> Exp, Dictionary<string, string> Inferred) grp,
        IReadOnlyDictionary<string, ClashProxyState>? all, bool isRunning) {
        var eff = Ccb.BuildEffectiveOverrides(grp.Prep, s.RuleOverrides, sub.ClashRules, sub.Name, grp.Inferred);
        var localTakeover = sub.ClashRules.Count > 0 && IsCustomNodeSelection(sub, Store.SelectedNode);
        var items = new List<PolicyGroupViewItem>(grp.Exp.Count);
        foreach (var g in grp.Exp) {
            var ov = eff.GetValueOrDefault(g.Name, "source");
            var defOut = g.Type == "relay" && g.Members.Count > 0 ? string.Join(" → ", g.Members)
                : !string.IsNullOrEmpty(g.Default) ? g.Default : g.Members.FirstOrDefault() ?? GAuto;
            var curOut = ResolveOvOut(ov, defOut)!;
            if (isRunning && ov == "source" && g.Type != "relay" && all != null && all.TryGetValue(g.Name, out var live)
                && !string.IsNullOrEmpty(live.Now)) curOut = live.Now;
            if (localTakeover && curOut is not ("DIRECT" or "REJECT")) curOut = GProxy;
            items.Add(new() {
                Name = g.Name, Type = g.Type, OverrideMode = ov,
                Selectable = g.Type == "select", CurrentOutbound = curOut, Choices = g.Members
            });
        }
        return items;
    }
    private string ResolveSavedOutboundForPolicyGroup(string groupName, AppSettings s) {
        if (GetEffectiveActiveProfile() is { } sub
            && BuildPreparedGroups(sub, s).Exp.FirstOrDefault(g => Eq(g.Name, groupName)) is { } m
            && (m.Default ?? m.Members.FirstOrDefault()) is { Length: > 0 } ch) return MapOut(ch);
        return s.RuleGroupSelections.TryGetValue(groupName, out var saved) && HasText(saved) ? MapOut(saved) : GAuto;
    }
    public Task SetPolicyGroupOverrideAsync(string groupName, string mode, CancellationToken ct = default) =>
        RunRoutingOrRestartAsync(async opCt => {
            opCt.ThrowIfCancellationRequested();
            var prevS = Cfg;
            var hadPrev = prevS.RuleOverrides.TryGetValue(groupName, out var prevMode);
            if (!ActiveOrIntended) {
                SetCfg(x => x.RuleOverrides[groupName] = mode);
                MarkSavedPendingStartIfStopped();
                RaiseStateChanged();
                return false;
            }
            if (IsCoreRunning && _runtime.IsLiveRoutedSelectGroup(groupName)) {
                var candS = prevS.Clone();
                candS.RuleOverrides[groupName] = mode;
                var target = ResolveOvOut(mode, null) ?? ResolveSavedOutboundForPolicyGroup(groupName, candS);
                var res = await CA(ApplyLiveRoutingWithRollbackAsync(
                    () => Store.SettingsRevision,
                    t => SelectProxySafeAsync(groupName, target, t, true),
                    () => SetCfg(x => x.RuleOverrides[groupName] = mode),
                    t => {
                        var prevTarget = ResolveOvOut(hadPrev ? prevMode! : "source", null)
                            ?? ResolveSavedOutboundForPolicyGroup(groupName, prevS);
                        return TryAsync(() => SelectProxySafeAsync(groupName, prevTarget, t, true));
                    },
                    MutateSettingsSnap(x => x.RuleOverrides[groupName] = mode), opCt));
                if (res != LiveRoutingCommitResult.NotApplied) return false;
            }
            SetCfg(x => x.RuleOverrides[groupName] = mode);
            return true;
        }, ct);
    public Task SetPolicyGroupOutboundAsync(string groupName, string outbound, CancellationToken ct = default) =>
        RunRoutingOrRestartAsync(async opCt => {
            opCt.ThrowIfCancellationRequested();
            var prevS = Cfg;
            var hadPrev = prevS.RuleGroupSelections.TryGetValue(groupName, out var prevOut);
            if (!IsCoreRunning) {
                SetCfg(s => s.RuleGroupSelections[groupName] = outbound);
                if (_runtime.CoreIntended) return true;
                MarkSavedPendingStartIfStopped();
                RaiseStateChanged();
                return false;
            }
            var res = await CA(ApplyLiveRoutingWithRollbackAsync(
                () => Store.SettingsRevision,
                t => SelectProxySafeAsync(groupName, MapOut(outbound), t, true),
                () => SetCfg(s => s.RuleGroupSelections[groupName] = outbound),
                t => {
                    var revertOut = hadPrev && HasText(prevOut) ? MapOut(prevOut)
                        : ResolveSavedOutboundForPolicyGroup(groupName, prevS);
                    return TryAsync(() => SelectProxySafeAsync(groupName, revertOut, t, true));
                },
                MutateSettingsSnap(s => s.RuleGroupSelections[groupName] = outbound), opCt));
            if (res == LiveRoutingCommitResult.NotApplied) { SetCfg(s => s.RuleGroupSelections[groupName] = outbound); return true; }
            return false;
        }, ct, true);

    public Task<LocalRuleRecord> SaveLocalRuleAsync(LocalRuleRecord record, CancellationToken ct = default) =>
        _rules.SaveLocalRuleAsync(record, ct);
    public Task<bool> RemoveLocalRuleAsync(string id, CancellationToken ct = default) =>
        _rules.RemoveLocalRuleAsync(id, ct);
    public Task<HydratedCustomRuleSet> SaveRemoteRuleSetAsync(HydratedCustomRuleSet crs, CancellationToken ct = default) =>
        _rules.SaveRemoteRuleSetAsync(crs, ct);
    public Task<bool> RemoveRemoteRuleSetAsync(string id, CancellationToken ct = default) =>
        _rules.RemoveRemoteRuleSetAsync(id, ct);
    public Task<HydratedCustomRuleSet> AddRemoteRuleSetAsync(
        string? name, string url, string target, CancellationToken ct = default) =>
        _rules.AddRemoteRuleSetAsync(name, url, target, ct);
    public Task RefreshRemoteRuleSetAsync(string id, CancellationToken ct = default) =>
        _rules.RefreshRemoteRuleSetAsync(id, ct);
    public Task<string> AddQuickLocalRuleAsync(
        string matchType, string rawValue, string target, CancellationToken ct = default) =>
        _rules.AddQuickLocalRuleAsync(matchType, rawValue, target, ct);

}
