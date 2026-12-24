using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Text.Json;
using Dart.Core.Converter;
using Dart.Core.Models;
using Dart.Core.Parsers;
using Dart.Core.Services;
using Dart.Core.Smart;
using Dart.Core.Storage;
using Dart.Core.SystemIntegration;
using Ccb = Dart.Core.Converter.CoreConfigBuilder;
using Fu = Dart.Core.Storage.FileUtils;
using Jc = Dart.Core.Serialization.DartJsonContext;
using Pgn = Dart.Core.Parsers.PolicyGroupNormalizer;
using static Dart.Core.Models.AppConstants;
using static Dart.Core.Models.Rt;

namespace Dart.Core.Runtime;

public sealed class DartController : IDisposable {
    public const string CoreLifecycleLane = RuntimeService.CoreLifecycleLane;
    public const string RoutingSelectionLane = RuntimeService.RoutingSelectionLane;
    public const string ProbeAndTestLane = RuntimeService.ProbeAndTestLane;
    public const string CustomOnlyProfileId = AppConstants.CustomOnlyProfileId;
    private const string GProxy = ProxyGroup, GAuto = AutoGroup, GSmart = SmartGroup, GFallback = FallbackGroup;

    private enum LiveRoutingCommitResult { NotApplied, StaleGeneration, Committed }
    private sealed record ActiveSweepNodesSnapshot(string ProfileId, List<ProxyNode> RoutableNodes, bool HasProxyProviders);
    private sealed record DesiredSnapshotCacheEntry(StoreStateStamp Stamp, ConfigInputSnapshot Snapshot);
    private sealed class MutationServiceHost(DartController owner) : IMutationServiceHost {
        public bool IsEnglish => owner.IsEn;
        public void MarkSavedPendingStartIfStopped() => owner.MarkSavedPendingStartIfStopped();
        public void RefreshRecoverySummary() => owner.RefreshRecoverySummarySnapshot();
        public void RaiseStateChanged() => owner.RaiseStateChanged();
        public void Log(string message) => owner.Log(message);
        public long BeginTxLog(string operation, string? resourceId = null) => owner.BeginTxLog(operation, resourceId);
        public void EndTxLog(long txId, string operation, OperationResultStatus status, long elapsedMs, string? detail = null) =>
            owner.EndTxLog(txId, operation, status, elapsedMs, detail);
    }

    private readonly SemaphoreSlim _sweepLock = new(1, 1), _recoveryLock = new(1, 1);
    private readonly Lock _crashLock = new(), _smartLock = new(), _wakeGate = new(), _loopCtsLock = new(), _nodeCacheLock = new();
    private readonly Queue<long> _crashTimestamps = new();
    private readonly AutoNodeSelector _autoSelector = new();
    private readonly RecoveryCoordinator _recovery;
    private readonly ConfigApplyTracker _applyTracker;
    private readonly RuntimeService _runtime;
    private readonly RuleService _rules;
    private readonly ProfileActivationService _activation;
    private readonly SubscriptionNodeService _subNodes;
    private readonly BackupRestoreService _backupRestore;
    private readonly RecoveryHostCallbacks _recoveryHost;
    private readonly StagedAssetUpdateHost _assetUpdateHost;
    private readonly ControlPipeServer _controlServer;
    private readonly string? _customDataDir;
    private SmartSelectionEngine? _smart;
    private CancellationTokenSource? _runtimeLoopsCts, _bgTimersCts, _activeTrafficCts;
    private CancellationToken _runtimeLoopsToken;
    private volatile ActiveSweepNodesSnapshot? _activeSweepNodes;
    private volatile bool _isDeepSleep, _isDisplayOff, _isLowPower, _netAddrSub, _initReachDone;
    private long _transientTrafficUntil, _coreStartedMs, _recoverySeq, _lastRecoveryMs, _lastSmartInspectMs;
    private TaskCompletionSource _trafficWake = WakeTcs(), _sweepWake = WakeTcs();
    private string _lastPhysNetKey = "", _cachedBaseNodesKey = "", _cachedNodesKey = "";
    private int _overrideFailStreak, _prewarmInFlight, _pendingPowerResume, _lastSmartInspectLimit;
    private List<ProxyNode>? _cachedBaseNodes, _cachedNodes;
    private volatile IReadOnlyDictionary<string, ClashProxyState>? _lastProxyStates;
    private DesiredSnapshotCacheEntry? _desiredSnapshotCache;
    private volatile bool _bypassDesiredSnapshotCacheForTest;

    internal bool BypassDesiredSnapshotCacheForTest {
        get => _bypassDesiredSnapshotCacheForTest;
        set => _bypassDesiredSnapshotCacheForTest = value;
    }
    internal Func<HydratedSubscription, AppSettings, BuiltCoreConfig, CancellationToken, Task<bool>>? HotReloadTestHook {
        get => _runtime.HotReloadTestHook;
        set => _runtime.HotReloadTestHook = value;
    }
    internal Func<ConfigApplyTicket, CancellationToken, Task>? BeforeConfirmAppliedHookForTest { get; set; }
    internal int VerifyReloadTimeoutMsForTest {
        get => _runtime.VerifyReloadTimeoutMsForTest;
        set => _runtime.VerifyReloadTimeoutMsForTest = value;
    }
    internal ProfileActivationService ProfileActivation => _activation;
    internal BackupRestoreService BackupRestore => _backupRestore;
    internal ConfigApplyTracker ApplyTracker => _applyTracker;
    internal ControlPipeServer ControlServer => _controlServer;
    internal bool HasPendingPowerResumeForTest => Volatile.Read(ref _pendingPowerResume) != 0;

    public CoreRuntimeStatus? LastRuntimeStatus { get; private set; }
    public DnsRecordsSnapshot? LastDnsSnapshot { get; set; }
    public CoreRuntimeState RuntimeState {
        get => _runtime.RuntimeState;
        private set => _runtime.RuntimeState = value;
    }
    public RuntimeConsistencyState ConfigApplyState => _applyTracker.State;
    public string? LastConfigApplyMessage => _applyTracker.Message;
    public RecoveryStateSnapshot RecoverySummary => _recovery.CurrentSummary;
    public int PendingRecoveryCount => RecoverySummary.PendingCount;
    public RuntimeConsistencyState ConsistencyState => CombineConsistency(ConfigApplyState, LastConfigApplyMessage, RecoverySummary).State;
    public string? AppliedProfileId => _applyTracker.AppliedProfileId;
    public string? AppliedConfigHash => _applyTracker.AppliedConfigHash;
    public string? AppliedClashMode => _applyTracker.AppliedClashMode;
    public string? AppliedSelectedNode => _applyTracker.AppliedSelectedNode;
    public string? LastConsistencyMessage => CombineConsistency(ConfigApplyState, LastConfigApplyMessage, RecoverySummary).Message;
    public long DesiredConfigVersion => _applyTracker.SyncDesired(CaptureCurrentDesiredSnapshot()).Version;
    public long AppliedConfigVersion => _applyTracker.AppliedConfigVersion;
    public bool HasUnappliedChanges =>
        _applyTracker.CaptureSnapshot(CaptureCurrentDesiredSnapshot(), IsCoreRunning).HasUnappliedChanges;
    public long CurrentCoreGeneration => _runtime.CurrentCoreGeneration;
    public bool IsCustomDataDirectory => HasText(_customDataDir);
    public OperationCoordinator Operations { get; } = new();
    public AppStore Store { get; }
    public ProfileHistoryStore History { get; }
    public BackupService Backups { get; }
    public TransactionJournal Transactions { get; }
    public CoreManager Core { get; }
    public ClashApiClient Api { get; } = new();
    public ConnectionSnapshotService Connections { get; }
    public SystemProxyService SystemProxy { get; }
    public UwpLoopbackService Uwp { get; } = new();
    public ProcessDiscoveryService Processes { get; } = new();
    public UpdateService Updates { get; }
    public ToolboxService Toolbox { get; }
    public RuntimeService Runtime => _runtime;
    public RuleService Rules => _rules;
    public SubscriptionNodeService SubscriptionNodes => _subNodes;
    public bool IsBackgroundDeepSleep => _isDeepSleep;
    public bool IsDisplayOff => _isDisplayOff;
    public bool IsLowPowerState => _isLowPower;
    public SmartSelectionEngine Smart => Volatile.Read(ref _smart) ?? InitSmartEngine();

    public event Action? StateChanged;
    public event Action<TrafficSample>? TrafficUpdated;
    public event Action<LogEntry>? LogAdded;
    public event Action<string, bool>? ToastRequested;
    public event Action? BackgroundSweepCompleted;
    public event Action? BackgroundMemoryReclaimRequested;

