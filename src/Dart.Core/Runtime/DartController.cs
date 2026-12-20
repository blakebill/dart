using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Text;
using System.Security.Cryptography;
using System.Text.Json;
using Dart.Core.Converter;
using Dart.Core.Models;
using Dart.Core.Parsers;
using Dart.Core.Smart;
using Dart.Core.Storage;
using Dart.Core.SystemIntegration;
using Ccb = Dart.Core.Converter.CoreConfigBuilder;
using Fu = Dart.Core.Storage.FileUtils;
using Jc = Dart.Core.Serialization.DartJsonContext;
using Pgn = Dart.Core.Parsers.PolicyGroupNormalizer;
using static Dart.Core.Models.AppConstants;
using static Dart.Core.Runtime.Rt;

namespace Dart.Core.Runtime;

public sealed class DartController : IDisposable {
    public const string CoreLifecycleLane = "core-lifecycle", RoutingSelectionLane = "routing-selection";
    public const string ProbeAndTestLane = "probe-and-test", CustomOnlyProfileId = "__custom__";
    private const string GProxy = ProxyGroup, GAuto = AutoGroup, GSmart = SmartGroup, GFallback = FallbackGroup, GGlobal = GlobalGroup;

    private sealed record ActiveSweepNodesSnapshot(string ProfileId, List<ProxyNode> RoutableNodes, bool HasProxyProviders);
    private sealed record RunningCoreTopology(int Mixed, int Api, bool Tun, string Stack, bool Strict, int Mtu, bool Ipv6,
        bool AutoRoute, bool AutoDetect, bool DnsHijack, string TunDns, string BypassCidrsKey);
    private sealed class CallbackProgress<T>(Action<T> onReport) : IProgress<T> { public void Report(T v) => onReport(v); }
    private sealed class RuntimeApplyUnknownException(string message, Exception? inner = null)
        : InvalidOperationException(message, inner);

    private sealed class ApplyAttemptRef { public long TargetCoreGen; }

    private readonly SemaphoreSlim _sweepLock = new(1, 1), _recoveryLock = new(1, 1);
    private readonly Lock _crashLock = new(), _smartLock = new(), _wakeGate = new(), _liveGroupsGate = new();
    private readonly Lock _subRefreshGate = new(), _crsRefreshGate = new();
    private readonly Dictionary<string, List<CancellationTokenSource>> _subRefreshTokens = new(ScOrd);
    private readonly Dictionary<string, List<CancellationTokenSource>> _crsRefreshTokens = new(ScOrd);
    private readonly Queue<long> _crashTimestamps = new(); private readonly AutoNodeSelector _autoSelector = new();
    private readonly RecoveryCoordinator _recovery;
    private readonly ConfigApplyTracker _applyTracker;
    private readonly string? _customDataDir; private SmartSelectionEngine? _smart; private RunningCoreTopology? _runningTopology;
    private CancellationTokenSource? _runtimeLoopsCts, _bgTimersCts, _activeTrafficCts;
    private volatile ActiveSweepNodesSnapshot? _activeSweepNodes;
    private volatile bool _isDeepSleep, _isDisplayOff, _isLowPower, _systemProxyOn, _intendedSysProxy, _coreIntended;
    private volatile bool _shuttingDown, _netAddrSub, _fallbackDirty, _initReachDone, _lastHotReloadOutcomeUnknown;
    private long _transientTrafficUntil, _lastSmartSweepTick, _coreGen, _coreStartedMs, _recoverySeq, _lastRecoveryMs;
    private long _dialSeq, _lastCoreCheckTick = -1;
    private TaskCompletionSource _trafficWake = WakeTcs(), _sweepWake = WakeTcs();
    private string _lastPhysNetKey = "", _cachedBaseNodesKey = "", _cachedNodesKey = "";
    private HashSet<string> _liveRoutedSelectGroups = new(ScOrd);
    private int _smartCursor, _overrideFailStreak, _coreCheckInFlight, _prewarmInFlight, _pendingPowerResume;
    private int _runtimeState = (int)CoreRuntimeState.Stopped;
    private int _consistencyState = (int)RuntimeConsistencyState.Synced, _mirroredConsistencyState = (int)RuntimeConsistencyState.Synced;
    private volatile string? _lastConsistencyMessage, _mirroredConsistencyMessage;
    private bool _dialSupported = true, _lastCoreCheckProxy, _lastCoreCheckOk, _coreCheckDelayed, _forceCoreRunningForTest;
    private volatile string? _detectedCoreUpdate; private List<ProxyNode>? _cachedBaseNodes, _cachedNodes;
    private volatile IReadOnlyDictionary<string, ClashProxyState>? _lastProxyStates;

    internal Func<HydratedSubscription, AppSettings, BuiltCoreConfig, CancellationToken, Task<bool>>? HotReloadTestHook { get; set; }
    internal Func<ConfigApplyTicket, CancellationToken, Task>? BeforeConfirmAppliedHookForTest { get; set; }
    internal int VerifyReloadTimeoutMsForTest { get; set; } = 2500;
    public CoreRuntimeStatus? LastRuntimeStatus { get; private set; }
    public DnsRecordsSnapshot? LastDnsSnapshot { get; set; }
    public CoreRuntimeState RuntimeState {
        get => (CoreRuntimeState)Volatile.Read(ref _runtimeState);
        private set => Volatile.Write(ref _runtimeState, (int)value);
    }
    public RuntimeConsistencyState ConfigApplyState { get { PullReflectedTrackerState(); return _applyTracker.State; } }
    public string? LastConfigApplyMessage { get { PullReflectedTrackerState(); return _applyTracker.Message; } }
    public RecoveryStateSnapshot RecoverySummary => _recovery.CurrentSummary;
    public int PendingRecoveryCount => RecoverySummary.PendingCount;
    public RuntimeConsistencyState ConsistencyState => RecoverySummary.State switch {
        RecoveryHealthState.RecoveryRequired => RuntimeConsistencyState.RecoveryRequired,
        RecoveryHealthState.Unknown => RuntimeConsistencyState.Unknown,
        _ => ConfigApplyState
    };
    public string? AppliedProfileId => _applyTracker.AppliedProfileId;
    public string? AppliedConfigHash => _applyTracker.AppliedConfigHash;
    public string? AppliedClashMode => _applyTracker.AppliedClashMode;
    public string? AppliedSelectedNode => _applyTracker.AppliedSelectedNode;
    public string? LastConsistencyMessage {
        get {
            var applyMsg = LastConfigApplyMessage;
            var rec = RecoverySummary;
            if (rec.State != RecoveryHealthState.Healthy)
                return IsEn ? (rec.MessageEn ?? rec.MessageZh ?? applyMsg) : (rec.MessageZh ?? rec.MessageEn ?? applyMsg);
            return applyMsg;
        }
    }
    public long DesiredConfigVersion => _applyTracker.SyncDesired(CaptureCurrentDesiredSnapshot()).Version;
    public long AppliedConfigVersion => _applyTracker.AppliedConfigVersion;
    public bool HasUnappliedChanges {
        get {
            PullReflectedTrackerState();
            return _applyTracker.CaptureSnapshot(CaptureCurrentDesiredSnapshot(), IsCoreRunning).HasUnappliedChanges;
        }
    }
    public long CurrentCoreGeneration => Volatile.Read(ref _coreGen);
    public bool IsCustomDataDirectory => HasText(_customDataDir); public OperationCoordinator Operations { get; } = new();
    public AppStore Store { get; } public ProfileHistoryStore History { get; } public BackupService Backups { get; }
    public TransactionJournal Transactions { get; }
    public CoreManager Core { get; } public ClashApiClient Api { get; } = new(); public ConnectionSnapshotService Connections { get; }
    public SystemProxyService SystemProxy { get; } public UwpLoopbackService Uwp { get; } = new();
    public ProcessDiscoveryService Processes { get; } = new(); public UpdateService Updates { get; }
    public ToolboxService Toolbox { get; }
    public bool IsBackgroundDeepSleep => _isDeepSleep; public bool IsDisplayOff => _isDisplayOff;
    public bool IsLowPowerState => _isLowPower; public SmartSelectionEngine Smart => Volatile.Read(ref _smart) ?? InitSmartEngine();
    public event Action? StateChanged; public event Action<TrafficSample>? TrafficUpdated;
    public event Action<LogEntry>? LogAdded; public event Action<string, bool>? ToastRequested;
    public event Action? BackgroundSweepCompleted; public event Action? BackgroundMemoryReclaimRequested;

    public DartController(string? customDataDir = null, string? bundledBinDirectory = null)
        : this(customDataDir, bundledBinDirectory, null) { }

    internal DartController(string? customDataDir, string? bundledBinDirectory, ISystemProxyBackend? proxyBackend) {
        _customDataDir = Blank(customDataDir) ? null : Path.GetFullPath(customDataDir);
        Store = new(_customDataDir); History = new(Store.RootDirectory); Backups = new(Store, History);
        Transactions = new(Store.RootDirectory); _recovery = new(Transactions);
        Core = new(Store, bundledBinDirectory); Connections = new(Api); SystemProxy = new(Store, proxyBackend);
        Updates = new(Store, Core); Toolbox = new(Store, Core, Api, BuildCurrentConfigInternalAsync);
        Core.LogAdded += entry => LogAdded?.Invoke(entry); Core.UnexpectedExit += OnCoreUnexpectedExit;
        _applyTracker = new(CaptureCurrentDesiredSnapshot(), MirrorTrackerState);
    }

    private bool IsEn => Store.CurrentLanguage.Equals("en", IC); private string Msg(string en, string zh) => IsEn ? en : zh;
    private AppSettings Cfg => Store.GetSettings(); private AppSettings SetCfg(Action<AppSettings> fn) => Store.UpdateSettings(fn);
    private void Log(string msg) => Core.AppendGuiLog(msg);
    private int RunningProxyPort => Core.IsRunning ? Store.CurrentMixedPort : 0;
    private bool IsCoreRunning => Core.IsRunning || _forceCoreRunningForTest;
    private bool ActiveOrIntended => IsCoreRunning || _coreIntended; private bool HasSysProxy => _systemProxyOn || _intendedSysProxy;
    private CancellationToken LoopCt => _runtimeLoopsCts?.Token ?? default;
    private string BaseNodesKey => $"{Store.ActiveSubId}|{Store.StoreMutationVersion}|{Store.CustomNodesVersion}";
    private string SessionPath => Path.Combine(Store.RootDirectory, "active-session.json");
    private string WhatsNewPath => Path.Combine(Store.RootDirectory, ReleaseNotesCatalog.PendingUpdateMarkerFileName);
    private static TaskCompletionSource WakeTcs() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static string MapOut(string tok) => tok switch { "direct" => "DIRECT", "reject" => "REJECT", _ => tok };
    private static string? ResolveOvOut(string mode, string? def) =>
        (mode switch { "direct" => "DIRECT", "reject" => "REJECT", "proxy" => GProxy, _ => def }) is { } r ? MapOut(r) : null;
    private static RunningCoreTopology CaptureTopo(AppSettings s) => new(s.MixedPort, s.ClashApiPort, s.EnableTun,
        NormalizeTunStack(s.TunStack), s.TunStrictRoute, NormalizeTunMtu(s.TunMtu),
        s.EnableIpv6 && !s.DnsStrategy.Equals("ipv4_only", IC), s.TunAutoRoute, s.TunAutoDetectInterface, s.TunDnsHijack,
        NormalizeTunDnsMode(s.TunDnsMode), s.EnableTun && s.TunAutoRoute && s.TunBypassCidrs.Count > 0
            ? string.Join(';', s.TunBypassCidrs) : "");
    private static string? NewerTag(string? l, string? c) =>
        HasText(l) && HasText(c) && UpdateService.CompareVersionTags(l, c) > 0 ? l.Trim().TrimStart('v', 'V') : null;
    private static bool IsCompat(ProxyNode n) => Ccb.IsNodeSupported(n, out _);
    private static bool IsRoutable(ProxyNode n) => IsCompat(n) && !Pgn.IsInfoPseudoNodeName(n.Name);
    private static bool IsTransitRoutable(ProxyNode n) => IsRoutable(n) && !Ccb.HasDialerProxy(n);
    private void CancelTrafficStream() { if (Volatile.Read(ref _activeTrafficCts) is { } c) Try(c.Cancel); }
    private void ResetLiveCaches() { _initReachDone = false; Api.ClearDelayCaches(); _autoSelector.Reset(); Connections.Invalidate(); }
    private void WakeAll() { SignalWake(ref _trafficWake); SignalWake(ref _sweepWake); }
    private Task RunLifecycleAsync(Func<CancellationToken, Task> fn, CancellationToken ct) =>
        Operations.RunLatestAsync(CoreLifecycleLane, fn, ct);
    private Task<T> RunLifecycleAsync<T>(Func<CancellationToken, Task<T>> fn, CancellationToken ct) =>
        Operations.RunLatestAsync(CoreLifecycleLane, fn, ct);
    private Task RunRoutingAsync(Func<CancellationToken, Task> fn, CancellationToken ct) =>
        Operations.RunLatestAsync(RoutingSelectionLane, fn, ct);
    private Task CancelAuxLanesAsync() =>
        Task.WhenAll(Operations.CancelLaneAsync(ProbeAndTestLane), Operations.CancelLaneAsync(RoutingSelectionLane));
    private Task GetWakeTask(ref TaskCompletionSource w) { lock (_wakeGate) return w.Task.IsCompleted ? (w = WakeTcs()).Task : w.Task; }
    private void SignalWake(ref TaskCompletionSource w) {
        TaskCompletionSource prev; lock (_wakeGate) { prev = w; if (prev.Task.IsCompleted) w = WakeTcs(); } prev.TrySetResult();
    }
    private SmartSelectionEngine InitSmartEngine()
        { lock (_smartLock) { if (_smart == null) (_smart = new(Store.RootDirectory)).SetMode(Cfg.SmartMode); return _smart; } }
    private List<ProxyNode> GetOrBuildBaseNodes() => _cachedBaseNodes != null && _cachedBaseNodesKey == BaseNodesKey
        ? _cachedBaseNodes : (_cachedBaseNodes = GetEffectiveActiveProfile()?.Nodes ?? [], _cachedBaseNodesKey = BaseNodesKey).Item1;
    public Dictionary<string, SmartNodeQuality>? PeekNodeQualities() => Volatile.Read(ref _smart)?.GetNodeQualities();
    public IReadOnlyList<ProxyNode> GetCachedDisplayNodes() =>
        _cachedNodes != null && _cachedNodesKey == $"{BaseNodesKey}|{Core.IsRunning}" ? _cachedNodes : GetOrBuildBaseNodes();
    public void ClearLiveViewCaches(bool clearBaseNodes = false) {
        (LastDnsSnapshot, _lastProxyStates, _cachedNodes, _cachedNodesKey) = (null, null, null, "");
        if (clearBaseNodes) (_cachedBaseNodes, _cachedBaseNodesKey) = (null, "");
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
        _isDeepSleep = active; if (!active) { WakeAll(); return; }
        Volatile.Write(ref _transientTrafficUntil, 0); ClearLiveViewCaches(true); CancelTrafficStream();
    }
    public void SetPowerSavingState(bool displayOff, bool lowPower) {
        var (prevOff, prevLow) = (_isDisplayOff, _isLowPower); (_isDisplayOff, _isLowPower) = (displayOff, lowPower);
        if (displayOff && !prevOff) CancelTrafficStream();
        else if (!displayOff && prevOff) WakeAll(); else if (!lowPower && prevLow) SignalWake(ref _sweepWake);
    }
    private void TrimIfDeepSleep(bool compact) {
        if (!_isDeepSleep) return; Store.TrimMemoryCache(); ClearLiveViewCaches(true);
        if (compact) BackgroundMemoryReclaimRequested?.Invoke();
    }

    internal static string FormatRuntimeState(CoreRuntimeState state) => state switch {
        CoreRuntimeState.Stopped => "stopped", CoreRuntimeState.Starting => "starting", CoreRuntimeState.Running => "running",
        CoreRuntimeState.Reloading => "reloading", CoreRuntimeState.Restarting => "restarting", CoreRuntimeState.Stopping => "stopping",
        CoreRuntimeState.Recovering => "recovering", CoreRuntimeState.Faulted => "faulted", _ => "stopped"
    };
    internal static string FormatConsistencyState(RuntimeConsistencyState state) => state switch {
        RuntimeConsistencyState.Synced => "synced", RuntimeConsistencyState.Applying => "applying",
        RuntimeConsistencyState.SavedPendingStart => "saved-pending-start",
        RuntimeConsistencyState.SavedNotApplied => "saved-not-applied",
        RuntimeConsistencyState.RolledBack => "rolled-back",
        RuntimeConsistencyState.RecoveryRequired => "recovery-required", _ => "unknown"
    };
    internal static string FormatRecoveryHealthState(RecoveryHealthState state) => state switch {
        RecoveryHealthState.RecoveryRequired => "recovery-required",
        RecoveryHealthState.Unknown => "unknown", _ => "healthy"
    };
    private bool IsSameRunningGeneration(long expectedGen) =>
        !_shuttingDown && IsCoreRunning && Volatile.Read(ref _coreGen) == expectedGen;
    private void MirrorTrackerState(RuntimeConsistencyState state, string? message) {
        Volatile.Write(ref _consistencyState, (int)state);
        Volatile.Write(ref _mirroredConsistencyState, (int)state);
        _lastConsistencyMessage = message;
        _mirroredConsistencyMessage = message;
    }
    private void PullReflectedTrackerState() => _applyTracker.ReconcileExternalOverride(() => {
        var curSt = Volatile.Read(ref _consistencyState);
        var mirSt = Volatile.Read(ref _mirroredConsistencyState);
        var curMsg = _lastConsistencyMessage;
        var mirMsg = _mirroredConsistencyMessage;
        var changed = curSt != mirSt || !ReferenceEquals(curMsg, mirMsg);
        return (changed, (RuntimeConsistencyState)curSt, curMsg);
    });
    private List<EnabledRuleSetStamp> CaptureEnabledRuleSetStamps() {
        List<EnabledRuleSetStamp> stamps = [];
        foreach (var c in Store.ListCustomRuleSets())
            if (c.Enabled) stamps.Add(new(c.Id, c.ObjectGeneration, c.ContentRevision, c.Target));
        return stamps;
    }
    internal ConfigInputSnapshot CaptureCurrentDesiredSnapshot() {
        var activeId = Store.ActiveSubId;
        var meta = HasText(activeId) ? Store.GetSubscriptionMetadata(activeId) : null;
        var customVer = Store.CustomNodesVersion;
        var hasCustom = Store.HasEnabledCustomNodes();
        var effId = meta?.Id ?? (hasCustom ? CustomOnlyProfileId : null);
        return ConfigInputSnapshot.Create(
            effId, meta?.ConfigHash, meta?.ObjectGeneration ?? 0, meta?.ContentRevision ?? 0,
            meta?.FallbackNodes, customVer, Store.LocalRulesRevision, CaptureEnabledRuleSetStamps(),
            Cfg, Store.SelectedNode, Store.GetNodeOverride());
    }
    private ConfigInputSnapshot CaptureInputSnapshot(
        HydratedSubscription? effProf, AppSettings s, string? selectedNode = null,
        ManagedNodeOverride? pinOverride = null, bool useExplicitPin = false) =>
        ConfigInputSnapshot.Create(
            effProf?.Id ?? GetEffectiveActiveProfileId(), effProf?.ConfigHash,
            effProf?.ObjectGeneration ?? 0, effProf?.ContentRevision ?? 0, effProf?.FallbackNodes,
            Store.CustomNodesVersion, Store.LocalRulesRevision, CaptureEnabledRuleSetStamps(),
            s, selectedNode ?? Store.SelectedNode, useExplicitPin ? pinOverride : Store.GetNodeOverride());
    private long SyncDesiredConfigVersion() => _applyTracker.SyncDesired(CaptureCurrentDesiredSnapshot()).Version;
    private async Task<bool> ConfirmAppliedTicketAsync(
        ConfigApplyTicket ticket, bool completePendingRecovery, CancellationToken ct) {
        if (BeforeConfirmAppliedHookForTest is { } hook) await CA(hook(ticket, ct));
        PullReflectedTrackerState();
        var confirmed = _applyTracker.TryConfirmApplied(
            ticket, CurrentCoreGeneration, CaptureCurrentDesiredSnapshot(), IsEn, out _, out var matchesDesired);
        if (confirmed && matchesDesired && completePendingRecovery)
            ReconcilePendingRecoveryOnApplySuccess();
        return confirmed;
    }
    private bool ConfirmLivePatch(long expectedCoreGen, Func<ConfigInputSnapshot, ConfigInputSnapshot> mutateSingleField) {
        PullReflectedTrackerState();
        return _applyTracker.TryConfirmLivePatch(
            expectedCoreGen, CurrentCoreGeneration, mutateSingleField, CaptureCurrentDesiredSnapshot(), IsEn, out _);
    }
    internal bool TryRecordAppliedState(
        HydratedSubscription? prof, AppSettings s, string? selected, long reqSeq, string snapStamp, long snapVer,
        bool completePendingRecovery = true, long? targetCoreGen = null) {
        PullReflectedTrackerState();
        var desired = CaptureCurrentDesiredSnapshot();
        var snap = ConfigInputSnapshot.Create(
            prof?.Id ?? GetEffectiveActiveProfileId(), prof?.ConfigHash,
            prof?.ObjectGeneration ?? 0, prof?.ContentRevision ?? 0, prof?.FallbackNodes,
            desired.CustomNodesVersion, desired.LocalRulesRevision, desired.EnabledRuleSets,
            s, selected ?? Store.SelectedNode, Store.GetNodeOverride(), sourceDesiredVersion: snapVer) with {
                Fingerprint = snapStamp
            };
        var ticket = new ConfigApplyTicket(reqSeq, targetCoreGen ?? CurrentCoreGeneration, snap, prof);
        var ok = _applyTracker.TryConfirmApplied(ticket, CurrentCoreGeneration, desired, IsEn, out _, out var matchesDesired);
        if (ok && matchesDesired && completePendingRecovery)
            ReconcilePendingRecoveryOnApplySuccess();
        return ok;
    }
    internal bool TryRecordApplyFailure(long reqSeq, bool isUnknown, string errorMessage, long expectedCoreGen = 0) {
        PullReflectedTrackerState();
        return _applyTracker.TryRecordFailure(
            reqSeq, expectedCoreGen, CurrentCoreGeneration, IsCoreRunning, isUnknown, errorMessage,
            CaptureCurrentDesiredSnapshot(), IsEn);
    }
    internal long BeginApplyForTest(out string snapStamp, out long snapVer) {
        var (snap, ver) = _applyTracker.SyncDesired(CaptureCurrentDesiredSnapshot());
        snapStamp = snap.Fingerprint;
        snapVer = ver;
        return _applyTracker.NextRequestSeq();
    }
    internal ConfigApplyTicket BeginApplyTicketForTest(long? targetCoreGen = null) {
        var (snap, _) = _applyTracker.SyncDesired(CaptureCurrentDesiredSnapshot());
        return _applyTracker.CreateTicket(snap, GetEffectiveActiveProfile(), targetCoreGen ?? CurrentCoreGeneration);
    }
    internal bool TryCommitAppliedTicketForTest(ConfigApplyTicket ticket, bool completePendingRecovery = false) {
        PullReflectedTrackerState();
        var ok = _applyTracker.TryConfirmApplied(
            ticket, CurrentCoreGeneration, CaptureCurrentDesiredSnapshot(), IsEn, out _, out var matchesDesired);
        if (ok && matchesDesired && completePendingRecovery) ReconcilePendingRecoveryOnApplySuccess();
        return ok;
    }
    internal bool TryCommitAppliedStateForTest(
        HydratedSubscription? prof, AppSettings s, string? selected, long reqSeq,
        string? snapStamp = null, long? snapVer = null, long? targetCoreGen = null) {
        var (curSnap, curVer) = _applyTracker.SyncDesired(CaptureCurrentDesiredSnapshot());
        var st = snapStamp ?? CaptureInputSnapshot(prof, s, selected ?? Store.SelectedNode).Fingerprint;
        var ver = snapVer ?? (Eq(st, curSnap.Fingerprint) ? curVer : Math.Max(1L, curVer - 1));
        return TryRecordAppliedState(prof, s, selected, reqSeq, st, ver, completePendingRecovery: false, targetCoreGen);
    }
    internal bool TryRecordApplyFailureForTest(long reqSeq, bool isUnknown, string errorMessage, long expectedCoreGen = 0) =>
        TryRecordApplyFailure(reqSeq, isUnknown, errorMessage, expectedCoreGen);
    private void ClearAppliedState() => _applyTracker.ClearApplied();
    private void MarkSavedPendingStartIfStopped() {
        var desired = CaptureCurrentDesiredSnapshot();
        if (!ActiveOrIntended) {
            PullReflectedTrackerState();
            _applyTracker.MarkSavedPendingStart(desired);
        } else _applyTracker.SyncDesired(desired);
    }
    private void ReconcilePendingRecoveryOnApplySuccess() {
        var proxyOk = !SystemProxy.HasPendingUnrestoredOwnership;
        _recovery.Reconcile(
            RecoveryEntryPoint.RuntimeApplySuccess,
            rec => BuildRecoveryObservation(rec, proxyOk),
            executeRollbackAction: null,
            cleanTempFiles: null,
            pruneOrphans: () => Try(Store.PruneOrphanPayloads),
            log: Log,
            isEn: IsEn,
            externalIssueEn: proxyOk ? null : "Previous system proxy setting could not be restored automatically.",
            externalIssueZh: proxyOk ? null : "上次异常退出残留的系统代理未能自动恢复。");
    }
    private void RefreshRecoverySummarySnapshot(string? externalIssueEn = null, string? externalIssueZh = null) {
        var proxyOk = !SystemProxy.HasPendingUnrestoredOwnership;
        _recovery.RefreshSummary(
            rec => BuildRecoveryObservation(rec, proxyOk),
            IsEn,
            externalIssueEn: externalIssueEn ?? (proxyOk ? null : "Previous system proxy setting could not be restored automatically."),
            externalIssueZh: externalIssueZh ?? (proxyOk ? null : "上次异常退出残留的系统代理未能自动恢复。"));
    }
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

