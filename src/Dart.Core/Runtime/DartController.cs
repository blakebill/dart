using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using Dart.Core.Converter;
using Dart.Core.Models;
using Dart.Core.Parsers;
using Dart.Core.Serialization;
using Dart.Core.Smart;
using Dart.Core.Storage;
using Dart.Core.SystemIntegration;

namespace Dart.Core.Runtime;

public sealed class DartController : IDisposable
{
    public const string CoreLifecycleLane = "core-lifecycle";
    public const string RoutingSelectionLane = "routing-selection";
    public const string ProbeAndTestLane = "probe-and-test";
    public const string CustomOnlyProfileId = "__custom__";

    private sealed record ActiveSweepNodesSnapshot(string ProfileId, string CoreType, List<ProxyNode> RoutableNodes, bool HasProxyProviders);

    private sealed record RunningCoreTopology(
        string CoreType, int MixedPort, int ClashApiPort, bool EnableTun,
        string TunStack, bool TunStrictRoute, int TunMtu, bool EnableIpv6);

    private readonly SemaphoreSlim _sweepLock = new(1, 1);
    private readonly SemaphoreSlim _networkRecoveryLock = new(1, 1);
    private readonly Lock _crashWindowLock = new();
    private readonly Lock _smartInitLock = new();
    private readonly Queue<long> _unexpectedExitTimestamps = new();
    private readonly string? _customDataDir;
    private SmartSelectionEngine? _smart;
    private RunningCoreTopology? _runningTopology;
    private CancellationTokenSource? _runtimeLoopsCts;
    private CancellationTokenSource? _backgroundTimersCts;
    private volatile ActiveSweepNodesSnapshot? _activeSweepNodes;
    private volatile bool _isBackgroundDeepSleep;
    private volatile bool _isDisplayOff;
    private volatile bool _isLowPowerState;
    private long _transientTrafficUntilTick;
    private long _lastSmartSweepAtTick;
    private CancellationTokenSource? _activeTrafficStreamCts;
    private readonly Lock _loopWakeGate = new();
    private TaskCompletionSource _trafficWakeTcs = CreateWakeTcs();
    private TaskCompletionSource _sweepWakeTcs = CreateWakeTcs();
    private volatile bool _systemProxyOn;
    private volatile bool _intendedSystemProxyOn;
    private volatile bool _coreIntendedRunning;
    private volatile bool _shuttingDown;
    private long _coreGeneration;
    private long _coreStartedAtMs;
    private long _networkRecoverySeq;
    private long _lastRecoveryCompletedAtMs;
    private string _lastPhysicalNetworkKey = "";
    private volatile bool _networkAddressSubscribed;
    private volatile bool _activeKernelSmart;
    private volatile bool _activeKernelSmartMode;
    private volatile bool _fallbackConfigDirty;
    private volatile bool _initialReachabilityDone;
    private HashSet<string> _liveRoutedSelectGroups = new(StringComparer.Ordinal);
    private readonly Lock _liveGroupsGate = new();
    private readonly AutoNodeSelector _autoSelector = new();
    private int _smartBatchCursor;
    private int _overrideFailStreak;
    private long _dialFeedbackSeq;
    private bool _dialFeedbackSupported = true;
    private volatile string? _detectedCoreUpdateType;
    private volatile string? _detectedCoreUpdateVersion;
    private string _lastCoreCheckKey = "";
    private bool _lastCoreCheckUsedProxy;
    private bool _lastCoreCheckSucceeded;
    private long _lastCoreCheckTick;
    private int _coreCheckInFlight;
    private bool _coreCheckInitialDelayDone;
    private List<ProxyNode>? _cachedBaseDisplayNodes;
    private string _cachedBaseDisplayNodesKey = "";
    private List<ProxyNode>? _cachedDisplayNodes;
    private string _cachedDisplayNodesKey = "";
    private int _prewarmInFlight;

    public CoreRuntimeStatus? LastRuntimeStatus { get; private set; }
    public DnsRecordsSnapshot? LastDnsSnapshot { get; set; }

    private string BaseDisplayNodesKey => $"{Store.ActiveSubId}|{Store.StoreMutationVersion}|{Store.CustomNodesVersion}";

    private List<ProxyNode> GetOrBuildBaseDisplayNodes()
    {
        var key = BaseDisplayNodesKey;
        if (_cachedBaseDisplayNodes != null && string.Equals(_cachedBaseDisplayNodesKey, key, StringComparison.Ordinal))
            return _cachedBaseDisplayNodes;
        var nodes = GetEffectiveActiveProfile()?.Nodes ?? [];
        (_cachedBaseDisplayNodes, _cachedBaseDisplayNodesKey) = (nodes, key);
        return nodes;
    }

    public IReadOnlyList<ProxyNode> GetCachedDisplayNodes()
    {
        var fullKey = $"{BaseDisplayNodesKey}|{Core.IsRunning}";
        return _cachedDisplayNodes != null && string.Equals(_cachedDisplayNodesKey, fullKey, StringComparison.Ordinal)
            ? _cachedDisplayNodes
            : GetOrBuildBaseDisplayNodes();
    }

    public void ClearLiveViewCaches(bool clearBaseNodes = false)
    {
        LastDnsSnapshot = null;
        _cachedDisplayNodes = null;
        _cachedDisplayNodesKey = "";
        if (clearBaseNodes)
        {
            _cachedBaseDisplayNodes = null;
            _cachedBaseDisplayNodesKey = "";
        }
    }

    public async Task PrewarmLiveViewCachesAsync(CancellationToken ct = default)
    {
        if (!Core.IsRunning || Interlocked.CompareExchange(ref _prewarmInFlight, 1, 0) != 0) return;
        try
        {
            if (_cachedDisplayNodes == null)
                try { await GetAllDisplayNodesAsync(ct).ConfigureAwait(false); } catch { }
            if (Core.IsRunning && LastDnsSnapshot == null)
                try { LastDnsSnapshot = await Api.GetDnsRecordsAsync(ct).ConfigureAwait(false); } catch { }
        }
        finally { Volatile.Write(ref _prewarmInFlight, 0); }
    }

    public bool IsCustomDataDirectory => !string.IsNullOrWhiteSpace(_customDataDir);
    public OperationCoordinator Operations { get; } = new();
    public AppStore Store { get; }
    public ProfileHistoryStore History { get; }
    public BackupService Backups { get; }
    public CoreManager Core { get; }
    public ClashApiClient Api { get; }
    public ConnectionSnapshotService Connections { get; }
    public SystemProxyService SystemProxy { get; }
    public SmartSelectionEngine Smart
    {
        get
        {
            if (Volatile.Read(ref _smart) is { } existing) return existing;
            lock (_smartInitLock) return _smart ??= CreateSmartEngine();
        }
    }
    public UwpLoopbackService Uwp { get; }
    public ProcessDiscoveryService Processes { get; }
    public UpdateService Updates { get; }
    public ToolboxService Toolbox { get; }

    public event Action? StateChanged;
    public event Action<TrafficSample>? TrafficUpdated;
    public event Action<LogEntry>? LogAdded;
    public event Action<string, bool>? ToastRequested;
    public event Action? BackgroundSweepCompleted;
    public event Action? BackgroundMemoryReclaimRequested;

    public bool IsBackgroundDeepSleep => _isBackgroundDeepSleep;
    public bool IsDisplayOff => _isDisplayOff;
    public bool IsLowPowerState => _isLowPowerState;

    private static TaskCompletionSource CreateWakeTcs() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private void SignalWake(ref TaskCompletionSource tcs)
    {
        TaskCompletionSource prev;
        lock (_loopWakeGate)
        {
            prev = tcs;
            if (prev.Task.IsCompleted) tcs = CreateWakeTcs();
        }
        prev.TrySetResult();
    }

    private Task GetWakeTask(ref TaskCompletionSource tcs)
    {
        lock (_loopWakeGate)
        {
            if (tcs.Task.IsCompleted) tcs = CreateWakeTcs();
            return tcs.Task;
        }
    }

    private void CancelActiveTrafficStream()
    {
        if (Volatile.Read(ref _activeTrafficStreamCts) is { } cur)
            try { cur.Cancel(); } catch { }
    }

    private static async Task WaitForWakeOrDelayAsync(Task wakeTask, int delayMs, CancellationToken ct)
    {
        using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var delayTask = Task.Delay(delayMs, delayCts.Token);
        if (await Task.WhenAny(wakeTask, delayTask).ConfigureAwait(false) != delayTask)
            try { delayCts.Cancel(); } catch { }
        ct.ThrowIfCancellationRequested();
    }

