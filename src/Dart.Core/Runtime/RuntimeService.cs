using System.Text.Json;
using Dart.Core.Converter;
using Dart.Core.Models;
using Dart.Core.Parsers;
using Dart.Core.Storage;
using Dart.Core.SystemIntegration;
using static Dart.Core.Models.AppConstants;
using static Dart.Core.Models.Rt;
using Ccb = Dart.Core.Converter.CoreConfigBuilder;
using Fu = Dart.Core.Storage.FileUtils;

namespace Dart.Core.Runtime;

public sealed record RunningCoreTopology(
    int Mixed, int Api, bool Tun, string Stack, bool Strict, int Mtu, bool Ipv6,
    bool AutoRoute, bool AutoDetect, bool DnsHijack, string TunDns, string BypassCidrsKey,
    string MainTopologyKey = "", bool AllowLan = false, string BindAddress = DefaultBindAddress) {
    public static RunningCoreTopology Capture(AppSettings s, FletchCapabilities? capabilities = null) {
        var caps = capabilities ?? FletchCapabilities.AllSupported;
        return new(
            s.MixedPort, s.ClashApiPort, s.EnableTun, NormalizeTunStack(s.TunStack),
            caps.TunStrictRoute && s.TunStrictRoute, NormalizeTunMtu(s.TunMtu),
            s.EnableIpv6 && (!caps.ProxyIpVersion || !s.DnsStrategy.Equals("ipv4_only", IC)),
            s.TunAutoRoute, caps.TunAutoDetectInterface && s.TunAutoDetectInterface, s.TunDnsHijack,
            NormalizeTunDnsMode(s.TunDnsMode),
            s.EnableTun && s.TunAutoRoute && s.TunBypassCidrs.Count > 0 ? string.Join(';', s.TunBypassCidrs) : "",
            Ccb.ComputeMainConfigTopologyKey(s.MainConfigYaml),
            s.AllowLan, NormalizeBindAddress(s.BindAddress));
    }
}

public sealed class RuntimeApplyUnknownException(string message, Exception? inner = null)
    : InvalidOperationException(message, inner);

public sealed class ApplyAttemptRef { public long TargetCoreGen { get; set; } }

public sealed record PreparedKernelApply(
    HydratedSubscription Profile, AppSettings Settings, BuiltCoreConfig Built, ConfigInputSnapshot InputSnapshot,
    ManagedNodeOverride? CandidatePinOverride = null, bool UseExplicitPin = false);

/// <summary>
/// Host callbacks for <see cref="RuntimeService"/> (configured by DartController or standalone tests).
/// Lifecycle callbacks run inside CoreLifecycleLane (must not re-enter it) and outside AppStore._gate.
/// Active lane CancellationTokens propagate into async hooks; async hook exceptions trigger rollback/cleanup,
/// while synchronous notification hooks are expected to remain non-throwing.
/// </summary>
public sealed class RuntimeServiceHooks {
    public Func<int> GetCurrentMixedPort { get; init; } = static () => 0;
    public Action<bool>? SetLastRunning { get; init; }
    public Func<bool> IsEnglish { get; init; } = static () => true;
    public Action? ClearLastProxyStates { get; init; }
    public Action? ResetLiveCaches { get; init; }
    public Action? StartRuntimeLoops { get; init; }
    public Action? StopRuntimeLoops { get; init; }
    public Action? ClearActiveSweepNodes { get; init; }
    public Action? MarkSavedPendingStartIfStopped { get; init; }
    public Action? TrimIfDeepSleep { get; init; }
    public Action? AfterHotReloadApplied { get; init; }
    public Action? RaiseStateChanged { get; init; }
    public Action? ReconcilePendingRecoveryOnApplySuccess { get; init; }
    public Func<HydratedSubscription, AppSettings, CancellationToken, ManagedNodeOverride?, bool, Task>? ApplyProfileContextAsync { get; init; }
    public Func<string, string>? RedactMessage { get; init; }
}

public sealed class RuntimeService {
    public const string CoreLifecycleLane = "core-lifecycle";
    public const string RoutingSelectionLane = "routing-selection";
    public const string ProbeAndTestLane = "probe-and-test";

    internal sealed class LifecycleScopeBox {
        private object? _token;
        public object? Token { get => Volatile.Read(ref _token); set => Volatile.Write(ref _token, value); }
        public void Clear(object expected) => Interlocked.CompareExchange(ref _token, null, expected);
        public void ClearAll() => Volatile.Write(ref _token, null);
    }

    internal sealed class DeferredLifecycleScope : IDisposable {
        internal readonly LifecycleScopeBox Box = new();
        private readonly RuntimeService _owner;
        private readonly LifecycleScopeBox? _prev;
        private int _disposed;
        internal DeferredLifecycleScope(RuntimeService owner) {
            _owner = owner;
            _prev = owner._lifecycleScope.Value;
            owner._lifecycleScope.Value = Box;
        }
        public void Dispose() {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            Box.ClearAll();
            _owner._lifecycleScope.Value = _prev;
        }
    }