    public async Task PrewarmLiveViewCachesAsync(CancellationToken ct = default) {
        if (!IsCoreRunning || Interlocked.CompareExchange(ref _prewarmInFlight, 1, 0) != 0) return;
        var gen = CurrentCoreGeneration;
        try {
            if (_cachedNodes == null) {
                var fullKey = $"{BaseNodesKey}|{Core.IsRunning}";
                var baseNodes = GetOrBuildBaseNodes();
                if (IsSameRunningGeneration(gen)) {
                    if (baseNodes.Count == 0 && Store.ActiveSubId == null) (_cachedNodes, _cachedNodesKey) = ([], fullKey);
                    else if (Core.IsRunning && Store.GetSubscriptionMetadata(Store.ActiveSubId) is { ProviderCount: > 0 }) {
                        var merged = await CA(TryAsync(() => MergeProviderNodesAsync(baseNodes, false, ct)));
                        if (merged != null && IsSameRunningGeneration(gen)) (_cachedNodes, _cachedNodesKey) = (merged, fullKey);
                    } else (_cachedNodes, _cachedNodesKey) = (baseNodes, fullKey);
                }
            }
            if (IsSameRunningGeneration(gen) && LastDnsSnapshot == null) {
                var dns = await CA(TryAsync(() => Api.GetDnsRecordsAsync(ct)));
                if (dns != null && IsSameRunningGeneration(gen)) LastDnsSnapshot = dns;
            }
        } finally { Volatile.Write(ref _prewarmInFlight, 0); }
    }
    private static async Task<TOut[]> RunBoundedAsync<TIn, TOut>(
        IEnumerable<TIn> items, int max, CancellationToken ct, Func<TIn, Task<TOut>> fn) {
        using var sem = new SemaphoreSlim(max, max);
        return await CA(Task.WhenAll(items.Select(async x => {
            await CA(sem.WaitAsync(ct)); try { return await CA(fn(x)); } finally { sem.Release(); }
        })));
    }
    private async Task CommitMutationAsync(bool restart, CancellationToken ct, bool stopIfNoActive = false) {
        SyncDesiredConfigVersion();
        if (!ActiveOrIntended) { MarkSavedPendingStartIfStopped(); RaiseStateChanged(); return; }
        if (!restart) { RaiseStateChanged(); return; }
        if (stopIfNoActive && GetEffectiveActiveProfile() == null) { await CA(StopCoreAsync(true, ct)); return; }
        var reqSeq = _applyTracker.NextRequestSeq();
        var attempt = new ApplyAttemptRef { TargetCoreGen = CurrentCoreGeneration };
        try {
            await CA(RestartCoreIfRunningInternalAsync(ct, null, reqSeq, attempt));
        } catch (OperationSupersededException) { throw; }
        catch (OperationCanceledException) when (_shuttingDown || ct.IsCancellationRequested) { throw; }
        catch (Exception ex) {
            var isUnknown = ex is RuntimeApplyUnknownException or TimeoutException;
            if (TryRecordApplyFailure(reqSeq, isUnknown, ex.Message, attempt.TargetCoreGen)) {
                Log($"Saved mutation not yet applied to runtime: {Toolbox.RedactForExport(ex.Message)}");
                if (HasText(LastConfigApplyMessage)) RaiseToast(LastConfigApplyMessage, true);
            }
            RaiseStateChanged();
        }
    }
    private async Task<bool> SelectProxySafeAsync(string group, string target, CancellationToken ct, bool swallow = false) {
        try { await CA(Api.SelectProxyAsync(group, target, ct)); _lastProxyStates = null; return true; }
        catch (OperationCanceledException) { throw; } catch when (swallow) { return false; }
    }
    private async Task ToggleSysProxyAsync(bool enable, int port, bool setIntended, CancellationToken ct) {
        if (enable) {
            if (!await CA(SystemProxy.EnableOwnedProxyAsync(port, ct))) return;
            _systemProxyOn = true; if (setIntended) _intendedSysProxy = true;
            SystemProxy.StartGuard(() => (_systemProxyOn && Core.IsRunning, Store.CurrentMixedPort)); return;
        }
        SystemProxy.StopGuard();
        if (_systemProxyOn || setIntended) { await CA(SystemProxy.DisableOwnedProxyAsync()); _systemProxyOn = false; }
        if (setIntended) _intendedSysProxy = false;
    }
    private async Task TeardownStoppedAsync(bool resetConns, bool keepSysProxy = false) {
        (_runningTopology, _initReachDone) = (null, false); StopRuntimeLoops(); Api.ClearDelayCaches();
        Api.ResetSessionTraffic();
        if (resetConns) _activeSweepNodes = null;
        if (!keepSysProxy) await CA(ToggleSysProxyAsync(false, 0, false, default));
        if (resetConns) Connections.ResetSession(); else Connections.Invalidate(); Try(() => Volatile.Read(ref _smart)?.Flush());
    }
    private async Task<bool> PatchLiveOrRestartAsync(
        bool canPatch, bool changed, Func<Task> patch, long expectedCoreGen,
        Func<ConfigInputSnapshot, ConfigInputSnapshot> mutateApplied, CancellationToken ct) {
        var hot = false;
        if (canPatch) {
            try { await CA(patch()); hot = true; ConfirmLivePatch(expectedCoreGen, mutateApplied); }
            catch (OperationCanceledException) { throw; }
            catch when (changed) { await CA(RestartCoreIfRunningAsync(ct)); return false; } catch { }
        } else if (!ActiveOrIntended) MarkSavedPendingStartIfStopped();
        RaiseStateChanged(); return hot;
    }
    private async Task RunRoutingOrRestartAsync(
        Func<CancellationToken, Task<bool>> work, CancellationToken ct, bool raiseAfter = false) {
        if (!await CA(Operations.RunLatestAsync(RoutingSelectionLane, work, ct))) return;
        await CA(RestartCoreIfRunningAsync(ct)); if (raiseAfter) RaiseStateChanged();
    }
    private Task<SmartProbeSample[]> ProbeDualBatchAsync(
        IEnumerable<string> names, string url, int conc, Action<string, int?>? onTested, CancellationToken ct) =>
        RunBoundedAsync(names, conc, ct, async name => {
            var (p, s) = await CA(Api.TestNodeDelayDualAsync(name, url, true, ct));
            onTested?.Invoke(name, p ?? s); return new SmartProbeSample(name, p, s, true);
        });
    private async Task<List<ProxyNode>> MergeProviderNodesAsync(
        IReadOnlyList<ProxyNode> baseNodes, bool routableOnly, CancellationToken ct) {
        var list = new List<ProxyNode>(baseNodes);
        await CA(TryAsync(async () => {
            var seen = list.Select(static n => n.Name).ToHashSet(ScOrd);
            foreach (var pn in await CA(Api.GetProviderNodesAsync(ct)))
                if (seen.Add(pn.Name) && (!routableOnly || IsTransitRoutable(pn))) list.Add(pn);
        })); return list;
    }
    private (long CustomNodesVersion, List<CustomNodeRecord> EnabledCustom) CaptureEnabledCustomNodesSnapshot() {
        for (var i = 0; i < 3; i++) {
            var v1 = Store.CustomNodesVersion;
            var enabled = Store.ListCustomNodes().Where(static c => c.Enabled).ToList();
            if (Store.CustomNodesVersion == v1) return (v1, enabled);
        }
        return (Store.CustomNodesVersion, Store.ListCustomNodes().Where(static c => c.Enabled).ToList());
    }
    private (long LocalRulesRevision, List<LocalRuleRecord> LocalRules) CaptureLocalRulesSnapshot() {
        for (var i = 0; i < 3; i++) {
            var r1 = Store.LocalRulesRevision;
            var rules = Store.ListLocalRules();
            if (Store.LocalRulesRevision == r1) return (r1, rules);
        }
        return (Store.LocalRulesRevision, Store.ListLocalRules());
    }
    internal async Task<(HydratedSubscription Prof, BuiltCoreConfig Built, ConfigInputSnapshot InputSnapshot)>
        BuildPreparedCandidateConfigAsync(
            HydratedSubscription? candidateActiveSub, AppSettings? candidateSettings = null,
            string? candidateSelectedNode = null, ManagedNodeOverride? candidatePinOverride = null,
            bool useExplicitPin = false, bool validateWithCore = false, bool isPreCommitCandidate = false,
            CancellationToken ct = default) {
        var (customNodesVer, enabledCustom) = CaptureEnabledCustomNodesSnapshot();
        var prof = BuildEffectiveProfile(candidateActiveSub, enabledCustom)
            ?? throw new InvalidOperationException(Msg(
                "Please import a subscription profile or add a custom node first.", "请先导入订阅配置或添加自定义节点。"));
        ct.ThrowIfCancellationRequested();
        var miss = ProxyProviderValidator.FindUnavailableProviderFiles(prof.ClashProxyProviders, Core.CoreDataDirectory);
        if (miss.Count > 0)
            throw new FileNotFoundException($"Profile references missing local proxy-provider file(s): {string.Join(", ", miss)}");
        var s = (candidateSettings ?? Cfg).Clone();
        var sel = candidateSelectedNode ?? Store.SelectedNode ?? GAuto;
        var pin = useExplicitPin ? candidatePinOverride?.Clone() : Store.GetNodeOverride();
        var (localRulesRev, localRules) = CaptureLocalRulesSnapshot();
        var hydratedRuleSets = Store.GetAllHydratedCustomRuleSets(true);
        List<EnabledRuleSetStamp> enabledCrsStamps = [];
        foreach (var crs in hydratedRuleSets)
            if (crs.Enabled) enabledCrsStamps.Add(new(crs.Id, crs.ObjectGeneration, crs.ContentRevision, crs.Target));
        var built = BuildConfigCore(prof, s, sel, localRules, hydratedRuleSets);
        var rawSnap = ConfigInputSnapshot.Create(
            prof.Id, prof.ConfigHash, prof.ObjectGeneration, prof.ContentRevision,
            prof.FallbackNodes, customNodesVer, localRulesRev, enabledCrsStamps, s, sel, pin);
        var currentDesired = CaptureCurrentDesiredSnapshot();
        ConfigInputSnapshot inputSnap;
        if (isPreCommitCandidate) {
            var (_, baseVer) = _applyTracker.SyncDesired(currentDesired);
            inputSnap = rawSnap with { SourceDesiredVersion = baseVer };
        } else if (Eq(rawSnap.Fingerprint, currentDesired.Fingerprint)) {
            (inputSnap, _) = _applyTracker.SyncDesired(rawSnap);
        } else {
            var (_, latestVer) = _applyTracker.SyncDesired(currentDesired);
            inputSnap = rawSnap with { SourceDesiredVersion = latestVer > 1 ? latestVer - 1 : 0 };
        }
        ct.ThrowIfCancellationRequested();
        if (validateWithCore && Core.ResolveBinaryPath() != null) {
            var (ok, output) = await CA(Core.ValidateConfigYamlAsync(built.Yaml, ct));
            if (!ok) throw new InvalidDataException(HasText(output)
                ? $"Core configuration validation failed: {output}"
                : "Core configuration validation failed.");
        }
        return (prof, built, inputSnap);
    }
    internal async Task<(HydratedSubscription Prof, BuiltCoreConfig Built)> BuildValidatedCandidateConfigAsync(
        HydratedSubscription? candidateActiveSub, AppSettings? candidateSettings = null,
        string? candidateSelectedNode = null, bool validateWithCore = false, CancellationToken ct = default) {
        var (prof, built, _) = await CA(BuildPreparedCandidateConfigAsync(
            candidateActiveSub, candidateSettings, candidateSelectedNode,
            validateWithCore: validateWithCore, isPreCommitCandidate: true, ct: ct));
        return (prof, built);
    }
    private Task<(HydratedSubscription Prof, BuiltCoreConfig Built, ConfigInputSnapshot InputSnapshot)>
        BuildPreparedConfigAsync(CancellationToken ct) =>
        BuildPreparedCandidateConfigAsync(Store.GetSubscription(Store.ActiveSubId), ct: ct);

    public (int Reachable, int Total, bool Ready) GetAvailableNodesSummary(IReadOnlyList<ProxyNode> allNodes, bool running) {
        var total = allNodes.Count; if (!running || total == 0) return (0, total, false);
        int routable = 0, probed = 0, reachable = 0;
        foreach (var n in allNodes) {
            var has = Api.TryGetSessionDelay(n.Name, out var d); if (has && d is > 0) reachable++;
            if (IsRoutable(n)) { routable++; if (has) probed++; }
        }
        return (reachable, total, _initReachDone || (routable > 0 && probed >= routable));
    }

    private void CleanStagedTempFiles() {
        static bool IsTransientTemp(string name) =>
            name.Contains(".tmp-", IC) || name.Contains(".part-", IC) || name.Contains(".check-", IC);
        foreach (var dir in (ReadOnlySpan<string>)[Store.RootDirectory, Store.ProfilesDirectory,
            Store.RemoteRulesDirectory, Core.CoreDataDirectory, Core.FletchDirectory]) {
            if (!Directory.Exists(dir)) continue;
            Try(() => {
                foreach (var p in Directory.EnumerateFiles(dir))
                    if (IsTransientTemp(Path.GetFileName(p))) Fu.TryDelete(p);
            });
        }
        var fgdStage = Path.Combine(Core.CoreDataDirectory, "fletch.fgd.stage");
        if (File.Exists(fgdStage) && Fu.IsValidFletchGeoFile(Core.FletchGeoDataPath)) Fu.TryDelete(fgdStage);
    }
    private ResourceReadState ObserveProfileReadState(string? subId, out string? configHash) {
        configHash = null;
        if (Blank(subId)) return ResourceReadState.NotApplicable;
        if (Store.GetSubscriptionMetadata(subId) is not { } meta) return ResourceReadState.Missing;
        configHash = meta.ConfigHash;
        HydratedSubscription? sub;
        try { sub = Store.GetSubscription(subId); } catch { return ResourceReadState.ReadError; }
        if (sub == null) return ResourceReadState.Missing;
        var ok = (meta.NodeCount == 0 && meta.ProviderCount == 0)
            || sub.Nodes.Count > 0 || sub.ClashProxyProviders.Count > 0;
        return ok ? ResourceReadState.Readable : ResourceReadState.ReadError;
    }
    private static bool TryParseTunJournalValue(string? raw, out bool tun) => RecoveryEvaluator.TryParseTunValue(raw, out tun);
    private RecoveryObservation BuildRecoveryObservation(PendingTransactionRecord rec, bool proxyOk) {
        var op = (rec.OperationType ?? "").Trim();
        var activeId = Store.ActiveSubId;
        var activeRead = ObserveProfileReadState(activeId, out var activeHash);
        ResourceReadState targetRead = ResourceReadState.NotApplicable, prevRead = ResourceReadState.NotApplicable;
        string? targetHash = null, prevHash = null;
        if (EqIc(op, "SaveRawSubscription") && HasText(rec.ResourceId)) {
            targetRead = Eq(rec.ResourceId, activeId) ? activeRead : ObserveProfileReadState(rec.ResourceId, out targetHash);
            if (Eq(rec.ResourceId, activeId)) targetHash = activeHash;
            if (History.Load(rec.ResourceId) is { } hist) {
                var hOk = (hist.NodeCount == 0 && hist.ProviderCount == 0)
                    || hist.Nodes.Count > 0 || hist.ClashProxyProviders.Count > 0;
                prevRead = hOk ? ResourceReadState.Readable : ResourceReadState.ReadError;
                prevHash = HasText(hist.ConfigHash) ? hist.ConfigHash : Fingerprints.ConfigFingerprint(hist);
            } else prevRead = ResourceReadState.Missing;
        } else if (EqIc(op, "ActivateProfile") || EqIc(op, "RestoreBackup")) {
            if (HasText(rec.PreviousValue)) {
                prevRead = Eq(rec.PreviousValue, activeId) ? activeRead : ObserveProfileReadState(rec.PreviousValue, out prevHash);
                if (Eq(rec.PreviousValue, activeId)) prevHash = activeHash;
            }
            if (HasText(rec.TargetValue)) {
                targetRead = Eq(rec.TargetValue, activeId) ? activeRead : ObserveProfileReadState(rec.TargetValue, out targetHash);
                if (Eq(rec.TargetValue, activeId)) targetHash = activeHash;
            }
        }
        var allProtected = true; string? missingProtected = null;
        if (rec.ProtectedFiles is { Count: > 0 }) {
            foreach (var f in rec.ProtectedFiles) {
                if (Blank(f)) continue;
                var found = File.Exists(Path.Combine(Store.ProfilesDirectory, f))
                    || File.Exists(Path.Combine(Store.RemoteRulesDirectory, f))
                    || File.Exists(Path.Combine(Core.CoreDataDirectory, f))
                    || File.Exists(Path.Combine(Core.FletchDirectory, f))
                    || File.Exists(Path.Combine(Store.RootDirectory, f));
                if (!found) { allProtected = false; missingProtected = f; break; }
            }
        }
        bool coreBinOk = false, prevCoreOk = false, geoOk = false, prevGeoOk = false;
        string? coreBinVer = null, coreBinSha = null, geoSha = null;
        if (EqIc(op, "UpdateCoreBinary")) {
            var bp = Core.ResolveBinaryPath();
            coreBinOk = bp is { Length: > 0 } && Fu.IsValidPeExecutable(bp, 512 * 1024);
            if (coreBinOk && bp != null) {
                coreBinVer = Core.GetCachedVersion()
                    ?? (File.Exists(Core.FletchVersionMarkerPath)
                        ? Try(() => File.ReadAllText(Core.FletchVersionMarkerPath).Trim()) : null);
                coreBinSha = Try(() => Fu.Sha256File(bp));
            }
            prevCoreOk = File.Exists(Core.FletchPreviousBinaryPath)
                && Fu.IsValidPeExecutable(Core.FletchPreviousBinaryPath, 512 * 1024);
        } else if (EqIc(op, "UpdateGeoData")) {
            geoOk = Fu.IsValidFletchGeoFile(Core.FletchGeoDataPath);
            if (geoOk) geoSha = Try(() => Fu.Sha256File(Core.FletchGeoDataPath));
            prevGeoOk = File.Exists(Core.FletchPreviousGeoDataPath)
                && Fu.IsValidFletchGeoFile(Core.FletchPreviousGeoDataPath);
        }
        bool? appliedTun = !IsCoreRunning ? null : _applyTracker.AppliedEnableTun ?? _runningTopology?.Tun;
        return new(
            ActiveInFlightTransactionIds: _recovery.SnapshotInFlight(),
            CurrentActiveSubId: activeId,
            ActiveProfileReadState: activeRead,
            CurrentActiveConfigHash: activeHash,
            TargetProfileReadState: targetRead,
            TargetProfileConfigHash: targetHash,
            PreviousProfileReadState: prevRead,
            PreviousProfileConfigHash: prevHash,
            AllProtectedFilesPresent: allProtected,
            MissingProtectedFile: missingProtected,
            CurrentEnableTun: Cfg.EnableTun,
            SystemProxyOn: _systemProxyOn,
            SystemProxyHealedOk: proxyOk,
            HasUnrestoredSystemProxyOwnership: SystemProxy.HasPendingUnrestoredOwnership,
            CoreBinaryValid: coreBinOk,
            CoreBinaryVersion: coreBinVer,
            CoreBinarySha256: coreBinSha,
            PreviousCoreBinaryAvailable: prevCoreOk,
            GeoDataValid: geoOk,
            GeoDataSha256: geoSha,
            PreviousGeoDataAvailable: prevGeoOk,
            IsCoreRunning: IsCoreRunning,
            AppliedProfileId: AppliedProfileId,
            AppliedConfigHash: AppliedConfigHash,
            AppliedEnableTun: appliedTun,
            LastRunning: Store.LastRunning,
            HasEffectiveProfile: GetEffectiveActiveProfileId() != null);
    }
    private void ExecuteStartupRollbackAction(PendingTransactionRecord rec, StartupRecoveryDecision decision) {
        if (EqIc(rec.OperationType, "ActivateProfile")) {
            var rbId = decision.RollbackTargetProfileId;
            if (HasText(rbId) && Store.GetSubscriptionMetadata(rbId) != null)
                Store.CommitProfileActivation(rbId, clearIncompatibleOverride: false);
        } else if (EqIc(rec.OperationType, "SwitchTunMode")) {
            if (TryParseTunJournalValue(rec.PreviousValue, out var prevTun) && Cfg.EnableTun != prevTun)
                SetCfg(s => s.EnableTun = prevTun);
        } else if (EqIc(rec.OperationType, "SaveRawSubscription")
            && HasText(rec.ResourceId) && History.Load(rec.ResourceId) is { } hist) {
            var expPrev = HasText(rec.PreviousRevision) ? rec.PreviousRevision : rec.PreviousValue;
            var histHash = HasText(hist.ConfigHash) ? hist.ConfigHash : Fingerprints.ConfigFingerprint(hist);
            if (Blank(expPrev) || Eq(histHash, expPrev))
                Store.TryRestoreSubscriptionContent(rec.ResourceId, hist, out _, out _, replaceUserInfo: false);
        }
    }
    internal async Task ReconcileStartupConsistencyAsync() {
        var txId = BeginTxLog("StartupReconcile"); var sw = Stopwatch.StartNew();
        var prevRt = RuntimeState;
        RuntimeState = CoreRuntimeState.Recovering;
        var proxyOk = await CA(SystemProxy.TryHealStaleProxyOnBootAsync());
        string? proxyErrEn = null, proxyErrZh = null;
        if (!proxyOk || SystemProxy.HasPendingUnrestoredOwnership) {
            proxyErrEn = "Previous system proxy setting could not be restored automatically.";
            proxyErrZh = "上次异常退出残留的系统代理未能自动恢复。";
            Log($"Startup recovery warning: {Msg(proxyErrEn, proxyErrZh)}");
        }
        if (Core.RestorePreviousCoreBinaryIfBroken())
            Log("Startup recovery restored previous valid Fletch core binary.");
        if (Core.RestorePreviousGeoDataIfBroken())
            Log("Startup recovery restored previous valid Fletch GeoData (fletch.fgd).");
        var summary = _recovery.Reconcile(
            RecoveryEntryPoint.Startup,
            rec => BuildRecoveryObservation(rec, proxyOk),
            ExecuteStartupRollbackAction,
            CleanStagedTempFiles,
            () => Try(Store.PruneOrphanPayloads),
            Log,
            IsEn,
            proxyErrEn,
            proxyErrZh);
        RuntimeState = IsCoreRunning ? (prevRt == CoreRuntimeState.Recovering ? CoreRuntimeState.Running : prevRt) : CoreRuntimeState.Stopped;
        if (summary.State != RecoveryHealthState.Healthy) {
            EndTxLog(txId, "StartupReconcile", OperationResultStatus.FailedWithRecoveryRequired, sw.ElapsedMilliseconds, LastConsistencyMessage);
        } else {
            if (!IsCoreRunning) _applyTracker.SetState(RuntimeConsistencyState.Synced, null);
            EndTxLog(txId, "StartupReconcile", OperationResultStatus.Succeeded, sw.ElapsedMilliseconds);
        }
    }
    public Task<RecoveryStateSnapshot> ReconcilePendingRecoveryAsync(CancellationToken ct = default) =>
        _shuttingDown ? Task.FromResult(RecoverySummary) : RunLifecycleAsync(async opCt => {
            opCt.ThrowIfCancellationRequested();
            var proxyOk = !SystemProxy.HasPendingUnrestoredOwnership
                || await CA(SystemProxy.TryHealStaleProxyOnBootAsync());
            if (!IsCoreRunning) {
                if (Core.RestorePreviousCoreBinaryIfBroken())
                    Log("Manual recovery restored previous valid Fletch core binary.");
                if (Core.RestorePreviousGeoDataIfBroken())
                    Log("Manual recovery restored previous valid Fletch GeoData (fletch.fgd).");
            }
            var summary = _recovery.Reconcile(
                RecoveryEntryPoint.ManualRetry,
                rec => BuildRecoveryObservation(rec, proxyOk),
                ExecuteStartupRollbackAction,
                CleanStagedTempFiles,
                () => Try(Store.PruneOrphanPayloads),
                Log,
                IsEn,
                (!proxyOk || SystemProxy.HasPendingUnrestoredOwnership)
                    ? "Previous system proxy setting could not be restored automatically." : null,
                (!proxyOk || SystemProxy.HasPendingUnrestoredOwnership)
                    ? "上次异常退出残留的系统代理未能自动恢复。" : null);
            PullReflectedTrackerState();
            if (summary.State == RecoveryHealthState.Healthy && !IsCoreRunning
                && _applyTracker.State == RuntimeConsistencyState.RecoveryRequired)
                _applyTracker.SetState(RuntimeConsistencyState.Synced, null);
            RaiseStateChanged();
            return summary;
        }, ct);
    public async Task<RecoveryStateSnapshot> RetryPendingRecoveryTransactionAsync(
        string? transactionId = null, CancellationToken ct = default) {
        if (_shuttingDown) return RecoverySummary;
        if (!Transactions.TryListPending(out var pending, out _))
            return await CA(ReconcilePendingRecoveryAsync(ct));
        var inFlight = _recovery.SnapshotInFlight();
        PendingTransactionRecord? target = null;
        if (HasText(transactionId)) {
            target = pending.FirstOrDefault(r => Eq(r.TransactionId, transactionId) && !inFlight.Contains(r.TransactionId));
        } else {
            var proxyOk = !SystemProxy.HasPendingUnrestoredOwnership;
            foreach (var rec in pending) {
                if (inFlight.Contains(rec.TransactionId)) continue;
                var dec = RecoveryEvaluator.Evaluate(rec, BuildRecoveryObservation(rec, proxyOk), RecoveryEntryPoint.ManualRetry);
                if (dec.CanRetry) { target = rec; break; }
                target ??= rec;
            }
        }
        if (target == null) return await CA(ReconcilePendingRecoveryAsync(ct));
        var op = (target.OperationType ?? "").Trim();
        if (EqIc(op, "UpdateGeoData")) {
            await CA(UpdateGeoDataSafelyAsync(null, ct));
        } else if (EqIc(op, "UpdateCoreBinary")) {
            await CA(UpdateFletchCoreSafelyAsync(null, ct));
        } else if (EqIc(op, "SwitchTunMode")) {
            if (TryParseTunJournalValue(target.TargetValue, out var targetTun)) {
                if (Cfg.EnableTun != targetTun) await CA(SetTunModeAsync(targetTun, ct));
                else await CA(RetryApplyPendingConfigAsync(ct));
            }
        } else if (EqIc(op, "ActivateProfile")) {
            if (HasText(target.TargetValue) && Store.GetSubscriptionMetadata(target.TargetValue) != null) {
                if (!Eq(Store.ActiveSubId, target.TargetValue)) await CA(ActivateSubscriptionAsync(target.TargetValue, ct));
                else await CA(RetryApplyPendingConfigAsync(ct));
            }
        } else if (EqIc(op, "SaveRawSubscription")) {
            var expHash = HasText(target.TargetRevision) ? target.TargetRevision : target.TargetValue;
            if (HasText(target.ResourceId) && Eq(Store.ActiveSubId, target.ResourceId)
                && HasText(expHash) && Eq(Store.GetSubscriptionMetadata(target.ResourceId)?.ConfigHash, expHash))
                await CA(RetryApplyPendingConfigAsync(ct));
        } else if (EqIc(op, "RestoreBackup")) {
            var obs = BuildRecoveryObservation(target, !SystemProxy.HasPendingUnrestoredOwnership);
            var idOk = Blank(target.TargetValue)
                ? !target.RequiresActiveProfile && Blank(obs.CurrentActiveSubId)
                : Eq(obs.CurrentActiveSubId, target.TargetValue);
            var hashOk = Blank(target.TargetValue) || Blank(target.TargetRevision)
                || Eq(obs.CurrentActiveConfigHash, target.TargetRevision);
            if (obs.AllProtectedFilesPresent && idOk && hashOk)
                await CA(RetryApplyPendingConfigAsync(ct));
        }
        return await CA(ReconcilePendingRecoveryAsync(ct));
    }

