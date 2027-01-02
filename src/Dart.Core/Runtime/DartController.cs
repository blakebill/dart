using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Text.Json;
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
using Fu = Dart.Core.Storage.FileUtils;
using Jc = Dart.Core.Serialization.DartJsonContext;
using Pgn = Dart.Core.Parsers.PolicyGroupNormalizer;

namespace Dart.Core.Runtime;

public sealed partial class DartController : IDisposable, IControlPipeHost {
    public const string CoreLifecycleLane = RuntimeService.CoreLifecycleLane;
    public const string RoutingSelectionLane = RuntimeService.RoutingSelectionLane;
    public const string ProbeAndTestLane = RuntimeService.ProbeAndTestLane;
    public const string CustomOnlyProfileId = AppConstants.CustomOnlyProfileId;
    private const string GProxy = ProxyGroup, GAuto = AutoGroup, GSmart = SmartGroup, GFallback = FallbackGroup;

    private enum LiveRoutingCommitResult { NotApplied, StaleGeneration, Committed }
    private sealed record ActiveSweepNodesSnapshot(string ProfileId, List<ProxyNode> RoutableNodes, bool HasProxyProviders);
    private sealed record StartupIssueRecord(StartupIssueKind Kind, string MessageEn, string MessageZh);
    private readonly record struct PolicyGroupsViewCacheKey(
        StoreStateStamp StateStamp, long SettingsRevision, bool UseBuiltinRules, bool IsRunning,
        string? SelectedNode, IReadOnlyDictionary<string, ClashProxyState>? ProxyStates) {
        public bool Equals(PolicyGroupsViewCacheKey other) =>
            StateStamp == other.StateStamp && SettingsRevision == other.SettingsRevision
            && UseBuiltinRules == other.UseBuiltinRules && IsRunning == other.IsRunning
            && string.Equals(SelectedNode, other.SelectedNode, StringComparison.Ordinal)
            && ReferenceEquals(ProxyStates, other.ProxyStates);
        public override int GetHashCode() => HashCode.Combine(
            StateStamp, SettingsRevision, UseBuiltinRules, IsRunning,
            SelectedNode != null ? StringComparer.Ordinal.GetHashCode(SelectedNode) : 0,
            System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(ProxyStates));
    }
    private sealed record CachedFletchInfoEntry(long Generation, FletchInfoResponse Info);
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
    private readonly ConcurrentDictionary<string, NodeDropDiagnostics> _profileDropDiagnostics = new(ScOrd);
    private volatile NodeDropDiagnostics? _lastCustomImportDiagnostics;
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
    private List<PolicyGroupViewItem>? _cachedPolicyGroupsView;
    private PolicyGroupsViewCacheKey _cachedPolicyGroupsViewKey;
    private volatile IReadOnlyDictionary<string, ClashProxyState>? _lastProxyStates;
    private volatile CachedFletchInfoEntry? _cachedFletchInfo;
    private long _fullGroupQueryCompletedGen = -1;
    private StartupIssueRecord? _startupIssue;

    internal bool BypassDesiredSnapshotCacheForTest {
        get => _applyTracker.BypassDesiredSnapshotCacheForTest;
        set => _applyTracker.BypassDesiredSnapshotCacheForTest = value;
    }
    internal Func<HydratedSubscription, AppSettings, BuiltCoreConfig, CancellationToken, Task<bool>>? HotReloadTestHook {
        get => _runtime.HotReloadTestHook;
        set => _runtime.HotReloadTestHook = value;
    }
    internal Func<ConfigApplyTicket, CancellationToken, Task>? BeforeConfirmAppliedHookForTest {
        get => _runtime.BeforeConfirmAppliedHookForTest;
        set => _runtime.BeforeConfirmAppliedHookForTest = value;
    }
    internal int VerifyReloadTimeoutMsForTest {
        get => _runtime.VerifyReloadTimeoutMsForTest;
        set => _runtime.VerifyReloadTimeoutMsForTest = value;
    }
    internal ProfileActivationService ProfileActivation => _activation;
    internal BackupRestoreService BackupRestore => _backupRestore;
    internal ConfigApplyTracker ApplyTracker => _applyTracker;
    internal ControlPipeServer ControlServer => _controlServer;
    internal bool HasPendingPowerResumeForTest => Volatile.Read(ref _pendingPowerResume) != 0;
    internal Func<bool>? CanAutoResumeTunForTest { get; set; }
    internal Func<bool>? IsCoreRunningOverrideForTest { get; set; }
    internal Func<bool, CancellationToken, Task<NetworkDiagResult>>? RunNetworkDiagnosticsOverrideForTest { get; set; }
    internal void SetLastProxyStatesForTest(IReadOnlyDictionary<string, ClashProxyState>? states) => _lastProxyStates = states;

