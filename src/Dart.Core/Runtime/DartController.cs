using System.Diagnostics;
using System.Net.NetworkInformation;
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
    private readonly SemaphoreSlim _configMutationLock = new(1, 1);
    private readonly SemaphoreSlim _sweepLock = new(1, 1);
    private readonly SemaphoreSlim _networkRecoveryLock = new(1, 1);
    private readonly Lock _crashWindowLock = new();
    private readonly Queue<long> _unexpectedExitTimestamps = new();
    private readonly string? _customDataDir;
    private CancellationTokenSource? _runtimeLoopsCts;
    private CancellationTokenSource? _backgroundTimersCts;
    private volatile bool _systemProxyOn;
    private volatile bool _shuttingDown;
    private long _coreGeneration;
    private long _coreStartedAtMs;
    private long _networkRecoverySeq;
    private long _lastRecoveryCompletedAtMs;
    private string _lastPhysicalNetworkKey = "";
    private volatile bool _networkAddressSubscribed;
    private volatile bool _activeKernelSmart;
    private volatile bool _activeKernelSmartMode;
    private readonly AutoNodeSelector _autoSelector = new();
    private int _smartBatchCursor;
    private int _overrideFailStreak;
    private long _dialFeedbackSeq;
    private bool _dialFeedbackSupported = true;

    public bool IsCustomDataDirectory => !string.IsNullOrWhiteSpace(_customDataDir);
    public AppStore Store { get; }
    public ProfileHistoryStore History { get; }
    public BackupService Backups { get; }
    public CoreManager Core { get; }
    public ClashApiClient Api { get; }
    public ConnectionSnapshotService Connections { get; }
    public SystemProxyService SystemProxy { get; }
    public SmartSelectionEngine Smart { get; }
    public UwpLoopbackService Uwp { get; }
    public ProcessDiscoveryService Processes { get; }
    public UpdateService Updates { get; }
    public ToolboxService Toolbox { get; }

    public event Action? StateChanged;
    public event Action<TrafficSample>? TrafficUpdated;
    public event Action<LogEntry>? LogAdded;
    public event Action<string, bool>? ToastRequested;

    public DartController(string? customDataDir = null)
    {
        _customDataDir = string.IsNullOrWhiteSpace(customDataDir) ? null : Path.GetFullPath(customDataDir);
        Store = new AppStore(_customDataDir);
        History = new ProfileHistoryStore(Store.RootDirectory);
        Backups = new BackupService(Store, History);
        Core = new CoreManager(Store);
        Api = new ClashApiClient();
        Connections = new ConnectionSnapshotService(Api);
        SystemProxy = new SystemProxyService(Store);
        Smart = new SmartSelectionEngine(Store.RootDirectory);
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
        Smart.SetMode(settings.SmartMode);
        Api.Configure(settings.ClashApiPort, Core.ClashApiSecret);

        await SystemProxy.HealStaleProxyOnBootAsync().ConfigureAwait(false);
        if (!IsCustomDataDirectory)
            _ = AutoLaunchService.ReconcileOnBootAsync(settings.AutoLaunch, settings.SilentStart, elevatedForTun: false);
        _ = Task.Run(async () =>
        {
            try
            {
                await Core.GetCoreVersionAsync().ConfigureAwait(false);
                await Core.ProbeKernelSmartCapabilityAsync().ConfigureAwait(false);
                RaiseStateChanged();
            }
            catch { }
        });

        // Apply deferred UWP loopback exemptions if relaunched as Admin (including empty list = clear all)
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
                RaiseToast(
                    settings.Language == "en"
                        ? $"Failed to apply UWP loopback exemptions: {ex.Message}"
                        : $"应用 UWP 回环豁免失败：{ex.Message}",
                    true);
            }
            finally
            {
                Store.SetPendingUwpSids(null);
            }
        }

        StartBackgroundSchedulers();

        if (Store.LastRunning && Core.ResolveBinaryPath() != null)
        {
            if (settings.EnableTun && !AdminService.IsAdministrator() && !Core.CanStartTunWithoutElevation())
            {
                Core.AppendGuiLog("Skipped auto-resume: click Start Core to authorize Dart TUN without restarting.");
            }
            else
            {
                try
                {
                    await StartCoreAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Core.AppendGuiLog($"Auto-resume failed: {ex.Message}");
                }
            }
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
        string? resolved = null, autoNow = null, smartNow = null, fallbackNow = null;
        var selected = Store.SelectedNode ?? AppConstants.AutoGroup;

        if (running)
        {
            try
            {
                if (queryAllGroups)
                {
                    var pMain = Api.GetProxyGroupAsync(AppConstants.ProxyGroup, ct);
                    var pAuto = Api.GetProxyGroupAsync(AppConstants.AutoGroup, ct);
                    var pSmart = Api.GetProxyGroupAsync(AppConstants.SmartGroup, ct);
                    var pFb = Api.GetProxyGroupAsync(AppConstants.FallbackGroup, ct);
                    await Task.WhenAll(pMain, pAuto, pSmart, pFb).ConfigureAwait(false);

                    selected = pMain.Result?.Now ?? selected;
                    autoNow = pAuto.Result?.Now;
                    smartNow = pSmart.Result?.Now;
                    fallbackNow = pFb.Result?.Now;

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
                    var mainGrp = await Api.GetProxyGroupAsync(AppConstants.ProxyGroup, ct).ConfigureAwait(false);
                    selected = mainGrp?.Now ?? selected;
                    if (selected is AppConstants.AutoGroup or AppConstants.SmartGroup or AppConstants.FallbackGroup)
                    {
                        var subGrp = await Api.GetProxyGroupAsync(selected, ct).ConfigureAwait(false);
                        resolved = subGrp?.Now;
                        if (selected == AppConstants.AutoGroup) autoNow = resolved;
                        else if (selected == AppConstants.SmartGroup) smartNow = resolved;
                        else if (selected == AppConstants.FallbackGroup) fallbackNow = resolved;
                    }
                    else
                    {
                        resolved = selected;
                    }
                }
            }
            catch { }
        }

        return new CoreRuntimeStatus
        {
            Running = running,
            SystemProxyOn = _systemProxyOn,
            TunOn = running && settings.EnableTun,
            CoreInstalled = bin != null,
            CoreVersion = ver,
            CoreBinaryPath = bin,
            KernelSmart = kSmart,
            KernelSmartMode = kSmartMode,
            ClashMode = settings.ClashMode,
            Selected = selected,
            ResolvedNode = resolved,
            AutoNow = autoNow,
            SmartNow = smartNow,
            FallbackNow = fallbackNow,
            ActiveProfileId = activeSub?.Id,
            ActiveProfileName = activeSub?.Name,
            NodeOverride = Store.GetNodeOverride(),
            IsAdmin = AdminService.IsAdministrator()
        };
    }

    // --- Core Lifecycle ---

    public async Task StartCoreAsync(CancellationToken ct = default)
    {
        await _configMutationLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await StartCoreUnlockedAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _configMutationLock.Release();
        }
    }

    private async Task StartCoreUnlockedAsync(CancellationToken ct, bool? preserveSystemProxy = null)
    {
        if (_shuttingDown) return;
        var settings = Store.GetSettings();

        var (profile, built) = await BuildCurrentConfigInternalAsync().ConfigureAwait(false);
        var missingFiles = ProxyProviderValidator.FindUnavailableProviderFiles(profile.ClashProxyProviders, Core.MihomoDirectory);
        if (missingFiles.Count > 0)
            throw new FileNotFoundException($"Profile references missing local proxy-provider file(s): {string.Join(", ", missingFiles)}");

        Api.Configure(settings.ClashApiPort, Core.ClashApiSecret);
        Api.ClearDelayCaches();
        Connections.Invalidate();
        Interlocked.Increment(ref _coreGeneration);

        await Core.StartAsync(built.Yaml, settings.MixedPort, settings.ClashApiPort, settings.EnableTun, Api, ct).ConfigureAwait(false);
        if (_shuttingDown)
        {
            await Core.StopAsync().ConfigureAwait(false);
            return;
        }
        Store.LastRunning = true;

        Smart.SetMode(settings.SmartMode);
        Smart.ActivateContext(profile.Id, settings.TestUrl, profile.Nodes);

        var wantSystemProxy = !settings.EnableTun && (preserveSystemProxy ?? settings.AutoSetSystemProxy);
        if (wantSystemProxy)
        {
            if (await SystemProxy.EnableOwnedProxyAsync(settings.MixedPort, ct).ConfigureAwait(false))
            {
                _systemProxyOn = true;
                SystemProxy.StartGuard(() => (_systemProxyOn && Core.IsRunning, Store.GetSettings().MixedPort));
            }
        }
        else if (_systemProxyOn)
        {
            SystemProxy.StopGuard();
            await SystemProxy.DisableOwnedProxyAsync().ConfigureAwait(false);
            _systemProxyOn = false;
        }

        // Apply active node override if matching profile
        var pin = Store.GetNodeOverride();
        if (pin != null && pin.ProfileId == profile.Id)
        {
            try { await Api.SelectProxyAsync(pin.Group, pin.Name, ct).ConfigureAwait(false); } catch { }
        }

        StartRuntimeLoops();
        RaiseStateChanged();
    }

    public async Task StopCoreAsync(bool rememberStopped = true)
    {
        await _configMutationLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await StopCoreUnlockedAsync(rememberStopped).ConfigureAwait(false);
        }
        finally
        {
            _configMutationLock.Release();
        }
    }

    private async Task StopCoreUnlockedAsync(bool rememberStopped)
    {
        StopRuntimeLoops();
        SystemProxy.StopGuard();
        if (_systemProxyOn)
        {
            await SystemProxy.DisableOwnedProxyAsync().ConfigureAwait(false);
            _systemProxyOn = false;
        }
        await Core.StopAsync().ConfigureAwait(false);
        Connections.Invalidate();
        Smart.Flush();
        if (rememberStopped)
            Store.LastRunning = false;
        RaiseStateChanged();
    }

    public async Task RestartCoreIfRunningAsync(CancellationToken ct = default, bool? preserveSystemProxy = null)
    {
        if (_shuttingDown) return;
        await _configMutationLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_shuttingDown || !Core.IsRunning) return;
            var wasSystemProxyOn = preserveSystemProxy ?? _systemProxyOn;
            await StopCoreUnlockedAsync(rememberStopped: false).ConfigureAwait(false);
            await StartCoreUnlockedAsync(ct, preserveSystemProxy: wasSystemProxyOn).ConfigureAwait(false);
        }
        finally
        {
            _configMutationLock.Release();
        }
    }

    public async Task<(HydratedSubscription Profile, BuiltMihomoConfig Built)> BuildCurrentConfigInternalAsync()
    {
        var profile = Store.GetSubscription(Store.ActiveSubId)
            ?? throw new InvalidOperationException(Store.GetSettings().Language == "en"
                ? "Please add and enable a profile first."
                : "请先添加并启用一个配置。");

        var settings = Store.GetSettings();
        var hasGeo = Core.EnsureAndCheckGeoData();
        if (settings.BlockQuic && !hasGeo)
            Core.AppendGuiLog("BlockQuic skipped because GeoData (geosite.dat) is missing.");
        var (kSmart, kSmartMode) = await Core.ProbeKernelSmartCapabilityAsync().ConfigureAwait(false);
        _activeKernelSmart = kSmart;
        _activeKernelSmartMode = kSmartMode;

        var extraRules = new List<string>();
        extraRules.AddRange(LocalRulesEngine.BuildMihomoLines(Store.ListLocalRules()));
        foreach (var crs in Store.GetAllHydratedCustomRuleSets())
        {
            if (crs.Enabled && crs.Rules.Count > 0)
                extraRules.AddRange(crs.Rules);
        }

        var built = MihomoConfigBuilder.Build(profile, new MihomoBuildOptions
        {
            Settings = settings,
            Selected = Store.SelectedNode,
            ClashApiSecret = Core.ClashApiSecret,
            ExternalUiDir = Core.ExternalUiDirectory,
            KernelSmart = kSmart,
            KernelSmartMode = kSmartMode,
            HasGeoData = hasGeo,
            ExtraRules = extraRules
        });

        return (profile, built);
    }

    // --- System Proxy, TUN, Mode & Node Selection ---

    public async Task SetSystemProxyAsync(bool enable, CancellationToken ct = default)
    {
        await _configMutationLock.WaitAsync(ct).ConfigureAwait(false);
        try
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
                if (await SystemProxy.EnableOwnedProxyAsync(settings.MixedPort, ct).ConfigureAwait(false))
                {
                    _systemProxyOn = true;
                    SystemProxy.StartGuard(() => (_systemProxyOn && Core.IsRunning, Store.GetSettings().MixedPort));
                }
            }
            else
            {
                SystemProxy.StopGuard();
                await SystemProxy.DisableOwnedProxyAsync().ConfigureAwait(false);
                _systemProxyOn = false;
            }
            RaiseStateChanged();
        }
        finally
        {
            _configMutationLock.Release();
        }
    }

    public async Task SetSmartModeAsync(string mode, CancellationToken ct = default)
    {
        var prev = Store.GetSettings().SmartMode;
        Store.UpdateSettings(s => s.SmartMode = mode);
        Smart.SetMode(mode);
        if (!string.Equals(prev, mode, StringComparison.OrdinalIgnoreCase) &&
            Core.IsRunning && _activeKernelSmart && _activeKernelSmartMode)
        {
            await RestartCoreIfRunningAsync(ct).ConfigureAwait(false);
        }
        else
        {
            RaiseStateChanged();
        }
    }

    public async Task UpdateGeoDataSafelyAsync(IProgress<double>? progress = null, CancellationToken ct = default)
    {
        var proxyPort = Core.IsRunning ? Store.GetSettings().MixedPort : 0;
        var lockHeld = false;
        var stoppedForCommit = false;
        var wasSystemProxy = _systemProxyOn;

        try
        {
            await Updates.UpdateGeoDataAsync(
                proxyPort,
                progress,
                beforeCommitAsync: async () =>
                {
                    await _configMutationLock.WaitAsync(ct).ConfigureAwait(false);
                    lockHeld = true;
                    if (Core.IsRunning)
                    {
                        wasSystemProxy = _systemProxyOn;
                        await StopCoreUnlockedAsync(rememberStopped: false).ConfigureAwait(false);
                        stoppedForCommit = true;
                    }
                },
                ct).ConfigureAwait(false);
        }
        finally
        {
            if (lockHeld)
            {
                try
                {
                    if (stoppedForCommit && !_shuttingDown)
                    {
                        await StartCoreUnlockedAsync(CancellationToken.None, preserveSystemProxy: wasSystemProxy).ConfigureAwait(false);
                    }
                }
                catch (Exception ex)
                {
                    Core.AppendGuiLog($"Failed to restart core after GeoData update: {ex.Message}");
                }
                finally
                {
                    _configMutationLock.Release();
                }
            }
        }
    }

    public async Task<string> UpdateCoreSafelyAsync(string source, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        var proxyPort = Core.IsRunning ? Store.GetSettings().MixedPort : 0;
        var lockHeld = false;
        var stoppedForCommit = false;
        var wasSystemProxy = _systemProxyOn;

        try
        {
            return await Updates.DownloadMihomoCoreAsync(
                source,
                proxyPort,
                progress,
                ct,
                beforeCommitAsync: async () =>
                {
                    await _configMutationLock.WaitAsync(ct).ConfigureAwait(false);
                    lockHeld = true;
                    if (Core.IsRunning)
                    {
                        wasSystemProxy = _systemProxyOn;
                        await StopCoreUnlockedAsync(rememberStopped: false).ConfigureAwait(false);
                        stoppedForCommit = true;
                    }
                }).ConfigureAwait(false);
        }
        finally
        {
            if (lockHeld)
            {
                try
                {
                    if (stoppedForCommit && !_shuttingDown)
                    {
                        await StartCoreUnlockedAsync(CancellationToken.None, preserveSystemProxy: wasSystemProxy).ConfigureAwait(false);
                    }
                }
                catch (Exception ex)
                {
                    Core.AppendGuiLog($"Failed to restart core after Mihomo update: {ex.Message}");
                }
                finally
                {
                    _configMutationLock.Release();
                }
            }
        }
    }

    public async Task<bool> SetTunModeAsync(bool enable, CancellationToken ct = default)
    {
        var prevSettings = Store.GetSettings();
        var prevTun = prevSettings.EnableTun;

        // Pre-connect (and if needed, install once) the LocalSystem Dart TUN service BEFORE stopping
        // the active core so canceling UAC causes zero downtime and the GUI never has to restart.
        if (enable && Core.IsRunning)
            await Core.EnsureElevatedTunHelperAsync(prevSettings.Language, ct).ConfigureAwait(false);

        var wasRunning = Core.IsRunning;
        var wasSysProxy = _systemProxyOn;
        Store.UpdateSettings(s => s.EnableTun = enable);
        var settings = Store.GetSettings();

        try
        {
            if (wasRunning)
            {
                var restoreSysProxy = prevTun && !enable ? settings.AutoSetSystemProxy : wasSysProxy;
                await RestartCoreIfRunningAsync(ct, preserveSystemProxy: restoreSysProxy).ConfigureAwait(false);
            }
            else
            {
                RaiseStateChanged();
            }

            if (!IsCustomDataDirectory)
                _ = AutoLaunchService.ApplyAsync(settings.AutoLaunch, settings.SilentStart, elevatedForTun: false, interactive: false);

            return true;
        }
        catch
        {
            Store.UpdateSettings(s => s.EnableTun = prevTun);
            if (wasRunning && !Core.IsRunning && !_shuttingDown)
            {
                try { await StartCoreAsync(CancellationToken.None).ConfigureAwait(false); } catch { }
            }
            RaiseStateChanged();
            throw;
        }
    }

    public async Task<bool> RelaunchElevatedAndShutdownAsync(bool forTun, bool startCoreOnBoot = false)
    {
        var prevTun = Store.GetSettings().EnableTun;
        var prevLastRunning = Store.LastRunning;

        if (forTun)
            Store.UpdateSettings(s => s.EnableTun = true);
        if (startCoreOnBoot || Core.IsRunning)
            Store.LastRunning = true;

        if (!AdminService.IsAdministrator())
        {
            if (!AdminService.LaunchElevatedHandoff(hidden: false, _customDataDir))
            {
                if (forTun) Store.UpdateSettings(s => s.EnableTun = prevTun);
                Store.LastRunning = prevLastRunning;
                return false;
            }
            await ShutdownAsync().ConfigureAwait(false);
            return true;
        }
        return true;
    }

    public async Task SetClashModeAsync(string nextMode, CancellationToken ct = default)
    {
        var prev = Store.GetSettings().ClashMode;
        if (string.Equals(prev, nextMode, StringComparison.OrdinalIgnoreCase)) return;

        var wasRunning = Core.IsRunning;
        var involvesBlock = prev == "block" || nextMode == "block";
        Store.UpdateSettings(s => s.ClashMode = nextMode);

        try
        {
            if (wasRunning)
            {
                if (involvesBlock)
                {
                    await RestartCoreIfRunningAsync(ct).ConfigureAwait(false);
                }
                else
                {
                    if (nextMode == "global")
                        await Api.SelectProxyAsync(AppConstants.GlobalGroup, AppConstants.ProxyGroup, ct).ConfigureAwait(false);
                    await Api.PatchModeAsync(nextMode, ct).ConfigureAwait(false);
                    RaiseStateChanged();
                }
            }
            else
            {
                RaiseStateChanged();
            }
        }
        catch
        {
            Store.UpdateSettings(s => s.ClashMode = prev);
            if (wasRunning && involvesBlock && !Core.IsRunning && !_shuttingDown)
            {
                try { await StartCoreAsync(CancellationToken.None).ConfigureAwait(false); } catch { }
            }
            RaiseStateChanged();
            throw;
        }
    }

    public async Task SelectNodeAsync(string nodeOrGroupName, CancellationToken ct = default)
    {
        Store.SelectedNode = nodeOrGroupName;
        var pin = Store.GetNodeOverride();
        if (pin != null && (nodeOrGroupName == AppConstants.AutoGroup || nodeOrGroupName == AppConstants.SmartGroup) && pin.Group != nodeOrGroupName)
        {
            pin.Group = nodeOrGroupName;
            Store.SetNodeOverride(pin);
            if (Core.IsRunning)
            {
                try { await Api.SelectProxyAsync(pin.Group, pin.Name, ct).ConfigureAwait(false); } catch { }
            }
        }

        if (Core.IsRunning)
        {
            await Api.SelectProxyAsync(AppConstants.ProxyGroup, nodeOrGroupName, ct).ConfigureAwait(false);
            var loopCt = _runtimeLoopsCts?.Token ?? CancellationToken.None;
            if (nodeOrGroupName == AppConstants.AutoGroup)
                _ = Task.Run(() => RunAutoSweepAsync(force: false, loopCt), loopCt);
            else if (nodeOrGroupName == AppConstants.SmartGroup)
                _ = Task.Run(() => RunSmartSweepAsync(force: false, loopCt), loopCt);
        }
        RaiseStateChanged();
    }

    public async Task SetNodeOverrideAsync(string nodeName, CancellationToken ct = default)
    {
        var activeSub = Store.ActiveSubId ?? "";
        var currentOuter = Store.SelectedNode;
        var group = currentOuter == AppConstants.AutoGroup ? AppConstants.AutoGroup : AppConstants.SmartGroup;
        Store.SetNodeOverride(new ManagedNodeOverride
        {
            Name = nodeName,
            Group = group,
            ProfileId = activeSub
        });
        _overrideFailStreak = 0;

        if (Core.IsRunning)
        {
            if (currentOuter != AppConstants.AutoGroup && currentOuter != AppConstants.SmartGroup)
            {
                Store.SelectedNode = group;
                await Api.SelectProxyAsync(AppConstants.ProxyGroup, group, ct).ConfigureAwait(false);
            }
            await Api.SelectProxyAsync(group, nodeName, ct).ConfigureAwait(false);
        }
        RaiseStateChanged();
    }

    public async Task ClearNodeOverrideAsync(CancellationToken ct = default)
    {
        var prev = Store.GetNodeOverride();
        Store.SetNodeOverride(null);
        _overrideFailStreak = 0;
        if (Core.IsRunning && prev != null)
        {
            if (prev.Group == AppConstants.AutoGroup)
                await RunAutoSweepAsync(force: true, ct).ConfigureAwait(false);
            else
                await RunSmartSweepAsync(force: true, ct).ConfigureAwait(false);
        }
        RaiseStateChanged();
    }

    public async Task<Dictionary<string, int?>> TestAllNodesDelayAsync(
        Action<string, int?>? onNodeTested = null,
        CancellationToken ct = default)
    {
        var results = new Dictionary<string, int?>(StringComparer.Ordinal);
        if (!Core.IsRunning) return results;

        var nodes = await GetAllDisplayNodesAsync(ct).ConfigureAwait(false);
        var testUrl = Store.GetSettings().TestUrl;
        using var sem = new SemaphoreSlim(8, 8);

        var tasks = nodes.Select(async node =>
        {
            await sem.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var (p, s) = await Api.TestNodeDelayDualAsync(node.Name, testUrl, force: true, ct).ConfigureAwait(false);
                lock (results) results[node.Name] = p ?? s;
                onNodeTested?.Invoke(node.Name, p ?? s);
                return new SmartProbeSample(node.Name, p, s, IsFresh: true);
            }
            finally
            {
                sem.Release();
            }
        });

        var samples = await Task.WhenAll(tasks).ConfigureAwait(false);
        Smart.RecordSweep(samples);

        if (Store.GetNodeOverride() == null)
        {
            var bestAuto = samples
                .Where(s => s.PrimaryDelayMs is > 0 && !PolicyGroupNormalizer.IsInfoPseudoNodeName(s.Name))
                .OrderBy(s => s.PrimaryDelayMs!.Value)
                .FirstOrDefault();
            if (!string.IsNullOrEmpty(bestAuto.Name))
            {
                try { await Api.SelectProxyAsync(AppConstants.AutoGroup, bestAuto.Name, ct).ConfigureAwait(false); } catch { }
            }

            var settings = Store.GetSettings();
            var routableNodes = FilterRoutableNodes(nodes);
            var smartNames = NodeRegionDetector.FilterSmartRegionMembers(routableNodes, routableNodes.Select(n => n.Name).ToList(), settings.SmartRegions);
            var smartGrp = await Api.GetProxyGroupAsync(AppConstants.SmartGroup, ct).ConfigureAwait(false);
            var bestSmart = Smart.ChooseBestNode(smartNames, smartGrp?.Now, samples.Select(s => s.Name).ToHashSet(StringComparer.Ordinal));
            if (!string.IsNullOrEmpty(bestSmart))
            {
                try { await Api.SelectProxyAsync(AppConstants.SmartGroup, bestSmart, ct).ConfigureAwait(false); } catch { }
            }
        }

        RaiseStateChanged();
        return results;
    }

    public async Task<List<ProxyNode>> GetAllDisplayNodesAsync(CancellationToken ct = default)
    {
        var sub = Store.GetSubscription(Store.ActiveSubId);
        if (sub == null) return [];
        var list = new List<ProxyNode>(sub.Nodes);
        if (Core.IsRunning && sub.ClashProxyProviders.Count > 0)
        {
            try
            {
                var provNodes = await Api.GetProviderNodesAsync(ct).ConfigureAwait(false);
                var seen = list.Select(n => n.Name).ToHashSet(StringComparer.Ordinal);
                foreach (var pn in provNodes)
                {
                    if (seen.Add(pn.Name))
                        list.Add(pn);
                }
            }
            catch { }
        }
        return list;
    }

    // --- Subscriptions Management ---

    public async Task<HydratedSubscription> AddSubscriptionAsync(string? customName, string inputUrlOrText, CancellationToken ct = default)
    {
        var trimmed = (inputUrlOrText ?? "").Trim();
        if (string.IsNullOrEmpty(trimmed))
            throw new ArgumentException("Please provide a subscription URL or share links.");

        var settings = Store.GetSettings();
        var proxyPort = Core.IsRunning ? settings.MixedPort : 0;

        HydratedSubscription sub;
        var isSingleLineHttpUrl = !trimmed.Contains('\n') && !trimmed.Contains('\r') &&
            (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
             trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase));
        if (isSingleLineHttpUrl)
        {
            var fetched = await SubscriptionService.FetchSubscriptionAsync(trimmed, proxyPort, ct).ConfigureAwait(false);
            if (fetched.Parsed.Nodes.Count == 0 && fetched.Parsed.ClashProxyProviders.Count == 0)
                throw new InvalidDataException("Subscription response did not contain any valid nodes or proxy-providers.");
            var uriHost = Uri.TryCreate(trimmed, UriKind.Absolute, out var u) ? u.Host : "Subscription";
            sub = new HydratedSubscription
            {
                Id = Guid.NewGuid().ToString(),
                Name = string.IsNullOrWhiteSpace(customName) ? uriHost : customName.Trim(),
                Url = trimmed,
                Format = fetched.Parsed.Format,
                UserInfo = fetched.UserInfo,
                UpdatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                Nodes = fetched.Parsed.Nodes,
                PolicyGroups = fetched.Parsed.PolicyGroups,
                ClashRules = fetched.Parsed.ClashRules,
                ClashRuleProviders = fetched.Parsed.ClashRuleProviders,
                ClashProxyProviders = fetched.Parsed.ClashProxyProviders,
                ClashHosts = fetched.Parsed.ClashHosts,
                ClashDns = fetched.Parsed.ClashDns,
                Raw = fetched.Raw
            };
        }
        else
        {
            var parsed = await SubscriptionService.ParseContentAsync(trimmed, ct).ConfigureAwait(false);
            if (parsed.Nodes.Count == 0 && parsed.ClashProxyProviders.Count == 0)
                throw new InvalidDataException("Could not parse any valid Clash nodes or share links.");

            sub = new HydratedSubscription
            {
                Id = Guid.NewGuid().ToString(),
                Name = string.IsNullOrWhiteSpace(customName) ? "Local Profile" : customName.Trim(),
                Url = "",
                Format = parsed.Format,
                UpdatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                Nodes = parsed.Nodes,
                PolicyGroups = parsed.PolicyGroups,
                ClashRules = parsed.ClashRules,
                ClashRuleProviders = parsed.ClashRuleProviders,
                ClashProxyProviders = parsed.ClashProxyProviders,
                ClashHosts = parsed.ClashHosts,
                ClashDns = parsed.ClashDns,
                Raw = trimmed
            };
        }

        var saved = Store.SaveSubscription(sub, makeActiveIfNone: true);
        RaiseStateChanged();
        return saved;
    }

    public async Task<ProfileUpdateSummary> RefreshSubscriptionAsync(string id, CancellationToken ct = default)
    {
        var current = Store.GetSubscription(id, includeRaw: true)
            ?? throw new KeyNotFoundException("Subscription not found.");
        if (string.IsNullOrWhiteSpace(current.Url))
            throw new InvalidOperationException("Local profiles do not have a remote URL to update.");

        var settings = Store.GetSettings();
        var proxyPort = current.UpdateViaProxy && Core.IsRunning ? settings.MixedPort : 0;
        Store.UpdateSubscriptionMetadata(id, e => e.AutoUpdateLastAttemptAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

        var fetched = await SubscriptionService.FetchSubscriptionAsync(current.Url, proxyPort, ct).ConfigureAwait(false);
        if (fetched.Parsed.Nodes.Count == 0 && fetched.Parsed.ClashProxyProviders.Count == 0)
            throw new InvalidDataException("Subscription update returned 0 nodes and 0 proxy-providers; kept existing configuration.");
        var next = new HydratedSubscription
        {
            Id = current.Id,
            Name = current.Name,
            Url = current.Url,
            Format = fetched.Parsed.Format,
            AutoUpdateMinutes = current.AutoUpdateMinutes,
            UpdateViaProxy = current.UpdateViaProxy,
            AutoUpdateLastAttemptAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            UserInfo = fetched.UserInfo ?? current.UserInfo,
            UpdatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            Nodes = fetched.Parsed.Nodes,
            PolicyGroups = fetched.Parsed.PolicyGroups,
            ClashRules = fetched.Parsed.ClashRules,
            ClashRuleProviders = fetched.Parsed.ClashRuleProviders,
            ClashProxyProviders = fetched.Parsed.ClashProxyProviders,
            ClashHosts = fetched.Parsed.ClashHosts,
            ClashDns = fetched.Parsed.ClashDns,
            Raw = fetched.Raw
        };

        var summary = Fingerprints.ComputeUpdateSummary(current, next);
        History.Save(current);
        var wasRunning = Store.ActiveSubId == id && Core.IsRunning;
        Store.SaveSubscription(next, makeActiveIfNone: false);

        if (wasRunning)
        {
            try
            {
                await RestartCoreIfRunningAsync(ct).ConfigureAwait(false);
            }
            catch
            {
                // Restore previous working profile and core if updated subscription failed to start
                Store.SaveSubscription(current, makeActiveIfNone: false);
                if (!Core.IsRunning && !_shuttingDown)
                {
                    try { await StartCoreAsync(CancellationToken.None).ConfigureAwait(false); } catch { }
                }
                RaiseStateChanged();
                throw;
            }
        }
        else
            RaiseStateChanged();

        return summary;
    }

    public async Task<HydratedSubscription> SaveRawSubscriptionContentAsync(string id, string rawContent, CancellationToken ct = default)
    {
        var current = Store.GetSubscription(id, includeRaw: true)
            ?? throw new KeyNotFoundException("Subscription not found.");
        var parsed = await SubscriptionService.ParseContentAsync(rawContent, ct).ConfigureAwait(false);
        if (parsed.Nodes.Count == 0 && parsed.ClashProxyProviders.Count == 0)
            throw new InvalidDataException("Edited content contains no supported nodes or proxy-providers.");

        History.Save(current);
        current.Format = parsed.Format;
        current.Nodes = parsed.Nodes;
        current.PolicyGroups = parsed.PolicyGroups;
        current.ClashRules = parsed.ClashRules;
        current.ClashRuleProviders = parsed.ClashRuleProviders;
        current.ClashProxyProviders = parsed.ClashProxyProviders;
        current.ClashHosts = parsed.ClashHosts;
        current.ClashDns = parsed.ClashDns;
        current.Raw = rawContent;
        current.UpdatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        var saved = Store.SaveSubscription(current, makeActiveIfNone: false);
        if (Store.ActiveSubId == id && Core.IsRunning)
            await RestartCoreIfRunningAsync(ct).ConfigureAwait(false);
        else
            RaiseStateChanged();
        return saved;
    }

    public async Task RollbackSubscriptionAsync(string id, CancellationToken ct = default)
    {
        var prev = History.Load(id) ?? throw new InvalidOperationException("No previous version is available.");
        var cur = Store.GetSubscription(id, includeRaw: true);
        if (cur != null) History.Save(cur);

        Store.SaveSubscription(prev, makeActiveIfNone: false);
        if (Store.ActiveSubId == id && Core.IsRunning)
            await RestartCoreIfRunningAsync(ct).ConfigureAwait(false);
        else
            RaiseStateChanged();
    }

    public async Task ActivateSubscriptionAsync(string id, CancellationToken ct = default)
    {
        if (Store.ActiveSubId == id) return;
        Store.ActiveSubId = id;
        Store.SetNodeOverride(null);
        if (Core.IsRunning)
            await RestartCoreIfRunningAsync(ct).ConfigureAwait(false);
        else
            RaiseStateChanged();
    }

    // --- Policy Groups & Remote Rule-Sets ---

    public async Task<List<PolicyGroupViewItem>> GetPolicyGroupsViewAsync(CancellationToken ct = default)
    {
        var sub = Store.GetSubscription(Store.ActiveSubId);
        if (sub == null) return [];
        var settings = Store.GetSettings();
        if (settings.UseBuiltinRules) return [];

        var proxyNames = sub.Nodes.Select(n => n.Name).ToList();
        var providerNames = sub.ClashProxyProviders.Keys.ToList();
        var prepared = PolicyGroupNormalizer.PrepareSourcePolicyGroups(sub.PolicyGroups, proxyNames, providerNames);
        var effectiveOverrides = MihomoConfigBuilder.BuildEffectiveOverrides(prepared, settings.RuleOverrides);
        var expanded = PolicyGroupNormalizer.ApplySourceGroupSelections(prepared, proxyNames, settings.RuleGroupSelections);

        var items = new List<PolicyGroupViewItem>(expanded.Count);
        foreach (var g in expanded)
        {
            var ov = effectiveOverrides.GetValueOrDefault(g.Name, "source");
            var currentOut = g.Members.FirstOrDefault() ?? AppConstants.AutoGroup;
            if (Core.IsRunning && ov == "source")
            {
                var live = await Api.GetProxyGroupAsync(g.Name, ct).ConfigureAwait(false);
                if (!string.IsNullOrEmpty(live?.Now))
                    currentOut = live.Now;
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

    public async Task SetPolicyGroupOverrideAsync(string groupName, string mode, CancellationToken ct = default)
    {
        Store.UpdateSettings(s => s.RuleOverrides[groupName] = mode);
        if (Core.IsRunning)
            await RestartCoreIfRunningAsync(ct).ConfigureAwait(false);
        else
            RaiseStateChanged();
    }

    public async Task SetPolicyGroupOutboundAsync(string groupName, string outbound, CancellationToken ct = default)
    {
        Store.UpdateSettings(s => s.RuleGroupSelections[groupName] = outbound);
        if (Core.IsRunning)
        {
            try
            {
                var mapped = outbound switch { "direct" => "DIRECT", "reject" => "REJECT", _ => outbound };
                await Api.SelectProxyAsync(groupName, mapped, ct).ConfigureAwait(false);
            }
            catch
            {
                await RestartCoreIfRunningAsync(ct).ConfigureAwait(false);
            }
        }
        RaiseStateChanged();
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
        if (Core.IsRunning)
            await RestartCoreIfRunningAsync(ct).ConfigureAwait(false);
        else
            RaiseStateChanged();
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
        catch (Exception ex)
        {
            existing.Error = ex.Message;
            Store.SaveCustomRuleSet(existing);
            throw;
        }

        Store.SaveCustomRuleSet(existing);
        if (Core.IsRunning && existing.Enabled)
            await RestartCoreIfRunningAsync(ct).ConfigureAwait(false);
        else
            RaiseStateChanged();
    }

    public void OpenWebDashboard()
    {
        var s = Store.GetSettings();
        var url = $"http://127.0.0.1:{s.ClashApiPort}/ui/#/setup?hostname=127.0.0.1&port={s.ClashApiPort}&secret={Uri.EscapeDataString(Core.ClashApiSecret)}&protocol=http";
        Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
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
        Volatile.Write(ref _coreStartedAtMs, Environment.TickCount64);
        _lastPhysicalNetworkKey = SmartSelectionEngine.ComputeNetworkFingerprint();
        if (!_networkAddressSubscribed)
        {
            try
            {
                NetworkChange.NetworkAddressChanged += OnNetworkAddressChanged;
                _networkAddressSubscribed = true;
            }
            catch { }
        }

        // 1. Traffic stream
        _ = Task.Run(() => Api.StreamTrafficAsync(sample => TrafficUpdated?.Invoke(sample), token), token);

        // 2. Managed Auto loop
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(500, token).ConfigureAwait(false);
                while (!token.IsCancellationRequested)
                {
                    try
                    {
                        await RunAutoSweepAsync(force: false, token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
                    catch { }
                    var active = Store.SelectedNode == AppConstants.AutoGroup;
                    await Task.Delay(active ? 60_000 : 240_000, token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) { }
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
                    try
                    {
                        await PollDialFeedbackOnceAsync(token).ConfigureAwait(false);
                        await RunSmartSweepAsync(force: false, token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
                    catch { }
                    var active = Store.SelectedNode == AppConstants.SmartGroup;
                    var delayMs = active
                        ? Smart.GetRecommendedSweepIntervalMs(Store.GetNodeOverride() != null)
                        : 240_000;
                    await Task.Delay(delayMs, token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) { }
            catch { }
        }, token);
    }

    private void StopRuntimeLoops()
    {
        Interlocked.Increment(ref _networkRecoverySeq);
        if (_networkAddressSubscribed)
        {
            _networkAddressSubscribed = false;
            try { NetworkChange.NetworkAddressChanged -= OnNetworkAddressChanged; } catch { }
        }
        var old = Interlocked.Exchange(ref _runtimeLoopsCts, null);
        if (old != null)
        {
            old.Cancel();
            old.Dispose();
        }
        _autoSelector.Reset();
    }

    public void NotifySystemPowerResume()
    {
        if (_shuttingDown || !Core.IsRunning) return;
        ScheduleNetworkRecovery("system resume", isPowerResume: true, delayMs: 1800);
    }

    private void OnNetworkAddressChanged(object? sender, EventArgs e)
    {
        if (_shuttingDown || !Core.IsRunning) return;
        ScheduleNetworkRecovery("network change", isPowerResume: false, delayMs: 1500);
    }

    internal static bool ShouldExecuteNetworkRecovery(
        bool isPowerResume,
        string previousPhysicalKey,
        string currentPhysicalKey,
        long nowMs,
        long coreStartedAtMs,
        long lastRecoveryCompletedAtMs)
    {
        if (lastRecoveryCompletedAtMs > 0 && nowMs - lastRecoveryCompletedAtMs < 4_000)
            return false;

        if (isPowerResume)
            return true;

        // Ignore address churn immediately after core startup (e.g. Dart's own TUN adapter initialization).
        if (coreStartedAtMs > 0 && nowMs - coreStartedAtMs < 5_000)
            return false;

        // Wait until a physical interface has an active IP instead of thrashing mid-handoff.
        if (string.IsNullOrWhiteSpace(currentPhysicalKey))
            return false;

        return !string.Equals(previousPhysicalKey, currentPhysicalKey, StringComparison.Ordinal);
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
                if (_shuttingDown || !Core.IsRunning || Volatile.Read(ref _networkRecoverySeq) != seq)
                    return;

                await _networkRecoveryLock.WaitAsync(loopCt).ConfigureAwait(false);
                try
                {
                    if (_shuttingDown || !Core.IsRunning || Volatile.Read(ref _networkRecoverySeq) != seq)
                        return;

                    var nowMs = Environment.TickCount64;
                    var currentKey = SmartSelectionEngine.ComputeNetworkFingerprint();
                    if (!ShouldExecuteNetworkRecovery(
                            isPowerResume,
                            _lastPhysicalNetworkKey,
                            currentKey,
                            nowMs,
                            Volatile.Read(ref _coreStartedAtMs),
                            Volatile.Read(ref _lastRecoveryCompletedAtMs)))
                    {
                        return;
                    }

                    if (!string.IsNullOrWhiteSpace(currentKey))
                        _lastPhysicalNetworkKey = currentKey;
                    Volatile.Write(ref _lastRecoveryCompletedAtMs, nowMs);

                    try { await Api.CloseAllConnectionsAsync(loopCt).ConfigureAwait(false); } catch { }
                    var dnsFlushed = false;
                    try { dnsFlushed = await Api.FlushDnsCacheAsync(loopCt).ConfigureAwait(false); } catch { }

                    Api.ClearDelayCaches();
                    _autoSelector.Reset();
                    Connections.Invalidate();

                    var activeSub = Store.GetSubscription(Store.ActiveSubId);
                    if (activeSub != null)
                        Smart.ActivateContext(activeSub.Id, Store.GetSettings().TestUrl, activeSub.Nodes);

                    Core.AppendGuiLog(dnsFlushed
                        ? $"Recovered after {reason}: closed stale connections and flushed DNS cache."
                        : $"Recovered after {reason}: closed stale connections.");

                    var selected = Store.SelectedNode;
                    if (selected == AppConstants.AutoGroup)
                        _ = Task.Run(() => RunAutoSweepAsync(force: false, loopCt), loopCt);
                    else if (selected == AppConstants.SmartGroup)
                        _ = Task.Run(() => RunSmartSweepAsync(force: false, loopCt), loopCt);

                    RaiseStateChanged();
                }
                finally
                {
                    _networkRecoveryLock.Release();
                }
            }
            catch (OperationCanceledException) { }
            catch { }
        }, loopCt);
    }

    private static List<ProxyNode> FilterRoutableNodes(List<ProxyNode> nodes)
    {
        var real = nodes.Where(static n => !PolicyGroupNormalizer.IsInfoPseudoNodeName(n.Name)).ToList();
        return real.Count > 0 ? real : nodes;
    }

    private async Task RunAutoSweepAsync(bool force, CancellationToken ct)
    {
        if (!Core.IsRunning || _shuttingDown) return;
        if (!await _sweepLock.WaitAsync(0, ct).ConfigureAwait(false)) return;
        try
        {
            if (!Core.IsRunning || _shuttingDown) return;
            var nodes = FilterRoutableNodes(await GetAllDisplayNodesAsync(ct).ConfigureAwait(false));
            if (nodes.Count == 0) return;

            var routableNames = nodes.Select(n => n.Name).ToList();
            var grp = await Api.GetProxyGroupAsync(AppConstants.AutoGroup, ct).ConfigureAwait(false);
            var currentNode = grp?.Now;

            var pin = Store.GetNodeOverride();
            var pinnedAuto = pin is { Group: AppConstants.AutoGroup } ? pin.Name : null;
            var testUrl = Store.GetSettings().TestUrl;
            var batch = _autoSelector.BuildProbeBatch(routableNames, currentNode, pinnedAuto, force);

            using var sem = new SemaphoreSlim(6, 6);
            var tasks = batch.Select(async name =>
            {
                await sem.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    var d = await Api.TestNodeDelayAsync(name, testUrl, 8000, force: true, isSecondary: false, ct).ConfigureAwait(false);
                    return (Name: name, Delay: d);
                }
                finally { sem.Release(); }
            });
            var results = await Task.WhenAll(tasks).ConfigureAwait(false);
            var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            _autoSelector.RecordSamples(results, nowMs);

            if (pin is { Group: AppConstants.AutoGroup })
            {
                var pinRes = results.FirstOrDefault(r => r.Name == pin.Name);
                if (pinRes.Name != null && pinRes.Delay == null)
                {
                    if (++_overrideFailStreak >= 2)
                    {
                        Store.SetNodeOverride(null);
                        _overrideFailStreak = 0;
                    }
                    else return;
                }
                else
                {
                    _overrideFailStreak = 0;
                    return;
                }
            }

            var chosen = _autoSelector.ChooseTargetNode(routableNames, currentNode, nowMs);
            if (!string.IsNullOrEmpty(chosen) && !string.Equals(chosen, currentNode, StringComparison.Ordinal))
            {
                await Api.SelectProxyAsync(AppConstants.AutoGroup, chosen, ct).ConfigureAwait(false);
                RaiseStateChanged();
            }
        }
        catch { }
        finally
        {
            _sweepLock.Release();
        }
    }

    private async Task RunSmartSweepAsync(bool force, CancellationToken ct)
    {
        if (!Core.IsRunning || _shuttingDown) return;
        if (!await _sweepLock.WaitAsync(0, ct).ConfigureAwait(false)) return;
        try
        {
            if (!Core.IsRunning || _shuttingDown) return;
            var nodes = FilterRoutableNodes(await GetAllDisplayNodesAsync(ct).ConfigureAwait(false));
            if (nodes.Count == 0) return;

            var settings = Store.GetSettings();
            var smartNames = NodeRegionDetector.FilterSmartRegionMembers(nodes, nodes.Select(n => n.Name).ToList(), settings.SmartRegions);
            var smartSet = smartNames.ToHashSet(StringComparer.Ordinal);
            var smartNodes = nodes.Where(n => smartSet.Contains(n.Name)).ToList();
            if (smartNodes.Count == 0) return;

            var grp = await Api.GetProxyGroupAsync(AppConstants.SmartGroup, ct).ConfigureAwait(false);
            var batch = Smart.SelectProbeBatch(smartNodes, grp?.Now, force, ref _smartBatchCursor);

            var pin = Store.GetNodeOverride();
            if (pin is { Group: AppConstants.SmartGroup } && !batch.Contains(pin.Name))
                batch.Add(pin.Name);

            using var sem = new SemaphoreSlim(6, 6);
            var tasks = batch.Select(async name =>
            {
                await sem.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    var (p, s) = await Api.TestNodeDelayDualAsync(name, settings.TestUrl, force: true, ct).ConfigureAwait(false);
                    return new SmartProbeSample(name, p, s, IsFresh: true);
                }
                finally { sem.Release(); }
            });
            var samples = await Task.WhenAll(tasks).ConfigureAwait(false);
            Smart.RecordSweep(samples);

            if (pin is { Group: AppConstants.SmartGroup })
            {
                var pinSample = samples.FirstOrDefault(x => x.Name == pin.Name);
                if (!string.IsNullOrEmpty(pinSample.Name) && pinSample.PrimaryDelayMs == null && pinSample.SecondaryDelayMs == null)
                {
                    if (++_overrideFailStreak >= 2)
                    {
                        Store.SetNodeOverride(null);
                        _overrideFailStreak = 0;
                    }
                    else return;
                }
                else
                {
                    _overrideFailStreak = 0;
                    return;
                }
            }

            var chosen = Smart.ChooseBestNode(smartNames, grp?.Now, batch.ToHashSet(StringComparer.Ordinal));
            if (!string.IsNullOrEmpty(chosen) && !string.Equals(chosen, grp?.Now, StringComparison.Ordinal))
            {
                await Api.SelectProxyAsync(AppConstants.SmartGroup, chosen, ct).ConfigureAwait(false);
            }
            RaiseStateChanged();
        }
        catch { }
        finally
        {
            _sweepLock.Release();
        }
    }

    private async Task PollDialFeedbackOnceAsync(CancellationToken ct)
    {
        if (!_dialFeedbackSupported || !Core.IsRunning) return;
        try
        {
            var resp = await Api.GetDialFeedbackAsync(_dialFeedbackSeq, ct).ConfigureAwait(false);
            if (resp == null)
            {
                _dialFeedbackSupported = false;
                return;
            }
            _dialFeedbackSeq = Math.Max(0, resp.Sequence);

            if (resp.Events == null) return;
            foreach (var ev in resp.Events)
            {
                if (ev.Group != AppConstants.SmartGroup || string.Equals(ev.ErrorClass, "canceled", StringComparison.OrdinalIgnoreCase))
                    continue;
                var kind = ev.Success ? "dialSuccess" : (ev.ErrorClass == "soft-fail" ? "softFail" : "dialFailure");
                Smart.RecordHealthSignal(ev.Proxy, ev.Phase, kind, durationMs: ev.DurationMs);
            }
        }
        catch { }
    }

    private void StartBackgroundSchedulers()
    {
        var oldBg = Interlocked.Exchange(ref _backgroundTimersCts, null);
        if (oldBg != null)
        {
            oldBg.Cancel();
            oldBg.Dispose();
        }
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
                        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                        foreach (var sub in Store.ListSubscriptions())
                        {
                            if (sub.AutoUpdateMinutes <= 0 || string.IsNullOrEmpty(sub.Url)) continue;
                            var dueMs = sub.AutoUpdateMinutes * 60_000L;
                            if (now - Math.Max(sub.UpdatedAt, sub.AutoUpdateLastAttemptAt) >= dueMs)
                            {
                                try { await RefreshSubscriptionAsync(sub.Id, token).ConfigureAwait(false); }
                                catch (Exception ex) { Core.AppendGuiLog($"Auto-update '{sub.Name}' failed: {ex.Message}"); }
                            }
                        }

                        foreach (var crs in Store.ListCustomRuleSets())
                        {
                            if (crs.AutoUpdateMinutes <= 0 || string.IsNullOrEmpty(crs.Url)) continue;
                            var dueMs = crs.AutoUpdateMinutes * 60_000L;
                            if (now - Math.Max(crs.UpdatedAt, crs.AutoUpdateLastAttemptAt) >= dueMs)
                            {
                                try { await RefreshRemoteRuleSetAsync(crs.Id, token).ConfigureAwait(false); }
                                catch { }
                            }
                        }
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
                    catch (Exception ex) { Core.AppendGuiLog($"Background auto-updater error: {ex.Message}"); }
                }
            }
            catch (OperationCanceledException) { }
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
                {
                    // Fresh install with bundled GeoData: seed timestamp to now so we don't spam GitHub 30s after first launch
                    geoUpd = now;
                    Store.SetGeoTimestamps(updatedAt: geoUpd);
                }
                if (now - geoUpd >= 7L * 86400 * 1000 && now - geoAtt >= 6L * 3600 * 1000)
                {
                    await UpdateGeoDataSafelyAsync(null, token).ConfigureAwait(false);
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

            await _configMutationLock.WaitAsync().ConfigureAwait(false);
            try
            {
                if (_shuttingDown || Volatile.Read(ref _coreGeneration) != exitGen || Core.IsRunning)
                    return;
                wasSystemProxyOn = _systemProxyOn;
                StopRuntimeLoops();
                SystemProxy.StopGuard();
                if (_systemProxyOn)
                {
                    await SystemProxy.DisableOwnedProxyAsync().ConfigureAwait(false);
                    _systemProxyOn = false;
                }
                Connections.Invalidate();
                Api.ClearDelayCaches();
                try { Smart.Flush(); } catch { }

                // Bounded-backoff automatic recovery: max 3 automatic restarts within a 120s sliding window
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
            finally
            {
                _configMutationLock.Release();
            }

            var lang = Store.GetSettings().Language;
            RaiseStateChanged();

            if (attempt <= 0)
            {
                RaiseToast(
                    lang == "en"
                        ? $"Core stopped unexpectedly (code {code}); auto-restart paused after repeated crashes."
                        : $"内核意外停止（退出码 {code}），连续异常已暂停自动重启。",
                    true);
                return;
            }

            var backoffMs = attempt switch { 1 => 1500, 2 => 3000, _ => 6000 };
            Core.AppendGuiLog($"Core exited unexpectedly (code {code}); scheduling auto-recovery attempt {attempt}/3 in {backoffMs}ms.");
            RaiseToast(
                lang == "en"
                    ? $"Core stopped unexpectedly (code {code}); recovering automatically ({attempt}/3)..."
                    : $"内核意外停止（退出码 {code}），正在自动恢复（{attempt}/3）...",
                true);

            await Task.Delay(backoffMs).ConfigureAwait(false);
            if (_shuttingDown || Volatile.Read(ref _coreGeneration) != exitGen) return;

            await _configMutationLock.WaitAsync().ConfigureAwait(false);
            try
            {
                if (_shuttingDown || Volatile.Read(ref _coreGeneration) != exitGen || Core.IsRunning)
                    return;
                await StartCoreUnlockedAsync(CancellationToken.None, preserveSystemProxy: wasSystemProxyOn).ConfigureAwait(false);
                Core.AppendGuiLog($"Auto-recovery attempt {attempt}/3 succeeded.");
                RaiseToast(lang == "en" ? "Core recovered automatically." : "内核已自动恢复运行。", false);
            }
            catch (Exception ex)
            {
                Core.AppendGuiLog($"Auto-recovery attempt {attempt}/3 failed: {ex.Message}");
                RaiseToast(
                    lang == "en"
                        ? $"Core auto-recovery failed: {ex.Message}"
                        : $"内核自动恢复失败：{ex.Message}",
                    true);
                RaiseStateChanged();
            }
            finally
            {
                _configMutationLock.Release();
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
                if (info.Exists && info.Length > 512 * 1024)
                    FileUtils.ReplaceFile(crashLogPath, crashLogPath + ".old");
                File.AppendAllText(crashLogPath, $"[{DateTimeOffset.UtcNow:O}] Previous session ended unexpectedly.\n");
            }

            var session = new ActiveSessionInfo
            {
                Pid = Environment.ProcessId,
                StartedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                Version = AppConstants.AppVersion,
                CoreType = "mihomo"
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
        try { Smart.Flush(); } catch { }
        if (!isCrash)
            FileUtils.TryDelete(Path.Combine(Store.RootDirectory, "active-session.json"));
    }

    public async Task ShutdownAsync()
    {
        _shuttingDown = true;
        var oldBg = Interlocked.Exchange(ref _backgroundTimersCts, null);
        if (oldBg != null)
        {
            oldBg.Cancel();
            oldBg.Dispose();
        }
        StopRuntimeLoops();
        SystemProxy.BeginShutdown();

        var acquired = false;
        try { acquired = await _configMutationLock.WaitAsync(5000).ConfigureAwait(false); } catch { }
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
            Smart.Flush();
            FileUtils.TryDelete(Path.Combine(Store.RootDirectory, "active-session.json"));
        }
        finally
        {
            if (acquired)
                _configMutationLock.Release();
        }
    }

    public void RaiseStateChanged() => StateChanged?.Invoke();
    public void RaiseToast(string msg, bool isError) => ToastRequested?.Invoke(msg, isError);

    public ReleaseNotesEntry? PeekPendingWhatsNew()
    {
        var current = AppConstants.AppVersion;
        var markerPath = Path.Combine(Store.RootDirectory, ReleaseNotesCatalog.PendingUpdateMarkerFileName);
        var hasMarker = File.Exists(markerPath);
        var lastSeen = Store.GetLastSeenAppVersion();

        if (ReleaseNotesCatalog.ShouldShowWhatsNew(current, lastSeen, Store.HadExistingConfigOnLoad, hasMarker) &&
            ReleaseNotesCatalog.TryGetForVersion(current, out var entry))
        {
            return entry;
        }

        // Fresh install or version without dedicated release notes: record current version quietly so future upgrades are detected.
        if (hasMarker)
            FileUtils.TryDelete(markerPath);
        if (!string.Equals(lastSeen, current, StringComparison.Ordinal))
            Store.SetLastSeenAppVersion(current);
        return null;
    }

    public void AcknowledgeWhatsNew(string? version = null)
    {
        var markerPath = Path.Combine(Store.RootDirectory, ReleaseNotesCatalog.PendingUpdateMarkerFileName);
        FileUtils.TryDelete(markerPath);
        Store.SetLastSeenAppVersion(string.IsNullOrWhiteSpace(version) ? AppConstants.AppVersion : version);
    }

    public void Dispose()
    {
        ShutdownAsync().GetAwaiter().GetResult();
        SystemProxy.Dispose();
        Api.Dispose();
        Core.Dispose();
    }
}