    public sealed class LifecycleGuard : IDisposable {
        private readonly RuntimeService _owner;
        private readonly OperationCoordinator.ExclusiveLaneGuard _inner;
        private readonly LifecycleScopeBox _box;
        private readonly object _token;
        private int _disposed;
        internal LifecycleGuard(
            RuntimeService owner, OperationCoordinator.ExclusiveLaneGuard inner, LifecycleScopeBox box, object token) =>
            (_owner, _inner, _box, _token) = (owner, inner, box, token);
        public CancellationToken Token => _inner.Token;
        internal bool IsSlotCancelled => _inner.Slot.IsCancellationRequested;
        public void Dispose() {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            _box.Clear(_token);
            Interlocked.CompareExchange(ref _owner._activeLifecycleToken, null, _token);
            _inner.Dispose();
        }
    }

    private readonly CoreManager _core;
    private readonly ClashApiClient _api;
    private readonly SystemProxyService _sysProxy;
    private readonly ConnectionSnapshotService _conns;
    private readonly OperationCoordinator _ops;
    private readonly ConfigApplyTracker _tracker;
    private readonly RuntimeServiceHooks _hooks;
    private readonly AppStore? _store;
    private readonly AsyncLocal<LifecycleScopeBox?> _lifecycleScope = new();
    private readonly Lock _liveGroupsGate = new();
    private volatile object? _activeLifecycleToken;
    private HashSet<string> _liveRoutedSelectGroups = new(ScOrd);
    private RunningCoreTopology? _runningTopology;
    private volatile FletchCapabilities _capabilities = FletchCapabilities.AllSupported;
    private volatile bool _systemProxyOn, _intendedSysProxy, _coreIntended, _shuttingDown, _fallbackDirty;
    private volatile bool _lastHotReloadOutcomeUnknown, _forceCoreRunningForTest;
    private long _coreGen, _lifecycleEntryCount, _reentrancyViolationCount, _startCallCount, _stopCallCount;
    private long _hotReloadCallCount, _livePatchCallCount;
    private int _runtimeState = (int)CoreRuntimeState.Stopped;

    public RuntimeService(
        CoreManager core, ClashApiClient api, SystemProxyService systemProxy, ConnectionSnapshotService connections,
        OperationCoordinator operations, ConfigApplyTracker applyTracker, RuntimeServiceHooks? hooks = null,
        AppStore? store = null) {
        _core = core ?? throw new ArgumentNullException(nameof(core));
        _api = api ?? throw new ArgumentNullException(nameof(api));
        _sysProxy = systemProxy ?? throw new ArgumentNullException(nameof(systemProxy));
        _conns = connections ?? throw new ArgumentNullException(nameof(connections));
        _ops = operations ?? throw new ArgumentNullException(nameof(operations));
        _tracker = applyTracker ?? throw new ArgumentNullException(nameof(applyTracker));
        _hooks = hooks ?? new();
        _store = store;
    }

    internal Func<HydratedSubscription, AppSettings, BuiltCoreConfig, CancellationToken, Task<bool>>? HotReloadTestHook { get; set; }
    internal Func<ConfigApplyTicket, CancellationToken, Task>? BeforeConfirmAppliedHookForTest { get; set; }
    internal int VerifyReloadTimeoutMsForTest { get; set; } = 2500;
    internal Func<PreparedKernelApply, CancellationToken, Task>? StartCoreTestHook { get; set; }
    internal Func<Task>? StopCoreTestHook { get; set; }
    internal bool ForceCoreRunningForTest { get => _forceCoreRunningForTest; set => _forceCoreRunningForTest = value; }