    public DartController(string? customDataDir = null, string? bundledBinDirectory = null)
        : this(customDataDir, bundledBinDirectory, null) { }

    internal DartController(string? customDataDir, string? bundledBinDirectory, ISystemProxyBackend? proxyBackend) {
        _customDataDir = Blank(customDataDir) ? null : Path.GetFullPath(customDataDir);
        Store = new(_customDataDir);
        History = new(Store.RootDirectory);
        Backups = new(Store, History);
        Transactions = new(Store.RootDirectory);
        _recovery = new(Transactions);
        Core = new(Store, bundledBinDirectory);
        Connections = new(Api);
        SystemProxy = new(Store, proxyBackend);
        Updates = new(Store, Core);
        Toolbox = new(Store, Core, Api, BuildCurrentConfigInternalAsync);
        _applyTracker = new(CaptureCurrentDesiredSnapshot());
        _runtime = new(Core, Api, SystemProxy, Connections, Operations, _applyTracker, new() {
            GetCurrentMixedPort = () => Store.CurrentMixedPort,
            SetLastRunning = v => { if (Store.LastRunning != v) Store.LastRunning = v; },
            CaptureCurrentDesiredSnapshot = CaptureCurrentDesiredSnapshot,
            IsEnglish = () => IsEn,
            ClearLastProxyStates = () => _lastProxyStates = null,
            ResetLiveCaches = ResetLiveCaches,
            StartRuntimeLoops = StartRuntimeLoops,
            StopRuntimeLoops = StopRuntimeLoops,
            ClearActiveSweepNodes = () => _activeSweepNodes = null,
            FlushSmartEngine = () => Try(() => Volatile.Read(ref _smart)?.Flush()),
            MarkSavedPendingStartIfStopped = MarkSavedPendingStartIfStopped,
            TrimIfDeepSleep = () => TrimIfDeepSleep(false),
            AfterHotReloadApplied = () => {
                TrimIfDeepSleep(false);
                if (!_isDeepSleep) {
                    var lct = LoopCt;
                    using (ExecutionContext.SuppressFlow()) _ = Task.Run(() => RunAutoSweepAsync(true, lct), lct);
                }
            },
            RaiseStateChanged = RaiseStateChanged,
            ApplyProfileContextAsync = ApplyRunningProfileContextAsync,
            ConfirmAppliedTicketAsync = ConfirmAppliedTicketAsync,
            RedactMessage = Toolbox.RedactForExport
        });
        var host = new MutationServiceHost(this);
        _rules = new(Store, new() {
            Host = host, IsActiveOrIntended = () => ActiveOrIntended, IsShuttingDown = () => _runtime.ShuttingDown,
            GetRunningProxyPort = () => RunningProxyPort, RestartCoreIfRunningAsync = ct => RestartCoreIfRunningAsync(ct),
            CommitMutationAsync = (restart, ct) => CommitMutationAsync(restart, ct),
            RecoverRunningCoreAfterRollbackAsync = RecoverRunningCoreAfterRollbackAsync, TrimIfDeepSleep = TrimIfDeepSleep
        });
        _activation = new(Store, Core, Transactions, _recovery, _runtime, _applyTracker, new() {
            Host = host, CaptureCurrentDesiredSnapshot = CaptureCurrentDesiredSnapshot,
            ConfirmAppliedTicketAsync = ConfirmAppliedTicketAsync
        });
        _subNodes = new(Store, History, Transactions, _recovery, _runtime, _applyTracker, new() {
            Host = host, GetRunningProxyPort = () => RunningProxyPort, CommitMutationAsync = CommitMutationAsync,
            StartCoreAsync = ct => StartCoreAsync(ct), RestartCoreIfRunningAsync = ct => RestartCoreIfRunningAsync(ct),
            StopCoreAsync = StopCoreAsync, ConfirmAppliedTicketAsync = ConfirmAppliedTicketAsync, TrimIfDeepSleep = TrimIfDeepSleep
        }, Core, _activation);
        _backupRestore = new(Store, Backups, Transactions, _recovery, _runtime, _applyTracker,
            _activation, _subNodes, _rules, new() {
                Host = host, StartCoreUnlockedAsync = (opCt, preserveSys) => StartCoreUnlockedAsync(opCt, preserveSys),
                ResetCachesAfterRestore = () => {
                    ClearLiveViewCaches(true);
                    ResetLiveCaches();
                    _activeSweepNodes = null;
                },
                SetSmartMode = mode => Smart.SetMode(mode)
            });
        _recoveryHost = new(
            Store, History, Core, SystemProxy, _runtime, _applyTracker, host,
            () => HasStaleUnrestoredSystemProxy, () => GetEffectiveActiveProfileId() != null, () => LastConsistencyMessage,
            ct => UpdateGeoDataSafelyAsync(null, ct), ct => UpdateFletchCoreSafelyAsync(null, ct),
            SetTunModeAsync, ActivateSubscriptionAsync, DeactivateSubscriptionAsync, RetryApplyPendingConfigAsync);
        _assetUpdateHost = new(
            host, _runtime, Transactions, _recovery, _applyTracker, Api,
            (opCt, preserveSys) => StartCoreUnlockedAsync(opCt, preserveSys),
            () => RunningProxyPort, () => _isDeepSleep, Toolbox.RedactForExport);
        _controlServer = new(BuildControlPipeHost(), _customDataDir);
        Core.LogAdded += entry => LogAdded?.Invoke(entry);
        Core.UnexpectedExit += OnCoreUnexpectedExit;
    }

    private ControlPipeHost BuildControlPipeHost() => new() {
        GetControlMode = () => Cfg.ControlMode,
        GetRuntimeStatusAsync = ct => GetRuntimeStatusAsync(queryAllGroups: true, ct),
        GetSettings = () => Cfg,
        GetActiveProfileName = () => Store.GetSubscriptionMetadata(Store.ActiveSubId)?.Name
            ?? (GetEffectiveActiveProfileId() == CustomOnlyProfileId ? "Local Nodes" : null),
        GetDisplayNodesAsync = ct => GetAllDisplayNodesAsync(ct),
        GetAvailableNodesSummary = GetAvailableNodesSummary,
        GetEffectiveNodeDelay = GetEffectiveNodeDelay,
        PeekNodeQualities = PeekNodeQualities,
        GetNodeOverride = () => Store.GetNodeOverride(),
        GetPolicyGroupsAsync = ct => GetPolicyGroupsViewAsync(ct),
        GetCachedPolicyGroups = GetCachedPolicyGroupsView,
        ExplainRouteAsync = (target, net, proc, resDns, ct) => ExplainRouteWithSmartAsync(target, net, proc, resDns, ct),
        RunNetworkDiagnosticsAsync = (sysProxy, ct) => Toolbox.RunNetworkDiagnosticsAsync(sysProxy, ct),
        CompareDnsAsync = (domain, ct) => Toolbox.CompareDnsAsync(domain, ct),
        GetSmartInspectAsync = (lim, ct) => GetSmartInspectAsync(lim, ct),
        GetConnectionsSnapshotAsync = ct => Connections.GetSnapshotAsync(ct),
        GetDnsRecordsAsync = ct => Api.GetDnsRecordsAsync(ct),
        GetRecentLogs = () => Core.GetRecentLogs(),
        GetLocalRules = () => Store.ListLocalRules(),
        GetActiveRuleCountAsync = async ct => IsCoreRunning
            ? (await CA(TryAsync(() => Api.GetLiveRulesAsync(ct))))?.Count ?? 0 : Store.ListLocalRules().Count,
        GetSessionTrafficTotals = () => Api.SessionTrafficTotals,
        SelectNodeAsync = (name, ct) => SelectNodeAsync(name, ct),
        SelectGroupOutboundAsync = (grp, ob, ct) => SetPolicyGroupOutboundAsync(grp, ob, ct),
        SetNodeOverrideAsync = (name, ct) => SetNodeOverrideAsync(name, ct),
        ClearNodeOverrideAsync = ct => ClearNodeOverrideAsync(ct),
        SetClashModeAsync = (m, ct) => SetClashModeAsync(m, ct),
        SetSystemProxyAsync = (en, ct) => SetSystemProxyAsync(en, ct),
        CanToggleTunWithoutElevation = () => AdminService.IsAdministrator() || Core.CanStartTunWithoutElevation(),
        SetTunModeAsync = (en, ct) => SetTunModeAsync(en, ct),
        AddQuickLocalRuleAsync = (t, v, o, ct) => AddQuickLocalRuleAsync(t, v, o, ct),
        SaveLocalRuleAsync = (rec, ct) => SaveLocalRuleAsync(rec, ct),
        RemoveLocalRuleAsync = (rid, ct) => RemoveLocalRuleAsync(rid, ct),
        TestSingleNodeDelayAsync = (name, ms, ct) => Api.TestNodeDelayAsync(name, Cfg.TestUrl, ms, force: true, ct: ct),
        FlushDnsCacheAsync = ct => Api.FlushDnsCacheAsync(ct),
        FlushFakeIpCacheAsync = ct => Api.FlushFakeIpCacheAsync(ct),
        CloseAllConnectionsAsync = ct => Api.CloseAllConnectionsAsync(ct),
        CloseConnectionsManyAsync = (ids, ct) => Api.CloseConnectionsManyAsync(ids, ct),
        RefreshSubscriptionAsync = (subId, ct) => RefreshSubscriptionAsync(
            HasText(subId) ? subId : (Store.ActiveSubId ?? throw new InvalidOperationException("No active subscription.")), ct),
        RedactText = Toolbox.RedactForExport,
        LogAudit = Log,
        TrimIfDeepSleep = TrimIfDeepSleep
    };