    public async Task InitializeOnStartupAsync() {
        WriteSessionMarker(); var s = Cfg; Api.Configure(s.ClashApiPort, Core.ClashApiSecret);
        await CA(ReconcileStartupConsistencyAsync());
        if (!IsCustomDataDirectory) _ = AutoLaunchService.ReconcileOnBootAsync(s.AutoLaunch, s.SilentStart, false);
        _ = Task.Run(() => TryAsync(async () => {
            Try(Store.PruneOrphanPayloads); Try(History.Prune); await Core.GetCoreVersionAsync(); RaiseStateChanged();
        }));
        if (Store.GetPendingUwpSids() is { } pendingUwp && AdminService.IsAdministrator()) {
            try { await CA(Uwp.ApplyExemptionsAsync(pendingUwp)); RaiseToast(Msg("UWP loopback exemptions applied", "UWP 回环豁免已应用"), false); }
            catch (Exception ex) {
                Log($"Failed to apply pending UWP exemptions: {ex.Message}");
                RaiseToast(Msg($"Failed to apply UWP loopback exemptions: {ex.Message}", $"应用 UWP 回环豁免失败：{ex.Message}"), true);
            } finally { Store.SetPendingUwpSids(null); }
        }
        StartBackgroundSchedulers(); if (!Store.LastRunning || Core.ResolveBinaryPath() == null) return;
        if (s.EnableTun && !AdminService.IsAdministrator() && !Core.CanStartTunWithoutElevation())
            Log("Skipped auto-resume: click Start Core to authorize Dart TUN without restarting.");
        else try { await CA(StartCoreAsync()); } catch (Exception ex) { Log($"Auto-resume failed: {ex.Message}"); }
    }

    private CoreRuntimeStatus BuildRuntimeStatusSnapshot(
        bool running, AppSettings s, string? bin, string? ver, bool hasFletch,
        string? geoBk, int fgdGs, int fgdGi, string sel, string? resolved,
        string? autoNow, string? smartNow, string? fbNow,
        ConfigApplyStatusSnapshot applySnap, RecoveryStateSnapshot rec,
        long coreGen, CoreRuntimeState rtState, string? activeProfileId, ManagedNodeOverride? nodeOverride) {
        var recMsg = rec.State == RecoveryHealthState.Healthy ? null : (IsEn ? rec.MessageEn : rec.MessageZh);
        var combinedState = rec.State switch {
            RecoveryHealthState.RecoveryRequired => RuntimeConsistencyState.RecoveryRequired,
            RecoveryHealthState.Unknown => RuntimeConsistencyState.Unknown,
            _ => applySnap.State
        };
        var combinedMsg = rec.State != RecoveryHealthState.Healthy
            ? (IsEn ? (rec.MessageEn ?? rec.MessageZh ?? applySnap.Message) : (rec.MessageZh ?? rec.MessageEn ?? applySnap.Message))
            : applySnap.Message;
        return new() {
            Running = running, SystemProxyOn = _systemProxyOn, TunOn = running && s.EnableTun, CoreInstalled = hasFletch,
            CoreVersion = ver, CoreBinaryPath = bin, KernelSmart = hasFletch, KernelSmartMode = hasFletch, GeodataBackend = geoBk,
            FgdGeositeCategories = fgdGs, FgdGeoipCategories = fgdGi, ClashMode = s.ClashMode, Selected = sel, ResolvedNode = resolved,
            AutoNow = autoNow, SmartNow = smartNow, FallbackNow = fbNow, NodeOverride = nodeOverride,
            ActiveProfileId = activeProfileId,
            RuntimeState = FormatRuntimeState(rtState),
            ConsistencyState = FormatConsistencyState(combinedState),
            CoreGeneration = coreGen,
            AppliedProfileId = applySnap.AppliedProfileId,
            AppliedConfigHash = applySnap.AppliedConfigHash,
            AppliedClashMode = applySnap.AppliedClashMode,
            AppliedSelectedNode = applySnap.AppliedSelectedNode,
            ConsistencyMessage = combinedMsg,
            DesiredConfigVersion = applySnap.DesiredVersion,
            AppliedConfigVersion = applySnap.AppliedVersion,
            HasUnappliedChanges = applySnap.HasUnappliedChanges,
            ConfigApplyState = FormatConsistencyState(applySnap.State),
            ConfigApplyMessage = applySnap.Message,
            RecoveryState = FormatRecoveryHealthState(rec.State),
            PendingRecoveryCount = rec.PendingCount,
            RecoveryMessage = recMsg,
            PendingRecoveryItems = [.. rec.Items.Select(static i => new PendingRecoveryItem {
                TransactionId = i.TransactionId, OperationType = i.OperationType, Phase = i.Phase,
                ResourceId = i.ResourceId, Reason = i.Reason, CanRetry = i.CanRetry
            })]
        };
    }

    public CoreRuntimeStatus CaptureRuntimeStatusSnapshotSync() {
        PullReflectedTrackerState();
        var desired = CaptureCurrentDesiredSnapshot();
        var running = Core.IsRunning;
        var applySnap = _applyTracker.CaptureSnapshot(desired, IsCoreRunning);
        var rec = _recovery.CurrentSummary;
        var coreGen = CurrentCoreGeneration;
        var rtState = RuntimeState;
        var bin = Core.ResolveBinaryPath();
        var ver = bin != null ? Core.GetCachedVersion() : null;
        var prev = running ? LastRuntimeStatus : null;
        return BuildRuntimeStatusSnapshot(
            running, desired.SettingsSnapshot, bin, ver, bin != null,
            prev?.GeodataBackend, prev?.FgdGeositeCategories ?? 0, prev?.FgdGeoipCategories ?? 0,
            prev?.Selected ?? desired.SelectedNode, prev?.ResolvedNode,
            prev?.AutoNow, prev?.SmartNow, prev?.FallbackNow,
            applySnap, rec, coreGen, rtState, desired.EffectiveProfileId, desired.NodeOverride);
    }

    public async Task<CoreRuntimeStatus> GetRuntimeStatusAsync(bool queryAllGroups = false, CancellationToken ct = default) {
        var (bin, running) = (Core.ResolveBinaryPath(), Core.IsRunning);
        var (ver, hasFletch) = (bin != null ? Core.GetCachedVersion() : null, bin != null);
        string? resolved = null, autoNow = null, smartNow = null, fbNow = null, geoBk = null;
        int fgdGs = 0, fgdGi = 0; var sel = Store.SelectedNode ?? GAuto;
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
                    if (sel == GAuto) autoNow = resolved; else if (sel == GSmart) smartNow = resolved;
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
        PullReflectedTrackerState();
        var desired = CaptureCurrentDesiredSnapshot();
        var applySnap = _applyTracker.CaptureSnapshot(desired, IsCoreRunning);
        var rec = _recovery.CurrentSummary;
        return LastRuntimeStatus = BuildRuntimeStatusSnapshot(
            running, desired.SettingsSnapshot, bin, ver, hasFletch,
            geoBk, fgdGs, fgdGi, running ? sel : desired.SelectedNode, resolved,
            autoNow, smartNow, fbNow, applySnap, rec,
            CurrentCoreGeneration, RuntimeState, desired.EffectiveProfileId, desired.NodeOverride);
    }