    public CoreRuntimeState RuntimeState {
        get => (CoreRuntimeState)Volatile.Read(ref _runtimeState);
        internal set => Volatile.Write(ref _runtimeState, (int)value);
    }
    public long CurrentCoreGeneration => Volatile.Read(ref _coreGen);
    public long AdvanceCoreGeneration() => Interlocked.Increment(ref _coreGen);
    public RunningCoreTopology? RunningTopology {
        get => Volatile.Read(ref _runningTopology);
        internal set => Volatile.Write(ref _runningTopology, value);
    }
    public FletchCapabilities Capabilities => _capabilities;
    public void SetCapabilities(FletchCapabilities capabilities) {
        var next = capabilities ?? FletchCapabilities.AllSupported;
        _capabilities = next;
        _tracker.Capabilities = next;
    }
    public bool IsCoreProcessRunning => _core.IsRunning;
    public bool IsCoreRunning => _core.IsRunning || _forceCoreRunningForTest;
    public bool CoreIntended { get => _coreIntended; internal set => _coreIntended = value; }
    public bool ActiveOrIntended => IsCoreRunning || _coreIntended;
    public bool SystemProxyOn { get => _systemProxyOn; internal set => _systemProxyOn = value; }
    public bool IntendedSysProxy { get => _intendedSysProxy; internal set => _intendedSysProxy = value; }
    public bool HasSystemProxy => _systemProxyOn || _intendedSysProxy;
    public bool ShuttingDown { get => _shuttingDown; internal set => _shuttingDown = value; }
    public bool FallbackDirty { get => _fallbackDirty; internal set => _fallbackDirty = value; }
    public bool LastHotReloadOutcomeUnknown => _lastHotReloadOutcomeUnknown;
    public bool IsInLifecycleLane =>
        _lifecycleScope.Value?.Token is { } tok && ReferenceEquals(tok, _activeLifecycleToken);
    public bool IsLifecycleBusy => _ops.IsLaneBusy(CoreLifecycleLane);
    public long LifecycleEntryCount => Volatile.Read(ref _lifecycleEntryCount);
    public long ReentrancyViolationCount => Volatile.Read(ref _reentrancyViolationCount);
    public long StartCallCount => Volatile.Read(ref _startCallCount);
    public long StopCallCount => Volatile.Read(ref _stopCallCount);
    public long HotReloadCallCount => Volatile.Read(ref _hotReloadCallCount);
    public long LivePatchCallCount => Volatile.Read(ref _livePatchCallCount);

    public bool IsSameRunningGeneration(long expectedGen) =>
        !_shuttingDown && IsCoreRunning && Volatile.Read(ref _coreGen) == expectedGen;
    public bool IsLiveRoutedSelectGroup(string groupName) { lock (_liveGroupsGate) return _liveRoutedSelectGroups.Contains(groupName); }

    internal static string MapOutbound(string tok) => tok switch { "direct" => "DIRECT", "reject" => "REJECT", _ => tok };
    internal static string? ResolveOverrideOutbound(string mode, string? def) =>
        (mode switch { "direct" => "DIRECT", "reject" => "REJECT", "proxy" => ProxyGroup, _ => def }) is { } r ? MapOutbound(r) : null;
    internal static async Task<TOut[]> RunBoundedAsync<TIn, TOut>(
        IEnumerable<TIn> items, int max, CancellationToken ct, Func<TIn, Task<TOut>> fn) {
        using var sem = new SemaphoreSlim(max, max);
        return await CA(Task.WhenAll(items.Select(async x => {
            await CA(sem.WaitAsync(ct));
            try { return await CA(fn(x)); } finally { sem.Release(); }
        })));
    }

    internal long AttachMockRunningCoreForTest(int apiPort, AppSettings? topologySettings = null) {
        _api.Configure(apiPort, "");
        _forceCoreRunningForTest = true;
        var gen = AdvanceCoreGeneration();
        RuntimeState = CoreRuntimeState.Running;
        if (topologySettings != null) RunningTopology = RunningCoreTopology.Capture(topologySettings, _capabilities);
        return gen;
    }
    internal void BeginShutdownState() => (_shuttingDown, _coreIntended, _forceCoreRunningForTest) = (true, false, false);
    internal void FinishShutdownState() {
        RuntimeState = CoreRuntimeState.Stopped;
        _tracker.ClearApplied();
    }

    private string Redact(string msg) => _hooks.RedactMessage?.Invoke(msg) ?? msg;
    private Task StopCoreBackendAsync() => StopCoreTestHook != null ? StopCoreTestHook() : _core.StopAsync();
    private void EnsureNotReentrantLifecycle() {
        if (!IsInLifecycleLane) return;
        Interlocked.Increment(ref _reentrancyViolationCount);
        throw new InvalidOperationException("Nested re-entry into CoreLifecycleLane is prohibited.");
    }
    private async Task<T> ExecuteInLifecycleScopeAsync<T>(Func<CancellationToken, Task<T>> work, CancellationToken ct) {
        Interlocked.Increment(ref _lifecycleEntryCount);
        var token = new object();
        var prev = _lifecycleScope.Value;
        var box = new LifecycleScopeBox { Token = token };
        (_activeLifecycleToken, _lifecycleScope.Value) = (token, box);
        try { return await CA(work(ct)); } finally {
            box.Clear(token);
            _lifecycleScope.Value = prev;
            Interlocked.CompareExchange(ref _activeLifecycleToken, null, token);
        }
    }