    public void SetControlMode(string mode) {
        var norm = ControlConstants.NormalizeMode(mode);
        Store.UpdateSettings(s => s.ControlMode = norm);
        _controlServer.Reconfigure(norm);
        Log($"[Control] CLI/MCP control mode set to '{norm}'.");
        RaiseStateChanged();
    }

    public async Task<RouteInspectResult> ExplainRouteWithSmartAsync(
        string rawTarget, string? network = null, string? processName = null, bool resolveDns = true, CancellationToken ct = default) {
        var r = await CA(Toolbox.InspectRouteAsync(rawTarget, ct, network, processName, resolveDns));
        var s = Cfg;
        var smartHit = r.Chain.Contains(GSmart, ScOrd) || Eq(r.FinalOutbound, GSmart);
        if (!IsCoreRunning) return r;
        var snap = PeekSmartInspect() ?? (smartHit ? await CA(TryAsync(() => GetSmartInspectAsync(32, ct))) : null);
        if (snap != null && smartHit) {
            r.SmartMode = snap.Mode;
            var hostNorm = r.Host.Trim().TrimEnd('.');
            var bucket = snap.Buckets.FirstOrDefault(b => EqIc(b.Bucket, hostNorm))
                ?? snap.Buckets.FirstOrDefault(b => HasText(b.Bucket)
                    && hostNorm.EndsWith("." + b.Bucket.TrimStart('.'), IC));
            if (bucket != null) {
                r.SmartBucket = bucket.Bucket;
                if (Eq(r.FinalOutbound, GSmart) && HasText(bucket.Selected)) {
                    r.Chain.Add(bucket.Selected);
                    r.FinalOutbound = bucket.Selected;
                }
            }
            var dec = snap.Decisions.FirstOrDefault(d =>
                HasText(d.Bucket) && (EqIc(d.Bucket, r.SmartBucket ?? hostNorm) || EqIc(d.RawHost, hostNorm)));
            if (dec != null) r.SmartReason = SmartSelectionEngine.FormatDecisionReason(dec.Reason, IsEn);
            else if (HasText(snap.Preferred)) r.SmartReason = SmartSelectionEngine.FormatDecisionReason("manual_pin", IsEn);
        }
        if (PeekNodeQualities()?.TryGetValue(r.FinalOutbound, out var q) == true) {
            r.SmartMode ??= s.SmartMode;
            r.SmartScore = q.Score;
            r.SmartQualityLevel = q.Level;
            r.SmartEwmaRttMs = q.Ewma is > 0 ? Math.Round(q.Ewma.Value, 1) : null;
            r.SmartJitterMs = q.JitterMs > 0 ? Math.Round(q.JitterMs, 1) : null;
        }
        return r;
    }

    private bool IsEn => Store.CurrentLanguage.Equals("en", IC);
    private string Msg(string en, string zh) => IsEn ? en : zh;
    private AppSettings Cfg => Store.GetSettings();
    private AppSettings SetCfg(Action<AppSettings> fn) => Store.UpdateSettings(fn);
    private void Log(string msg) => Core.AppendGuiLog(msg);
    private int RunningProxyPort => Core.IsRunning ? Store.CurrentMixedPort : 0;
    private bool IsCoreRunning => _runtime.IsCoreRunning;
    private bool ActiveOrIntended => _runtime.ActiveOrIntended;
    private bool HasSysProxy => _runtime.HasSystemProxy;
    private bool IsLiveSystemProxyOwnershipExpected =>
        !_runtime.ShuttingDown && IsCoreRunning && _runtime.SystemProxyOn
        && _runtime.RunningTopology?.Tun != true && SystemProxy.HasActiveLiveOwnership;
    private bool HasStaleUnrestoredSystemProxy =>
        SystemProxy.HasPendingUnrestoredOwnership && !IsLiveSystemProxyOwnershipExpected;
    private CancellationToken LoopCt { get { lock (_loopCtsLock) return _runtimeLoopsToken; } }
    private string BaseNodesKey => $"{Store.StoreEpoch}|{Store.StoreMutationVersion}|{Store.CustomNodesVersion}";
    private string SessionPath => Path.Combine(Store.RootDirectory, "active-session.json");
    private string WhatsNewPath => Path.Combine(Store.RootDirectory, ReleaseNotesCatalog.PendingUpdateMarkerFileName);
    private static TaskCompletionSource WakeTcs() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static string MapOut(string tok) => RuntimeService.MapOutbound(tok);
    private static string? ResolveOvOut(string mode, string? def) => RuntimeService.ResolveOverrideOutbound(mode, def);
    private static bool IsCompat(ProxyNode n) => Ccb.IsNodeSupported(n, out _);
    private static bool IsRoutable(ProxyNode n) => IsCompat(n) && !Pgn.IsInfoPseudoNodeName(n.Name);
    private static bool IsTransitRoutable(ProxyNode n) => IsRoutable(n) && !Ccb.HasDialerProxy(n);
    private void CancelTrafficStream() { if (Volatile.Read(ref _activeTrafficCts) is { } c) Try(c.Cancel); }
    private void ResetLiveCaches() {
        _initReachDone = false;
        Volatile.Write(ref _lastSmartInspectMs, 0);
        Volatile.Write(ref _lastSmartInspectLimit, 0);
        Api.ClearDelayCaches();
        _autoSelector.Reset();
        Volatile.Read(ref _smart)?.Reset();
        Connections.Invalidate();
    }
    private void WakeAll() {
        SignalWake(ref _trafficWake);
        SignalWake(ref _sweepWake);
    }
    private Task RunLifecycleAsync(Func<CancellationToken, Task> fn, CancellationToken ct) => _runtime.RunLifecycleAsync(fn, ct);
    private Task<T> RunLifecycleAsync<T>(Func<CancellationToken, Task<T>> fn, CancellationToken ct) => _runtime.RunLifecycleAsync(fn, ct);
    private Task RunRoutingAsync(Func<CancellationToken, Task> fn, CancellationToken ct) => _runtime.RunRoutingAsync(fn, ct);
    private Task GetWakeTask(ref TaskCompletionSource w) { lock (_wakeGate) return w.Task.IsCompleted ? (w = WakeTcs()).Task : w.Task; }
    private void SignalWake(ref TaskCompletionSource w) {
        TaskCompletionSource prev;
        lock (_wakeGate) {
            prev = w;
            if (prev.Task.IsCompleted) w = WakeTcs();
        }
        prev.TrySetResult();
    }
    private SmartSelectionEngine InitSmartEngine() {
        lock (_smartLock) {
            if (_smart == null) {
                _smart = new(Store.RootDirectory);
                _smart.SetMode(Cfg.SmartMode);
            }
            return _smart;
        }
    }
    private List<ProxyNode> GetOrBuildBaseNodes() {
        var key = BaseNodesKey;
        lock (_nodeCacheLock) {
            if (_cachedBaseNodes != null && _cachedBaseNodesKey == key) return _cachedBaseNodes;
        }
        var built = GetEffectiveActiveProfile()?.Nodes ?? [];
        lock (_nodeCacheLock) {
            _cachedBaseNodes = built;
            _cachedBaseNodesKey = key;
            return built;
        }
    }
    public Dictionary<string, SmartNodeQuality>? PeekNodeQualities() => Volatile.Read(ref _smart)?.GetNodeQualities();
    public SmartInspectResponse? PeekSmartInspect() => Volatile.Read(ref _smart)?.LatestInspect;
    public IReadOnlyList<ProxyNode> GetCachedDisplayNodes() {
        var fullKey = $"{BaseNodesKey}|{Core.IsRunning}";
        lock (_nodeCacheLock) {
            if (_cachedNodes != null && _cachedNodesKey == fullKey) return _cachedNodes;
        }
        return GetOrBuildBaseNodes();
    }
    public void ClearLiveViewCaches(bool clearBaseNodes = false) {
        (LastDnsSnapshot, _lastProxyStates) = (null, null);
        lock (_nodeCacheLock) {
            (_cachedNodes, _cachedNodesKey) = (null, "");
            if (clearBaseNodes) (_cachedBaseNodes, _cachedBaseNodesKey) = (null, "");
        }
    }
    internal bool ShouldStreamTrafficNow(long nowTick) =>
        !_isDisplayOff && (!_isDeepSleep || nowTick < Volatile.Read(ref _transientTrafficUntil));
    internal static bool ShouldRunBackgroundSweep(bool isDeepSleep, string? selectedNode, string targetGroup) =>
        !isDeepSleep || Eq(selectedNode, targetGroup);
    public void PulseTrafficStreamForTrayHover(int durationMs = 8_000) {
        Volatile.Write(ref _transientTrafficUntil, Environment.TickCount64 + Math.Clamp(durationMs, 1_000, 30_000));
        if (!_isDisplayOff) SignalWake(ref _trafficWake);
    }
    public void SetBackgroundDeepSleep(bool active) {
        _isDeepSleep = active;
        if (!active) { WakeAll(); return; }
        Volatile.Write(ref _transientTrafficUntil, 0);
        ClearLiveViewCaches(true);
        CancelTrafficStream();
    }
    public void SetPowerSavingState(bool displayOff, bool lowPower) {
        var (prevOff, prevLow) = (_isDisplayOff, _isLowPower);
        (_isDisplayOff, _isLowPower) = (displayOff, lowPower);
        if (displayOff && !prevOff) CancelTrafficStream();
        else if (!displayOff && prevOff) WakeAll();
        else if (!lowPower && prevLow) SignalWake(ref _sweepWake);
    }
    private void TrimIfDeepSleep(bool compact) {
        if (!_isDeepSleep) return;
        Store.TrimMemoryCache();
        ClearLiveViewCaches(true);
        if (compact) BackgroundMemoryReclaimRequested?.Invoke();
    }