    public CoreRuntimeStatus? LastRuntimeStatus { get; private set; }
    public StartupIssueKind StartupIssueKind => Volatile.Read(ref _startupIssue)?.Kind ?? StartupIssueKind.None;
    public string? StartupIssueMessage => Volatile.Read(ref _startupIssue) is { } issue
        ? (IsEn ? issue.MessageEn : issue.MessageZh) : null;
    public DnsRecordsSnapshot? LastDnsSnapshot { get; set; }
    public NodeDropDiagnostics? LastCustomImportDiagnostics => _lastCustomImportDiagnostics;
    public NodeDropDiagnostics? GetProfileDropDiagnostics(string? profileId) =>
        Blank(profileId) ? null : _profileDropDiagnostics.TryGetValue(profileId, out var d) && d.HasDrops ? d : null;
    internal void RecordProfileDropDiagnostics(string profileId, NodeDropDiagnostics? diagnostics) {
        if (Blank(profileId)) return;
        if (diagnostics is { HasDrops: true }) _profileDropDiagnostics[profileId] = diagnostics.Clone();
        else _profileDropDiagnostics.TryRemove(profileId, out _);
    }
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
    public FletchCapabilities KernelCapabilities => _runtime.Capabilities;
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
        _applyTracker = new(ConfigApplyTracker.CaptureInitialDesiredSnapshot(Store));
        _runtime = new(Core, Api, SystemProxy, Connections, Operations, _applyTracker, new() {
            GetCurrentMixedPort = () => Store.CurrentMixedPort,
            SetLastRunning = v => { if (Store.LastRunning != v) Store.LastRunning = v; },
            IsEnglish = () => IsEn,
            ClearLastProxyStates = () => _lastProxyStates = null,
            ResetLiveCaches = ResetLiveCaches,
            StartRuntimeLoops = () => {
                ClearStartupIssue(raiseStateChanged: false);
                StartRuntimeLoops();
            },
            StopRuntimeLoops = StopRuntimeLoops,
            ClearActiveSweepNodes = () => _activeSweepNodes = null,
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
            ReconcilePendingRecoveryOnApplySuccess = ReconcilePendingRecoveryOnApplySuccess,
            ApplyProfileContextAsync = ApplyRunningProfileContextAsync,
            RedactMessage = Toolbox.RedactForExport
        }, Store);
        var host = new MutationServiceHost(this);
        _rules = new(Store, new() {
            Host = host, IsActiveOrIntended = () => ActiveOrIntended, IsShuttingDown = () => _runtime.ShuttingDown,
            GetRunningProxyPort = () => RunningProxyPort, RestartCoreIfRunningAsync = ct => RestartCoreIfRunningAsync(ct),
            CommitMutationAsync = (restart, ct) => CommitMutationAsync(restart, ct),
            RecoverRunningCoreAfterRollbackAsync = RecoverRunningCoreAfterRollbackAsync, TrimIfDeepSleep = TrimIfDeepSleep
        });
        _activation = new(Store, Core, Transactions, _recovery, _runtime, _applyTracker, host, RecordProfileDropDiagnostics);
        _subNodes = new(Store, History, Transactions, _recovery, _runtime, _applyTracker, new() {
            Host = host, CommitMutationAsync = CommitMutationAsync,
            StartCoreAsync = ct => StartCoreAsync(ct), RestartCoreIfRunningAsync = ct => RestartCoreIfRunningAsync(ct),
            TrimIfDeepSleep = TrimIfDeepSleep,
            RecordProfileDropDiagnostics = RecordProfileDropDiagnostics,
            RecordCustomImportDiagnostics = d => _lastCustomImportDiagnostics = d?.HasDrops == true ? d.Clone() : null
        }, Core, _activation);
        _backupRestore = new(Store, Backups, Transactions, _recovery, _runtime, _applyTracker,
            _activation, _subNodes, _rules, new() {
                Host = host,
                ResetCachesAfterRestore = () => {
                    ClearLiveViewCaches(true);
                    ResetLiveCaches();
                    _activeSweepNodes = null;
                }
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
        _controlServer = new(Store, Core, Api, Connections, Toolbox, this, _customDataDir);
        Store.SecretMaterialVersionChanged += _ => {
            if (!_runtime.ShuttingDown) Toolbox.ScheduleSecretMatcherWarmup(onlyIfWarmed: true);
        };
        Core.LogAdded += entry => LogAdded?.Invoke(entry);
        Core.UnexpectedExit += OnCoreUnexpectedExit;
    }

    string? IControlPipeHost.GetActiveProfileName() =>
        Store.GetSubscriptionMetadata(Store.ActiveSubId)?.Name
        ?? (GetEffectiveActiveProfileId() == CustomOnlyProfileId ? "Local Nodes" : null);
    Task<List<ProxyNode>> IControlPipeHost.GetDisplayNodesAsync(CancellationToken ct) => GetAllDisplayNodesAsync(ct);
    Task<List<PolicyGroupViewItem>> IControlPipeHost.GetPolicyGroupsAsync(CancellationToken ct) => GetPolicyGroupsViewAsync(ct);
    List<PolicyGroupViewItem> IControlPipeHost.GetCachedPolicyGroups() => GetCachedPolicyGroupsView();
    Task<RouteInspectResult> IControlPipeHost.ExplainRouteAsync(
        string rawTarget, string? network, string? processName, bool resolveDns, CancellationToken ct) =>
        ExplainRouteWithSmartAsync(rawTarget, network, processName, resolveDns, ct);
    Task<SmartInspectResponse?> IControlPipeHost.GetSmartInspectAsync(int limit, CancellationToken ct) =>
        GetSmartInspectAsync(limit, ct);
    async Task<int> IControlPipeHost.GetActiveRuleCountAsync(CancellationToken ct) => IsCoreRunning
        ? (await CA(TryAsync(() => Api.GetLiveRulesAsync(ct))))?.Count ?? 0 : Store.ListLocalRules().Count;
    Task IControlPipeHost.SelectGroupOutboundAsync(string groupName, string outbound, CancellationToken ct) =>
        SetPolicyGroupOutboundAsync(groupName, outbound, ct);
    bool IControlPipeHost.CanToggleTunWithoutElevation() =>
        AdminService.IsAdministrator() || Core.CanStartTunWithoutElevation();
    Task<int?> IControlPipeHost.TestSingleNodeDelayAsync(string nodeName, int timeoutMs, CancellationToken ct) =>
        Api.TestNodeDelayAsync(nodeName, Cfg.TestUrl, timeoutMs, force: true, ct: ct);
    void IControlPipeHost.LogAudit(string message) => Log(message);
    void IControlPipeHost.TrimIfDeepSleep(bool compact) => TrimIfDeepSleep(compact);

    public void SetControlMode(string mode) {
        var norm = ControlConstants.NormalizeMode(mode);
        Store.UpdateSettings(s => s.ControlMode = norm);
        _controlServer.Reconfigure(norm);
        Log($"[Control] CLI/MCP control mode set to '{norm}'.");
        RaiseStateChanged();
    }

    public async Task<RouteInspectResult> ExplainRouteWithSmartAsync(
        string rawTarget, string? network = null, string? processName = null, bool resolveDns = true, CancellationToken ct = default) {
        ct.ThrowIfCancellationRequested();
        RouteInspectResult r;
        SmartInspectResponse? snap;
        var coreRunning = IsCoreRunning;
        var cachedSnap = coreRunning ? PeekSmartInspect() : null;
        if (coreRunning && cachedSnap == null) {
            var inspectTask = Toolbox.InspectRouteAsync(rawTarget, ct, network, processName, resolveDns);
            var smartTask = TryAsync(() => GetSmartInspectAsync(32, ct));
            await CA(Task.WhenAll(inspectTask, smartTask));
            ct.ThrowIfCancellationRequested();
            r = inspectTask.Result;
            snap = smartTask.Result;
        } else {
            r = await CA(Toolbox.InspectRouteAsync(rawTarget, ct, network, processName, resolveDns));
            if (!coreRunning && !IsCoreRunning) return r;
            snap = cachedSnap ?? PeekSmartInspect();
        }
        var s = Cfg;
        var smartHit = r.Chain.Contains(GSmart, ScOrd) || Eq(r.FinalOutbound, GSmart);
        if (!IsCoreRunning) return r;
        snap ??= PeekSmartInspect();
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
    private static bool IsCompat(ProxyNode n) => ProxyProtocolCatalog.IsNodeSupported(n, out _);
    private static bool IsRoutable(ProxyNode n) => IsCompat(n) && !Pgn.IsInfoPseudoNodeName(n.Name);
    private static bool IsTransitRoutable(ProxyNode n) => IsRoutable(n) && !ProxyProtocolCatalog.HasDialerProxy(n);
    private void CancelTrafficStream() { if (Volatile.Read(ref _activeTrafficCts) is { } c) Try(c.Cancel); }
    internal void ResetLiveCaches() {
        _initReachDone = false;
        _cachedFletchInfo = null;
        Volatile.Write(ref _fullGroupQueryCompletedGen, -1);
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
        lock (_smartLock) return _smart ??= new();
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
        (LastDnsSnapshot, _lastProxyStates, _cachedFletchInfo) = (null, null, null);
        Volatile.Write(ref _fullGroupQueryCompletedGen, -1);
        lock (_nodeCacheLock) {
            (_cachedNodes, _cachedNodesKey) = (null, "");
            (_cachedPolicyGroupsView, _cachedPolicyGroupsViewKey) = (null, default);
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
        CoreRuntimeState.Stopped => "stopped",
        CoreRuntimeState.Starting => "starting",
        CoreRuntimeState.Running => "running",
        CoreRuntimeState.Reloading => "reloading",
        CoreRuntimeState.Restarting => "restarting",
        CoreRuntimeState.Stopping => "stopping",
        CoreRuntimeState.Recovering => "recovering",
        CoreRuntimeState.Faulted => "faulted",
        _ => "stopped"
    };
    internal static string FormatConsistencyState(RuntimeConsistencyState state) => state switch {
        RuntimeConsistencyState.Synced => "synced",
        RuntimeConsistencyState.Applying => "applying",
        RuntimeConsistencyState.SavedPendingStart => "saved-pending-start",
        RuntimeConsistencyState.SavedNotApplied => "saved-not-applied",
        RuntimeConsistencyState.RolledBack => "rolled-back",
        RuntimeConsistencyState.RecoveryRequired => "recovery-required",
        _ => "unknown"
    };
    internal static string FormatRecoveryHealthState(RecoveryHealthState state) => state switch {
        RecoveryHealthState.RecoveryRequired => "recovery-required",
        RecoveryHealthState.Unknown => "unknown",
        _ => "healthy"
    };
    internal static string FormatStartupIssueKind(StartupIssueKind kind) => kind switch {
        StartupIssueKind.TunAutoResumeSkipped => "tun-auto-resume-skipped",
        StartupIssueKind.CoreStartFailed => "core-start-failed",
        StartupIssueKind.InitializationFailed => "initialization-failed",
        _ => "none"
    };
    public void RecordStartupIssue(StartupIssueKind kind, string? detail = null, bool raiseToast = true) {
        if (kind == StartupIssueKind.None) {
            ClearStartupIssue();
            return;
        }
        var cleanDetail = HasText(detail) ? Toolbox.RedactForExport(detail).Trim() : null;
        var (msgEn, msgZh) = kind switch {
            StartupIssueKind.TunAutoResumeSkipped => (
                "TUN auto-resume was skipped because administrator authorization is required. Click Start Core to authorize Dart TUN.",
                "TUN 模式需要管理员授权，已跳过开机自动恢复。请点击「启动内核」以授权 Dart TUN。"),
            StartupIssueKind.CoreStartFailed => HasText(cleanDetail)
                ? ($"Failed to auto-start Fletch Core: {cleanDetail}", $"自动启动 Fletch 内核失败：{cleanDetail}")
                : ("Failed to auto-start Fletch Core during startup. Check logs and retry.", "开机自动启动 Fletch 内核失败，请检查日志后重试。"),
            StartupIssueKind.InitializationFailed => HasText(cleanDetail)
                ? ($"Startup initialization failed: {cleanDetail}", $"启动初始化失败：{cleanDetail}")
                : ("Startup initialization failed. Check logs and retry.", "启动初始化失败，请检查日志后重试。"),
            _ => ("", "")
        };
        Volatile.Write(ref _startupIssue, new StartupIssueRecord(kind, msgEn, msgZh));
        RaiseStateChanged();
        if (raiseToast) RaiseToast(IsEn ? msgEn : msgZh, kind != StartupIssueKind.TunAutoResumeSkipped);
    }
    public void ClearStartupIssue(bool raiseStateChanged = true) {
        if (Interlocked.Exchange(ref _startupIssue, null) != null && raiseStateChanged) RaiseStateChanged();
    }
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
    internal ConfigInputSnapshot CaptureCurrentDesiredSnapshotUncached() => _applyTracker.CaptureDesiredSnapshotUncached(Store);
    internal ConfigInputSnapshot CaptureCurrentDesiredSnapshot() => _applyTracker.CaptureDesiredSnapshot(Store);
    private ConfigInputSnapshot CaptureInputSnapshot(
        HydratedSubscription? effProf, AppSettings s, string? selectedNode = null,
        ManagedNodeOverride? pinOverride = null, bool useExplicitPin = false) {
        var d = Store.CaptureDesiredStateInputs();
        var effId = effProf?.Id ?? d.ActiveSubMetadata?.Id ?? (d.HasEnabledCustomNodes ? CustomOnlyProfileId : null);
        return ConfigInputSnapshot.Create(
            effId, effProf?.ConfigHash, effProf?.FallbackNodes, d.Stamp.CustomNodesVersion, d.LocalRulesRevision,
            d.EnabledRuleSetStamps, s, selectedNode ?? d.SelectedNode, useExplicitPin ? pinOverride : d.NodeOverride,
            profileOverrideYaml: effProf?.OverrideYaml ?? d.ActiveSubMetadata?.OverrideYaml,
            capabilities: _runtime.Capabilities);
    }
    private long SyncDesiredConfigVersion() => _applyTracker.SyncDesired(CaptureCurrentDesiredSnapshot()).Version;
    private Task<bool> ConfirmAppliedTicketAsync(
        ConfigApplyTicket ticket, bool completePendingRecovery, CancellationToken ct) =>
        _runtime.ConfirmAppliedTicketAsync(ticket, completePendingRecovery, ct);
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
            try { restored = await CA(SystemProxy.DisableIfOursAsync(owned, restore, true)); } catch {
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
        Fu.TryDelete(SessionPath);
    }

    public static string FormatGuiErrorMessage(string message) =>
        message.Contains("level=error", IC) || message.Contains("level=fatal", IC)
            ? message
            : $"level=error {message}";

    public void RaiseStateChanged() => StateChanged?.Invoke();
    public void RaiseToast(string msg, bool isError) {
        if (isError && HasText(msg)) Core.AppendGuiLog(FormatGuiErrorMessage(msg));
        ToastRequested?.Invoke(msg, isError);
    }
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
        Store.SetLastSeenAppVersion(Blank(version) || AppConstants.CompareVersionTags(cur, version) > 0 ? cur : version);
    }
    public void Dispose() {
        ShutdownAsync().GetAwaiter().GetResult();
        Operations.Dispose();
        SystemProxy.Dispose();
        Api.Dispose();
        Core.Dispose();
    }
}