    public Task RunLifecycleAsync(Func<CancellationToken, Task> work, CancellationToken ct = default) {
        EnsureNotReentrantLifecycle();
        return _ops.RunLatestAsync(CoreLifecycleLane, opCt => ExecuteInLifecycleScopeAsync<int>(async t => {
            await CA(work(t));
            return 0;
        }, opCt), ct);
    }
    public Task<T> RunLifecycleAsync<T>(Func<CancellationToken, Task<T>> work, CancellationToken ct = default) {
        EnsureNotReentrantLifecycle();
        return _ops.RunLatestAsync(CoreLifecycleLane, opCt => ExecuteInLifecycleScopeAsync(work, opCt), ct);
    }
    public Task RunExclusiveStopAsync(bool rememberStopped = true, CancellationToken ct = default) {
        EnsureNotReentrantLifecycle();
        return _ops.RunExclusiveAsync(CoreLifecycleLane, opCt => ExecuteInLifecycleScopeAsync<int>(async _ => {
            await CA(CancelAuxLanesAsync());
            await CA(StopUnlockedAsync(rememberStopped));
            return 0;
        }, opCt), cancelInFlight: true, linkShutdown: false, ct: ct);
    }
    public Task RunExclusiveLifecycleAsync(
        Func<CancellationToken, Task> work, bool cancelInFlight = false, bool linkShutdown = true, CancellationToken ct = default) {
        EnsureNotReentrantLifecycle();
        return _ops.RunExclusiveAsync(CoreLifecycleLane, opCt => ExecuteInLifecycleScopeAsync<int>(async t => {
            await CA(work(t));
            return 0;
        }, opCt), cancelInFlight, linkShutdown, ct);
    }
    public async Task RunCancellableLifecycleAsync(
        Func<CancellationToken, Task> work, bool cancelInFlight = false, int timeoutMs = Timeout.Infinite,
        CancellationToken ct = default) {
        EnsureNotReentrantLifecycle();
        using var guard = await CA(_ops.AcquireCancellableGuardAsync(CoreLifecycleLane, cancelInFlight, timeoutMs, ct));
        if (guard == null) return;
        await CA(ExecuteInLifecycleScopeAsync<int>(async t => {
            await CA(work(t));
            return 0;
        }, guard.Token));
    }
    internal DeferredLifecycleScope EnterDeferredLifecycleScope() {
        EnsureNotReentrantLifecycle();
        return new(this);
    }
    public Task<LifecycleGuard?> AcquireCancellableLifecycleGuardAsync(
        bool cancelInFlight = false, int timeoutMs = Timeout.Infinite, CancellationToken ct = default) {
        EnsureNotReentrantLifecycle();
        var box = new LifecycleScopeBox();
        _lifecycleScope.Value = box;
        return AcquireLifecycleGuardCoreAsync(box, cancelInFlight, timeoutMs, ct);
    }
    internal Task<LifecycleGuard?> AcquireCancellableLifecycleGuardAsync(
        DeferredLifecycleScope scope, bool cancelInFlight = false, int timeoutMs = Timeout.Infinite,
        CancellationToken ct = default) {
        EnsureNotReentrantLifecycle();
        return AcquireLifecycleGuardCoreAsync(scope.Box, cancelInFlight, timeoutMs, ct);
    }
    private async Task<LifecycleGuard?> AcquireLifecycleGuardCoreAsync(
        LifecycleScopeBox box, bool cancelInFlight, int timeoutMs, CancellationToken ct) {
        var inner = await CA(_ops.AcquireCancellableGuardAsync(CoreLifecycleLane, cancelInFlight, timeoutMs, ct));
        if (inner == null) return null;
        Interlocked.Increment(ref _lifecycleEntryCount);
        var token = new object();
        (_activeLifecycleToken, box.Token) = (token, token);
        return new LifecycleGuard(this, inner, box, token);
    }
    public Task<IDisposable?> AcquireExclusiveLifecycleGuardAsync(
        bool cancelInFlight = false, int timeoutMs = Timeout.Infinite, CancellationToken ct = default) =>
        AsDisposableAsync(AcquireCancellableLifecycleGuardAsync(cancelInFlight, timeoutMs, ct));
    private static async Task<IDisposable?> AsDisposableAsync(Task<LifecycleGuard?> task) => await CA(task);
    public Task RunRoutingAsync(Func<CancellationToken, Task> work, CancellationToken ct = default) =>
        _ops.RunLatestAsync(RoutingSelectionLane, work, ct);
    public Task<T> RunRoutingAsync<T>(Func<CancellationToken, Task<T>> work, CancellationToken ct = default) =>
        _ops.RunLatestAsync(RoutingSelectionLane, work, ct);
    public async Task RunRoutingOrRestartAsync(
        Func<CancellationToken, Task<bool>> work, Func<CancellationToken, Task> restartAsync,
        CancellationToken ct = default, bool raiseAfter = false) {
        if (!await CA(_ops.RunLatestAsync(RoutingSelectionLane, work, ct))) return;
        await CA(restartAsync(ct));
        if (raiseAfter) _hooks.RaiseStateChanged?.Invoke();
    }
    public Task<T> RunProbeAsync<T>(Func<CancellationToken, Task<T>> work, CancellationToken ct = default) =>
        _ops.RunLatestAsync(ProbeAndTestLane, work, ct);
    public Task CancelProbeLaneAsync() => _ops.CancelLaneAsync(ProbeAndTestLane);
    public Task CancelRoutingLaneAsync() => _ops.CancelLaneAsync(RoutingSelectionLane);
    public Task CancelAuxLanesAsync() =>
        Task.WhenAll(_ops.CancelLaneAsync(ProbeAndTestLane), _ops.CancelLaneAsync(RoutingSelectionLane));