    private static async Task<TOut[]> RunBoundedAsync<TIn, TOut>(
        IEnumerable<TIn> items, int maxConcurrency, CancellationToken ct, Func<TIn, Task<TOut>> body)
    {
        using var sem = new SemaphoreSlim(maxConcurrency, maxConcurrency);
        var tasks = items.Select(async item =>
        {
            await sem.WaitAsync(ct).ConfigureAwait(false);
            try { return await body(item).ConfigureAwait(false); }
            finally { sem.Release(); }
        });
        return await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    private async Task RestartOrNotifyAsync(bool shouldRestart, CancellationToken ct)
    {
        if (shouldRestart) await RestartCoreIfRunningAsync(ct).ConfigureAwait(false);
        else RaiseStateChanged();
    }

    private async Task RevertAndRecoverCoreAsync(Action revert, bool wasRunning, bool wasSysProxy)
    {
        revert();
        if (wasRunning && !Core.IsRunning && !_shuttingDown)
            try { await StartCoreUnlockedAsync(CancellationToken.None, preserveSystemProxy: wasSysProxy).ConfigureAwait(false); } catch { }
        RaiseStateChanged();
    }

    internal bool ShouldStreamTrafficNow(long nowTick) =>
        !_isDisplayOff && (!_isBackgroundDeepSleep || nowTick < Volatile.Read(ref _transientTrafficUntilTick));

    public void PulseTrafficStreamForTrayHover(int durationMs = 8_000)
    {
        Volatile.Write(ref _transientTrafficUntilTick, Environment.TickCount64 + Math.Clamp(durationMs, 1_000, 30_000));
        if (!_isDisplayOff) SignalWake(ref _trafficWakeTcs);
    }

    public void SetBackgroundDeepSleep(bool active)
    {
        _isBackgroundDeepSleep = active;
        if (active)
        {
            Volatile.Write(ref _transientTrafficUntilTick, 0);
            ClearLiveViewCaches(clearBaseNodes: true);
            CancelActiveTrafficStream();
        }
        else
        {
            SignalWake(ref _trafficWakeTcs);
            SignalWake(ref _sweepWakeTcs);
        }
    }

    public void SetPowerSavingState(bool displayOff, bool lowPower)
    {
        var (prevDisplayOff, prevLowPower) = (_isDisplayOff, _isLowPowerState);
        (_isDisplayOff, _isLowPowerState) = (displayOff, lowPower);

        if (displayOff && !prevDisplayOff)
            CancelActiveTrafficStream();
        else if (!displayOff && prevDisplayOff)
        {
            SignalWake(ref _trafficWakeTcs);
            SignalWake(ref _sweepWakeTcs);
        }
        else if (!lowPower && prevLowPower)
            SignalWake(ref _sweepWakeTcs);
    }

    private void TrimCachesIfDeepSleeping(bool requestProcessCompaction)
    {
        if (!_isBackgroundDeepSleep) return;
        Store.TrimMemoryCache();
        ClearLiveViewCaches(clearBaseNodes: true);
        if (requestProcessCompaction) BackgroundMemoryReclaimRequested?.Invoke();
    }

    internal static bool ShouldRunBackgroundSweep(bool isDeepSleep, string? selectedNode, string targetGroup) =>
        !isDeepSleep || string.Equals(selectedNode, targetGroup, StringComparison.Ordinal);

    private SmartSelectionEngine CreateSmartEngine()
    {
        var engine = new SmartSelectionEngine(Store.RootDirectory);
        engine.SetMode(Store.GetSettings().SmartMode);
        return engine;
    }

    private void FlushSmartIfInitialized() => Volatile.Read(ref _smart)?.Flush();

    public Dictionary<string, SmartNodeQuality>? PeekNodeQualities() => Volatile.Read(ref _smart)?.GetNodeQualities();

    public (int Reachable, int Total, bool Ready) GetAvailableNodesSummary(IReadOnlyList<ProxyNode> allNodes, bool running)
    {
        var total = allNodes.Count;
        if (!running || total == 0) return (0, total, false);
        var activeCore = Core.ActiveCoreType;
        int routableCount = 0, probedRoutable = 0, reachable = 0;
        foreach (var n in allNodes)
        {
            var hasProbe = Api.TryGetSessionDelay(n.Name, out var d);
            if (hasProbe && d is > 0) reachable++;
            if (CoreConfigBuilder.IsNodeSupportedByCore(n, activeCore, out _) && !PolicyGroupNormalizer.IsInfoPseudoNodeName(n.Name))
            {
                routableCount++;
                if (hasProbe) probedRoutable++;
            }
        }
        return (reachable, total, _initialReachabilityDone || (routableCount > 0 && probedRoutable >= routableCount));
    }

    private static RunningCoreTopology CaptureTopology(AppSettings settings) => new(
        AppConstants.NormalizeCoreType(settings.CoreType), settings.MixedPort, settings.ClashApiPort, settings.EnableTun,
        AppConstants.NormalizeTunStack(settings.TunStack), settings.TunStrictRoute, AppConstants.NormalizeTunMtu(settings.TunMtu), settings.EnableIpv6);

    private static string MapOutboundToken(string token) => token switch
    {
        "direct" => "DIRECT",
        "reject" => "REJECT",
        _ => token
    };

    private static string? ResolveOverrideOutbound(string mode, string? sourceDefault)
    {
        var raw = mode switch
        {
            "direct" => "DIRECT",
            "reject" => "REJECT",
            "proxy" => AppConstants.ProxyGroup,
            _ => sourceDefault
        };
        return raw != null ? MapOutboundToken(raw) : null;
    }

    public DartController(string? customDataDir = null, string? bundledBinDirectory = null)
    {
        _customDataDir = string.IsNullOrWhiteSpace(customDataDir) ? null : Path.GetFullPath(customDataDir);
        Store = new AppStore(_customDataDir);
        History = new ProfileHistoryStore(Store.RootDirectory);
        Backups = new BackupService(Store, History);
        Core = new CoreManager(Store, bundledBinDirectory);
        Api = new ClashApiClient();
        Connections = new ConnectionSnapshotService(Api);
        SystemProxy = new SystemProxyService(Store);
        Uwp = new UwpLoopbackService();
        Processes = new ProcessDiscoveryService();
        Updates = new UpdateService(Store, Core);
        Toolbox = new ToolboxService(Store, Core, Api, BuildCurrentConfigInternalAsync);

        Core.LogAdded += entry => LogAdded?.Invoke(entry);
        Core.UnexpectedExit += OnCoreUnexpectedExit;
    }

    public async Task InitializeOnStartupAsync()
    {
        WriteSessionMarker();
        var settings = Store.GetSettings();
        Api.Configure(settings.ClashApiPort, Core.ClashApiSecret);

        await SystemProxy.HealStaleProxyOnBootAsync().ConfigureAwait(false);
        if (!IsCustomDataDirectory)
            _ = AutoLaunchService.ReconcileOnBootAsync(settings.AutoLaunch, settings.SilentStart, elevatedForTun: false);

        _ = Task.Run(async () =>
        {
            try
            {
                try { Store.PruneOrphanPayloads(); } catch { }
                try { History.Prune(); } catch { }
                await Core.GetCoreVersionAsync().ConfigureAwait(false);
                await Core.ProbeKernelSmartCapabilityAsync().ConfigureAwait(false);
                RaiseStateChanged();
            }
            catch { }
        });

        var pendingUwp = Store.GetPendingUwpSids();
        if (pendingUwp != null && AdminService.IsAdministrator())
        {
            try
            {
                await Uwp.ApplyExemptionsAsync(pendingUwp).ConfigureAwait(false);
                RaiseToast(settings.Language == "en" ? "UWP loopback exemptions applied" : "UWP 回环豁免已应用", false);
            }
            catch (Exception ex)
            {
                Core.AppendGuiLog($"Failed to apply pending UWP exemptions: {ex.Message}");
                RaiseToast(settings.Language == "en" ? $"Failed to apply UWP loopback exemptions: {ex.Message}" : $"应用 UWP 回环豁免失败：{ex.Message}", true);
            }
            finally { Store.SetPendingUwpSids(null); }
        }

        StartBackgroundSchedulers();

        if (Store.LastRunning && Core.ResolveBinaryPath() != null)
        {
            if (settings.EnableTun && !AdminService.IsAdministrator() && !Core.CanStartTunWithoutElevation())
                Core.AppendGuiLog("Skipped auto-resume: click Start Core to authorize Dart TUN without restarting.");
            else
                try { await StartCoreAsync().ConfigureAwait(false); }
                catch (Exception ex) { Core.AppendGuiLog($"Auto-resume failed: {ex.Message}"); }
        }
    }

    public async Task<CoreRuntimeStatus> GetRuntimeStatusAsync(bool queryAllGroups = false, CancellationToken ct = default)
    {
        var settings = Store.GetSettings();
        var bin = Core.ResolveBinaryPath();
        var ver = bin != null ? Core.GetCachedVersion() : null;
        var (kSmart, kSmartMode) = bin != null ? Core.GetCachedKernelSmart() : (false, false);

        var activeSub = Store.GetSubscriptionMetadata(Store.ActiveSubId);
        var running = Core.IsRunning;
        var coreType = AppConstants.NormalizeCoreType(settings.CoreType);
        string? resolved = null, autoNow = null, smartNow = null, fallbackNow = null, geodataBackend = null;
        int fgdGeositeCategories = 0, fgdGeoipCategories = 0;
        var selected = Store.SelectedNode ?? AppConstants.AutoGroup;

        if (running)
        {
            var fletchInfoTask = coreType == AppConstants.CoreTypeFletch ? Api.GetFletchInfoAsync(ct) : null;
            try
            {
                if (queryAllGroups)
                {
                    if (await Api.GetAllProxyStatesAsync(ct).ConfigureAwait(false) is { } allProxies)
                    {
                        if (allProxies.TryGetValue(AppConstants.ProxyGroup, out var gMain) && !string.IsNullOrEmpty(gMain.Now))
                            selected = gMain.Now;
                        autoNow = allProxies.TryGetValue(AppConstants.AutoGroup, out var gAuto) ? gAuto.Now : null;
                        smartNow = allProxies.TryGetValue(AppConstants.SmartGroup, out var gSmart) ? gSmart.Now : null;
                        fallbackNow = allProxies.TryGetValue(AppConstants.FallbackGroup, out var gFb) ? gFb.Now : null;
                    }
                    else
                    {
                        var pMain = Api.GetProxyGroupAsync(AppConstants.ProxyGroup, ct);
                        var pAuto = Api.GetProxyGroupAsync(AppConstants.AutoGroup, ct);
                        var pSmart = Api.GetProxyGroupAsync(AppConstants.SmartGroup, ct);
                        var pFb = Api.GetProxyGroupAsync(AppConstants.FallbackGroup, ct);
                        await Task.WhenAll(pMain, pAuto, pSmart, pFb).ConfigureAwait(false);
                        selected = pMain.Result?.Now ?? selected;
                        (autoNow, smartNow, fallbackNow) = (pAuto.Result?.Now, pSmart.Result?.Now, pFb.Result?.Now);
                    }
                    resolved = selected switch
                    {
                        AppConstants.AutoGroup => autoNow,
                        AppConstants.SmartGroup => smartNow,
                        AppConstants.FallbackGroup => fallbackNow,
                        _ => selected
                    };
                }
                else
                {
                    selected = (await Api.GetProxyGroupAsync(AppConstants.ProxyGroup, ct).ConfigureAwait(false))?.Now ?? selected;
                    if (selected is AppConstants.AutoGroup or AppConstants.SmartGroup or AppConstants.FallbackGroup)
                    {
                        resolved = (await Api.GetProxyGroupAsync(selected, ct).ConfigureAwait(false))?.Now;
                        if (selected == AppConstants.AutoGroup) autoNow = resolved;
                        else if (selected == AppConstants.SmartGroup) smartNow = resolved;
                        else fallbackNow = resolved;
                    }
                    else
                    {
                        resolved = selected;
                    }
                }
            }
            catch { }

            if (fletchInfoTask != null)
            {
                try
                {
                    if (await fletchInfoTask.ConfigureAwait(false) is { } info)
                    {
                        (geodataBackend, fgdGeositeCategories, fgdGeoipCategories) = (info.GeodataBackend, info.FgdGeositeCategories, info.FgdGeoipCategories);
                        if (string.IsNullOrEmpty(ver) && !string.IsNullOrEmpty(info.Version)) ver = info.Version;
                    }
                }
                catch { }
            }
        }

        if (!running)
            ClearLiveViewCaches();
        else if (!queryAllGroups && LastRuntimeStatus is { Running: true } prev)
        {
            autoNow ??= prev.AutoNow;
            smartNow ??= prev.SmartNow;
            fallbackNow ??= prev.FallbackNow;
        }

        return LastRuntimeStatus = new CoreRuntimeStatus
        {
            Running = running,
            SystemProxyOn = _systemProxyOn,
            TunOn = running && settings.EnableTun,
            CoreInstalled = bin != null,
            CoreType = coreType,
            CoreVersion = ver,
            CoreBinaryPath = bin,
            KernelSmart = kSmart,
            KernelSmartMode = kSmartMode,
            GeodataBackend = geodataBackend,
            FgdGeositeCategories = fgdGeositeCategories,
            FgdGeoipCategories = fgdGeoipCategories,
            ClashMode = settings.ClashMode,
            Selected = selected,
            ResolvedNode = resolved,
            AutoNow = autoNow,
            SmartNow = smartNow,
            FallbackNow = fallbackNow,
            ActiveProfileId = activeSub?.Id ?? (Store.HasEnabledCustomNodes() ? CustomOnlyProfileId : null),
            NodeOverride = Store.GetNodeOverride()
        };
    }

    // --- Core Lifecycle ---

    public Task StartCoreAsync(CancellationToken ct = default) =>
        Operations.RunLatestAsync(CoreLifecycleLane, opCt => StartCoreUnlockedAsync(opCt), ct);

    private async Task StartCoreUnlockedAsync(CancellationToken ct, bool? preserveSystemProxy = null)
    {
        if (_shuttingDown) return;
        ct.ThrowIfCancellationRequested();
        _coreIntendedRunning = true;
        var settings = Store.GetSettings();

        var (profile, built) = await BuildCurrentConfigInternalAsync().ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        var missingFiles = ProxyProviderValidator.FindUnavailableProviderFiles(profile.ClashProxyProviders, Core.CoreDataDirectory);
        if (missingFiles.Count > 0)
            throw new FileNotFoundException($"Profile references missing local proxy-provider file(s): {string.Join(", ", missingFiles)}");

        Api.Configure(settings.ClashApiPort, Core.ClashApiSecret);
        Api.ClearDelayCaches();
        Connections.Invalidate();
        Interlocked.Increment(ref _coreGeneration);

        if (Core.ActiveCoreType == AppConstants.CoreTypeFletch && Core.IsFletchGeoDataStaleOrMissing())
        {
            try { await Core.CompileFletchGeoDataOfflineAsync(ct: ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { Core.AppendGuiLog($"Auto-compile {AppConstants.FletchGeoDataFileName} skipped before start: {ex.Message}"); }
        }

        await Core.StartAsync(built.Yaml, settings.MixedPort, settings.ClashApiPort, settings.EnableTun, Api, ct).ConfigureAwait(false);
        _runningTopology = CaptureTopology(settings);
        _fallbackConfigDirty = false;
        await ApplyInitialPolicyGroupSelectionsAsync(profile, settings, built, ct).ConfigureAwait(false);
        if (_shuttingDown || ct.IsCancellationRequested)
        {
            await Core.StopAsync().ConfigureAwait(false);
            _runningTopology = null;
            ct.ThrowIfCancellationRequested();
            return;
        }
        Store.LastRunning = true;

        var wantSystemProxy = !settings.EnableTun && (preserveSystemProxy ?? settings.AutoSetSystemProxy);
        _intendedSystemProxyOn = wantSystemProxy;
        if (wantSystemProxy)
        {
            if (await SystemProxy.EnableOwnedProxyAsync(settings.MixedPort, ct).ConfigureAwait(false))
            {
                _systemProxyOn = true;
                SystemProxy.StartGuard(() => (_systemProxyOn && Core.IsRunning, Store.CurrentMixedPort));
            }
        }
        else if (_systemProxyOn)
        {
            SystemProxy.StopGuard();
            await SystemProxy.DisableOwnedProxyAsync().ConfigureAwait(false);
            _systemProxyOn = false;
        }

        await ApplyRunningProfileContextAsync(profile, settings, ct).ConfigureAwait(false);
        TrimCachesIfDeepSleeping(requestProcessCompaction: false);
        StartRuntimeLoops();
        RaiseStateChanged();
    }

    private async Task ApplyRunningProfileContextAsync(HydratedSubscription profile, AppSettings settings, CancellationToken ct)
    {
        Smart.SetMode(settings.SmartMode);
        var activeCoreNodes = profile.Nodes.Where(n => CoreConfigBuilder.IsNodeSupportedByCore(n, settings.CoreType, out _)).ToList();
        Smart.ActivateContext(profile.Id, settings.TestUrl, activeCoreNodes);
        _activeSweepNodes = CreateSweepNodesSnapshot(profile, Core.ActiveCoreType, activeCoreNodes);

        if (Store.GetNodeOverride() is { } pin && pin.ProfileId == profile.Id)
            try { await Api.SelectProxyAsync(pin.Group, pin.Name, ct).ConfigureAwait(false); } catch { }
    }

    private static bool HasLocalFileProxyProvider(HydratedSubscription profile) =>
        profile.ClashProxyProviders.Values.Any(static raw =>
            raw != null && raw.TryGetValue("type", out var t) && t.ValueKind == JsonValueKind.String &&
            string.Equals(t.GetString(), "file", StringComparison.OrdinalIgnoreCase));

    private async Task<bool> TryHotReloadCoreUnlockedAsync(CancellationToken ct, bool closeExistingConnections = false)
    {
        if (_shuttingDown || !Core.IsRunning || _runningTopology == null) return false;
        var settings = Store.GetSettings();
        if (_runningTopology != CaptureTopology(settings) ||
            (Core.ActiveCoreType == AppConstants.CoreTypeFletch && Core.IsFletchGeoDataStaleOrMissing()))
            return false;

        var (profile, built) = await BuildCurrentConfigInternalAsync().ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        var missingFiles = ProxyProviderValidator.FindUnavailableProviderFiles(profile.ClashProxyProviders, Core.CoreDataDirectory);
        if (missingFiles.Count > 0)
            throw new FileNotFoundException($"Profile references missing local proxy-provider file(s): {string.Join(", ", missingFiles)}");
        if (Core.IsRunningViaHelper && HasLocalFileProxyProvider(profile)) return false;

        try { FileUtils.WriteTextAtomic(Core.ConfigYamlPath, built.Yaml); } catch { }

        bool reloaded;
        try { reloaded = await Api.ReloadConfigsAsync(built.Yaml, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { Core.AppendGuiLog($"Hot config reload fell back to restart: {ex.Message}"); return false; }
        if (!reloaded) return false;

        _initialReachabilityDone = false;
        Api.ClearDelayCaches();
        Connections.Invalidate();
        _fallbackConfigDirty = false;
        if (closeExistingConnections)
            try { await Api.CloseAllConnectionsAsync(ct).ConfigureAwait(false); } catch { }

        await ApplyInitialPolicyGroupSelectionsAsync(profile, settings, built, ct).ConfigureAwait(false);
        await ApplyRunningProfileContextAsync(profile, settings, ct).ConfigureAwait(false);
        TrimCachesIfDeepSleeping(requestProcessCompaction: false);
        if (!_isBackgroundDeepSleep)
        {
            var loopCt = _runtimeLoopsCts?.Token ?? CancellationToken.None;
            _ = Task.Run(() => RunAutoSweepAsync(force: true, loopCt), loopCt);
        }
        RaiseStateChanged();
        return true;
    }

    private async Task ReloadOrRestartCoreUnlockedAsync(CancellationToken opCt, bool? preserveSystemProxy = null, bool closeExistingConnections = false)
    {
        if (preserveSystemProxy == null && await TryHotReloadCoreUnlockedAsync(opCt, closeExistingConnections).ConfigureAwait(false))
            return;
        var wasSystemProxyOn = preserveSystemProxy ?? (_systemProxyOn || _intendedSystemProxyOn);
        await StopCoreUnlockedAsync(rememberStopped: false).ConfigureAwait(false);
        opCt.ThrowIfCancellationRequested();
        await StartCoreUnlockedAsync(opCt, preserveSystemProxy: wasSystemProxyOn).ConfigureAwait(false);
    }

    public Task StopCoreAsync(bool rememberStopped = true, CancellationToken ct = default) =>
        Operations.RunExclusiveAsync(CoreLifecycleLane, async _ =>
        {
            await Operations.CancelLaneAsync(ProbeAndTestLane).ConfigureAwait(false);
            await Operations.CancelLaneAsync(RoutingSelectionLane).ConfigureAwait(false);
            await StopCoreUnlockedAsync(rememberStopped).ConfigureAwait(false);
        }, cancelInFlight: true, linkShutdown: false, ct: ct);

    private async Task StopCoreUnlockedAsync(bool rememberStopped)
    {
        if (rememberStopped) (_coreIntendedRunning, _intendedSystemProxyOn) = (false, false);
        _runningTopology = null;
        _initialReachabilityDone = false;
        StopRuntimeLoops();
        _activeSweepNodes = null;
        Api.ClearDelayCaches();
        SystemProxy.StopGuard();
        if (_systemProxyOn)
        {
            await SystemProxy.DisableOwnedProxyAsync().ConfigureAwait(false);
            _systemProxyOn = false;
        }
        await Core.StopAsync().ConfigureAwait(false);
        Connections.ResetSession();
        FlushSmartIfInitialized();
        if (rememberStopped) Store.LastRunning = false;
        RaiseStateChanged();
    }

    public Task RestartCoreIfRunningAsync(CancellationToken ct = default, bool? preserveSystemProxy = null) =>
        _shuttingDown
            ? Task.CompletedTask
            : Operations.RunLatestAsync(CoreLifecycleLane, async opCt =>
            {
                if (_shuttingDown || (!Core.IsRunning && !_coreIntendedRunning)) return;
                await Operations.CancelLaneAsync(ProbeAndTestLane).ConfigureAwait(false);
                await ReloadOrRestartCoreUnlockedAsync(opCt, preserveSystemProxy).ConfigureAwait(false);
            }, ct);

    public Task SwitchCoreTypeAsync(string nextCoreType, CancellationToken ct = default)
    {
        var normalized = AppConstants.NormalizeCoreType(nextCoreType);
        return Operations.RunLatestAsync(CoreLifecycleLane, async opCt =>
        {
            var prevSettings = Store.GetSettings();
            var prevCore = AppConstants.NormalizeCoreType(prevSettings.CoreType);
            if (string.Equals(prevCore, normalized, StringComparison.Ordinal)) return;

            var isEn = string.Equals(prevSettings.Language, "en", StringComparison.OrdinalIgnoreCase);
            var candidateBin = Core.ResolveBinaryPathForCore(normalized);
            if (string.IsNullOrEmpty(candidateBin) || !File.Exists(candidateBin))
            {
                var label = normalized == AppConstants.CoreTypeFletch ? "Fletch (fletch.exe)" : "Mihomo (mihomo.exe)";
                throw new FileNotFoundException(isEn
                    ? $"{label} binary was not found. Please install or bundle it first."
                    : $"未找到 {label} 内核程序，请先确认已构建或放入内核目录。");
            }

            await Operations.CancelLaneAsync(ProbeAndTestLane).ConfigureAwait(false);
            await Operations.CancelLaneAsync(RoutingSelectionLane).ConfigureAwait(false);

            var wasRunning = Core.IsRunning || _coreIntendedRunning;
            var wasSysProxy = _systemProxyOn || _intendedSystemProxyOn;

            Store.UpdateSettings(s => s.CoreType = normalized);
            Core.InvalidateBinaryCache();
            Api.ClearDelayCaches();
            Connections.Invalidate();
            _dialFeedbackSupported = true;
            _dialFeedbackSeq = 0;

            try
            {
                await Core.GetCoreVersionAsync(opCt).ConfigureAwait(false);
                (_activeKernelSmart, _activeKernelSmartMode) = await Core.ProbeKernelSmartCapabilityAsync(opCt).ConfigureAwait(false);
                if (wasRunning)
                {
                    await StopCoreUnlockedAsync(rememberStopped: false).ConfigureAwait(false);
                    opCt.ThrowIfCancellationRequested();
                    await StartCoreUnlockedAsync(opCt, preserveSystemProxy: wasSysProxy).ConfigureAwait(false);
                }
                else
                {
                    RaiseStateChanged();
                }
            }
            catch (OperationCanceledException) { throw; }
            catch
            {
                await RevertAndRecoverCoreAsync(() => { Store.UpdateSettings(s => s.CoreType = prevCore); Core.InvalidateBinaryCache(); }, wasRunning, wasSysProxy).ConfigureAwait(false);
                throw;
            }
        }, ct);
    }

    public string? GetEffectiveActiveProfileId() =>
        Store.ActiveSubId ?? (Store.HasEnabledCustomNodes() ? CustomOnlyProfileId : null);

    public HydratedSubscription? GetEffectiveActiveProfile()
    {
        var baseSub = Store.GetSubscription(Store.ActiveSubId);
        var enabledCustom = Store.ListCustomNodes().Where(static c => c.Enabled).ToList();
        if (enabledCustom.Count == 0) return baseSub;

        var capacity = enabledCustom.Count + (baseSub?.Nodes.Count ?? 0);
        var usedNames = new HashSet<string>(capacity, StringComparer.Ordinal);
        var nextSuffix = new Dictionary<string, int>(StringComparer.Ordinal);
        var mergedNodes = new List<ProxyNode>(capacity);

        foreach (var rec in enabledCustom)
        {
            var cn = rec.Node.Clone();
            cn.CustomNodeId = rec.Id;
            var baseName = string.IsNullOrWhiteSpace(cn.Name) ? $"{cn.Type.ToUpperInvariant()} {cn.Server}:{cn.Port}" : cn.Name;
            cn.Name = CoreConfigBuilder.AllocateUniqueNodeName(baseName, usedNames, nextSuffix);
            mergedNodes.Add(cn);
        }

        if (baseSub == null)
        {
            return new HydratedSubscription
            {
                Id = CustomOnlyProfileId,
                Name = Store.CurrentLanguage == "en" ? "Custom Nodes" : "自定义节点",
                Format = "custom",
                UpdatedAt = enabledCustom.Max(static c => c.UpdatedAt),
                Nodes = mergedNodes
            };
        }

        foreach (var subNode in baseSub.Nodes)
        {
            if (subNode == null) continue;
            var baseName = string.IsNullOrWhiteSpace(subNode.Name) ? "node" : subNode.Name;
            if (usedNames.Contains(baseName) || CoreConfigBuilder.ReservedNodeNamesIgnoreCase.Contains(baseName))
            {
                var renamed = subNode.Clone();
                renamed.Name = CoreConfigBuilder.AllocateUniqueNodeName(baseName, usedNames, nextSuffix);
                mergedNodes.Add(renamed);
            }
            else
            {
                usedNames.Add(baseName);
                nextSuffix.TryAdd(baseName, 2);
                mergedNodes.Add(subNode);
            }
        }

        var merged = new HydratedSubscription
        {
            Nodes = mergedNodes,
            PolicyGroups = baseSub.PolicyGroups,
            ClashRules = baseSub.ClashRules,
            ClashRuleProviders = baseSub.ClashRuleProviders,
            ClashProxyProviders = baseSub.ClashProxyProviders,
            ClashHosts = baseSub.ClashHosts,
            ClashDns = baseSub.ClashDns,
            Raw = baseSub.Raw
        };
        baseSub.CopyMetadataTo(merged);
        return merged;
    }

    public async Task<(HydratedSubscription Profile, BuiltCoreConfig Built)> BuildCurrentConfigInternalAsync()
    {
        var profile = GetEffectiveActiveProfile()
            ?? throw new InvalidOperationException(Store.GetSettings().Language == "en"
                ? "Please import a subscription profile or add a custom node first."
                : "请先导入订阅配置或添加自定义节点。");

        var settings = Store.GetSettings();
        var hasGeo = Core.EnsureAndCheckGeoData(settings.CoreType);
        if (settings.BlockQuic && !hasGeo)
            Core.AppendGuiLog("BlockQuic skipped because GeoData (fletch.fgd / geosite.dat) is missing.");
        (_activeKernelSmart, _activeKernelSmartMode) = await Core.ProbeKernelSmartCapabilityAsync().ConfigureAwait(false);

        var extraRules = new List<string>(LocalRulesEngine.BuildRuleLines(Store.ListLocalRules()));
        foreach (var crs in Store.GetAllHydratedCustomRuleSets(enabledOnly: true))
            if (crs.Rules.Count > 0) extraRules.AddRange(crs.Rules);

        var built = CoreConfigBuilder.Build(profile, new CoreConfigBuildOptions
        {
            Settings = settings,
            Selected = Store.SelectedNode,
            ClashApiSecret = Core.ClashApiSecret,
            KernelSmart = _activeKernelSmart,
            KernelSmartMode = _activeKernelSmartMode,
            HasGeoData = hasGeo,
            ExtraRules = extraRules
        });

        if (built.IncompatibleNodes > 0)
            Core.AppendGuiLog($"Fletch compatibility filter skipped {built.IncompatibleNodes} unsupported node(s) ({CoreConfigBuilder.FormatCompatibilityReasonSummary(built.IncompatibleReasons, isEn: true)}).");

        return (profile, built);
    }

    // --- System Proxy, TUN, Mode & Node Selection ---

    public Task SetSystemProxyAsync(bool enable, CancellationToken ct = default) =>
        Operations.RunLatestAsync(CoreLifecycleLane, async opCt =>
        {
            var settings = Store.GetSettings();
            if (enable)
            {
                if (!Core.IsRunning)
                    throw new InvalidOperationException(settings.Language == "en" ? "Start the core first." : "请先启动内核。");
                if (settings.EnableTun)
                    throw new InvalidOperationException(settings.Language == "en"
                        ? "Disable TUN mode before enabling System Proxy."
                        : "TUN 模式开启时无需启用系统代理，请先关闭 TUN 模式。");
                if (await SystemProxy.EnableOwnedProxyAsync(settings.MixedPort, opCt).ConfigureAwait(false))
                {
                    _systemProxyOn = _intendedSystemProxyOn = true;
                    SystemProxy.StartGuard(() => (_systemProxyOn && Core.IsRunning, Store.CurrentMixedPort));
                }
            }
            else
            {
                SystemProxy.StopGuard();
                await SystemProxy.DisableOwnedProxyAsync().ConfigureAwait(false);
                _systemProxyOn = _intendedSystemProxyOn = false;
            }
            RaiseStateChanged();
        }, ct);

    public Task SetSmartModeAsync(string mode, CancellationToken ct = default)
    {
        var prev = Store.GetSettings().SmartMode;
        Store.UpdateSettings(s => s.SmartMode = mode);
        Volatile.Read(ref _smart)?.SetMode(mode);
        return RestartOrNotifyAsync(
            !string.Equals(prev, mode, StringComparison.OrdinalIgnoreCase) &&
            (Core.IsRunning || _coreIntendedRunning) && _activeKernelSmart && _activeKernelSmartMode, ct);
    }

    public async Task SetLogLevelAsync(string rawLevel, CancellationToken ct = default)
    {
        var normalized = AppConstants.NormalizeLogLevel(rawLevel);
        var prev = Store.GetSettings().LogLevel;
        var settings = Store.UpdateSettings(s => s.LogLevel = normalized);
        if (Core.IsRunning)
        {
            try
            {
                await Api.PatchLogLevelAsync(AppConstants.ToKernelLogLevel(normalized, settings.CoreType), ct).ConfigureAwait(false);
                Core.AppendGuiLog($"Core log level switched to {normalized} (live).");
            }
            catch (OperationCanceledException) { throw; }
            catch
            {
                if (!string.Equals(prev, normalized, StringComparison.OrdinalIgnoreCase))
                {
                    await RestartCoreIfRunningAsync(ct).ConfigureAwait(false);
                    return;
                }
            }
        }
        RaiseStateChanged();
    }

    public async Task<bool> SetTunMtuAsync(int rawMtu, CancellationToken ct = default)
    {
        var normalized = AppConstants.NormalizeTunMtu(rawMtu);
        var prev = AppConstants.NormalizeTunMtu(Store.GetSettings().TunMtu);
        var settings = Store.UpdateSettings(s => s.TunMtu = normalized);
        var hotSwitched = false;
        if (Core.IsRunning && settings.EnableTun)
        {
            if (Core.ActiveCoreType == AppConstants.CoreTypeFletch)
            {
                try
                {
                    await Api.PatchTunMtuAsync(normalized, ct).ConfigureAwait(false);
                    if (_runningTopology != null) _runningTopology = _runningTopology with { TunMtu = normalized };
                    Core.AppendGuiLog($"TUN MTU switched to {normalized} (live).");
                    hotSwitched = true;
                }
                catch (OperationCanceledException) { throw; }
                catch
                {
                    if (prev != normalized) { await RestartCoreIfRunningAsync(ct).ConfigureAwait(false); return false; }
                }
            }
            else if (prev != normalized)
            {
                await RestartCoreIfRunningAsync(ct).ConfigureAwait(false);
                return false;
            }
        }
        RaiseStateChanged();
        return hotSwitched;
    }

    public Task SetTunStackAsync(string rawStack, CancellationToken ct = default)
    {
        var normalized = AppConstants.NormalizeTunStack(rawStack);
        var prev = AppConstants.NormalizeTunStack(Store.GetSettings().TunStack);
        var settings = Store.UpdateSettings(s => s.TunStack = normalized);
        return RestartOrNotifyAsync(Core.IsRunning && settings.EnableTun && !string.Equals(prev, normalized, StringComparison.OrdinalIgnoreCase), ct);
    }

    public async Task<(FletchGeodataCompileResult Result, bool HotReloaded)> CompileFletchGeoDataAsync(CancellationToken ct = default)
    {
        using var laneGuard = await Operations.AcquireCancellableGuardAsync(CoreLifecycleLane, cancelInFlight: false, ct: ct).ConfigureAwait(false);
        var opCt = laneGuard?.Token ?? ct;
        Core.EnsureAndCheckGeoData();
        if (Core.IsRunning && Core.ActiveCoreType == AppConstants.CoreTypeFletch)
        {
            await Core.SyncElevatedGeoDataAsync(opCt).ConfigureAwait(false);
            var res = await Api.CompileFletchGeoDataAsync(opCt).ConfigureAwait(false);
            Core.AppendGuiLog($"Hot-reloaded {AppConstants.FletchGeoDataFileName} (fgd-mmap): {res.GeositeCategories} GeoSite / {res.GeoipCategories} GeoIP ({res.FileSize} B, {res.CompileMs} ms).");
            RaiseStateChanged();
            return (res, true);
        }

        var offline = await Core.CompileFletchGeoDataOfflineAsync(ct: opCt).ConfigureAwait(false);
        RaiseStateChanged();
        return (offline, false);
    }

    public async Task UpdateGeoDataSafelyAsync(IProgress<double>? progress = null, CancellationToken ct = default, string? targetCoreType = null)
    {
        var effectiveCore = AppConstants.NormalizeCoreType(targetCoreType ?? Core.ActiveCoreType);
        var proxyPort = Core.IsRunning ? Store.GetSettings().MixedPort : 0;
        IDisposable? laneGuard = null;
        var stoppedForCommit = false;
        var hotFletchCommit = false;
        var wasSystemProxy = _systemProxyOn || _intendedSystemProxyOn;

        async Task StopForFallbackAsync()
        {
            wasSystemProxy = _systemProxyOn || _intendedSystemProxyOn;
            await StopCoreUnlockedAsync(rememberStopped: false).ConfigureAwait(false);
            stoppedForCommit = true;
        }

        async Task CompileOfflineSafeAsync(string failVerb, bool rethrowCancel)
        {
            try { await Core.CompileFletchGeoDataOfflineAsync(ct: ct).ConfigureAwait(false); }
            catch (OperationCanceledException) when (rethrowCancel) { throw; }
            catch (Exception ex) { Core.AppendGuiLog($"Offline .fgd compile {failVerb}: {ex.Message}"); }
        }

        try
        {
            await Updates.UpdateGeoDataAsync(
                proxyPort, progress,
                beforeCommitAsync: async () =>
                {
                    laneGuard = await Operations.AcquireExclusiveGuardAsync(CoreLifecycleLane, cancelInFlight: true, ct: ct).ConfigureAwait(false);
                    if (Core.IsRunning && Core.ActiveCoreType == AppConstants.CoreTypeFletch) { hotFletchCommit = true; return; }
                    if (Core.IsRunning || _coreIntendedRunning) await StopForFallbackAsync().ConfigureAwait(false);
                },
                ct, targetCoreType: effectiveCore).ConfigureAwait(false);

            var stagedFgd = Path.Combine(Core.CoreDataDirectory, "fletch.fgd.stage");
            var canHotFletch = hotFletchCommit && Core.IsRunning && Core.ActiveCoreType == AppConstants.CoreTypeFletch;
            void CommitStagedFgd()
            {
                if (!File.Exists(stagedFgd)) return;
                FileUtils.ReplaceFile(stagedFgd, Core.FletchGeoDataPath);
                Updates.CommitFletchGeoDataTimestamp();
            }

            if (effectiveCore == AppConstants.CoreTypeFletch && File.Exists(stagedFgd))
            {
                if (canHotFletch)
                {
                    try
                    {
                        await Core.SyncElevatedGeoDataAsync(ct).ConfigureAwait(false);
                        var reloaded = await Api.ReloadFletchGeoDataAsync(ct).ConfigureAwait(false);
                        if (File.Exists(stagedFgd))
                            try { FileUtils.ReplaceFile(stagedFgd, Core.FletchGeoDataPath); } catch { FileUtils.TryDelete(stagedFgd); }
                        Updates.CommitFletchGeoDataTimestamp();
                        var asnSuffix = reloaded.HasAsn ? $" / {reloaded.AsnRanges} ASN" : "";
                        Core.AppendGuiLog($"Hot-reloaded {AppConstants.FletchGeoDataFileName} from {AppConstants.FletchGeoDataRepo}: {reloaded.GeositeCategories} GeoSite / {reloaded.GeoipCategories} GeoIP{asnSuffix} ({reloaded.FileSize} B).");
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex)
                    {
                        Core.AppendGuiLog($"Hot .fgd reload via /fletch/geodata/reload failed ({ex.Message}); stopping core to commit staged file.");
                        await StopForFallbackAsync().ConfigureAwait(false);
                        CommitStagedFgd();
                    }
                }
                else
                {
                    CommitStagedFgd();
                }
            }
            else if (effectiveCore == AppConstants.CoreTypeFletch && Core.IsFletchInstalled && Core.HasValidDatGeoFiles())
            {
                if (canHotFletch)
                {
                    try
                    {
                        await Core.SyncElevatedGeoDataAsync(ct).ConfigureAwait(false);
                        var compiled = await Api.CompileFletchGeoDataAsync(ct).ConfigureAwait(false);
                        Core.AppendGuiLog($"Hot-reloaded {AppConstants.FletchGeoDataFileName} (fgd-mmap): {compiled.GeositeCategories} GeoSite / {compiled.GeoipCategories} GeoIP ({compiled.FileSize} B, {compiled.CompileMs} ms).");
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex)
                    {
                        Core.AppendGuiLog($"Hot .fgd compile via /fletch/geodata/compile failed ({ex.Message}); falling back to offline compile and restart.");
                        await StopForFallbackAsync().ConfigureAwait(false);
                        await CompileOfflineSafeAsync("failed", rethrowCancel: false).ConfigureAwait(false);
                    }
                }
                else
                {
                    await CompileOfflineSafeAsync("skipped", rethrowCancel: true).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            if (laneGuard != null)
            {
                try
                {
                    if (stoppedForCommit && !_shuttingDown)
                        await StartCoreUnlockedAsync(CancellationToken.None, preserveSystemProxy: wasSystemProxy).ConfigureAwait(false);
                    else
                        RaiseStateChanged();
                }
                catch (Exception ex) { Core.AppendGuiLog($"Failed to restart core after GeoData update: {ex.Message}"); }
                finally { laneGuard.Dispose(); }
            }
        }
    }

    private async Task<T> RunWithCoreCommitGuardAsync<T>(
        string targetCoreType, string label, Func<int, Func<Task>, Task<T>> executeAsync,
        Func<T, Task>? afterCommitAsync = null, bool alwaysRaiseStateChanged = false, CancellationToken ct = default)
    {
        var proxyPort = Core.IsRunning ? Store.CurrentMixedPort : 0;
        IDisposable? laneGuard = null;
        var stoppedForCommit = false;
        var wasSystemProxy = _systemProxyOn || _intendedSystemProxyOn;

        try
        {
            var result = await executeAsync(proxyPort, async () =>
            {
                laneGuard = await Operations.AcquireExclusiveGuardAsync(CoreLifecycleLane, cancelInFlight: true, ct: ct).ConfigureAwait(false);
                if (Core.ActiveCoreType == targetCoreType && (Core.IsRunning || _coreIntendedRunning))
                {
                    wasSystemProxy = _systemProxyOn || _intendedSystemProxyOn;
                    await StopCoreUnlockedAsync(rememberStopped: false).ConfigureAwait(false);
                    stoppedForCommit = true;
                }
            }).ConfigureAwait(false);

            if (afterCommitAsync != null) await afterCommitAsync(result).ConfigureAwait(false);
            return result;
        }
        finally
        {
            if (laneGuard != null)
            {
                try
                {
                    if (stoppedForCommit && !_shuttingDown)
                        await StartCoreUnlockedAsync(CancellationToken.None, preserveSystemProxy: wasSystemProxy).ConfigureAwait(false);
                }
                catch (Exception ex) { Core.AppendGuiLog($"Failed to restart core after {label} update: {ex.Message}"); }
                finally { laneGuard.Dispose(); }
            }
            if (alwaysRaiseStateChanged) RaiseStateChanged();
        }
    }

    public Task<string> UpdateFletchCoreSafelyAsync(IProgress<double>? progress = null, CancellationToken ct = default, string? overrideReleaseApiUrl = null) =>
        RunWithCoreCommitGuardAsync(
            AppConstants.CoreTypeFletch, "Fletch",
            (proxyPort, beforeCommit) => Updates.DownloadFletchCoreAsync(proxyPort, progress, ct, beforeCommitAsync: beforeCommit, overrideReleaseApiUrl: overrideReleaseApiUrl),
            afterCommitAsync: async ver =>
            {
                if (Core.ActiveCoreType == AppConstants.CoreTypeFletch)
                {
                    await Core.GetCoreVersionAsync(CancellationToken.None).ConfigureAwait(false);
                    (_activeKernelSmart, _activeKernelSmartMode) = await Core.ProbeKernelSmartCapabilityAsync(CancellationToken.None).ConfigureAwait(false);
                }
                Core.AppendGuiLog($"[gui] Updated Fletch core to v{ver}.");
            },
            alwaysRaiseStateChanged: true, ct: ct);

    public string? GetAvailableCoreUpdateVersion(string? coreType, string? currentCoreVersion)
    {
        var latest = _detectedCoreUpdateVersion;
        if (string.IsNullOrWhiteSpace(latest) || string.IsNullOrWhiteSpace(currentCoreVersion) ||
            !string.Equals(_detectedCoreUpdateType, AppConstants.NormalizeCoreType(coreType), StringComparison.Ordinal))
            return null;
        return UpdateService.CompareVersionTags(latest, currentCoreVersion) > 0 ? latest : null;
    }

    public void RecordDetectedCoreUpdate(string coreType, string? latestVersion, string? currentVersion)
    {
        var normType = AppConstants.NormalizeCoreType(coreType);
        var nextVer = !string.IsNullOrWhiteSpace(latestVersion) && !string.IsNullOrWhiteSpace(currentVersion) &&
            UpdateService.CompareVersionTags(latestVersion, currentVersion) > 0
            ? latestVersion.Trim().TrimStart('v', 'V') : null;
        if (string.Equals(_detectedCoreUpdateType, normType, StringComparison.Ordinal) &&
            string.Equals(_detectedCoreUpdateVersion, nextVer, StringComparison.Ordinal))
            return;
        (_detectedCoreUpdateType, _detectedCoreUpdateVersion) = (normType, nextVer);
        RaiseStateChanged();
    }

    public async Task CheckCoreUpdateSilentlyAsync(bool skipInitialDelay = false, string? overrideReleaseApiUrl = null, CancellationToken ct = default)
    {
        if (_shuttingDown || (IsBackgroundDeepSleep && overrideReleaseApiUrl == null)) return;

        var initSettings = Store.GetSettings();
        var initKey = $"{AppConstants.NormalizeCoreType(initSettings.CoreType)}|{initSettings.CoreSource ?? "custom"}";
        var initUsedProxy = Core.IsRunning && Store.CurrentMixedPort > 0;
        var now = Environment.TickCount64;

        if (overrideReleaseApiUrl == null && string.Equals(_lastCoreCheckKey, initKey, StringComparison.Ordinal))
        {
            if (_lastCoreCheckSucceeded && now - _lastCoreCheckTick < 30 * 60 * 1000L) return;
            if (!_lastCoreCheckSucceeded && _lastCoreCheckUsedProxy == initUsedProxy && now - _lastCoreCheckTick < 5 * 60 * 1000L) return;
        }
        if (Interlocked.CompareExchange(ref _coreCheckInFlight, 1, 0) != 0) return;

        var (key, usedProxy) = (initKey, initUsedProxy);
        try
        {
            if (!skipInitialDelay && !_coreCheckInitialDelayDone)
            {
                _coreCheckInitialDelayDone = true;
                await Task.Delay(1500, ct).ConfigureAwait(false);
            }
            if (_shuttingDown || (IsBackgroundDeepSleep && overrideReleaseApiUrl == null)) return;

            var settings = Store.GetSettings();
            var coreType = AppConstants.NormalizeCoreType(settings.CoreType);
            var coreSource = settings.CoreSource ?? "custom";
            var proxyPort = Core.IsRunning ? Store.CurrentMixedPort : 0;
            (key, usedProxy) = ($"{coreType}|{coreSource}", proxyPort > 0);

            if (Core.ResolveBinaryPathForCore(coreType) == null) { RecordDetectedCoreUpdate(coreType, null, null); return; }

            var curVer = Core.GetCachedVersion() ?? await Core.GetCoreVersionAsync(ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(curVer)) return;

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(12));
            var info = await Updates.CheckCoreVersionUpdateAsync(coreType, coreSource, curVer, proxyPort, timeoutCts.Token, overrideReleaseApiUrl).ConfigureAwait(false);

            (_lastCoreCheckKey, _lastCoreCheckUsedProxy, _lastCoreCheckSucceeded, _lastCoreCheckTick) = (key, usedProxy, true, Environment.TickCount64);
            RecordDetectedCoreUpdate(coreType, info.HasUpdate ? info.LatestVersion : null, curVer);
        }
        catch { (_lastCoreCheckKey, _lastCoreCheckUsedProxy, _lastCoreCheckSucceeded, _lastCoreCheckTick) = (key, usedProxy, false, Environment.TickCount64); }
        finally { Interlocked.Exchange(ref _coreCheckInFlight, 0); }
    }

    private async Task<string> InstallCoreAndSwitchAsync(
        string targetCoreType, bool needsGeo, bool geoOptional, Func<IProgress<double>?, Task<string>> downloadCoreAsync,
        string coreNameEn, string coreNameZh, string geoStartEn, string geoStartZh, string geoProgEn, string geoProgZh,
        IProgress<(double Progress, string Stage)>? progress, CancellationToken ct)
    {
        var isEn = string.Equals(Store.CurrentLanguage, "en", StringComparison.OrdinalIgnoreCase);
        var coreWeight = needsGeo ? 0.65 : 1.0;

        progress?.Report((0, isEn ? $"Downloading {coreNameEn} and verifying SHA-256..." : $"正在下载 {coreNameZh} 并校验 SHA-256..."));
        var ver = await downloadCoreAsync(progress == null
            ? null
            : new Progress<double>(p => progress.Report((p * coreWeight, isEn ? $"Downloading {coreNameEn}..." : $"正在下载 {coreNameZh}...")))).ConfigureAwait(false);

        if (needsGeo)
        {
            progress?.Report((coreWeight, isEn ? geoStartEn : geoStartZh));
            var geoProgress = progress == null
                ? null
                : new Progress<double>(p => progress.Report((coreWeight + p * (1.0 - coreWeight), isEn ? geoProgEn : geoProgZh)));
            try { await UpdateGeoDataSafelyAsync(geoProgress, ct, targetCoreType: targetCoreType).ConfigureAwait(false); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) when (geoOptional) { Core.AppendGuiLog($"[gui] Optional {coreNameEn} rule index fetch skipped during core install: {ex.Message}"); }
        }

        if (Core.ActiveCoreType != targetCoreType)
        {
            var shortName = targetCoreType == AppConstants.CoreTypeFletch ? "Fletch" : "Mihomo";
            progress?.Report((1.0, isEn ? $"Switching active core to {shortName}..." : $"正在切换运行内核至 {shortName}..."));
            await SwitchCoreTypeAsync(targetCoreType, ct).ConfigureAwait(false);
        }
        else
        {
            progress?.Report((1.0, isEn ? $"{coreNameEn} ready." : $"{coreNameZh}已就绪。"));
            RaiseStateChanged();
        }
        return ver;
    }

    public Task<string> InstallAndSwitchToFletchAsync(IProgress<(double Progress, string Stage)>? progress = null, CancellationToken ct = default) =>
        InstallCoreAndSwitchAsync(
            AppConstants.CoreTypeFletch,
            needsGeo: !FileUtils.IsValidFletchGeoFile(Core.FletchGeoDataPath) && !Core.HasValidDatGeoFiles(),
            geoOptional: true,
            downloadCoreAsync: p => UpdateFletchCoreSafelyAsync(p, ct),
            "Fletch Core", "Fletch 内核",
            "Downloading Fletch fast rule index (fletch.fgd)...", "正在下载 Fletch 快速规则索引 (fletch.fgd)...",
            "Downloading Fletch rule index...", "正在下载 Fletch 规则索引...",
            progress, ct);

    public Task<string> UpdateCoreSafelyAsync(string source, IProgress<double>? progress = null, CancellationToken ct = default, bool allowWhenFletchActive = false)
    {
        if (!allowWhenFletchActive && Core.ActiveCoreType == AppConstants.CoreTypeFletch)
        {
            var isEn = string.Equals(Store.CurrentLanguage, "en", StringComparison.OrdinalIgnoreCase);
            throw new InvalidOperationException(isEn
                ? "Fletch core is currently active and does not use Mihomo GitHub releases. Switch to Mihomo core first to download or update Mihomo."
                : "当前运行的是 Fletch 专属内核，不会从 Mihomo 发布源覆盖更新。如需下载或更新 Mihomo，请先切换至 Mihomo 内核。");
        }
        return RunWithCoreCommitGuardAsync(
            AppConstants.CoreTypeMihomo, "Mihomo",
            (proxyPort, beforeCommit) => Updates.DownloadMihomoCoreAsync(source, proxyPort, progress, ct, beforeCommitAsync: beforeCommit), ct: ct);
    }

    public Task<string> InstallAndSwitchToMihomoAsync(string source, IProgress<(double Progress, string Stage)>? progress = null, CancellationToken ct = default) =>
        InstallCoreAndSwitchAsync(
            AppConstants.CoreTypeMihomo,
            needsGeo: !Core.HasMihomoRequiredGeoData(),
            geoOptional: false,
            downloadCoreAsync: p => UpdateCoreSafelyAsync(source, p, ct, allowWhenFletchActive: true),
            "Mihomo core", "Mihomo 内核",
            "Downloading GeoData required by Mihomo...", "正在下载 Mihomo 所需的 GeoData 规则库...",
            "Downloading GeoData for Mihomo...", "正在下载 Mihomo 规则库...",
            progress, ct);

    public Task<bool> SetTunModeAsync(bool enable, CancellationToken ct = default) =>
        Operations.RunLatestAsync(CoreLifecycleLane, async opCt =>
        {
            var prevSettings = Store.GetSettings();
            var prevTun = prevSettings.EnableTun;
            var wasRunning = Core.IsRunning || _coreIntendedRunning;
            var wasSysProxy = _systemProxyOn || _intendedSystemProxyOn;

            if (enable && wasRunning)
                await Core.EnsureElevatedTunHelperAsync(prevSettings.Language, opCt).ConfigureAwait(false);

            opCt.ThrowIfCancellationRequested();
            Store.UpdateSettings(s => s.EnableTun = enable);
            var settings = Store.GetSettings();

            try
            {
                if (wasRunning)
                {
                    await Operations.CancelLaneAsync(ProbeAndTestLane).ConfigureAwait(false);
                    var restoreSysProxy = prevTun && !enable ? settings.AutoSetSystemProxy : wasSysProxy;
                    await StopCoreUnlockedAsync(rememberStopped: false).ConfigureAwait(false);
                    opCt.ThrowIfCancellationRequested();
                    await StartCoreUnlockedAsync(opCt, preserveSystemProxy: restoreSysProxy).ConfigureAwait(false);
                }
                else
                {
                    RaiseStateChanged();
                }

                if (!IsCustomDataDirectory)
                    _ = AutoLaunchService.ApplyAsync(settings.AutoLaunch, settings.SilentStart, elevatedForTun: false, interactive: false);
                return true;
            }
            catch (OperationCanceledException) { throw; }
            catch
            {
                await RevertAndRecoverCoreAsync(() => Store.UpdateSettings(s => s.EnableTun = prevTun), wasRunning, wasSysProxy).ConfigureAwait(false);
                throw;
            }
        }, ct);

    public async Task<bool> RelaunchElevatedAndShutdownAsync(bool forTun, bool startCoreOnBoot = false)
    {
        var prevTun = Store.GetSettings().EnableTun;
        var prevLastRunning = Store.LastRunning;

        if (forTun) Store.UpdateSettings(s => s.EnableTun = true);
        if (startCoreOnBoot || Core.IsRunning) Store.LastRunning = true;

        if (!AdminService.IsAdministrator())
        {
            if (!AdminService.LaunchElevatedHandoff(hidden: false, _customDataDir))
            {
                if (forTun) Store.UpdateSettings(s => s.EnableTun = prevTun);
                Store.LastRunning = prevLastRunning;
                return false;
            }
            await ShutdownAsync().ConfigureAwait(false);
        }
        return true;
    }

    public async Task SetClashModeAsync(string nextMode, CancellationToken ct = default)
    {
        var initialPrev = Store.GetSettings().ClashMode;
        var needsLifecycleLane = string.Equals(initialPrev, "block", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(nextMode, "block", StringComparison.OrdinalIgnoreCase);

        if (!needsLifecycleLane)
        {
            var escalate = await Operations.RunLatestAsync(RoutingSelectionLane, async opCt =>
            {
                var prev = Store.GetSettings().ClashMode;
                if (string.Equals(prev, nextMode, StringComparison.OrdinalIgnoreCase)) return false;
                if (string.Equals(prev, "block", StringComparison.OrdinalIgnoreCase)) return true;

                var wasRunning = Core.IsRunning;
                Store.UpdateSettings(s => s.ClashMode = nextMode);
                try
                {
                    if (wasRunning)
                    {
                        if (nextMode == "global")
                            await Api.SelectProxyAsync(AppConstants.GlobalGroup, AppConstants.ProxyGroup, opCt).ConfigureAwait(false);
                        await Api.PatchModeAsync(nextMode, opCt).ConfigureAwait(false);
                    }
                    RaiseStateChanged();
                    return false;
                }
                catch (OperationCanceledException) { throw; }
                catch { Store.UpdateSettings(s => s.ClashMode = prev); RaiseStateChanged(); throw; }
            }, ct).ConfigureAwait(false);

            if (!escalate) return;
        }

        await Operations.RunLatestAsync(CoreLifecycleLane, async opCt =>
        {
            await Operations.CancelLaneAsync(RoutingSelectionLane).ConfigureAwait(false);
            var prev = Store.GetSettings().ClashMode;
            if (string.Equals(prev, nextMode, StringComparison.OrdinalIgnoreCase)) return;

            var wasRunning = Core.IsRunning || _coreIntendedRunning;
            var wasSysProxy = _systemProxyOn || _intendedSystemProxyOn;
            Store.UpdateSettings(s => s.ClashMode = nextMode);

            try
            {
                if (wasRunning)
                    await ReloadOrRestartCoreUnlockedAsync(opCt, preserveSystemProxy: null, closeExistingConnections: string.Equals(nextMode, "block", StringComparison.OrdinalIgnoreCase)).ConfigureAwait(false);
                else
                    RaiseStateChanged();
            }
            catch (OperationCanceledException) { throw; }
            catch
            {
                await RevertAndRecoverCoreAsync(() => Store.UpdateSettings(s => s.ClashMode = prev), wasRunning, wasSysProxy).ConfigureAwait(false);
                throw;
            }
        }, ct).ConfigureAwait(false);
    }

    public async Task SelectNodeAsync(string nodeOrGroupName, CancellationToken ct = default)
    {
        var needsFallbackRestart = await Operations.RunLatestAsync(RoutingSelectionLane, async opCt =>
        {
            opCt.ThrowIfCancellationRequested();
            Store.SelectedNode = nodeOrGroupName;
            SignalWake(ref _sweepWakeTcs);
            var pin = Store.GetNodeOverride();
            if (pin != null && nodeOrGroupName is AppConstants.AutoGroup or AppConstants.SmartGroup && pin.Group != nodeOrGroupName)
            {
                pin.Group = nodeOrGroupName;
                Store.SetNodeOverride(pin);
                if (Core.IsRunning)
                    try { await Api.SelectProxyAsync(pin.Group, pin.Name, opCt).ConfigureAwait(false); } catch (OperationCanceledException) { throw; } catch { }
            }

            if (Core.IsRunning || _coreIntendedRunning)
            {
                if (nodeOrGroupName == AppConstants.FallbackGroup && _fallbackConfigDirty) return true;
                if (Core.IsRunning)
                {
                    await Api.SelectProxyAsync(AppConstants.ProxyGroup, nodeOrGroupName, opCt).ConfigureAwait(false);
                    var loopCt = _runtimeLoopsCts?.Token ?? CancellationToken.None;
                    if (nodeOrGroupName == AppConstants.AutoGroup)
                        _ = Task.Run(() => RunAutoSweepAsync(force: false, loopCt), loopCt);
                    else if (nodeOrGroupName == AppConstants.SmartGroup)
                        _ = Task.Run(() => RunSmartSweepAsync(force: false, loopCt), loopCt);
                }
            }
            RaiseStateChanged();
            return false;
        }, ct).ConfigureAwait(false);

        if (needsFallbackRestart)
        {
            await RestartCoreIfRunningAsync(ct).ConfigureAwait(false);
            RaiseStateChanged();
        }
    }

    public async Task<bool> SetActiveProfileFallbackNodesAsync(IReadOnlyList<FallbackNodeEntry>? entries, CancellationToken ct = default)
    {
        var activeId = Store.ActiveSubId;
        if (string.IsNullOrWhiteSpace(activeId)) return false;

        Store.SetSubscriptionFallbackNodes(activeId, entries);
        if (Core.IsRunning)
        {
            if (string.Equals(Store.SelectedNode, AppConstants.FallbackGroup, StringComparison.Ordinal))
            {
                await RestartCoreIfRunningAsync(ct).ConfigureAwait(false);
                return true;
            }
            _fallbackConfigDirty = true;
        }
        RaiseStateChanged();
        return false;
    }

    private static bool MatchesFallbackEntry(FallbackNodeEntry e, ProxyNode node, string fp) =>
        string.Equals(e.Name, node.Name, StringComparison.Ordinal) ||
        (!string.IsNullOrEmpty(fp) && string.Equals(e.Fingerprint, fp, StringComparison.Ordinal));

    private Task<bool> MutateFallbackNodesAsync(ProxyNode node, Action<List<FallbackNodeEntry>, string> mutate, CancellationToken ct)
    {
        var list = BuildNormalizedFallbackEntriesForActiveProfile();
        mutate(list, Fingerprints.NodeFingerprint(node));
        return SetActiveProfileFallbackNodesAsync(list, ct);
    }

    public Task<bool> SetFallbackPrimaryNodeAsync(ProxyNode node, CancellationToken ct = default) =>
        MutateFallbackNodesAsync(node, (list, fp) =>
        {
            list.RemoveAll(e => MatchesFallbackEntry(e, node, fp));
            list.Insert(0, new FallbackNodeEntry { Name = node.Name, Fingerprint = fp });
        }, ct);

    public Task<bool> AddFallbackBackupNodeAsync(ProxyNode node, CancellationToken ct = default) =>
        MutateFallbackNodesAsync(node, (list, fp) =>
        {
            if (!list.Any(e => MatchesFallbackEntry(e, node, fp)))
                list.Add(new FallbackNodeEntry { Name = node.Name, Fingerprint = fp });
        }, ct);

    public Task<bool> RemoveFallbackNodeAsync(ProxyNode node, CancellationToken ct = default) =>
        MutateFallbackNodesAsync(node, (list, fp) => list.RemoveAll(e => MatchesFallbackEntry(e, node, fp)), ct);

    private List<FallbackNodeEntry> BuildNormalizedFallbackEntriesForActiveProfile()
    {
        var profile = GetEffectiveActiveProfile();
        if (profile == null) return [];
        var resolvedNames = CoreConfigBuilder.ResolveCustomFallbackNames(profile, Store.GetSettings().CoreType);
        if (resolvedNames.Count == 0) return [];

        var nodeByName = new Dictionary<string, ProxyNode>(StringComparer.Ordinal);
        foreach (var n in profile.Nodes) nodeByName.TryAdd(n.Name, n);

        return resolvedNames.Select(name => new FallbackNodeEntry
        {
            Name = name,
            Fingerprint = nodeByName.TryGetValue(name, out var matched) ? Fingerprints.NodeFingerprint(matched) : null
        }).ToList();
    }

    public Task SetNodeOverrideAsync(string nodeName, CancellationToken ct = default) =>
        Operations.RunLatestAsync(RoutingSelectionLane, async opCt =>
        {
            opCt.ThrowIfCancellationRequested();
            var currentOuter = Store.SelectedNode;
            var group = currentOuter == AppConstants.AutoGroup ? AppConstants.AutoGroup : AppConstants.SmartGroup;
            Store.SetNodeOverride(new ManagedNodeOverride { Name = nodeName, Group = group, ProfileId = GetEffectiveActiveProfileId() ?? "" });
            _overrideFailStreak = 0;

            if (Core.IsRunning)
            {
                if (currentOuter is not (AppConstants.AutoGroup or AppConstants.SmartGroup))
                {
                    Store.SelectedNode = group;
                    await Api.SelectProxyAsync(AppConstants.ProxyGroup, group, opCt).ConfigureAwait(false);
                }
                await Api.SelectProxyAsync(group, nodeName, opCt).ConfigureAwait(false);
            }
            RaiseStateChanged();
        }, ct);

    public Task ClearNodeOverrideAsync(CancellationToken ct = default) =>
        Operations.RunLatestAsync(RoutingSelectionLane, async opCt =>
        {
            var prev = Store.GetNodeOverride();
            Store.SetNodeOverride(null);
            _overrideFailStreak = 0;
            if (Core.IsRunning && prev != null)
            {
                if (prev.Group == AppConstants.AutoGroup) await RunAutoSweepAsync(force: true, opCt).ConfigureAwait(false);
                else await RunSmartSweepAsync(force: true, opCt).ConfigureAwait(false);
            }
            RaiseStateChanged();
        }, ct);

    public Task<Dictionary<string, int?>> TestAllNodesDelayAsync(Action<string, int?>? onNodeTested = null, CancellationToken ct = default) =>
        Operations.RunLatestAsync(ProbeAndTestLane, async opCt =>
        {
            var results = new Dictionary<string, int?>(StringComparer.Ordinal);
            if (!Core.IsRunning) return results;

            using var linked = CancellationTokenSource.CreateLinkedTokenSource(opCt, _runtimeLoopsCts?.Token ?? CancellationToken.None);
            var testCt = linked.Token;

            var allNodes = await GetAllDisplayNodesAsync(testCt).ConfigureAwait(false);
            var activeCore = Core.ActiveCoreType;
            var nodes = allNodes.Where(n => CoreConfigBuilder.IsNodeSupportedByCore(n, activeCore, out _)).ToList();
            var testUrl = Store.GetSettings().TestUrl;

            var samples = await RunBoundedAsync(nodes, 8, testCt, async node =>
            {
                var (p, s) = await Api.TestNodeDelayDualAsync(node.Name, testUrl, force: true, testCt).ConfigureAwait(false);
                lock (results) results[node.Name] = p ?? s;
                onNodeTested?.Invoke(node.Name, p ?? s);
                return new SmartProbeSample(node.Name, p, s, IsFresh: true);
            }).ConfigureAwait(false);

            testCt.ThrowIfCancellationRequested();
            Smart.RecordSweep(samples);

            if (Store.GetNodeOverride() == null)
            {
                var bestAuto = samples
                    .Where(static s => s.PrimaryDelayMs is > 0 && !PolicyGroupNormalizer.IsInfoPseudoNodeName(s.Name))
                    .OrderBy(static s => s.PrimaryDelayMs!.Value)
                    .FirstOrDefault();
                if (!string.IsNullOrEmpty(bestAuto.Name))
                    try { await Api.SelectProxyAsync(AppConstants.AutoGroup, bestAuto.Name, testCt).ConfigureAwait(false); } catch (OperationCanceledException) { throw; } catch { }

                var routableNodes = FilterRoutableNodes(nodes);
                var smartNames = NodeRegionDetector.FilterSmartRegionMembers(routableNodes, routableNodes.Select(static n => n.Name).ToList(), Store.GetSettings().SmartRegions);
                var smartGrp = await Api.GetProxyGroupAsync(AppConstants.SmartGroup, testCt).ConfigureAwait(false);
                var bestSmart = Smart.ChooseBestNode(smartNames, smartGrp?.Now, samples.Select(static s => s.Name).ToHashSet(StringComparer.Ordinal));
                if (!string.IsNullOrEmpty(bestSmart))
                    try { await Api.SelectProxyAsync(AppConstants.SmartGroup, bestSmart, testCt).ConfigureAwait(false); } catch (OperationCanceledException) { throw; } catch { }
            }

            _initialReachabilityDone = true;
            RaiseStateChanged();
            return results;
        }, ct);

    public async Task<List<ProxyNode>> GetAllDisplayNodesAsync(CancellationToken ct = default)
    {
        var fullKey = $"{BaseDisplayNodesKey}|{Core.IsRunning}";
        var baseNodes = GetOrBuildBaseDisplayNodes();
        if (baseNodes.Count == 0 && Store.ActiveSubId == null)
        {
            _cachedDisplayNodes = [];
            _cachedDisplayNodesKey = fullKey;
            return [];
        }

        if (Core.IsRunning && Store.GetSubscriptionMetadata(Store.ActiveSubId) is { ProviderCount: > 0 })
        {
            var list = new List<ProxyNode>(baseNodes);
            try
            {
                var provNodes = await Api.GetProviderNodesAsync(ct).ConfigureAwait(false);
                var seen = list.Select(static n => n.Name).ToHashSet(StringComparer.Ordinal);
                foreach (var pn in provNodes)
                    if (seen.Add(pn.Name)) list.Add(pn);
            }
            catch { }
            (_cachedDisplayNodes, _cachedDisplayNodesKey) = (list, fullKey);
            return list;
        }

        if (_cachedDisplayNodes == null || !string.Equals(_cachedDisplayNodesKey, fullKey, StringComparison.Ordinal))
            (_cachedDisplayNodes, _cachedDisplayNodesKey) = (baseNodes, fullKey);
        return _cachedDisplayNodes;
    }

    // --- Standalone Custom Nodes CRUD ---

    public async Task<CustomNodeRecord> SaveCustomNodeAsync(CustomNodeRecord record, CancellationToken ct = default)
    {
        var oldName = !string.IsNullOrWhiteSpace(record.Id) ? Store.GetCustomNode(record.Id)?.Node.Name : null;
        var saved = Store.SaveCustomNode(record);
        if (!string.IsNullOrEmpty(oldName) &&
            !string.Equals(oldName, saved.Node.Name, StringComparison.Ordinal) &&
            string.Equals(Store.SelectedNode, oldName, StringComparison.Ordinal))
            Store.SelectedNode = saved.Node.Name;

        await RestartOrNotifyAsync(Core.IsRunning || _coreIntendedRunning, ct).ConfigureAwait(false);
        return saved;
    }

    public async Task<List<CustomNodeRecord>> ImportCustomNodesAsync(string rawText, string defaultHostPortProto = "socks5", CancellationToken ct = default)
    {
        var parsed = ShareLinkParser.ParseCustomNodeBatchInput(rawText, defaultHostPortProto);
        if (parsed.Count == 0)
        {
            var isEn = string.Equals(Store.CurrentLanguage, "en", StringComparison.OrdinalIgnoreCase);
            throw new InvalidDataException(isEn ? "No valid share links or proxy endpoints found." : "未能识别有效的节点分享链接或代理地址。");
        }
        var saved = Store.SaveCustomNodesBatch(parsed);
        await RestartOrNotifyAsync(Core.IsRunning || _coreIntendedRunning, ct).ConfigureAwait(false);
        return saved;
    }

    public async Task<bool> RemoveCustomNodeAsync(string id, CancellationToken ct = default)
    {
        var existing = Store.GetCustomNode(id);
        if (!Store.RemoveCustomNode(id)) return false;

        if (existing != null)
        {
            if (string.Equals(Store.SelectedNode, existing.Node.Name, StringComparison.Ordinal))
                Store.SelectedNode = AppConstants.AutoGroup;
            if (string.Equals(Store.GetNodeOverride()?.Name, existing.Node.Name, StringComparison.Ordinal))
                Store.SetNodeOverride(null);
        }

        if (Core.IsRunning || _coreIntendedRunning)
        {
            if (GetEffectiveActiveProfile() == null) await StopCoreAsync(rememberStopped: true, ct).ConfigureAwait(false);
            else await RestartCoreIfRunningAsync(ct).ConfigureAwait(false);
        }
        else
        {
            RaiseStateChanged();
        }
        return true;
    }

    // --- Subscriptions Management ---

    public static string GenerateRandomProfileName(IReadOnlyCollection<string>? existingNames = null)
    {
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ";
        static string RandomLetters(int len) => string.Create(len, alphabet, static (span, alpha) =>
        {
            for (var i = 0; i < span.Length; i++) span[i] = alpha[RandomNumberGenerator.GetInt32(alpha.Length)];
        });

        for (var attempt = 0; attempt < 32; attempt++)
        {
            var candidate = RandomLetters(attempt < 24 ? 4 : 6);
            if (existingNames == null || !existingNames.Contains(candidate, StringComparer.OrdinalIgnoreCase))
                return candidate;
        }
        return RandomLetters(6);
    }

    private static HydratedSubscription ApplyParsedSubscription(HydratedSubscription target, ParsedSubscriptionResult parsed, string raw, long nowMs)
    {
        target.Format = parsed.Format;
        target.UpdatedAt = nowMs;
        target.Nodes = parsed.Nodes;
        target.PolicyGroups = parsed.PolicyGroups;
        target.ClashRules = parsed.ClashRules;
        target.ClashRuleProviders = parsed.ClashRuleProviders;
        target.ClashProxyProviders = parsed.ClashProxyProviders;
        target.ClashHosts = parsed.ClashHosts;
        target.ClashDns = parsed.ClashDns;
        target.Raw = raw;
        return target;
    }

    public async Task<HydratedSubscription> AddSubscriptionAsync(string? customName, string inputUrlOrText, CancellationToken ct = default)
    {
        var trimmed = (inputUrlOrText ?? "").Trim();
        if (string.IsNullOrEmpty(trimmed)) throw new ArgumentException("Please provide a subscription URL or share links.");

        var proxyPort = Core.IsRunning ? Store.GetSettings().MixedPort : 0;
        var existingNames = Store.ListSubscriptions().Select(static s => s.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var resolvedName = string.IsNullOrWhiteSpace(customName) ? GenerateRandomProfileName(existingNames) : customName.Trim();

        ParsedSubscriptionResult parsed;
        string raw, url = "";
        SubscriptionUserInfo? userInfo = null;

        var isSingleLineHttpUrl = !trimmed.Contains('\n') && !trimmed.Contains('\r') &&
            (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase));
        if (isSingleLineHttpUrl)
        {
            var fetched = await SubscriptionService.FetchSubscriptionAsync(trimmed, proxyPort, ct).ConfigureAwait(false);
            if (fetched.Parsed.Nodes.Count == 0 && fetched.Parsed.ClashProxyProviders.Count == 0)
                throw new InvalidDataException("Subscription response did not contain any valid nodes or proxy-providers.");
            (parsed, raw, url, userInfo) = (fetched.Parsed, fetched.Raw, trimmed, fetched.UserInfo);
        }
        else
        {
            parsed = await SubscriptionService.ParseContentAsync(trimmed, ct).ConfigureAwait(false);
            if (parsed.Nodes.Count == 0 && parsed.ClashProxyProviders.Count == 0)
                throw new InvalidDataException("Could not parse any valid Clash nodes or share links.");
            raw = trimmed;
        }

        var sub = ApplyParsedSubscription(
            new HydratedSubscription { Id = Guid.NewGuid().ToString(), Name = resolvedName, Url = url, UserInfo = userInfo },
            parsed, raw, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        var saved = Store.SaveSubscription(sub, makeActiveIfNone: true);
        RaiseStateChanged();
        return saved;
    }

    public async Task<ProfileUpdateSummary> RefreshSubscriptionAsync(string id, CancellationToken ct = default)
    {
        var current = Store.GetSubscription(id, includeRaw: true) ?? throw new KeyNotFoundException("Subscription not found.");
        if (string.IsNullOrWhiteSpace(current.Url)) throw new InvalidOperationException("Local profiles do not have a remote URL to update.");

        var proxyPort = current.UpdateViaProxy && Core.IsRunning ? Store.GetSettings().MixedPort : 0;
        Store.UpdateSubscriptionMetadata(id, e => e.AutoUpdateLastAttemptAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

        var fetched = await SubscriptionService.FetchSubscriptionAsync(current.Url, proxyPort, ct).ConfigureAwait(false);
        if (fetched.Parsed.Nodes.Count == 0 && fetched.Parsed.ClashProxyProviders.Count == 0)
            throw new InvalidDataException("Subscription update returned 0 nodes and 0 proxy-providers; kept existing configuration.");

        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var next = ApplyParsedSubscription(new HydratedSubscription
        {
            Id = current.Id,
            Name = current.Name,
            Url = current.Url,
            AutoUpdateMinutes = current.AutoUpdateMinutes,
            UpdateViaProxy = current.UpdateViaProxy,
            AutoUpdateLastAttemptAt = nowMs,
            UserInfo = fetched.UserInfo ?? current.UserInfo
        }, fetched.Parsed, fetched.Raw, nowMs);

        var summary = Fingerprints.ComputeUpdateSummary(current, next);
        History.Save(current);
        var wasRunning = Store.ActiveSubId == id && (Core.IsRunning || _coreIntendedRunning);
        Store.SaveSubscription(next, makeActiveIfNone: false);

        if (wasRunning)
        {
            try { await RestartCoreIfRunningAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested || _shuttingDown) { throw; }
            catch
            {
                Store.SaveSubscription(current, makeActiveIfNone: false);
                if (_coreIntendedRunning && !Core.IsRunning && !_shuttingDown)
                    try { await StartCoreAsync(CancellationToken.None).ConfigureAwait(false); } catch { }
                RaiseStateChanged();
                throw;
            }
            finally { TrimCachesIfDeepSleeping(requestProcessCompaction: true); }
        }
        else
        {
            TrimCachesIfDeepSleeping(requestProcessCompaction: true);
            RaiseStateChanged();
        }
        return summary;
    }

    public async Task<HydratedSubscription> SaveRawSubscriptionContentAsync(string id, string rawContent, CancellationToken ct = default)
    {
        var current = Store.GetSubscription(id, includeRaw: true) ?? throw new KeyNotFoundException("Subscription not found.");
        var parsed = await SubscriptionService.ParseContentAsync(rawContent, ct).ConfigureAwait(false);
        if (parsed.Nodes.Count == 0 && parsed.ClashProxyProviders.Count == 0)
            throw new InvalidDataException("Edited content contains no supported nodes or proxy-providers.");

        History.Save(current);
        ApplyParsedSubscription(current, parsed, rawContent, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        var saved = Store.SaveSubscription(current, makeActiveIfNone: false);
        await RestartOrNotifyAsync(Store.ActiveSubId == id && Core.IsRunning, ct).ConfigureAwait(false);
        return saved;
    }

    public async Task RollbackSubscriptionAsync(string id, CancellationToken ct = default)
    {
        var prev = History.Load(id) ?? throw new InvalidOperationException("No previous version is available.");
        if (Store.GetSubscription(id, includeRaw: true) is { } cur) History.Save(cur);
        Store.SaveSubscription(prev, makeActiveIfNone: false);
        await RestartOrNotifyAsync(Store.ActiveSubId == id && Core.IsRunning, ct).ConfigureAwait(false);
    }

    public Task ActivateSubscriptionAsync(string id, CancellationToken ct = default) =>
        Operations.RunLatestAsync(CoreLifecycleLane, async opCt =>
        {
            if (Store.ActiveSubId == id) return;
            Store.ActiveSubId = id;
            Store.SetNodeOverride(null);
            await Operations.CancelLaneAsync(ProbeAndTestLane).ConfigureAwait(false);
            await Operations.CancelLaneAsync(RoutingSelectionLane).ConfigureAwait(false);
            if (Core.IsRunning || _coreIntendedRunning)
                await ReloadOrRestartCoreUnlockedAsync(opCt, preserveSystemProxy: null, closeExistingConnections: true).ConfigureAwait(false);
            else
                RaiseStateChanged();
        }, ct);

    // --- Policy Groups & Remote Rule-Sets ---

    private static (List<PolicyGroup> Prepared, List<PolicyGroup> Expanded) BuildPreparedPolicyGroups(HydratedSubscription sub, AppSettings settings)
    {
        var proxyNames = sub.Nodes.Where(n => CoreConfigBuilder.IsNodeSupportedByCore(n, settings.CoreType, out _)).Select(static n => n.Name).ToList();
        var prepared = PolicyGroupNormalizer.PrepareSourcePolicyGroups(sub.PolicyGroups, proxyNames, sub.ClashProxyProviders.Keys.ToList());
        return (prepared, PolicyGroupNormalizer.ApplySourceGroupSelections(prepared, proxyNames, settings.RuleGroupSelections));
    }

    public async Task<List<PolicyGroupViewItem>> GetPolicyGroupsViewAsync(CancellationToken ct = default)
    {
        var sub = GetEffectiveActiveProfile();
        var settings = Store.GetSettings();
        if (sub == null || settings.UseBuiltinRules) return [];

        var (prepared, expanded) = BuildPreparedPolicyGroups(sub, settings);
        var effectiveOverrides = CoreConfigBuilder.BuildEffectiveOverrides(prepared, settings.RuleOverrides);

        var allProxies = Core.IsRunning && expanded.Count > 0
            ? await Api.GetAllProxyStatesAsync(ct).ConfigureAwait(false) : null;

        var items = new List<PolicyGroupViewItem>(expanded.Count);
        foreach (var g in expanded)
        {
            var ov = effectiveOverrides.GetValueOrDefault(g.Name, "source");
            var sourceDefault = !string.IsNullOrEmpty(g.Default) ? g.Default : g.Members.FirstOrDefault() ?? AppConstants.AutoGroup;
            var currentOut = ResolveOverrideOutbound(ov, sourceDefault)!;
            if (Core.IsRunning && ov == "source")
            {
                ClashProxyState? live = null;
                if (allProxies != null) allProxies.TryGetValue(g.Name, out live);
                else live = await Api.GetProxyGroupAsync(g.Name, ct).ConfigureAwait(false);
                if (!string.IsNullOrEmpty(live?.Now)) currentOut = live.Now;
            }
            items.Add(new PolicyGroupViewItem
            {
                Name = g.Name,
                Type = g.Type,
                OverrideMode = ov,
                Selectable = g.Type == "select",
                CurrentOutbound = currentOut,
                Choices = g.Members
            });
        }
        return items;
    }

    private async Task ApplyInitialPolicyGroupSelectionsAsync(HydratedSubscription profile, AppSettings settings, BuiltCoreConfig built, CancellationToken ct)
    {
        var liveSelectGroups = new HashSet<string>(StringComparer.Ordinal);
        if (!settings.UseBuiltinRules && profile.PolicyGroups.Count > 0)
        {
            var pendingSelections = new List<(string Group, string Target)>();
            foreach (var g in built.ExpandedGroups)
            {
                if (g.Type != "select") continue;
                var ov = built.EffectiveOverrides.GetValueOrDefault(g.Name, "source");
                if (ov == "source") liveSelectGroups.Add(g.Name);

                var mapped = ResolveOverrideOutbound(ov, !string.IsNullOrEmpty(g.Default) ? g.Default : g.Members.FirstOrDefault());
                if (!string.IsNullOrEmpty(mapped) && !string.Equals(mapped, g.Members.FirstOrDefault(), StringComparison.Ordinal))
                    pendingSelections.Add((g.Name, mapped));
            }

            if (pendingSelections.Count > 0)
            {
                await RunBoundedAsync(pendingSelections, 8, ct, async item =>
                {
                    try { await Api.SelectProxyAsync(item.Group, item.Target, ct).ConfigureAwait(false); }
                    catch (OperationCanceledException) { throw; }
                    catch { }
                    return 0;
                }).ConfigureAwait(false);
            }
        }
        lock (_liveGroupsGate) _liveRoutedSelectGroups = liveSelectGroups;
    }

    private bool IsLiveRoutedSelectGroup(string groupName) { lock (_liveGroupsGate) return _liveRoutedSelectGroups.Contains(groupName); }

    public async Task SetPolicyGroupOverrideAsync(string groupName, string mode, CancellationToken ct = default)
    {
        var needsRestart = await Operations.RunLatestAsync(RoutingSelectionLane, async opCt =>
        {
            var settings = Store.UpdateSettings(s => s.RuleOverrides[groupName] = mode);
            if (!Core.IsRunning && !_coreIntendedRunning) { RaiseStateChanged(); return false; }

            if (Core.IsRunning && IsLiveRoutedSelectGroup(groupName))
            {
                try
                {
                    var target = ResolveOverrideOutbound(mode, null) ?? ResolveSavedOutboundForPolicyGroup(groupName, settings);
                    await Api.SelectProxyAsync(groupName, target, opCt).ConfigureAwait(false);
                    RaiseStateChanged();
                    return false;
                }
                catch (OperationCanceledException) { throw; }
                catch { }
            }
            return true;
        }, ct).ConfigureAwait(false);

        if (needsRestart) await RestartCoreIfRunningAsync(ct).ConfigureAwait(false);
    }

    private string ResolveSavedOutboundForPolicyGroup(string groupName, AppSettings settings)
    {
        if (GetEffectiveActiveProfile() is { } sub)
        {
            var (_, expanded) = BuildPreparedPolicyGroups(sub, settings);
            var match = expanded.FirstOrDefault(g => string.Equals(g.Name, groupName, StringComparison.Ordinal));
            var chosen = match?.Default ?? match?.Members.FirstOrDefault();
            if (!string.IsNullOrEmpty(chosen)) return MapOutboundToken(chosen);
        }
        return settings.RuleGroupSelections.TryGetValue(groupName, out var saved) && !string.IsNullOrWhiteSpace(saved)
            ? MapOutboundToken(saved) : AppConstants.AutoGroup;
    }

    public async Task SetPolicyGroupOutboundAsync(string groupName, string outbound, CancellationToken ct = default)
    {
        var needsRestart = await Operations.RunLatestAsync(RoutingSelectionLane, async opCt =>
        {
            Store.UpdateSettings(s => s.RuleGroupSelections[groupName] = outbound);
            if (Core.IsRunning)
            {
                try { await Api.SelectProxyAsync(groupName, MapOutboundToken(outbound), opCt).ConfigureAwait(false); }
                catch (OperationCanceledException) { throw; }
                catch { return true; }
            }
            else if (_coreIntendedRunning) return true;

            RaiseStateChanged();
            return false;
        }, ct).ConfigureAwait(false);

        if (needsRestart)
        {
            await RestartCoreIfRunningAsync(ct).ConfigureAwait(false);
            RaiseStateChanged();
        }
    }

    public async Task<HydratedCustomRuleSet> AddRemoteRuleSetAsync(string? name, string url, string target, CancellationToken ct = default)
    {
        var proxyPort = Core.IsRunning ? Store.GetSettings().MixedPort : 0;
        var rules = await SubscriptionService.FetchRemoteRuleSetAsync(url, target, proxyPort, ct).ConfigureAwait(false);
        var host = Uri.TryCreate(url.Trim(), UriKind.Absolute, out var u) ? u.Host : "Remote Rule";
        var saved = Store.SaveCustomRuleSet(new HydratedCustomRuleSet
        {
            Id = Guid.NewGuid().ToString(),
            Name = string.IsNullOrWhiteSpace(name) ? host : name.Trim(),
            Url = url.Trim(),
            Target = target,
            Enabled = true,
            Rules = rules,
            UpdatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
        });
        await RestartOrNotifyAsync(Core.IsRunning, ct).ConfigureAwait(false);
        return saved;
    }

    public async Task RefreshRemoteRuleSetAsync(string id, CancellationToken ct = default)
    {
        var existing = Store.GetCustomRuleSet(id) ?? throw new KeyNotFoundException("Rule-set not found.");
        var proxyPort = Core.IsRunning ? Store.GetSettings().MixedPort : 0;
        existing.AutoUpdateLastAttemptAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        try
        {
            existing.Rules = await SubscriptionService.FetchRemoteRuleSetAsync(existing.Url, existing.Target, proxyPort, ct).ConfigureAwait(false);
            existing.Error = null;
            existing.UpdatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        }
        catch (Exception ex) { existing.Error = ex.Message; Store.SaveCustomRuleSet(existing); throw; }

        Store.SaveCustomRuleSet(existing);
        try { await RestartOrNotifyAsync(Core.IsRunning && existing.Enabled, ct).ConfigureAwait(false); }
        finally { TrimCachesIfDeepSleeping(requestProcessCompaction: true); }
    }

    public async Task<string> AddQuickLocalRuleAsync(string matchType, string rawValue, string target, CancellationToken ct = default)
    {
        var normMatch = (matchType ?? "").Trim().ToLowerInvariant();
        var normTarget = LocalRulesEngine.NormalizeTarget(target);
        string normalizedValue;

        switch (normMatch)
        {
            case "domain_suffix":
                if (!ConnectionAnalytics.IsDomainHost(rawValue, out var domain))
                    throw new ArgumentException("Invalid domain name for quick rule.");
                normalizedValue = domain.ToLowerInvariant();
                break;
            case "ip_cidr":
                var trimmedIp = (rawValue ?? "").Trim();
                if (trimmedIp.Contains('/')) normalizedValue = trimmedIp;
                else
                {
                    if (!ConnectionAnalytics.TryNormalizeIp(trimmedIp, out var ip) || ip == null)
                        throw new ArgumentException("Invalid IP address for quick rule.");
                    normalizedValue = $"{ip}/{(ip.AddressFamily == AddressFamily.InterNetworkV6 ? 128 : 32)}";
                }
                break;
            case "process_name":
                normalizedValue = Path.GetFileName((rawValue ?? "").Trim());
                if (string.IsNullOrWhiteSpace(normalizedValue)) throw new ArgumentException("Invalid process name for quick rule.");
                break;
            default:
                throw new ArgumentException($"Unsupported quick rule matchType: {matchType}");
        }

        var isEn = Store.GetSettings().Language == "en";
        var existingAll = Store.ListLocalRules();
        var targetId = $"quick-{normMatch}-{normTarget}";

        foreach (var otherTarget in new[] { "proxy", "direct", "reject" })
        {
            if (otherTarget == normTarget) continue;
            var siblingId = $"quick-{normMatch}-{otherTarget}";
            var sibling = existingAll.FirstOrDefault(r => string.Equals(r.Id, siblingId, StringComparison.Ordinal));
            if (sibling != null && sibling.Values.RemoveAll(v => string.Equals(v, normalizedValue, StringComparison.OrdinalIgnoreCase)) > 0)
            {
                if (sibling.Values.Count == 0) Store.RemoveLocalRule(sibling.Id);
                else Store.SaveLocalRule(sibling);
            }
        }

        var targetRec = existingAll.FirstOrDefault(r => string.Equals(r.Id, targetId, StringComparison.Ordinal));
        var values = targetRec != null ? [.. targetRec.Values] : new List<string>();
        values.RemoveAll(v => string.Equals(v, normalizedValue, StringComparison.OrdinalIgnoreCase));
        values.Insert(0, normalizedValue);

        var targetLabel = normTarget switch { "direct" => isEn ? "Direct" : "直连", "reject" => isEn ? "Reject" : "拒绝", _ => isEn ? "Proxy" : "代理" };
        var matchLabel = normMatch switch { "domain_suffix" => isEn ? "Domain" : "域名", "ip_cidr" => "IP", _ => isEn ? "Process" : "进程" };
        var friendlyName = isEn ? $"Quick Rules · {matchLabel} {targetLabel}" : $"快捷规则 · {matchLabel}{(normMatch == "ip_cidr" ? " " : "")}{targetLabel}";

        Store.SaveLocalRule(new LocalRuleRecord
        {
            Id = targetId,
            Name = targetRec != null && !string.IsNullOrWhiteSpace(targetRec.Name) ? targetRec.Name : friendlyName,
            Mode = "structured",
            MatchType = normMatch,
            Target = normTarget,
            Values = values,
            Rules = [],
            Enabled = true
        });

        await RestartOrNotifyAsync(Core.IsRunning, ct).ConfigureAwait(false);
        return $"{LocalRulesEngine.StructuredMatchTypes[normMatch]}, {normalizedValue} → {targetLabel}";
    }

    // --- Runtime Background Loops (Traffic, Auto/Smart Schedulers, Dial Feedback) ---

    private void StartRuntimeLoops()
    {
        StopRuntimeLoops();
        var cts = new CancellationTokenSource();
        var token = cts.Token;
        _runtimeLoopsCts = cts;
        _dialFeedbackSeq = 0;
        _dialFeedbackSupported = true;
        Volatile.Write(ref _lastSmartSweepAtTick, 0);
        Volatile.Write(ref _coreStartedAtMs, Environment.TickCount64);
        _lastPhysicalNetworkKey = SmartSelectionEngine.ComputeNetworkFingerprint();
        if (!_networkAddressSubscribed)
            try { NetworkChange.NetworkAddressChanged += OnNetworkAddressChanged; _networkAddressSubscribed = true; } catch { }

        // 1. Traffic stream
        _ = Task.Run(async () =>
        {
            try
            {
                while (!token.IsCancellationRequested)
                {
                    var wakeTask = GetWakeTask(ref _trafficWakeTcs);
                    if (!ShouldStreamTrafficNow(Environment.TickCount64))
                    {
                        await wakeTask.WaitAsync(token).ConfigureAwait(false);
                        continue;
                    }

                    using var streamCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                    Interlocked.Exchange(ref _activeTrafficStreamCts, streamCts);
                    try
                    {
                        if (!ShouldStreamTrafficNow(Environment.TickCount64)) continue;
                        await Api.StreamTrafficAsync(sample =>
                        {
                            TrafficUpdated?.Invoke(sample);
                            if (!ShouldStreamTrafficNow(Environment.TickCount64))
                                try { streamCts.Cancel(); } catch { }
                        }, streamCts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
                    finally { Interlocked.CompareExchange(ref _activeTrafficStreamCts, null, streamCts); }
                }
            }
            catch { }
        }, token);

        // 2. Managed Auto loop
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(500, token).ConfigureAwait(false);
                var firstAutoSweep = true;
                while (!token.IsCancellationRequested)
                {
                    var wakeTask = GetWakeTask(ref _sweepWakeTcs);
                    var (deepSleep, displayOff) = (_isBackgroundDeepSleep, _isDisplayOff);
                    var shouldRun = ShouldRunBackgroundSweep(deepSleep, Store.SelectedNode, AppConstants.AutoGroup);
                    if (shouldRun)
                    {
                        try
                        {
                            var fullProbe = firstAutoSweep && !deepSleep && !displayOff;
                            firstAutoSweep = false;
                            int? batchCap = displayOff ? 3 : deepSleep ? 5 : null;
                            var sampleTtl = displayOff ? 2_400_000L : deepSleep ? 900_000L : AutoNodeSelector.DefaultSampleTtlMs;
                            await RunAutoSweepAsync(fullProbe, token, batchCap, sampleTtl).ConfigureAwait(false);
                            if (_isBackgroundDeepSleep) BackgroundSweepCompleted?.Invoke();
                        }
                        catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
                        catch { }
                    }
                    var delayMs = !shouldRun ? 300_000
                        : _isDisplayOff ? 900_000
                        : _isBackgroundDeepSleep ? (_isLowPowerState ? 300_000 : 180_000)
                        : Store.SelectedNode == AppConstants.AutoGroup ? (_isLowPowerState ? 120_000 : 60_000) : 240_000;
                    await WaitForWakeOrDelayAsync(wakeTask, delayMs, token).ConfigureAwait(false);
                }
            }
            catch { }
        }, token);

        // 3. Managed Smart loop + Dial feedback sampler
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(800, token).ConfigureAwait(false);
                while (!token.IsCancellationRequested)
                {
                    var wakeTask = GetWakeTask(ref _sweepWakeTcs);
                    var (deepSleep, displayOff) = (_isBackgroundDeepSleep, _isDisplayOff);
                    var shouldRun = ShouldRunBackgroundSweep(deepSleep, Store.SelectedNode, AppConstants.SmartGroup);
                    if (shouldRun)
                    {
                        try
                        {
                            var sawFailure = await PollDialFeedbackOnceAsync(token).ConfigureAwait(false);
                            var lastSweepTick = Volatile.Read(ref _lastSmartSweepAtTick);
                            if (!displayOff || sawFailure || lastSweepTick == 0 || Environment.TickCount64 - lastSweepTick >= 900_000)
                            {
                                await RunSmartSweepAsync(force: false, token, displayOff ? 3 : deepSleep ? 5 : null).ConfigureAwait(false);
                                Volatile.Write(ref _lastSmartSweepAtTick, Environment.TickCount64);
                                if (_isBackgroundDeepSleep) BackgroundSweepCompleted?.Invoke();
                            }
                        }
                        catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
                        catch { }
                    }
                    int delayMs;
                    if (!shouldRun) delayMs = 300_000;
                    else if (_isDisplayOff) delayMs = 180_000;
                    else if (Store.SelectedNode == AppConstants.SmartGroup)
                    {
                        var recMs = Smart.GetRecommendedSweepIntervalMs(Store.GetNodeOverride() != null);
                        delayMs = _isBackgroundDeepSleep
                            ? (recMs <= 30_000 ? 30_000 : Math.Max(recMs, _isLowPowerState ? 300_000 : 180_000))
                            : (_isLowPowerState && recMs > 30_000 ? Math.Max(recMs, 120_000) : recMs);
                    }
                    else delayMs = 240_000;
                    await WaitForWakeOrDelayAsync(wakeTask, delayMs, token).ConfigureAwait(false);
                }
            }
            catch { }
        }, token);
    }

    private void StopRuntimeLoops()
    {
        _initialReachabilityDone = false;
        Interlocked.Increment(ref _networkRecoverySeq);
        if (_networkAddressSubscribed)
        {
            _networkAddressSubscribed = false;
            try { NetworkChange.NetworkAddressChanged -= OnNetworkAddressChanged; } catch { }
        }
        CancelActiveTrafficStream();
        if (Interlocked.Exchange(ref _runtimeLoopsCts, null) is { } old) { old.Cancel(); old.Dispose(); }
        _autoSelector.Reset();
    }

    public void NotifySystemPowerResume()
    {
        if (!_shuttingDown && Core.IsRunning) ScheduleNetworkRecovery("system resume", isPowerResume: true, delayMs: 1800);
    }

    private void OnNetworkAddressChanged(object? sender, EventArgs e)
    {
        if (!_shuttingDown && Core.IsRunning) ScheduleNetworkRecovery("network change", isPowerResume: false, delayMs: 1500);
    }

    internal static bool ShouldExecuteNetworkRecovery(
        bool isPowerResume, string previousPhysicalKey, string currentPhysicalKey,
        long nowMs, long coreStartedAtMs, long lastRecoveryCompletedAtMs)
    {
        if (lastRecoveryCompletedAtMs > 0 && nowMs - lastRecoveryCompletedAtMs < 4_000) return false;
        if (isPowerResume) return true;
        if (coreStartedAtMs > 0 && nowMs - coreStartedAtMs < 5_000) return false;
        return !string.IsNullOrWhiteSpace(currentPhysicalKey) && !string.Equals(previousPhysicalKey, currentPhysicalKey, StringComparison.Ordinal);
    }

    private void ScheduleNetworkRecovery(string reason, bool isPowerResume, int delayMs)
    {
        var loopCt = _runtimeLoopsCts?.Token ?? CancellationToken.None;
        if (loopCt.IsCancellationRequested) return;
        var seq = Interlocked.Increment(ref _networkRecoverySeq);

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(delayMs, loopCt).ConfigureAwait(false);
                if (_shuttingDown || !Core.IsRunning || Volatile.Read(ref _networkRecoverySeq) != seq) return;

                await _networkRecoveryLock.WaitAsync(loopCt).ConfigureAwait(false);
                try
                {
                    if (_shuttingDown || !Core.IsRunning || Operations.IsLaneBusy(CoreLifecycleLane) || Volatile.Read(ref _networkRecoverySeq) != seq)
                        return;

                    var nowMs = Environment.TickCount64;
                    var currentKey = SmartSelectionEngine.ComputeNetworkFingerprint();
                    if (!ShouldExecuteNetworkRecovery(isPowerResume, _lastPhysicalNetworkKey, currentKey, nowMs,
                        Volatile.Read(ref _coreStartedAtMs), Volatile.Read(ref _lastRecoveryCompletedAtMs)))
                        return;

                    if (!string.IsNullOrWhiteSpace(currentKey)) _lastPhysicalNetworkKey = currentKey;
                    Volatile.Write(ref _lastRecoveryCompletedAtMs, nowMs);

                    try { await Api.CloseAllConnectionsAsync(loopCt).ConfigureAwait(false); } catch { }
                    var dnsFlushed = false;
                    try { dnsFlushed = await Api.FlushDnsCacheAsync(loopCt).ConfigureAwait(false); } catch { }

                    _initialReachabilityDone = false;
                    Api.ClearDelayCaches();
                    _autoSelector.Reset();
                    Connections.Invalidate();

                    if (GetEffectiveActiveProfile() is { } activeSub)
                    {
                        var curSettings = Store.GetSettings();
                        var compatNodes = activeSub.Nodes.Where(n => CoreConfigBuilder.IsNodeSupportedByCore(n, curSettings.CoreType, out _)).ToList();
                        Smart.ActivateContext(activeSub.Id, curSettings.TestUrl, compatNodes);
                        _activeSweepNodes = CreateSweepNodesSnapshot(activeSub, Core.ActiveCoreType, compatNodes);
                        TrimCachesIfDeepSleeping(requestProcessCompaction: true);
                    }

                    Core.AppendGuiLog(dnsFlushed
                        ? $"Recovered after {reason}: closed stale connections and flushed DNS cache."
                        : $"Recovered after {reason}: closed stale connections.");

                    var selected = Store.SelectedNode;
                    if (!_isBackgroundDeepSleep || selected == AppConstants.AutoGroup)
                        _ = Task.Run(() => RunAutoSweepAsync(force: !_isBackgroundDeepSleep, loopCt, _isBackgroundDeepSleep ? 5 : null), loopCt);
                    if (selected == AppConstants.SmartGroup)
                        _ = Task.Run(() => RunSmartSweepAsync(force: false, loopCt, _isBackgroundDeepSleep ? 5 : null), loopCt);
                    if (!_isBackgroundDeepSleep && !_isDisplayOff) RaiseStateChanged();
                }
                finally { _networkRecoveryLock.Release(); }
            }
            catch { }
        }, loopCt);
    }

    private static ActiveSweepNodesSnapshot CreateSweepNodesSnapshot(HydratedSubscription profile, string coreType, List<ProxyNode> activeCoreNodes)
    {
        var real = activeCoreNodes.Where(static n => !PolicyGroupNormalizer.IsInfoPseudoNodeName(n.Name)).ToList();
        var minimal = (real.Count > 0 ? real : activeCoreNodes)
            .Select(static n => new ProxyNode { Name = n.Name, Type = n.Type, Server = n.Server, Port = n.Port, ProviderName = n.ProviderName })
            .ToList();
        return new ActiveSweepNodesSnapshot(profile.Id, coreType, minimal, profile.ClashProxyProviders.Count > 0);
    }

    internal async Task<List<ProxyNode>> GetRoutableSweepNodesAsync(CancellationToken ct = default)
    {
        var snap = _activeSweepNodes;
        if (snap != null &&
            string.Equals(snap.ProfileId, GetEffectiveActiveProfileId(), StringComparison.Ordinal) &&
            string.Equals(snap.CoreType, Core.ActiveCoreType, StringComparison.Ordinal))
        {
            if (!snap.HasProxyProviders || !Core.IsRunning) return snap.RoutableNodes;
            var list = new List<ProxyNode>(snap.RoutableNodes);
            try
            {
                var provNodes = await Api.GetProviderNodesAsync(ct).ConfigureAwait(false);
                var seen = list.Select(static n => n.Name).ToHashSet(StringComparer.Ordinal);
                foreach (var pn in provNodes)
                    if (seen.Add(pn.Name) && CoreConfigBuilder.IsNodeSupportedByCore(pn, snap.CoreType, out _) && !PolicyGroupNormalizer.IsInfoPseudoNodeName(pn.Name))
                        list.Add(pn);
            }
            catch { }
            return list;
        }
        return FilterRoutableNodes(await GetAllDisplayNodesAsync(ct).ConfigureAwait(false));
    }

    private List<ProxyNode> FilterRoutableNodes(List<ProxyNode> nodes)
    {
        var activeCore = Core.ActiveCoreType;
        var compatible = nodes.Where(n => CoreConfigBuilder.IsNodeSupportedByCore(n, activeCore, out _)).ToList();
        var real = compatible.Where(static n => !PolicyGroupNormalizer.IsInfoPseudoNodeName(n.Name)).ToList();
        return real.Count > 0 ? real : compatible;
    }

    internal ManagedNodeOverride? ValidateActiveNodeOverride(string expectedGroup, IReadOnlyCollection<string> candidateNames)
    {
        var pin = Store.GetNodeOverride();
        if (pin == null || !string.Equals(pin.Group, expectedGroup, StringComparison.Ordinal)) return null;

        var profileMismatch = !string.IsNullOrEmpty(pin.ProfileId) && !string.Equals(pin.ProfileId, GetEffectiveActiveProfileId(), StringComparison.Ordinal);
        if (profileMismatch || !candidateNames.Contains(pin.Name))
        {
            Store.SetNodeOverride(null);
            _overrideFailStreak = 0;
            RaiseStateChanged();
            return null;
        }
        return pin;
    }

    private bool HoldOrReleasePinnedOverride(bool probedAndFailed)
    {
        if (probedAndFailed)
        {
            if (++_overrideFailStreak < 2) return true;
            Store.SetNodeOverride(null);
            _overrideFailStreak = 0;
            return false;
        }
        _overrideFailStreak = 0;
        return true;
    }

    private async Task RunAutoSweepAsync(bool force, CancellationToken ct, int? maxBatchOverride = null, long sampleTtlMs = AutoNodeSelector.DefaultSampleTtlMs)
    {
        if (!Core.IsRunning || _shuttingDown || !await _sweepLock.WaitAsync(0, ct).ConfigureAwait(false)) return;
        try
        {
            if (!Core.IsRunning || _shuttingDown) return;
            var nodes = await GetRoutableSweepNodesAsync(ct).ConfigureAwait(false);
            if (nodes.Count == 0) return;

            var routableNames = nodes.Select(static n => n.Name).ToList();
            var currentNode = (await Api.GetProxyGroupAsync(AppConstants.AutoGroup, ct).ConfigureAwait(false))?.Now;
            var pin = ValidateActiveNodeOverride(AppConstants.AutoGroup, routableNames.ToHashSet(StringComparer.Ordinal));
            var testUrl = Store.GetSettings().TestUrl;
            var batch = _autoSelector.BuildProbeBatch(routableNames, currentNode, pin?.Name, force, maxBatchOverride);

            var probeTimeout = force ? 5000 : 8000;
            var results = await RunBoundedAsync(batch, force ? 10 : 6, ct, async name =>
                (Name: name, Delay: await Api.TestNodeDelayAsync(name, testUrl, probeTimeout, force: true, isSecondary: false, ct).ConfigureAwait(false)))
                .ConfigureAwait(false);

            var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            _autoSelector.RecordSamples(results, nowMs);
            if (force) _initialReachabilityDone = true;

            if (pin != null)
            {
                var pinRes = results.FirstOrDefault(r => r.Name == pin.Name);
                if (HoldOrReleasePinnedOverride(pinRes.Name != null && pinRes.Delay == null))
                {
                    if (force) RaiseStateChanged();
                    return;
                }
            }

            var chosen = _autoSelector.ChooseTargetNode(routableNames, currentNode, nowMs, sampleTtlMs: sampleTtlMs);
            if (!string.IsNullOrEmpty(chosen) && !string.Equals(chosen, currentNode, StringComparison.Ordinal))
            {
                await Api.SelectProxyAsync(AppConstants.AutoGroup, chosen, ct).ConfigureAwait(false);
                if (!_isBackgroundDeepSleep && !_isDisplayOff) RaiseStateChanged();
            }
            else if (force)
            {
                RaiseStateChanged();
            }
        }
        catch { }
        finally { _sweepLock.Release(); }
    }

    private async Task RunSmartSweepAsync(bool force, CancellationToken ct, int? maxBatchOverride = null)
    {
        if (!Core.IsRunning || _shuttingDown || !await _sweepLock.WaitAsync(0, ct).ConfigureAwait(false)) return;
        try
        {
            if (!Core.IsRunning || _shuttingDown) return;
            var nodes = await GetRoutableSweepNodesAsync(ct).ConfigureAwait(false);
            if (nodes.Count == 0) return;

            var settings = Store.GetSettings();
            var smartNames = NodeRegionDetector.FilterSmartRegionMembers(nodes, nodes.Select(static n => n.Name).ToList(), settings.SmartRegions);
            var smartSet = smartNames.ToHashSet(StringComparer.Ordinal);
            var smartNodes = nodes.Where(n => smartSet.Contains(n.Name)).ToList();
            if (smartNodes.Count == 0) return;

            var grpNow = (await Api.GetProxyGroupAsync(AppConstants.SmartGroup, ct).ConfigureAwait(false))?.Now;
            var batch = Smart.SelectProbeBatch(smartNodes, grpNow, force, ref _smartBatchCursor, maxBatchOverride);
            var pin = ValidateActiveNodeOverride(AppConstants.SmartGroup, smartSet);
            if (pin != null && !batch.Contains(pin.Name)) batch.Add(pin.Name);

            var samples = await RunBoundedAsync(batch, 6, ct, async name =>
            {
                var (p, s) = await Api.TestNodeDelayDualAsync(name, settings.TestUrl, force: true, ct).ConfigureAwait(false);
                return new SmartProbeSample(name, p, s, IsFresh: true);
            }).ConfigureAwait(false);
            Smart.RecordSweep(samples);

            if (pin != null)
            {
                var pinSample = samples.FirstOrDefault(x => x.Name == pin.Name);
                if (HoldOrReleasePinnedOverride(!string.IsNullOrEmpty(pinSample.Name) && pinSample.PrimaryDelayMs == null && pinSample.SecondaryDelayMs == null))
                    return;
            }

            var chosen = Smart.ChooseBestNode(smartNames, grpNow, batch.ToHashSet(StringComparer.Ordinal));
            var switched = false;
            if (!string.IsNullOrEmpty(chosen) && !string.Equals(chosen, grpNow, StringComparison.Ordinal))
            {
                await Api.SelectProxyAsync(AppConstants.SmartGroup, chosen, ct).ConfigureAwait(false);
                switched = true;
            }
            if (switched || force || (!_isBackgroundDeepSleep && !_isDisplayOff)) RaiseStateChanged();
        }
        catch { }
        finally { _sweepLock.Release(); }
    }

    private async Task<bool> PollDialFeedbackOnceAsync(CancellationToken ct)
    {
        if (!_dialFeedbackSupported || !Core.IsRunning) return false;
        var sawFailureSignal = false;
        try
        {
            var resp = await Api.GetDialFeedbackAsync(_dialFeedbackSeq, ct, useFletchEndpoint: Core.ActiveCoreType == AppConstants.CoreTypeFletch).ConfigureAwait(false);
            if (resp == null) { _dialFeedbackSupported = false; return false; }
            _dialFeedbackSeq = Math.Max(0, resp.Sequence);
            if (resp.Events == null) return false;

            foreach (var ev in resp.Events)
            {
                if (ev.Group != AppConstants.SmartGroup || string.Equals(ev.ErrorClass, "canceled", StringComparison.OrdinalIgnoreCase)) continue;
                if (!ev.Success) sawFailureSignal = true;
                var kind = ev.Success ? "dialSuccess" : ev.ErrorClass == "soft-fail" ? "softFail" : "dialFailure";
                Smart.RecordHealthSignal(ev.Proxy, ev.Phase, kind, durationMs: ev.DurationMs);
            }
        }
        catch { }
        return sawFailureSignal;
    }

    private void StartBackgroundSchedulers()
    {
        if (Interlocked.Exchange(ref _backgroundTimersCts, null) is { } oldBg) { oldBg.Cancel(); oldBg.Dispose(); }
        var cts = new CancellationTokenSource();
        var token = cts.Token;
        _backgroundTimersCts = cts;

        // Subscription & Remote Rule-set 60s auto-updater
        _ = Task.Run(async () =>
        {
            try
            {
                using var timer = new PeriodicTimer(TimeSpan.FromSeconds(60));
                while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
                {
                    try
                    {
                        var (dueSubs, dueCrs) = Store.GetDueAutoUpdateTargets(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                        foreach (var (subId, subName) in dueSubs)
                        {
                            try { await RefreshSubscriptionAsync(subId, token).ConfigureAwait(false); }
                            catch (Exception ex) { Core.AppendGuiLog($"Auto-update '{subName}' failed: {ex.Message}"); }
                        }
                        foreach (var crsId in dueCrs)
                            try { await RefreshRemoteRuleSetAsync(crsId, token).ConfigureAwait(false); } catch { }
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
                    catch (Exception ex) { Core.AppendGuiLog($"Background auto-updater error: {ex.Message}"); }
                }
            }
            catch { }
        }, token);

        // Weekly GeoData auto-update check 30s after launch
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(30), token).ConfigureAwait(false);
                if (_shuttingDown) return;
                var (geoUpd, geoAtt) = Store.GetGeoTimestamps();
                var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                if (geoUpd == 0 && Core.EnsureAndCheckGeoData())
                    Store.SetGeoTimestamps(updatedAt: geoUpd = now);
                if (now - geoUpd >= 7L * 86400 * 1000 && now - geoAtt >= 6L * 3600 * 1000)
                {
                    await UpdateGeoDataSafelyAsync(null, token).ConfigureAwait(false);
                    TrimCachesIfDeepSleeping(requestProcessCompaction: true);
                }
            }
            catch { }
        }, token);
    }

    private void OnCoreUnexpectedExit(int code)
    {
        var exitGen = Volatile.Read(ref _coreGeneration);
        _ = Task.Run(async () =>
        {
            if (_shuttingDown) return;
            var wasSystemProxyOn = false;
            var attempt = 0;

            try
            {
                using (await Operations.AcquireExclusiveGuardAsync(CoreLifecycleLane, ct: Operations.ShutdownToken).ConfigureAwait(false))
                {
                    if (_shuttingDown || Volatile.Read(ref _coreGeneration) != exitGen || Core.IsRunning) return;
                    wasSystemProxyOn = _systemProxyOn || _intendedSystemProxyOn;
                    _runningTopology = null;
                    StopRuntimeLoops();
                    SystemProxy.StopGuard();
                    if (_systemProxyOn)
                    {
                        await SystemProxy.DisableOwnedProxyAsync().ConfigureAwait(false);
                        _systemProxyOn = false;
                    }
                    Connections.Invalidate();
                    Api.ClearDelayCaches();
                    try { FlushSmartIfInitialized(); } catch { }

                    var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    lock (_crashWindowLock)
                    {
                        while (_unexpectedExitTimestamps.Count > 0 && now - _unexpectedExitTimestamps.Peek() > 120_000)
                            _unexpectedExitTimestamps.Dequeue();
                        if (_unexpectedExitTimestamps.Count < 3)
                        {
                            _unexpectedExitTimestamps.Enqueue(now);
                            attempt = _unexpectedExitTimestamps.Count;
                        }
                    }
                }
            }
            catch (OperationCanceledException) { return; }

            var isEn = Store.GetSettings().Language == "en";
            RaiseStateChanged();

            if (attempt <= 0)
            {
                RaiseToast(isEn
                    ? $"Core stopped unexpectedly (code {code}); auto-restart paused after repeated crashes."
                    : $"内核意外停止（退出码 {code}），连续异常已暂停自动重启。", true);
                return;
            }

            var backoffMs = attempt switch { 1 => 1500, 2 => 3000, _ => 6000 };
            Core.AppendGuiLog($"Core exited unexpectedly (code {code}); scheduling auto-recovery attempt {attempt}/3 in {backoffMs}ms.");
            RaiseToast(isEn
                ? $"Core stopped unexpectedly (code {code}); recovering automatically ({attempt}/3)..."
                : $"内核意外停止（退出码 {code}），正在自动恢复（{attempt}/3）...", true);

            try { await Task.Delay(backoffMs, Operations.ShutdownToken).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
            if (_shuttingDown || Volatile.Read(ref _coreGeneration) != exitGen) return;

            try
            {
                using var guard = await Operations.AcquireCancellableGuardAsync(CoreLifecycleLane, ct: Operations.ShutdownToken).ConfigureAwait(false);
                if (_shuttingDown || Volatile.Read(ref _coreGeneration) != exitGen || Core.IsRunning) return;
                await StartCoreUnlockedAsync(guard?.Token ?? Operations.ShutdownToken, preserveSystemProxy: wasSystemProxyOn).ConfigureAwait(false);
                Core.AppendGuiLog($"Auto-recovery attempt {attempt}/3 succeeded.");
                RaiseToast(isEn ? "Core recovered automatically." : "内核已自动恢复运行。", false);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                Core.AppendGuiLog($"Auto-recovery attempt {attempt}/3 failed: {ex.Message}");
                RaiseToast(isEn ? $"Core auto-recovery failed: {ex.Message}" : $"内核自动恢复失败：{ex.Message}", true);
                RaiseStateChanged();
            }
        });
    }

    private void WriteSessionMarker()
    {
        var sessionPath = Path.Combine(Store.RootDirectory, "active-session.json");
        var crashLogPath = Path.Combine(Store.RootDirectory, "crash.log");
        try
        {
            if (File.Exists(sessionPath))
            {
                var info = new FileInfo(crashLogPath);
                if (info.Exists && info.Length > 512 * 1024) FileUtils.ReplaceFile(crashLogPath, crashLogPath + ".old");
                File.AppendAllText(crashLogPath, $"[{DateTimeOffset.UtcNow:O}] Previous session ended unexpectedly.\n");
            }
            var session = new ActiveSessionInfo
            {
                Pid = Environment.ProcessId,
                StartedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                Version = AppConstants.AppVersion,
                CoreType = AppConstants.NormalizeCoreType(Store.GetSettings().CoreType)
            };
            FileUtils.WriteTextAtomic(sessionPath, JsonSerializer.Serialize(session, DartJsonContext.Compact.ActiveSessionInfo));
        }
        catch { }
    }

    public void EmergencySessionEnd(bool isCrash = true)
    {
        _shuttingDown = true;
        SystemProxy.BeginShutdown();
        SystemProxy.RestoreSyncIfOursEmergency(clearStoreOwnership: !isCrash);
        Core.EmergencyKillSync();
        try { FlushSmartIfInitialized(); } catch { }
        if (!isCrash) FileUtils.TryDelete(Path.Combine(Store.RootDirectory, "active-session.json"));
    }

    public async Task ShutdownAsync()
    {
        _shuttingDown = true;
        _coreIntendedRunning = false;
        await Operations.BeginShutdownAsync().ConfigureAwait(false);
        if (Interlocked.Exchange(ref _backgroundTimersCts, null) is { } oldBg)
        {
            try { await oldBg.CancelAsync().ConfigureAwait(false); } catch { }
            oldBg.Dispose();
        }
        StopRuntimeLoops();
        SystemProxy.BeginShutdown();

        IDisposable? laneGuard = null;
        try { laneGuard = await Operations.AcquireExclusiveGuardAsync(CoreLifecycleLane, cancelInFlight: true, timeoutMs: 5000).ConfigureAwait(false); } catch { }
        try
        {
            var (owned, restore) = Store.GetSystemProxyOwnership();
            if (!string.IsNullOrEmpty(owned))
            {
                try { await SystemProxy.DisableIfOursAsync(owned, restore, restoreInterrupted: true).ConfigureAwait(false); }
                catch { SystemProxy.RestoreSyncIfOursEmergency(clearStoreOwnership: true); }
                Store.SetSystemProxyOwnership(null, null);
            }
            await Core.StopAsync().ConfigureAwait(false);
            await Core.ShutdownHelperAsync().ConfigureAwait(false);
            FlushSmartIfInitialized();
            FileUtils.TryDelete(Path.Combine(Store.RootDirectory, "active-session.json"));
        }
        finally { laneGuard?.Dispose(); }
    }

    public void RaiseStateChanged() => StateChanged?.Invoke();
    public void RaiseToast(string msg, bool isError) => ToastRequested?.Invoke(msg, isError);

    public ReleaseNotesEntry? PeekPendingWhatsNew()
    {
        var current = AppConstants.AppVersion;
        var markerPath = Path.Combine(Store.RootDirectory, ReleaseNotesCatalog.PendingUpdateMarkerFileName);
        var hasMarker = File.Exists(markerPath);
        var lastSeen = Store.GetLastSeenAppVersion();

        if (ReleaseNotesCatalog.TryResolvePendingWhatsNew(current, lastSeen, Store.HadExistingConfigOnLoad, hasMarker, out var entry))
            return entry;

        if (hasMarker) FileUtils.TryDelete(markerPath);
        if (!string.Equals(lastSeen, current, StringComparison.Ordinal)) Store.SetLastSeenAppVersion(current);
        return null;
    }

    public void AcknowledgeWhatsNew(string? version = null)
    {
        FileUtils.TryDelete(Path.Combine(Store.RootDirectory, ReleaseNotesCatalog.PendingUpdateMarkerFileName));
        var current = AppConstants.AppVersion;
        var target = string.IsNullOrWhiteSpace(version) || UpdateService.CompareVersionTags(current, version) > 0
            ? current
            : version;
        Store.SetLastSeenAppVersion(target);
    }

    public void Dispose()
    {
        ShutdownAsync().GetAwaiter().GetResult();
        Operations.Dispose();
        SystemProxy.Dispose();
        Api.Dispose();
        Core.Dispose();
    }
}