    internal static string FormatRuntimeState(CoreRuntimeState state) => state switch {
        CoreRuntimeState.Stopped => "stopped", CoreRuntimeState.Starting => "starting", CoreRuntimeState.Running => "running",
        CoreRuntimeState.Reloading => "reloading", CoreRuntimeState.Restarting => "restarting", CoreRuntimeState.Stopping => "stopping",
        CoreRuntimeState.Recovering => "recovering", CoreRuntimeState.Faulted => "faulted", _ => "stopped"
    };
    internal static string FormatConsistencyState(RuntimeConsistencyState state) => state switch {
        RuntimeConsistencyState.Synced => "synced", RuntimeConsistencyState.Applying => "applying",
        RuntimeConsistencyState.SavedPendingStart => "saved-pending-start", RuntimeConsistencyState.SavedNotApplied => "saved-not-applied",
        RuntimeConsistencyState.RolledBack => "rolled-back", RuntimeConsistencyState.RecoveryRequired => "recovery-required", _ => "unknown"
    };
    internal static string FormatRecoveryHealthState(RecoveryHealthState state) => state switch {
        RecoveryHealthState.RecoveryRequired => "recovery-required", RecoveryHealthState.Unknown => "unknown", _ => "healthy"
    };
    private (RuntimeConsistencyState State, string? Message) CombineConsistency(
        RuntimeConsistencyState applyState, string? applyMsg, RecoveryStateSnapshot rec) {
        var state = rec.State switch {
            RecoveryHealthState.RecoveryRequired => RuntimeConsistencyState.RecoveryRequired,
            RecoveryHealthState.Unknown => RuntimeConsistencyState.Unknown,
            _ => applyState
        };
        var msg = rec.State != RecoveryHealthState.Healthy
            ? (IsEn ? (rec.MessageEn ?? rec.MessageZh ?? applyMsg) : (rec.MessageZh ?? rec.MessageEn ?? applyMsg))
            : applyMsg;
        return (state, msg);
    }