    public Task StartCoreAsync(CancellationToken ct = default) => RunLifecycleAsync(opCt => StartCoreUnlockedAsync(opCt), ct);
    private async Task StartCoreUnlockedAsync(
        CancellationToken ct, bool? preserveSysProxy = null, long? reqSeq = null, ApplyAttemptRef? attemptRef = null) {
        if (_shuttingDown) return; ct.ThrowIfCancellationRequested();
        var (prof, built, inputSnap) = await CA(BuildPreparedConfigAsync(ct));
        await CA(StartCandidateCoreUnlockedAsync(
            prof, inputSnap.SettingsSnapshot, built, inputSnap, ct, preserveSysProxy,
            reqSeq: reqSeq, attemptRef: attemptRef));
    }
    private async Task<ConfigApplyTicket?> StartCandidateCoreUnlockedAsync(
        HydratedSubscription prof, AppSettings s, BuiltCoreConfig built, ConfigInputSnapshot inputSnap, CancellationToken ct,
        bool? preserveSysProxy = null, ManagedNodeOverride? candidatePinOverride = null, bool useExplicitPin = false,
        long? reqSeq = null, bool completePendingRecovery = true, bool confirmApplied = true,
        ApplyAttemptRef? attemptRef = null) {
        if (_shuttingDown) return null; ct.ThrowIfCancellationRequested();
        PullReflectedTrackerState();
        var (prevIntended, prevConsistency) = (_coreIntended, _applyTracker.State);
        _coreIntended = true;
        if (RuntimeState is not (CoreRuntimeState.Restarting or CoreRuntimeState.Recovering))
            RuntimeState = CoreRuntimeState.Starting;
        _applyTracker.MarkApplying();
        void RestorePendingConsistency() => _applyTracker.RestoreFromApplying(prevConsistency);
        try {
            Api.Configure(s.ClashApiPort, Core.ClashApiSecret); Api.ClearDelayCaches(); Connections.Invalidate();
            var startGen = Interlocked.Increment(ref _coreGen);
            if (attemptRef != null) attemptRef.TargetCoreGen = startGen;
            await CA(Core.StartAsync(built.Yaml, s.MixedPort, s.ClashApiPort, s.EnableTun, Api, ct));
            (_runningTopology, _fallbackDirty) = (CaptureTopo(s), false);
            await CA(ApplyInitialPolicyGroupSelectionsAsync(prof, s, built, ct));
            await CA(ApplyRunningProfileContextAsync(prof, s, ct, candidatePinOverride, useExplicitPin));
            if (_shuttingDown || ct.IsCancellationRequested) {
                await CA(Core.StopAsync());
                if (_systemProxyOn) await CA(ToggleSysProxyAsync(false, 0, false, default));
                (_runningTopology, _coreIntended) = (null, !_shuttingDown && prevIntended);
                RuntimeState = CoreRuntimeState.Stopped; ClearAppliedState(); RestorePendingConsistency();
                ct.ThrowIfCancellationRequested(); return null;
            }
            if (!Store.LastRunning) Store.LastRunning = true;
            var wantSys = _intendedSysProxy = !s.EnableTun && (preserveSysProxy ?? s.AutoSetSystemProxy);
            if (wantSys || _systemProxyOn) await CA(ToggleSysProxyAsync(wantSys, s.MixedPort, false, ct));
            if (s.EnableTun) TunAdapterService.FlushDnsAndNotifyBrowsers(true);
            RuntimeState = CoreRuntimeState.Running;
            var ticket = _applyTracker.CreateTicket(inputSnap, prof, startGen, reqSeq);
            if (confirmApplied) await CA(ConfirmAppliedTicketAsync(ticket, completePendingRecovery, ct));
            TrimIfDeepSleep(false); StartRuntimeLoops(); RaiseStateChanged();
            return ticket;
        } catch {
            if (!Core.IsRunning) {
                _coreIntended = prevIntended;
                RuntimeState = CoreRuntimeState.Stopped; ClearAppliedState();
                if (_systemProxyOn) await CA(TryAsync(() => ToggleSysProxyAsync(false, 0, false, default)));
            }
            RestorePendingConsistency();
            throw;
        }
    }
    private ActiveSweepNodesSnapshot BuildMinimalSweepSnapshot(HydratedSubscription prof, List<ProxyNode> compat) => new(prof.Id,
        [.. SelectRoutable(compat).Select(static n => new ProxyNode { Name = n.Name, Type = n.Type, Server = n.Server,
            Port = n.Port, ProviderName = n.ProviderName })], prof.ClashProxyProviders.Count > 0);
    private async Task ApplyRunningProfileContextAsync(
        HydratedSubscription prof, AppSettings s, CancellationToken ct,
        ManagedNodeOverride? pinOverride = null, bool useExplicitPin = false) {
        Smart.SetMode(s.SmartMode); var active = prof.Nodes.Where(IsCompat).ToList();
        Smart.ActivateContext(prof.Id, s.TestUrl, active);
        var snap = _activeSweepNodes = BuildMinimalSweepSnapshot(prof, active); var min = snap.RoutableNodes;
        var pin = useExplicitPin ? pinOverride : Store.GetNodeOverride();
        if (pin != null && !Eq(pin.ProfileId, prof.Id)) pin = null;
        if (min.Count > 1) {
            var rNames = min.Select(static n => n.Name).ToList();
            if (pin?.Group != GAuto && Smart.ChooseBestNode(rNames, null) is { Length: > 0 } wAuto && !Eq(wAuto, rNames[0]))
                await CA(SelectProxySafeAsync(GAuto, wAuto, ct, true));
            var sNames = NodeRegionDetector.FilterSmartRegionMembers(min, rNames, s.SmartRegions);
            if (pin?.Group != GSmart && sNames.Count > 1 && Smart.ChooseBestNode(sNames, null) is { Length: > 0 } wSmart && !Eq(wSmart, sNames[0]))
                await CA(SelectProxySafeAsync(GSmart, wSmart, ct, true));
        }
        if (pin != null) await CA(SelectProxySafeAsync(pin.Group, pin.Name, ct, true));
    }
    private static List<string> BuildVerificationProbeNames(HydratedSubscription prof) {
        List<string> names = [GProxy];
        foreach (var n in prof.Nodes) {
            if (n != null && IsCompat(n) && HasText(n.Name) && !Ccb.ReservedNodeNamesIgnoreCase.Contains(n.Name)
                && !names.Contains(n.Name, ScOrd)) {
                names.Add(n.Name);
                if (names.Count >= 4) break;
            }
        }
        return names;
    }
    internal async Task<bool> TryHotReloadCandidateUnlockedAsync(
        HydratedSubscription prof, AppSettings s, BuiltCoreConfig built, CancellationToken ct,
        bool closeConns = false, ManagedNodeOverride? candidatePinOverride = null, bool useExplicitPin = false,
        long? reqSeq = null, bool completePendingRecovery = true) =>
        (await CA(TryHotReloadCandidateCoreUnlockedAsync(
            prof, s, built, null, ct, closeConns, candidatePinOverride, useExplicitPin, reqSeq,
            completePendingRecovery, confirmApplied: true, attemptRef: null))).Reloaded;
    private async Task<(bool Reloaded, ConfigApplyTicket? Ticket)> TryHotReloadCandidateCoreUnlockedAsync(
        HydratedSubscription prof, AppSettings s, BuiltCoreConfig built, ConfigInputSnapshot? inputSnap, CancellationToken ct,
        bool closeConns = false, ManagedNodeOverride? candidatePinOverride = null, bool useExplicitPin = false,
        long? reqSeq = null, bool completePendingRecovery = true, bool confirmApplied = true,
        ApplyAttemptRef? attemptRef = null) {
        _lastHotReloadOutcomeUnknown = false;
        if (_shuttingDown || !IsCoreRunning || _runningTopology == null) return (false, null);
        if (_runningTopology != CaptureTopo(s)) return (false, null);
        if (Core.IsRunningViaHelper && prof.ClashProxyProviders.Values.Any(static r =>
            r != null && r.TryGetValue("type", out var t) && t.ValueKind == JsonValueKind.String && EqIc(t.GetString(), "file")))
            return (false, null);
        PullReflectedTrackerState();
        var gen = CurrentCoreGeneration;
        if (attemptRef != null) attemptRef.TargetCoreGen = gen;
        var snap = inputSnap ?? CaptureInputSnapshot(prof, s, null, candidatePinOverride, useExplicitPin);
        var ticket = _applyTracker.CreateTicket(snap, prof, gen, reqSeq);
        var (prevRt, prevConsistency) = (RuntimeState, _applyTracker.State);
        RuntimeState = CoreRuntimeState.Reloading;
        _applyTracker.MarkApplying();
        var committed = false;
        try {
            if (Core.IsRunningViaHelper) {
                Try(() => Fu.WriteTextAtomic(Core.ConfigYamlPath, built.Yaml));
                await CA(TryAsync(() => Core.SyncElevatedConfigAsync(ct)));
            }
            var reloaded = false;
            try {
                reloaded = HotReloadTestHook != null
                    ? await CA(HotReloadTestHook(prof, s, built, ct))
                    : await CA(Api.ReloadConfigsAsync(built.Yaml, ct));
            } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
                throw;
            } catch (TimeoutException tex) {
                Log($"Hot config reload timed out; verifying live kernel state ({Toolbox.RedactForExport(tex.Message)}).");
                var probeNames = BuildVerificationProbeNames(prof);
                var expectedKernelMode = EqIc(s.ClashMode, "block") ? "rule" : s.ClashMode;
                var verified = await CA(Api.VerifyRuntimeConfigAsync(
                    expectedKernelMode, probeNames, built.Rules.Count, VerifyReloadTimeoutMsForTest, ct));
                if (verified && IsSameRunningGeneration(gen)) {
                    Log("Hot config reload verified as applied after HTTP timeout.");
                    reloaded = true;
                } else {
                    _lastHotReloadOutcomeUnknown = true;
                    Log("Hot config reload could not be verified after HTTP timeout; falling back.");
                    return (false, null);
                }
            } catch (Exception ex) {
                Log($"Hot config reload fell back to restart: {Toolbox.RedactForExport(ex.Message)}");
                return (false, null);
            }
            if (!reloaded || !IsSameRunningGeneration(gen)) return (false, null);
            if (!Core.IsRunningViaHelper) Try(() => Fu.WriteTextAtomic(Core.ConfigYamlPath, built.Yaml));
            ResetLiveCaches(); _fallbackDirty = false;
            if (closeConns) await CA(TryAsync(() => Api.CloseAllConnectionsAsync(ct)));
            await CA(ApplyInitialPolicyGroupSelectionsAsync(prof, s, built, ct));
            await CA(ApplyRunningProfileContextAsync(prof, s, ct, candidatePinOverride, useExplicitPin));
            RuntimeState = CoreRuntimeState.Running;
            if (confirmApplied) await CA(ConfirmAppliedTicketAsync(ticket, completePendingRecovery, ct));
            committed = true;
            TrimIfDeepSleep(false);
            if (!_isDeepSleep) { var lct = LoopCt; _ = Task.Run(() => RunAutoSweepAsync(true, lct), lct); }
            RaiseStateChanged(); return (true, ticket);
        } finally {
            if (!committed) {
                RuntimeState = IsCoreRunning ? prevRt : CoreRuntimeState.Stopped;
                _applyTracker.RestoreFromApplying(
                    prevConsistency == RuntimeConsistencyState.Applying ? RuntimeConsistencyState.Synced : prevConsistency);
            }
        }
    }
    private async Task<ConfigApplyTicket> ReloadOrRestartCandidateUnlockedAsync(
        HydratedSubscription prof, AppSettings s, BuiltCoreConfig built, ConfigInputSnapshot inputSnap, CancellationToken opCt,
        bool? preserveSysProxy = null, bool closeConns = false, ManagedNodeOverride? candidatePinOverride = null,
        bool useExplicitPin = false, bool allowHotReloadWithPreserve = false,
        long? reqSeq = null, bool completePendingRecovery = true, bool confirmApplied = true,
        ApplyAttemptRef? attemptRef = null) {
        if (preserveSysProxy == null || allowHotReloadWithPreserve) {
            var (reloaded, hotTicket) = await CA(TryHotReloadCandidateCoreUnlockedAsync(
                prof, s, built, inputSnap, opCt, closeConns, candidatePinOverride, useExplicitPin, reqSeq,
                completePendingRecovery, confirmApplied, attemptRef));
            if (reloaded && hotTicket != null) return hotTicket;
        }
        var reloadUnknown = _lastHotReloadOutcomeUnknown;
        if ((_forceCoreRunningForTest && !Core.IsRunning) || Core.ResolveBinaryPath(true) == null) {
            if (reloadUnknown)
                throw new RuntimeApplyUnknownException("Hot config reload timed out and live kernel state could not be verified.");
            throw new InvalidOperationException("Hot config reload failed and core binary is unavailable for restart.");
        }
        var wasSys = preserveSysProxy ?? HasSysProxy;
        RuntimeState = CoreRuntimeState.Restarting;
        await CA(StopCoreUnlockedAsync(false, keepSysProxyForHandover: s.EnableTun && _systemProxyOn));
        opCt.ThrowIfCancellationRequested();
        try {
            return (await CA(StartCandidateCoreUnlockedAsync(
                prof, s, built, inputSnap, opCt, wasSys, candidatePinOverride, useExplicitPin, reqSeq,
                completePendingRecovery, confirmApplied, attemptRef)))
                ?? _applyTracker.CreateTicket(inputSnap, prof, CurrentCoreGeneration, reqSeq);
        } catch (Exception ex) when (reloadUnknown && IsCoreRunning) {
            throw new RuntimeApplyUnknownException(ex.Message, ex);
        }
    }
    private async Task ReloadOrRestartUnlockedAsync(
        CancellationToken opCt, bool? preserveSysProxy = null, bool closeConns = false,
        long? reqSeq = null, ApplyAttemptRef? attemptRef = null) {
        var (prof, built, inputSnap) = await CA(BuildPreparedConfigAsync(opCt));
        await CA(ReloadOrRestartCandidateUnlockedAsync(
            prof, inputSnap.SettingsSnapshot, built, inputSnap, opCt, preserveSysProxy, closeConns,
            reqSeq: reqSeq, attemptRef: attemptRef));
    }
    public Task StopCoreAsync(bool rememberStopped = true, CancellationToken ct = default) =>
        Operations.RunExclusiveAsync(CoreLifecycleLane, async _ => {
            await CA(CancelAuxLanesAsync()); await CA(StopCoreUnlockedAsync(rememberStopped));
        }, cancelInFlight: true, linkShutdown: false, ct: ct);
    private async Task StopCoreUnlockedAsync(bool rememberStopped, bool keepSysProxyForHandover = false) {
        if (rememberStopped) (_coreIntended, _intendedSysProxy) = (false, false);
        if (RuntimeState is not (CoreRuntimeState.Restarting or CoreRuntimeState.Recovering))
            RuntimeState = CoreRuntimeState.Stopping;
        Interlocked.Increment(ref _coreGen);
        await CA(TeardownStoppedAsync(true, !rememberStopped && keepSysProxyForHandover)); await CA(Core.StopAsync());
        if (rememberStopped && Store.LastRunning) Store.LastRunning = false;
        ClearAppliedState();
        if (RuntimeState == CoreRuntimeState.Stopping) RuntimeState = CoreRuntimeState.Stopped;
        _applyTracker.RestoreFromApplying(RuntimeConsistencyState.Synced);
        RaiseStateChanged();
    }
    public Task RestartCoreIfRunningAsync(CancellationToken ct = default, bool? preserveSystemProxy = null) =>
        RestartCoreIfRunningInternalAsync(ct, preserveSystemProxy, null, null);
    private Task RestartCoreIfRunningInternalAsync(
        CancellationToken ct, bool? preserveSystemProxy, long? reqSeq, ApplyAttemptRef? attemptRef) =>
        _shuttingDown ? Task.CompletedTask : RunLifecycleAsync(async opCt => {
            if (_shuttingDown || !ActiveOrIntended) return;
            await CA(Operations.CancelLaneAsync(ProbeAndTestLane));
            var seq = reqSeq ?? _applyTracker.NextRequestSeq();
            var attempt = attemptRef ?? new ApplyAttemptRef { TargetCoreGen = CurrentCoreGeneration };
            try {
                await CA(ReloadOrRestartUnlockedAsync(opCt, preserveSystemProxy, reqSeq: seq, attemptRef: attempt));
            } catch (OperationSupersededException) { throw; }
            catch (OperationCanceledException) when (_shuttingDown || opCt.IsCancellationRequested) { throw; }
            catch (Exception ex) {
                var isUnknown = ex is RuntimeApplyUnknownException or TimeoutException;
                TryRecordApplyFailure(seq, isUnknown, ex.Message, attempt.TargetCoreGen);
                RaiseStateChanged();
                throw;
            }
        }, ct);
    public Task ApplySavedSettingsAsync(bool restart = true, CancellationToken ct = default) =>
        CommitMutationAsync(restart, ct);
    public Task RetryApplyPendingConfigAsync(CancellationToken ct = default) =>
        _shuttingDown ? Task.CompletedTask : RunLifecycleAsync(async opCt => {
            if (_shuttingDown) return;
            await CA(Operations.CancelLaneAsync(ProbeAndTestLane));
            if (GetEffectiveActiveProfile() == null) {
                if (IsCoreRunning) await CA(StopCoreUnlockedAsync(true));
                else { SyncDesiredConfigVersion(); RaiseStateChanged(); }
                return;
            }
            var seq = _applyTracker.NextRequestSeq();
            var attempt = new ApplyAttemptRef { TargetCoreGen = CurrentCoreGeneration };
            try {
                if (IsCoreRunning) await CA(ReloadOrRestartUnlockedAsync(opCt, reqSeq: seq, attemptRef: attempt));
                else await CA(StartCoreUnlockedAsync(opCt, reqSeq: seq, attemptRef: attempt));
            } catch (OperationSupersededException) { throw; }
            catch (OperationCanceledException) when (_shuttingDown || opCt.IsCancellationRequested) { throw; }
            catch (Exception ex) {
                var isUnknown = ex is RuntimeApplyUnknownException or TimeoutException;
                TryRecordApplyFailure(seq, isUnknown, ex.Message, attempt.TargetCoreGen);
                RaiseStateChanged();
                throw;
            }
        }, ct);
    public string? GetEffectiveActiveProfileId() => Store.ActiveSubId ?? (Store.HasEnabledCustomNodes() ? CustomOnlyProfileId : null);

    internal HydratedSubscription? BuildEffectiveProfile(
        HydratedSubscription? baseSub, IReadOnlyList<CustomNodeRecord> enabledCustom) {
        if (enabledCustom.Count == 0) return baseSub;
        var cap = enabledCustom.Count + (baseSub?.Nodes.Count ?? 0);
        HashSet<string> used = new(cap, ScOrd); Dictionary<string, int> nextSfx = new(ScOrd);
        List<ProxyNode>? subNodes = null;
        if (baseSub != null) {
            subNodes = new List<ProxyNode>(baseSub.Nodes.Count);
            foreach (var n in baseSub.Nodes) {
                if (n == null) continue; var bn = Blank(n.Name) ? "node" : n.Name;
                if (used.Contains(bn) || Ccb.ReservedNodeNamesIgnoreCase.Contains(bn)) {
                    var ren = n.Clone(); ren.Name = Ccb.AllocateUniqueNodeName(bn, used, nextSfx); subNodes.Add(ren);
                } else { used.Add(bn); nextSfx.TryAdd(bn, 2); subNodes.Add(n); }
            }
        }
        var customNodes = new List<ProxyNode>(enabledCustom.Count);
        foreach (var rec in enabledCustom) {
            var cn = rec.Node.Clone(); cn.CustomNodeId = rec.Id; var fb = $"{cn.Type.ToUpperInvariant()} {cn.Server}:{cn.Port}";
            cn.Name = Ccb.AllocateUniqueNodeName(Blank(cn.Name) ? fb : cn.Name, used, nextSfx); customNodes.Add(cn);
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
        }; baseSub.CopyMetadataTo(merged); return merged;
    }
    public HydratedSubscription? GetEffectiveActiveProfile() =>
        BuildEffectiveProfile(Store.GetSubscription(Store.ActiveSubId), Store.ListCustomNodes().Where(static c => c.Enabled).ToList());

    private BuiltCoreConfig BuildConfigCore(
        HydratedSubscription prof, AppSettings s, string? selectedNode,
        IReadOnlyList<LocalRuleRecord> localRules, IReadOnlyList<HydratedCustomRuleSet> enabledRuleSets) {
        var hasGeo = Core.EnsureAndCheckGeoData();
        if (s.BlockQuic && !hasGeo) Log("BlockQuic skipped because GeoData (fletch.fgd) is missing.");
        var extra = new List<string>(LocalRulesEngine.BuildRuleLines(localRules));
        foreach (var crs in enabledRuleSets) if (crs.Enabled && crs.Rules.Count > 0) extra.AddRange(crs.Rules);
        var built = Ccb.Build(prof, new() {
            Settings = s, Selected = selectedNode, ClashApiSecret = Core.ClashApiSecret,
            KernelSmart = true, KernelSmartMode = true, HasGeoData = hasGeo, ExtraRules = extra
        });
        if (built.IncompatibleNodes > 0) Log($"Fletch compatibility filter skipped {built.IncompatibleNodes} unsupported node(s) "
            + $"({Ccb.FormatCompatibilityReasonSummary(built.IncompatibleReasons, true)}).");
        return built;
    }
    public Task<(HydratedSubscription Profile, BuiltCoreConfig Built)> BuildCurrentConfigInternalAsync() {
        var prof = GetEffectiveActiveProfile() ?? throw new InvalidOperationException(Msg(
            "Please import a subscription profile or add a custom node first.", "请先导入订阅配置或添加自定义节点。"));
        return Task.FromResult((prof, BuildConfigCore(
            prof, Cfg, Store.SelectedNode, Store.ListLocalRules(), Store.GetAllHydratedCustomRuleSets(true))));
    }

    public Task SetSystemProxyAsync(bool enable, CancellationToken ct = default) => RunLifecycleAsync(async opCt => {
        var s = Cfg;
        if (enable && !Core.IsRunning) throw new InvalidOperationException(Msg("Start the core first.", "请先启动内核。"));
        if (enable && s.EnableTun) throw new InvalidOperationException(
            Msg("Disable TUN mode before enabling System Proxy.", "TUN 模式开启时无需启用系统代理，请先关闭 TUN 模式。"));
        await CA(ToggleSysProxyAsync(enable, s.MixedPort, true, opCt)); RaiseStateChanged();
    }, ct);

    public Task SetSmartModeAsync(string mode, CancellationToken ct = default) {
        var prev = Cfg.SmartMode; SetCfg(s => s.SmartMode = mode); Volatile.Read(ref _smart)?.SetMode(mode);
        return CommitMutationAsync(!EqIc(prev, mode), ct);
    }
    public Task SetLogLevelAsync(string rawLevel, CancellationToken ct = default) {
        var gen = CurrentCoreGeneration;
        var (norm, prev) = (NormalizeLogLevel(rawLevel), Cfg.LogLevel); SetCfg(s => s.LogLevel = norm);
        return PatchLiveOrRestartAsync(IsCoreRunning, !EqIc(prev, norm), async () => {
            await CA(Api.PatchLogLevelAsync(ToKernelLogLevel(norm), ct)); Log($"Core log level switched to {norm} (live).");
        }, gen, snap => snap.WithMutatedFields(mutateSettings: s => { s.LogLevel = norm; return s; }), ct);
    }
    public Task<bool> SetTunMtuAsync(int rawMtu, CancellationToken ct = default) {
        var gen = CurrentCoreGeneration;
        var (norm, prev) = (NormalizeTunMtu(rawMtu), NormalizeTunMtu(Cfg.TunMtu)); var s = SetCfg(x => x.TunMtu = norm);
        return PatchLiveOrRestartAsync(IsCoreRunning && s.EnableTun, prev != norm, async () => {
            await CA(Api.PatchTunMtuAsync(norm, ct));
            if (_runningTopology != null) _runningTopology = _runningTopology with { Mtu = norm };
            Log($"TUN MTU switched to {norm} (live).");
        }, gen, snap => snap.WithMutatedFields(mutateSettings: x => { x.TunMtu = norm; return x; }), ct);
    }
    public Task SetTunStackAsync(string rawStack, CancellationToken ct = default) {
        var (norm, prev) = (NormalizeTunStack(rawStack), NormalizeTunStack(Cfg.TunStack));
        return CommitMutationAsync(SetCfg(x => x.TunStack = norm).EnableTun && !EqIc(prev, norm), ct);
    }
    private async Task RecoverRunningCoreAfterRollbackAsync(Exception primaryEx, string label) {
        Exception? recEx = null;
        if (!_shuttingDown && (_coreIntended || IsCoreRunning)) {
            using var recCts = CreateRecoveryCts(15_000);
            try {
                if (IsCoreRunning) await CA(RestartCoreIfRunningAsync(recCts.Token));
                else await CA(StartCoreAsync(recCts.Token));
            } catch (Exception ex) { recEx = ex; }
        }
        if (recEx != null) {
            RuntimeState = CoreRuntimeState.Faulted;
            var errMsg = Msg(
                $"Failed to restore core after rolling back {label}: {recEx.Message}",
                $"回滚{label}后恢复内核运行失败：{recEx.Message}");
            _applyTracker.SetState(RuntimeConsistencyState.RecoveryRequired, errMsg);
            RaiseStateChanged();
            throw new OperationRecoveryException(
                errMsg, OperationResultStatus.FailedWithRecoveryRequired, primaryEx, recEx);
        }
        _applyTracker.MarkRolledBack(null);
        RaiseStateChanged();
    }
    private static bool RestorePreviousBinaryFiles(CoreManager core) {
        if (core.RestorePreviousCoreBinaryIfBroken()) return true;
        if (!File.Exists(core.FletchPreviousBinaryPath) || !Fu.IsValidPeExecutable(core.FletchPreviousBinaryPath, 512 * 1024))
            return false;
        Fu.ReplaceFile(core.FletchPreviousBinaryPath, Path.Combine(core.FletchDirectory, FletchBinaryName));
        Try(() => {
            if (File.Exists(core.FletchPreviousVersionMarkerPath))
                Fu.ReplaceFile(core.FletchPreviousVersionMarkerPath, core.FletchVersionMarkerPath);
            else Fu.TryDelete(core.FletchVersionMarkerPath);
        });
        core.InvalidateBinaryCache();
        return true;
    }
    private static bool RestorePreviousGeoDataFile(CoreManager core) {
        if (core.RestorePreviousGeoDataIfBroken()) return true;
        if (!File.Exists(core.FletchPreviousGeoDataPath) || !Fu.IsValidFletchGeoFile(core.FletchPreviousGeoDataPath))
            return false;
        Fu.ReplaceFile(core.FletchPreviousGeoDataPath, core.FletchGeoDataPath);
        return true;
    }
    public async Task UpdateGeoDataSafelyAsync(IProgress<double>? progress = null, CancellationToken ct = default) {
        var logTxId = BeginTxLog("UpdateGeoData", FletchGeoDataFileName); var sw = Stopwatch.StartNew();
        IDisposable? guard = null, txScope = null; PendingTransactionRecord? jRec = null;
        bool stopped = false, wasSys = HasSysProxy, hot = false;
        async Task AcquireAsync() {
            guard ??= await CA(Operations.AcquireExclusiveGuardAsync(CoreLifecycleLane, true, ct: ct));
            if (jRec == null) {
                var prevGeoSha = Fu.IsValidFletchGeoFile(Core.FletchGeoDataPath)
                    ? Try(() => Fu.Sha256File(Core.FletchGeoDataPath)) : null;
                jRec = Transactions.Begin("UpdateGeoData", FletchGeoDataFileName, prevGeoSha, "updating", "ApplyingExternal",
                    [FletchGeoDataFileName, FletchGeoDataFileName + ".prev"], previousRevision: prevGeoSha);
                txScope = _recovery.TrackInFlight(jRec.TransactionId);
            }
        }
        async Task StopForCommitAsync() {
            await CA(AcquireAsync());
            if (stopped) return;
            wasSys = HasSysProxy; await CA(StopCoreUnlockedAsync(false)); stopped = true;
        }
        try {
            await CA(Updates.UpdateGeoDataAsync(RunningProxyPort, progress, async () => {
                await CA(AcquireAsync());
                Updates.BackupCurrentGeoDataForRollback();
                if (Core.IsRunning) hot = true;
                else if (_coreIntended) await CA(StopForCommitAsync());
            }, ct));
            var staged = Path.Combine(Core.CoreDataDirectory, "fletch.fgd.stage");
            var newGeoSha = File.Exists(staged) && Fu.IsValidFletchGeoFile(staged)
                ? Try(() => Fu.Sha256File(staged))
                : Fu.IsValidFletchGeoFile(Core.FletchGeoDataPath) ? Try(() => Fu.Sha256File(Core.FletchGeoDataPath)) : null;
            if (jRec != null && HasText(newGeoSha))
                Try(() => Transactions.UpdatePhase(jRec.TransactionId, "CommittedIndex",
                    targetValue: newGeoSha, targetRevision: newGeoSha));
            void CommitStaged() {
                if (!File.Exists(staged)) return;
                Updates.BackupCurrentGeoDataForRollback();
                Fu.ReplaceFile(staged, Core.FletchGeoDataPath);
                Updates.CommitFletchGeoDataTimestamp();
            }
            if (File.Exists(staged)) {
                if (hot && Core.IsRunning) {
                    try {
                        await CA(Core.SyncElevatedGeoDataAsync(ct));
                        var r = await CA(Api.ReloadFletchGeoDataAsync(ct));
                        Updates.BackupCurrentGeoDataForRollback();
                        if (File.Exists(staged)) try { Fu.ReplaceFile(staged, Core.FletchGeoDataPath); } catch { Fu.TryDelete(staged); }
                        Updates.CommitFletchGeoDataTimestamp();
                        var asn = r.HasAsn ? $" / {r.AsnRanges} ASN" : "";
                        Log($"Hot-reloaded {FletchGeoDataFileName} from {FletchGeoDataRepo}: "
                            + $"{r.GeositeCategories} GeoSite / {r.GeoipCategories} GeoIP{asn} ({r.FileSize} B).");
                    } catch (OperationCanceledException) { throw; }
                    catch (Exception ex) {
                        Log($"Hot .fgd reload via /fletch/geodata/reload failed ({Toolbox.RedactForExport(ex.Message)}); stopping core to commit.");
                        await CA(StopForCommitAsync());
                        CommitStaged();
                    }
                } else CommitStaged();
            }
            if (stopped && !_shuttingDown) {
                try {
                    await CA(StartCoreUnlockedAsync(default, wasSys));
                } catch (Exception startEx) {
                    if (jRec != null) Try(() => Transactions.UpdatePhase(jRec.TransactionId, "RollingBack"));
                    var restored = Try(() => RestorePreviousGeoDataFile(Core), false);
                    Exception? recEx = null;
                    if (restored && !_shuttingDown) {
                        using var recCts = CreateRecoveryCts(15_000);
                        try { await CA(StartCoreUnlockedAsync(recCts.Token, wasSys)); }
                        catch (Exception ex) { recEx = ex; }
                    } else if (!restored) recEx = new InvalidOperationException("Previous fletch.fgd backup unavailable.");
                    if (recEx != null) {
                        if (jRec != null) Try(() => Transactions.MarkRecoveryRequired(jRec.TransactionId, recEx.Message));
                        RuntimeState = CoreRuntimeState.Faulted;
                        var errMsg = Msg(
                            $"GeoData update failed and restoring the previous GeoData also failed: {recEx.Message}",
                            $"GeoData 更新失败，且回滚恢复旧 GeoData 也失败：{recEx.Message}");
                        _applyTracker.SetState(
                            jRec != null ? RuntimeConsistencyState.Unknown : RuntimeConsistencyState.RecoveryRequired, errMsg);
                        txScope?.Dispose(); txScope = null;
                        RefreshRecoverySummarySnapshot();
                        RaiseStateChanged();
                        throw new OperationRecoveryException(
                            errMsg, OperationResultStatus.FailedWithRecoveryRequired, startEx, recEx);
                    }
                    _applyTracker.MarkRolledBack(null);
                    Log("Restored previous fletch.fgd after restart failure.");
                    if (jRec != null) Try(() => Transactions.Complete(jRec.TransactionId));
                    txScope?.Dispose(); txScope = null;
                    RefreshRecoverySummarySnapshot();
                    RaiseStateChanged();
                    throw;
                }
            }
            Fu.TryDelete(Core.FletchPreviousGeoDataPath);
            if (jRec != null) Try(() => Transactions.Complete(jRec.TransactionId));
            txScope?.Dispose(); txScope = null;
            if (jRec != null) _recovery.CompleteSupersededForExplicitOperation(
                "UpdateGeoData", FletchGeoDataFileName, jRec.TransactionId, "Superseded by verified GeoData update.", Log);
            RefreshRecoverySummarySnapshot();
            if (!stopped && !ActiveOrIntended) MarkSavedPendingStartIfStopped();
            RaiseStateChanged();
            EndTxLog(logTxId, "UpdateGeoData", OperationResultStatus.Succeeded, sw.ElapsedMilliseconds);
        } catch (Exception ex) {
            if (stopped && !Core.IsRunning && !_shuttingDown && ex is not OperationRecoveryException) {
                using var recCts = CreateRecoveryCts(15_000);
                Try(() => RestorePreviousGeoDataFile(Core));
                await CA(TryAsync(() => StartCoreUnlockedAsync(recCts.Token, wasSys)));
            }
            if (jRec != null && ex is not OperationRecoveryException) Try(() => Transactions.Complete(jRec.TransactionId));
            txScope?.Dispose(); txScope = null;
            RefreshRecoverySummarySnapshot();
            EndTxLog(logTxId, "UpdateGeoData",
                ex is OperationRecoveryException ore ? ore.Status
                    : ex is OperationCanceledException ? OperationResultStatus.Cancelled : OperationResultStatus.FailedAndRolledBack,
                sw.ElapsedMilliseconds, ex.Message);
            throw;
        } finally {
            txScope?.Dispose();
            guard?.Dispose();
        }
    }
    public async Task<string> UpdateFletchCoreSafelyAsync(
        IProgress<double>? progress = null, CancellationToken ct = default, string? overrideReleaseApiUrl = null) {
        var logTxId = BeginTxLog("UpdateCoreBinary", FletchBinaryName); var sw = Stopwatch.StartNew();
        IDisposable? guard = null, txScope = null; PendingTransactionRecord? jRec = null;
        bool stopped = false, wasSys = HasSysProxy;
        async Task AcquireAsync() {
            guard ??= await CA(Operations.AcquireExclusiveGuardAsync(CoreLifecycleLane, true, ct: ct));
            if (jRec == null) {
                var prevVer = Core.GetCachedVersion();
                var prevBin = Core.ResolveBinaryPath();
                var prevSha = prevBin != null && Fu.IsValidPeExecutable(prevBin, 512 * 1024)
                    ? Try(() => Fu.Sha256File(prevBin)) : null;
                jRec = Transactions.Begin("UpdateCoreBinary", FletchBinaryName, prevVer, "updating", "ApplyingExternal",
                    [FletchBinaryName, FletchBinaryName + ".prev"], previousRevision: prevSha ?? prevVer);
                txScope = _recovery.TrackInFlight(jRec.TransactionId);
            }
        }
        async Task StopForCommitAsync() {
            await CA(AcquireAsync());
            if (stopped) return;
            wasSys = HasSysProxy; await CA(StopCoreUnlockedAsync(false)); stopped = true;
        }
        try {
            var ver = await CA(Updates.DownloadFletchCoreAsync(RunningProxyPort, progress, ct, async () => {
                await CA(AcquireAsync());
                if (ActiveOrIntended) await CA(StopForCommitAsync());
            }, overrideReleaseApiUrl));
            var newBin = Core.ResolveBinaryPath(true);
            var newSha = newBin != null && Fu.IsValidPeExecutable(newBin, 512 * 1024)
                ? Try(() => Fu.Sha256File(newBin)) : null;
            if (jRec != null)
                Try(() => Transactions.UpdatePhase(jRec.TransactionId, "CommittedIndex",
                    targetValue: ver, targetRevision: newSha ?? ver));
            await CA(Core.GetCoreVersionAsync(default));
            if (stopped && !_shuttingDown) {
                try {
                    await CA(StartCoreUnlockedAsync(default, wasSys));
                } catch (Exception startEx) {
                    if (jRec != null) Try(() => Transactions.UpdatePhase(jRec.TransactionId, "RollingBack"));
                    var restored = Try(() => RestorePreviousBinaryFiles(Core), false);
                    Exception? recEx = null;
                    if (restored && !_shuttingDown) {
                        using var recCts = CreateRecoveryCts(15_000);
                        try { await CA(StartCoreUnlockedAsync(recCts.Token, wasSys)); }
                        catch (Exception ex) { recEx = ex; }
                    } else if (!restored) recEx = new InvalidOperationException("Previous Fletch binary backup unavailable.");
                    if (recEx != null) {
                        if (jRec != null) Try(() => Transactions.MarkRecoveryRequired(jRec.TransactionId, recEx.Message));
                        RuntimeState = CoreRuntimeState.Faulted;
                        var errMsg = Msg(
                            $"Core update failed and rolling back to the previous core also failed: {recEx.Message}",
                            $"内核更新失败，且回滚至旧版内核也失败：{recEx.Message}");
                        _applyTracker.SetState(
                            jRec != null ? RuntimeConsistencyState.Unknown : RuntimeConsistencyState.RecoveryRequired, errMsg);
                        txScope?.Dispose(); txScope = null;
                        RefreshRecoverySummarySnapshot();
                        RaiseStateChanged();
                        throw new OperationRecoveryException(
                            errMsg, OperationResultStatus.FailedWithRecoveryRequired, startEx, recEx);
                    }
                    _applyTracker.MarkRolledBack(null);
                    Log("Restored previous Fletch binary after new core failed to start.");
                    if (jRec != null) Try(() => Transactions.Complete(jRec.TransactionId));
                    txScope?.Dispose(); txScope = null;
                    RefreshRecoverySummarySnapshot();
                    RaiseStateChanged();
                    throw;
                }
            }
            Fu.TryDelete(Core.FletchPreviousBinaryPath);
            Fu.TryDelete(Core.FletchPreviousVersionMarkerPath);
            if (jRec != null) Try(() => Transactions.Complete(jRec.TransactionId));
            txScope?.Dispose(); txScope = null;
            if (jRec != null) _recovery.CompleteSupersededForExplicitOperation(
                "UpdateCoreBinary", FletchBinaryName, jRec.TransactionId, $"Superseded by verified core update to v{ver}.", Log);
            RefreshRecoverySummarySnapshot();
            Log($"[gui] Updated Fletch core to v{ver}.");
            RaiseStateChanged();
            EndTxLog(logTxId, "UpdateCoreBinary", OperationResultStatus.Succeeded, sw.ElapsedMilliseconds, $"v{ver}");
            return ver;
        } catch (Exception ex) {
            if (stopped && !Core.IsRunning && !_shuttingDown && ex is not OperationRecoveryException) {
                using var recCts = CreateRecoveryCts(15_000);
                Try(() => RestorePreviousBinaryFiles(Core));
                await CA(TryAsync(() => StartCoreUnlockedAsync(recCts.Token, wasSys)));
            }
            if (jRec != null && ex is not OperationRecoveryException) Try(() => Transactions.Complete(jRec.TransactionId));
            txScope?.Dispose(); txScope = null;
            RefreshRecoverySummarySnapshot();
            RaiseStateChanged();
            EndTxLog(logTxId, "UpdateCoreBinary",
                ex is OperationRecoveryException ore ? ore.Status
                    : ex is OperationCanceledException ? OperationResultStatus.Cancelled : OperationResultStatus.FailedAndRolledBack,
                sw.ElapsedMilliseconds, ex.Message);
            throw;
        } finally {
            txScope?.Dispose();
            guard?.Dispose();
        }
    }
    public string? GetAvailableCoreUpdateVersion(string? currentVersion) =>
        NewerTag(_detectedCoreUpdate, currentVersion) != null ? _detectedCoreUpdate : null;
    public void RecordDetectedCoreUpdate(string? latestVersion, string? currentVersion) {
        if (NewerTag(latestVersion, currentVersion) is var n && !Eq(_detectedCoreUpdate, n)) { _detectedCoreUpdate = n; RaiseStateChanged(); }
    }
    public async Task CheckCoreUpdateSilentlyAsync(
        bool skipInitialDelay = false, string? overrideReleaseApiUrl = null, CancellationToken ct = default) {
        if (_shuttingDown || (_isDeepSleep && overrideReleaseApiUrl == null)) return;
        var (initProxy, now) = (RunningProxyPort > 0, Environment.TickCount64);
        if (overrideReleaseApiUrl == null && _lastCoreCheckTick >= 0
            && ((_lastCoreCheckOk && now - _lastCoreCheckTick < 30 * 60 * 1000L)
                || (!_lastCoreCheckOk && _lastCoreCheckProxy == initProxy && now - _lastCoreCheckTick < 5 * 60 * 1000L))) return;
        if (Interlocked.CompareExchange(ref _coreCheckInFlight, 1, 0) != 0) return; var usedProxy = initProxy;
        try {
            if (!skipInitialDelay && !_coreCheckDelayed) { _coreCheckDelayed = true; await CA(Task.Delay(1500, ct)); }
            if (_shuttingDown || (_isDeepSleep && overrideReleaseApiUrl == null)) return;
            var port = RunningProxyPort; usedProxy = port > 0;
            if (Core.ResolveBinaryPath() == null) { RecordDetectedCoreUpdate(null, null); return; }
            var curVer = Core.GetCachedVersion() ?? await CA(Core.GetCoreVersionAsync(ct)); if (Blank(curVer)) return;
            using var tc = TimeoutCts(12_000, ct);
            var info = await CA(Updates.CheckFletchCoreUpdateAsync(curVer, port, tc.Token, overrideReleaseApiUrl));
            (_lastCoreCheckProxy, _lastCoreCheckOk, _lastCoreCheckTick) = (usedProxy, true, Environment.TickCount64);
            RecordDetectedCoreUpdate(info.HasUpdate ? info.LatestVersion : null, curVer);
        } catch { (_lastCoreCheckProxy, _lastCoreCheckOk, _lastCoreCheckTick) = (usedProxy, false, Environment.TickCount64); }
        finally { Interlocked.Exchange(ref _coreCheckInFlight, 0); }
    }
    public async Task<(string Version, bool Restarted)> InstallFletchCoreAsync(
        Action<double, string>? onProgress = null, CancellationToken ct = default) {
        bool wasRunning = ActiveOrIntended, needsGeo = !Fu.IsValidFletchGeoFile(Core.FletchGeoDataPath);
        var w = needsGeo ? 0.65 : 1.0;
        var rep = onProgress == null ? null : SynchronizationContext.Current is { } sc
            ? (Action<double, string>)((p, s) => sc.Post(_ => onProgress(p, s), null)) : onProgress;
        CallbackProgress<double>? Prog(Func<double, double> map, string en, string zh) =>
            rep == null ? null : new(p => rep(map(p), Msg(en, zh)));
        rep?.Invoke(0, Msg("Downloading Fletch Core and verifying SHA-256...", "正在下载 Fletch 内核并校验 SHA-256..."));
        var ver = await CA(UpdateFletchCoreSafelyAsync(Prog(p => p * w, "Downloading Fletch Core...", "正在下载 Fletch 内核..."), ct));
        if (needsGeo) {
            rep?.Invoke(w, Msg("Downloading Fletch fast rule index (fletch.fgd)...", "正在下载 Fletch 快速规则索引 (fletch.fgd)..."));
            var gp = Prog(p => w + p * (1.0 - w), "Downloading Fletch rule index...", "正在下载 Fletch 规则索引...");
            try { await CA(UpdateGeoDataSafelyAsync(gp, ct)); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) { Log($"[gui] Optional Fletch rule index fetch skipped: {ex.Message}"); }
        }
        rep?.Invoke(1.0, Msg("Fletch Core ready.", "Fletch 内核已就绪。"));
        RaiseStateChanged(); return (ver, wasRunning && Core.IsRunning);
    }
    public Task<bool> SetTunModeAsync(bool enable, CancellationToken ct = default) => RunLifecycleAsync(async opCt => {
        var logTxId = BeginTxLog("SwitchTunMode", enable ? "on" : "off"); var sw = Stopwatch.StartNew();
        var prevS = Cfg; bool prevTun = prevS.EnableTun, wasRun = ActiveOrIntended, wasSys = HasSysProxy;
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
        var jRec = Transactions.Begin("SwitchTunMode", null, prevTun ? "true" : "false", enable ? "true" : "false",
            "ApplyingExternal");
        using var txScope = _recovery.TrackInFlight(jRec.TransactionId);
        var s = SetCfg(x => x.EnableTun = enable);
        try {
            await CA(Operations.CancelLaneAsync(ProbeAndTestLane));
            await CA(StopCoreUnlockedAsync(false, keepSysProxyForHandover: enable && _systemProxyOn));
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
            if (_shuttingDown) { Try(() => Transactions.Complete(jRec.TransactionId)); throw; }
            Try(() => Transactions.UpdatePhase(jRec.TransactionId, "RollingBack"));
            Exception? recEx = null;
            try { SetCfg(x => x.EnableTun = prevTun); } catch (Exception ex) { recEx = ex; }
            if (recEx == null && !Core.IsRunning && !_shuttingDown) {
                using var recCts = CreateRecoveryCts(15_000);
                try { await CA(StartCoreUnlockedAsync(recCts.Token, wasSys)); }
                catch (Exception ex) { recEx = ex; }
            }
            if (recEx != null) {
                Try(() => Transactions.MarkRecoveryRequired(jRec.TransactionId, recEx.Message));
                RuntimeState = CoreRuntimeState.Faulted;
                var errMsg = Msg(
                    $"TUN mode switch failed and rollback recovery also failed: {recEx.Message}",
                    $"TUN 模式切换失败，且回滚恢复也失败：{recEx.Message}");
                _applyTracker.SetState(RuntimeConsistencyState.Unknown, errMsg);
                txScope.Dispose();
                RefreshRecoverySummarySnapshot();
                RaiseStateChanged();
                EndTxLog(logTxId, "SwitchTunMode", OperationResultStatus.FailedWithRecoveryRequired, sw.ElapsedMilliseconds, recEx.Message);
                throw new OperationRecoveryException(
                    errMsg, OperationResultStatus.FailedWithRecoveryRequired, primaryEx, recEx);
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
        var (prevTun, prevLast) = (Store.CurrentEnableTun, Store.LastRunning); if (forTun) SetCfg(s => s.EnableTun = true);
        if (startCoreOnBoot || Core.IsRunning) Store.LastRunning = true; if (AdminService.IsAdministrator()) return true;
        if (!AdminService.LaunchElevatedHandoff(false, _customDataDir)) {
            if (forTun) SetCfg(s => s.EnableTun = prevTun); Store.LastRunning = prevLast; return false;
        }
        await CA(ShutdownAsync()); return true;
    }
    public async Task SetClashModeAsync(string nextMode, CancellationToken ct = default) {
        void SetMode(string m) => SetCfg(s => s.ClashMode = m);
        if (!Store.CurrentClashMode.Equals("block", IC) && !nextMode.Equals("block", IC)) {
            var escalate = await CA(Operations.RunLatestAsync(RoutingSelectionLane, async opCt => {
                var prev = Store.CurrentClashMode; if (prev.Equals(nextMode, IC)) return false;
                if (prev.Equals("block", IC)) return true;
                var wasRun = IsCoreRunning;
                if (!wasRun) { SetMode(nextMode); MarkSavedPendingStartIfStopped(); RaiseStateChanged(); return false; }
                var (gen, revBefore) = (CurrentCoreGeneration, Store.SettingsRevision);
                try {
                    if (nextMode == "global") await CA(SelectProxySafeAsync(GGlobal, GProxy, opCt));
                    await CA(Api.PatchModeAsync(nextMode, opCt));
                    opCt.ThrowIfCancellationRequested();
                    if (!IsSameRunningGeneration(gen)) return false;
                    try { SetMode(nextMode); }
                    catch {
                        if (!opCt.IsCancellationRequested && Store.SettingsRevision == revBefore && IsSameRunningGeneration(gen)) {
                            using var recCts = CreateRecoveryCts(5_000);
                            await CA(TryAsync(() => Api.PatchModeAsync(prev, recCts.Token)));
                        }
                        throw;
                    }
                    ConfirmLivePatch(gen, snap => snap.WithMutatedFields(mutateSettings: s => { s.ClashMode = nextMode; return s; }));
                    RaiseStateChanged(); return false;
                } catch (OperationCanceledException) { throw; } catch { RaiseStateChanged(); throw; }
            }, ct)); if (!escalate) return;
        }
        await CA(RunLifecycleAsync(async opCt => {
            await CA(Operations.CancelLaneAsync(RoutingSelectionLane));
            var prev = Store.CurrentClashMode; if (prev.Equals(nextMode, IC)) return;
            var (wasRun, wasSys) = (ActiveOrIntended, HasSysProxy);
            if (!wasRun) { SetMode(nextMode); MarkSavedPendingStartIfStopped(); RaiseStateChanged(); return; }
            var candS = Cfg; candS.ClashMode = nextMode;
            var (prof, built, inputSnap) = await CA(BuildPreparedCandidateConfigAsync(
                Store.GetSubscription(Store.ActiveSubId), candS, isPreCommitCandidate: true, ct: opCt));
            var reqSeq = _applyTracker.NextRequestSeq();
            var kernelSwitched = false;
            try {
                var appliedTicket = await CA(ReloadOrRestartCandidateUnlockedAsync(
                    prof, candS, built, inputSnap, opCt, null, nextMode.Equals("block", IC),
                    reqSeq: reqSeq, confirmApplied: false));
                kernelSwitched = true;
                opCt.ThrowIfCancellationRequested();
                SetMode(nextMode);
                await CA(ConfirmAppliedTicketAsync(appliedTicket, completePendingRecovery: true, opCt));
                RaiseStateChanged();
            } catch (Exception primaryEx) {
                if (_shuttingDown) throw;
                Exception? recEx = null;
                if (!EqIc(Store.CurrentClashMode, prev)) {
                    try { SetMode(prev); } catch (Exception ex) { recEx = ex; }
                }
                var rolledKernel = false;
                if (recEx == null && (kernelSwitched || Core.IsRunning || !EqIc(AppliedClashMode, prev) || _lastHotReloadOutcomeUnknown)) {
                    using var recCts = CreateRecoveryCts(15_000);
                    try {
                        var prevS = Cfg; prevS.ClashMode = prev;
                        var (pPrev, bPrev, snapPrev) = await CA(BuildPreparedCandidateConfigAsync(
                            Store.GetSubscription(Store.ActiveSubId), prevS, ct: recCts.Token));
                        if (IsCoreRunning)
                            await CA(ReloadOrRestartCandidateUnlockedAsync(
                                pPrev, prevS, bPrev, snapPrev, recCts.Token, wasSys,
                                allowHotReloadWithPreserve: true, completePendingRecovery: false));
                        else if (wasRun)
                            await CA(StartCandidateCoreUnlockedAsync(
                                pPrev, prevS, bPrev, snapPrev, recCts.Token, wasSys, completePendingRecovery: false));
                        rolledKernel = true;
                    } catch (Exception ex) { recEx = ex; }
                }
                if (recEx != null) {
                    RuntimeState = CoreRuntimeState.Faulted;
                    var errMsg = Msg($"Clash mode switch rollback failed: {recEx.Message}", $"模式切换回滚失败：{recEx.Message}");
                    _applyTracker.SetState(RuntimeConsistencyState.RecoveryRequired, errMsg);
                    RaiseStateChanged();
                    throw new OperationRecoveryException(
                        errMsg, OperationResultStatus.FailedWithRecoveryRequired, primaryEx, recEx);
                }
                if (rolledKernel)
                    _applyTracker.MarkRolledBack(Msg("Clash mode switch failed and was rolled back.", "代理模式切换失败，已自动回滚。"));
                RaiseStateChanged();
                throw;
            }
        }, ct));
    }

    public Task SelectNodeAsync(string nodeOrGroupName, CancellationToken ct = default) => RunRoutingOrRestartAsync(async opCt => {
        opCt.ThrowIfCancellationRequested();
        var prevPin = Store.GetNodeOverride();
        var nextPin = prevPin != null && nodeOrGroupName is GAuto or GSmart && prevPin.Group != nodeOrGroupName
            ? new ManagedNodeOverride { Name = prevPin.Name, Group = nodeOrGroupName, ProfileId = prevPin.ProfileId }
            : prevPin;
        var updatePin = !ReferenceEquals(nextPin, prevPin);
        if (!IsCoreRunning) {
            Store.CommitRoutingSelection(nodeOrGroupName, nextPin, updatePin);
            SignalWake(ref _sweepWake);
            if (ActiveOrIntended && nodeOrGroupName == GFallback && _fallbackDirty) return true;
            MarkSavedPendingStartIfStopped();
            RaiseStateChanged();
            return false;
        }
        if (ActiveOrIntended && nodeOrGroupName == GFallback && _fallbackDirty) {
            Store.CommitRoutingSelection(nodeOrGroupName, nextPin, updatePin);
            SignalWake(ref _sweepWake);
            return true;
        }
        var (gen, revBefore, prevSel) = (CurrentCoreGeneration, Store.SelectionRevision, Store.SelectedNode);
        if (updatePin && nextPin != null)
            await CA(SelectProxySafeAsync(nextPin.Group, nextPin.Name, opCt, true));
        await CA(SelectProxySafeAsync(GProxy, nodeOrGroupName, opCt));
        opCt.ThrowIfCancellationRequested();
        if (!IsSameRunningGeneration(gen)) return false;
        try {
            Store.CommitRoutingSelection(nodeOrGroupName, nextPin, updatePin);
        } catch {
            if (!opCt.IsCancellationRequested && Store.SelectionRevision == revBefore && IsSameRunningGeneration(gen)) {
                using var recCts = CreateRecoveryCts(5_000);
                if (HasText(prevSel)) await CA(TryAsync(() => SelectProxySafeAsync(GProxy, prevSel, recCts.Token, true)));
                if (updatePin && prevPin != null)
                    await CA(TryAsync(() => SelectProxySafeAsync(prevPin.Group, prevPin.Name, recCts.Token, true)));
            }
            throw;
        }
        ConfirmLivePatch(gen, snap => snap.WithMutatedFields(
            selectedNode: nodeOrGroupName, nodeOverride: nextPin, replaceNodeOverride: updatePin));
        SignalWake(ref _sweepWake);
        var lct = LoopCt;
        if (nodeOrGroupName == GAuto) _ = Task.Run(() => RunAutoSweepAsync(false, lct), lct);
        else if (nodeOrGroupName == GSmart) _ = Task.Run(() => RunSmartSweepAsync(false, lct), lct);
        RaiseStateChanged(); return false;
    }, ct, true);

    public async Task<bool> SetActiveProfileFallbackNodesAsync(
        IReadOnlyList<FallbackNodeEntry>? entries, CancellationToken ct = default) {
        if (Blank(Store.ActiveSubId)) return false; Store.SetSubscriptionFallbackNodes(Store.ActiveSubId, entries);
        if (Core.IsRunning) {
            if (Eq(Store.SelectedNode, GFallback)) { await CA(RestartCoreIfRunningAsync(ct)); return true; }
            _fallbackDirty = true;
        } else MarkSavedPendingStartIfStopped();
        RaiseStateChanged(); return false;
    }
    private Task<bool> MutateFallbackAsync(ProxyNode node, Action<List<FallbackNodeEntry>, string> mutate, CancellationToken ct) {
        List<FallbackNodeEntry> list = [];
        if (GetEffectiveActiveProfile() is { } prof) {
            var byName = new Dictionary<string, ProxyNode>(ScOrd); foreach (var n in prof.Nodes) byName.TryAdd(n.Name, n);
            foreach (var name in Ccb.ResolveCustomFallbackNames(prof))
                list.Add(new() { Name = name, Fingerprint = byName.TryGetValue(name, out var m) ? Fingerprints.NodeFingerprint(m) : null });
        }
        mutate(list, Fingerprints.NodeFingerprint(node)); return SetActiveProfileFallbackNodesAsync(list, ct);
    }
    private static bool MatchesFb(FallbackNodeEntry e, ProxyNode n, string fp) =>
        Eq(e.Name, n.Name) || (fp.Length > 0 && Eq(e.Fingerprint, fp));
    public Task<bool> SetFallbackPrimaryNodeAsync(ProxyNode node, CancellationToken ct = default) => MutateFallbackAsync(node,
        (l, fp) => { l.RemoveAll(e => MatchesFb(e, node, fp)); l.Insert(0, new() { Name = node.Name, Fingerprint = fp }); }, ct);
    public Task<bool> AddFallbackBackupNodeAsync(ProxyNode node, CancellationToken ct = default) => MutateFallbackAsync(node,
        (l, fp) => { if (!l.Any(e => MatchesFb(e, node, fp))) l.Add(new() { Name = node.Name, Fingerprint = fp }); }, ct);
    public Task<bool> RemoveFallbackNodeAsync(ProxyNode node, CancellationToken ct = default) =>
        MutateFallbackAsync(node, (l, fp) => l.RemoveAll(e => MatchesFb(e, node, fp)), ct);
    public Task SetNodeOverrideAsync(string nodeName, CancellationToken ct = default) => RunRoutingAsync(async opCt => {
        opCt.ThrowIfCancellationRequested();
        var (outer, prevPin) = (Store.SelectedNode, Store.GetNodeOverride());
        var grp = outer == GAuto ? GAuto : GSmart;
        var nextPin = new ManagedNodeOverride { Name = nodeName, Group = grp, ProfileId = GetEffectiveActiveProfileId() ?? "" };
        if (!IsCoreRunning) {
            Store.SetNodeOverride(nextPin);
            _overrideFailStreak = 0;
            MarkSavedPendingStartIfStopped();
            RaiseStateChanged();
            return;
        }
        var (gen, revBefore) = (CurrentCoreGeneration, Store.SelectionRevision);
        var changedOuter = outer is not (GAuto or GSmart);
        if (changedOuter) await CA(SelectProxySafeAsync(GProxy, grp, opCt));
        await CA(SelectProxySafeAsync(grp, nodeName, opCt));
        opCt.ThrowIfCancellationRequested();
        if (!IsSameRunningGeneration(gen)) return;
        try {
            Store.CommitRoutingSelection(changedOuter ? grp : outer, nextPin, updateOverride: true);
        } catch {
            if (!opCt.IsCancellationRequested && Store.SelectionRevision == revBefore && IsSameRunningGeneration(gen)) {
                using var recCts = CreateRecoveryCts(5_000);
                if (changedOuter && HasText(outer))
                    await CA(TryAsync(() => SelectProxySafeAsync(GProxy, outer, recCts.Token, true)));
                if (prevPin != null)
                    await CA(TryAsync(() => SelectProxySafeAsync(prevPin.Group, prevPin.Name, recCts.Token, true)));
            }
            throw;
        }
        _overrideFailStreak = 0;
        ConfirmLivePatch(gen, snap => snap.WithMutatedFields(
            selectedNode: changedOuter ? grp : null, nodeOverride: nextPin, replaceNodeOverride: true));
        RaiseStateChanged();
    }, ct);
    public Task ClearNodeOverrideAsync(CancellationToken ct = default) => RunRoutingAsync(async opCt => {
        opCt.ThrowIfCancellationRequested();
        var gen = CurrentCoreGeneration;
        var prev = Store.GetNodeOverride(); Store.SetNodeOverride(null); _overrideFailStreak = 0;
        if (!IsCoreRunning) { MarkSavedPendingStartIfStopped(); RaiseStateChanged(); return; }
        if (prev != null)
            await CA(prev.Group == GAuto ? RunAutoSweepAsync(true, opCt) : RunSmartSweepAsync(true, opCt));
        ConfirmLivePatch(gen, static snap => snap.WithMutatedFields(nodeOverride: null, replaceNodeOverride: true));
        RaiseStateChanged();
    }, ct);
    public Task<Dictionary<string, int?>> TestAllNodesDelayAsync(
        Action<string, int?>? onNodeTested = null, CancellationToken ct = default) =>
        Operations.RunLatestAsync(ProbeAndTestLane, async opCt => {
            var res = new Dictionary<string, int?>(ScOrd); if (!IsCoreRunning) return res;
            var gen = CurrentCoreGeneration;
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(opCt, LoopCt); var tct = linked.Token;
            var nodes = (await CA(GetAllDisplayNodesAsync(tct))).Where(IsCompat).ToList();
            if (!IsSameRunningGeneration(gen)) return res;
            var s = Cfg;
            var samples = await CA(ProbeDualBatchAsync(nodes.Select(static n => n.Name), s.TestUrl, 8,
                (name, d) => { if (!IsSameRunningGeneration(gen)) return; lock (res) res[name] = d; onNodeTested?.Invoke(name, d); }, tct));
            tct.ThrowIfCancellationRequested();
            if (!IsSameRunningGeneration(gen)) return res;
            Smart.RecordSweep(samples);
            if (Store.GetNodeOverride() == null) {
                var chainedSet = nodes.Where(Ccb.HasDialerProxy).Select(static n => n.Name).ToHashSet(ScOrd);
                var bestAuto = samples.Where(x => x.PrimaryDelayMs is > 0 && !Pgn.IsInfoPseudoNodeName(x.Name)
                    && !chainedSet.Contains(x.Name)).OrderBy(static x => x.PrimaryDelayMs!.Value).FirstOrDefault();
                if (!string.IsNullOrEmpty(bestAuto.Name) && IsSameRunningGeneration(gen))
                    await CA(SelectProxySafeAsync(GAuto, bestAuto.Name, tct, true));
                var rout = SelectRoutable(nodes);
                var names = NodeRegionDetector.FilterSmartRegionMembers(rout, [.. rout.Select(static n => n.Name)], s.SmartRegions);
                if (!IsSameRunningGeneration(gen)) return res;
                var smartNow = (await CA(Api.GetProxyGroupAsync(GSmart, tct)))?.Now;
                if (!IsSameRunningGeneration(gen)) return res;
                var tested = samples.Select(static x => x.Name).ToHashSet(ScOrd);
                if (Smart.ChooseBestNode(names, smartNow, tested) is { Length: > 0 } bs && IsSameRunningGeneration(gen))
                    await CA(SelectProxySafeAsync(GSmart, bs, tct, true));
            }
            if (!IsSameRunningGeneration(gen)) return res;
            _initReachDone = true; RaiseStateChanged(); return res;
        }, ct);
    public async Task<List<ProxyNode>> GetAllDisplayNodesAsync(CancellationToken ct = default) {
        var (fullKey, baseNodes) = ($"{BaseNodesKey}|{Core.IsRunning}", GetOrBuildBaseNodes());
        if (baseNodes.Count == 0 && Store.ActiveSubId == null) { (_cachedNodes, _cachedNodesKey) = ([], fullKey); return []; }
        if (Core.IsRunning && Store.GetSubscriptionMetadata(Store.ActiveSubId) is { ProviderCount: > 0 }) {
            var merged = await CA(MergeProviderNodesAsync(baseNodes, false, ct));
            (_cachedNodes, _cachedNodesKey) = (merged, fullKey); return merged;
        }
        if (_cachedNodes == null || _cachedNodesKey != fullKey) (_cachedNodes, _cachedNodesKey) = (baseNodes, fullKey);
        return _cachedNodes;
    }
    private void ClearDeadSelection(string? a, string? b = null) {
        if (Store.SelectedNode is { Length: > 0 } s && (Eq(s, a) || Eq(s, b))) Store.SelectedNode = GAuto;
        if (Store.GetNodeOverride()?.Name is { Length: > 0 } o && (Eq(o, a) || Eq(o, b))) Store.SetNodeOverride(null);
    }
    public async Task<CustomNodeRecord> SaveCustomNodeAsync(CustomNodeRecord record, CancellationToken ct = default) {
        var oldName = HasText(record.Id) ? Store.GetCustomNode(record.Id)?.Node.Name : null;
        var saved = Store.SaveCustomNode(record); if (!saved.Enabled) ClearDeadSelection(oldName, saved.Node.Name);
        else if (!string.IsNullOrEmpty(oldName) && !Eq(oldName, saved.Node.Name) && Eq(Store.SelectedNode, oldName))
            Store.SelectedNode = saved.Node.Name;
        await CA(CommitMutationAsync(true, ct, true)); return saved;
    }
    public async Task<List<CustomNodeRecord>> ImportCustomNodesAsync(
        string rawText, string defaultHostPortProto = "socks5", string? dialerProxy = null, CancellationToken ct = default) {
        var parsed = ShareLinkParser.ParseCustomNodeBatchInput(rawText, defaultHostPortProto);
        if (parsed.Count == 0) throw new InvalidDataException(
            Msg("No valid share links or proxy endpoints found.", "未能识别有效的节点分享链接或代理地址。"));
        if (!Blank(dialerProxy)) foreach (var n in parsed) if (Blank(n.DialerProxy)) n.DialerProxy = dialerProxy.Trim();
        var saved = Store.SaveCustomNodesBatch(parsed); await CA(CommitMutationAsync(true, ct)); return saved;
    }
    public async Task<bool> RemoveCustomNodeAsync(string id, CancellationToken ct = default) {
        var ex = Store.GetCustomNode(id); if (!Store.RemoveCustomNode(id)) return false;
        if (ex != null) ClearDeadSelection(ex.Node.Name); await CA(CommitMutationAsync(true, ct, true)); return true;
    }

    public static string GenerateRandomProfileName(IReadOnlyCollection<string>? existingNames = null) {
        const string alpha = "ABCDEFGHIJKLMNOPQRSTUVWXYZ";
        static string Gen(int len) => string.Create(len, alpha, static (sp, a) => {
            for (var i = 0; i < sp.Length; i++) sp[i] = a[RandomNumberGenerator.GetInt32(a.Length)];
        });
        for (var i = 0; i < 32; i++)
            if (Gen(i < 24 ? 4 : 6) is var c && (existingNames == null || !existingNames.Contains(c, ScIc))) return c;
        return Gen(6);
    }
    private static HydratedSubscription ApplyParsed(HydratedSubscription t, ParsedSubscriptionResult p, string raw, long now) {
        (t.Format, t.UpdatedAt, t.Nodes, t.PolicyGroups) = (p.Format, now, p.Nodes, p.PolicyGroups);
        (t.ClashRules, t.ClashRuleProviders, t.ClashProxyProviders) = (p.ClashRules, p.ClashRuleProviders, p.ClashProxyProviders);
        (t.ClashHosts, t.ClashDns, t.Raw) = (p.ClashHosts, p.ClashDns, raw); return t;
    }
    private static void RequireNodesOrProviders(ParsedSubscriptionResult p, string msg)
        { if (p.Nodes.Count == 0 && p.ClashProxyProviders.Count == 0) throw new InvalidDataException(msg); }

    public async Task<HydratedSubscription> AddSubscriptionAsync(
        string? customName, string inputUrlOrText, CancellationToken ct = default) {
        var trimmed = (inputUrlOrText ?? "").Trim();
        if (trimmed.Length == 0) throw new ArgumentException("Please provide a subscription URL or share links.");
        var names = Store.ListSubscriptions().Select(static s => s.Name).ToHashSet(ScIc);
        var name = Blank(customName) ? GenerateRandomProfileName(names) : customName.Trim();
        ParsedSubscriptionResult parsed; string raw, url = ""; SubscriptionUserInfo? userInfo = null;
        if (!trimmed.Contains('\n') && !trimmed.Contains('\r')
            && (trimmed.StartsWith("http://", IC) || trimmed.StartsWith("https://", IC))) {
            var f = await CA(SubscriptionService.FetchSubscriptionAsync(trimmed, RunningProxyPort, ct));
            RequireNodesOrProviders(f.Parsed, "Subscription response did not contain any valid nodes or proxy-providers.");
            (parsed, raw, url, userInfo) = (f.Parsed, f.Raw, trimmed, f.UserInfo);
        } else {
            parsed = await CA(SubscriptionService.ParseContentAsync(trimmed, ct));
            RequireNodesOrProviders(parsed, "Could not parse any valid Clash nodes or share links."); raw = trimmed;
        }
        var sub = new HydratedSubscription { Id = Guid.NewGuid().ToString(), Name = name, Url = url, UserInfo = userInfo };
        var saved = Store.SaveSubscription(ApplyParsed(sub, parsed, raw, NowMs()), true);
        MarkSavedPendingStartIfStopped(); RaiseStateChanged(); return saved;
    }
    public Task UpdateSubscriptionMetadataAsync(
        string id, string name, string url, int autoUpdateMinutes, bool updateViaProxy, CancellationToken ct = default) {
        ct.ThrowIfCancellationRequested();
        if (Blank(id)) throw new KeyNotFoundException("Subscription not found.");
        var txId = BeginTxLog("UpdateSubscriptionMetadata", id); var sw = Stopwatch.StartNew();
        var trimmedUrl = (url ?? "").Trim();
        var urlChanged = false;
        var found = Store.TryUpdateSubscriptionMetadata(id, e => {
            urlChanged = !Eq((e.Url ?? "").Trim(), trimmedUrl);
            e.Name = Blank(name) ? "Profile" : name.Trim();
            e.Url = trimmedUrl;
            e.AutoUpdateMinutes = autoUpdateMinutes;
            e.UpdateViaProxy = updateViaProxy;
        });
        if (!found) {
            EndTxLog(txId, "UpdateSubscriptionMetadata", OperationResultStatus.FailedWithoutChange, sw.ElapsedMilliseconds, "not found");
            throw new KeyNotFoundException("Subscription not found.");
        }
        if (urlChanged) CancelSubscriptionRefreshes(id);
        MarkSavedPendingStartIfStopped();
        RaiseStateChanged();
        EndTxLog(txId, "UpdateSubscriptionMetadata", OperationResultStatus.Succeeded, sw.ElapsedMilliseconds);
        return Task.CompletedTask;
    }
    private CancellationTokenSource RegisterRefreshToken(
        Lock gate, Dictionary<string, List<CancellationTokenSource>> map, string id, CancellationToken ct) {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var cancelNow = false;
        lock (gate) {
            if (_shuttingDown) cancelNow = true;
            else {
                if (!map.TryGetValue(id, out var list)) map[id] = list = [];
                list.Add(cts);
            }
        }
        if (cancelNow) Try(cts.Cancel);
        return cts;
    }
    private static void UnregisterRefreshToken(
        Lock gate, Dictionary<string, List<CancellationTokenSource>> map, string id, CancellationTokenSource cts) {
        lock (gate)
            if (map.TryGetValue(id, out var list) && list.Remove(cts) && list.Count == 0)
                map.Remove(id);
    }
    private static void CancelRefreshTokens(
        Lock gate, Dictionary<string, List<CancellationTokenSource>> map, string? id = null) {
        List<CancellationTokenSource>? toCancel = null;
        lock (gate) {
            if (id != null) {
                if (map.Remove(id, out var list)) toCancel = list;
            } else if (map.Count > 0) {
                toCancel = [];
                foreach (var list in map.Values) toCancel.AddRange(list);
                map.Clear();
            }
        }
        if (toCancel != null) foreach (var cts in toCancel) Try(cts.Cancel);
    }
    private CancellationTokenSource RegisterSubscriptionRefresh(string id, CancellationToken ct) =>
        RegisterRefreshToken(_subRefreshGate, _subRefreshTokens, id, ct);
    private void UnregisterSubscriptionRefresh(string id, CancellationTokenSource cts) =>
        UnregisterRefreshToken(_subRefreshGate, _subRefreshTokens, id, cts);
    private void CancelSubscriptionRefreshes(string? id = null) =>
        CancelRefreshTokens(_subRefreshGate, _subRefreshTokens, id);
    private CancellationTokenSource RegisterCrsRefresh(string id, CancellationToken ct) =>
        RegisterRefreshToken(_crsRefreshGate, _crsRefreshTokens, id, ct);
    private void UnregisterCrsRefresh(string id, CancellationTokenSource cts) =>
        UnregisterRefreshToken(_crsRefreshGate, _crsRefreshTokens, id, cts);
    private void CancelCrsRefreshes(string? id = null) =>
        CancelRefreshTokens(_crsRefreshGate, _crsRefreshTokens, id);

    private async Task ApplySubMutationOrRollbackAsync(
        string id, long expectedObjectGeneration, long expectedCommittedContentRevision,
        HydratedSubscription rollback, bool wasRun, CancellationToken ct) {
        if (!wasRun) {
            if (Store.GetSubscriptionMetadata(id) is { } m && m.ObjectGeneration == expectedObjectGeneration
                && m.ContentRevision == expectedCommittedContentRevision)
                History.Save(rollback);
            MarkSavedPendingStartIfStopped();
            RaiseStateChanged(); return;
        }
        try {
            await CA(RestartCoreIfRunningAsync(ct));
            if (Store.GetSubscriptionMetadata(id) is { } m && m.ObjectGeneration == expectedObjectGeneration)
                History.Save(rollback);
        } catch (OperationSupersededException) {
            if (Store.GetSubscriptionMetadata(id) is { } m && m.ObjectGeneration == expectedObjectGeneration)
                History.Save(rollback);
            throw;
        } catch (OperationCanceledException) when (_shuttingDown) { throw; }
        catch (Exception primaryEx) {
            var rolledBack = Store.TryRollbackSubscriptionContent(
                id, expectedObjectGeneration, expectedCommittedContentRevision, rollback, out _);
            if (!rolledBack) { RaiseStateChanged(); throw; }
            Exception? recEx = null;
            if (!_shuttingDown && (_coreIntended || Core.IsRunning)) {
                using var recCts = CreateRecoveryCts(15_000);
                try {
                    if (!Core.IsRunning) await CA(StartCoreAsync(recCts.Token));
                    else if (!Eq(AppliedProfileId, id) || Blank(AppliedConfigHash) || !Eq(AppliedConfigHash, rollback.ConfigHash))
                        await CA(RestartCoreIfRunningAsync(recCts.Token));
                } catch (Exception ex) { recEx = ex; }
            }
            if (recEx != null) {
                RuntimeState = CoreRuntimeState.Faulted;
                var errMsg = Msg(
                    $"Failed to restore core after rolling back profile change: {recEx.Message}",
                    $"回滚配置变更后恢复内核运行失败：{recEx.Message}");
                _applyTracker.SetState(RuntimeConsistencyState.RecoveryRequired, errMsg);
                RaiseStateChanged();
                throw new OperationRecoveryException(
                    errMsg, OperationResultStatus.FailedWithRecoveryRequired, primaryEx, recEx);
            }
            _applyTracker.MarkRolledBack(Msg("Profile change failed to apply and was rolled back.", "配置变更应用失败，已自动回滚。"));
            RaiseStateChanged(); throw;
        }
    }

    public async Task<bool> RemoveSubscriptionAsync(string id, CancellationToken ct = default) {
        if (Blank(id)) return false;
        var wasActive = Eq(Store.ActiveSubId, id);
        var removed = Store.RemoveSubscription(id);
        CancelSubscriptionRefreshes(id);
        History.Remove(id);
        if (!removed) return false;
        if (wasActive && ActiveOrIntended) {
            if (GetEffectiveActiveProfileId() != null) await CA(RestartCoreIfRunningAsync(ct));
            else await CA(StopCoreAsync(true, ct));
        } else { MarkSavedPendingStartIfStopped(); RaiseStateChanged(); }
        return true;
    }
    public Task<string?> RestoreSelectedBackupAsync(string token, CancellationToken ct = default) => RunLifecycleAsync(async opCt => {
        var logTxId = BeginTxLog("RestoreBackup"); var sw = Stopwatch.StartNew();
        try {
            var prepared = await CA(Task.Run(() => Backups.PrepareRestore(token), opCt));
            var (wasRun, wasSys, prevActive) = (ActiveOrIntended, HasSysProxy, Store.ActiveSubId);
            CancelSubscriptionRefreshes();
            CancelCrsRefreshes();
            await CA(CancelAuxLanesAsync());
            var expectedTargetActive = prepared.Document.Data.ActiveSub is { Length: > 0 } a
                && prepared.Document.Data.Subscriptions.Any(s => s?.Id == a)
                ? a : prepared.Document.Data.Subscriptions.FirstOrDefault()?.Id;
            var expectedTargetSub = expectedTargetActive != null
                ? prepared.Document.Data.Subscriptions.FirstOrDefault(s => s?.Id == expectedTargetActive) : null;
            var expectedTargetHash = expectedTargetSub != null ? Fingerprints.ConfigFingerprint(expectedTargetSub) : "empty-store";
            var prevHash = prevActive != null ? Store.GetSubscriptionMetadata(prevActive)?.ConfigHash : null;
            var protectedFiles = Store.GetReferencedPayloadFiles();
            var jRec = Transactions.Begin("RestoreBackup", expectedTargetActive, prevActive, expectedTargetActive,
                "ApplyingExternal", protectedFiles: protectedFiles, previousRevision: prevHash, targetRevision: expectedTargetHash,
                requiresActiveProfile: expectedTargetActive != null);
            using var txScope = _recovery.TrackInFlight(jRec.TransactionId);
            try {
                if (wasRun) await CA(StopCoreUnlockedAsync(false));
                try {
                    await CA(Task.Run(() => Backups.CommitPreparedRestore(prepared), CancellationToken.None));
                    Try(() => Transactions.UpdatePhase(jRec.TransactionId, "CommittedIndex"));
                } catch (Exception commitEx) {
                    Try(() => Transactions.UpdatePhase(jRec.TransactionId, "RollingBack"));
                    Exception? recEx = null;
                    if (wasRun && !Core.IsRunning && !_shuttingDown) {
                        using var recCts = CreateRecoveryCts(15_000);
                        try { await CA(StartCoreUnlockedAsync(recCts.Token, wasSys)); }
                        catch (Exception ex) { recEx = ex; }
                    }
                    if (recEx != null) {
                        Try(() => Transactions.MarkRecoveryRequired(jRec.TransactionId, recEx.Message));
                        RuntimeState = CoreRuntimeState.Faulted;
                        var errMsg = Msg(
                            $"Backup restore failed and restarting the previous core also failed: {recEx.Message}",
                            $"备份恢复失败，且重新启动原内核也失败：{recEx.Message}");
                        _applyTracker.SetState(RuntimeConsistencyState.Unknown, errMsg);
                        txScope.Dispose();
                        RefreshRecoverySummarySnapshot();
                        RaiseStateChanged();
                        EndTxLog(logTxId, "RestoreBackup", OperationResultStatus.FailedWithRecoveryRequired, sw.ElapsedMilliseconds, recEx.Message);
                        throw new OperationRecoveryException(
                            errMsg, OperationResultStatus.FailedWithRecoveryRequired, commitEx, recEx);
                    }
                    if (wasRun)
                        _applyTracker.MarkRolledBack(Msg("Backup restore failed; previous session restored.", "备份恢复失败，已恢复原运行状态。"));
                    Try(() => Transactions.Complete(jRec.TransactionId));
                    txScope.Dispose();
                    RefreshRecoverySummarySnapshot();
                    RaiseStateChanged();
                    EndTxLog(logTxId, "RestoreBackup", OperationResultStatus.FailedAndRolledBack, sw.ElapsedMilliseconds, commitEx.Message);
                    throw;
                }
                ClearLiveViewCaches(true);
                ResetLiveCaches();
                _activeSweepNodes = null;
                var r = Cfg;
                Smart.SetMode(r.SmartMode);
                string? startErr = null;
                if (wasRun) {
                    if (GetEffectiveActiveProfile() != null) {
                        try { await CA(StartCoreUnlockedAsync(opCt, !r.EnableTun && r.AutoSetSystemProxy)); }
                        catch (Exception sx) {
                            if (!Core.IsRunning) { _coreIntended = false; RuntimeState = CoreRuntimeState.Faulted; }
                            startErr = HasText(sx.Message) ? sx.Message : "Core failed to start after backup restore.";
                            _applyTracker.SetState(RuntimeConsistencyState.SavedNotApplied, startErr);
                        }
                    } else {
                        _coreIntended = false;
                        if (Store.LastRunning) Store.LastRunning = false;
                        RuntimeState = CoreRuntimeState.Stopped;
                        _applyTracker.SetState(RuntimeConsistencyState.Synced, null);
                    }
                } else MarkSavedPendingStartIfStopped();
                if (startErr != null) {
                    Try(() => Transactions.MarkRecoveryRequired(jRec.TransactionId, startErr));
                    txScope.Dispose();
                    RefreshRecoverySummarySnapshot();
                } else {
                    Try(() => Transactions.Complete(jRec.TransactionId));
                    txScope.Dispose();
                    _recovery.CompleteSupersededForExplicitOperation(
                        "RestoreBackup", null, jRec.TransactionId, "Superseded by verified backup restore.", Log);
                    Try(Store.PruneOrphanPayloads);
                    RefreshRecoverySummarySnapshot();
                }
                RaiseStateChanged();
                EndTxLog(logTxId, "RestoreBackup",
                    startErr == null ? OperationResultStatus.Succeeded : OperationResultStatus.FailedWithRecoveryRequired,
                    sw.ElapsedMilliseconds, startErr);
                return startErr;
            } finally { txScope.Dispose(); }
        } catch (OperationRecoveryException) { throw; }
        catch (Exception ex) {
            EndTxLog(logTxId, "RestoreBackup",
                ex is OperationCanceledException ? OperationResultStatus.Cancelled : OperationResultStatus.FailedWithoutChange,
                sw.ElapsedMilliseconds, ex.Message);
            throw;
        }
    }, ct);

    public async Task<ProfileUpdateSummary> RefreshSubscriptionAsync(string id, CancellationToken ct = default) {
        if (Blank(id)) throw new KeyNotFoundException("Subscription not found.");
        var txId = BeginTxLog("RefreshSubscription", id); var sw = Stopwatch.StartNew();
        using var linkedCts = RegisterSubscriptionRefresh(id, ct);
        var rct = linkedCts.Token;
        try {
            if (!Store.TryBeginSubscriptionRefresh(id, NowMs(), out var ticket))
                throw new KeyNotFoundException("Subscription not found.");
            if (Blank(ticket.Url))
                throw new InvalidOperationException("Local profiles do not have a remote URL to update.");
            var port = RunningProxyPort;
            var fetched = await CA(SubscriptionService.FetchSubscriptionAsync(
                ticket.Url, ticket.UpdateViaProxy ? port : 0, rct, ticket.UpdateViaProxy ? 0 : port));
            RequireNodesOrProviders(fetched.Parsed,
                "Subscription update returned 0 nodes and 0 proxy-providers; kept existing configuration.");
            if (!Store.TryCommitSubscriptionRefresh(in ticket, fetched.Parsed, fetched.Raw, fetched.UserInfo,
                NowMs(), out var status, out var prev, out var saved)) {
                throw status switch {
                    RefreshCommitStatus.Deleted or RefreshCommitStatus.Replaced =>
                        new KeyNotFoundException("Subscription was deleted or replaced during update."),
                    RefreshCommitStatus.SourceChanged or RefreshCommitStatus.ContentSuperseded =>
                        new OperationSupersededException("subscription-refresh", rct),
                    _ => new InvalidOperationException($"Subscription refresh commit failed ({status}).")
                };
            }
            var summary = Fingerprints.ComputeUpdateSummary(prev!, saved!);
            var wasRun = Eq(Store.ActiveSubId, id) && ActiveOrIntended;
            try {
                await CA(ApplySubMutationOrRollbackAsync(
                    id, saved!.ObjectGeneration, saved.ContentRevision, prev!, wasRun, rct));
            } finally { TrimIfDeepSleep(true); }
            EndTxLog(txId, "RefreshSubscription", OperationResultStatus.Succeeded, sw.ElapsedMilliseconds);
            return summary;
        } catch (OperationSupersededException ex) {
            EndTxLog(txId, "RefreshSubscription", OperationResultStatus.Superseded, sw.ElapsedMilliseconds, ex.Message);
            throw;
        } catch (OperationCanceledException ex) {
            EndTxLog(txId, "RefreshSubscription", OperationResultStatus.Cancelled, sw.ElapsedMilliseconds, ex.Message);
            throw;
        } catch (Exception ex) {
            EndTxLog(txId, "RefreshSubscription",
                ex is OperationRecoveryException ore ? ore.Status : OperationResultStatus.FailedWithoutChange,
                sw.ElapsedMilliseconds, ex.Message);
            throw;
        } finally { UnregisterSubscriptionRefresh(id, linkedCts); }
    }
    private async Task CompensateActiveKernelUnlockedAsync(
        HydratedSubscription? fallbackSub, AppSettings s, bool wasSys, Exception primaryEx, string? jTxId,
        ManagedNodeOverride? pinOverride = null, bool useExplicitPin = false, Action? releaseInFlight = null) {
        Exception? recEx = null;
        using var recCts = CreateRecoveryCts(15_000);
        try {
            var targetSub = fallbackSub ?? (Store.ActiveSubId != null ? Store.GetSubscription(Store.ActiveSubId) : null);
            var enabledCustom = Store.ListCustomNodes().Where(static c => c.Enabled).ToList();
            if (BuildEffectiveProfile(targetSub, enabledCustom) == null) {
                if (IsCoreRunning) await CA(StopCoreUnlockedAsync(true));
                _applyTracker.MarkRolledBack(Msg("Change failed; core stopped because no active profile remains.",
                    "变更失败，因当前无有效配置已停止内核。"));
                if (jTxId != null) Try(() => Transactions.Complete(jTxId));
                releaseInFlight?.Invoke(); RefreshRecoverySummarySnapshot();
                RaiseStateChanged();
                return;
            }
            var (effPrev, builtPrev, snapPrev) = await CA(BuildPreparedCandidateConfigAsync(
                targetSub, s, candidatePinOverride: pinOverride, useExplicitPin: useExplicitPin,
                validateWithCore: false, ct: recCts.Token));
            await CA(ReloadOrRestartCandidateUnlockedAsync(
                effPrev, s, builtPrev, snapPrev, recCts.Token, wasSys, closeConns: true,
                candidatePinOverride: pinOverride, useExplicitPin: useExplicitPin, allowHotReloadWithPreserve: true,
                completePendingRecovery: false));
            _applyTracker.MarkRolledBack(Msg("Change failed and was rolled back to the previous configuration.",
                "变更应用失败，已回滚至原配置。"));
            if (jTxId != null) Try(() => Transactions.Complete(jTxId));
            releaseInFlight?.Invoke(); RefreshRecoverySummarySnapshot();
        } catch (Exception ex) { recEx = ex; }
        if (recEx != null) {
            if (jTxId != null) Try(() => Transactions.MarkRecoveryRequired(jTxId, recEx.Message));
            RuntimeState = CoreRuntimeState.Faulted;
            var errMsg = Msg(
                $"Change failed and restoring the previous configuration also failed: {recEx.Message}",
                $"变更失败，且恢复原配置时也失败：{recEx.Message}");
            _applyTracker.SetState(
                jTxId != null ? RuntimeConsistencyState.Unknown : RuntimeConsistencyState.RecoveryRequired, errMsg);
            releaseInFlight?.Invoke(); RefreshRecoverySummarySnapshot();
            RaiseStateChanged();
            throw new OperationRecoveryException(
                errMsg, OperationResultStatus.FailedWithRecoveryRequired, primaryEx, recEx);
        }
        RaiseStateChanged();
    }
    public async Task<HydratedSubscription> SaveRawSubscriptionContentAsync(
        string id, string rawContent, CancellationToken ct = default,
        string? expectedConfigHash = null, bool applyToRuntime = true) {
        var txId = BeginTxLog("SaveRawSubscription", id); var sw = Stopwatch.StartNew();
        try {
            var norm = SubscriptionService.NormalizeEditorLineEndings(rawContent);
            var parsed = await CA(Task.Run(() => SubscriptionService.ParseContent(norm), ct));
            RequireNodesOrProviders(parsed, "Edited content contains no supported nodes or proxy-providers.");
            var meta = Store.GetSubscriptionMetadata(id) ?? throw new KeyNotFoundException("Subscription not found.");
            if (expectedConfigHash != null && !Eq(meta.ConfigHash, expectedConfigHash))
                throw new ProfileVersionConflictException(id, Msg(
                    "Profile was updated in the background since you opened the editor. Click Save again to overwrite with your draft.",
                    "打开编辑器后配置已在后台更新。再次点击「保存」将以当前草稿覆盖，或关闭放弃。"));
            HydratedSubscription BuildCandidate(SubscriptionMetadata m) {
                var c = new HydratedSubscription();
                m.CopyMetadataTo(c);
                ApplyParsed(c, parsed, norm, NowMs());
                c.ClashProxyProviders = ProxyProviderValidator.NormalizeProxyProviders(c.ClashProxyProviders);
                c.ConfigHash = Fingerprints.ConfigFingerprint(c);
                return c;
            }
            if (Eq(Store.ActiveSubId, id) && ActiveOrIntended && applyToRuntime) {
                var savedLive = await CA(RunLifecycleAsync(async opCt => {
                    var liveMeta = Store.GetSubscriptionMetadata(id) ?? throw new KeyNotFoundException("Subscription not found.");
                    if (expectedConfigHash != null && !Eq(liveMeta.ConfigHash, expectedConfigHash))
                        throw new ProfileVersionConflictException(id, Msg(
                            "Profile was updated in the background since you opened the editor. Click Save again to overwrite with your draft.",
                            "打开编辑器后配置已在后台更新。再次点击「保存」将以当前草稿覆盖，或关闭放弃。"));
                    var cand = BuildCandidate(liveMeta);
                    if (!Eq(Store.ActiveSubId, id) || !ActiveOrIntended) {
                        if (Eq(Store.ActiveSubId, id))
                            await CA(BuildValidatedCandidateConfigAsync(cand, Cfg, validateWithCore: Core.ResolveBinaryPath() != null, ct: opCt));
                        if (!Store.TryRestoreSubscriptionContent(id, cand, out var p0, out var s0, replaceUserInfo: false))
                            throw new KeyNotFoundException("Subscription not found.");
                        if (p0 != null) Try(() => History.Save(p0));
                        MarkSavedPendingStartIfStopped(); RaiseStateChanged(); return s0!;
                    }
                    var s = Cfg;
                    var (effCand, builtCand, inputSnap) = await CA(BuildPreparedCandidateConfigAsync(
                        cand, s, validateWithCore: Core.ResolveBinaryPath() != null, isPreCommitCandidate: true, ct: opCt));
                    var wasSys = HasSysProxy;
                    var reqSeq = _applyTracker.NextRequestSeq();
                    var jRec = Transactions.Begin("SaveRawSubscription", id, liveMeta.ConfigHash, cand.ConfigHash,
                        "ApplyingExternal", previousRevision: liveMeta.ConfigHash, targetRevision: cand.ConfigHash,
                        requiresActiveProfile: true);
                    using var txScope = _recovery.TrackInFlight(jRec.TransactionId);
                    try {
                        ConfigApplyTicket appliedTicket;
                        try {
                            await CA(CancelAuxLanesAsync());
                            appliedTicket = await CA(ReloadOrRestartCandidateUnlockedAsync(
                                effCand, s, builtCand, inputSnap, opCt, null, closeConns: false,
                                reqSeq: reqSeq, confirmApplied: false));
                        } catch (Exception applyEx) {
                            if (!_shuttingDown) {
                                Try(() => Transactions.UpdatePhase(jRec.TransactionId, "RollingBack"));
                                await CA(CompensateActiveKernelUnlockedAsync(
                                    null, Cfg, wasSys, applyEx, jRec.TransactionId, releaseInFlight: txScope.Dispose));
                            } else Try(() => Transactions.Complete(jRec.TransactionId));
                            throw;
                        }
                        try {
                            if (expectedConfigHash != null && Store.GetSubscriptionMetadata(id) is { } curM
                                && !Eq(curM.ConfigHash, expectedConfigHash))
                                throw new ProfileVersionConflictException(id, Msg(
                                    "Profile was updated in the background since you opened the editor. "
                                    + "Click Save again to overwrite with your draft.",
                                    "打开编辑器后配置已在后台更新。再次点击「保存」将以当前草稿覆盖，或关闭放弃。"));
                            if (!Store.TryRestoreSubscriptionContent(id, cand, out var prev, out var saved, replaceUserInfo: false))
                                throw new KeyNotFoundException("Subscription not found.");
                            Try(() => Transactions.Complete(jRec.TransactionId));
                            txScope.Dispose();
                            _recovery.CompleteSupersededForExplicitOperation("SaveRawSubscription", id, jRec.TransactionId,
                                $"Superseded by verified raw save of '{id}'.", Log);
                            appliedTicket = appliedTicket with {
                                InputSnapshot = appliedTicket.InputSnapshot with { ProfileContentRevision = saved!.ContentRevision }
                            };
                            await CA(ConfirmAppliedTicketAsync(appliedTicket, completePendingRecovery: true, opCt));
                            if (prev != null) Try(() => History.Save(prev));
                            RaiseStateChanged();
                            return saved!;
                        } catch (Exception commitEx) {
                            if (!_shuttingDown) {
                                Try(() => Transactions.UpdatePhase(jRec.TransactionId, "RollingBack"));
                                await CA(CompensateActiveKernelUnlockedAsync(
                                    null, Cfg, wasSys, commitEx, jRec.TransactionId, releaseInFlight: txScope.Dispose));
                            } else Try(() => Transactions.Complete(jRec.TransactionId));
                            throw;
                        }
                    } finally { txScope.Dispose(); }
                }, ct));
                EndTxLog(txId, "SaveRawSubscription", OperationResultStatus.Succeeded, sw.ElapsedMilliseconds);
                return savedLive;
            }
            var next = BuildCandidate(meta);
            if (Eq(Store.ActiveSubId, id))
                await CA(BuildValidatedCandidateConfigAsync(next, Cfg, validateWithCore: Core.ResolveBinaryPath() != null, ct: ct));
            if (expectedConfigHash != null && Store.GetSubscriptionMetadata(id) is { } checkMeta
                && !Eq(checkMeta.ConfigHash, expectedConfigHash))
                throw new ProfileVersionConflictException(id, Msg(
                    "Profile was updated in the background since you opened the editor. Click Save again to overwrite with your draft.",
                    "打开编辑器后配置已在后台更新。再次点击「保存」将以当前草稿覆盖，或关闭放弃。"));
            if (!Store.TryRestoreSubscriptionContent(id, next, out var prevStopped, out var savedStopped, replaceUserInfo: false))
                throw new KeyNotFoundException("Subscription not found.");
            if (prevStopped != null) Try(() => History.Save(prevStopped));
            if (!ActiveOrIntended) MarkSavedPendingStartIfStopped();
            RaiseStateChanged();
            EndTxLog(txId, "SaveRawSubscription", OperationResultStatus.Succeeded, sw.ElapsedMilliseconds);
            return savedStopped!;
        } catch (Exception ex) {
            EndTxLog(txId, "SaveRawSubscription",
                ex is OperationRecoveryException ore ? ore.Status
                    : ex is OperationCanceledException ? OperationResultStatus.Cancelled : OperationResultStatus.FailedWithoutChange,
                sw.ElapsedMilliseconds, ex.Message);
            throw;
        }
    }
    public async Task RollbackSubscriptionAsync(string id, CancellationToken ct = default) {
        var txId = BeginTxLog("RollbackSubscription", id); var sw = Stopwatch.StartNew();
        try {
            var prev = History.Load(id) ?? throw new InvalidOperationException("No previous version is available.");
            var meta = Store.GetSubscriptionMetadata(id) ?? throw new KeyNotFoundException("Subscription not found.");
            if (Eq(Store.ActiveSubId, id)) {
                var cand = prev.Clone(true);
                meta.CopyMetadataTo(cand);
                cand.Format = prev.Format; cand.Nodes = prev.Nodes; cand.PolicyGroups = prev.PolicyGroups;
                cand.ClashRules = prev.ClashRules; cand.ClashRuleProviders = prev.ClashRuleProviders;
                cand.ClashProxyProviders = prev.ClashProxyProviders; cand.ClashHosts = prev.ClashHosts;
                cand.ClashDns = prev.ClashDns; cand.Raw = prev.Raw;
                await CA(BuildValidatedCandidateConfigAsync(cand, Cfg, validateWithCore: Core.ResolveBinaryPath() != null, ct: ct));
            }
            if (!Store.TryRestoreSubscriptionContent(id, prev, out var cur, out var saved))
                throw new KeyNotFoundException("Subscription not found.");
            var wasRun = Eq(Store.ActiveSubId, id) && ActiveOrIntended;
            await CA(ApplySubMutationOrRollbackAsync(id, saved!.ObjectGeneration, saved.ContentRevision, cur!, wasRun, ct));
            EndTxLog(txId, "RollbackSubscription", OperationResultStatus.Succeeded, sw.ElapsedMilliseconds);
        } catch (Exception ex) {
            EndTxLog(txId, "RollbackSubscription",
                ex is OperationRecoveryException ore ? ore.Status
                    : ex is OperationCanceledException ? OperationResultStatus.Cancelled : OperationResultStatus.FailedWithoutChange,
                sw.ElapsedMilliseconds, ex.Message);
            throw;
        }
    }
    public async Task ActivateSubscriptionAsync(string id, CancellationToken ct = default) {
        _ = Store.GetSubscriptionMetadata(id) ?? throw new KeyNotFoundException("Subscription not found.");
        await CA(RunLifecycleAsync(async opCt => {
            var txId = BeginTxLog("ActivateProfile", id); var sw = Stopwatch.StartNew();
            _ = Store.GetSubscriptionMetadata(id) ?? throw new KeyNotFoundException("Subscription not found.");
            var (prevId, prevPin, wasRun, wasSys) = (Store.ActiveSubId, Store.GetNodeOverride(), ActiveOrIntended, HasSysProxy);
            if (Eq(prevId, id)) {
                EndTxLog(txId, "ActivateProfile", OperationResultStatus.Succeeded, sw.ElapsedMilliseconds);
                return;
            }
            if (!wasRun) {
                Store.CommitProfileActivation(id);
                await CA(CancelAuxLanesAsync());
                MarkSavedPendingStartIfStopped();
                RaiseStateChanged();
                EndTxLog(txId, "ActivateProfile", OperationResultStatus.Succeeded, sw.ElapsedMilliseconds);
                return;
            }
            HydratedSubscription effB; BuiltCoreConfig builtB; ConfigInputSnapshot inputSnapB; AppSettings s;
            var pinForB = prevPin != null && HasText(prevPin.ProfileId) && Eq(prevPin.ProfileId, id) ? prevPin : null;
            try {
                var subB = Store.GetSubscription(id) ?? throw new KeyNotFoundException("Subscription not found.");
                s = Cfg;
                (effB, builtB, inputSnapB) = await CA(BuildPreparedCandidateConfigAsync(
                    subB, s, candidatePinOverride: pinForB, useExplicitPin: true,
                    validateWithCore: Core.ResolveBinaryPath() != null, isPreCommitCandidate: true, ct: opCt));
            } catch (Exception ex) {
                EndTxLog(txId, "ActivateProfile",
                    ex is OperationCanceledException ? OperationResultStatus.Cancelled : OperationResultStatus.FailedWithoutChange,
                    sw.ElapsedMilliseconds, ex.Message);
                throw;
            }
            var prevHash = prevId != null ? Store.GetSubscriptionMetadata(prevId)?.ConfigHash : null;
            var reqSeq = _applyTracker.NextRequestSeq();
            var jRec = Transactions.Begin("ActivateProfile", id, prevId, id, "ApplyingExternal",
                previousRevision: prevHash, targetRevision: effB.ConfigHash, requiresActiveProfile: true);
            using var txScope = _recovery.TrackInFlight(jRec.TransactionId);
            var storeCommitted = false;
            try {
                await CA(CancelAuxLanesAsync());
                var appliedTicket = await CA(ReloadOrRestartCandidateUnlockedAsync(
                    effB, s, builtB, inputSnapB, opCt, null, closeConns: true,
                    candidatePinOverride: pinForB, useExplicitPin: true, reqSeq: reqSeq, confirmApplied: false));
                opCt.ThrowIfCancellationRequested();
                Store.CommitProfileActivation(id);
                storeCommitted = true;
                Try(() => Transactions.Complete(jRec.TransactionId));
                txScope.Dispose();
                _recovery.CompleteSupersededForExplicitOperation("ActivateProfile", id, jRec.TransactionId,
                    $"Superseded by verified activation of '{id}'.", Log);
                await CA(ConfirmAppliedTicketAsync(appliedTicket, completePendingRecovery: true, opCt));
                RaiseStateChanged();
                EndTxLog(txId, "ActivateProfile", OperationResultStatus.Succeeded, sw.ElapsedMilliseconds);
            } catch (Exception primaryEx) {
                if (_shuttingDown) { Try(() => Transactions.Complete(jRec.TransactionId)); throw; }
                Try(() => Transactions.UpdatePhase(jRec.TransactionId, "RollingBack"));
                if (storeCommitted) {
                    Try(() => {
                        if (prevId == null || Store.GetSubscriptionMetadata(prevId) != null)
                            Store.CommitProfileActivation(prevId, clearIncompatibleOverride: false);
                        Store.SetNodeOverride(prevPin);
                    });
                }
                var curA = prevId != null ? Store.GetSubscription(prevId) : null;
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
        }, ct));
    }
    private static (List<PolicyGroup> Prep, List<PolicyGroup> Exp) BuildPreparedGroups(HydratedSubscription sub, AppSettings s) {
        var names = sub.Nodes.Where(IsCompat).Select(static n => n.Name).ToList();
        var prep = Pgn.PrepareSourcePolicyGroups(sub.PolicyGroups, names, [.. sub.ClashProxyProviders.Keys]);
        return (prep, Pgn.ApplySourceGroupSelections(prep, names, s.RuleGroupSelections));
    }
    public List<PolicyGroupViewItem> GetCachedPolicyGroupsView() =>
        GetEffectiveActiveProfile() is { } sub && Cfg is { UseBuiltinRules: false } s
            ? BuildPolicyGroupsViewCore(s, BuildPreparedGroups(sub, s), Core.IsRunning ? _lastProxyStates : null) : [];
    public async Task<List<PolicyGroupViewItem>> GetPolicyGroupsViewAsync(CancellationToken ct = default) {
        if (GetEffectiveActiveProfile() is not { } sub || Cfg is not { UseBuiltinRules: false } s) return [];
        var grp = BuildPreparedGroups(sub, s); IReadOnlyDictionary<string, ClashProxyState>? all = null;
        if (Core.IsRunning && grp.Exp.Count > 0) {
            if (await CA(Api.GetAllProxyStatesAsync(ct)) is { } fetched) all = _lastProxyStates = fetched;
            else {
                var eff = Ccb.BuildEffectiveOverrides(grp.Prep, s.RuleOverrides);
                var map = new Dictionary<string, ClashProxyState>(grp.Exp.Count, ScOrd);
                foreach (var g in grp.Exp)
                    if (eff.GetValueOrDefault(g.Name, "source") == "source"
                        && await CA(Api.GetProxyGroupAsync(g.Name, ct)) is { } live) map[g.Name] = live;
                all = map;
            }
        }
        return BuildPolicyGroupsViewCore(s, grp, all);
    }
    private List<PolicyGroupViewItem> BuildPolicyGroupsViewCore(
        AppSettings s, (List<PolicyGroup> Prep, List<PolicyGroup> Exp) grp, IReadOnlyDictionary<string, ClashProxyState>? all) {
        var eff = Ccb.BuildEffectiveOverrides(grp.Prep, s.RuleOverrides); var items = new List<PolicyGroupViewItem>(grp.Exp.Count);
        foreach (var g in grp.Exp) {
            var ov = eff.GetValueOrDefault(g.Name, "source");
            var defOut = g.Type == "relay" && g.Members.Count > 0 ? string.Join(" → ", g.Members)
                : !string.IsNullOrEmpty(g.Default) ? g.Default : g.Members.FirstOrDefault() ?? GAuto;
            var curOut = ResolveOvOut(ov, defOut)!;
            if (Core.IsRunning && ov == "source" && g.Type != "relay" && all != null && all.TryGetValue(g.Name, out var live)
                && !string.IsNullOrEmpty(live.Now)) curOut = live.Now;
            items.Add(new() { Name = g.Name, Type = g.Type, OverrideMode = ov,
                Selectable = g.Type == "select", CurrentOutbound = curOut, Choices = g.Members });
        }
        return items;
    }
    private async Task ApplyInitialPolicyGroupSelectionsAsync(
        HydratedSubscription prof, AppSettings s, BuiltCoreConfig built, CancellationToken ct) {
        var liveSelect = new HashSet<string>(ScOrd);
        if (!s.UseBuiltinRules && prof.PolicyGroups.Count > 0) {
            List<(string Group, string Target)> pending = [];
            foreach (var g in built.ExpandedGroups) {
                if (g.Type != "select") continue;
                var ov = built.EffectiveOverrides.GetValueOrDefault(g.Name, "source"); if (ov == "source") liveSelect.Add(g.Name);
                var first = g.Members.FirstOrDefault();
                var mapped = ResolveOvOut(ov, !string.IsNullOrEmpty(g.Default) ? g.Default : first);
                if (!string.IsNullOrEmpty(mapped) && !Eq(mapped, first)) pending.Add((g.Name, mapped));
            }
            if (pending.Count > 0) await CA(RunBoundedAsync(pending, 8, ct,
                async it => { await CA(SelectProxySafeAsync(it.Group, it.Target, ct, true)); return 0; }));
        }
        lock (_liveGroupsGate) _liveRoutedSelectGroups = liveSelect;
    }

    public Task SetPolicyGroupOverrideAsync(string groupName, string mode, CancellationToken ct = default) =>
        RunRoutingOrRestartAsync(async opCt => {
            opCt.ThrowIfCancellationRequested();
            var prevS = Cfg;
            var hadPrev = prevS.RuleOverrides.TryGetValue(groupName, out var prevMode);
            if (!ActiveOrIntended) {
                SetCfg(x => x.RuleOverrides[groupName] = mode);
                MarkSavedPendingStartIfStopped(); RaiseStateChanged(); return false;
            }
            bool isLive; lock (_liveGroupsGate) isLive = _liveRoutedSelectGroups.Contains(groupName);
            if (IsCoreRunning && isLive) {
                var (gen, revBefore) = (CurrentCoreGeneration, Store.SettingsRevision);
                var candS = prevS.Clone(); candS.RuleOverrides[groupName] = mode;
                var target = ResolveOvOut(mode, null) ?? ResolveSavedOutboundForPolicyGroup(groupName, candS);
                if (await CA(SelectProxySafeAsync(groupName, target, opCt, true))) {
                    opCt.ThrowIfCancellationRequested();
                    if (!IsSameRunningGeneration(gen)) return false;
                    try { SetCfg(x => x.RuleOverrides[groupName] = mode); }
                    catch {
                        if (!opCt.IsCancellationRequested && Store.SettingsRevision == revBefore && IsSameRunningGeneration(gen)) {
                            using var recCts = CreateRecoveryCts(5_000);
                            var prevTarget = ResolveOvOut(hadPrev ? prevMode! : "source", null)
                                ?? ResolveSavedOutboundForPolicyGroup(groupName, prevS);
                            await CA(TryAsync(() => SelectProxySafeAsync(groupName, prevTarget, recCts.Token, true)));
                        }
                        throw;
                    }
                    ConfirmLivePatch(gen, snap => snap.WithMutatedFields(
                        mutateSettings: x => { x.RuleOverrides[groupName] = mode; return x; }));
                    RaiseStateChanged(); return false;
                }
            }
            SetCfg(x => x.RuleOverrides[groupName] = mode);
            return true;
        }, ct);
    private string ResolveSavedOutboundForPolicyGroup(string groupName, AppSettings s) {
        if (GetEffectiveActiveProfile() is { } sub
            && BuildPreparedGroups(sub, s).Exp.FirstOrDefault(g => Eq(g.Name, groupName)) is { } m
            && (m.Default ?? m.Members.FirstOrDefault()) is { Length: > 0 } ch) return MapOut(ch);
        return s.RuleGroupSelections.TryGetValue(groupName, out var saved) && HasText(saved) ? MapOut(saved) : GAuto;
    }
    public Task SetPolicyGroupOutboundAsync(string groupName, string outbound, CancellationToken ct = default) =>
        RunRoutingOrRestartAsync(async opCt => {
            opCt.ThrowIfCancellationRequested();
            var prevS = Cfg;
            var hadPrev = prevS.RuleGroupSelections.TryGetValue(groupName, out var prevOut);
            if (!IsCoreRunning) {
                SetCfg(s => s.RuleGroupSelections[groupName] = outbound);
                if (_coreIntended) return true;
                MarkSavedPendingStartIfStopped(); RaiseStateChanged(); return false;
            }
            var (gen, revBefore) = (CurrentCoreGeneration, Store.SettingsRevision);
            var applied = await CA(SelectProxySafeAsync(groupName, MapOut(outbound), opCt, true));
            opCt.ThrowIfCancellationRequested();
            if (!applied) { SetCfg(s => s.RuleGroupSelections[groupName] = outbound); return true; }
            if (!IsSameRunningGeneration(gen)) return false;
            try { SetCfg(s => s.RuleGroupSelections[groupName] = outbound); }
            catch {
                if (!opCt.IsCancellationRequested && Store.SettingsRevision == revBefore && IsSameRunningGeneration(gen)) {
                    using var recCts = CreateRecoveryCts(5_000);
                    var revertOut = hadPrev && HasText(prevOut) ? MapOut(prevOut)
                        : ResolveSavedOutboundForPolicyGroup(groupName, prevS);
                    await CA(TryAsync(() => SelectProxySafeAsync(groupName, revertOut, recCts.Token, true)));
                }
                throw;
            }
            ConfirmLivePatch(gen, snap => snap.WithMutatedFields(
                mutateSettings: s => { s.RuleGroupSelections[groupName] = outbound; return s; }));
            RaiseStateChanged(); return false;
        }, ct, true);

    public async Task<LocalRuleRecord> SaveLocalRuleAsync(LocalRuleRecord record, CancellationToken ct = default) {
        var prev = HasText(record.Id) ? Store.ListLocalRules().FirstOrDefault(r => Eq(r.Id, record.Id)) : null;
        var saved = Store.SaveLocalRule(record);
        var (epochAfter, revAfter) = (Store.StoreEpoch, Store.LocalRulesRevision);
        if (!ActiveOrIntended) { MarkSavedPendingStartIfStopped(); RaiseStateChanged(); return saved; }
        try { await CA(RestartCoreIfRunningAsync(ct)); return saved; }
        catch (OperationSupersededException) { throw; }
        catch (OperationCanceledException) when (_shuttingDown) { throw; }
        catch (Exception primaryEx) {
            if (Store.StoreEpoch == epochAfter && Store.LocalRulesRevision == revAfter) {
                Try(() => { if (prev != null) Store.SaveLocalRule(prev); else Store.RemoveLocalRule(saved.Id); });
                await CA(RecoverRunningCoreAfterRollbackAsync(primaryEx, "local rule change"));
            } else RaiseStateChanged();
            throw;
        }
    }
    public async Task<bool> RemoveLocalRuleAsync(string id, CancellationToken ct = default) {
        if (Blank(id)) return false;
        var prev = Store.ListLocalRules().FirstOrDefault(r => Eq(r.Id, id));
        if (prev == null || !Store.RemoveLocalRule(id)) return false;
        var (epochAfter, revAfter) = (Store.StoreEpoch, Store.LocalRulesRevision);
        if (!ActiveOrIntended) { MarkSavedPendingStartIfStopped(); RaiseStateChanged(); return true; }
        try { await CA(RestartCoreIfRunningAsync(ct)); return true; }
        catch (OperationSupersededException) { throw; }
        catch (OperationCanceledException) when (_shuttingDown) { throw; }
        catch (Exception primaryEx) {
            if (Store.StoreEpoch == epochAfter && Store.LocalRulesRevision == revAfter) {
                Try(() => Store.SaveLocalRule(prev));
                await CA(RecoverRunningCoreAfterRollbackAsync(primaryEx, "local rule removal"));
            } else RaiseStateChanged();
            throw;
        }
    }
    public async Task<HydratedCustomRuleSet> SaveRemoteRuleSetAsync(HydratedCustomRuleSet crs, CancellationToken ct = default) {
        var prev = HasText(crs.Id) ? Store.GetCustomRuleSet(crs.Id) : null;
        var srcChanged = prev != null && (!Eq((prev.Url ?? "").Trim(), (crs.Url ?? "").Trim())
            || !Eq(LocalRulesEngine.NormalizeTarget(prev.Target), LocalRulesEngine.NormalizeTarget(crs.Target)));
        var saved = Store.SaveCustomRuleSet(crs);
        var epochAfter = Store.StoreEpoch;
        if (srcChanged) CancelCrsRefreshes(saved.Id);
        var affectsRuntime = saved.Enabled || prev?.Enabled == true;
        if (!ActiveOrIntended) { MarkSavedPendingStartIfStopped(); RaiseStateChanged(); return saved; }
        if (!affectsRuntime) { RaiseStateChanged(); return saved; }
        try { await CA(RestartCoreIfRunningAsync(ct)); return saved; }
        catch (OperationSupersededException) { throw; }
        catch (OperationCanceledException) when (_shuttingDown) { throw; }
        catch (Exception primaryEx) {
            var cur = Store.ListCustomRuleSets().FirstOrDefault(c => Eq(c.Id, saved.Id));
            if (Store.StoreEpoch == epochAfter && cur != null && cur.ObjectGeneration == saved.ObjectGeneration
                && cur.MetadataRevision == saved.MetadataRevision && cur.ContentRevision == saved.ContentRevision) {
                Try(() => { if (prev != null) Store.SaveCustomRuleSet(prev); else Store.RemoveCustomRuleSet(saved.Id); });
                await CA(RecoverRunningCoreAfterRollbackAsync(primaryEx, "remote rule-set save"));
            } else RaiseStateChanged();
            throw;
        }
    }
    public async Task<bool> RemoveRemoteRuleSetAsync(string id, CancellationToken ct = default) {
        if (Blank(id)) return false;
        var prev = Store.GetCustomRuleSet(id);
        var removed = Store.RemoveCustomRuleSet(id);
        var epochAfter = Store.StoreEpoch;
        CancelCrsRefreshes(id);
        if (!removed) return false;
        if (!ActiveOrIntended) { MarkSavedPendingStartIfStopped(); RaiseStateChanged(); return true; }
        if (prev?.Enabled != true) { RaiseStateChanged(); return true; }
        try { await CA(RestartCoreIfRunningAsync(ct)); return true; }
        catch (OperationSupersededException) { throw; }
        catch (OperationCanceledException) when (_shuttingDown) { throw; }
        catch (Exception primaryEx) {
            if (Store.StoreEpoch == epochAfter && Store.ListCustomRuleSets().All(c => !Eq(c.Id, id))) {
                Try(() => Store.SaveCustomRuleSet(prev));
                await CA(RecoverRunningCoreAfterRollbackAsync(primaryEx, "remote rule-set removal"));
            } else RaiseStateChanged();
            throw;
        }
    }
    public async Task<HydratedCustomRuleSet> AddRemoteRuleSetAsync(
        string? name, string url, string target, CancellationToken ct = default) {
        var rules = await CA(SubscriptionService.FetchRemoteRuleSetAsync(url, target, RunningProxyPort, ct));
        var host = Uri.TryCreate(url.Trim(), UriKind.Absolute, out var u) ? u.Host : "Remote Rule";
        var saved = Store.SaveCustomRuleSet(new() { Id = Guid.NewGuid().ToString(), Name = Blank(name) ? host : name.Trim(),
            Url = url.Trim(), Target = target, Enabled = true, Rules = rules, UpdatedAt = NowMs() });
        await CA(CommitMutationAsync(true, ct)); return saved;
    }
    public async Task RefreshRemoteRuleSetAsync(string id, CancellationToken ct = default) {
        if (Blank(id)) throw new KeyNotFoundException("Rule-set not found.");
        var txId = BeginTxLog("RefreshRemoteRuleSet", id); var sw = Stopwatch.StartNew();
        using var linkedCts = RegisterCrsRefresh(id, ct);
        var rct = linkedCts.Token;
        try {
            if (!Store.TryBeginCustomRuleSetRefresh(id, NowMs(), out var ticket))
                throw new KeyNotFoundException("Rule-set not found.");
            List<string> rules;
            try {
                rules = await CA(SubscriptionService.FetchRemoteRuleSetAsync(ticket.Url, ticket.Target, RunningProxyPort, rct));
            } catch (OperationCanceledException) when (rct.IsCancellationRequested) {
                throw;
            } catch (Exception err) {
                Store.TryCommitCustomRuleSetRefresh(in ticket, null, err.Message, 0, out _, out _, out _);
                throw;
            }
            if (!Store.TryCommitCustomRuleSetRefresh(in ticket, rules, null, NowMs(),
                out var status, out var prev, out var saved)) {
                throw status switch {
                    RefreshCommitStatus.Deleted or RefreshCommitStatus.Replaced =>
                        new KeyNotFoundException("Rule-set was deleted or replaced during update."),
                    RefreshCommitStatus.SourceChanged or RefreshCommitStatus.ContentSuperseded =>
                        new OperationSupersededException("remote-ruleset-refresh", rct),
                    _ => new InvalidOperationException($"Rule-set refresh commit failed ({status}).")
                };
            }
            try {
                if (!ActiveOrIntended) { MarkSavedPendingStartIfStopped(); RaiseStateChanged(); }
                else if (!saved!.Enabled) RaiseStateChanged();
                else {
                    try { await CA(RestartCoreIfRunningAsync(rct)); }
                    catch (OperationSupersededException) { throw; }
                    catch (OperationCanceledException) when (_shuttingDown) { throw; }
                    catch (Exception primaryEx) {
                        var rolled = Store.TryRollbackCustomRuleSetContent(
                            id, saved.ObjectGeneration, saved.ContentRevision, prev!, out _);
                        if (rolled) await CA(RecoverRunningCoreAfterRollbackAsync(primaryEx, "remote rule-set update"));
                        else RaiseStateChanged();
                        throw;
                    }
                }
            } finally { TrimIfDeepSleep(true); }
            EndTxLog(txId, "RefreshRemoteRuleSet", OperationResultStatus.Succeeded, sw.ElapsedMilliseconds);
        } catch (OperationSupersededException ex) {
            EndTxLog(txId, "RefreshRemoteRuleSet", OperationResultStatus.Superseded, sw.ElapsedMilliseconds, ex.Message);
            throw;
        } catch (OperationCanceledException ex) {
            EndTxLog(txId, "RefreshRemoteRuleSet", OperationResultStatus.Cancelled, sw.ElapsedMilliseconds, ex.Message);
            throw;
        } catch (Exception ex) {
            EndTxLog(txId, "RefreshRemoteRuleSet",
                ex is OperationRecoveryException ore ? ore.Status : OperationResultStatus.FailedWithoutChange,
                sw.ElapsedMilliseconds, ex.Message);
            throw;
        } finally { UnregisterCrsRefresh(id, linkedCts); }
    }
    public async Task<string> AddQuickLocalRuleAsync(
        string matchType, string rawValue, string target, CancellationToken ct = default) {
        var commit = Store.ApplyQuickLocalRule(matchType, rawValue, target, IsEn);
        if (commit.Plan.Changed) await CA(CommitMutationAsync(true, ct));
        return LocalRulesEngine.FormatQuickRuleSummary(
            commit.Plan.MatchType, commit.Plan.NormalizedValue, commit.Plan.Target, IsEn);
    }

    private void StartRuntimeLoops() {
        StopRuntimeLoops(); Api.ResetSessionTraffic(); var tok = (_runtimeLoopsCts = new CancellationTokenSource()).Token;
        (_dialSeq, _dialSupported) = (0, true);
        Volatile.Write(ref _lastSmartSweepTick, 0); Volatile.Write(ref _coreStartedMs, Environment.TickCount64);
        _lastPhysNetKey = SmartSelectionEngine.ComputeNetworkFingerprint();
        if (!_netAddrSub) Try(() => { NetworkChange.NetworkAddressChanged += OnNetworkAddressChanged; _netAddrSub = true; });
        var firstAuto = true;
        _ = Task.Run(() => RunTrafficLoopAsync(tok), tok);
        _ = Task.Run(() => RunPeriodicSweepAsync(150, GAuto, async (deep, off, maxB, ct) => {
            var full = firstAuto && !deep && !off; firstAuto = false;
            return await RunAutoSweepAsync(full, ct, maxB, off ? 2_400_000L : deep ? 900_000L : AutoNodeSelector.DefaultSampleTtlMs);
        }, run => !run ? 300_000 : _isDisplayOff ? 900_000 : _isDeepSleep ? (_isLowPower ? 300_000 : 180_000)
            : Store.SelectedNode == GAuto ? (_isLowPower ? 120_000 : 60_000) : 240_000, tok), tok);
        _ = Task.Run(() => RunPeriodicSweepAsync(300, GSmart, async (_, off, maxB, ct) => {
            var fail = await PollDialFeedbackOnceAsync(ct); var last = Volatile.Read(ref _lastSmartSweepTick);
            if (off && !fail && last != 0 && Environment.TickCount64 - last < 900_000) return false;
            if (!await RunSmartSweepAsync(last == 0, ct, maxB, last == 0 || fail ? 15_000 : 0)) return false;
            Volatile.Write(ref _lastSmartSweepTick, Environment.TickCount64); return true;
        }, run => !run ? 300_000 : _isDisplayOff ? 180_000 : Store.SelectedNode != GSmart ? 240_000
            : Smart.GetRecommendedSweepIntervalMs(Store.GetNodeOverride() != null) is var rec && _isDeepSleep
                ? (rec <= 30_000 ? 30_000 : Math.Max(rec, _isLowPower ? 300_000 : 180_000))
                : (_isLowPower && rec > 30_000 ? Math.Max(rec, 120_000) : rec), tok), tok);
    }
    private async Task RunPeriodicSweepAsync(int initMs, string group,
        Func<bool, bool, int?, CancellationToken, Task<bool>> sweep, Func<bool, int> delay, CancellationToken tok) =>
        await CA(TryAsync(async () => {
            await CA(Task.Delay(initMs, tok));
            while (!tok.IsCancellationRequested) {
                var (wake, deep, off) = (GetWakeTask(ref _sweepWake), _isDeepSleep, _isDisplayOff);
                var run = ShouldRunBackgroundSweep(deep, Store.SelectedNode, group);
                if (run) {
                    try {
                        if (await CA(sweep(deep, off, off ? 3 : deep ? 5 : null, tok)) && _isDeepSleep)
                            BackgroundSweepCompleted?.Invoke();
                    } catch (OperationCanceledException) when (tok.IsCancellationRequested) { break; } catch { }
                }
                using var dCts = CancellationTokenSource.CreateLinkedTokenSource(tok); var dl = Task.Delay(delay(run), dCts.Token);
                if (await CA(Task.WhenAny(wake, dl)) != dl) Try(dCts.Cancel); tok.ThrowIfCancellationRequested();
            }
        }));
    private Task RunTrafficLoopAsync(CancellationToken tok) => TryAsync(async () => {
        while (!tok.IsCancellationRequested) {
            var wake = GetWakeTask(ref _trafficWake);
            if (!ShouldStreamTrafficNow(Environment.TickCount64)) { await CA(wake.WaitAsync(tok)); continue; }
            using var sCts = CancellationTokenSource.CreateLinkedTokenSource(tok); Interlocked.Exchange(ref _activeTrafficCts, sCts);
            try {
                if (!ShouldStreamTrafficNow(Environment.TickCount64)) continue;
                if (NowMs() - Api.LastSessionTrafficSyncMs > 1_000)
                    await CA(TryAsync(() => Connections.GetSnapshotAsync(sCts.Token)));
                if (!ShouldStreamTrafficNow(Environment.TickCount64)) continue;
                await CA(Api.StreamTrafficAsync(sample => {
                    TrafficUpdated?.Invoke(sample); if (!ShouldStreamTrafficNow(Environment.TickCount64)) Try(sCts.Cancel);
                }, sCts.Token));
            } catch (OperationCanceledException) when (!tok.IsCancellationRequested) { }
            finally { Interlocked.CompareExchange(ref _activeTrafficCts, null, sCts); }
        }
    });
    private void StopRuntimeLoops() {
        _initReachDone = false; Interlocked.Increment(ref _recoverySeq); Interlocked.Exchange(ref _pendingPowerResume, 0);
        if (_netAddrSub) { _netAddrSub = false; Try(() => NetworkChange.NetworkAddressChanged -= OnNetworkAddressChanged); }
        CancelTrafficStream();
        if (Interlocked.Exchange(ref _runtimeLoopsCts, null) is { } old) { old.Cancel(); old.Dispose(); }
        _autoSelector.Reset();
    }

    internal bool HasPendingPowerResumeForTest => Volatile.Read(ref _pendingPowerResume) != 0;
    internal void AttachMockRunningCoreForTest(int apiPort, bool initTopology = false) {
        Api.Configure(apiPort, ""); _forceCoreRunningForTest = true;
        var gen = Interlocked.Increment(ref _coreGen);
        Interlocked.Exchange(ref _runtimeLoopsCts, new CancellationTokenSource());
        _lastPhysNetKey = SmartSelectionEngine.ComputeNetworkFingerprint();
        Volatile.Write(ref _coreStartedMs, Environment.TickCount64 - 10_000);
        RuntimeState = CoreRuntimeState.Running;
        var desired = CaptureCurrentDesiredSnapshot();
        var (stamped, _) = _applyTracker.SyncDesired(desired);
        var ticket = _applyTracker.CreateTicket(stamped, GetEffectiveActiveProfile(), gen);
        _applyTracker.TryConfirmApplied(ticket, gen, desired, IsEn, out _, out _);
        if (initTopology) _runningTopology = CaptureTopo(Cfg);
    }

    public void NotifySystemPowerResume() { if (!_shuttingDown && IsCoreRunning) ScheduleNetworkRecovery("system resume", true, 1800); }
    private void OnNetworkAddressChanged(object? _, EventArgs __)
        { if (!_shuttingDown && IsCoreRunning) ScheduleNetworkRecovery("network change", false, 1500); }
    internal static bool ShouldExecuteNetworkRecovery(
        bool isPowerResume, string previousPhysicalKey, string currentPhysicalKey,
        long nowMs, long coreStartedAtMs, long lastRecoveryCompletedAtMs) =>
        !(lastRecoveryCompletedAtMs > 0 && nowMs - lastRecoveryCompletedAtMs < 4_000)
        && (isPowerResume || (!(coreStartedAtMs > 0 && nowMs - coreStartedAtMs < 5_000)
            && HasText(currentPhysicalKey) && !Eq(previousPhysicalKey, currentPhysicalKey)));
    private void ScheduleNetworkRecovery(string reason, bool isPowerResume, int delayMs) =>
        _ = ScheduleNetworkRecoveryAsync(reason, isPowerResume, delayMs);
    internal Task ScheduleNetworkRecoveryAsync(string reason, bool isPowerResume, int delayMs) {
        var lct = LoopCt; if (lct.IsCancellationRequested) return Task.CompletedTask;
        var gen = CurrentCoreGeneration;
        if (isPowerResume) Interlocked.Exchange(ref _pendingPowerResume, 1);
        var seq = Interlocked.Increment(ref _recoverySeq);
        return Task.Run(() => TryAsync(async () => {
            if (delayMs > 0) await Task.Delay(delayMs, lct);
            if (!IsSameRunningGeneration(gen) || Volatile.Read(ref _recoverySeq) != seq) return;
            await _recoveryLock.WaitAsync(lct);
            try {
                if (!IsSameRunningGeneration(gen) || Operations.IsLaneBusy(CoreLifecycleLane)
                    || Volatile.Read(ref _recoverySeq) != seq) return;
                var (nowMs, curKey) = (Environment.TickCount64, SmartSelectionEngine.ComputeNetworkFingerprint());
                var effResume = isPowerResume || Volatile.Read(ref _pendingPowerResume) != 0;
                if (!ShouldExecuteNetworkRecovery(effResume, _lastPhysNetKey, curKey, nowMs,
                    Volatile.Read(ref _coreStartedMs), Volatile.Read(ref _lastRecoveryMs))) {
                    if (effResume) Interlocked.Exchange(ref _pendingPowerResume, 0);
                    return;
                }
                Interlocked.Exchange(ref _pendingPowerResume, 0);
                if (HasText(curKey)) _lastPhysNetKey = curKey; Volatile.Write(ref _lastRecoveryMs, nowMs);
                await TryAsync(() => Api.CloseAllConnectionsAsync(lct));
                if (!IsSameRunningGeneration(gen)) return;
                var dnsFlushed = await TryAsync(() => Api.FlushDnsCacheAsync(lct));
                if (!IsSameRunningGeneration(gen)) return;
                ResetLiveCaches();
                if (GetEffectiveActiveProfile() is { } sub) {
                    var compat = sub.Nodes.Where(IsCompat).ToList(); Smart.ActivateContext(sub.Id, Cfg.TestUrl, compat);
                    _activeSweepNodes = BuildMinimalSweepSnapshot(sub, compat); TrimIfDeepSleep(true);
                }
                var label = effResume ? "system resume" : reason;
                Log($"Recovered after {label}: closed stale connections{(dnsFlushed ? " and flushed DNS cache" : "")}.");
                var (sel, maxB) = (Store.SelectedNode, _isDeepSleep ? 5 : (int?)null);
                if (!_isDeepSleep || sel == GAuto) _ = Task.Run(() => RunAutoSweepAsync(!_isDeepSleep, lct, maxB), lct);
                if (sel == GSmart) _ = Task.Run(() => RunSmartSweepAsync(false, lct, maxB), lct);
                if (!_isDeepSleep && !_isDisplayOff) RaiseStateChanged();
            } finally { _recoveryLock.Release(); }
        }), lct);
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
        var pin = Store.GetNodeOverride(); if (pin == null || !Eq(pin.Group, expectedGroup)) return null;
        var wrongProf = !string.IsNullOrEmpty(pin.ProfileId) && pin.ProfileId != GetEffectiveActiveProfileId();
        if (wrongProf || !candidateNames.Contains(pin.Name)) {
            Store.SetNodeOverride(null); _overrideFailStreak = 0; RaiseStateChanged(); return null;
        }
        return pin;
    }
    private bool HoldOrReleaseOverride(bool probedAndFailed) {
        if (!probedAndFailed || ++_overrideFailStreak < 2) { if (!probedAndFailed) _overrideFailStreak = 0; return true; }
        Store.SetNodeOverride(null); _overrideFailStreak = 0; return false;
    }
    private async Task<bool> RunSweepGuardedAsync(CancellationToken ct, Func<List<ProxyNode>, long, Task> body, int waitMs = 0) {
        if (!IsCoreRunning || _shuttingDown || !await CA(_sweepLock.WaitAsync(waitMs, ct))) return false;
        var gen = CurrentCoreGeneration;
        try {
            if (!IsSameRunningGeneration(gen) || await CA(GetRoutableSweepNodesAsync(ct)) is not { Count: > 0 } nodes
                || !IsSameRunningGeneration(gen))
                return false;
            await CA(body(nodes, gen)); return IsSameRunningGeneration(gen);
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
            var now = NowMs(); _autoSelector.RecordSamples(res, now); if (force) _initReachDone = true;
            if (pin != null && res.FirstOrDefault(r => r.Name == pin.Name) is var pr
                && HoldOrReleaseOverride(pr.Name != null && pr.Delay == null)) { if (force) RaiseStateChanged(); return; }
            var chosen = _autoSelector.ChooseTargetNode(names, cur, now, sampleTtlMs: sampleTtlMs);
            if (!string.IsNullOrEmpty(chosen) && !Eq(chosen, cur) && IsSameRunningGeneration(gen)) {
                await CA(SelectProxySafeAsync(GAuto, chosen, ct)); if (!_isDeepSleep && !_isDisplayOff) RaiseStateChanged();
            } else if (force) RaiseStateChanged();
        }, force ? 15_000 : 0);
    internal Task<bool> RunSmartSweepAsync(bool force, CancellationToken ct, int? maxBatch = null, int waitMs = 0) =>
        RunSweepGuardedAsync(ct, async (nodes, gen) => {
            var s = Cfg;
            var smartNames = NodeRegionDetector.FilterSmartRegionMembers(nodes, [.. nodes.Select(static n => n.Name)], s.SmartRegions);
            var smartSet = smartNames.ToHashSet(ScOrd); var smartNodes = nodes.Where(n => smartSet.Contains(n.Name)).ToList();
            if (smartNodes.Count == 0) return;
            var grpNow = (await CA(Api.GetProxyGroupAsync(GSmart, ct)))?.Now;
            if (!IsSameRunningGeneration(gen)) return;
            var batch = Smart.SelectProbeBatch(smartNodes, grpNow, force, ref _smartCursor, maxBatch);
            var pin = ValidateActiveNodeOverride(GSmart, smartSet); if (pin != null && !batch.Contains(pin.Name)) batch.Add(pin.Name);
            var samples = await CA(ProbeDualBatchAsync(batch, s.TestUrl, 6, null, ct));
            if (!IsSameRunningGeneration(gen)) return;
            Smart.RecordSweep(samples);
            if (pin != null && samples.FirstOrDefault(x => x.Name == pin.Name) is var ps) {
                var failed = !string.IsNullOrEmpty(ps.Name) && ps.PrimaryDelayMs == null && ps.SecondaryDelayMs == null;
                if (HoldOrReleaseOverride(failed)) return;
            }
            var chosen = Smart.ChooseBestNode(smartNames, grpNow, batch.ToHashSet(ScOrd));
            var switched = !string.IsNullOrEmpty(chosen) && !Eq(chosen, grpNow) && IsSameRunningGeneration(gen)
                && await CA(SelectProxySafeAsync(GSmart, chosen, ct));
            if (switched || force || (!_isDeepSleep && !_isDisplayOff)) RaiseStateChanged();
        }, force ? 15_000 : waitMs);
    internal async Task<bool> PollDialFeedbackOnceAsync(CancellationToken ct) {
        if (!_dialSupported || !IsCoreRunning) return false;
        var gen = CurrentCoreGeneration;
        var sawFail = false;
        await CA(TryAsync(async () => {
            var resp = await CA(Api.GetDialFeedbackAsync(_dialSeq, ct));
            if (!IsSameRunningGeneration(gen)) return;
            if (resp == null) { _dialSupported = false; return; }
            _dialSeq = Math.Max(0, resp.Sequence);
            foreach (var ev in resp.Events ?? []) {
                if (ev.Group != GSmart || EqIc(ev.ErrorClass, "canceled")) continue;
                if (!ev.Success) sawFail = true;
                var kind = ev.Success ? "dialSuccess" : ev.ErrorClass == "soft-fail" ? "softFail" : "dialFailure";
                Smart.RecordHealthSignal(ev.Proxy, ev.Phase, kind, durationMs: ev.DurationMs);
            }
        }));
        return sawFail;
    }
    private void StartBackgroundSchedulers() {
        if (Interlocked.Exchange(ref _bgTimersCts, null) is { } old) { old.Cancel(); old.Dispose(); }
        var tok = (_bgTimersCts = new CancellationTokenSource()).Token;
        _ = Task.Run(() => TryAsync(async () => {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(60));
            while (await timer.WaitForNextTickAsync(tok)) {
                try {
                    var (dueSubs, dueCrs) = Store.GetDueAutoUpdateTargets(NowMs());
                    foreach (var (subId, subName) in dueSubs)
                        try { await RefreshSubscriptionAsync(subId, tok); }
                        catch (Exception ex) { Log($"Auto-update '{subName}' failed: {Toolbox.RedactForExport(ex.Message)}"); }
                    foreach (var crsId in dueCrs) await TryAsync(() => RefreshRemoteRuleSetAsync(crsId, tok));
                } catch (OperationCanceledException) when (tok.IsCancellationRequested) { break; }
                catch (Exception ex) { Log($"Background auto-updater error: {Toolbox.RedactForExport(ex.Message)}"); }
            }
        }), tok);
        _ = Task.Run(() => TryAsync(async () => {
            await Task.Delay(TimeSpan.FromSeconds(30), tok); if (_shuttingDown) return;
            var ((geoUpd, geoAtt), now) = (Store.GetGeoTimestamps(), NowMs());
            if (geoUpd == 0 && Core.EnsureAndCheckGeoData()) Store.SetGeoTimestamps(updatedAt: geoUpd = now);
            if (now - geoUpd >= 7L * 86400 * 1000 && now - geoAtt >= 6L * 3600 * 1000)
                { await UpdateGeoDataSafelyAsync(null, tok); TrimIfDeepSleep(true); }
        }), tok);
    }
    private void OnCoreUnexpectedExit(int code) {
        var exitGen = Volatile.Read(ref _coreGen);
        bool IsStale() => _shuttingDown || Volatile.Read(ref _coreGen) != exitGen || Core.IsRunning;
        _ = Task.Run(async () => {
            if (_shuttingDown) return;
            bool wasSys = false; var attempt = 0;
            try {
                using (await Operations.AcquireExclusiveGuardAsync(CoreLifecycleLane, ct: Operations.ShutdownToken)) {
                    if (IsStale()) return;
                    RuntimeState = CoreRuntimeState.Faulted; ClearAppliedState();
                    wasSys = HasSysProxy; await TeardownStoppedAsync(false); var now = NowMs();
                    lock (_crashLock) {
                        while (_crashTimestamps.Count > 0 && now - _crashTimestamps.Peek() > 120_000) _crashTimestamps.Dequeue();
                        if (_crashTimestamps.Count < 3) { _crashTimestamps.Enqueue(now); attempt = _crashTimestamps.Count; }
                    }
                }
            } catch (OperationCanceledException) { return; }
            RaiseStateChanged();
            if (attempt <= 0) {
                _coreIntended = false;
                RuntimeState = CoreRuntimeState.Faulted;
                var msg = Msg($"Core stopped unexpectedly (code {code}); auto-restart paused after repeated crashes.",
                    $"内核意外停止（退出码 {code}），连续异常已暂停自动重启。");
                _applyTracker.SetState(RuntimeConsistencyState.RecoveryRequired, msg);
                RaiseToast(msg, true);
                RaiseStateChanged(); return;
            }
            var backoff = attempt switch { 1 => 1500, 2 => 3000, _ => 6000 };
            Log($"Core exited unexpectedly (code {code}); scheduling auto-recovery {attempt}/3 in {backoff}ms.");
            RaiseToast(Msg($"Core stopped unexpectedly (code {code}); recovering automatically ({attempt}/3)...",
                $"内核意外停止（退出码 {code}），正在自动恢复（{attempt}/3）..."), true);
            try { await Task.Delay(backoff, Operations.ShutdownToken); } catch (OperationCanceledException) { return; }
            if (_shuttingDown || Volatile.Read(ref _coreGen) != exitGen) return;
            try {
                using var guard = await Operations.AcquireCancellableGuardAsync(CoreLifecycleLane, ct: Operations.ShutdownToken);
                if (IsStale()) return;
                RuntimeState = CoreRuntimeState.Recovering;
                await StartCoreUnlockedAsync(guard?.Token ?? Operations.ShutdownToken, wasSys);
                Log($"Auto-recovery attempt {attempt}/3 succeeded.");
                RaiseToast(Msg("Core recovered automatically.", "内核已自动恢复运行。"), false);
            } catch (OperationCanceledException) { } catch (Exception ex) {
                _coreIntended = false;
                RuntimeState = CoreRuntimeState.Faulted;
                _applyTracker.SetState(RuntimeConsistencyState.RecoveryRequired, ex.Message);
                Log($"Auto-recovery attempt {attempt}/3 failed: {Toolbox.RedactForExport(ex.Message)}");
                RaiseToast(Msg($"Core auto-recovery failed: {ex.Message}", $"内核自动恢复失败：{ex.Message}"), true); RaiseStateChanged();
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
        _shuttingDown = true; SystemProxy.BeginShutdown(); SystemProxy.RestoreSyncIfOursEmergency(!isCrash);
        Core.EmergencyKillSync(); Try(() => Volatile.Read(ref _smart)?.Flush()); if (!isCrash) Fu.TryDelete(SessionPath);
    }
    public async Task ShutdownAsync() {
        (_shuttingDown, _coreIntended, _forceCoreRunningForTest) = (true, false, false);
        CancelSubscriptionRefreshes();
        CancelCrsRefreshes();
        await CA(Operations.BeginShutdownAsync());
        if (Interlocked.Exchange(ref _bgTimersCts, null) is { } oldBg) { await CA(TryAsync(oldBg.CancelAsync)); oldBg.Dispose(); }
        StopRuntimeLoops(); SystemProxy.BeginShutdown();
        using var guard = await CA(TryAsync(() => Operations.AcquireExclusiveGuardAsync(CoreLifecycleLane, true, 5000)));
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
        await CA(Core.StopAsync()); await CA(Core.ShutdownHelperAsync());
        RuntimeState = CoreRuntimeState.Stopped; ClearAppliedState();
        Volatile.Read(ref _smart)?.Flush(); Fu.TryDelete(SessionPath);
    }

    public void RaiseStateChanged() => StateChanged?.Invoke();
    public void RaiseToast(string msg, bool isError) => ToastRequested?.Invoke(msg, isError);
    public ReleaseNotesEntry? PeekPendingWhatsNew() {
        var (cur, last, has) = (AppVersion, Store.GetLastSeenAppVersion(), File.Exists(WhatsNewPath));
        if (ReleaseNotesCatalog.TryResolvePendingWhatsNew(cur, last, Store.HadExistingConfigOnLoad, has, out var entry)) return entry;
        if (has) Fu.TryDelete(WhatsNewPath); if (!Eq(last, cur)) Store.SetLastSeenAppVersion(cur); return null;
    }
    public void AcknowledgeWhatsNew(string? version = null) {
        Fu.TryDelete(WhatsNewPath); var cur = AppVersion;
        Store.SetLastSeenAppVersion(Blank(version) || UpdateService.CompareVersionTags(cur, version) > 0 ? cur : version);
    }
    public void Dispose() { ShutdownAsync().GetAwaiter().GetResult(); Operations.Dispose(); SystemProxy.Dispose(); Api.Dispose(); Core.Dispose(); }
}