    public async Task<bool> SelectProxySafeAsync(string group, string target, CancellationToken ct, bool swallow = false) {
        try {
            await CA(_api.SelectProxyAsync(group, target, ct));
            Interlocked.Increment(ref _livePatchCallCount);
            _hooks.ClearLastProxyStates?.Invoke();
            return true;
        } catch (OperationCanceledException) { throw; } catch when (swallow) { return false; }
    }
    public async Task PatchModeAsync(string nextMode, CancellationToken ct = default, bool selectGlobalProxy = false) {
        if (selectGlobalProxy && Eq(nextMode, "global")) await CA(SelectProxySafeAsync(GlobalGroup, ProxyGroup, ct));
        await CA(_api.PatchModeAsync(nextMode, ct));
        Interlocked.Increment(ref _livePatchCallCount);
    }
    public async Task PatchLogLevelAsync(string rawOrNormalizedLevel, CancellationToken ct = default) {
        var norm = NormalizeLogLevel(rawOrNormalizedLevel);
        await CA(_api.PatchLogLevelAsync(ToKernelLogLevel(norm), ct));
        Interlocked.Increment(ref _livePatchCallCount);
        _core.AppendGuiLog($"Core log level switched to {norm} (live).");
    }
    public async Task PatchTunMtuAsync(int rawOrNormalizedMtu, CancellationToken ct = default) {
        var norm = NormalizeTunMtu(rawOrNormalizedMtu);
        await CA(_api.PatchTunMtuAsync(norm, ct));
        Interlocked.Increment(ref _livePatchCallCount);
        if (RunningTopology is { } topo) RunningTopology = topo with { Mtu = norm };
        _core.AppendGuiLog($"TUN MTU switched to {norm} (live).");
    }
    public async Task PatchLanBindingAsync(bool allowLan, string? rawOrNormalizedBindAddress, CancellationToken ct = default) {
        var normBind = NormalizeBindAddress(rawOrNormalizedBindAddress);
        await CA(_api.PatchLanBindingAsync(allowLan, normBind, ct));
        Interlocked.Increment(ref _livePatchCallCount);
        if (RunningTopology is { } topo) RunningTopology = topo with { AllowLan = allowLan, BindAddress = normBind };
        _core.AppendGuiLog($"LAN proxy sharing {(allowLan ? $"enabled ({normBind})" : "disabled")} (live).");
    }
    public bool ConfirmLivePatch(long expectedCoreGen, Func<ConfigInputSnapshot, ConfigInputSnapshot> mutateSingleField) {
        if (_store == null) return false;
        var desired = _tracker.CaptureDesiredSnapshot(_store);
        return _tracker.TryConfirmLivePatch(
            expectedCoreGen, CurrentCoreGeneration, mutateSingleField, desired, _hooks.IsEnglish(), out _);
    }
    public async Task<bool> PatchLiveOrRestartAsync(
        bool canPatch, bool changed, Func<Task> patch, long expectedCoreGen,
        Func<ConfigInputSnapshot, ConfigInputSnapshot> mutateApplied,
        Func<CancellationToken, Task> restartFallbackAsync, CancellationToken ct = default) {
        var hot = false;
        if (canPatch) {
            try {
                await CA(patch());
                hot = true;
                ConfirmLivePatch(expectedCoreGen, mutateApplied);
            } catch (OperationCanceledException) { throw; } catch when (changed) { await CA(restartFallbackAsync(ct)); return false; } catch { }
        } else if (!ActiveOrIntended) _hooks.MarkSavedPendingStartIfStopped?.Invoke();
        _hooks.RaiseStateChanged?.Invoke();
        return hot;
    }