    private bool IsSameRunningGeneration(long expectedGen) => _runtime.IsSameRunningGeneration(expectedGen);
    private static bool IsStampNewerOrEqual(StoreStateStamp a, StoreStateStamp b) =>
        a.StoreEpoch != b.StoreEpoch ? a.StoreEpoch > b.StoreEpoch
        : a.StoreMutationVersion != b.StoreMutationVersion ? a.StoreMutationVersion > b.StoreMutationVersion
        : a.CustomNodesVersion >= b.CustomNodesVersion;
    private static ConfigInputSnapshot BuildDesiredSnapshotFromStore(StoreDesiredInputsSnapshot d) {
        var effId = d.ActiveSubMetadata?.Id ?? (d.HasEnabledCustomNodes ? CustomOnlyProfileId : null);
        return ConfigInputSnapshot.Create(
            effId, d.ActiveSubMetadata?.ConfigHash, d.ActiveSubMetadata?.FallbackNodes,
            d.Stamp.CustomNodesVersion, d.LocalRulesRevision, d.EnabledRuleSetStamps,
            d.Settings, d.SelectedNode, d.NodeOverride);
    }
    internal ConfigInputSnapshot CaptureCurrentDesiredSnapshotUncached() =>
        BuildDesiredSnapshotFromStore(Store.CaptureDesiredStateInputs());
    internal ConfigInputSnapshot CaptureCurrentDesiredSnapshot() {
        if (_bypassDesiredSnapshotCacheForTest) return CaptureCurrentDesiredSnapshotUncached();
        var stamp = Store.GetStateVersionStamp();
        var cached = Volatile.Read(ref _desiredSnapshotCache);
        if (cached != null && cached.Stamp == stamp) return cached.Snapshot;
        var d = Store.CaptureDesiredStateInputs();
        var snap = BuildDesiredSnapshotFromStore(d);
        if (cached == null || IsStampNewerOrEqual(d.Stamp, cached.Stamp))
            Volatile.Write(ref _desiredSnapshotCache, new(d.Stamp, snap));
        return snap;
    }
    private ConfigInputSnapshot CaptureInputSnapshot(
        HydratedSubscription? effProf, AppSettings s, string? selectedNode = null,
        ManagedNodeOverride? pinOverride = null, bool useExplicitPin = false) {
        var d = Store.CaptureDesiredStateInputs();
        var effId = effProf?.Id ?? d.ActiveSubMetadata?.Id ?? (d.HasEnabledCustomNodes ? CustomOnlyProfileId : null);
        return ConfigInputSnapshot.Create(
            effId, effProf?.ConfigHash, effProf?.FallbackNodes, d.Stamp.CustomNodesVersion, d.LocalRulesRevision,
            d.EnabledRuleSetStamps, s, selectedNode ?? d.SelectedNode, useExplicitPin ? pinOverride : d.NodeOverride);
    }
    private long SyncDesiredConfigVersion() => _applyTracker.SyncDesired(CaptureCurrentDesiredSnapshot()).Version;
    private async Task<bool> ConfirmAppliedTicketAsync(
        ConfigApplyTicket ticket, bool completePendingRecovery, CancellationToken ct) {
        if (BeforeConfirmAppliedHookForTest is { } hook) await CA(hook(ticket, ct));
        var confirmed = _applyTracker.TryConfirmApplied(
            ticket, CurrentCoreGeneration, CaptureCurrentDesiredSnapshot(), IsEn, out _, out var matchesDesired);
        if (confirmed && matchesDesired && completePendingRecovery) ReconcilePendingRecoveryOnApplySuccess();
        return confirmed;
    }
    private bool ConfirmLivePatch(long expectedCoreGen, Func<ConfigInputSnapshot, ConfigInputSnapshot> mutateSingleField) =>
        _runtime.ConfirmLivePatch(expectedCoreGen, mutateSingleField);
    internal bool TryRecordApplyFailure(long reqSeq, bool isUnknown, string errorMessage, long expectedCoreGen = 0) =>
        _applyTracker.TryRecordFailure(
            reqSeq, expectedCoreGen, CurrentCoreGeneration, IsCoreRunning, isUnknown, errorMessage,
            CaptureCurrentDesiredSnapshot(), IsEn);
    private void ClearAppliedState() => _applyTracker.ClearApplied();
    private void MarkSavedPendingStartIfStopped() {
        var desired = CaptureCurrentDesiredSnapshot();
        if (!ActiveOrIntended) _applyTracker.MarkSavedPendingStart(desired);
        else _applyTracker.SyncDesired(desired);
    }
    private void NotifySavedPendingStart() {
        MarkSavedPendingStartIfStopped();
        RaiseStateChanged();
    }
    private static Func<ConfigInputSnapshot, ConfigInputSnapshot> MutateSettingsSnap(Action<AppSettings> mutate) =>
        snap => snap.WithMutatedFields(mutateSettings: s => {
            mutate(s);
            return s;
        });
    private void ReconcilePendingRecoveryOnApplySuccess() => _recovery.ReconcileOnApplySuccess(_recoveryHost);
    private void RefreshRecoverySummarySnapshot(string? externalIssueEn = null, string? externalIssueZh = null) =>
        _recovery.RefreshSummaryForHost(_recoveryHost, externalIssueEn, externalIssueZh);
    internal long BeginTxLog(string op, string? resourceId = null) {
        var txId = TransactionIdGenerator.Next();
        var res = HasText(resourceId) ? $" resource={Toolbox.RedactForExport(resourceId)}" : "";
        Log($"[Tx:{txId}] {op} start{res}");
        return txId;
    }
    internal void EndTxLog(long txId, string op, OperationResultStatus status, long elapsedMs, string? detail = null) {
        var det = HasText(detail) ? $" detail={Toolbox.RedactForExport(detail)}" : "";
        Log($"[Tx:{txId}] {op} {status} ({Math.Max(0, elapsedMs)}ms){det}");
    }
    private OperationRecoveryException FailWithRecoveryRequired(
        RuntimeConsistencyState state, string errMsg, Exception primaryEx, Exception recEx, Action? beforeRaise = null) {
        RuntimeState = CoreRuntimeState.Faulted;
        _applyTracker.SetState(state, errMsg);
        beforeRaise?.Invoke();
        RaiseStateChanged();
        return new(errMsg, OperationResultStatus.FailedWithRecoveryRequired, primaryEx, recEx);
    }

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
            if (needNodes) await CA(LoadDisplayNodesCoreAsync(gen, swallowMergeError: true, ct));
            if (IsSameRunningGeneration(gen) && LastDnsSnapshot == null) {
                var dns = await CA(TryAsync(() => Api.GetDnsRecordsAsync(ct)));
                if (dns != null && IsSameRunningGeneration(gen)) LastDnsSnapshot = dns;
            }
            if (IsSameRunningGeneration(gen))
                await CA(TryAsync(() => GetSmartInspectAsync(32, ct)));
        } finally { Volatile.Write(ref _prewarmInFlight, 0); }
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
        } catch (OperationSupersededException) { throw; }
        catch (OperationCanceledException) when (_runtime.ShuttingDown || ct.IsCancellationRequested) { throw; }
        catch (Exception ex) {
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
        CancellationToken ct = default) =>
        _activation.BuildPreparedApplyAsync(
            candidateActiveSub, candidateSettings, candidateSelectedNode, candidatePinOverride,
            useExplicitPin, validateWithCore, isPreCommitCandidate, ct);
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
                    await TryAsync(() => AutoLaunchService.ReconcileOnBootAsync(s.AutoLaunch, s.SilentStart, false));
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
        if (s.EnableTun && !AdminService.IsAdministrator() && !Core.CanStartTunWithoutElevation())
            Log("Skipped auto-resume: click Start Core to authorize Dart TUN without restarting.");
        else try { await CA(StartCoreAsync()); } catch (Exception ex) { Log($"Auto-resume failed: {ex.Message}"); }
    }

    private CoreRuntimeStatus BuildRuntimeStatusSnapshot(
        bool running, ConfigInputSnapshot desired, string? bin, string? ver, string? geoBk, int fgdGs, int fgdGi,
        string sel, string? resolved, string? autoNow, string? smartNow, string? fbNow) {
        var (s, hasFletch) = (desired.SettingsSnapshot, bin != null);
        var applySnap = _applyTracker.CaptureSnapshot(desired, IsCoreRunning);
        var rec = _recovery.CurrentSummary;
        var recMsg = rec.State == RecoveryHealthState.Healthy ? null : (IsEn ? rec.MessageEn : rec.MessageZh);
        var (combinedState, combinedMsg) = CombineConsistency(applySnap.State, applySnap.Message, rec);
        return new() {
            Running = running, SystemProxyOn = _runtime.SystemProxyOn, TunOn = running && s.EnableTun, CoreInstalled = hasFletch,
            CoreVersion = ver, CoreBinaryPath = bin, KernelSmart = hasFletch, KernelSmartMode = hasFletch, GeodataBackend = geoBk,
            FgdGeositeCategories = fgdGs, FgdGeoipCategories = fgdGi, ClashMode = s.ClashMode, Selected = sel, ResolvedNode = resolved,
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
            })]
        };
    }
    public CoreRuntimeStatus CaptureRuntimeStatusSnapshotSync() {
        var desired = CaptureCurrentDesiredSnapshot();
        var (running, bin, last) = (Core.IsRunning, Core.ResolveBinaryPath(), LastRuntimeStatus);
        var ver = (bin != null ? Core.GetCachedVersion() : null) ?? last?.CoreVersion;
        var prev = running ? last : null;
        return BuildRuntimeStatusSnapshot(
            running, desired, bin, ver, prev?.GeodataBackend ?? last?.GeodataBackend,
            prev?.FgdGeositeCategories ?? 0, prev?.FgdGeoipCategories ?? 0,
            prev?.Selected ?? desired.SelectedNode, prev?.ResolvedNode, prev?.AutoNow, prev?.SmartNow, prev?.FallbackNow);
    }
    public async Task<CoreRuntimeStatus> GetRuntimeStatusAsync(bool queryAllGroups = false, CancellationToken ct = default) {
        var (bin, running) = (Core.ResolveBinaryPath(), Core.IsRunning);
        var ver = bin != null ? Core.GetCachedVersion() : null;
        string? resolved = null, autoNow = null, smartNow = null, fbNow = null, geoBk = null;
        int fgdGs = 0, fgdGi = 0;
        var sel = Store.SelectedNode ?? GAuto;
        if (running) {
            var infoTask = Api.GetFletchInfoAsync(ct);
            await CA(TryAsync(async () => {
                if (queryAllGroups) {
                    if (await CA(Api.GetAllProxyStatesAsync(ct)) is { } all) {
                        _lastProxyStates = all;
                        if (all.TryGetValue(GProxy, out var gm) && !string.IsNullOrEmpty(gm.Now)) sel = gm.Now;
                        (autoNow, smartNow, fbNow) = (all.GetValueOrDefault(GAuto)?.Now,
                            all.GetValueOrDefault(GSmart)?.Now, all.GetValueOrDefault(GFallback)?.Now);
                    } else {
                        string[] gs = [GProxy, GAuto, GSmart, GFallback];
                        var r = await CA(Task.WhenAll(gs.Select(g => Api.GetProxyGroupAsync(g, ct))));
                        (sel, autoNow, smartNow, fbNow) = (r[0]?.Now ?? sel, r[1]?.Now, r[2]?.Now, r[3]?.Now);
                    }
                    resolved = sel switch { GAuto => autoNow, GSmart => smartNow, GFallback => fbNow, _ => sel };
                } else {
                    sel = (await CA(Api.GetProxyGroupAsync(GProxy, ct)))?.Now ?? sel;
                    resolved = sel is GAuto or GSmart or GFallback ? (await CA(Api.GetProxyGroupAsync(sel, ct)))?.Now : sel;
                    if (sel == GAuto) autoNow = resolved;
                    else if (sel == GSmart) smartNow = resolved;
                    else if (sel == GFallback) fbNow = resolved;
                }
            }));
            if (await CA(TryAsync(() => infoTask)) is { } info) {
                (geoBk, fgdGs, fgdGi) = (info.GeodataBackend, info.FgdGeositeCategories, info.FgdGeoipCategories);
                if (string.IsNullOrEmpty(ver) && !string.IsNullOrEmpty(info.Version)) ver = info.Version;
            }
        }
        if (!running) ClearLiveViewCaches();
        else if (!queryAllGroups && LastRuntimeStatus is { Running: true } prev)
            (autoNow, smartNow, fbNow) = (autoNow ?? prev.AutoNow, smartNow ?? prev.SmartNow, fbNow ?? prev.FallbackNow);
        var desired = CaptureCurrentDesiredSnapshot();
        return LastRuntimeStatus = BuildRuntimeStatusSnapshot(
            running, desired, bin, ver, geoBk, fgdGs, fgdGi,
            running ? sel : desired.SelectedNode, resolved, autoNow, smartNow, fbNow);
    }

    public Task StartCoreAsync(CancellationToken ct = default) => RunLifecycleAsync(opCt => StartCoreUnlockedAsync(opCt), ct);
    private async Task StartCoreUnlockedAsync(
        CancellationToken ct, bool? preserveSysProxy = null, long? reqSeq = null, ApplyAttemptRef? attemptRef = null) {
        if (_runtime.ShuttingDown) return;
        ct.ThrowIfCancellationRequested();
        var prepared = await CA(BuildPreparedConfigAsync(ct));
        await CA(_runtime.StartCandidateUnlockedAsync(prepared, ct, preserveSysProxy, reqSeq: reqSeq, attemptRef: attemptRef));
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
        Smart.SetMode(s.SmartMode);
        var active = prof.Nodes.Where(IsCompat).ToList();
        Smart.ActivateContext(prof.Id, s.TestUrl, active);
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
    public Task<SmartDecisionsResponse?> GetSmartDecisionsAsync(int limit = 64, string? groupName = null, CancellationToken ct = default) =>
        !IsCoreRunning ? Task.FromResult<SmartDecisionsResponse?>(null) : Api.GetSmartDecisionsAsync(limit, groupName, ct);
    public Task<HaloHealthResponse?> GetHaloHealthAsync(CancellationToken ct = default) =>
        !IsCoreRunning ? Task.FromResult<HaloHealthResponse?>(null) : Api.GetHaloHealthAsync(ct);
    public Task<HaloStatsResponse?> GetHaloStatsAsync(CancellationToken ct = default) =>
        !IsCoreRunning ? Task.FromResult<HaloStatsResponse?>(null) : Api.GetHaloStatsAsync(ct);
    public Task<HaloCarriersResponse?> GetHaloCarriersAsync(CancellationToken ct = default) =>
        !IsCoreRunning ? Task.FromResult<HaloCarriersResponse?>(null) : Api.GetHaloCarriersAsync(ct);
    public Task<HaloPerformanceResponse?> GetHaloPerformanceAsync(CancellationToken ct = default) =>
        !IsCoreRunning ? Task.FromResult<HaloPerformanceResponse?>(null) : Api.GetHaloPerformanceAsync(ct);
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
        try { await CA(work()); }
        catch (OperationSupersededException) { throw; }
        catch (OperationCanceledException) when (_runtime.ShuttingDown || opCt.IsCancellationRequested) { throw; }
        catch (Exception ex) {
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
    public Task SetSmartModeAsync(string mode, CancellationToken ct = default) {
        var prev = Cfg.SmartMode;
        SetCfg(s => s.SmartMode = mode);
        Volatile.Read(ref _smart)?.SetMode(mode);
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
    public Task SetTunStackAsync(string rawStack, CancellationToken ct = default) {
        var (norm, prev) = (NormalizeTunStack(rawStack), NormalizeTunStack(Cfg.TunStack));
        return CommitMutationAsync(SetCfg(x => x.TunStack = norm).EnableTun && !EqIc(prev, norm), ct);
    }

    public bool HasCustomMainConfig => HasText(Cfg.MainConfigYaml);
    public string GetMainConfigEditorContent() => Ccb.BuildMainConfigEditorText(Cfg);

    private static void CopyMainConfigSettings(AppSettings src, AppSettings dst) {
        dst.MainConfigYaml = src.MainConfigYaml;
        dst.MixedPort = src.MixedPort;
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
        try { AppStore.ValidateSettingsCandidate(preCheck); }
        catch (ArgumentException ex) { throw new InvalidDataException(ex.Message, ex); }
        return RunLifecycleAsync(async opCt => {
            var prevS = Cfg;
            var candSettings = prevS.Clone();
            Ccb.ValidateAndApplyMainConfigToSettings(rawYaml, candSettings, IsEn);
            try { AppStore.ValidateSettingsCandidate(candSettings); }
            catch (ArgumentException ex) { throw new InvalidDataException(ex.Message, ex); }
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
        var reqSeq = _applyTracker.NextRequestSeq();
        var (kernelSwitched, storeUpdated) = (false, false);
        try {
            var appliedTicket = await CA(_runtime.ReloadOrRestartCandidateUnlockedAsync(
                prepCand, opCt, preserveSys, closeConns: false, reqSeq: reqSeq, confirmApplied: false));
            kernelSwitched = true;
            opCt.ThrowIfCancellationRequested();
            ApplyStore(candSettings);
            storeUpdated = true;
            await CA(ConfirmAppliedTicketAsync(appliedTicket, completePendingRecovery: true, opCt));
            RaiseStateChanged();
        } catch (Exception primaryEx) {
            if (_runtime.ShuttingDown) throw;
            Exception? recEx = null;
            if (storeUpdated) {
                try { ApplyStore(prevS); } catch (Exception ex) { recEx = ex; }
            }
            var rolledKernel = false;
            if (recEx == null && (kernelSwitched || IsCoreRunning || wasRun || _runtime.LastHotReloadOutcomeUnknown)) {
                using var recCts = CreateRecoveryCts(15_000);
                try {
                    var prepPrev = await CA(BuildPreparedApplyAsync(null, prevS, ct: recCts.Token));
                    if (IsCoreRunning) {
                        await CA(_runtime.ReloadOrRestartCandidateUnlockedAsync(
                            prepPrev, recCts.Token, wasSys, allowHotReloadWithPreserve: true, completePendingRecovery: false));
                    } else if (wasRun) {
                        await CA(_runtime.StartCandidateUnlockedAsync(
                            prepPrev, recCts.Token, wasSys, completePendingRecovery: false));
                    }
                    rolledKernel = true;
                } catch (Exception ex) { recEx = ex; }
            }
            if (recEx != null) {
                var errMsg = Msg(
                    $"Main configuration rollback failed: {recEx.Message}",
                    $"主配置回滚失败：{recEx.Message}");
                throw FailWithRecoveryRequired(RuntimeConsistencyState.RecoveryRequired, errMsg, primaryEx, recEx);
            }
            if (rolledKernel)
                _applyTracker.MarkRolledBack(Msg(
                    "Main configuration apply failed and was rolled back.",
                    "主配置应用失败，已自动回滚。"));
            RaiseStateChanged();
            throw;
        }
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
                if (!IsCustomDataDirectory) _ = AutoLaunchService.ApplyAsync(sStop.AutoLaunch, sStop.SilentStart, false, false);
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
            if (!IsCustomDataDirectory) _ = AutoLaunchService.ApplyAsync(s.AutoLaunch, s.SilentStart, false, false);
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
    public async Task<bool> RelaunchElevatedAndShutdownAsync(bool forTun, bool startCoreOnBoot = false) {
        var (prevTun, prevLast) = (Store.CurrentEnableTun, Store.LastRunning);
        if (forTun) SetCfg(s => s.EnableTun = true);
        if (startCoreOnBoot || Core.IsRunning) Store.LastRunning = true;
        if (AdminService.IsAdministrator()) return true;
        if (!AdminService.LaunchElevatedHandoff(false, _customDataDir)) {
            if (forTun) SetCfg(s => s.EnableTun = prevTun);
            Store.LastRunning = prevLast;
            return false;
        }
        await CA(ShutdownAsync());
        return true;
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
                } catch (OperationCanceledException) { throw; }
                catch { RaiseStateChanged(); throw; }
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
            var reqSeq = _applyTracker.NextRequestSeq();
            var kernelSwitched = false;
            try {
                var appliedTicket = await CA(_runtime.ReloadOrRestartCandidateUnlockedAsync(
                    prepCand, opCt, null, nextMode.Equals("block", IC), reqSeq: reqSeq, confirmApplied: false));
                kernelSwitched = true;
                opCt.ThrowIfCancellationRequested();
                SetMode(nextMode);
                await CA(ConfirmAppliedTicketAsync(appliedTicket, completePendingRecovery: true, opCt));
                RaiseStateChanged();
            } catch (Exception primaryEx) {
                if (_runtime.ShuttingDown) throw;
                Exception? recEx = null;
                if (!EqIc(Store.CurrentClashMode, prev)) {
                    try { SetMode(prev); } catch (Exception ex) { recEx = ex; }
                }
                var rolledKernel = false;
                if (recEx == null && (kernelSwitched || Core.IsRunning || !EqIc(AppliedClashMode, prev)
                    || _runtime.LastHotReloadOutcomeUnknown)) {
                    using var recCts = CreateRecoveryCts(15_000);
                    try {
                        var prevS = Cfg;
                        prevS.ClashMode = prev;
                        var prepPrev = await CA(BuildPreparedApplyAsync(null, prevS, ct: recCts.Token));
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
                    var errMsg = Msg($"Clash mode switch rollback failed: {recEx.Message}", $"模式切换回滚失败：{recEx.Message}");
                    throw FailWithRecoveryRequired(RuntimeConsistencyState.RecoveryRequired, errMsg, primaryEx, recEx);
                }
                if (rolledKernel)
                    _applyTracker.MarkRolledBack(Msg("Clash mode switch failed and was rolled back.", "代理模式切换失败，已自动回滚。"));
                RaiseStateChanged();
                throw;
            }
        }, ct));
    }

    private static bool IsCustomNodeSelection(HydratedSubscription? prof, string? sel) =>
        HasText(sel) && prof?.Nodes.Any(n => n != null && HasText(n.CustomNodeId) && Eq(n.Name, sel)) == true;
    public bool IsLocalNodeTakeoverActive() =>
        HasText(Store.ActiveSubId) && !Cfg.UseBuiltinRules
        && GetEffectiveActiveProfile() is { ClashRules.Count: > 0 } p && IsCustomNodeSelection(p, Store.SelectedNode);

    public Task SelectNodeAsync(string nodeOrGroupName, CancellationToken ct = default) => RunRoutingOrRestartAsync(async opCt => {
        opCt.ThrowIfCancellationRequested();
        var prevPin = Store.GetNodeOverride();
        var nextPin = prevPin != null && nodeOrGroupName is GAuto or GSmart && prevPin.Group != nodeOrGroupName
            ? new ManagedNodeOverride { Name = prevPin.Name, Group = nodeOrGroupName, ProfileId = prevPin.ProfileId } : prevPin;
        var updatePin = !ReferenceEquals(nextPin, prevPin);
        var prof = HasText(Store.ActiveSubId) && !Cfg.UseBuiltinRules ? GetEffectiveActiveProfile() : null;
        var takeoverChanged = prof is { ClashRules.Count: > 0 }
            && IsCustomNodeSelection(prof, Store.SelectedNode) != IsCustomNodeSelection(prof, nodeOrGroupName);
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
                    Name = name, Fingerprint = byName.TryGetValue(name, out var m) ? Fingerprints.NodeFingerprint(m) : null
                });
            }
        }
        mutate(list, Fingerprints.NodeFingerprint(node));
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
        var prof = changedOuter && HasText(Store.ActiveSubId) && !Cfg.UseBuiltinRules ? GetEffectiveActiveProfile() : null;
        var leavingLocal = prof is { ClashRules.Count: > 0 } && IsCustomNodeSelection(prof, outer);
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

    public Task<List<ProxyNode>> GetAllDisplayNodesAsync(CancellationToken ct = default) =>
        LoadDisplayNodesCoreAsync(null, swallowMergeError: false, ct);
    public Task<CustomNodeRecord> SaveCustomNodeAsync(CustomNodeRecord record, CancellationToken ct = default) =>
        _subNodes.SaveCustomNodeAsync(record, ct);
    public Task<List<CustomNodeRecord>> ImportCustomNodesAsync(
        string rawText, string defaultHostPortProto = "socks5", string? dialerProxy = null, CancellationToken ct = default) =>
        _subNodes.ImportCustomNodesAsync(rawText, defaultHostPortProto, dialerProxy, ct);
    public Task<bool> RemoveCustomNodeAsync(string id, CancellationToken ct = default) =>
        _subNodes.RemoveCustomNodeAsync(id, ct);
    public static string GenerateRandomProfileName(IReadOnlyCollection<string>? existingNames = null) =>
        SubscriptionNodeService.GenerateRandomProfileName(existingNames);
    public Task<HydratedSubscription> AddSubscriptionAsync(
        string? customName, string inputUrlOrText, CancellationToken ct = default) =>
        _subNodes.AddSubscriptionAsync(customName, inputUrlOrText, ct);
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
    public Task DeactivateSubscriptionAsync(CancellationToken ct = default) =>
        _activation.DeactivateSubscriptionAsync(ct);

    private static (List<PolicyGroup> Prep, List<PolicyGroup> Exp) BuildPreparedGroups(HydratedSubscription sub, AppSettings s) {
        var names = sub.Nodes.Where(IsCompat).Select(static n => n.Name).ToList();
        var prep = Pgn.PrepareSourcePolicyGroups(sub.PolicyGroups, names, [.. sub.ClashProxyProviders.Keys]);
        var inf = Pgn.InferRuleGroupModes(prep, sub.ClashRules, sub.Name);
        return (prep, Pgn.ApplySourceGroupSelections(prep, names, s.RuleGroupSelections, inferredModes: inf));
    }
    public List<PolicyGroupViewItem> GetCachedPolicyGroupsView() =>
        GetEffectiveActiveProfile() is { } sub && Cfg is { UseBuiltinRules: false } s
            ? BuildPolicyGroupsViewCore(sub, s, BuildPreparedGroups(sub, s), Core.IsRunning ? _lastProxyStates : null) : [];
    public async Task<List<PolicyGroupViewItem>> GetPolicyGroupsViewAsync(CancellationToken ct = default) {
        if (GetEffectiveActiveProfile() is not { } sub || Cfg is not { UseBuiltinRules: false } s) return [];
        var grp = BuildPreparedGroups(sub, s);
        IReadOnlyDictionary<string, ClashProxyState>? all = null;
        if (Core.IsRunning && grp.Exp.Count > 0) {
            if (await CA(Api.GetAllProxyStatesAsync(ct)) is { } fetched) all = _lastProxyStates = fetched;
            else {
                var eff = Ccb.BuildEffectiveOverrides(grp.Prep, s.RuleOverrides, sub.ClashRules, sub.Name);
                var map = new Dictionary<string, ClashProxyState>(grp.Exp.Count, ScOrd);
                foreach (var g in grp.Exp)
                    if (eff.GetValueOrDefault(g.Name, "source") == "source"
                        && await CA(Api.GetProxyGroupAsync(g.Name, ct)) is { } live) map[g.Name] = live;
                all = map;
            }
        }
        return BuildPolicyGroupsViewCore(sub, s, grp, all);
    }
    private List<PolicyGroupViewItem> BuildPolicyGroupsViewCore(
        HydratedSubscription sub, AppSettings s, (List<PolicyGroup> Prep, List<PolicyGroup> Exp) grp,
        IReadOnlyDictionary<string, ClashProxyState>? all) {
        var eff = Ccb.BuildEffectiveOverrides(grp.Prep, s.RuleOverrides, sub.ClashRules, sub.Name);
        var localTakeover = sub.ClashRules.Count > 0 && IsCustomNodeSelection(sub, Store.SelectedNode);
        var items = new List<PolicyGroupViewItem>(grp.Exp.Count);
        foreach (var g in grp.Exp) {
            var ov = eff.GetValueOrDefault(g.Name, "source");
            var defOut = g.Type == "relay" && g.Members.Count > 0 ? string.Join(" → ", g.Members)
                : !string.IsNullOrEmpty(g.Default) ? g.Default : g.Members.FirstOrDefault() ?? GAuto;
            var curOut = ResolveOvOut(ov, defOut)!;
            if (Core.IsRunning && ov == "source" && g.Type != "relay" && all != null && all.TryGetValue(g.Name, out var live)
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
    private static async Task<bool> WaitTimerAsync(TimeSpan period, CancellationToken tok) {
        if (tok.IsCancellationRequested) return false;
        using var t = new PeriodicTimer(period <= TimeSpan.Zero ? TimeSpan.FromMilliseconds(1) : period);
        using var reg = tok.Register(static s => Try(((PeriodicTimer)s!).Dispose), t);
        return await CA(t.WaitForNextTickAsync()) && !tok.IsCancellationRequested;
    }
    private async Task RunPeriodicSweepAsync(
        int initMs, string group, Func<bool, bool, int?, CancellationToken, Task<bool>> sweep,
        Func<bool, int> delay, CancellationToken tok) =>
        await CA(TryAsync(async () => {
            if (initMs > 0 && !await CA(WaitTimerAsync(TimeSpan.FromMilliseconds(initMs), tok))) return;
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
                using var waitT = new PeriodicTimer(TimeSpan.FromMilliseconds(Math.Max(1, delay(run))));
                using var reg = tok.Register(static s => Try(((PeriodicTimer)s!).Dispose), waitT);
                var dl = waitT.WaitForNextTickAsync().AsTask();
                if (await CA(Task.WhenAny(wake, dl)) != dl) Try(waitT.Dispose);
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
                    await CA(TryAsync(() => Connections.GetSnapshotAsync(sCts.Token)));
                if (!ShouldStreamTrafficNow(Environment.TickCount64)) continue;
                await CA(Api.StreamTrafficAsync(sample => {
                    TrafficUpdated?.Invoke(sample);
                    if (!ShouldStreamTrafficNow(Environment.TickCount64)) Try(sCts.Cancel);
                }, sCts.Token));
            } catch (OperationCanceledException) when (!tok.IsCancellationRequested) { }
            finally {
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
            if (delayMs > 0 && !await CA(WaitTimerAsync(TimeSpan.FromMilliseconds(delayMs), lct))) return;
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
                    Smart.ActivateContext(sub.Id, Cfg.TestUrl, compat);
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

    private void StartBackgroundSchedulers() {
        if (Interlocked.Exchange(ref _bgTimersCts, null) is { } old) { old.Cancel(); old.Dispose(); }
        var tok = (_bgTimersCts = new CancellationTokenSource()).Token;
        _ = Task.Run(() => TryAsync(async () => {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(60));
            using var reg = tok.Register(static s => Try(((PeriodicTimer)s!).Dispose), timer);
            while (await CA(timer.WaitForNextTickAsync()) && !tok.IsCancellationRequested) {
                var hadWork = false;
                try {
                    var (dueSubs, dueCrs) = Store.GetDueAutoUpdateTargets(NowMs());
                    hadWork = dueSubs.Count > 0 || dueCrs.Count > 0;
                    foreach (var (subId, subName) in dueSubs)
                        try { await RefreshSubscriptionAsync(subId, tok); }
                        catch (Exception ex) { Log($"Auto-update '{subName}' failed: {Toolbox.RedactForExport(ex.Message)}"); }
                    foreach (var crsId in dueCrs) await TryAsync(() => RefreshRemoteRuleSetAsync(crsId, tok));
                } catch (OperationCanceledException) when (tok.IsCancellationRequested) { break; }
                catch (Exception ex) { Log($"Background auto-updater error: {Toolbox.RedactForExport(ex.Message)}"); }
                finally { if (hadWork) TrimIfDeepSleep(true); }
            }
        }));
        _ = Task.Run(() => TryAsync(async () => {
            if (!await CA(WaitTimerAsync(TimeSpan.FromSeconds(30), tok)) || _runtime.ShuttingDown) return;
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
        bool IsStale() => _runtime.ShuttingDown || CurrentCoreGeneration != exitGen || Core.IsRunning;
        using (ExecutionContext.SuppressFlow()) _ = Task.Run(async () => {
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
                RaiseToast(msg, true);
                RaiseStateChanged();
                return;
            }
            var backoff = attempt switch { 1 => 1500, 2 => 3000, _ => 6000 };
            Log($"Core exited unexpectedly (code {code}); scheduling auto-recovery {attempt}/3 in {backoff}ms.");
            RaiseToast(Msg($"Core stopped unexpectedly (code {code}); recovering automatically ({attempt}/3)...",
                $"内核意外停止（退出码 {code}），正在自动恢复（{attempt}/3）..."), true);
            try { await Task.Delay(backoff, Operations.ShutdownToken); } catch (OperationCanceledException) { return; }
            if (_runtime.ShuttingDown || CurrentCoreGeneration != exitGen) return;
            try {
                await _runtime.RunCancellableLifecycleAsync(async guardCt => {
                    if (IsStale()) return;
                    RuntimeState = CoreRuntimeState.Recovering;
                    await StartCoreUnlockedAsync(guardCt, wasSys);
                    Log($"Auto-recovery attempt {attempt}/3 succeeded.");
                    RaiseToast(Msg("Core recovered automatically.", "内核已自动恢复运行。"), false);
                }, ct: Operations.ShutdownToken);
            } catch (OperationCanceledException) { }
            catch (Exception ex) {
                _runtime.CoreIntended = false;
                RuntimeState = CoreRuntimeState.Faulted;
                _applyTracker.SetState(RuntimeConsistencyState.RecoveryRequired, ex.Message);
                Log($"Auto-recovery attempt {attempt}/3 failed: {Toolbox.RedactForExport(ex.Message)}");
                RaiseToast(Msg($"Core auto-recovery failed: {ex.Message}", $"内核自动恢复失败：{ex.Message}"), true);
                RaiseStateChanged();
            }
        });
    }

    private void WriteSessionMarker() => Try(() => {
        if (File.Exists(SessionPath)) {
            var crash = Path.Combine(Store.RootDirectory, "crash.log");
            if (new FileInfo(crash) is { Exists: true, Length: > 512 * 1024 }) Fu.ReplaceFile(crash, crash + ".old");
            File.AppendAllText(crash, $"[{DateTimeOffset.UtcNow:O}] Previous session ended unexpectedly.\n");
        }
        var s = new ActiveSessionInfo { Pid = Environment.ProcessId, StartedAt = NowMs(), Version = AppVersion };
        Fu.WriteTextAtomic(SessionPath, JsonSerializer.Serialize(s, Jc.Compact.ActiveSessionInfo));
    });
    public void EmergencySessionEnd(bool isCrash = true) {
        _runtime.ShuttingDown = true;
        _controlServer.EmergencyStop();
        SystemProxy.BeginShutdown();
        SystemProxy.RestoreSyncIfOursEmergency(!isCrash);
        Core.EmergencyKillSync();
        Try(() => Volatile.Read(ref _smart)?.Flush());
        if (!isCrash) Fu.TryDelete(SessionPath);
    }
    public async Task ShutdownAsync() {
        _runtime.BeginShutdownState();
        await CA(_controlServer.StopAsync(forShutdown: true));
        _subNodes.CancelSubscriptionRefreshes();
        _rules.CancelCrsRefreshes();
        await CA(Operations.BeginShutdownAsync());
        if (Interlocked.Exchange(ref _bgTimersCts, null) is { } oldBg) { await CA(TryAsync(oldBg.CancelAsync)); oldBg.Dispose(); }
        StopRuntimeLoops();
        SystemProxy.BeginShutdown();
        using var guard = await CA(TryAsync(() => _runtime.AcquireExclusiveLifecycleGuardAsync(true, 5000)));
        var (owned, restore) = Store.GetSystemProxyOwnership();
        if (!string.IsNullOrEmpty(owned)) {
            var restored = false;
            try { restored = await CA(SystemProxy.DisableIfOursAsync(owned, restore, true)); }
            catch {
                SystemProxy.RestoreSyncIfOursEmergency(clearStoreOwnership: true);
                restored = !SystemProxy.HasPendingUnrestoredOwnership;
            }
            if (restored && SystemProxy.HasPendingUnrestoredOwnership) Store.SetSystemProxyOwnership(null, null);
            else if (!restored && SystemProxy.HasPendingUnrestoredOwnership) {
                RefreshRecoverySummarySnapshot(
                    "Failed to restore Windows system proxy during shutdown.",
                    "退出时未能恢复 Windows 系统代理设置。");
            }
        }
        await CA(Core.StopAsync());
        await CA(Core.ShutdownHelperAsync());
        _runtime.FinishShutdownState();
        Volatile.Read(ref _smart)?.Flush();
        Fu.TryDelete(SessionPath);
    }

    public void RaiseStateChanged() => StateChanged?.Invoke();
    public void RaiseToast(string msg, bool isError) => ToastRequested?.Invoke(msg, isError);
    public ReleaseNotesEntry? PeekPendingWhatsNew() {
        var (cur, last, has) = (AppVersion, Store.GetLastSeenAppVersion(), File.Exists(WhatsNewPath));
        if (ReleaseNotesCatalog.TryResolvePendingWhatsNew(cur, last, Store.HadExistingConfigOnLoad, has, out var entry)) return entry;
        if (has) Fu.TryDelete(WhatsNewPath);
        if (!Eq(last, cur)) Store.SetLastSeenAppVersion(cur);
        return null;
    }
    public void AcknowledgeWhatsNew(string? version = null) {
        Fu.TryDelete(WhatsNewPath);
        var cur = AppVersion;
        Store.SetLastSeenAppVersion(Blank(version) || UpdateService.CompareVersionTags(cur, version) > 0 ? cur : version);
    }
    public void Dispose() {
        ShutdownAsync().GetAwaiter().GetResult();
        Operations.Dispose();
        SystemProxy.Dispose();
        Api.Dispose();
        Core.Dispose();
    }
}
