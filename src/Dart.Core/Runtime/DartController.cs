using System.Net.NetworkInformation;
using System.Net.Sockets;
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

    private readonly SemaphoreSlim _sweepLock = new(1, 1), _recoveryLock = new(1, 1);
    private readonly Lock _crashLock = new(), _smartLock = new(), _wakeGate = new(), _liveGroupsGate = new();
    private readonly Lock _subRefreshGate = new();
    private readonly Dictionary<string, List<CancellationTokenSource>> _subRefreshTokens = new(ScOrd);
    private readonly Queue<long> _crashTimestamps = new(); private readonly AutoNodeSelector _autoSelector = new();
    private readonly string? _customDataDir; private SmartSelectionEngine? _smart; private RunningCoreTopology? _runningTopology;
    private CancellationTokenSource? _runtimeLoopsCts, _bgTimersCts, _activeTrafficCts;
    private volatile ActiveSweepNodesSnapshot? _activeSweepNodes;
    private volatile bool _isDeepSleep, _isDisplayOff, _isLowPower, _systemProxyOn, _intendedSysProxy, _coreIntended;
    private volatile bool _shuttingDown, _netAddrSub, _fallbackDirty, _initReachDone;
    private long _transientTrafficUntil, _lastSmartSweepTick, _coreGen, _coreStartedMs, _recoverySeq, _lastRecoveryMs;
    private long _dialSeq, _lastCoreCheckTick = -1; private TaskCompletionSource _trafficWake = WakeTcs(), _sweepWake = WakeTcs();
    private string _lastPhysNetKey = "", _cachedBaseNodesKey = "", _cachedNodesKey = "";
    private HashSet<string> _liveRoutedSelectGroups = new(ScOrd);
    private int _smartCursor, _overrideFailStreak, _coreCheckInFlight, _prewarmInFlight, _pendingPowerResume;
    private bool _dialSupported = true, _lastCoreCheckProxy, _lastCoreCheckOk, _coreCheckDelayed, _forceCoreRunningForTest;
    private volatile string? _detectedCoreUpdate; private List<ProxyNode>? _cachedBaseNodes, _cachedNodes;
    private volatile IReadOnlyDictionary<string, ClashProxyState>? _lastProxyStates;

    public CoreRuntimeStatus? LastRuntimeStatus { get; private set; }
    public DnsRecordsSnapshot? LastDnsSnapshot { get; set; }
    public bool IsCustomDataDirectory => HasText(_customDataDir); public OperationCoordinator Operations { get; } = new();
    public AppStore Store { get; } public ProfileHistoryStore History { get; } public BackupService Backups { get; }
    public CoreManager Core { get; } public ClashApiClient Api { get; } = new(); public ConnectionSnapshotService Connections { get; }
    public SystemProxyService SystemProxy { get; } public UwpLoopbackService Uwp { get; } = new();
    public ProcessDiscoveryService Processes { get; } = new(); public UpdateService Updates { get; }
    public ToolboxService Toolbox { get; }
    public bool IsBackgroundDeepSleep => _isDeepSleep; public bool IsDisplayOff => _isDisplayOff;
    public bool IsLowPowerState => _isLowPower; public SmartSelectionEngine Smart => Volatile.Read(ref _smart) ?? InitSmartEngine();
    public event Action? StateChanged; public event Action<TrafficSample>? TrafficUpdated;
    public event Action<LogEntry>? LogAdded; public event Action<string, bool>? ToastRequested;
    public event Action? BackgroundSweepCompleted; public event Action? BackgroundMemoryReclaimRequested;

    public DartController(string? customDataDir = null, string? bundledBinDirectory = null) {
        _customDataDir = Blank(customDataDir) ? null : Path.GetFullPath(customDataDir);
        Store = new(_customDataDir); History = new(Store.RootDirectory); Backups = new(Store, History);
        Core = new(Store, bundledBinDirectory); Connections = new(Api); SystemProxy = new(Store);
        Updates = new(Store, Core); Toolbox = new(Store, Core, Api, BuildCurrentConfigInternalAsync);
        Core.LogAdded += entry => LogAdded?.Invoke(entry); Core.UnexpectedExit += OnCoreUnexpectedExit;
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

    public async Task PrewarmLiveViewCachesAsync(CancellationToken ct = default) {
        if (!Core.IsRunning || Interlocked.CompareExchange(ref _prewarmInFlight, 1, 0) != 0) return;
        try {
            if (_cachedNodes == null) await CA(TryAsync(() => GetAllDisplayNodesAsync(ct)));
            if (Core.IsRunning && LastDnsSnapshot == null) LastDnsSnapshot = await CA(TryAsync(() => Api.GetDnsRecordsAsync(ct)));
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
        if (!restart || !ActiveOrIntended) { RaiseStateChanged(); return; }
        if (stopIfNoActive && GetEffectiveActiveProfile() == null) await CA(StopCoreAsync(true, ct));
        else await CA(RestartCoreIfRunningAsync(ct));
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
    private async Task<T> RunWithRevertAsync<T>(Action revert, bool wasRun, bool wasSys, Func<Task<T>> body) {
        try { return await CA(body()); } catch (OperationCanceledException) { throw; } catch {
            revert();
            if (wasRun && !Core.IsRunning && !_shuttingDown) await CA(TryAsync(() => StartCoreUnlockedAsync(default, wasSys)));
            RaiseStateChanged(); throw;
        }
    }
    private async Task<bool> PatchLiveOrRestartAsync(bool canPatch, bool changed, Func<Task> patch, CancellationToken ct) {
        var hot = false;
        if (canPatch) {
            try { await CA(patch()); hot = true; } catch (OperationCanceledException) { throw; }
            catch when (changed) { await CA(RestartCoreIfRunningAsync(ct)); return false; } catch { }
        }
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
    private async Task<(HydratedSubscription Prof, BuiltCoreConfig Built)> BuildValidatedConfigAsync(CancellationToken ct) {
        var res = await CA(BuildCurrentConfigInternalAsync()); ct.ThrowIfCancellationRequested();
        var miss = ProxyProviderValidator.FindUnavailableProviderFiles(res.Profile.ClashProxyProviders, Core.CoreDataDirectory);
        return miss.Count == 0 ? res
            : throw new FileNotFoundException($"Profile references missing local proxy-provider file(s): {string.Join(", ", miss)}");
    }

    public (int Reachable, int Total, bool Ready) GetAvailableNodesSummary(IReadOnlyList<ProxyNode> allNodes, bool running) {
        var total = allNodes.Count; if (!running || total == 0) return (0, total, false);
        int routable = 0, probed = 0, reachable = 0;
        foreach (var n in allNodes) {
            var has = Api.TryGetSessionDelay(n.Name, out var d); if (has && d is > 0) reachable++;
            if (IsRoutable(n)) { routable++; if (has) probed++; }
        }
        return (reachable, total, _initReachDone || (routable > 0 && probed >= routable));
    }

    public async Task InitializeOnStartupAsync() {
        WriteSessionMarker(); var s = Cfg; Api.Configure(s.ClashApiPort, Core.ClashApiSecret);
        await CA(SystemProxy.HealStaleProxyOnBootAsync());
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

    public async Task<CoreRuntimeStatus> GetRuntimeStatusAsync(bool queryAllGroups = false, CancellationToken ct = default) {
        var (s, bin, running) = (Cfg, Core.ResolveBinaryPath(), Core.IsRunning);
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
        return LastRuntimeStatus = new() {
            Running = running, SystemProxyOn = _systemProxyOn, TunOn = running && s.EnableTun, CoreInstalled = hasFletch,
            CoreVersion = ver, CoreBinaryPath = bin, KernelSmart = hasFletch, KernelSmartMode = hasFletch, GeodataBackend = geoBk,
            FgdGeositeCategories = fgdGs, FgdGeoipCategories = fgdGi, ClashMode = s.ClashMode, Selected = sel, ResolvedNode = resolved,
            AutoNow = autoNow, SmartNow = smartNow, FallbackNow = fbNow, NodeOverride = Store.GetNodeOverride(),
            ActiveProfileId = Store.GetSubscriptionMetadata(Store.ActiveSubId)?.Id
                ?? (Store.HasEnabledCustomNodes() ? CustomOnlyProfileId : null)
        };
    }

    public Task StartCoreAsync(CancellationToken ct = default) => RunLifecycleAsync(opCt => StartCoreUnlockedAsync(opCt), ct);
    private async Task StartCoreUnlockedAsync(CancellationToken ct, bool? preserveSysProxy = null) {
        if (_shuttingDown) return; ct.ThrowIfCancellationRequested(); var prevIntended = _coreIntended; _coreIntended = true;
        try {
            var (s, (prof, built)) = (Cfg, await CA(BuildValidatedConfigAsync(ct)));
            Api.Configure(s.ClashApiPort, Core.ClashApiSecret); Api.ClearDelayCaches(); Connections.Invalidate();
            Interlocked.Increment(ref _coreGen);
            await CA(Core.StartAsync(built.Yaml, s.MixedPort, s.ClashApiPort, s.EnableTun, Api, ct));
            (_runningTopology, _fallbackDirty) = (CaptureTopo(s), false);
            await CA(ApplyInitialPolicyGroupSelectionsAsync(prof, s, built, ct));
            await CA(ApplyRunningProfileContextAsync(prof, s, ct));
            if (_shuttingDown || ct.IsCancellationRequested) {
                await CA(Core.StopAsync());
                if (_systemProxyOn) await CA(ToggleSysProxyAsync(false, 0, false, default));
                (_runningTopology, _coreIntended) = (null, !_shuttingDown && prevIntended);
                ct.ThrowIfCancellationRequested(); return;
            }
            Store.LastRunning = true;
            var wantSys = _intendedSysProxy = !s.EnableTun && (preserveSysProxy ?? s.AutoSetSystemProxy);
            if (wantSys || _systemProxyOn) await CA(ToggleSysProxyAsync(wantSys, s.MixedPort, false, ct));
            if (s.EnableTun) TunAdapterService.FlushDnsAndNotifyBrowsers(true);
            TrimIfDeepSleep(false); StartRuntimeLoops(); RaiseStateChanged();
        } catch {
            if (!Core.IsRunning) {
                _coreIntended = prevIntended;
                if (_systemProxyOn) await CA(TryAsync(() => ToggleSysProxyAsync(false, 0, false, default)));
            }
            throw;
        }
    }
    private ActiveSweepNodesSnapshot BuildMinimalSweepSnapshot(HydratedSubscription prof, List<ProxyNode> compat) => new(prof.Id,
        [.. SelectRoutable(compat).Select(static n => new ProxyNode { Name = n.Name, Type = n.Type, Server = n.Server,
            Port = n.Port, ProviderName = n.ProviderName })], prof.ClashProxyProviders.Count > 0);
    private async Task ApplyRunningProfileContextAsync(HydratedSubscription prof, AppSettings s, CancellationToken ct) {
        Smart.SetMode(s.SmartMode); var active = prof.Nodes.Where(IsCompat).ToList();
        Smart.ActivateContext(prof.Id, s.TestUrl, active);
        var snap = _activeSweepNodes = BuildMinimalSweepSnapshot(prof, active); var min = snap.RoutableNodes;
        var pin = Store.GetNodeOverride() is { } p && p.ProfileId == prof.Id ? p : null;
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
    private async Task<bool> TryHotReloadUnlockedAsync(CancellationToken ct, bool closeConns = false) {
        if (_shuttingDown || !IsCoreRunning || _runningTopology == null) return false;
        var s = Cfg; if (_runningTopology != CaptureTopo(s)) return false;
        var (prof, built) = await CA(BuildValidatedConfigAsync(ct));
        if (Core.IsRunningViaHelper && prof.ClashProxyProviders.Values.Any(static r =>
            r != null && r.TryGetValue("type", out var t) && t.ValueKind == JsonValueKind.String && EqIc(t.GetString(), "file")))
            return false;
        Try(() => Fu.WriteTextAtomic(Core.ConfigYamlPath, built.Yaml));
        if (Core.IsRunningViaHelper) await CA(TryAsync(() => Core.SyncElevatedConfigAsync(ct)));
        bool reloaded;
        try { reloaded = await CA(Api.ReloadConfigsAsync(built.Yaml, ct)); } catch (OperationCanceledException) { throw; }
        catch (Exception ex) { Log($"Hot config reload fell back to restart: {ex.Message}"); return false; }
        if (!reloaded) return false; ResetLiveCaches(); _fallbackDirty = false;
        if (closeConns) await CA(TryAsync(() => Api.CloseAllConnectionsAsync(ct)));
        await CA(ApplyInitialPolicyGroupSelectionsAsync(prof, s, built, ct));
        await CA(ApplyRunningProfileContextAsync(prof, s, ct)); TrimIfDeepSleep(false);
        if (!_isDeepSleep) { var lct = LoopCt; _ = Task.Run(() => RunAutoSweepAsync(true, lct), lct); }
        RaiseStateChanged(); return true;
    }
    private async Task ReloadOrRestartUnlockedAsync(CancellationToken opCt, bool? preserveSysProxy = null, bool closeConns = false) {
        if (preserveSysProxy == null && await CA(TryHotReloadUnlockedAsync(opCt, closeConns))) return;
        var wasSys = preserveSysProxy ?? HasSysProxy;
        await CA(StopCoreUnlockedAsync(false, keepSysProxyForHandover: Cfg.EnableTun && _systemProxyOn));
        opCt.ThrowIfCancellationRequested(); await CA(StartCoreUnlockedAsync(opCt, wasSys));
    }
    public Task StopCoreAsync(bool rememberStopped = true, CancellationToken ct = default) =>
        Operations.RunExclusiveAsync(CoreLifecycleLane, async _ => {
            await CA(CancelAuxLanesAsync()); await CA(StopCoreUnlockedAsync(rememberStopped));
        }, cancelInFlight: true, linkShutdown: false, ct: ct);
    private async Task StopCoreUnlockedAsync(bool rememberStopped, bool keepSysProxyForHandover = false) {
        if (rememberStopped) (_coreIntended, _intendedSysProxy) = (false, false);
        await CA(TeardownStoppedAsync(true, !rememberStopped && keepSysProxyForHandover)); await CA(Core.StopAsync());
        if (rememberStopped) Store.LastRunning = false; RaiseStateChanged();
    }
    public Task RestartCoreIfRunningAsync(CancellationToken ct = default, bool? preserveSystemProxy = null) =>
        _shuttingDown ? Task.CompletedTask : RunLifecycleAsync(async opCt => {
            if (_shuttingDown || !ActiveOrIntended) return; await CA(Operations.CancelLaneAsync(ProbeAndTestLane));
            await CA(ReloadOrRestartUnlockedAsync(opCt, preserveSystemProxy));
        }, ct);
    public string? GetEffectiveActiveProfileId() => Store.ActiveSubId ?? (Store.HasEnabledCustomNodes() ? CustomOnlyProfileId : null);

    public HydratedSubscription? GetEffectiveActiveProfile() {
        var baseSub = Store.GetSubscription(Store.ActiveSubId);
        var custom = Store.ListCustomNodes().Where(static c => c.Enabled).ToList(); if (custom.Count == 0) return baseSub;
        var cap = custom.Count + (baseSub?.Nodes.Count ?? 0);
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
        var customNodes = new List<ProxyNode>(custom.Count);
        foreach (var rec in custom) {
            var cn = rec.Node.Clone(); cn.CustomNodeId = rec.Id; var fb = $"{cn.Type.ToUpperInvariant()} {cn.Server}:{cn.Port}";
            cn.Name = Ccb.AllocateUniqueNodeName(Blank(cn.Name) ? fb : cn.Name, used, nextSfx); customNodes.Add(cn);
        }
        if (baseSub == null) return new() {
            Id = CustomOnlyProfileId, Name = Msg("Custom Nodes", "自定义节点"), Format = "custom",
            UpdatedAt = custom.Max(static c => c.UpdatedAt), Nodes = customNodes
        };
        List<ProxyNode> nodes = [.. customNodes, .. subNodes!];
        var merged = new HydratedSubscription {
            Nodes = nodes, PolicyGroups = baseSub.PolicyGroups, ClashRules = baseSub.ClashRules,
            ClashRuleProviders = baseSub.ClashRuleProviders, ClashProxyProviders = baseSub.ClashProxyProviders,
            ClashHosts = baseSub.ClashHosts, ClashDns = baseSub.ClashDns, Raw = baseSub.Raw
        }; baseSub.CopyMetadataTo(merged); return merged;
    }

    public Task<(HydratedSubscription Profile, BuiltCoreConfig Built)> BuildCurrentConfigInternalAsync() {
        var prof = GetEffectiveActiveProfile() ?? throw new InvalidOperationException(Msg(
            "Please import a subscription profile or add a custom node first.", "请先导入订阅配置或添加自定义节点。"));
        var (s, hasGeo) = (Cfg, Core.EnsureAndCheckGeoData());
        if (s.BlockQuic && !hasGeo) Log("BlockQuic skipped because GeoData (fletch.fgd) is missing.");
        var extra = new List<string>(LocalRulesEngine.BuildRuleLines(Store.ListLocalRules()));
        foreach (var crs in Store.GetAllHydratedCustomRuleSets(true)) if (crs.Rules.Count > 0) extra.AddRange(crs.Rules);
        var built = Ccb.Build(prof, new() {
            Settings = s, Selected = Store.SelectedNode, ClashApiSecret = Core.ClashApiSecret,
            KernelSmart = true, KernelSmartMode = true, HasGeoData = hasGeo, ExtraRules = extra
        });
        if (built.IncompatibleNodes > 0) Log($"Fletch compatibility filter skipped {built.IncompatibleNodes} unsupported node(s) "
            + $"({Ccb.FormatCompatibilityReasonSummary(built.IncompatibleReasons, true)}).");
        return Task.FromResult((prof, built));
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
        var (norm, prev) = (NormalizeLogLevel(rawLevel), Cfg.LogLevel); SetCfg(s => s.LogLevel = norm);
        return PatchLiveOrRestartAsync(Core.IsRunning, !EqIc(prev, norm), async () => {
            await CA(Api.PatchLogLevelAsync(ToKernelLogLevel(norm), ct)); Log($"Core log level switched to {norm} (live).");
        }, ct);
    }
    public Task<bool> SetTunMtuAsync(int rawMtu, CancellationToken ct = default) {
        var (norm, prev) = (NormalizeTunMtu(rawMtu), NormalizeTunMtu(Cfg.TunMtu)); var s = SetCfg(x => x.TunMtu = norm);
        return PatchLiveOrRestartAsync(Core.IsRunning && s.EnableTun, prev != norm, async () => {
            await CA(Api.PatchTunMtuAsync(norm, ct));
            if (_runningTopology != null) _runningTopology = _runningTopology with { Mtu = norm };
            Log($"TUN MTU switched to {norm} (live).");
        }, ct);
    }
    public Task SetTunStackAsync(string rawStack, CancellationToken ct = default) {
        var (norm, prev) = (NormalizeTunStack(rawStack), NormalizeTunStack(Cfg.TunStack));
        return CommitMutationAsync(SetCfg(x => x.TunStack = norm).EnableTun && !EqIc(prev, norm), ct);
    }
    private async Task<T> RunGuardedCommitAsync<T>(
        string label, bool alwaysRaise, Func<Func<Task>, Func<Task>, Task<T>> run, CancellationToken ct) {
        IDisposable? guard = null; bool stopped = false, wasSys = HasSysProxy;
        async Task Acquire() => guard ??= await CA(Operations.AcquireExclusiveGuardAsync(CoreLifecycleLane, true, ct: ct));
        async Task StopForCommit() { await CA(Acquire()); wasSys = HasSysProxy; await CA(StopCoreUnlockedAsync(false)); stopped = true; }
        try { return await CA(run(Acquire, StopForCommit)); } finally {
            if (guard != null) {
                try {
                    if (stopped && !_shuttingDown) await CA(StartCoreUnlockedAsync(default, wasSys));
                    else if (!alwaysRaise) RaiseStateChanged();
                } catch (Exception ex) { Log($"Failed to restart core after {label}: {ex.Message}"); } finally { guard.Dispose(); }
            }
            if (alwaysRaise) RaiseStateChanged();
        }
    }
    public Task UpdateGeoDataSafelyAsync(IProgress<double>? progress = null, CancellationToken ct = default) =>
        RunGuardedCommitAsync("GeoData update", false, async (acquire, stopCore) => {
            var hot = false;
            await CA(Updates.UpdateGeoDataAsync(RunningProxyPort, progress, async () => {
                await CA(acquire()); if (Core.IsRunning) hot = true; else if (_coreIntended) await CA(stopCore());
            }, ct)); var staged = Path.Combine(Core.CoreDataDirectory, "fletch.fgd.stage");
            if (!File.Exists(staged)) return 0;
            void Commit() { if (File.Exists(staged)) { Fu.ReplaceFile(staged, Core.FletchGeoDataPath); Updates.CommitFletchGeoDataTimestamp(); } }
            if (hot && Core.IsRunning) {
                try {
                    await CA(Core.SyncElevatedGeoDataAsync(ct)); var r = await CA(Api.ReloadFletchGeoDataAsync(ct));
                    if (File.Exists(staged)) try { Fu.ReplaceFile(staged, Core.FletchGeoDataPath); } catch { Fu.TryDelete(staged); }
                    Updates.CommitFletchGeoDataTimestamp(); var asn = r.HasAsn ? $" / {r.AsnRanges} ASN" : "";
                    Log($"Hot-reloaded {FletchGeoDataFileName} from {FletchGeoDataRepo}: "
                        + $"{r.GeositeCategories} GeoSite / {r.GeoipCategories} GeoIP{asn} ({r.FileSize} B).");
                } catch (OperationCanceledException) { throw; } catch (Exception ex) {
                    Log($"Hot .fgd reload via /fletch/geodata/reload failed ({ex.Message}); stopping core to commit.");
                    await CA(stopCore()); Commit();
                }
            } else Commit(); return 0;
        }, ct);
    public Task<string> UpdateFletchCoreSafelyAsync(
        IProgress<double>? progress = null, CancellationToken ct = default, string? overrideReleaseApiUrl = null) =>
        RunGuardedCommitAsync("Fletch update", true, async (acquire, stopCore) => {
            var ver = await CA(Updates.DownloadFletchCoreAsync(RunningProxyPort, progress, ct, async () => {
                await CA(acquire()); if (ActiveOrIntended) await CA(stopCore());
            }, overrideReleaseApiUrl));
            await CA(Core.GetCoreVersionAsync(default)); Log($"[gui] Updated Fletch core to v{ver}."); return ver;
        }, ct);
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
        var prevS = Cfg; bool prevTun = prevS.EnableTun, wasRun = ActiveOrIntended, wasSys = HasSysProxy;
        if (enable && wasRun) await CA(Core.EnsureElevatedTunHelperAsync(prevS.Language, opCt));
        opCt.ThrowIfCancellationRequested(); var s = SetCfg(x => x.EnableTun = enable);
        return await CA(RunWithRevertAsync(() => SetCfg(x => x.EnableTun = prevTun), wasRun, wasSys, async () => {
            if (wasRun) {
                await CA(Operations.CancelLaneAsync(ProbeAndTestLane));
                await CA(StopCoreUnlockedAsync(false, keepSysProxyForHandover: enable && _systemProxyOn));
                opCt.ThrowIfCancellationRequested();
                await CA(StartCoreUnlockedAsync(opCt, prevTun && !enable ? s.AutoSetSystemProxy : wasSys));
            } else RaiseStateChanged();
            if (!IsCustomDataDirectory) _ = AutoLaunchService.ApplyAsync(s.AutoLaunch, s.SilentStart, false, false); return true;
        }));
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
                if (prev.Equals("block", IC)) return true; var wasRun = IsCoreRunning;
                try {
                    if (wasRun) {
                        if (nextMode == "global") await CA(SelectProxySafeAsync(GGlobal, GProxy, opCt));
                        await CA(Api.PatchModeAsync(nextMode, opCt));
                    }
                    SetMode(nextMode); RaiseStateChanged(); return false;
                } catch (OperationCanceledException) { throw; } catch { RaiseStateChanged(); throw; }
            }, ct)); if (!escalate) return;
        }
        await CA(RunLifecycleAsync(async opCt => {
            await CA(Operations.CancelLaneAsync(RoutingSelectionLane));
            var prev = Store.CurrentClashMode; if (prev.Equals(nextMode, IC)) return;
            var (wasRun, wasSys) = (ActiveOrIntended, HasSysProxy); SetMode(nextMode);
            try {
                await CA(RunWithRevertAsync(() => SetMode(prev), wasRun, wasSys, async () => {
                    if (wasRun) await CA(ReloadOrRestartUnlockedAsync(opCt, null, nextMode.Equals("block", IC)));
                    else RaiseStateChanged(); return 0;
                }));
            } catch (OperationCanceledException) when (!_shuttingDown) { SetMode(prev); RaiseStateChanged(); throw; }
        }, ct));
    }

    public Task SelectNodeAsync(string nodeOrGroupName, CancellationToken ct = default) => RunRoutingOrRestartAsync(async opCt => {
        opCt.ThrowIfCancellationRequested(); Store.SelectedNode = nodeOrGroupName; SignalWake(ref _sweepWake);
        if (Store.GetNodeOverride() is { } pin && nodeOrGroupName is GAuto or GSmart && pin.Group != nodeOrGroupName) {
            pin.Group = nodeOrGroupName; Store.SetNodeOverride(pin);
            if (IsCoreRunning) await CA(SelectProxySafeAsync(pin.Group, pin.Name, opCt, true));
        }
        if (ActiveOrIntended && nodeOrGroupName == GFallback && _fallbackDirty) return true;
        if (IsCoreRunning) {
            await CA(SelectProxySafeAsync(GProxy, nodeOrGroupName, opCt)); var lct = LoopCt;
            if (nodeOrGroupName == GAuto) _ = Task.Run(() => RunAutoSweepAsync(false, lct), lct);
            else if (nodeOrGroupName == GSmart) _ = Task.Run(() => RunSmartSweepAsync(false, lct), lct);
        }
        RaiseStateChanged(); return false;
    }, ct, true);

    public async Task<bool> SetActiveProfileFallbackNodesAsync(
        IReadOnlyList<FallbackNodeEntry>? entries, CancellationToken ct = default) {
        if (Blank(Store.ActiveSubId)) return false; Store.SetSubscriptionFallbackNodes(Store.ActiveSubId, entries);
        if (Core.IsRunning) {
            if (Eq(Store.SelectedNode, GFallback)) { await CA(RestartCoreIfRunningAsync(ct)); return true; }
            _fallbackDirty = true;
        }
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
        opCt.ThrowIfCancellationRequested(); var (outer, grp) = (Store.SelectedNode, Store.SelectedNode == GAuto ? GAuto : GSmart);
        Store.SetNodeOverride(new() { Name = nodeName, Group = grp, ProfileId = GetEffectiveActiveProfileId() ?? "" });
        _overrideFailStreak = 0;
        if (Core.IsRunning) {
            if (outer is not (GAuto or GSmart)) { Store.SelectedNode = grp; await CA(SelectProxySafeAsync(GProxy, grp, opCt)); }
            await CA(SelectProxySafeAsync(grp, nodeName, opCt));
        }
        RaiseStateChanged();
    }, ct);
    public Task ClearNodeOverrideAsync(CancellationToken ct = default) => RunRoutingAsync(async opCt => {
        var prev = Store.GetNodeOverride(); Store.SetNodeOverride(null); _overrideFailStreak = 0;
        if (Core.IsRunning && prev != null)
            await CA(prev.Group == GAuto ? RunAutoSweepAsync(true, opCt) : RunSmartSweepAsync(true, opCt));
        RaiseStateChanged();
    }, ct);
    public Task<Dictionary<string, int?>> TestAllNodesDelayAsync(
        Action<string, int?>? onNodeTested = null, CancellationToken ct = default) =>
        Operations.RunLatestAsync(ProbeAndTestLane, async opCt => {
            var res = new Dictionary<string, int?>(ScOrd); if (!Core.IsRunning) return res;
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(opCt, LoopCt); var tct = linked.Token;
            var nodes = (await CA(GetAllDisplayNodesAsync(tct))).Where(IsCompat).ToList(); var s = Cfg;
            var samples = await CA(ProbeDualBatchAsync(nodes.Select(static n => n.Name), s.TestUrl, 8,
                (name, d) => { lock (res) res[name] = d; onNodeTested?.Invoke(name, d); }, tct));
            tct.ThrowIfCancellationRequested(); Smart.RecordSweep(samples);
            if (Store.GetNodeOverride() == null) {
                var chainedSet = nodes.Where(Ccb.HasDialerProxy).Select(static n => n.Name).ToHashSet(ScOrd);
                var bestAuto = samples.Where(x => x.PrimaryDelayMs is > 0 && !Pgn.IsInfoPseudoNodeName(x.Name)
                    && !chainedSet.Contains(x.Name)).OrderBy(static x => x.PrimaryDelayMs!.Value).FirstOrDefault();
                if (!string.IsNullOrEmpty(bestAuto.Name)) await CA(SelectProxySafeAsync(GAuto, bestAuto.Name, tct, true));
                var rout = SelectRoutable(nodes);
                var names = NodeRegionDetector.FilterSmartRegionMembers(rout, [.. rout.Select(static n => n.Name)], s.SmartRegions);
                var smartNow = (await CA(Api.GetProxyGroupAsync(GSmart, tct)))?.Now;
                var tested = samples.Select(static x => x.Name).ToHashSet(ScOrd);
                if (Smart.ChooseBestNode(names, smartNow, tested) is { Length: > 0 } bs)
                    await CA(SelectProxySafeAsync(GSmart, bs, tct, true));
            }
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
    private HydratedSubscription GetSubOrThrow(string id) =>
        Store.GetSubscription(id, true) ?? throw new KeyNotFoundException("Subscription not found.");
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
        var saved = Store.SaveSubscription(ApplyParsed(sub, parsed, raw, NowMs()), true); RaiseStateChanged(); return saved;
    }
    private CancellationTokenSource RegisterSubscriptionRefresh(string id, CancellationToken ct) {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var cancelNow = false;
        lock (_subRefreshGate) {
            if (_shuttingDown) cancelNow = true;
            else {
                if (!_subRefreshTokens.TryGetValue(id, out var list)) _subRefreshTokens[id] = list = [];
                list.Add(cts);
            }
        }
        if (cancelNow) Try(cts.Cancel);
        return cts;
    }
    private void UnregisterSubscriptionRefresh(string id, CancellationTokenSource cts) {
        lock (_subRefreshGate)
            if (_subRefreshTokens.TryGetValue(id, out var list) && list.Remove(cts) && list.Count == 0)
                _subRefreshTokens.Remove(id);
    }
    private void CancelSubscriptionRefreshes(string? id = null) {
        List<CancellationTokenSource>? toCancel = null;
        lock (_subRefreshGate) {
            if (id != null) {
                if (_subRefreshTokens.Remove(id, out var list)) toCancel = list;
            } else if (_subRefreshTokens.Count > 0) {
                toCancel = [];
                foreach (var list in _subRefreshTokens.Values) toCancel.AddRange(list);
                _subRefreshTokens.Clear();
            }
        }
        if (toCancel != null) foreach (var cts in toCancel) Try(cts.Cancel);
    }
    private async Task ApplySubMutationOrRollbackAsync(
        string id, HydratedSubscription rollback, bool wasRun, CancellationToken ct) {
        if (!wasRun) {
            if (Store.GetSubscriptionMetadata(id) != null) History.Save(rollback);
            RaiseStateChanged(); return;
        }
        try {
            await CA(RestartCoreIfRunningAsync(ct));
            if (Store.GetSubscriptionMetadata(id) != null) History.Save(rollback);
        } catch (OperationSupersededException) {
            if (Store.GetSubscriptionMetadata(id) != null) History.Save(rollback);
        } catch (OperationCanceledException) when (_shuttingDown) { throw; }
        catch {
            var restored = Store.TryRestoreSubscriptionContent(id, rollback, out _, out _);
            if (restored && _coreIntended && !Core.IsRunning && !_shuttingDown)
                await CA(TryAsync(() => StartCoreAsync(default)));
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
        } else RaiseStateChanged();
        return true;
    }
    public Task<string?> RestoreSelectedBackupAsync(string token, CancellationToken ct = default) => RunLifecycleAsync(async opCt => {
        var (wasRun, wasSys) = (ActiveOrIntended, HasSysProxy);
        if (wasRun) { await CA(Operations.CancelLaneAsync(ProbeAndTestLane)); await CA(StopCoreUnlockedAsync(false)); }
        try { await CA(Task.Run(() => Backups.RestoreSelectedBackup(token), CancellationToken.None)); }
        catch {
            if (wasRun && !Core.IsRunning && !_shuttingDown) await CA(TryAsync(() => StartCoreUnlockedAsync(default, wasSys)));
            RaiseStateChanged(); throw;
        }
        CancelSubscriptionRefreshes();
        var r = Cfg; Smart.SetMode(r.SmartMode); string? startErr = null;
        if (wasRun) {
            try { await CA(StartCoreUnlockedAsync(opCt, !r.EnableTun && r.AutoSetSystemProxy)); }
            catch (Exception sx) { if (!Core.IsRunning) _coreIntended = false; startErr = sx.Message; }
        }
        RaiseStateChanged(); return startErr;
    }, ct);

    public async Task<ProfileUpdateSummary> RefreshSubscriptionAsync(string id, CancellationToken ct = default) {
        if (Blank(id)) throw new KeyNotFoundException("Subscription not found.");
        using var linkedCts = RegisterSubscriptionRefresh(id, ct);
        var rct = linkedCts.Token;
        try {
            var cur = GetSubOrThrow(id);
            if (Blank(cur.Url)) throw new InvalidOperationException("Local profiles do not have a remote URL to update.");
            var port = RunningProxyPort;
            if (!Store.TryUpdateSubscriptionMetadata(id, e => e.AutoUpdateLastAttemptAt = NowMs()))
                throw new KeyNotFoundException("Subscription not found.");
            var fetched = await CA(SubscriptionService.FetchSubscriptionAsync(
                cur.Url, cur.UpdateViaProxy ? port : 0, rct, cur.UpdateViaProxy ? 0 : port));
            RequireNodesOrProviders(fetched.Parsed,
                "Subscription update returned 0 nodes and 0 proxy-providers; kept existing configuration.");
            var now = NowMs();
            if (!Store.TryCommitSubscriptionRefresh(id, fetched.Parsed, fetched.Raw, fetched.UserInfo,
                now, now, out var prev, out var saved))
                throw new KeyNotFoundException("Subscription was deleted during update.");
            var summary = Fingerprints.ComputeUpdateSummary(prev!, saved!);
            var wasRun = Eq(Store.ActiveSubId, id) && ActiveOrIntended;
            try { await CA(ApplySubMutationOrRollbackAsync(id, prev!, wasRun, rct)); }
            finally { TrimIfDeepSleep(true); }
            return summary;
        } finally { UnregisterSubscriptionRefresh(id, linkedCts); }
    }
    public async Task<HydratedSubscription> SaveRawSubscriptionContentAsync(
        string id, string rawContent, CancellationToken ct = default) {
        var norm = SubscriptionService.NormalizeEditorLineEndings(rawContent);
        var parsed = await CA(Task.Run(() => SubscriptionService.ParseContent(norm), ct));
        RequireNodesOrProviders(parsed, "Edited content contains no supported nodes or proxy-providers.");
        var next = ApplyParsed(new() { Id = id }, parsed, norm, NowMs());
        if (!Store.TryRestoreSubscriptionContent(id, next, out var prev, out var saved, replaceUserInfo: false))
            throw new KeyNotFoundException("Subscription not found.");
        var wasRun = Eq(Store.ActiveSubId, id) && ActiveOrIntended;
        await CA(ApplySubMutationOrRollbackAsync(id, prev!, wasRun, ct));
        return saved!;
    }
    public async Task RollbackSubscriptionAsync(string id, CancellationToken ct = default) {
        var prev = History.Load(id) ?? throw new InvalidOperationException("No previous version is available.");
        if (!Store.TryRestoreSubscriptionContent(id, prev, out var cur, out _))
            throw new KeyNotFoundException("Subscription not found.");
        var wasRun = Eq(Store.ActiveSubId, id) && ActiveOrIntended;
        await CA(ApplySubMutationOrRollbackAsync(id, cur!, wasRun, ct));
    }
    public async Task ActivateSubscriptionAsync(string id, CancellationToken ct = default) {
        _ = Store.GetSubscriptionMetadata(id) ?? throw new KeyNotFoundException("Subscription not found.");
        await CA(RunLifecycleAsync(async opCt => {
            _ = Store.GetSubscriptionMetadata(id) ?? throw new KeyNotFoundException("Subscription not found.");
            var (prevId, prevPin, wasRun, wasSys) = (Store.ActiveSubId, Store.GetNodeOverride(), ActiveOrIntended, HasSysProxy);
            if (Eq(prevId, id)) return;
            Store.ActiveSubId = id; Store.SetNodeOverride(null); await CA(CancelAuxLanesAsync());
            if (!wasRun) { RaiseStateChanged(); return; }
            try { await CA(ReloadOrRestartUnlockedAsync(opCt, null, true)); }
            catch {
                if (prevId == null || Store.GetSubscriptionMetadata(prevId) != null) Store.ActiveSubId = prevId;
                Store.SetNodeOverride(prevPin);
                if (wasRun && !Core.IsRunning && !_shuttingDown) await CA(TryAsync(() => StartCoreUnlockedAsync(default, wasSys)));
                RaiseStateChanged(); throw;
            }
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
            var s = SetCfg(x => x.RuleOverrides[groupName] = mode);
            if (!ActiveOrIntended) { RaiseStateChanged(); return false; }
            bool isLive; lock (_liveGroupsGate) isLive = _liveRoutedSelectGroups.Contains(groupName);
            if (Core.IsRunning && isLive) {
                var target = ResolveOvOut(mode, null) ?? ResolveSavedOutboundForPolicyGroup(groupName, s);
                if (await CA(SelectProxySafeAsync(groupName, target, opCt, true))) { RaiseStateChanged(); return false; }
            }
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
            SetCfg(s => s.RuleGroupSelections[groupName] = outbound);
            var applied = !Core.IsRunning ? !_coreIntended : await CA(SelectProxySafeAsync(groupName, MapOut(outbound), opCt, true));
            if (!applied) return true; RaiseStateChanged(); return false;
        }, ct, true);

    public async Task<HydratedCustomRuleSet> AddRemoteRuleSetAsync(
        string? name, string url, string target, CancellationToken ct = default) {
        var rules = await CA(SubscriptionService.FetchRemoteRuleSetAsync(url, target, RunningProxyPort, ct));
        var host = Uri.TryCreate(url.Trim(), UriKind.Absolute, out var u) ? u.Host : "Remote Rule";
        var saved = Store.SaveCustomRuleSet(new() { Id = Guid.NewGuid().ToString(), Name = Blank(name) ? host : name.Trim(),
            Url = url.Trim(), Target = target, Enabled = true, Rules = rules, UpdatedAt = NowMs() });
        await CA(CommitMutationAsync(true, ct)); return saved;
    }
    public async Task RefreshRemoteRuleSetAsync(string id, CancellationToken ct = default) {
        var ex = Store.GetCustomRuleSet(id) ?? throw new KeyNotFoundException("Rule-set not found.");
        var attemptedAt = NowMs();
        List<string> rules;
        try { rules = await CA(SubscriptionService.FetchRemoteRuleSetAsync(ex.Url, ex.Target, RunningProxyPort, ct)); }
        catch (Exception err) { Store.TryCommitCustomRuleSetRefresh(id, null, err.Message, attemptedAt, 0, out _); throw; }
        if (!Store.TryCommitCustomRuleSetRefresh(id, rules, null, attemptedAt, NowMs(), out var enabled))
            throw new KeyNotFoundException("Rule-set was deleted during update.");
        try { await CA(CommitMutationAsync(enabled, ct)); } finally { TrimIfDeepSleep(true); }
    }
    public async Task<string> AddQuickLocalRuleAsync(
        string matchType, string rawValue, string target, CancellationToken ct = default) {
        var (nm, nt) = ((matchType ?? "").Trim().ToLowerInvariant(), LocalRulesEngine.NormalizeTarget(target));
        var nv = nm switch {
            "domain_suffix" => ConnectionAnalytics.IsDomainHost(rawValue, out var d)
                ? d.ToLowerInvariant() : throw new ArgumentException("Invalid domain name for quick rule."),
            "ip_cidr" => (rawValue ?? "").Trim() is var tip && tip.Contains('/') ? tip
                : ConnectionAnalytics.TryNormalizeIp(tip, out var ip) && ip != null
                    ? $"{ip}/{(ip.AddressFamily == AddressFamily.InterNetworkV6 ? 128 : 32)}"
                    : throw new ArgumentException("Invalid IP address for quick rule."),
            "process_name" => Path.GetFileName((rawValue ?? "").Trim()) is { Length: > 0 } proc
                ? proc : throw new ArgumentException("Invalid process name for quick rule."),
            _ => throw new ArgumentException($"Unsupported quick rule matchType: {matchType}")
        };
        var (all, tid) = (Store.ListLocalRules(), $"quick-{nm}-{nt}");
        foreach (var o in (ReadOnlySpan<string>)["proxy", "direct", "reject"]) {
            if (o == nt || all.FirstOrDefault(r => r.Id == $"quick-{nm}-{o}") is not { } sib) continue;
            if (sib.Values.RemoveAll(v => v.Equals(nv, IC)) <= 0) continue;
            if (sib.Values.Count == 0) Store.RemoveLocalRule(sib.Id); else Store.SaveLocalRule(sib);
        }
        var rec = all.FirstOrDefault(r => r.Id == tid);
        List<string> vals = rec != null ? [.. rec.Values] : []; vals.RemoveAll(v => v.Equals(nv, IC)); vals.Insert(0, nv);
        var tLbl = nt switch { "direct" => Msg("Direct", "直连"), "reject" => Msg("Reject", "拒绝"), _ => Msg("Proxy", "代理") };
        var mLbl = nm switch { "domain_suffix" => Msg("Domain", "域名"), "ip_cidr" => "IP", _ => Msg("Process", "进程") };
        var friendly = IsEn ? $"Quick Rules · {mLbl} {tLbl}" : $"快捷规则 · {mLbl}{(nm == "ip_cidr" ? " " : "")}{tLbl}";
        Store.SaveLocalRule(new() { Id = tid, Name = rec != null && HasText(rec.Name) ? rec.Name : friendly,
            Mode = "structured", MatchType = nm, Target = nt, Values = vals, Rules = [], Enabled = true });
        await CA(CommitMutationAsync(true, ct)); return $"{LocalRulesEngine.StructuredMatchTypes[nm]}, {nv} → {tLbl}";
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
        _runtimeLoopsCts?.Dispose(); _runtimeLoopsCts = new CancellationTokenSource();
        _lastPhysNetKey = SmartSelectionEngine.ComputeNetworkFingerprint();
        Volatile.Write(ref _coreStartedMs, Environment.TickCount64 - 10_000);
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
        if (isPowerResume) Interlocked.Exchange(ref _pendingPowerResume, 1);
        var seq = Interlocked.Increment(ref _recoverySeq);
        return Task.Run(() => TryAsync(async () => {
            if (delayMs > 0) await Task.Delay(delayMs, lct);
            if (_shuttingDown || !IsCoreRunning || Volatile.Read(ref _recoverySeq) != seq) return;
            await _recoveryLock.WaitAsync(lct);
            try {
                if (_shuttingDown || !IsCoreRunning || Operations.IsLaneBusy(CoreLifecycleLane)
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
                var dnsFlushed = await TryAsync(() => Api.FlushDnsCacheAsync(lct)); ResetLiveCaches();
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
    private async Task<bool> RunSweepGuardedAsync(CancellationToken ct, Func<List<ProxyNode>, Task> body, int waitMs = 0) {
        if (!Core.IsRunning || _shuttingDown || !await CA(_sweepLock.WaitAsync(waitMs, ct))) return false;
        try {
            if (!Core.IsRunning || _shuttingDown || await CA(GetRoutableSweepNodesAsync(ct)) is not { Count: > 0 } nodes)
                return false;
            await CA(body(nodes)); return true;
        } catch { return false; } finally { _sweepLock.Release(); }
    }
    private Task<bool> RunAutoSweepAsync(
        bool force, CancellationToken ct, int? maxBatch = null, long sampleTtlMs = AutoNodeSelector.DefaultSampleTtlMs) =>
        RunSweepGuardedAsync(ct, async nodes => {
            var names = nodes.Select(static n => n.Name).ToList();
            var cur = (await CA(Api.GetProxyGroupAsync(GAuto, ct)))?.Now;
            var pin = ValidateActiveNodeOverride(GAuto, names.ToHashSet(ScOrd));
            var (url, timeout) = (Cfg.TestUrl, force ? 5000 : 8000);
            var batch = _autoSelector.BuildProbeBatch(names, cur, pin?.Name, force, maxBatch);
            var res = await CA(RunBoundedAsync(batch, force ? 10 : 6, ct, async n =>
                (Name: n, Delay: await CA(Api.TestNodeDelayAsync(n, url, timeout, true, false, ct)))));
            var now = NowMs(); _autoSelector.RecordSamples(res, now); if (force) _initReachDone = true;
            if (pin != null && res.FirstOrDefault(r => r.Name == pin.Name) is var pr
                && HoldOrReleaseOverride(pr.Name != null && pr.Delay == null)) { if (force) RaiseStateChanged(); return; }
            var chosen = _autoSelector.ChooseTargetNode(names, cur, now, sampleTtlMs: sampleTtlMs);
            if (!string.IsNullOrEmpty(chosen) && !Eq(chosen, cur)) {
                await CA(SelectProxySafeAsync(GAuto, chosen, ct)); if (!_isDeepSleep && !_isDisplayOff) RaiseStateChanged();
            } else if (force) RaiseStateChanged();
        }, force ? 15_000 : 0);
    private Task<bool> RunSmartSweepAsync(bool force, CancellationToken ct, int? maxBatch = null, int waitMs = 0) =>
        RunSweepGuardedAsync(ct, async nodes => {
            var s = Cfg;
            var smartNames = NodeRegionDetector.FilterSmartRegionMembers(nodes, [.. nodes.Select(static n => n.Name)], s.SmartRegions);
            var smartSet = smartNames.ToHashSet(ScOrd); var smartNodes = nodes.Where(n => smartSet.Contains(n.Name)).ToList();
            if (smartNodes.Count == 0) return;
            var grpNow = (await CA(Api.GetProxyGroupAsync(GSmart, ct)))?.Now;
            var batch = Smart.SelectProbeBatch(smartNodes, grpNow, force, ref _smartCursor, maxBatch);
            var pin = ValidateActiveNodeOverride(GSmart, smartSet); if (pin != null && !batch.Contains(pin.Name)) batch.Add(pin.Name);
            var samples = await CA(ProbeDualBatchAsync(batch, s.TestUrl, 6, null, ct)); Smart.RecordSweep(samples);
            if (pin != null && samples.FirstOrDefault(x => x.Name == pin.Name) is var ps) {
                var failed = !string.IsNullOrEmpty(ps.Name) && ps.PrimaryDelayMs == null && ps.SecondaryDelayMs == null;
                if (HoldOrReleaseOverride(failed)) return;
            }
            var chosen = Smart.ChooseBestNode(smartNames, grpNow, batch.ToHashSet(ScOrd));
            var switched = !string.IsNullOrEmpty(chosen) && !Eq(chosen, grpNow) && await CA(SelectProxySafeAsync(GSmart, chosen, ct));
            if (switched || force || (!_isDeepSleep && !_isDisplayOff)) RaiseStateChanged();
        }, force ? 15_000 : waitMs);
    private async Task<bool> PollDialFeedbackOnceAsync(CancellationToken ct) {
        if (!_dialSupported || !Core.IsRunning) return false;
        var sawFail = false;
        await CA(TryAsync(async () => {
            var resp = await CA(Api.GetDialFeedbackAsync(_dialSeq, ct));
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
                        catch (Exception ex) { Log($"Auto-update '{subName}' failed: {ex.Message}"); }
                    foreach (var crsId in dueCrs) await TryAsync(() => RefreshRemoteRuleSetAsync(crsId, tok));
                } catch (OperationCanceledException) when (tok.IsCancellationRequested) { break; }
                catch (Exception ex) { Log($"Background auto-updater error: {ex.Message}"); }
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
                RaiseToast(Msg($"Core stopped unexpectedly (code {code}); auto-restart paused after repeated crashes.",
                    $"内核意外停止（退出码 {code}），连续异常已暂停自动重启。"), true);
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
                await StartCoreUnlockedAsync(guard?.Token ?? Operations.ShutdownToken, wasSys);
                Log($"Auto-recovery attempt {attempt}/3 succeeded.");
                RaiseToast(Msg("Core recovered automatically.", "内核已自动恢复运行。"), false);
            } catch (OperationCanceledException) { } catch (Exception ex) {
                _coreIntended = false; Log($"Auto-recovery attempt {attempt}/3 failed: {ex.Message}");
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
        await CA(Operations.BeginShutdownAsync());
        if (Interlocked.Exchange(ref _bgTimersCts, null) is { } oldBg) { await CA(TryAsync(oldBg.CancelAsync)); oldBg.Dispose(); }
        StopRuntimeLoops(); SystemProxy.BeginShutdown();
        using var guard = await CA(TryAsync(() => Operations.AcquireExclusiveGuardAsync(CoreLifecycleLane, true, 5000)));
        var (owned, restore) = Store.GetSystemProxyOwnership();
        if (!string.IsNullOrEmpty(owned)) {
            try { await CA(SystemProxy.DisableIfOursAsync(owned, restore, true)); }
            catch { SystemProxy.RestoreSyncIfOursEmergency(true); }
            Store.SetSystemProxyOwnership(null, null);
        }
        await CA(Core.StopAsync()); await CA(Core.ShutdownHelperAsync());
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