    public async Task ToggleSysProxyAsync(bool enable, int port, bool setIntended, CancellationToken ct = default) {
        if (enable) {
            if (!await CA(_sysProxy.EnableOwnedProxyAsync(port, ct))) return;
            _systemProxyOn = true;
            if (setIntended) _intendedSysProxy = true;
            _sysProxy.StartGuard(() => (_systemProxyOn && _core.IsRunning, _hooks.GetCurrentMixedPort()));
            return;
        }
        _sysProxy.StopGuard();
        if (_systemProxyOn || setIntended) {
            await CA(_sysProxy.DisableOwnedProxyAsync());
            _systemProxyOn = false;
        }
        if (setIntended) _intendedSysProxy = false;
    }
    public async Task TeardownStoppedUnlockedAsync(bool resetConns, bool keepSysProxy = false) {
        RunningTopology = null;
        _hooks.StopRuntimeLoops?.Invoke();
        _api.ClearDelayCaches();
        _api.ResetSessionTraffic();
        if (resetConns) _hooks.ClearActiveSweepNodes?.Invoke();
        if (!keepSysProxy) await CA(ToggleSysProxyAsync(false, 0, false, default));
        if (resetConns) _conns.ResetSession();
        else _conns.Invalidate();
    }
    public async Task ApplyInitialPolicyGroupSelectionsAsync(
        HydratedSubscription prof, AppSettings s, BuiltCoreConfig built, CancellationToken ct) {
        var liveSelect = new HashSet<string>(ScOrd);
        if (!s.UseBuiltinRules && prof.PolicyGroups.Count > 0) {
            List<(string Group, string Target)> pending = [];
            foreach (var g in built.ExpandedGroups) {
                if (g.Type != "select") continue;
                var ov = built.EffectiveOverrides.GetValueOrDefault(g.Name, "source");
                if (!built.LocalNodeTakeover && ov == "source") liveSelect.Add(g.Name);
                var first = g.Members.FirstOrDefault();
                var mapped = ResolveOverrideOutbound(ov, !string.IsNullOrEmpty(g.Default) ? g.Default : first);
                if (!string.IsNullOrEmpty(mapped) && !Eq(mapped, first)) pending.Add((g.Name, mapped));
            }
            if (pending.Count > 0) await CA(RunBoundedAsync(pending, 8, ct, async it => {
                await CA(SelectProxySafeAsync(it.Group, it.Target, ct, true));
                return 0;
            }));
        }
        lock (_liveGroupsGate) _liveRoutedSelectGroups = liveSelect;
    }

    public async Task<bool> ConfirmAppliedTicketAsync(
        ConfigApplyTicket ticket, bool completePendingRecovery, CancellationToken ct) {
        if (BeforeConfirmAppliedHookForTest is { } hook) await CA(hook(ticket, ct));
        var desired = _store != null ? _tracker.CaptureDesiredSnapshot(_store) : ticket.InputSnapshot;
        var confirmed = _tracker.TryConfirmApplied(
            ticket, CurrentCoreGeneration, desired, _hooks.IsEnglish(), out _, out var matchesDesired);
        if (confirmed && matchesDesired && completePendingRecovery)
            _hooks.ReconcilePendingRecoveryOnApplySuccess?.Invoke();
        return confirmed;
    }
    private static List<string> BuildVerificationProbeNames(HydratedSubscription prof) {
        List<string> names = [ProxyGroup];
        foreach (var n in prof.Nodes) {
            if (n != null && ProxyProtocolCatalog.IsNodeSupported(n, out _) && HasText(n.Name)
                && !Ccb.ReservedNodeNamesIgnoreCase.Contains(n.Name) && !names.Contains(n.Name, ScOrd)) {
                names.Add(n.Name);
                if (names.Count >= 4) break;
            }
        }
        return names;
    }

