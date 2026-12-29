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
    private async Task<List<ProxyNode>> LoadDisplayNodesCoreAsync(
        long? requiredGen, bool swallowMergeError, CancellationToken ct) {
        var running = Core.IsRunning;
        var gen = requiredGen ?? (running ? CurrentCoreGeneration : 0);
        var (fullKey, baseNodes) = ($"{BaseNodesKey}|{running}", GetOrBuildBaseNodes());
        bool CanWriteCache() => requiredGen.HasValue
            ? IsSameRunningGeneration(requiredGen.Value) : (!running || IsSameRunningGeneration(gen));
        void WriteCachedNodes(List<ProxyNode> list) {
            lock (_nodeCacheLock) (_cachedNodes, _cachedNodesKey) = (list, fullKey);
        }
        if (baseNodes.Count == 0 && Store.ActiveSubId == null) {
            if (CanWriteCache()) WriteCachedNodes([]);
            return [];
        }
        if (running && Store.GetSubscriptionMetadata(Store.ActiveSubId) is { ProviderCount: > 0 }) {
            if (!CanWriteCache()) return baseNodes;
            var merged = swallowMergeError
                ? await CA(TryAsync(() => MergeProviderNodesAsync(baseNodes, false, ct)))
                : await CA(MergeProviderNodesAsync(baseNodes, false, ct));
            if (merged != null && CanWriteCache()) WriteCachedNodes(merged);
            return merged ?? baseNodes;
        }
        lock (_nodeCacheLock) {
            if (CanWriteCache() && (_cachedNodes == null || _cachedNodesKey != fullKey))
                (_cachedNodes, _cachedNodesKey) = (baseNodes, fullKey);
        }
        return baseNodes;
    }
    public async Task PrewarmLiveViewCachesAsync(CancellationToken ct = default) {
        if (!IsCoreRunning || Interlocked.CompareExchange(ref _prewarmInFlight, 1, 0) != 0) return;
        var gen = CurrentCoreGeneration;
        try {
            bool needNodes;
            lock (_nodeCacheLock) needNodes = _cachedNodes == null;
            var nodesTask = needNodes
                ? LoadDisplayNodesCoreAsync(gen, swallowMergeError: true, ct)
                : Task.CompletedTask;
            var dnsTask = IsSameRunningGeneration(gen) && LastDnsSnapshot == null
                ? PrewarmDnsAsync(gen, ct)
                : Task.CompletedTask;
            var smartTask = IsSameRunningGeneration(gen)
                ? TryAsync(() => GetSmartInspectAsync(32, ct))
                : Task.CompletedTask;
            await CA(Task.WhenAll(nodesTask, dnsTask, smartTask));
        } finally { Volatile.Write(ref _prewarmInFlight, 0); }

        async Task PrewarmDnsAsync(long expectedGen, CancellationToken token) {
            var dns = await CA(TryAsync(() => Api.GetDnsRecordsAsync(token)));
            if (dns != null && IsSameRunningGeneration(expectedGen)) LastDnsSnapshot = dns;
        }
    }
    private static Task<TOut[]> RunBoundedAsync<TIn, TOut>(
        IEnumerable<TIn> items, int max, CancellationToken ct, Func<TIn, Task<TOut>> fn) =>
        RuntimeService.RunBoundedAsync(items, max, ct, fn);
    private async Task CommitMutationAsync(bool restart, CancellationToken ct, bool stopIfNoActive = false) {
        SyncDesiredConfigVersion();
        if (!ActiveOrIntended) { NotifySavedPendingStart(); return; }
        if (!restart) { RaiseStateChanged(); return; }
        if (stopIfNoActive && GetEffectiveActiveProfileId() == null) { await CA(StopCoreAsync(true, ct)); return; }
        var reqSeq = _applyTracker.NextRequestSeq();
        var attempt = new ApplyAttemptRef { TargetCoreGen = CurrentCoreGeneration };
        try {
            await CA(RestartCoreIfRunningInternalAsync(ct, null, reqSeq, attempt));
        } catch (OperationSupersededException) { throw; } catch (OperationCanceledException) when (_runtime.ShuttingDown || ct.IsCancellationRequested) { throw; } catch (Exception ex) {
            var isUnknown = ex is RuntimeApplyUnknownException or TimeoutException;
            if (TryRecordApplyFailure(reqSeq, isUnknown, ex.Message, attempt.TargetCoreGen)) {
                Log($"Saved mutation not yet applied to runtime: {Toolbox.RedactForExport(ex.Message)}");
                if (HasText(LastConfigApplyMessage)) RaiseToast(LastConfigApplyMessage, true);
            }
            RaiseStateChanged();
        }
    }
    private Task<bool> SelectProxySafeAsync(string group, string target, CancellationToken ct, bool swallow = false) =>
        _runtime.SelectProxySafeAsync(group, target, ct, swallow);
    private Task RunRoutingOrRestartAsync(Func<CancellationToken, Task<bool>> work, CancellationToken ct, bool raiseAfter = false) =>
        _runtime.RunRoutingOrRestartAsync(work, t => RestartCoreIfRunningAsync(t), ct, raiseAfter);
    private Task<(string Name, int? PrimaryDelayMs, int? SecondaryDelayMs)[]> ProbeDualBatchAsync(
        IEnumerable<string> names, string url, int conc, Action<string, int?>? onTested, CancellationToken ct) =>
        RunBoundedAsync(names, conc, ct, async name => {
            var (p, s) = await CA(Api.TestNodeDelayDualAsync(name, url, true, ct));
            onTested?.Invoke(name, p ?? s);
            return (name, p, s);
        });
    private async Task<List<ProxyNode>> MergeProviderNodesAsync(
        IReadOnlyList<ProxyNode> baseNodes, bool routableOnly, CancellationToken ct) {
        var list = new List<ProxyNode>(baseNodes);
        await CA(TryAsync(async () => {
            var seen = list.Select(static n => n.Name).ToHashSet(ScOrd);
            foreach (var pn in await CA(Api.GetProviderNodesAsync(ct)))
                if (seen.Add(pn.Name) && (!routableOnly || IsTransitRoutable(pn))) list.Add(pn);
        }));
        return list;
    }
    internal Task<(HydratedSubscription Prof, BuiltCoreConfig Built, ConfigInputSnapshot InputSnapshot)>
        BuildPreparedCandidateConfigAsync(
            HydratedSubscription? candidateActiveSub, AppSettings? candidateSettings = null,
            string? candidateSelectedNode = null, ManagedNodeOverride? candidatePinOverride = null,
            bool useExplicitPin = false, bool validateWithCore = false, bool isPreCommitCandidate = false,
            CancellationToken ct = default) =>
        _activation.BuildPreparedCandidateConfigAsync(
            candidateActiveSub, candidateSettings, candidateSelectedNode, candidatePinOverride,
            useExplicitPin, validateWithCore, isPreCommitCandidate, ct);
    internal Task<(HydratedSubscription Prof, BuiltCoreConfig Built)> BuildValidatedCandidateConfigAsync(
        HydratedSubscription? candidateActiveSub, AppSettings? candidateSettings = null,
        string? candidateSelectedNode = null, bool validateWithCore = false, CancellationToken ct = default) =>
        _activation.BuildValidatedCandidateConfigAsync(
            candidateActiveSub, candidateSettings, candidateSelectedNode, validateWithCore, ct);
    private Task<PreparedKernelApply> BuildPreparedApplyAsync(
        HydratedSubscription? candidateActiveSub, AppSettings? candidateSettings = null,
        string? candidateSelectedNode = null, ManagedNodeOverride? candidatePinOverride = null,
        bool useExplicitPin = false, bool validateWithCore = false, bool isPreCommitCandidate = false,
        CancellationToken ct = default,
        System.Text.Json.JsonDocument? preParsedGlobalMergeDoc = null,
        System.Text.Json.JsonDocument? preParsedProfileOverrideDoc = null,
        bool strictReferenceValidation = false) =>
        _activation.BuildPreparedApplyAsync(
            candidateActiveSub, candidateSettings, candidateSelectedNode, candidatePinOverride,
            useExplicitPin, validateWithCore, isPreCommitCandidate, ct,
            preParsedGlobalMergeDoc: preParsedGlobalMergeDoc,
            preParsedProfileOverrideDoc: preParsedProfileOverrideDoc,
            strictReferenceValidation: strictReferenceValidation);
    private Task<PreparedKernelApply> BuildPreparedConfigAsync(CancellationToken ct) =>
        _activation.BuildPreparedConfigAsync(ct);

    public int? GetEffectiveNodeDelay(string? nodeName) =>
        Blank(nodeName) ? null : Api.GetCachedDelay(nodeName)
            ?? (PeekNodeQualities()?.TryGetValue(nodeName, out var q) == true ? q.DisplayDelay : null);

    public (int Reachable, int Total, bool Ready) GetAvailableNodesSummary(IReadOnlyList<ProxyNode> allNodes, bool running) {
        var total = allNodes.Count;
        if (!running || total == 0) return (0, total, false);
        var qualities = PeekNodeQualities();
        int routable = 0, probed = 0, reachable = 0;
        foreach (var n in allNodes) {
            bool has, ok;
            if (Api.TryGetSessionDelay(n.Name, out var d)) {
                has = true;
                ok = d is > 0;
            } else if (qualities?.TryGetValue(n.Name, out var q) == true
                && (!q.Alive || q.Samples > 0 || q.DisplayDelay is > 0)) {
                has = true;
                ok = q.Alive && (q.DisplayDelay is > 0 || q.Samples > 0);
            } else {
                has = ok = false;
            }
            if (ok) reachable++;
            if (IsRoutable(n)) {
                routable++;
                if (has) probed++;
            }
        }
        return (reachable, total, _initReachDone || (routable > 0 && probed >= routable));
    }


    private CoreRuntimeStatus BuildRuntimeStatusSnapshot(
        bool running, ConfigInputSnapshot desired, string? bin, string? ver, string? geoBk, int fgdGs, int fgdGi,
        bool geoDeg, int geoDegRules, int geoDegDns,
        string sel, string? resolved, string? autoNow, string? smartNow, string? fbNow) {
        var (s, hasFletch) = (desired.SettingsSnapshot, bin != null);
        var applySnap = _applyTracker.CaptureSnapshot(desired, IsCoreRunning);
        var rec = _recovery.CurrentSummary;
        var recMsg = rec.State == RecoveryHealthState.Healthy ? null : (IsEn ? rec.MessageEn : rec.MessageZh);
        var (combinedState, combinedMsg) = CombineConsistency(applySnap.State, applySnap.Message, rec);
        var caps = _runtime.Capabilities;
        return new() {
            Running = running, SystemProxyOn = _runtime.SystemProxyOn, TunOn = running && s.EnableTun, CoreInstalled = hasFletch,
            CoreVersion = ver, CoreBinaryPath = bin, KernelSmart = hasFletch, KernelSmartMode = hasFletch,
            TunStrictRouteSupported = caps.TunStrictRoute, TunAutoDetectInterfaceSupported = caps.TunAutoDetectInterface,
            ProxyIpVersionSupported = caps.ProxyIpVersion, GeodataBackend = geoBk,
            FgdGeositeCategories = fgdGs, FgdGeoipCategories = fgdGi, GeodataDegraded = geoDeg,
            GeodataDegradedRules = geoDegRules, GeodataDegradedDnsPolicies = geoDegDns,
            ClashMode = s.ClashMode, Selected = sel, ResolvedNode = resolved,
            AutoNow = autoNow, SmartNow = smartNow, FallbackNow = fbNow, NodeOverride = desired.NodeOverride?.Clone(),
            ActiveProfileId = desired.EffectiveProfileId, RuntimeState = FormatRuntimeState(RuntimeState),
            ConsistencyState = FormatConsistencyState(combinedState), CoreGeneration = CurrentCoreGeneration,
            AppliedProfileId = applySnap.AppliedProfileId, AppliedConfigHash = applySnap.AppliedConfigHash,
            AppliedClashMode = applySnap.AppliedClashMode, AppliedSelectedNode = applySnap.AppliedSelectedNode,
            ConsistencyMessage = combinedMsg, DesiredConfigVersion = applySnap.DesiredVersion,
            AppliedConfigVersion = applySnap.AppliedVersion, HasUnappliedChanges = applySnap.HasUnappliedChanges,
            ConfigApplyState = FormatConsistencyState(applySnap.State), ConfigApplyMessage = applySnap.Message,
            RecoveryState = FormatRecoveryHealthState(rec.State), PendingRecoveryCount = rec.PendingCount, RecoveryMessage = recMsg,
            PendingRecoveryItems = [.. rec.Items.Select(static i => new PendingRecoveryItem {
                TransactionId = i.TransactionId, OperationType = i.OperationType, Phase = i.Phase,
                ResourceId = i.ResourceId, Reason = i.Reason, CanRetry = i.CanRetry
            })],
            StartupIssueState = FormatStartupIssueKind(StartupIssueKind),
            StartupIssueMessage = StartupIssueMessage
        };
    }
    public CoreStartReadiness GetStartReadiness(bool bypassBinaryCache = false) =>
        _activation.GetStartReadiness(bypassBinaryCache);

    public CoreRuntimeStatus CaptureRuntimeStatusSnapshotSync() {
        var desired = CaptureCurrentDesiredSnapshot();
        var (running, bin, last) = (Core.IsRunning, Core.ResolveBinaryPath(), LastRuntimeStatus);
        var ver = (bin != null ? Core.GetCachedVersion() : null) ?? last?.CoreVersion;
        var prev = running ? last : null;
        var effSmartNow = running ? Smart.ResolveEffectiveSmartNow(prev?.SmartNow) : prev?.SmartNow;
        var effSel = prev?.Selected ?? desired.SelectedNode;
        var effResolved = running && effSel == GSmart ? effSmartNow : prev?.ResolvedNode;
        return BuildRuntimeStatusSnapshot(
            running, desired, bin, ver, prev?.GeodataBackend ?? last?.GeodataBackend,
            prev?.FgdGeositeCategories ?? 0, prev?.FgdGeoipCategories ?? 0,
            prev?.GeodataDegraded ?? false, prev?.GeodataDegradedRules ?? 0, prev?.GeodataDegradedDnsPolicies ?? 0,
            effSel, effResolved, prev?.AutoNow, effSmartNow, prev?.FallbackNow);
    }
    public bool HasCompletedFullGroupQueryForCurrentGeneration =>
        Core.IsRunning && Volatile.Read(ref _fullGroupQueryCompletedGen) == CurrentCoreGeneration;

    public bool ShouldQueryAllGroupsForRefresh(bool isNodesTab) =>
        isNodesTab || LastRuntimeStatus is not { Running: true }
        || (Core.IsRunning && !HasCompletedFullGroupQueryForCurrentGeneration);

    public async Task<FletchInfoResponse?> GetCachedFletchInfoAsync(CancellationToken ct = default) {
        if (!Core.IsRunning) return null;
        var gen = CurrentCoreGeneration;
        if (_cachedFletchInfo is { } cached && cached.Generation == gen) return cached.Info;
        var info = await CA(TryAsync(() => Api.GetFletchInfoAsync(ct)));
        if (info != null && Core.IsRunning && CurrentCoreGeneration == gen) {
            _cachedFletchInfo = new(gen, info);
            _runtime.SetCapabilities(FletchCapabilities.FromInfo(info));
        }
        return info;
    }

    public async Task<CoreRuntimeStatus> GetRuntimeStatusAsync(bool queryAllGroups = false, CancellationToken ct = default) {
        var (bin, running) = (Core.ResolveBinaryPath(), Core.IsRunning);
        var gen = running ? CurrentCoreGeneration : -1;
        var ver = bin != null ? Core.GetCachedVersion() : null;
        string? resolved = null, autoNow = null, smartNow = null, fbNow = null, geoBk = null;
        int fgdGs = 0, fgdGi = 0, geoDegRules = 0, geoDegDns = 0;
        var geoDeg = false;
        var sel = Store.SelectedNode ?? GAuto;
        if (running) {
            var infoTask = GetCachedFletchInfoAsync(ct);
            await CA(TryAsync(async () => {
                if (queryAllGroups) {
                    var completedFull = false;
                    if (await CA(Api.GetAllProxyStatesAsync(ct)) is { } all) {
                        _lastProxyStates = all;
                        completedFull = true;
                        if (all.TryGetValue(GProxy, out var gm) && !string.IsNullOrEmpty(gm.Now)) sel = gm.Now;
                        (autoNow, smartNow, fbNow) = (all.GetValueOrDefault(GAuto)?.Now,
                            all.GetValueOrDefault(GSmart)?.Now, all.GetValueOrDefault(GFallback)?.Now);
                    } else {
                        string[] gs = [GProxy, GAuto, GSmart, GFallback];
                        var r = await CA(Task.WhenAll(gs.Select(g => Api.GetProxyGroupAsync(g, ct))));
                        completedFull = r.Any(static x => x != null);
                        (sel, autoNow, smartNow, fbNow) = (r[0]?.Now ?? sel, r[1]?.Now, r[2]?.Now, r[3]?.Now);
                    }
                    if (completedFull && Core.IsRunning && CurrentCoreGeneration == gen)
                        Volatile.Write(ref _fullGroupQueryCompletedGen, gen);
                    resolved = sel switch { GAuto => autoNow, GSmart => smartNow, GFallback => fbNow, _ => sel };
                } else {
                    var predicted = LastRuntimeStatus is { Running: true, Selected: { Length: > 0 } prevSel } ? prevSel : sel;
                    ClashProxyState? proxyState, prefetched = null;
                    if (predicted is GAuto or GSmart or GFallback) {
                        var r = await CA(Task.WhenAll(Api.GetProxyGroupAsync(GProxy, ct), Api.GetProxyGroupAsync(predicted, ct)));
                        (proxyState, prefetched) = (r[0], r[1]);
                    } else {
                        proxyState = await CA(Api.GetProxyGroupAsync(GProxy, ct));
                    }
                    sel = proxyState?.Now ?? sel;
                    resolved = sel is GAuto or GSmart or GFallback
                        ? (sel == predicted ? prefetched : await CA(Api.GetProxyGroupAsync(sel, ct)))?.Now
                        : sel;
                    if (sel == GAuto) autoNow = resolved;
                    else if (sel == GSmart) smartNow = resolved;
                    else if (sel == GFallback) fbNow = resolved;
                }
            }));
            if (await CA(infoTask) is { } info) {
                (geoBk, fgdGs, fgdGi) = (info.GeodataBackend, info.FgdGeositeCategories, info.FgdGeoipCategories);
                (geoDeg, geoDegRules, geoDegDns) = (info.GeodataDegraded, info.GeodataDegradedRules, info.GeodataDegradedDnsPolicies);
                if (string.IsNullOrEmpty(ver) && !string.IsNullOrEmpty(info.Version)) ver = info.Version;
            }
        }
        if (!running) ClearLiveViewCaches();
        else {
            if (!queryAllGroups && LastRuntimeStatus is { Running: true } prev)
                (autoNow, smartNow, fbNow) = (autoNow ?? prev.AutoNow, smartNow ?? prev.SmartNow, fbNow ?? prev.FallbackNow);
            smartNow = Smart.ResolveEffectiveSmartNow(smartNow);
            if (sel == GSmart) resolved = smartNow;
        }
        var desired = CaptureCurrentDesiredSnapshot();
        return LastRuntimeStatus = BuildRuntimeStatusSnapshot(
            running, desired, bin, ver, geoBk, fgdGs, fgdGi, geoDeg, geoDegRules, geoDegDns,
            running ? sel : desired.SelectedNode, resolved, autoNow, smartNow, fbNow);
    }

    public Task StartCoreAsync(CancellationToken ct = default) => RunLifecycleAsync(opCt => StartCoreUnlockedAsync(opCt), ct);
    private async Task StartCoreUnlockedAsync(
        CancellationToken ct, bool? preserveSysProxy = null, long? reqSeq = null, ApplyAttemptRef? attemptRef = null) {
        if (_runtime.ShuttingDown) return;
        ct.ThrowIfCancellationRequested();
        var prepared = await CA(BuildPreparedConfigAsync(ct));
        var ticket = await CA(_runtime.StartCandidateUnlockedAsync(prepared, ct, preserveSysProxy, reqSeq: reqSeq, attemptRef: attemptRef));
        if (ticket != null || IsCoreRunning) ClearStartupIssue();
    }
    private ActiveSweepNodesSnapshot BuildMinimalSweepSnapshot(HydratedSubscription prof, List<ProxyNode> compat) => new(
        prof.Id,
        [.. SelectRoutable(compat).Select(static n => new ProxyNode {
            Name = n.Name, Type = n.Type, Server = n.Server, Port = n.Port, ProviderName = n.ProviderName
        })],
        prof.ClashProxyProviders.Count > 0);
    private async Task ApplyRunningProfileContextAsync(
        HydratedSubscription prof, AppSettings s, CancellationToken ct,
        ManagedNodeOverride? pinOverride = null, bool useExplicitPin = false) {
        Smart.ActivateContext(prof.Id);
        var active = prof.Nodes.Where(IsCompat).ToList();
        _activeSweepNodes = BuildMinimalSweepSnapshot(prof, active);
        var pin = useExplicitPin ? pinOverride : Store.GetNodeOverride();
        if (pin != null && !Eq(pin.ProfileId, prof.Id)) pin = null;
        if (pin != null) {
            await CA(SelectProxySafeAsync(pin.Group, pin.Name, ct, true));
            if (!_isDeepSleep) await CA(TryAsync(() => GetSmartInspectAsync(32, ct, forceRefresh: true)));
        } else {
            var snap = await CA(TryAsync(() => GetSmartInspectAsync(32, ct, forceRefresh: true)));
            if (!Blank(snap?.Preferred)) {
                await CA(TryAsync(() => Api.UnpinSmartGroupAsync(GSmart, ct)));
                await CA(TryAsync(() => GetSmartInspectAsync(32, ct, forceRefresh: true)));
            }
        }
        TrimIfDeepSleep(false);
    }
    public async Task<SmartInspectResponse?> GetSmartInspectAsync(
        int limit = 64, CancellationToken ct = default, bool forceRefresh = false) {
        if (!IsCoreRunning) return null;
        var lastMs = Volatile.Read(ref _lastSmartInspectMs);
        if (!forceRefresh && limit <= Volatile.Read(ref _lastSmartInspectLimit)
            && lastMs > 0 && Environment.TickCount64 - lastMs < 1_000L
            && PeekSmartInspect() is { } cached)
            return cached;
        var snap = await CA(Api.GetSmartInspectAsync(GSmart, limit, ct));
        if (snap != null) {
            Smart.UpdateFromKernelInspect(snap);
            Volatile.Write(ref _lastSmartInspectLimit, limit);
            Volatile.Write(ref _lastSmartInspectMs, Environment.TickCount64);
        }
        return snap;
    }
    public Task<HaloHealthResponse?> GetHaloHealthAsync(CancellationToken ct = default) =>
        !IsCoreRunning ? Task.FromResult<HaloHealthResponse?>(null) : Api.GetHaloHealthAsync(ct);
    public Task<HaloStatsResponse?> GetHaloStatsAsync(CancellationToken ct = default) =>
        !IsCoreRunning ? Task.FromResult<HaloStatsResponse?>(null) : Api.GetHaloStatsAsync(ct);
    public Task<HaloPerformanceResponse?> GetHaloPerformanceAsync(CancellationToken ct = default) =>
        !IsCoreRunning ? Task.FromResult<HaloPerformanceResponse?>(null) : Api.GetHaloPerformanceAsync(ct);
    public async Task<(
        NetworkDiagResult Result,
        SmartInspectResponse? Smart,
        HaloHealthResponse? HaloHealth,
        HaloStatsResponse? HaloStats,
        HaloPerformanceResponse? HaloPerformance)> RunNetworkDiagnosticsWithTelemetryAsync(
        CoreRuntimeStatus status, CancellationToken ct = default) {
        ct.ThrowIfCancellationRequested();
        static async Task<T?> SafeGet<T>(Func<Task<T?>> fn) where T : class {
            try { return await CA(fn()); } catch { return null; }
        }
        var diagTask = RunNetworkDiagnosticsOverrideForTest is { } diagOverride
            ? diagOverride(status.SystemProxyOn, ct)
            : Toolbox.RunNetworkDiagnosticsAsync(status.SystemProxyOn, ct);
        var hasHalo = status.Running && GetCachedDisplayNodes().Any(static n => EqIc(n.Type, "halo"));
        var smartTask = status.Running
            ? SafeGet(() => GetSmartInspectAsync(16, ct))
            : Task.FromResult<SmartInspectResponse?>(null);
        var haloHealthTask = hasHalo
            ? SafeGet(() => GetHaloHealthAsync(ct))
            : Task.FromResult<HaloHealthResponse?>(null);
        var haloStatsTask = hasHalo
            ? SafeGet(() => GetHaloStatsAsync(ct))
            : Task.FromResult<HaloStatsResponse?>(null);
        var haloPerfTask = hasHalo
            ? SafeGet(() => GetHaloPerformanceAsync(ct))
            : Task.FromResult<HaloPerformanceResponse?>(null);
        await CA(Task.WhenAll(diagTask, smartTask, haloHealthTask, haloStatsTask, haloPerfTask));
        ct.ThrowIfCancellationRequested();
        return (diagTask.Result, smartTask.Result, haloHealthTask.Result, haloStatsTask.Result, haloPerfTask.Result);
    }
    internal async Task<bool> TryHotReloadCandidateUnlockedAsync(
        HydratedSubscription prof, AppSettings s, BuiltCoreConfig built, CancellationToken ct,
        bool closeConns = false, ManagedNodeOverride? candidatePinOverride = null, bool useExplicitPin = false,
        long? reqSeq = null, bool completePendingRecovery = true) {
        var snap = CaptureInputSnapshot(prof, s, null, candidatePinOverride, useExplicitPin);
        return (await CA(_runtime.TryHotReloadCandidateUnlockedAsync(
            new(prof, s, built, snap, candidatePinOverride, useExplicitPin), ct, closeConns,
            reqSeq, completePendingRecovery, confirmApplied: true, attemptRef: null))).Reloaded;
    }
    private async Task ReloadOrRestartUnlockedAsync(
        CancellationToken opCt, bool? preserveSysProxy = null, bool closeConns = false,
        long? reqSeq = null, ApplyAttemptRef? attemptRef = null) {
        var prepared = await CA(BuildPreparedConfigAsync(opCt));
        await CA(_runtime.ReloadOrRestartCandidateUnlockedAsync(
            prepared, opCt, preserveSysProxy, closeConns, reqSeq: reqSeq, attemptRef: attemptRef));
    }
    private async Task ExecuteTrackedApplyAsync(long seq, ApplyAttemptRef attempt, Func<Task> work, CancellationToken opCt) {
        try { await CA(work()); } catch (OperationSupersededException) { throw; } catch (OperationCanceledException) when (_runtime.ShuttingDown || opCt.IsCancellationRequested) { throw; } catch (Exception ex) {
            var isUnknown = ex is RuntimeApplyUnknownException or TimeoutException;
            TryRecordApplyFailure(seq, isUnknown, ex.Message, attempt.TargetCoreGen);
            RaiseStateChanged();
            throw;
        }
    }
    public Task StopCoreAsync(bool rememberStopped = true, CancellationToken ct = default) =>
        _runtime.RunExclusiveStopAsync(rememberStopped, ct);
    public Task RestartCoreIfRunningAsync(CancellationToken ct = default, bool? preserveSystemProxy = null) =>
        RestartCoreIfRunningInternalAsync(ct, preserveSystemProxy, null, null);
    private Task RestartCoreIfRunningInternalAsync(
        CancellationToken ct, bool? preserveSystemProxy, long? reqSeq, ApplyAttemptRef? attemptRef) =>
        _runtime.ShuttingDown ? Task.CompletedTask : RunLifecycleAsync(async opCt => {
            if (_runtime.ShuttingDown || !ActiveOrIntended) return;
            await CA(_runtime.CancelProbeLaneAsync());
            var seq = reqSeq ?? _applyTracker.NextRequestSeq();
            var attempt = attemptRef ?? new ApplyAttemptRef { TargetCoreGen = CurrentCoreGeneration };
            await CA(ExecuteTrackedApplyAsync(seq, attempt,
                () => ReloadOrRestartUnlockedAsync(opCt, preserveSystemProxy, reqSeq: seq, attemptRef: attempt), opCt));
        }, ct);
    public Task ApplySavedSettingsAsync(bool restart = true, CancellationToken ct = default) => CommitMutationAsync(restart, ct);
    public Task RetryApplyPendingConfigAsync(CancellationToken ct = default) =>
        _runtime.ShuttingDown ? Task.CompletedTask : RunLifecycleAsync(async opCt => {
            if (_runtime.ShuttingDown) return;
            await CA(_runtime.CancelProbeLaneAsync());
            if (GetEffectiveActiveProfileId() == null) {
                if (IsCoreRunning) await CA(_runtime.StopUnlockedAsync(true));
                else { SyncDesiredConfigVersion(); RaiseStateChanged(); }
                return;
            }
            var seq = _applyTracker.NextRequestSeq();
            var attempt = new ApplyAttemptRef { TargetCoreGen = CurrentCoreGeneration };
            await CA(ExecuteTrackedApplyAsync(seq, attempt, () => IsCoreRunning
                ? ReloadOrRestartUnlockedAsync(opCt, reqSeq: seq, attemptRef: attempt)
                : StartCoreUnlockedAsync(opCt, reqSeq: seq, attemptRef: attempt), opCt));
        }, ct);
    public string? GetEffectiveActiveProfileId() => _activation.GetEffectiveActiveProfileId();
    internal HydratedSubscription? BuildEffectiveProfile(
        HydratedSubscription? baseSub, IReadOnlyList<CustomNodeRecord> enabledCustom) =>
        _activation.BuildEffectiveProfile(baseSub, enabledCustom);
    public HydratedSubscription? GetEffectiveActiveProfile() => _activation.GetEffectiveActiveProfile();
    public Task<(HydratedSubscription Profile, BuiltCoreConfig Built)> BuildCurrentConfigInternalAsync() =>
        _activation.BuildCurrentConfigInternalAsync();

    public Task SetSystemProxyAsync(bool enable, CancellationToken ct = default) => RunLifecycleAsync(async opCt => {
        var s = Cfg;
        if (enable && !Core.IsRunning) throw new InvalidOperationException(Msg("Start the core first.", "请先启动内核。"));
        if (enable && s.EnableTun) {
            throw new InvalidOperationException(
                Msg("Disable TUN mode before enabling System Proxy.", "TUN 模式开启时无需启用系统代理，请先关闭 TUN 模式。"));
        }
        await CA(_runtime.ToggleSysProxyAsync(enable, s.MixedPort, true, opCt));
        RefreshRecoverySummarySnapshot();
        RaiseStateChanged();
    }, ct);
    public Task<bool> SetSystemProxyBypassAsync(bool useDefault, IEnumerable<string>? customEntries, CancellationToken ct = default) =>
        RunLifecycleAsync(async opCt => {
            var prev = Cfg;
            var normalized = AppStore.NormalizeSystemProxyBypass(customEntries);
            var s = SetCfg(x => {
                x.UseDefaultSystemProxyBypass = useDefault;
                x.SystemProxyBypass = normalized;
            });
            if (!_runtime.SystemProxyOn) {
                RaiseStateChanged();
                return false;
            }
            try {
                var applied = await CA(SystemProxy.EnableOwnedProxyAsync(s.MixedPort, opCt));
                RefreshRecoverySummarySnapshot();
                RaiseStateChanged();
                return applied;
            } catch {
                Try(() => SetCfg(x => {
                    x.UseDefaultSystemProxyBypass = prev.UseDefaultSystemProxyBypass;
                    x.SystemProxyBypass = [.. prev.SystemProxyBypass];
                }));
                RefreshRecoverySummarySnapshot();
                RaiseStateChanged();
                throw;
            }
        }, ct);
    public Task SetSmartModeAsync(string mode, CancellationToken ct = default) {
        var prev = Cfg.SmartMode;
        SetCfg(s => s.SmartMode = mode);
        return CommitMutationAsync(!EqIc(prev, mode), ct);
    }
    public Task SetLogLevelAsync(string rawLevel, CancellationToken ct = default) {
        var gen = CurrentCoreGeneration;
        var (norm, prev) = (NormalizeLogLevel(rawLevel), Cfg.LogLevel);
        SetCfg(s => s.LogLevel = norm);
        return _runtime.PatchLiveOrRestartAsync(IsCoreRunning, !EqIc(prev, norm),
            () => _runtime.PatchLogLevelAsync(norm, ct), gen,
            MutateSettingsSnap(s => s.LogLevel = norm), t => RestartCoreIfRunningAsync(t), ct);
    }
    public Task<bool> SetTunMtuAsync(int rawMtu, CancellationToken ct = default) {
        var gen = CurrentCoreGeneration;
        var (norm, prev) = (NormalizeTunMtu(rawMtu), NormalizeTunMtu(Cfg.TunMtu));
        var s = SetCfg(x => x.TunMtu = norm);
        return _runtime.PatchLiveOrRestartAsync(IsCoreRunning && s.EnableTun, prev != norm,
            () => _runtime.PatchTunMtuAsync(norm, ct), gen,
            MutateSettingsSnap(x => x.TunMtu = norm), t => RestartCoreIfRunningAsync(t), ct);
    }
    public Task<bool> SetAllowLanAsync(bool allowLan, CancellationToken ct = default) {
        var gen = CurrentCoreGeneration;
        var prev = Cfg.AllowLan;
        var s = SetCfg(x => x.AllowLan = allowLan);
        var bind = NormalizeBindAddress(s.BindAddress);
        return _runtime.PatchLiveOrRestartAsync(IsCoreRunning, prev != allowLan,
            () => _runtime.PatchLanBindingAsync(allowLan, bind, ct), gen,
            MutateSettingsSnap(x => { x.AllowLan = allowLan; x.BindAddress = bind; }),
            t => RestartCoreIfRunningAsync(t), ct);
    }
    public Task<bool> SetBindAddressAsync(string? rawBindAddress, CancellationToken ct = default) {
        var gen = CurrentCoreGeneration;
        var prev = NormalizeBindAddress(Cfg.BindAddress);
        var norm = NormalizeBindAddress(rawBindAddress);
        var s = SetCfg(x => x.BindAddress = norm);
        return _runtime.PatchLiveOrRestartAsync(IsCoreRunning && s.AllowLan, !Eq(prev, norm),
            () => _runtime.PatchLanBindingAsync(s.AllowLan, norm, ct), gen,
            MutateSettingsSnap(x => x.BindAddress = norm),
            t => RestartCoreIfRunningAsync(t), ct);
    }
    public Task SetTunStackAsync(string rawStack, CancellationToken ct = default) {
        var (norm, prev) = (NormalizeTunStack(rawStack), NormalizeTunStack(Cfg.TunStack));
        return CommitMutationAsync(SetCfg(x => x.TunStack = norm).EnableTun && !EqIc(prev, norm), ct);
    }


    public Task<bool> SetTunModeAsync(bool enable, CancellationToken ct = default) => RunLifecycleAsync(async opCt => {
        var logTxId = BeginTxLog("SwitchTunMode", enable ? "on" : "off");
        var sw = Stopwatch.StartNew();
        var prevS = Cfg;
        var (prevTun, wasRun, wasSys) = (prevS.EnableTun, ActiveOrIntended, HasSysProxy);
        if (prevTun == enable) {
            EndTxLog(logTxId, "SwitchTunMode", OperationResultStatus.Succeeded, sw.ElapsedMilliseconds);
            return true;
        }
        try {
            if (enable && wasRun) await CA(Core.EnsureElevatedTunHelperAsync(prevS.Language, opCt));
            opCt.ThrowIfCancellationRequested();
            if (!wasRun) {
                var sStop = SetCfg(x => x.EnableTun = enable);
                MarkSavedPendingStartIfStopped();
                RaiseStateChanged();
                if (!IsCustomDataDirectory) _ = AutoLaunchService.ApplyAsync(sStop.AutoLaunch, sStop.SilentStart, false);
                EndTxLog(logTxId, "SwitchTunMode", OperationResultStatus.Succeeded, sw.ElapsedMilliseconds);
                return true;
            }
        } catch (Exception ex) {
            EndTxLog(logTxId, "SwitchTunMode",
                ex is OperationCanceledException ? OperationResultStatus.Cancelled : OperationResultStatus.FailedWithoutChange,
                sw.ElapsedMilliseconds, ex.Message);
            throw;
        }
        var jRec = Transactions.Begin("SwitchTunMode", null, prevTun ? "true" : "false", enable ? "true" : "false", "ApplyingExternal");
        using var txScope = _recovery.TrackInFlight(jRec.TransactionId);
        var s = SetCfg(x => x.EnableTun = enable);
        try {
            await CA(_runtime.CancelProbeLaneAsync());
            await CA(_runtime.StopUnlockedAsync(false, keepSysProxyForHandover: enable && _runtime.SystemProxyOn));
            opCt.ThrowIfCancellationRequested();
            await CA(StartCoreUnlockedAsync(opCt, prevTun && !enable ? s.AutoSetSystemProxy : wasSys));
            Try(() => Transactions.Complete(jRec.TransactionId));
            txScope.Dispose();
            _recovery.CompleteSupersededForExplicitOperation(
                "SwitchTunMode", null, jRec.TransactionId, $"Superseded by verified TUN switch ({enable}).", Log);
            RefreshRecoverySummarySnapshot();
            if (!IsCustomDataDirectory) _ = AutoLaunchService.ApplyAsync(s.AutoLaunch, s.SilentStart, false);
            EndTxLog(logTxId, "SwitchTunMode", OperationResultStatus.Succeeded, sw.ElapsedMilliseconds);
            return true;
        } catch (Exception primaryEx) {
            if (_runtime.ShuttingDown) { Try(() => Transactions.Complete(jRec.TransactionId)); throw; }
            Try(() => Transactions.UpdatePhase(jRec.TransactionId, "RollingBack"));
            Exception? recEx = null;
            try { SetCfg(x => x.EnableTun = prevTun); } catch (Exception ex) { recEx = ex; }
            if (recEx == null && !Core.IsRunning && !_runtime.ShuttingDown) {
                using var recCts = CreateRecoveryCts(15_000);
                try { await CA(StartCoreUnlockedAsync(recCts.Token, wasSys)); } catch (Exception ex) { recEx = ex; }
            }
            if (recEx != null) {
                Try(() => Transactions.MarkRecoveryRequired(jRec.TransactionId, recEx.Message));
                var errMsg = Msg($"TUN mode switch failed and rollback recovery also failed: {recEx.Message}",
                    $"TUN 模式切换失败，且回滚恢复也失败：{recEx.Message}");
                throw FailWithRecoveryRequired(RuntimeConsistencyState.Unknown, errMsg, primaryEx, recEx, () => {
                    txScope.Dispose();
                    RefreshRecoverySummarySnapshot();
                    EndTxLog(logTxId, "SwitchTunMode", OperationResultStatus.FailedWithRecoveryRequired,
                        sw.ElapsedMilliseconds, recEx.Message);
                });
            }
            _applyTracker.MarkRolledBack(null);
            Try(() => Transactions.Complete(jRec.TransactionId));
            txScope.Dispose();
            RefreshRecoverySummarySnapshot();
            RaiseStateChanged();
            EndTxLog(logTxId, "SwitchTunMode",
                primaryEx is OperationCanceledException ? OperationResultStatus.Cancelled : OperationResultStatus.FailedAndRolledBack,
                sw.ElapsedMilliseconds, primaryEx.Message);
            throw;
        }
    }, ct);
    public async Task<bool> RelaunchElevatedAndShutdownAsync() {
        var prevLast = Store.LastRunning;
        if (Core.IsRunning) Store.LastRunning = true;
        if (AdminService.IsAdministrator()) return true;
        if (!AdminService.LaunchElevatedHandoff(false, _customDataDir)) {
            Store.LastRunning = prevLast;
            return false;
        }
        await CA(ShutdownAsync());
        return true;
    }


    public Task<Dictionary<string, int?>> TestAllNodesDelayAsync(
        Action<string, int?>? onNodeTested = null, CancellationToken ct = default) =>
        _runtime.RunProbeAsync(async opCt => {
            var res = new Dictionary<string, int?>(ScOrd);
            if (!IsCoreRunning) return res;
            var gen = CurrentCoreGeneration;
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(opCt, LoopCt);
            var tct = linked.Token;
            var nodes = (await CA(GetAllDisplayNodesAsync(tct))).Where(IsCompat).ToList();
            if (!IsSameRunningGeneration(gen)) return res;
            var s = Cfg;
            var samples = await CA(ProbeDualBatchAsync(nodes.Select(static n => n.Name), s.TestUrl, 8, (name, d) => {
                if (!IsSameRunningGeneration(gen)) return;
                lock (res) res[name] = d;
                onNodeTested?.Invoke(name, d);
            }, tct));
            tct.ThrowIfCancellationRequested();
            if (!IsSameRunningGeneration(gen)) return res;
            if (Store.GetNodeOverride() == null) {
                var chainedSet = nodes.Where(Ccb.HasDialerProxy).Select(static n => n.Name).ToHashSet(ScOrd);
                var bestAuto = samples.Where(x => x.PrimaryDelayMs is > 0 && !Pgn.IsInfoPseudoNodeName(x.Name)
                    && !chainedSet.Contains(x.Name)).OrderBy(static x => x.PrimaryDelayMs!.Value).FirstOrDefault();
                if (!string.IsNullOrEmpty(bestAuto.Name) && IsSameRunningGeneration(gen))
                    await CA(SelectProxySafeAsync(GAuto, bestAuto.Name, tct, true));
            }
            // Fletch Smart v2 ingests /proxies/{name}/delay probes natively and picks per-bucket winners;
            // refresh read-only Smart telemetry instead of issuing a manual PUT override.
            if (IsSameRunningGeneration(gen)) await CA(TryAsync(() => GetSmartInspectAsync(32, tct, forceRefresh: true)));
            if (!IsSameRunningGeneration(gen)) return res;
            _initReachDone = true;
            RaiseStateChanged();
            return res;
        }, ct);

}
