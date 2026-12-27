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
    internal Task ReconcileStartupConsistencyAsync() => _recovery.ReconcileStartupConsistencyAsync(_recoveryHost);
    public Task<RecoveryStateSnapshot> ReconcilePendingRecoveryAsync(CancellationToken ct = default) =>
        _recovery.ReconcilePendingRecoveryAsync(_recoveryHost, ct);
    public Task<RecoveryStateSnapshot> RetryPendingRecoveryTransactionAsync(
        string? transactionId = null, CancellationToken ct = default) =>
        _recovery.RetryPendingRecoveryTransactionAsync(_recoveryHost, transactionId, ct);

    public async Task InitializeOnStartupAsync() {
        WriteSessionMarker();
        var s = Cfg;
        Api.Configure(s.ClashApiPort, Core.ClashApiSecret);
        await CA(ReconcileStartupConsistencyAsync());
        _ = Task.Run(() => TryAsync(async () => {
            try {
                if (!IsCustomDataDirectory)
                    await TryAsync(() => AutoLaunchService.ReconcileOnBootAsync(s.AutoLaunch, s.SilentStart));
                Try(Store.PruneOrphanPayloads);
                Try(History.Prune);
                await Core.GetCoreVersionAsync();
                if (!_isDeepSleep) RaiseStateChanged();
            } finally { TrimIfDeepSleep(true); }
        }));
        if (Store.GetPendingUwpSids() is { } pendingUwp && AdminService.IsAdministrator()) {
            try {
                await CA(Uwp.ApplyExemptionsAsync(pendingUwp));
                RaiseToast(Msg("UWP loopback exemptions applied", "UWP 回环豁免已应用"), false);
            } catch (Exception ex) {
                Log($"Failed to apply pending UWP exemptions: {ex.Message}");
                RaiseToast(Msg($"Failed to apply UWP loopback exemptions: {ex.Message}", $"应用 UWP 回环豁免失败：{ex.Message}"), true);
            } finally { Store.SetPendingUwpSids(null); }
        }
        StartBackgroundSchedulers();
        _controlServer.Reconfigure(s.ControlMode);
        if (!Store.LastRunning || Core.ResolveBinaryPath() == null) return;
        var canResumeTun = CanAutoResumeTunWithoutElevationHookForTest?.Invoke()
            ?? (AdminService.IsAdministrator() || Core.CanStartTunWithoutElevation());
        if (s.EnableTun && !canResumeTun) {
            Log("Skipped auto-resume: click Start Core to authorize Dart TUN without restarting.");
            RaiseStartupNotification(new ToastNotification(
                Msg("TUN auto-resume was skipped because administrator authorization is required. Click Authorize TUN to start.",
                    "已跳过 TUN 自动恢复（需要管理员授权），点击“授权 TUN”即可启动内核。"),
                ToastSeverity.Warning,
                ToastActionKind.AuthorizeTun));
        } else {
            try {
                await CA(StartCoreAsync());
            } catch (Exception ex) {
                Log($"Auto-resume failed: {ex.Message}");
                RaiseStartupNotification(new ToastNotification(
                    Msg($"Core auto-resume failed: {ex.Message}", $"内核自动恢复启动失败：{ex.Message}"),
                    ToastSeverity.Error,
                    ToastActionKind.RetryCore));
            }
        }
    }


    public Task UpdateGeoDataSafelyAsync(
        IProgress<double>? progress = null, CancellationToken ct = default, bool cancelInFlight = true) =>
        Updates.UpdateGeoDataSafelyAsync(_assetUpdateHost, progress, ct, cancelInFlight);
    public Task<string> UpdateFletchCoreSafelyAsync(
        IProgress<double>? progress = null, CancellationToken ct = default, string? overrideReleaseApiUrl = null) =>
        Updates.UpdateFletchCoreSafelyAsync(_assetUpdateHost, progress, ct, overrideReleaseApiUrl);
    public string? GetAvailableCoreUpdateVersion(string? currentVersion) =>
        Updates.GetAvailableCoreUpdateVersion(currentVersion);
    public void RecordDetectedCoreUpdate(string? latestVersion, string? currentVersion) =>
        Updates.RecordDetectedCoreUpdate(latestVersion, currentVersion, RaiseStateChanged);
    public Task CheckCoreUpdateSilentlyAsync(
        bool skipInitialDelay = false, string? overrideReleaseApiUrl = null, CancellationToken ct = default) =>
        Updates.CheckCoreUpdateSilentlyAsync(_assetUpdateHost, skipInitialDelay, overrideReleaseApiUrl, ct);
    public Task<(string Version, bool Restarted)> InstallFletchCoreAsync(
        Action<double, string>? onProgress = null, CancellationToken ct = default) =>
        Updates.InstallFletchCoreAsync(_assetUpdateHost, onProgress, ct);


    private void StartRuntimeLoops() {
        StopRuntimeLoops();
        Api.ResetSessionTraffic();
        CancellationToken tok;
        lock (_loopCtsLock) {
            var next = new CancellationTokenSource();
            _runtimeLoopsCts = next;
            tok = _runtimeLoopsToken = next.Token;
        }
        Volatile.Write(ref _coreStartedMs, Environment.TickCount64);
        _lastPhysNetKey = SmartSelectionEngine.ComputeNetworkFingerprint();
        if (!_netAddrSub) {
            Try(() => {
                NetworkChange.NetworkAddressChanged += OnNetworkAddressChanged;
                _netAddrSub = true;
            });
        }
        var firstAuto = true;
        using (ExecutionContext.SuppressFlow()) {
            _ = Task.Run(() => RunTrafficLoopAsync(tok));
            _ = Task.Run(() => RunPeriodicSweepAsync(150, GAuto, async (deep, off, maxB, ct) => {
                var full = firstAuto && !deep && !off;
                firstAuto = false;
                return await RunAutoSweepAsync(full, ct, maxB, off ? 2_400_000L : deep ? 900_000L : AutoNodeSelector.DefaultSampleTtlMs);
            }, run => !run ? 300_000 : _isDisplayOff ? 900_000 : _isDeepSleep ? (_isLowPower ? 300_000 : 180_000)
                : Store.SelectedNode == GAuto ? (_isLowPower ? 120_000 : 60_000) : 240_000, tok));
            // Fletch Smart v2 owns automatic routing & probing inside the kernel;
            // only refresh read-only Smart telemetry when UI is awake (never PUT /proxies/Smart).
            _ = Task.Run(() => RunPeriodicSweepAsync(1_200, GSmart, async (deep, off, _, ct) => {
                if (deep || off) return false;
                var snap = await CA(TryAsync(() => GetSmartInspectAsync(32, ct)));
                if (snap == null) return false;
                RaiseStateChanged();
                return true;
            }, run => !run || _isDeepSleep || _isDisplayOff ? 300_000 : _isLowPower ? 60_000 : 20_000, tok));
        }
    }
    private async Task RunPeriodicSweepAsync(
        int initMs, string group, Func<bool, bool, int?, CancellationToken, Task<bool>> sweep,
        Func<bool, int> delay, CancellationToken tok) =>
        await CA(TryAsync(async () => {
            if (initMs > 0 && !await CA(DelaySafeAsync(initMs, tok))) return;
            while (!tok.IsCancellationRequested) {
                var (wake, deep, off) = (GetWakeTask(ref _sweepWake), _isDeepSleep, _isDisplayOff);
                var run = ShouldRunBackgroundSweep(deep, Store.SelectedNode, group);
                if (run) {
                    try {
                        if (await CA(sweep(deep, off, off ? 3 : deep ? 5 : null, tok)) && _isDeepSleep)
                            BackgroundSweepCompleted?.Invoke();
                    } catch (OperationCanceledException) when (tok.IsCancellationRequested) { break; } catch { }
                }
                if (tok.IsCancellationRequested) break;
                using var sleepCts = CancellationTokenSource.CreateLinkedTokenSource(tok);
                var dl = DelaySafeAsync(delay(run), sleepCts.Token);
                if (await CA(Task.WhenAny(wake, dl)) != dl) Try(sleepCts.Cancel);
                if (tok.IsCancellationRequested) break;
            }
        }));
    private Task RunTrafficLoopAsync(CancellationToken tok) => TryAsync(async () => {
        while (!tok.IsCancellationRequested) {
            var wake = GetWakeTask(ref _trafficWake);
            if (!ShouldStreamTrafficNow(Environment.TickCount64)) {
                using (tok.Register(() => SignalWake(ref _trafficWake))) await CA(wake);
                continue;
            }
            using var sCts = CancellationTokenSource.CreateLinkedTokenSource(tok);
            Interlocked.Exchange(ref _activeTrafficCts, sCts);
            try {
                if (!ShouldStreamTrafficNow(Environment.TickCount64)) continue;
                if (!_isDeepSleep && NowMs() - Api.LastSessionTrafficSyncMs > 1_000)
                    await CA(TryAsync(() => Connections.GetSummaryAsync(sCts.Token)));
                if (!ShouldStreamTrafficNow(Environment.TickCount64)) continue;
                await CA(Api.StreamTrafficAsync(sample => {
                    TrafficUpdated?.Invoke(sample);
                    if (!ShouldStreamTrafficNow(Environment.TickCount64)) Try(sCts.Cancel);
                }, sCts.Token));
            } catch (OperationCanceledException) when (!tok.IsCancellationRequested) { } finally {
                Interlocked.CompareExchange(ref _activeTrafficCts, null, sCts);
                if (_isDeepSleep && !tok.IsCancellationRequested && !ShouldStreamTrafficNow(Environment.TickCount64)) {
                    Connections.TrimForBackground();
                    TrimIfDeepSleep(true);
                }
            }
        }
    });
    private void StopRuntimeLoops() {
        _initReachDone = false;
        Interlocked.Increment(ref _recoverySeq);
        Interlocked.Exchange(ref _pendingPowerResume, 0);
        if (_netAddrSub) {
            _netAddrSub = false;
            Try(() => NetworkChange.NetworkAddressChanged -= OnNetworkAddressChanged);
        }
        CancelTrafficStream();
        CancellationTokenSource? old;
        lock (_loopCtsLock) {
            old = _runtimeLoopsCts;
            _runtimeLoopsCts = null;
            _runtimeLoopsToken = default;
        }
        if (old != null) { Try(old.Cancel); WakeAll(); Try(old.Dispose); }
        _autoSelector.Reset();
    }

    internal void AttachMockRunningCoreForTest(int apiPort, bool initTopology = false, bool markApplied = true) {
        var gen = _runtime.AttachMockRunningCoreForTest(apiPort, initTopology ? Cfg : null);
        CancellationTokenSource? prev;
        lock (_loopCtsLock) {
            prev = _runtimeLoopsCts;
            var next = new CancellationTokenSource();
            _runtimeLoopsCts = next;
            _runtimeLoopsToken = next.Token;
        }
        Try(() => prev?.Dispose());
        _lastPhysNetKey = SmartSelectionEngine.ComputeNetworkFingerprint();
        Volatile.Write(ref _coreStartedMs, Environment.TickCount64 - 10_000);
        var desired = CaptureCurrentDesiredSnapshot();
        var (stamped, _) = _applyTracker.SyncDesired(desired);
        if (!markApplied) return;
        var ticket = _applyTracker.CreateTicket(stamped, GetEffectiveActiveProfile(), gen);
        _applyTracker.TryConfirmApplied(ticket, gen, desired, IsEn, out _, out _);
    }

    public void NotifySystemPowerResume() {
        if (!_runtime.ShuttingDown && IsCoreRunning) ScheduleNetworkRecovery("system resume", true, 1800);
    }
    private void OnNetworkAddressChanged(object? _, EventArgs __) {
        if (!_runtime.ShuttingDown && IsCoreRunning) ScheduleNetworkRecovery("network change", false, 1500);
    }
    internal static bool ShouldExecuteNetworkRecovery(
        bool isPowerResume, string previousPhysicalKey, string currentPhysicalKey,
        long nowMs, long coreStartedAtMs, long lastRecoveryCompletedAtMs) =>
        !(lastRecoveryCompletedAtMs > 0 && nowMs - lastRecoveryCompletedAtMs < 4_000)
        && (isPowerResume || (!(coreStartedAtMs > 0 && nowMs - coreStartedAtMs < 5_000)
            && HasText(currentPhysicalKey) && !Eq(previousPhysicalKey, currentPhysicalKey)));
    private void ScheduleNetworkRecovery(string reason, bool isPowerResume, int delayMs) =>
        _ = ScheduleNetworkRecoveryAsync(reason, isPowerResume, delayMs);
    internal Task ScheduleNetworkRecoveryAsync(string reason, bool isPowerResume, int delayMs) {
        var lct = LoopCt;
        if (lct.IsCancellationRequested) return Task.CompletedTask;
        var gen = CurrentCoreGeneration;
        if (isPowerResume) Interlocked.Exchange(ref _pendingPowerResume, 1);
        var seq = Interlocked.Increment(ref _recoverySeq);
        return Task.Run(() => TryAsync(async () => {
            if (delayMs > 0 && !await CA(DelaySafeAsync(delayMs, lct))) return;
            if (!IsSameRunningGeneration(gen) || Volatile.Read(ref _recoverySeq) != seq) return;
            await _recoveryLock.WaitAsync(lct);
            try {
                if (!IsSameRunningGeneration(gen) || _runtime.IsLifecycleBusy || Volatile.Read(ref _recoverySeq) != seq) return;
                var (nowMs, curKey) = (Environment.TickCount64, SmartSelectionEngine.ComputeNetworkFingerprint());
                var effResume = isPowerResume || Volatile.Read(ref _pendingPowerResume) != 0;
                if (!ShouldExecuteNetworkRecovery(effResume, _lastPhysNetKey, curKey, nowMs,
                    Volatile.Read(ref _coreStartedMs), Volatile.Read(ref _lastRecoveryMs))) {
                    if (effResume) Interlocked.Exchange(ref _pendingPowerResume, 0);
                    return;
                }
                Interlocked.Exchange(ref _pendingPowerResume, 0);
                if (HasText(curKey)) _lastPhysNetKey = curKey;
                Volatile.Write(ref _lastRecoveryMs, nowMs);
                await TryAsync(() => Api.CloseAllConnectionsAsync(lct));
                if (!IsSameRunningGeneration(gen)) return;
                var dnsFlushed = await TryAsync(() => Api.FlushDnsCacheAsync(lct));
                if (!IsSameRunningGeneration(gen)) return;
                ResetLiveCaches();
                if (GetEffectiveActiveProfile() is { } sub) {
                    var compat = sub.Nodes.Where(IsCompat).ToList();
                    Smart.ActivateContext(sub.Id);
                    _activeSweepNodes = BuildMinimalSweepSnapshot(sub, compat);
                    TrimIfDeepSleep(true);
                }
                var label = effResume ? "system resume" : reason;
                Log($"Recovered after {label}: closed stale connections{(dnsFlushed ? " and flushed DNS cache" : "")}.");
                var (sel, maxB) = (Store.SelectedNode, _isDeepSleep ? 5 : (int?)null);
                if (!_isDeepSleep || sel == GAuto) _ = Task.Run(() => RunAutoSweepAsync(!_isDeepSleep, lct, maxB));
                if (sel == GSmart && !_isDeepSleep) _ = Task.Run(() => TryAsync(() => GetSmartInspectAsync(32, lct)));
                if (!_isDeepSleep && !_isDisplayOff) RaiseStateChanged();
            } finally { _recoveryLock.Release(); }
        }));
    }

    private static List<ProxyNode> SelectRoutable(List<ProxyNode> nodes) {
        var compat = nodes.Where(static n => IsCompat(n) && !Ccb.HasDialerProxy(n)).ToList();
        var real = compat.Where(static n => !Pgn.IsInfoPseudoNodeName(n.Name)).ToList();
        return real.Count > 0 ? real : compat;
    }
    internal async Task<List<ProxyNode>> GetRoutableSweepNodesAsync(CancellationToken ct = default) =>
        _activeSweepNodes is { } snap && snap.ProfileId == GetEffectiveActiveProfileId()
            ? (!snap.HasProxyProviders || !Core.IsRunning
                ? snap.RoutableNodes : await CA(MergeProviderNodesAsync(snap.RoutableNodes, true, ct)))
            : SelectRoutable(await CA(GetAllDisplayNodesAsync(ct)));
    internal ManagedNodeOverride? ValidateActiveNodeOverride(string expectedGroup, IReadOnlyCollection<string> candidateNames) {
        var pin = Store.GetNodeOverride();
        if (pin == null || !Eq(pin.Group, expectedGroup)) return null;
        var wrongProf = !string.IsNullOrEmpty(pin.ProfileId) && pin.ProfileId != GetEffectiveActiveProfileId();
        if (wrongProf || !candidateNames.Contains(pin.Name)) {
            Store.SetNodeOverride(null);
            _overrideFailStreak = 0;
            RaiseStateChanged();
            return null;
        }
        return pin;
    }
    private bool HoldOrReleaseOverride(bool probedAndFailed) {
        if (!probedAndFailed || ++_overrideFailStreak < 2) {
            if (!probedAndFailed) _overrideFailStreak = 0;
            return true;
        }
        Store.SetNodeOverride(null);
        _overrideFailStreak = 0;
        return false;
    }
    private async Task<bool> RunSweepGuardedAsync(CancellationToken ct, Func<List<ProxyNode>, long, Task> body, int waitMs = 0) {
        if (!IsCoreRunning || _runtime.ShuttingDown || !await CA(_sweepLock.WaitAsync(waitMs, ct))) return false;
        var gen = CurrentCoreGeneration;
        try {
            if (!IsSameRunningGeneration(gen) || await CA(GetRoutableSweepNodesAsync(ct)) is not { Count: > 0 } nodes
                || !IsSameRunningGeneration(gen)) return false;
            await CA(body(nodes, gen));
            return IsSameRunningGeneration(gen);
        } catch { return false; } finally { _sweepLock.Release(); }
    }
    internal Task<bool> RunAutoSweepAsync(
        bool force, CancellationToken ct, int? maxBatch = null, long sampleTtlMs = AutoNodeSelector.DefaultSampleTtlMs) =>
        RunSweepGuardedAsync(ct, async (nodes, gen) => {
            var names = nodes.Select(static n => n.Name).ToList();
            var cur = (await CA(Api.GetProxyGroupAsync(GAuto, ct)))?.Now;
            if (!IsSameRunningGeneration(gen)) return;
            var pin = ValidateActiveNodeOverride(GAuto, names.ToHashSet(ScOrd));
            var (url, timeout) = (Cfg.TestUrl, force ? 5000 : 8000);
            var batch = _autoSelector.BuildProbeBatch(names, cur, pin?.Name, force, maxBatch);
            var res = await CA(RunBoundedAsync(batch, force ? 10 : 6, ct, async n =>
                (Name: n, Delay: await CA(Api.TestNodeDelayAsync(n, url, timeout, true, false, ct)))));
            if (!IsSameRunningGeneration(gen)) return;
            var now = NowMs();
            _autoSelector.RecordSamples(res, now);
            if (force) _initReachDone = true;
            if (pin != null && res.FirstOrDefault(r => r.Name == pin.Name) is var pr
                && HoldOrReleaseOverride(pr.Name != null && pr.Delay == null)) {
                if (force) RaiseStateChanged();
                return;
            }
            var chosen = _autoSelector.ChooseTargetNode(names, cur, now, sampleTtlMs: sampleTtlMs);
            if (!string.IsNullOrEmpty(chosen) && !Eq(chosen, cur) && IsSameRunningGeneration(gen)) {
                await CA(SelectProxySafeAsync(GAuto, chosen, ct));
                if (!_isDeepSleep && !_isDisplayOff) RaiseStateChanged();
            } else if (force) RaiseStateChanged();
        }, force ? 15_000 : 0);

    internal async Task RunAutoUpdateTickAsync(CancellationToken ct = default) {
        var (dueSubs, dueCrs) = Store.GetDueAutoUpdateTargets(NowMs());
        var hadWork = dueSubs.Count > 0 || dueCrs.Count > 0;
        if (!hadWork) return;
        try {
            List<(bool IsSub, string Id, string? Name)> targets = new(dueSubs.Count + dueCrs.Count);
            foreach (var (subId, subName) in dueSubs) targets.Add((true, subId, subName));
            foreach (var crsId in dueCrs) targets.Add((false, crsId, null));

            var results = await CA(RuntimeService.RunBoundedAsync(targets, 4, ct, async target => {
                if (target.IsSub) {
                    try {
                        var (_, mutation) = await CA(_subNodes.RefreshSubscriptionDeferredAsync(target.Id, ct));
                        return mutation;
                    } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
                        return null;
                    } catch (Exception ex) {
                        Log($"Auto-update '{target.Name}' failed: {Toolbox.RedactForExport(ex.Message)}");
                        return null;
                    }
                }
                try {
                    return await CA(_rules.RefreshRemoteRuleSetDeferredAsync(target.Id, ct));
                } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
                    return null;
                } catch (Exception ex) {
                    Log($"Auto-update rule-set '{target.Id}' failed: {Toolbox.RedactForExport(ex.Message)}");
                    return null;
                }
            }));

            ct.ThrowIfCancellationRequested();
            if (_runtime.ShuttingDown) return;

            List<DeferredRefreshMutation> committed = [];
            foreach (var r in results) if (r != null) committed.Add(r);
            if (committed.Count == 0) return;

            if (!ActiveOrIntended) {
                foreach (var m in committed) Try(() => (m.OnCommittedWithoutReload ?? m.OnApplied)?.Invoke());
                MarkSavedPendingStartIfStopped();
                RaiseStateChanged();
                return;
            }

            List<DeferredRefreshMutation> runtimeMutations = [];
            List<DeferredRefreshMutation> nonRuntimeMutations = [];
            foreach (var m in committed) {
                if (m.AffectsRuntime) runtimeMutations.Add(m);
                else nonRuntimeMutations.Add(m);
            }

            if (runtimeMutations.Count == 0) {
                foreach (var m in nonRuntimeMutations) Try(() => (m.OnCommittedWithoutReload ?? m.OnApplied)?.Invoke());
                RaiseStateChanged();
                return;
            }

            try {
                await CA(RestartCoreIfRunningAsync(ct));
                foreach (var m in runtimeMutations) Try(() => m.OnApplied?.Invoke());
                foreach (var m in nonRuntimeMutations) Try(() => (m.OnCommittedWithoutReload ?? m.OnApplied)?.Invoke());
                RaiseStateChanged();
            } catch (OperationSupersededException) {
                foreach (var m in runtimeMutations) Try(() => m.OnApplied?.Invoke());
                foreach (var m in nonRuntimeMutations) Try(() => (m.OnCommittedWithoutReload ?? m.OnApplied)?.Invoke());
                RaiseStateChanged();
            } catch (OperationCanceledException) when (_runtime.ShuttingDown || ct.IsCancellationRequested) {
                throw;
            } catch (Exception primaryEx) {
                foreach (var m in nonRuntimeMutations) Try(() => (m.OnCommittedWithoutReload ?? m.OnApplied)?.Invoke());
                var anyRolledBack = false;
                foreach (var m in runtimeMutations) {
                    if (Try(m.TryRollback, false)) anyRolledBack = true;
                }
                if (anyRolledBack) {
                    try {
                        await CA(RecoverRunningCoreAfterRollbackAsync(primaryEx, "auto-update batch"));
                    } catch (Exception recEx) {
                        Log($"Auto-update batch rollback recovery failed: {Toolbox.RedactForExport(recEx.Message)}");
                    }
                } else {
                    RaiseStateChanged();
                }
                Log($"Auto-update batch reload failed: {Toolbox.RedactForExport(primaryEx.Message)}");
            }
        } finally {
            TrimIfDeepSleep(true);
        }
    }

    private void StartBackgroundSchedulers() {
        if (Interlocked.Exchange(ref _bgTimersCts, null) is { } old) { old.Cancel(); old.Dispose(); }
        var tok = (_bgTimersCts = new CancellationTokenSource()).Token;
        _ = Task.Run(() => TryAsync(async () => {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(60));
            using var reg = tok.Register(static s => Try(((PeriodicTimer)s!).Dispose), timer);
            while (await CA(timer.WaitForNextTickAsync()) && !tok.IsCancellationRequested) {
                try {
                    await CA(RunAutoUpdateTickAsync(tok));
                } catch (OperationCanceledException) when (tok.IsCancellationRequested) { break; } catch (Exception ex) { Log($"Background auto-updater error: {Toolbox.RedactForExport(ex.Message)}"); }
            }
        }));
        _ = Task.Run(() => TryAsync(async () => {
            if (!await CA(DelaySafeAsync(30_000, tok)) || _runtime.ShuttingDown) return;
            try {
                var ((geoUpd, geoAtt), now) = (Store.GetGeoTimestamps(), NowMs());
                if (geoUpd == 0 && Core.EnsureAndCheckGeoData()) Store.SetGeoTimestamps(updatedAt: geoUpd = now);
                if (now - geoUpd >= 7L * 86400 * 1000 && now - geoAtt >= 6L * 3600 * 1000)
                    await UpdateGeoDataSafelyAsync(null, tok, cancelInFlight: false);
            } finally { TrimIfDeepSleep(true); }
        }));
    }
    private void OnCoreUnexpectedExit(int code) {
        var exitGen = CurrentCoreGeneration;
        using (ExecutionContext.SuppressFlow()) _ = Task.Run(() => HandleCoreUnexpectedExitAsync(code, exitGen));
    }

    internal Task TriggerCoreUnexpectedExitForTestAsync(int code) =>
        HandleCoreUnexpectedExitAsync(code, CurrentCoreGeneration);

    private async Task HandleCoreUnexpectedExitAsync(int code, long exitGen) {
        bool IsStale() => _runtime.ShuttingDown || CurrentCoreGeneration != exitGen || Core.IsRunning;
        if (_runtime.ShuttingDown) return;
        var (wasSys, attempt) = (false, 0);
        try {
            await _runtime.RunExclusiveLifecycleAsync(async _ => {
                if (IsStale()) return;
                RuntimeState = CoreRuntimeState.Faulted;
                ClearAppliedState();
                wasSys = HasSysProxy;
                await _runtime.TeardownStoppedUnlockedAsync(false);
                var now = NowMs();
                lock (_crashLock) {
                    while (_crashTimestamps.Count > 0 && now - _crashTimestamps.Peek() > 120_000) _crashTimestamps.Dequeue();
                    if (_crashTimestamps.Count < 3) { _crashTimestamps.Enqueue(now); attempt = _crashTimestamps.Count; }
                }
            }, ct: Operations.ShutdownToken);
        } catch (OperationCanceledException) { return; }
        RaiseStateChanged();
        if (attempt <= 0) {
            _runtime.CoreIntended = false;
            RuntimeState = CoreRuntimeState.Faulted;
            var msg = Msg($"Core stopped unexpectedly (code {code}); auto-restart paused after repeated crashes.",
                $"内核意外停止（退出码 {code}），连续异常已暂停自动重启。");
            _applyTracker.SetState(RuntimeConsistencyState.RecoveryRequired, msg);
            RaiseToast(msg, ToastSeverity.Error, ToastActionKind.ViewLogs);
            RaiseStateChanged();
            return;
        }
        var backoff = CrashRecoveryBackoffOverrideMsForTest >= 0
            ? CrashRecoveryBackoffOverrideMsForTest
            : attempt switch { 1 => 1500, 2 => 3000, _ => 6000 };
        Log($"Core exited unexpectedly (code {code}); scheduling auto-recovery {attempt}/3 in {backoff}ms.");
        RaiseToast(Msg($"Core stopped unexpectedly (code {code}); recovering automatically ({attempt}/3)...",
            $"内核意外停止（退出码 {code}），正在自动恢复（{attempt}/3）..."), ToastSeverity.Warning, ToastActionKind.ViewLogs);
        if (backoff > 0) {
            try { await Task.Delay(backoff, Operations.ShutdownToken); } catch (OperationCanceledException) { return; }
        }
        if (_runtime.ShuttingDown || CurrentCoreGeneration != exitGen) return;
        try {
            await _runtime.RunCancellableLifecycleAsync(async guardCt => {
                if (IsStale()) return;
                RuntimeState = CoreRuntimeState.Recovering;
                await StartCoreUnlockedAsync(guardCt, wasSys);
                Log($"Auto-recovery attempt {attempt}/3 succeeded.");
                RaiseToast(Msg("Core recovered automatically.", "内核已自动恢复运行。"), ToastSeverity.Success);
            }, ct: Operations.ShutdownToken);
        } catch (OperationCanceledException) { } catch (Exception ex) {
            _runtime.CoreIntended = false;
            RuntimeState = CoreRuntimeState.Faulted;
            _applyTracker.SetState(RuntimeConsistencyState.RecoveryRequired, ex.Message);
            Log($"Auto-recovery attempt {attempt}/3 failed: {Toolbox.RedactForExport(ex.Message)}");
            RaiseToast(Msg($"Core auto-recovery failed: {ex.Message}", $"内核自动恢复失败：{ex.Message}"),
                ToastSeverity.Error, ToastActionKind.RetryCore);
            RaiseStateChanged();
        }
    }

}