    public async Task<ConfigApplyTicket?> StartCandidateUnlockedAsync(
        PreparedKernelApply prepared, CancellationToken ct, bool? preserveSysProxy = null,
        long? reqSeq = null, bool completePendingRecovery = true, bool confirmApplied = true,
        ApplyAttemptRef? attemptRef = null) {
        if (_shuttingDown) return null;
        ct.ThrowIfCancellationRequested();
        var (prof, s, built, inputSnap) = (prepared.Profile, prepared.Settings, prepared.Built, prepared.InputSnapshot);
        var (prevIntended, prevConsistency) = (_coreIntended, _tracker.State);
        _coreIntended = true;
        if (RuntimeState is not (CoreRuntimeState.Restarting or CoreRuntimeState.Recovering))
            RuntimeState = CoreRuntimeState.Starting;
        _tracker.MarkApplying();
        void RestorePendingConsistency() => _tracker.RestoreFromApplying(prevConsistency);
        try {
            Interlocked.Increment(ref _startCallCount);
            _api.Configure(s.ClashApiPort, _core.ClashApiSecret);
            _api.ClearDelayCaches();
            _conns.Invalidate();
            var startGen = AdvanceCoreGeneration();
            if (attemptRef != null) attemptRef.TargetCoreGen = startGen;
            if (StartCoreTestHook != null) await CA(StartCoreTestHook(prepared, ct));
            else {
                await CA(_core.StartAsync(built.Yaml, s.MixedPort, s.ClashApiPort, s.EnableTun, _api, ct));
                if (await CA(TryAsync(() => _api.GetFletchInfoAsync(ct))) is { } info)
                    SetCapabilities(FletchCapabilities.FromInfo(info));
            }
            (RunningTopology, _fallbackDirty) = (RunningCoreTopology.Capture(s, _capabilities), false);
            await CA(ApplyInitialPolicyGroupSelectionsAsync(prof, s, built, ct));
            if (_hooks.ApplyProfileContextAsync is { } applyCtx)
                await CA(applyCtx(prof, s, ct, prepared.CandidatePinOverride, prepared.UseExplicitPin));
            if (_shuttingDown || ct.IsCancellationRequested) {
                await CA(StopCoreBackendAsync());
                if (_systemProxyOn) await CA(ToggleSysProxyAsync(false, 0, false, default));
                (RunningTopology, _coreIntended) = (null, !_shuttingDown && prevIntended);
                RuntimeState = CoreRuntimeState.Stopped;
                _tracker.ClearApplied();
                RestorePendingConsistency();
                ct.ThrowIfCancellationRequested();
                return null;
            }
            _hooks.SetLastRunning?.Invoke(true);
            var wantSys = _intendedSysProxy = !s.EnableTun && (preserveSysProxy ?? s.AutoSetSystemProxy);
            if (wantSys || _systemProxyOn) await CA(ToggleSysProxyAsync(wantSys, s.MixedPort, false, ct));
            RuntimeState = CoreRuntimeState.Running;
            var ticket = _tracker.CreateTicket(inputSnap, prof, startGen, reqSeq);
            if (confirmApplied) await CA(ConfirmAppliedTicketAsync(ticket, completePendingRecovery, ct));
            _hooks.TrimIfDeepSleep?.Invoke();
            _hooks.StartRuntimeLoops?.Invoke();
            _hooks.RaiseStateChanged?.Invoke();
            return ticket;
        } catch {
            var alive = StartCoreTestHook != null ? IsCoreRunning : _core.IsRunning;
            if (!alive) {
                _coreIntended = prevIntended;
                RuntimeState = CoreRuntimeState.Stopped;
                _tracker.ClearApplied();
                if (_systemProxyOn) await CA(TryAsync(() => ToggleSysProxyAsync(false, 0, false, default)));
            }
            RestorePendingConsistency();
            throw;
        }
    }

    public async Task<(bool Reloaded, ConfigApplyTicket? Ticket)> TryHotReloadCandidateUnlockedAsync(
        PreparedKernelApply prepared, CancellationToken ct, bool closeConns = false,
        long? reqSeq = null, bool completePendingRecovery = true, bool confirmApplied = true,
        ApplyAttemptRef? attemptRef = null) {
        _lastHotReloadOutcomeUnknown = false;
        var (prof, s, built, inputSnap) = (prepared.Profile, prepared.Settings, prepared.Built, prepared.InputSnapshot);
        if (_shuttingDown || !IsCoreRunning || RunningTopology is not { } topo) return (false, null);
        if (topo != RunningCoreTopology.Capture(s, _capabilities)) return (false, null);
        if (_core.IsRunningViaHelper && prof.ClashProxyProviders.Values.Any(static r =>
            r != null && r.TryGetValue("type", out var t) && t.ValueKind == JsonValueKind.String && EqIc(t.GetString(), "file")))
            return (false, null);
        var gen = CurrentCoreGeneration;
        if (attemptRef != null) attemptRef.TargetCoreGen = gen;
        var ticket = _tracker.CreateTicket(inputSnap, prof, gen, reqSeq);
        var (prevRt, prevConsistency) = (RuntimeState, _tracker.State);
        RuntimeState = CoreRuntimeState.Reloading;
        _tracker.MarkApplying();
        var committed = false;
        try {
            Interlocked.Increment(ref _hotReloadCallCount);
            if (_core.IsRunningViaHelper) {
                await CA(Fu.WriteTextAtomicAsync(_core.ConfigYamlPath, built.Yaml, flushToDisk: false, ct));
            }
            var reloaded = false;
            try {
                reloaded = HotReloadTestHook != null
                    ? await CA(HotReloadTestHook(prof, s, built, ct))
                    : _core.IsRunningViaHelper
                        ? await CA(_core.ReloadElevatedConfigAsync(ct))
                        : await CA(_api.ReloadConfigsAsync(built.Yaml, ct));
            } catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; } catch (TimeoutException tex) {
                _core.AppendGuiLog($"Hot config reload timed out; verifying live kernel state ({Redact(tex.Message)}).");
                var probeNames = BuildVerificationProbeNames(prof);
                var expectedKernelMode = EqIc(s.ClashMode, "block") ? "rule" : s.ClashMode;
                var verified = await CA(_api.VerifyRuntimeConfigAsync(
                    expectedKernelMode, probeNames, built.Rules.Count, VerifyReloadTimeoutMsForTest, ct));
                if (verified && IsSameRunningGeneration(gen)) {
                    _core.AppendGuiLog("Hot config reload verified as applied after HTTP timeout.");
                    reloaded = true;
                } else {
                    _lastHotReloadOutcomeUnknown = true;
                    _core.AppendGuiLog("Hot config reload could not be verified after HTTP timeout; falling back.");
                    return (false, null);
                }
            } catch (Exception ex) {
                _core.AppendGuiLog($"Hot config reload fell back to restart: {Redact(ex.Message)}");
                return (false, null);
            }
            if (!reloaded || !IsSameRunningGeneration(gen)) return (false, null);
            if (!_core.IsRunningViaHelper) await CA(TryAsync(() => Fu.WriteTextAtomicAsync(_core.ConfigYamlPath, built.Yaml, flushToDisk: false, ct)));
            _hooks.ResetLiveCaches?.Invoke();
            _fallbackDirty = false;
            if (closeConns) await CA(TryAsync(() => _api.CloseAllConnectionsAsync(ct)));
            await CA(ApplyInitialPolicyGroupSelectionsAsync(prof, s, built, ct));
            if (_hooks.ApplyProfileContextAsync is { } applyCtx)
                await CA(applyCtx(prof, s, ct, prepared.CandidatePinOverride, prepared.UseExplicitPin));
            RuntimeState = CoreRuntimeState.Running;
            if (confirmApplied) await CA(ConfirmAppliedTicketAsync(ticket, completePendingRecovery, ct));
            committed = true;
            _hooks.AfterHotReloadApplied?.Invoke();
            _hooks.RaiseStateChanged?.Invoke();
            return (true, ticket);
        } finally {
            if (!committed) {
                RuntimeState = IsCoreRunning ? prevRt : CoreRuntimeState.Stopped;
                _tracker.RestoreFromApplying(
                    prevConsistency == RuntimeConsistencyState.Applying ? RuntimeConsistencyState.Synced : prevConsistency);
            }
        }
    }

    public async Task<ConfigApplyTicket> ReloadOrRestartCandidateUnlockedAsync(
        PreparedKernelApply prepared, CancellationToken opCt, bool? preserveSysProxy = null, bool closeConns = false,
        bool allowHotReloadWithPreserve = false, long? reqSeq = null, bool completePendingRecovery = true,
        bool confirmApplied = true, ApplyAttemptRef? attemptRef = null) {
        if (preserveSysProxy == null || allowHotReloadWithPreserve) {
            var (reloaded, hotTicket) = await CA(TryHotReloadCandidateUnlockedAsync(
                prepared, opCt, closeConns, reqSeq, completePendingRecovery, confirmApplied, attemptRef));
            if (reloaded && hotTicket != null) return hotTicket;
        }
        var reloadUnknown = _lastHotReloadOutcomeUnknown;
        if (StartCoreTestHook == null && ((_forceCoreRunningForTest && !_core.IsRunning) || _core.ResolveBinaryPath(true) == null)) {
            if (reloadUnknown)
                throw new RuntimeApplyUnknownException("Hot config reload timed out and live kernel state could not be verified.");
            throw new InvalidOperationException("Hot config reload failed and core binary is unavailable for restart.");
        }
        var wasSys = preserveSysProxy ?? HasSystemProxy;
        RuntimeState = CoreRuntimeState.Restarting;
        await CA(StopUnlockedAsync(false, keepSysProxyForHandover: prepared.Settings.EnableTun && _systemProxyOn));
        opCt.ThrowIfCancellationRequested();
        try {
            return (await CA(StartCandidateUnlockedAsync(
                prepared, opCt, wasSys, reqSeq, completePendingRecovery, confirmApplied, attemptRef)))
                ?? _tracker.CreateTicket(prepared.InputSnapshot, prepared.Profile, CurrentCoreGeneration, reqSeq);
        } catch (Exception ex) when (reloadUnknown && IsCoreRunning) {
            throw new RuntimeApplyUnknownException(ex.Message, ex);
        }
    }

    public async Task StopUnlockedAsync(bool rememberStopped, bool keepSysProxyForHandover = false) {
        Interlocked.Increment(ref _stopCallCount);
        if (rememberStopped) (_coreIntended, _intendedSysProxy) = (false, false);
        if (RuntimeState is not (CoreRuntimeState.Restarting or CoreRuntimeState.Recovering))
            RuntimeState = CoreRuntimeState.Stopping;
        AdvanceCoreGeneration();
        await CA(TeardownStoppedUnlockedAsync(true, !rememberStopped && keepSysProxyForHandover));
        await CA(StopCoreBackendAsync());
        if (rememberStopped) _hooks.SetLastRunning?.Invoke(false);
        _tracker.ClearApplied();
        if (RuntimeState == CoreRuntimeState.Stopping) RuntimeState = CoreRuntimeState.Stopped;
        _tracker.RestoreFromApplying(RuntimeConsistencyState.Synced);
        _hooks.RaiseStateChanged?.Invoke();
    }
}
