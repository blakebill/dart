using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using Dart.Core.Models;
using Dart.Core.Runtime;
using Dart.Core.Smart;
using Xunit;

namespace Dart.Tests;

public sealed class LocalApiLatencyAndConcurrencyTests : IDisposable
{
    private readonly string _tempDir;

    public LocalApiLatencyAndConcurrencyTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"dart-local-api-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    private DartController CreateController(string name, HttpMessageHandler handler, bool running = true, bool includeHaloNode = false, bool includeProvider = false)
    {
        var dir = Path.Combine(_tempDir, name);
        var noBin = Path.Combine(dir, "no-bin");
        Directory.CreateDirectory(noBin);

        var ctrl = new DartController(dir, bundledBinDirectory: noBin);
        ctrl.Api.ReplaceHttpHandlerForTest(handler, disposeHandler: false);
        ctrl.Core.ForceRunningForTest = running;
        ctrl.Store.UpdateSettings(s => s.ControlMode = ControlConstants.ModeReadWrite);
        List<ProxyNode> nodes =
        [
            new ProxyNode { Name = "HK-01", Type = "trojan", Server = "127.0.0.1", Port = 443, Password = "pw" },
            new ProxyNode { Name = "JP-01", Type = "trojan", Server = "127.0.0.1", Port = 444, Password = "pw" }
        ];
        if (includeHaloNode)
            nodes.Add(new ProxyNode { Name = "HALO-01", Type = "halo", Server = "127.0.0.1", Port = 8443, Password = "pw" });
        var sub = new HydratedSubscription
        {
            Id = "sub-1",
            Name = "TestProfile",
            Format = "clash",
            Nodes = nodes
        };
        if (includeProvider)
        {
            sub.ClashProxyProviders["prov-a"] = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
            {
                ["type"] = JsonElement.Parse("\"http\""),
                ["url"] = JsonElement.Parse("\"https://example.com/provider.yaml\"")
            };
        }
        ctrl.Store.SaveSubscription(sub, makeActiveIfNone: true);
        return ctrl;
    }

    private sealed class RecordingClashHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>? customResponder = null) : HttpMessageHandler
    {
        private readonly ConcurrentQueue<string> _requests = new();

        public IReadOnlyList<string> Requests => [.. _requests];
        public int CountPath(string path) => _requests.Count(r => r.EndsWith($" {path}", StringComparison.Ordinal));
        public int CountPrefix(string prefix) => _requests.Count(r => r.Contains($" {prefix}", StringComparison.Ordinal));

        public void Clear()
        {
            while (_requests.TryDequeue(out _)) { }
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri?.AbsolutePath ?? "";
            _requests.Enqueue($"{request.Method.Method} {path}");
            if (customResponder != null) return await customResponder(request, cancellationToken);
            return DefaultResponse(request.Method, path);
        }

        public static HttpResponseMessage DefaultResponse(HttpMethod method, string path)
        {
            var body = path switch
            {
                "/fletch/info" => """{"version":"0.9.5","geodataBackend":"fgd-mmap","fgdGeositeCategories":120,"fgdGeoipCategories":60,"geodataDegraded":false,"tunStrictRoute":true}""",
                "/version" => """{"version":"0.9.5"}""",
                "/configs" => """{"mode":"rule"}""",
                "/proxies" => """{"proxies":{"🚀 Proxy":{"name":"🚀 Proxy","type":"Selector","now":"♻️ Auto"},"♻️ Auto":{"name":"♻️ Auto","type":"URLTest","now":"HK-01"},"🧠 Smart":{"name":"🧠 Smart","type":"Smart","now":"HK-01"},"HK-01":{"name":"HK-01","type":"Trojan"},"JP-01":{"name":"JP-01","type":"Trojan"}}}""",
                "/rules" => """{"rules":[{"type":"DOMAIN","payload":"a.test","proxy":"HK-01"},{"type":"MATCH","payload":"","proxy":"HK-01"}]}""",
                "/fletch/connections/summary" => """{"uploadTotal":100,"downloadTotal":200,"activeConnections":2}""",
                "/connections" when method == HttpMethod.Get => """{"uploadTotal":100,"downloadTotal":200,"connections":[]}""",
                "/fletch/dns/records" => """{"records":[]}""",
                "/halo/health" => """{"status":"ok","activeQuicStreams":3,"activeH2Streams":1,"activeUdpSessions":2,"udpQueueDrops":0}""",
                "/halo/stats" => """{"protocol":"halo-v1","streams":{"rawSpliceSwitches":7}}""",
                "/halo/performance" => """{"quicZeroRttAccepted":5}""",
                "/providers/proxies" => """{"providers":{"prov-a":{"proxies":[{"name":"PROV-SG-01","type":"Trojan"}]}}}""",
                _ when path.StartsWith("/proxies/", StringComparison.Ordinal) && path.EndsWith("/delay", StringComparison.Ordinal) =>
                    """{"delay":42}""",
                _ when path.StartsWith("/proxies/", StringComparison.Ordinal) && path.EndsWith("/smart", StringComparison.Ordinal) =>
                    """{"mode":"balanced","buckets":[],"decisions":[]}""",
                _ when path.StartsWith("/proxies/", StringComparison.Ordinal) =>
                    """{"name":"🚀 Proxy","type":"Selector","now":"HK-01"}""",
                _ => "{}"
            };

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
        }
    }

    private sealed class ConcurrencyBarrierHandler : HttpMessageHandler
    {
        private readonly HashSet<string> _requiredKeys;
        private readonly HashSet<string> _arrivedKeys = new(StringComparer.Ordinal);
        private readonly Lock _gate = new();
        private readonly TaskCompletionSource _allArrived = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly int _barrierTimeoutMs;
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>? _customResponder;

        public bool BarrierMet => _allArrived.Task.IsCompletedSuccessfully;

        public ConcurrencyBarrierHandler(
            IEnumerable<string> requiredKeys,
            int barrierTimeoutMs = 1500,
            Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>? customResponder = null)
        {
            _requiredKeys = new HashSet<string>(requiredKeys, StringComparer.Ordinal);
            _barrierTimeoutMs = barrierTimeoutMs;
            _customResponder = customResponder;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri?.AbsolutePath ?? "";
            var key = $"{request.Method.Method} {path}";
            bool isRequired;
            lock (_gate)
            {
                isRequired = _requiredKeys.Contains(key);
                if (isRequired)
                {
                    _arrivedKeys.Add(key);
                    if (_arrivedKeys.Count >= _requiredKeys.Count) _allArrived.TrySetResult();
                }
            }

            if (isRequired)
            {
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeoutCts.CancelAfter(_barrierTimeoutMs);
                await _allArrived.Task.WaitAsync(timeoutCts.Token);
            }

            if (_customResponder != null) return await _customResponder(request, cancellationToken);
            return RecordingClashHandler.DefaultResponse(request.Method, path);
        }
    }

    [Fact]
    public async Task ControlPipeServer_LocalFlagHandlers_EmitZeroClashStatusHttpCalls()
    {
        using var handler = new RecordingClashHandler();
        using var ctrl = CreateController("ipc-zero-status", handler, running: true);

        // 1. HandleSetSystemProxyAsync (dry-run and stopped-guard) -> zero HTTP calls
        handler.Clear();
        var sysProxyResp = await ctrl.ControlServer.DispatchRequestAsync(
            new() { Id = "sp-1", Method = "set_system_proxy", Params = new() { Enable = true, DryRun = true } }, default);
        Assert.True(sysProxyResp.Ok);
        Assert.Empty(handler.Requests);

        // 2. HandleTestNodesAsync -> zero /proxies status or /fletch/info calls (only /delay probe)
        handler.Clear();
        var testResp = await ctrl.ControlServer.DispatchRequestAsync(
            new() { Id = "tn-1", Method = "test_nodes", Params = new() { Node = "HK-01" } }, default);
        Assert.True(testResp.Ok);
        Assert.Equal(0, handler.CountPath("/proxies"));
        Assert.Equal(0, handler.CountPath("/fletch/info"));
        Assert.Contains(handler.Requests, r => r.EndsWith("/delay", StringComparison.Ordinal));

        // 3. HandleFlushRuntimeAsync -> zero /proxies status or /fletch/info calls
        handler.Clear();
        var flushResp = await ctrl.ControlServer.DispatchRequestAsync(
            new() { Id = "fl-1", Method = "flush_runtime", Params = new() { Action = "all" } }, default);
        Assert.True(flushResp.Ok);
        Assert.Equal("Flushed: dns, fakeip, connections(all)", flushResp.Data!.Mutation!.Summary);
        Assert.Equal(0, handler.CountPath("/proxies"));
        Assert.Equal(0, handler.CountPath("/fletch/info"));
        Assert.Equal(1, handler.CountPath("/cache/dns/flush"));
        Assert.Equal(1, handler.CountPath("/cache/fakeip/flush"));
        Assert.Equal(1, handler.CountPath("/connections"));

        // 4. HandleDiagnoseAsync when stopped -> zero Clash HTTP calls at all
        ctrl.Core.ForceRunningForTest = false;
        handler.Clear();
        var diagResp = await ctrl.ControlServer.DispatchRequestAsync(
            new() { Id = "dg-1", Method = "diagnose_network" }, default);
        Assert.True(diagResp.Ok);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task HandleSelectNodeAsync_DefersStatusFetchAndSkipsItOnUnpinAndValidationErrors()
    {
        using var handler = new RecordingClashHandler();
        using var ctrl = CreateController("ipc-select-defer", handler, running: true);

        // Unpin path -> 0 status HTTP calls
        handler.Clear();
        var unpinResp = await ctrl.ControlServer.DispatchRequestAsync(
            new() { Id = "unpin", Method = "select_node", Params = new() { Pin = false, DryRun = true } }, default);
        Assert.True(unpinResp.Ok);
        Assert.Empty(handler.Requests);

        // Missing node validation error -> 0 status HTTP calls
        handler.Clear();
        var missingResp = await ctrl.ControlServer.DispatchRequestAsync(
            new() { Id = "miss", Method = "select_node", Params = new() { Node = "" } }, default);
        Assert.False(missingResp.Ok);
        Assert.Equal("invalid_params", missingResp.ErrorCode);
        Assert.Empty(handler.Requests);

        // Unknown node validation error -> 0 status HTTP calls
        handler.Clear();
        var unknownResp = await ctrl.ControlServer.DispatchRequestAsync(
            new() { Id = "unk", Method = "select_node", Params = new() { Node = "NonExistent-99" } }, default);
        Assert.False(unknownResp.Ok);
        Assert.Equal("not_found", unknownResp.ErrorCode);
        Assert.Empty(handler.Requests);

        // Built-in group pin validation error -> 0 status HTTP calls
        handler.Clear();
        var badPinResp = await ctrl.ControlServer.DispatchRequestAsync(
            new() { Id = "badpin", Method = "select_node", Params = new() { Node = "auto", Pin = true } }, default);
        Assert.False(badPinResp.Ok);
        Assert.Equal("invalid_params", badPinResp.ErrorCode);
        Assert.Empty(handler.Requests);

        // Valid select_node dry-run -> uses queryAllGroups: false (never GET /proxies)
        handler.Clear();
        var selectResp = await ctrl.ControlServer.DispatchRequestAsync(
            new() { Id = "sel", Method = "select_node", Params = new() { Node = "HK-01", DryRun = true } }, default);
        Assert.True(selectResp.Ok);
        Assert.Equal(0, handler.CountPath("/proxies"));
    }

    [Fact]
    public async Task GetRuntimeStatusAsync_CachesFletchInfoPerGenerationAndInvalidatesOnResetOrClear()
    {
        using var handler = new RecordingClashHandler();
        using var ctrl = CreateController("fletch-info-cache", handler, running: true);

        // Repeated GetRuntimeStatusAsync + GetCachedFletchInfoAsync in same generation -> at most 1 GET /fletch/info
        var st1 = await ctrl.GetRuntimeStatusAsync(queryAllGroups: true);
        var st2 = await ctrl.GetRuntimeStatusAsync(queryAllGroups: false);
        var st3 = await ctrl.GetRuntimeStatusAsync(queryAllGroups: false);
        var info = await ctrl.GetCachedFletchInfoAsync();

        Assert.Equal(1, handler.CountPath("/fletch/info"));
        Assert.Equal("fgd-mmap", st1.GeodataBackend);
        Assert.Equal("fgd-mmap", st2.GeodataBackend);
        Assert.Equal("fgd-mmap", st3.GeodataBackend);
        Assert.Equal(120, st3.FgdGeositeCategories);
        Assert.Equal(60, st3.FgdGeoipCategories);
        Assert.Equal("fgd-mmap", info?.GeodataBackend);

        // ClearLiveViewCaches invalidates the FletchInfo cache
        ctrl.ClearLiveViewCaches();
        _ = await ctrl.GetRuntimeStatusAsync(queryAllGroups: false);
        Assert.Equal(2, handler.CountPath("/fletch/info"));

        // Cached again within same generation
        _ = await ctrl.GetRuntimeStatusAsync(queryAllGroups: false);
        Assert.Equal(2, handler.CountPath("/fletch/info"));

        // ResetLiveCaches invalidates the FletchInfo cache
        ctrl.ResetLiveCaches();
        _ = await ctrl.GetCachedFletchInfoAsync();
        Assert.Equal(3, handler.CountPath("/fletch/info"));
    }

    [Fact]
    public async Task ShouldQueryAllGroupsForRefresh_DoesNotPinQueryAllWhenManagedGroupNowIsNull()
    {
        using var handler = new RecordingClashHandler((req, _) =>
        {
            var path = req.RequestUri?.AbsolutePath ?? "";
            if (path == "/proxies")
            {
                // Profile omits Fallback and Smart groups (both Now values are null)
                const string json = """{"proxies":{"🚀 Proxy":{"name":"🚀 Proxy","type":"Selector","now":"♻️ Auto"},"♻️ Auto":{"name":"♻️ Auto","type":"URLTest","now":"HK-01"}}}""";
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(json, Encoding.UTF8, "application/json")
                });
            }
            return Task.FromResult(RecordingClashHandler.DefaultResponse(req.Method, path));
        });
        using var ctrl = CreateController("full-group-gen", handler, running: true);

        Assert.False(ctrl.HasCompletedFullGroupQueryForCurrentGeneration);
        Assert.True(ctrl.ShouldQueryAllGroupsForRefresh(isNodesTab: false));

        // First full refresh runs GET /proxies; FallbackNow and SmartNow remain null
        var st = await ctrl.GetRuntimeStatusAsync(queryAllGroups: true);
        Assert.True(st.Running);
        Assert.Equal("HK-01", st.AutoNow);
        Assert.Null(st.SmartNow);
        Assert.Null(st.FallbackNow);

        // Non-Nodes tabs must NOT stay pinned to queryAll = true
        Assert.True(ctrl.HasCompletedFullGroupQueryForCurrentGeneration);
        Assert.False(ctrl.ShouldQueryAllGroupsForRefresh(isNodesTab: false));
        // Nodes tab still requests full group state
        Assert.True(ctrl.ShouldQueryAllGroupsForRefresh(isNodesTab: true));

        // Cache invalidation resets the per-generation completion marker
        ctrl.ClearLiveViewCaches();
        Assert.False(ctrl.HasCompletedFullGroupQueryForCurrentGeneration);
        Assert.True(ctrl.ShouldQueryAllGroupsForRefresh(isNodesTab: false));
    }

    [Fact]
    public async Task HandleFlushRuntimeAsync_AllAction_ExecutesDnsFakeIpAndConnectionsConcurrently()
    {
        using var barrier = new ConcurrencyBarrierHandler(
        [
            "POST /cache/dns/flush",
            "POST /cache/fakeip/flush",
            "DELETE /connections"
        ]);
        using var ctrl = CreateController("conc-flush", barrier, running: true);

        var resp = await ctrl.ControlServer.DispatchRequestAsync(
            new() { Id = "fl-conc", Method = "flush_runtime", Params = new() { Action = "all" } }, default);

        Assert.True(resp.Ok);
        Assert.True(barrier.BarrierMet);
        Assert.Equal("Flushed: dns, fakeip, connections(all)", resp.Data!.Mutation!.Summary);
    }

    [Fact]
    public async Task HandleGetStatusAsync_ExecutesStatusAndConnectionsConcurrently()
    {
        using var barrier = new ConcurrencyBarrierHandler(
        [
            "GET /proxies",
            "GET /fletch/connections/summary"
        ]);
        using var ctrl = CreateController("conc-status", barrier, running: true);

        var resp = await ctrl.ControlServer.DispatchRequestAsync(
            new() { Id = "st-conc", Method = "get_status" }, default);

        Assert.True(resp.Ok);
        Assert.True(barrier.BarrierMet);
        Assert.Equal(2, resp.Data!.Status!.ActiveConnections);
    }

    private sealed class BarrierControlPipeHost : IControlPipeHost
    {
        private readonly TaskCompletionSource _bothEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _entered;

        public bool BothEnteredConcurrently => _bothEntered.Task.IsCompletedSuccessfully;

        private async Task ArriveAsync(CancellationToken ct)
        {
            if (Interlocked.Increment(ref _entered) >= 2) _bothEntered.TrySetResult();
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(1500);
            await _bothEntered.Task.WaitAsync(timeoutCts.Token);
        }

        public CoreRuntimeStatus CaptureRuntimeStatusSnapshotSync() => new() { Running = true, Selected = "HK-01" };

        public async Task<CoreRuntimeStatus> GetRuntimeStatusAsync(bool queryAllGroups = false, CancellationToken ct = default)
        {
            await ArriveAsync(ct);
            return new() { Running = true, Selected = "HK-01", AutoNow = "HK-01", SmartNow = "HK-01" };
        }

        public async Task<List<ProxyNode>> GetDisplayNodesAsync(CancellationToken ct)
        {
            await ArriveAsync(ct);
            return [new ProxyNode { Name = "HK-01", Type = "trojan", Server = "127.0.0.1", Port = 443 }];
        }

        public string? GetActiveProfileName() => "TestProfile";
        public (int Reachable, int Total, bool Ready) GetAvailableNodesSummary(IReadOnlyList<ProxyNode> allNodes, bool running) => (1, allNodes.Count, true);
        public int? GetEffectiveNodeDelay(string? nodeName) => 42;
        public Dictionary<string, SmartNodeQuality>? PeekNodeQualities() => null;
        public Task<List<PolicyGroupViewItem>> GetPolicyGroupsAsync(CancellationToken ct) => Task.FromResult<List<PolicyGroupViewItem>>([]);
        public List<PolicyGroupViewItem> GetCachedPolicyGroups() => [];
        public Task<RouteInspectResult> ExplainRouteAsync(string rawTarget, string? network, string? processName, bool resolveDns, CancellationToken ct) => throw new NotImplementedException();
        public Task<SmartInspectResponse?> GetSmartInspectAsync(int limit, CancellationToken ct) => Task.FromResult<SmartInspectResponse?>(null);
        public Task<int> GetActiveRuleCountAsync(CancellationToken ct) => Task.FromResult(0);
        public Task SelectNodeAsync(string nodeOrGroupName, CancellationToken ct) => Task.CompletedTask;
        public Task SelectGroupOutboundAsync(string groupName, string outbound, CancellationToken ct) => Task.CompletedTask;
        public Task SetNodeOverrideAsync(string nodeName, CancellationToken ct) => Task.CompletedTask;
        public Task ClearNodeOverrideAsync(CancellationToken ct) => Task.CompletedTask;
        public Task SetClashModeAsync(string nextMode, CancellationToken ct) => Task.CompletedTask;
        public Task SetSystemProxyAsync(bool enable, CancellationToken ct) => Task.CompletedTask;
        public bool CanToggleTunWithoutElevation() => true;
        public Task<bool> SetTunModeAsync(bool enable, CancellationToken ct) => Task.FromResult(true);
        public Task<string> AddQuickLocalRuleAsync(string matchType, string rawValue, string target, CancellationToken ct) => Task.FromResult("id");
        public Task<LocalRuleRecord> SaveLocalRuleAsync(LocalRuleRecord record, CancellationToken ct) => Task.FromResult(record);
        public Task<bool> RemoveLocalRuleAsync(string id, CancellationToken ct) => Task.FromResult(true);
        public Task<int?> TestSingleNodeDelayAsync(string nodeName, int timeoutMs, CancellationToken ct) => Task.FromResult<int?>(42);
        public void LogAudit(string message) { }
        public void TrimIfDeepSleep(bool compact) { }
    }

    [Fact]
    public async Task HandleListNodesAsync_ExecutesRuntimeStatusAndDisplayNodesConcurrently()
    {
        using var handler = new RecordingClashHandler();
        using var ctrl = CreateController("conc-list-nodes", handler, running: true);
        var host = new BarrierControlPipeHost();
        var server = new ControlPipeServer(ctrl.Store, ctrl.Core, ctrl.Api, ctrl.Connections, ctrl.Toolbox, host);

        var resp = await server.DispatchRequestAsync(
            new() { Id = "ln-conc", Method = "list_nodes" }, default);

        Assert.True(resp.Ok);
        Assert.True(host.BothEnteredConcurrently);
        Assert.Single(resp.Data!.NodeList!.Nodes);
    }

    [Fact]
    public async Task PrewarmLiveViewCachesAsync_ExecutesDnsAndSmartInspectConcurrently()
    {
        using var barrier = new ConcurrencyBarrierHandler(
        [
            "GET /fletch/dns/records",
            $"GET /proxies/{Uri.EscapeDataString(AppConstants.SmartGroup)}/smart"
        ]);
        using var ctrl = CreateController("conc-prewarm", barrier, running: true);

        await ctrl.PrewarmLiveViewCachesAsync();

        Assert.True(barrier.BarrierMet);
        Assert.NotNull(ctrl.LastDnsSnapshot);
    }

    [Fact]
    public async Task VerifyRuntimeConfigAsync_ExecutesChecksConcurrentlyWithinSingleTimeoutBudget()
    {
        // 1. Concurrency barrier proves configs, proxies, and rules run in parallel
        using var barrier = new ConcurrencyBarrierHandler(
        [
            "GET /configs",
            "GET /proxies",
            "GET /rules"
        ]);
        using var api = new ClashApiClient();
        api.ReplaceHttpHandlerForTest(barrier, disposeHandler: false);

        var ok = await api.VerifyRuntimeConfigAsync("rule", ["HK-01", "JP-01"], expectedRuleCount: 2, timeoutMs: 2000);
        Assert.True(ok);
        Assert.True(barrier.BarrierMet);

        // 2. Single shared TimeoutCts bounds all 3 slow calls within one timeoutMs window
        using var slowHandler = new RecordingClashHandler(async (req, ct) =>
        {
            await Task.Delay(1500, ct);
            return RecordingClashHandler.DefaultResponse(req.Method, req.RequestUri?.AbsolutePath ?? "");
        });
        api.ReplaceHttpHandlerForTest(slowHandler, disposeHandler: false);

        var sw = Stopwatch.StartNew();
        var timedOutOk = await api.VerifyRuntimeConfigAsync("rule", ["HK-01"], expectedRuleCount: 2, timeoutMs: 150);
        sw.Stop();

        Assert.False(timedOutOk);
        Assert.True(sw.ElapsedMilliseconds < 1200, $"Expected single timeout window (<1200ms), got {sw.ElapsedMilliseconds}ms");

        // 3. Caller cancellation still propagates OperationCanceledException
        using var callerCts = new CancellationTokenSource(80);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => api.VerifyRuntimeConfigAsync("rule", ["HK-01"], expectedRuleCount: 2, timeoutMs: 2000, ct: callerCts.Token));
    }

    [Fact]
    public async Task RunNetworkDiagnosticsAsync_ExecutesVersionAndFletchInfoConcurrently()
    {
        using var barrier = new ConcurrencyBarrierHandler(
        [
            "GET /version",
            "GET /fletch/info"
        ]);
        using var ctrl = CreateController("conc-diag", barrier, running: true);

        var diag = await ctrl.Toolbox.RunNetworkDiagnosticsAsync(systemProxyEnabled: false);

        Assert.True(barrier.BarrierMet);
        Assert.Contains(diag.Checks, c => c.Id == "clashApi" && c.Status == "pass");
    }

    private static void StubExternalDiagnosticProbesFast(ToolboxService toolbox)
    {
        toolbox.ProbePortOverrideForTest = static (_, _) => Task.FromResult((true, 1L));
        toolbox.ProbeSystemDnsOverrideForTest = static (_, _) => Task.FromResult(new DnsProbeItem
        {
            Id = "system",
            Address = "System DNS",
            Via = "system",
            Status = "pass",
            Answers = ["142.250.72.14"],
            DurationMs = 1
        });
        toolbox.ProbeEgressIpOverrideForTest = static (proxyPort, _) =>
            Task.FromResult<(string?, long, string?)>((proxyPort > 0 ? "203.0.113.2" : "198.51.100.1", 1L, null));
    }

    [Fact]
    public async Task ExportDiagnosticBundleAsync_OverlapsHarvestSecretsAndDiagnostics_AndReusesFletchInfo()
    {
        var fletchInfoCalls = 0;
        var harvestOverlappedWithDiagnostics = false;
        using var fletchInfoArrived = new ManualResetEventSlim(false);
        var harvestEnteredTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        using var barrier = new ConcurrencyBarrierHandler(
            ["GET /version", "GET /fletch/info"],
            customResponder: async (req, ct) =>
            {
                var path = req.RequestUri?.AbsolutePath ?? "";
                if (path == "/fletch/info")
                {
                    Interlocked.Increment(ref fletchInfoCalls);
                    fletchInfoArrived.Set();
                    using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    timeoutCts.CancelAfter(3000);
                    await harvestEnteredTcs.Task.WaitAsync(timeoutCts.Token);
                }
                return RecordingClashHandler.DefaultResponse(req.Method, path);
            });

        using var ctrl = CreateController("conc-export-bundle", barrier, running: true);
        ctrl.Store.SaveSubscription(new HydratedSubscription
        {
            Id = "sub-secret",
            Name = "SecretProfile",
            Url = "https://sub.example.com/api/exportOverlapUrlSecret99",
            Format = "clash",
            Nodes =
            [
                new ProxyNode
                {
                    Name = "HK-01",
                    Type = "trojan",
                    Server = "127.0.0.1",
                    Port = 443,
                    Password = "exportOverlapPassword99"
                }
            ]
        }, makeActiveIfNone: true);
        ctrl.Core.AppendGuiLog("diag leak exportOverlapPassword99 exportOverlapUrlSecret99");
        ctrl.Core.GetCoreVersionOverrideForTest = static _ => Task.FromResult<string?>("0.9.5-concurrent");
        StubExternalDiagnosticProbesFast(ctrl.Toolbox);

        ctrl.Toolbox.BeforeHarvestSecretsHookForTest = () =>
        {
            harvestEnteredTcs.TrySetResult();
            harvestOverlappedWithDiagnostics = fletchInfoArrived.Wait(TimeSpan.FromSeconds(3));
        };

        var bundlePath = Path.Combine(_tempDir, "conc-export-bundle.json");
        var exportedPath = await ctrl.Toolbox.ExportDiagnosticBundleAsync(bundlePath, systemProxyOn: false);
        ctrl.Toolbox.BeforeHarvestSecretsHookForTest = null;

        Assert.Equal(bundlePath, exportedPath);
        Assert.True(barrier.BarrierMet);
        Assert.True(harvestOverlappedWithDiagnostics, "Expected HarvestSecrets and network diagnostics to overlap concurrently.");
        Assert.Equal(1, Volatile.Read(ref fletchInfoCalls));

        var rawJson = await File.ReadAllTextAsync(bundlePath);
        Assert.DoesNotContain("exportOverlapPassword99", rawJson);
        Assert.DoesNotContain("exportOverlapUrlSecret99", rawJson);

        using var doc = JsonDocument.Parse(rawJson);
        Assert.Equal(1, doc.RootElement.GetProperty("schemaVersion").GetInt32());
        var runtime = doc.RootElement.GetProperty("runtime");
        Assert.Equal("0.9.5-concurrent", runtime.GetProperty("coreVersion").GetString());
        Assert.True(runtime.GetProperty("running").GetBoolean());
        Assert.Equal("fgd-mmap", runtime.GetProperty("geodataBackend").GetString());
        Assert.Equal(120, runtime.GetProperty("fgdGeositeCategories").GetInt32());
        Assert.Equal(60, runtime.GetProperty("fgdGeoipCategories").GetInt32());
    }

    [Fact]
    public async Task ExportDiagnosticBundleAsync_WhenStoppedOrFletchInfoFails_OmitsOptionalFieldsAndReportsCoreVersion()
    {
        // 1. Fletch stopped: skips live API calls, omits optional Fletch info fields, reports coreVersion
        using var stoppedHandler = new RecordingClashHandler();
        using var stoppedCtrl = CreateController("export-stopped", stoppedHandler, running: false);
        stoppedCtrl.Core.GetCoreVersionOverrideForTest = static _ => Task.FromResult<string?>("0.9.5-stopped");
        StubExternalDiagnosticProbesFast(stoppedCtrl.Toolbox);

        var stoppedBundlePath = Path.Combine(_tempDir, "export-stopped-bundle.json");
        await stoppedCtrl.Toolbox.ExportDiagnosticBundleAsync(stoppedBundlePath, systemProxyOn: false);

        Assert.Equal(0, stoppedHandler.CountPath("/fletch/info"));
        Assert.Empty(stoppedHandler.Requests);
        using (var doc = JsonDocument.Parse(await File.ReadAllTextAsync(stoppedBundlePath)))
        {
            var runtime = doc.RootElement.GetProperty("runtime");
            Assert.Equal("0.9.5-stopped", runtime.GetProperty("coreVersion").GetString());
            Assert.False(runtime.GetProperty("running").GetBoolean());
            Assert.False(runtime.TryGetProperty("geodataBackend", out _));
            Assert.False(runtime.TryGetProperty("fgdGeositeCategories", out _));
            Assert.False(runtime.TryGetProperty("fgdGeoipCategories", out _));
        }

        // 2. Fletch running, GET /fletch/info fails: succeeds, sends GET /fletch/info once, omits optional fields, reports coreVersion
        using var failHandler = new RecordingClashHandler((req, _) =>
        {
            var path = req.RequestUri?.AbsolutePath ?? "";
            if (path == "/fletch/info")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError)
                {
                    Content = new StringContent("internal error", Encoding.UTF8, "text/plain")
                });
            }
            return Task.FromResult(RecordingClashHandler.DefaultResponse(req.Method, path));
        });
        using var failCtrl = CreateController("export-fletch-info-fail", failHandler, running: true);
        failCtrl.Core.GetCoreVersionOverrideForTest = static _ => Task.FromResult<string?>("0.9.5-fallback");
        StubExternalDiagnosticProbesFast(failCtrl.Toolbox);

        var failBundlePath = Path.Combine(_tempDir, "export-fail-bundle.json");
        await failCtrl.Toolbox.ExportDiagnosticBundleAsync(failBundlePath, systemProxyOn: false);

        Assert.Equal(1, failHandler.CountPath("/fletch/info"));
        using (var doc = JsonDocument.Parse(await File.ReadAllTextAsync(failBundlePath)))
        {
            var runtime = doc.RootElement.GetProperty("runtime");
            Assert.Equal("0.9.5-fallback", runtime.GetProperty("coreVersion").GetString());
            Assert.True(runtime.GetProperty("running").GetBoolean());
            Assert.False(runtime.TryGetProperty("geodataBackend", out _));
            Assert.False(runtime.TryGetProperty("fgdGeositeCategories", out _));
            Assert.False(runtime.TryGetProperty("fgdGeoipCategories", out _));
        }
    }

    [Fact]
    public async Task ExportDiagnosticBundleAsync_RespectsCancellationToken()
    {
        // 1. Pre-canceled token rejects immediately without issuing HTTP calls or writing file
        using var preCancelHandler = new RecordingClashHandler();
        using var preCancelCtrl = CreateController("export-precancel", preCancelHandler, running: true);
        StubExternalDiagnosticProbesFast(preCancelCtrl.Toolbox);
        using var alreadyCanceled = new CancellationTokenSource();
        alreadyCanceled.Cancel();

        var preCancelPath = Path.Combine(_tempDir, "export-precancel.json");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            preCancelCtrl.Toolbox.ExportDiagnosticBundleAsync(preCancelPath, systemProxyOn: false, alreadyCanceled.Token));
        Assert.Empty(preCancelHandler.Requests);
        Assert.False(File.Exists(preCancelPath));

        // 2. In-flight cancellation cancels concurrent diagnostics and core version lookup promptly
        var versionCanceled = 0;
        using var slowHandler = new RecordingClashHandler(async (req, ct) =>
        {
            await Task.Delay(5000, ct);
            return RecordingClashHandler.DefaultResponse(req.Method, req.RequestUri?.AbsolutePath ?? "");
        });
        using var inflightCtrl = CreateController("export-inflight-cancel", slowHandler, running: true);
        StubExternalDiagnosticProbesFast(inflightCtrl.Toolbox);
        inflightCtrl.Core.GetCoreVersionOverrideForTest = async ct =>
        {
            try
            {
                await Task.Delay(5000, ct);
                return "0.9.5";
            }
            catch (OperationCanceledException)
            {
                Interlocked.Increment(ref versionCanceled);
                throw;
            }
        };

        // Warm secret cache so cancellation must come from the concurrent tasks + post-WhenAll check
        _ = inflightCtrl.Toolbox.RedactForExport("warm");

        var inflightPath = Path.Combine(_tempDir, "export-inflight-cancel.json");
        using var cts = new CancellationTokenSource(80);
        var sw = Stopwatch.StartNew();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            inflightCtrl.Toolbox.ExportDiagnosticBundleAsync(inflightPath, systemProxyOn: false, cts.Token));
        sw.Stop();

        Assert.True(sw.ElapsedMilliseconds < 1500, $"Expected fast cancellation, got {sw.ElapsedMilliseconds}ms");
        Assert.Equal(1, Volatile.Read(ref versionCanceled));
        Assert.False(File.Exists(inflightPath));
    }

    private static HttpResponseMessage JsonResponse(string json) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json")
    };

    private static HttpResponseMessage GroupStatusResponse(
        HttpMethod method,
        string path,
        string proxyNow,
        string autoNow = "HK-01",
        string smartNow = "HK-01",
        string fallbackNow = "JP-01")
    {
        if (path == "/proxies")
        {
            return JsonResponse($$"""{"proxies":{"{{AppConstants.ProxyGroup}}":{"name":"{{AppConstants.ProxyGroup}}","type":"Selector","now":"{{proxyNow}}"},"{{AppConstants.AutoGroup}}":{"name":"{{AppConstants.AutoGroup}}","type":"URLTest","now":"{{autoNow}}"},"{{AppConstants.SmartGroup}}":{"name":"{{AppConstants.SmartGroup}}","type":"Smart","now":"{{smartNow}}"},"{{AppConstants.FallbackGroup}}":{"name":"{{AppConstants.FallbackGroup}}","type":"Fallback","now":"{{fallbackNow}}"},"HK-01":{"name":"HK-01","type":"Trojan"},"JP-01":{"name":"JP-01","type":"Trojan"} } }""");
        }

        if (path.StartsWith("/proxies/", StringComparison.Ordinal) && !path.EndsWith("/smart", StringComparison.Ordinal) && !path.EndsWith("/delay", StringComparison.Ordinal))
        {
            var group = Uri.UnescapeDataString(path["/proxies/".Length..]);
            var body = group switch
            {
                AppConstants.ProxyGroup => $$"""{"name":"{{AppConstants.ProxyGroup}}","type":"Selector","now":"{{proxyNow}}"}""",
                AppConstants.AutoGroup => $$"""{"name":"{{AppConstants.AutoGroup}}","type":"URLTest","now":"{{autoNow}}"}""",
                AppConstants.SmartGroup => $$"""{"name":"{{AppConstants.SmartGroup}}","type":"Smart","now":"{{smartNow}}"}""",
                AppConstants.FallbackGroup => $$"""{"name":"{{AppConstants.FallbackGroup}}","type":"Fallback","now":"{{fallbackNow}}"}""",
                _ => $$"""{"name":"{{group}}","type":"Trojan","now":"{{group}}"}"""
            };
            return JsonResponse(body);
        }

        return RecordingClashHandler.DefaultResponse(method, path);
    }

    [Theory]
    [InlineData(AppConstants.AutoGroup, "HK-01")]
    [InlineData(AppConstants.SmartGroup, "HK-01")]
    [InlineData(AppConstants.FallbackGroup, "JP-01")]
    public async Task GetRuntimeStatusAsync_NonFull_FetchesProxyAndPredictedStrategyGroupConcurrently(
        string strategyGroup,
        string expectedResolved)
    {
        using var warmupHandler = new RecordingClashHandler((req, _) =>
            Task.FromResult(GroupStatusResponse(req.Method, req.RequestUri?.AbsolutePath ?? "", proxyNow: strategyGroup)));
        using var ctrl = CreateController($"conc-rt-status-{expectedResolved}-{strategyGroup.Length}", warmupHandler, running: true);

        // Warm up full status and Fletch info cache so LastRuntimeStatus.Selected == strategyGroup
        var initial = await ctrl.GetRuntimeStatusAsync(queryAllGroups: true);
        Assert.True(initial.Running);
        Assert.Equal(strategyGroup, initial.Selected);

        var proxyPath = $"/proxies/{Uri.EscapeDataString(AppConstants.ProxyGroup)}";
        var strategyPath = $"/proxies/{Uri.EscapeDataString(strategyGroup)}";
        var requests = new ConcurrentQueue<string>();

        using var barrier = new ConcurrencyBarrierHandler(
            [$"GET {proxyPath}", $"GET {strategyPath}"],
            customResponder: (req, _) =>
            {
                var path = req.RequestUri?.AbsolutePath ?? "";
                requests.Enqueue($"{req.Method.Method} {path}");
                return Task.FromResult(GroupStatusResponse(req.Method, path, proxyNow: strategyGroup));
            });
        ctrl.Api.ReplaceHttpHandlerForTest(barrier, disposeHandler: false);

        var status = await ctrl.GetRuntimeStatusAsync(queryAllGroups: false);

        Assert.True(barrier.BarrierMet);
        Assert.True(status.Running);
        Assert.Equal(strategyGroup, status.Selected);
        Assert.Equal(expectedResolved, status.ResolvedNode);
        Assert.Equal(2, requests.Count);
        if (strategyGroup == AppConstants.AutoGroup) Assert.Equal(expectedResolved, status.AutoNow);
        else if (strategyGroup == AppConstants.SmartGroup) Assert.Equal(expectedResolved, status.SmartNow);
        else if (strategyGroup == AppConstants.FallbackGroup) Assert.Equal(expectedResolved, status.FallbackNow);
    }

    [Fact]
    public async Task GetRuntimeStatusAsync_NonFull_PredictionMissFallsBackToLiveStrategyGroup()
    {
        using var warmupHandler = new RecordingClashHandler((req, _) =>
            Task.FromResult(GroupStatusResponse(req.Method, req.RequestUri?.AbsolutePath ?? "", proxyNow: AppConstants.AutoGroup)));
        using var ctrl = CreateController("conc-rt-status-miss", warmupHandler, running: true);

        // Warm up with GAuto selected so next poll predicts GAuto
        var initial = await ctrl.GetRuntimeStatusAsync(queryAllGroups: true);
        Assert.Equal(AppConstants.AutoGroup, initial.Selected);
        Assert.Equal("HK-01", initial.AutoNow);

        var proxyPath = $"/proxies/{Uri.EscapeDataString(AppConstants.ProxyGroup)}";
        var autoPath = $"/proxies/{Uri.EscapeDataString(AppConstants.AutoGroup)}";
        var fallbackPath = $"/proxies/{Uri.EscapeDataString(AppConstants.FallbackGroup)}";
        var requests = new ConcurrentQueue<string>();

        // Live GProxy switched to GFallback while prediction is still GAuto
        using var barrier = new ConcurrencyBarrierHandler(
            [$"GET {proxyPath}", $"GET {autoPath}"],
            customResponder: (req, _) =>
            {
                var path = req.RequestUri?.AbsolutePath ?? "";
                requests.Enqueue($"{req.Method.Method} {path}");
                return Task.FromResult(GroupStatusResponse(
                    req.Method,
                    path,
                    proxyNow: AppConstants.FallbackGroup,
                    autoNow: "HK-01",
                    fallbackNow: "JP-01"));
            });
        ctrl.Api.ReplaceHttpHandlerForTest(barrier, disposeHandler: false);

        var status = await ctrl.GetRuntimeStatusAsync(queryAllGroups: false);

        Assert.True(barrier.BarrierMet);
        Assert.Equal(AppConstants.FallbackGroup, status.Selected);
        Assert.Equal("JP-01", status.ResolvedNode);
        Assert.Equal("JP-01", status.FallbackNow);
        Assert.Equal("HK-01", status.AutoNow);
        Assert.Equal(3, requests.Count);
        Assert.Contains($"GET {fallbackPath}", requests);
    }

    [Fact]
    public async Task GetRuntimeStatusAsync_NonFull_DirectNodeSendsSingleRequestAndFallsBackOnStrategySwitch()
    {
        var liveProxyNow = "HK-01";
        using var handler = new RecordingClashHandler((req, _) =>
            Task.FromResult(GroupStatusResponse(req.Method, req.RequestUri?.AbsolutePath ?? "", proxyNow: liveProxyNow)));
        using var ctrl = CreateController("conc-rt-status-direct", handler, running: true);

        // Warm up with direct node HK-01 selected
        var initial = await ctrl.GetRuntimeStatusAsync(queryAllGroups: true);
        Assert.Equal("HK-01", initial.Selected);
        Assert.Equal("HK-01", initial.ResolvedNode);

        // Steady-state direct node poll must send only GET /proxies/{GProxy}
        handler.Clear();
        var directStatus = await ctrl.GetRuntimeStatusAsync(queryAllGroups: false);
        var proxyPath = $"/proxies/{Uri.EscapeDataString(AppConstants.ProxyGroup)}";
        Assert.Equal("HK-01", directStatus.Selected);
        Assert.Equal("HK-01", directStatus.ResolvedNode);
        Assert.Equal([$"GET {proxyPath}"], handler.Requests);

        // Switching from direct node to GAuto queries GProxy first, then fetches GAuto
        liveProxyNow = AppConstants.AutoGroup;
        handler.Clear();
        var switchedStatus = await ctrl.GetRuntimeStatusAsync(queryAllGroups: false);
        var autoPath = $"/proxies/{Uri.EscapeDataString(AppConstants.AutoGroup)}";
        Assert.Equal(AppConstants.AutoGroup, switchedStatus.Selected);
        Assert.Equal("HK-01", switchedStatus.ResolvedNode);
        Assert.Equal("HK-01", switchedStatus.AutoNow);
        Assert.Equal([$"GET {proxyPath}", $"GET {autoPath}"], handler.Requests);
    }

    [Fact]
    public async Task RunNetworkDiagnosticsWithTelemetryAsync_ExecutesDiagnosticsSmartAndHaloConcurrently()
    {
        var smartPath = $"/proxies/{Uri.EscapeDataString(AppConstants.SmartGroup)}/smart";
        using var barrier = new ConcurrencyBarrierHandler(
        [
            "GET /version",
            "GET /fletch/info",
            $"GET {smartPath}",
            "GET /halo/health",
            "GET /halo/stats",
            "GET /halo/performance"
        ]);
        using var ctrl = CreateController("conc-diag-telemetry", barrier, running: true, includeHaloNode: true);

        var (diag, smart, haloHealth, haloStats, haloPerf) = await ctrl.RunNetworkDiagnosticsWithTelemetryAsync(
            new CoreRuntimeStatus { Running = true, SystemProxyOn = false });

        Assert.True(barrier.BarrierMet);
        Assert.Contains(diag.Checks, c => c.Id == "clashApi" && c.Status == "pass");
        Assert.NotNull(smart);
        Assert.Equal("balanced", smart!.Mode);
        Assert.NotNull(haloHealth);
        Assert.Equal("ok", haloHealth!.Status);
        Assert.Equal(3, haloHealth.ActiveQuicStreams);
        Assert.NotNull(haloStats);
        Assert.Equal(7, haloStats!.Streams?.RawSpliceSwitches);
        Assert.NotNull(haloPerf);
        Assert.Equal(5, haloPerf!.QuicZeroRttAccepted);
    }

    [Theory]
    [InlineData("smart")]
    [InlineData("halo-health")]
    [InlineData("halo-stats")]
    [InlineData("halo-perf")]
    public async Task RunNetworkDiagnosticsWithTelemetryAsync_IsolatesIndividualTelemetryFailures(string failingEndpoint)
    {
        var smartPath = $"/proxies/{Uri.EscapeDataString(AppConstants.SmartGroup)}/smart";
        using var handler = new RecordingClashHandler((req, _) =>
        {
            var path = req.RequestUri?.AbsolutePath ?? "";
            if ((failingEndpoint == "smart" && path == smartPath)
                || (failingEndpoint == "halo-health" && path == "/halo/health")
                || (failingEndpoint == "halo-stats" && path == "/halo/stats")
                || (failingEndpoint == "halo-perf" && path == "/halo/performance"))
            {
                throw new HttpRequestException($"Simulated failure for {failingEndpoint}");
            }

            return Task.FromResult(RecordingClashHandler.DefaultResponse(req.Method, path));
        });
        using var ctrl = CreateController($"diag-isolate-{failingEndpoint}", handler, running: true, includeHaloNode: true);
        ctrl.RunNetworkDiagnosticsOverrideForTest = (_, _) => Task.FromResult(new NetworkDiagResult { PassCount = 4 });

        var (diag, smart, haloHealth, haloStats, haloPerf) = await ctrl.RunNetworkDiagnosticsWithTelemetryAsync(
            new CoreRuntimeStatus { Running = true, SystemProxyOn = false });

        Assert.Equal(4, diag.PassCount);
        if (failingEndpoint == "smart") Assert.Null(smart); else Assert.NotNull(smart);
        if (failingEndpoint == "halo-health") Assert.Null(haloHealth); else Assert.NotNull(haloHealth);
        if (failingEndpoint == "halo-stats") Assert.Null(haloStats); else Assert.NotNull(haloStats);
        if (failingEndpoint == "halo-perf") Assert.Null(haloPerf); else Assert.NotNull(haloPerf);
    }

    [Fact]
    public async Task RunNetworkDiagnosticsWithTelemetryAsync_PropagatesPrimaryDiagnosticsFailureAfterDrainingTelemetry()
    {
        var telemetryCompleted = 0;
        using var handler = new RecordingClashHandler(async (req, ct) =>
        {
            await Task.Delay(120, ct);
            Interlocked.Increment(ref telemetryCompleted);
            return RecordingClashHandler.DefaultResponse(req.Method, req.RequestUri?.AbsolutePath ?? "");
        });
        using var ctrl = CreateController("diag-primary-fail", handler, running: true, includeHaloNode: true);
        ctrl.RunNetworkDiagnosticsOverrideForTest = async (_, ct) =>
        {
            await Task.Delay(20, ct);
            throw new InvalidOperationException("primary diagnostics failed");
        };

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ctrl.RunNetworkDiagnosticsWithTelemetryAsync(new CoreRuntimeStatus { Running = true, SystemProxyOn = false }));

        Assert.Equal("primary diagnostics failed", ex.Message);
        Assert.Equal(4, Volatile.Read(ref telemetryCompleted));
    }

    [Fact]
    public async Task RunNetworkDiagnosticsWithTelemetryAsync_SkipsTelemetryWhenStoppedAndSkipsHaloWithoutHaloNode()
    {
        using var stoppedHandler = new RecordingClashHandler();
        using var stoppedCtrl = CreateController("diag-stopped", stoppedHandler, running: false, includeHaloNode: true);
        stoppedCtrl.RunNetworkDiagnosticsOverrideForTest = (_, _) => Task.FromResult(new NetworkDiagResult { SkipCount = 3 });

        var (stoppedDiag, stoppedSmart, stoppedHealth, stoppedStats, stoppedPerf) =
            await stoppedCtrl.RunNetworkDiagnosticsWithTelemetryAsync(new CoreRuntimeStatus { Running = false, SystemProxyOn = false });

        Assert.Equal(3, stoppedDiag.SkipCount);
        Assert.Null(stoppedSmart);
        Assert.Null(stoppedHealth);
        Assert.Null(stoppedStats);
        Assert.Null(stoppedPerf);
        Assert.Empty(stoppedHandler.Requests);

        using var noHaloHandler = new RecordingClashHandler();
        using var noHaloCtrl = CreateController("diag-no-halo", noHaloHandler, running: true, includeHaloNode: false);
        noHaloCtrl.RunNetworkDiagnosticsOverrideForTest = (_, _) => Task.FromResult(new NetworkDiagResult { PassCount = 2 });

        var (noHaloDiag, noHaloSmart, noHaloHealth, noHaloStats, noHaloPerf) =
            await noHaloCtrl.RunNetworkDiagnosticsWithTelemetryAsync(new CoreRuntimeStatus { Running = true, SystemProxyOn = false });

        Assert.Equal(2, noHaloDiag.PassCount);
        Assert.NotNull(noHaloSmart);
        Assert.Null(noHaloHealth);
        Assert.Null(noHaloStats);
        Assert.Null(noHaloPerf);
        Assert.Equal(0, noHaloHandler.CountPath("/halo/health"));
        Assert.Equal(0, noHaloHandler.CountPath("/halo/stats"));
        Assert.Equal(0, noHaloHandler.CountPath("/halo/performance"));
    }

    [Fact]
    public async Task RunNetworkDiagnosticsWithTelemetryAsync_RespectsCancellationToken()
    {
        using var preCanceledHandler = new RecordingClashHandler();
        using var preCanceledCtrl = CreateController("diag-precancel", preCanceledHandler, running: true, includeHaloNode: true);
        using var alreadyCanceled = new CancellationTokenSource();
        alreadyCanceled.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            preCanceledCtrl.RunNetworkDiagnosticsWithTelemetryAsync(
                new CoreRuntimeStatus { Running = true, SystemProxyOn = false }, alreadyCanceled.Token));
        Assert.Empty(preCanceledHandler.Requests);

        var canceledCount = 0;
        using var inflightHandler = new RecordingClashHandler(async (req, ct) =>
        {
            try
            {
                await Task.Delay(5000, ct);
                return RecordingClashHandler.DefaultResponse(req.Method, req.RequestUri?.AbsolutePath ?? "");
            }
            catch (OperationCanceledException)
            {
                Interlocked.Increment(ref canceledCount);
                throw;
            }
        });
        using var inflightCtrl = CreateController("diag-inflight-cancel", inflightHandler, running: true, includeHaloNode: true);
        inflightCtrl.RunNetworkDiagnosticsOverrideForTest = async (_, ct) =>
        {
            await Task.Delay(5000, ct);
            return new NetworkDiagResult();
        };
        using var cts = new CancellationTokenSource(80);

        var sw = Stopwatch.StartNew();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            inflightCtrl.RunNetworkDiagnosticsWithTelemetryAsync(
                new CoreRuntimeStatus { Running = true, SystemProxyOn = false }, cts.Token));
        sw.Stop();

        Assert.True(sw.ElapsedMilliseconds < 1500, $"Expected fast cancellation, got {sw.ElapsedMilliseconds}ms");
        Assert.Equal(4, Volatile.Read(ref canceledCount));
    }

    [Fact]
    public async Task RunNetworkDiagnosticsWithTelemetryAsync_Simulated500MsPerEndpoint_CompletesInParallelBudget()
    {
        const int simulatedDelayMs = 500;
        using var handler = new RecordingClashHandler(async (req, ct) =>
        {
            await Task.Delay(simulatedDelayMs, ct);
            return RecordingClashHandler.DefaultResponse(req.Method, req.RequestUri?.AbsolutePath ?? "");
        });
        using var ctrl = CreateController("diag-500ms-bench", handler, running: true, includeHaloNode: true);
        ctrl.RunNetworkDiagnosticsOverrideForTest = async (_, ct) =>
        {
            await Task.Delay(simulatedDelayMs, ct);
            return new NetworkDiagResult { PassCount = 5 };
        };

        var sw = Stopwatch.StartNew();
        var (diag, smart, haloHealth, haloStats, haloPerf) = await ctrl.RunNetworkDiagnosticsWithTelemetryAsync(
            new CoreRuntimeStatus { Running = true, SystemProxyOn = false });
        sw.Stop();

        Assert.Equal(5, diag.PassCount);
        Assert.NotNull(smart);
        Assert.NotNull(haloHealth);
        Assert.NotNull(haloStats);
        Assert.NotNull(haloPerf);
        // Sequential execution of 5 x 500ms endpoints takes ~2500ms; parallel execution should complete in ~500ms.
        Assert.True(sw.ElapsedMilliseconds < 1500,
            $"Expected parallel execution (~{simulatedDelayMs}ms, <1500ms vs ~2500ms sequential), got {sw.ElapsedMilliseconds}ms");
    }

    [Fact]
    public async Task DashboardLiveRefresh_OverlapsDisplayNodesWithTelemetryRequests()
    {
        var smartPath = $"/proxies/{Uri.EscapeDataString(AppConstants.SmartGroup)}/smart";
        using var barrier = new ConcurrencyBarrierHandler(
        [
            "GET /fletch/connections/summary",
            $"GET {smartPath}",
            "GET /halo/health",
            "GET /halo/performance",
            "GET /providers/proxies"
        ]);
        using var ctrl = CreateController("dash-overlap-barrier", barrier, running: true, includeHaloNode: true, includeProvider: true);

        static async Task<T?> SafeGet<T>(Func<Task<T>> fn) where T : class?
        {
            try { return await fn(); } catch { return null; }
        }

        var hasHalo = ctrl.GetCachedDisplayNodes().Any(static n => string.Equals(n.Type, "halo", StringComparison.OrdinalIgnoreCase));
        Assert.True(hasHalo);

        var connTask = SafeGet(() => ctrl.Connections.GetSummaryAsync());
        var smartTask = SafeGet(() => ctrl.GetSmartInspectAsync(16));
        var healthTask = SafeGet(() => ctrl.GetHaloHealthAsync());
        var perfTask = SafeGet(() => ctrl.GetHaloPerformanceAsync());
        var nodesTask = ctrl.GetAllDisplayNodesAsync();
        await Task.WhenAll(connTask, smartTask, healthTask, perfTask, nodesTask);

        var connSnap = await connTask;
        var smartSnap = await smartTask;
        var healthSnap = await healthTask;
        var perfSnap = await perfTask;
        var allNodes = await nodesTask;

        Assert.True(barrier.BarrierMet);
        Assert.NotNull(connSnap);
        Assert.Equal(2, connSnap!.TotalConnections);
        Assert.NotNull(smartSnap);
        Assert.NotNull(healthSnap);
        Assert.NotNull(perfSnap);
        Assert.Contains(allNodes, n => n.Name == "PROV-SG-01");
    }

    [Fact]
    public async Task DashboardLiveRefresh_Simulated150MsPerEndpoint_OverlapsNodesWithTelemetry()
    {
        const int simulatedDelayMs = 150;
        var smartPath = $"/proxies/{Uri.EscapeDataString(AppConstants.SmartGroup)}/smart";
        HashSet<string> delayedPaths = new(StringComparer.Ordinal)
        {
            "/fletch/connections/summary",
            smartPath,
            "/halo/health",
            "/halo/performance",
            "/providers/proxies"
        };

        using var handler = new RecordingClashHandler(async (req, ct) =>
        {
            var path = req.RequestUri?.AbsolutePath ?? "";
            if (delayedPaths.Contains(path))
                await Task.Delay(simulatedDelayMs, ct);
            return RecordingClashHandler.DefaultResponse(req.Method, path);
        });
        using var ctrl = CreateController("dash-overlap-bench", handler, running: true, includeHaloNode: true, includeProvider: true);

        static async Task<T?> SafeGet<T>(Func<Task<T>> fn) where T : class?
        {
            try { return await fn(); } catch { return null; }
        }

        // Baseline: sequential (telemetry WhenAll followed by GetAllDisplayNodesAsync)
        var seqSw = Stopwatch.StartNew();
        var seqConn = SafeGet(() => ctrl.Connections.GetSummaryAsync());
        var seqSmart = SafeGet(() => ctrl.GetSmartInspectAsync(16));
        var seqHealth = SafeGet(() => ctrl.GetHaloHealthAsync());
        var seqPerf = SafeGet(() => ctrl.GetHaloPerformanceAsync());
        await Task.WhenAll(seqConn, seqSmart, seqHealth, seqPerf);
        var seqNodes = await ctrl.GetAllDisplayNodesAsync();
        seqSw.Stop();

        // Clear cached telemetry/node state between runs so both phases hit the simulated API
        ctrl.ClearLiveViewCaches();

        // Post-fix: overlapped (all five tasks in a single Task.WhenAll)
        var concSw = Stopwatch.StartNew();
        var concConn = SafeGet(() => ctrl.Connections.GetSummaryAsync());
        var concSmart = SafeGet(() => ctrl.GetSmartInspectAsync(16));
        var concHealth = SafeGet(() => ctrl.GetHaloHealthAsync());
        var concPerf = SafeGet(() => ctrl.GetHaloPerformanceAsync());
        var concNodesTask = ctrl.GetAllDisplayNodesAsync();
        await Task.WhenAll(concConn, concSmart, concHealth, concPerf, concNodesTask);
        var concNodes = await concNodesTask;
        concSw.Stop();

        Assert.Equal(seqNodes.Count, concNodes.Count);
        Assert.Contains(concNodes, n => n.Name == "PROV-SG-01");
        Assert.NotNull(await concConn);
        Assert.NotNull(await concSmart);
        Assert.NotNull(await concHealth);
        Assert.NotNull(await concPerf);

        // Sequential takes ~300ms (2 phases x 150ms); overlapped should complete near single-request latency (~150ms).
        Assert.True(seqSw.ElapsedMilliseconds >= simulatedDelayMs * 2 - 30,
            $"Expected sequential baseline >= {simulatedDelayMs * 2 - 30}ms, got {seqSw.ElapsedMilliseconds}ms");
        Assert.True(concSw.ElapsedMilliseconds < seqSw.ElapsedMilliseconds - 60,
            $"Expected overlapped execution (~{simulatedDelayMs}ms) to beat sequential ({seqSw.ElapsedMilliseconds}ms) by >60ms, got {concSw.ElapsedMilliseconds}ms");
    }

    [Fact]
    public async Task HandleTrafficContextAsync_QueryTrafficContext_ExecutesConnectionsAndDnsConcurrently()
    {
        const string connectionsJson = """
            {
              "uploadTotal": 1024,
              "downloadTotal": 2048,
              "connections": [
                {
                  "id": "conn-1",
                  "upload": 128,
                  "download": 256,
                  "chains": ["HK-01", "🚀 Proxy"],
                  "rule": "DOMAIN-SUFFIX",
                  "rulePayload": "github.com",
                  "metadata": {
                    "network": "tcp",
                    "host": "api.github.com",
                    "destinationIP": "140.82.121.6",
                    "destinationPort": "443",
                    "process": "git.exe"
                  }
                },
                {
                  "id": "conn-2",
                  "upload": 64,
                  "download": 128,
                  "chains": ["DIRECT"],
                  "rule": "MATCH",
                  "rulePayload": "",
                  "metadata": {
                    "network": "udp",
                    "host": "example.org",
                    "destinationIP": "93.184.216.34",
                    "destinationPort": "443",
                    "process": "browser.exe"
                  }
                }
              ]
            }
            """;
        const string dnsJson = """
            {
              "records": [
                {
                  "id": 1,
                  "time": "2026-11-30T16:00:00.000Z",
                  "domain": "older.github.com",
                  "qtype": "A",
                  "source": "fakeip",
                  "answers": ["198.18.0.1"],
                  "upstream": "fake-ip",
                  "latencyMs": 1,
                  "cached": false
                },
                {
                  "id": 2,
                  "time": "2026-11-30T16:00:01.000Z",
                  "domain": "newer.github.com",
                  "qtype": "A",
                  "source": "fakeip",
                  "answers": ["198.18.0.2"],
                  "upstream": "fake-ip",
                  "latencyMs": 2,
                  "cached": true
                },
                {
                  "id": 3,
                  "time": "2026-11-30T16:00:02.000Z",
                  "domain": "unrelated.example",
                  "qtype": "AAAA",
                  "source": "dns",
                  "answers": ["2001:db8::1"],
                  "upstream": "1.1.1.1",
                  "latencyMs": 15,
                  "cached": false
                }
              ]
            }
            """;

        using var barrier = new ConcurrencyBarrierHandler(
            ["GET /connections", "GET /fletch/dns/records"],
            customResponder: (req, _) =>
            {
                var path = req.RequestUri?.AbsolutePath ?? "";
                var body = path switch
                {
                    "/connections" => connectionsJson,
                    "/fletch/dns/records" => dnsJson,
                    _ => "{}"
                };
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(body, Encoding.UTF8, "application/json")
                });
            });
        using var ctrl = CreateController("conc-traffic-ctx", barrier, running: true);
        ctrl.Core.AppendGuiLog("first github log line");
        ctrl.Core.AppendGuiLog("second github log line");

        var resp = await ctrl.ControlServer.DispatchRequestAsync(
            new() { Id = "tc-conc", Method = "query_traffic_context", Params = new() { Query = "github", Limit = 10 } }, default);

        Assert.True(resp.Ok);
        Assert.True(barrier.BarrierMet);
        var tc = Assert.IsType<ControlTrafficContextDto>(resp.Data?.TrafficContext);
        Assert.Equal(2, tc.ActiveConnections);
        Assert.Equal(1024, tc.UploadTotal);
        Assert.Equal(2048, tc.DownloadTotal);
        var conn = Assert.Single(tc.Connections);
        Assert.Equal("conn-1", conn.Id);
        Assert.Equal("DOMAIN-SUFFIX · github.com:github.com", conn.Rule);
        Assert.Equal("HK-01", conn.Outbound);
        Assert.Equal(2, tc.DnsRecords.Count);
        Assert.Equal("newer.github.com", tc.DnsRecords[0].Domain);
        Assert.Equal("older.github.com", tc.DnsRecords[1].Domain);
        Assert.Equal(2, tc.Logs.Count);
        Assert.Contains("second github log line", tc.Logs[0].Message);
        Assert.Contains("first github log line", tc.Logs[1].Message);
    }

    [Fact]
    public async Task HandleTrafficContextAsync_SingleSectionRpcs_EmitOnlyRequiredEndpointCalls_AndIsolateFailures()
    {
        var failConnections = false;
        var failDns = false;
        using var handler = new RecordingClashHandler((req, _) =>
        {
            var path = req.RequestUri?.AbsolutePath ?? "";
            if (path == "/connections" && failConnections)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));
            if (path == "/fletch/dns/records" && failDns)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));
            if (path == "/connections")
            {
                const string json = """{"uploadTotal":50,"downloadTotal":75,"connections":[{"id":"c-1","upload":10,"download":20,"chains":["HK-01"],"rule":"MATCH","rulePayload":"","metadata":{"network":"tcp","host":"a.test","destinationIP":"1.1.1.1","destinationPort":"443","process":"app.exe"}}]}""";
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(json, Encoding.UTF8, "application/json")
                });
            }
            if (path == "/fletch/dns/records")
            {
                const string json = """{"records":[{"id":1,"time":"2026-11-30T16:00:00.000Z","domain":"a.test","qtype":"A","source":"fakeip","answers":["198.18.0.1"],"upstream":"fake-ip","latencyMs":1,"cached":false}]}""";
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(json, Encoding.UTF8, "application/json")
                });
            }
            return Task.FromResult(RecordingClashHandler.DefaultResponse(req.Method, path));
        });
        using var ctrl = CreateController("traffic-ctx-sections", handler, running: true);
        ctrl.Core.AppendGuiLog("single-section log entry");

        // 1. list_connections emits only GET /connections
        handler.Clear();
        var connResp = await ctrl.ControlServer.DispatchRequestAsync(
            new() { Id = "lc-1", Method = "list_connections", Params = new() { Limit = 5 } }, default);
        Assert.True(connResp.Ok);
        Assert.Equal(1, handler.CountPath("/connections"));
        Assert.Equal(0, handler.CountPath("/fletch/dns/records"));
        Assert.Single(connResp.Data!.TrafficContext!.Connections);
        Assert.Empty(connResp.Data.TrafficContext.DnsRecords);
        Assert.Empty(connResp.Data.TrafficContext.Logs);

        // 2. list_dns_records emits only GET /fletch/dns/records
        handler.Clear();
        var dnsResp = await ctrl.ControlServer.DispatchRequestAsync(
            new() { Id = "ld-1", Method = "list_dns_records", Params = new() { Limit = 5 } }, default);
        Assert.True(dnsResp.Ok);
        Assert.Equal(0, handler.CountPath("/connections"));
        Assert.Equal(1, handler.CountPath("/fletch/dns/records"));
        Assert.Empty(dnsResp.Data!.TrafficContext!.Connections);
        Assert.Single(dnsResp.Data.TrafficContext.DnsRecords);
        Assert.Empty(dnsResp.Data.TrafficContext.Logs);

        // 3. list_logs emits zero HTTP calls
        handler.Clear();
        var logResp = await ctrl.ControlServer.DispatchRequestAsync(
            new() { Id = "ll-1", Method = "list_logs", Params = new() { Limit = 5 } }, default);
        Assert.True(logResp.Ok);
        Assert.Empty(handler.Requests);
        Assert.Empty(logResp.Data!.TrafficContext!.Connections);
        Assert.Empty(logResp.Data.TrafficContext.DnsRecords);
        Assert.Single(logResp.Data.TrafficContext.Logs);

        // 4. Failing /connections does not block /fletch/dns/records or logs
        ctrl.Connections.Invalidate();
        failConnections = true;
        failDns = false;
        handler.Clear();
        var partialDnsResp = await ctrl.ControlServer.DispatchRequestAsync(
            new() { Id = "pf-1", Method = "query_traffic_context", Params = new() { Limit = 5 } }, default);
        Assert.True(partialDnsResp.Ok);
        Assert.Empty(partialDnsResp.Data!.TrafficContext!.Connections);
        Assert.Single(partialDnsResp.Data.TrafficContext.DnsRecords);
        Assert.Single(partialDnsResp.Data.TrafficContext.Logs);

        // 5. Failing /fletch/dns/records does not block /connections or logs
        ctrl.Connections.Invalidate();
        failConnections = false;
        failDns = true;
        handler.Clear();
        var partialConnResp = await ctrl.ControlServer.DispatchRequestAsync(
            new() { Id = "pf-2", Method = "query_traffic_context", Params = new() { Limit = 5 } }, default);
        Assert.True(partialConnResp.Ok);
        Assert.Single(partialConnResp.Data!.TrafficContext!.Connections);
        Assert.Empty(partialConnResp.Data.TrafficContext.DnsRecords);
        Assert.Single(partialConnResp.Data.TrafficContext.Logs);
    }

    [Fact]
    public async Task HandleTrafficContextAsync_Simulated150MsPerEndpoint_OverlapsConnectionsAndDnsLatency()
    {
        const int simulatedDelayMs = 150;
        using var handler = new RecordingClashHandler(async (req, ct) =>
        {
            var path = req.RequestUri?.AbsolutePath ?? "";
            if (path is "/connections" or "/fletch/dns/records")
                await Task.Delay(simulatedDelayMs, ct);
            return RecordingClashHandler.DefaultResponse(req.Method, path);
        });
        using var ctrl = CreateController("traffic-ctx-latency", handler, running: true);

        // Warm up JIT/connection pipeline once with cache invalidation afterward
        _ = await ctrl.ControlServer.DispatchRequestAsync(
            new() { Id = "tc-warm", Method = "query_traffic_context", Params = new() { Limit = 5 } }, default);
        ctrl.Connections.Invalidate();
        handler.Clear();

        var sw = Stopwatch.StartNew();
        var resp = await ctrl.ControlServer.DispatchRequestAsync(
            new() { Id = "tc-lat", Method = "query_traffic_context", Params = new() { Limit = 5 } }, default);
        sw.Stop();

        Assert.True(resp.Ok);
        Assert.Equal(1, handler.CountPath("/connections"));
        Assert.Equal(1, handler.CountPath("/fletch/dns/records"));
        // Sequential execution of 2 x 150ms endpoints takes ~300ms; parallel execution should complete near ~150ms.
        Assert.True(sw.ElapsedMilliseconds < simulatedDelayMs * 2 - 40,
            $"Expected parallel execution (~{simulatedDelayMs}ms, <{simulatedDelayMs * 2 - 40}ms vs ~{simulatedDelayMs * 2}ms sequential), got {sw.ElapsedMilliseconds}ms");
    }

    [Fact]
    public async Task InspectRouteAsync_Fallback_ExecutesDnsConfigsRulesAndProxiesConcurrently_AndFastPathStaysSingleCall()
    {
        // Part 1: Kernel dry-run fast path makes only POST /fletch/route/explain and never fires fallback endpoints
        using var fastHandler = new RecordingClashHandler((req, _) =>
        {
            var path = req.RequestUri?.AbsolutePath ?? "";
            if (path == "/fletch/route/explain")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        """{"matched_rule":"DOMAIN,fast.test,HK-01","rule_type":"DOMAIN","payload":"fast.test","chain":["🚀 Proxy","HK-01"],"final_outbound":"HK-01","resolved_ips":["1.2.3.4"],"confidence":"exact"}""",
                        Encoding.UTF8, "application/json")
                });
            }
            return Task.FromResult(RecordingClashHandler.DefaultResponse(req.Method, path));
        });
        using var fastCtrl = CreateController("route-fast-path", fastHandler, running: true);
        var dnsCalledOnFastPath = 0;
        fastCtrl.Toolbox.ResolveHostAddressesOverrideForTest = (_, _) =>
        {
            Interlocked.Increment(ref dnsCalledOnFastPath);
            return Task.FromResult(new[] { IPAddress.Parse("1.2.3.4") });
        };

        var fastRes = await fastCtrl.Toolbox.InspectRouteAsync("fast.test:443");
        Assert.Equal("fletch-kernel", fastRes.Source);
        Assert.Equal("HK-01", fastRes.FinalOutbound);
        Assert.Equal(["POST /fletch/route/explain"], fastHandler.Requests);
        Assert.Equal(0, Volatile.Read(ref dnsCalledOnFastPath));

        // Part 2: Fallback path overlaps DNS lookup, GET /configs, GET /rules, and GET /proxies concurrently
        var arrived = new HashSet<string>(StringComparer.Ordinal);
        var gate = new Lock();
        var allArrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        const int requiredParties = 4;

        async Task ArriveAndWaitAsync(string party, CancellationToken ct)
        {
            lock (gate)
            {
                arrived.Add(party);
                if (arrived.Count >= requiredParties) allArrived.TrySetResult();
            }
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(1500);
            await allArrived.Task.WaitAsync(timeoutCts.Token);
        }

        using var fallbackHandler = new RecordingClashHandler(async (req, ct) =>
        {
            var path = req.RequestUri?.AbsolutePath ?? "";
            if (path == "/fletch/route/explain")
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            if (path is "/configs" or "/rules" or "/proxies")
                await ArriveAndWaitAsync($"{req.Method.Method} {path}", ct);
            if (path == "/rules")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        """{"rules":[{"type":"IP-CIDR","payload":"93.184.216.0/24","proxy":"🚀 Proxy"},{"type":"MATCH","payload":"","proxy":"DIRECT"}]}""",
                        Encoding.UTF8, "application/json")
                };
            }
            return RecordingClashHandler.DefaultResponse(req.Method, path);
        });
        using var fallbackCtrl = CreateController("route-fallback-barrier", fallbackHandler, running: true);
        fallbackCtrl.Toolbox.ResolveHostAddressesOverrideForTest = async (_, ct) =>
        {
            await ArriveAndWaitAsync("DNS", ct);
            return [IPAddress.Parse("93.184.216.34")];
        };

        var res = await fallbackCtrl.Toolbox.InspectRouteAsync("example.org:443");

        Assert.True(allArrived.Task.IsCompletedSuccessfully);
        Assert.Equal("live", res.Source);
        Assert.Equal("IP-CIDR", res.MatchedType);
        Assert.Equal("93.184.216.0/24", res.MatchedPayload);
        Assert.Equal(["93.184.216.34"], res.Addresses);
        Assert.Equal(["🚀 Proxy", "♻️ Auto", "HK-01"], res.Chain);
        Assert.Equal("HK-01", res.FinalOutbound);
        Assert.Equal("exact", res.Confidence);
        Assert.Null(res.DnsError);
        Assert.False(res.FakeIpFiltered);
    }

    [Fact]
    public async Task ExplainRouteWithSmartAsync_ColdCache_OverlapsInspectRouteAndSmartInspectConcurrently()
    {
        var smartPath = $"/proxies/{Uri.EscapeDataString(AppConstants.SmartGroup)}/smart";
        using var barrier = new ConcurrencyBarrierHandler(
            ["POST /fletch/route/explain", $"GET {smartPath}"],
            customResponder: (req, _) =>
            {
                var path = req.RequestUri?.AbsolutePath ?? "";
                if (path == "/fletch/route/explain")
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(
                            """{"matched_rule":"DOMAIN,smart.test,🧠 Smart","rule_type":"DOMAIN","payload":"smart.test","chain":["🚀 Proxy","🧠 Smart"],"final_outbound":"🧠 Smart","resolved_ips":["1.1.1.1"],"confidence":"exact"}""",
                            Encoding.UTF8, "application/json")
                    });
                }
                if (path == smartPath)
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(
                            """{"group":"🧠 Smart","mode":"latency","members":[{"tag":"HK-01","alive":true,"ewmaRttMs":24.5,"jitterMs":3.1,"samples":8}],"buckets":[{"bucket":"smart.test","selected":"HK-01","network":"tcp"}],"decisions":[{"sequence":1,"bucket":"smart.test","selected":"HK-01","reason":"hedged_win"}]}""",
                            Encoding.UTF8, "application/json")
                    });
                }
                return Task.FromResult(RecordingClashHandler.DefaultResponse(req.Method, path));
            });

        using var ctrl = CreateController("route-smart-overlap", barrier, running: true);
        ctrl.Store.UpdateSettings(s => s.Language = "en");
        Assert.Null(ctrl.PeekSmartInspect());

        var res = await ctrl.ExplainRouteWithSmartAsync("smart.test:443");

        Assert.True(barrier.BarrierMet);
        Assert.Equal("fletch-kernel", res.Source);
        Assert.Equal("latency", res.SmartMode);
        Assert.Equal("smart.test", res.SmartBucket);
        Assert.Equal("Parallel race winner", res.SmartReason);
        Assert.Equal(["🚀 Proxy", AppConstants.SmartGroup, "HK-01"], res.Chain);
        Assert.Equal("HK-01", res.FinalOutbound);
        Assert.Equal(24.5, res.SmartEwmaRttMs);

        // Warm Smart cache must NOT trigger another /smart request, and non-Smart routes must NOT receive SmartMode/Bucket/Reason
        using var warmHandler = new RecordingClashHandler((req, _) =>
        {
            var path = req.RequestUri?.AbsolutePath ?? "";
            if (path == "/fletch/route/explain")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        """{"matched_rule":"DOMAIN,direct.test,DIRECT","rule_type":"DOMAIN","payload":"direct.test","chain":["DIRECT"],"final_outbound":"DIRECT","resolved_ips":["8.8.8.8"],"confidence":"exact"}""",
                        Encoding.UTF8, "application/json")
                });
            }
            return Task.FromResult(RecordingClashHandler.DefaultResponse(req.Method, path));
        });
        ctrl.Api.ReplaceHttpHandlerForTest(warmHandler, disposeHandler: false);

        var directRes = await ctrl.ExplainRouteWithSmartAsync("direct.test:443");
        Assert.Equal("DIRECT", directRes.FinalOutbound);
        Assert.Null(directRes.SmartMode);
        Assert.Null(directRes.SmartBucket);
        Assert.Null(directRes.SmartReason);
        Assert.Equal(0, warmHandler.CountPath(smartPath));
    }

    [Theory]
    [InlineData("configs")]
    [InlineData("proxies")]
    [InlineData("dns")]
    [InlineData("smart")]
    public async Task ExplainRouteWithSmartAsync_Fallback_IsolatesIndividualFailuresAndPreservesConfidence(string failingBranch)
    {
        var smartPath = $"/proxies/{Uri.EscapeDataString(AppConstants.SmartGroup)}/smart";
        var proxyGroupPath = $"/proxies/{Uri.EscapeDataString(AppConstants.ProxyGroup)}";
        var autoGroupPath = $"/proxies/{Uri.EscapeDataString(AppConstants.AutoGroup)}";

        using var handler = new RecordingClashHandler((req, _) =>
        {
            var path = req.RequestUri?.AbsolutePath ?? "";
            if (path == "/fletch/route/explain")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            if (failingBranch == "configs" && path == "/configs")
                throw new HttpRequestException("Simulated /configs failure");
            if (failingBranch == "proxies" && path == "/proxies")
                throw new HttpRequestException("Simulated /proxies failure");
            if (failingBranch == "smart" && path == smartPath)
                throw new HttpRequestException("Simulated /smart failure");
            if (path == "/rules")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        """{"rules":[{"type":"DOMAIN","payload":"iso.test","proxy":"🚀 Proxy"},{"type":"MATCH","payload":"","proxy":"DIRECT"}]}""",
                        Encoding.UTF8, "application/json")
                });
            }
            if (path == proxyGroupPath)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        """{"name":"🚀 Proxy","type":"Selector","now":"♻️ Auto"}""",
                        Encoding.UTF8, "application/json")
                });
            }
            if (path == autoGroupPath)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        """{"name":"♻️ Auto","type":"URLTest","now":"HK-01"}""",
                        Encoding.UTF8, "application/json")
                });
            }
            return Task.FromResult(RecordingClashHandler.DefaultResponse(req.Method, path));
        });

        using var ctrl = CreateController($"route-fault-{failingBranch}", handler, running: true);
        ctrl.Toolbox.ResolveHostAddressesOverrideForTest = (_, _) =>
            failingBranch == "dns"
                ? Task.FromException<IPAddress[]>(new InvalidOperationException("Simulated DNS failure"))
                : Task.FromResult(new[] { IPAddress.Parse("93.184.216.34") });

        var res = await ctrl.ExplainRouteWithSmartAsync("iso.test:443");

        Assert.Equal("live", res.Source);
        Assert.Equal("DOMAIN", res.MatchedType);
        Assert.Equal("iso.test", res.MatchedPayload);
        Assert.Equal(["🚀 Proxy", "♻️ Auto", "HK-01"], res.Chain);
        Assert.Equal("HK-01", res.FinalOutbound);
        if (failingBranch == "dns")
        {
            Assert.Equal("Simulated DNS failure", res.DnsError);
            Assert.Equal("estimated", res.Confidence);
            Assert.Empty(res.Addresses);
        }
        else
        {
            Assert.Null(res.DnsError);
            Assert.Equal("exact", res.Confidence);
            Assert.Equal(["93.184.216.34"], res.Addresses);
        }
        if (failingBranch == "proxies")
        {
            Assert.Equal(1, handler.CountPath(proxyGroupPath));
            Assert.Equal(1, handler.CountPath(autoGroupPath));
        }
        else
        {
            Assert.Equal(0, handler.CountPath(proxyGroupPath));
        }
    }

    [Fact]
    public async Task InspectRouteAsync_Fallback_FakeIpTriggersDnsRecordsLookupInsideDnsBranch()
    {
        using var handler = new RecordingClashHandler((req, _) =>
        {
            var path = req.RequestUri?.AbsolutePath ?? "";
            if (path == "/fletch/route/explain")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            if (path == "/fletch/dns/records")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        """{"records":[{"domain":"fake.test","source":"upstream","answers":["203.0.113.9"]}]}""",
                        Encoding.UTF8, "application/json")
                });
            }
            if (path == "/rules")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        """{"rules":[{"type":"IP-CIDR","payload":"203.0.113.0/24","proxy":"HK-01"},{"type":"MATCH","payload":"","proxy":"DIRECT"}]}""",
                        Encoding.UTF8, "application/json")
                });
            }
            return Task.FromResult(RecordingClashHandler.DefaultResponse(req.Method, path));
        });

        using var ctrl = CreateController("route-fakeip-fallback", handler, running: true);
        ctrl.Toolbox.ResolveHostAddressesOverrideForTest = (_, _) =>
            Task.FromResult(new[] { IPAddress.Parse("198.18.0.42") });

        var res = await ctrl.Toolbox.InspectRouteAsync("fake.test:443");

        Assert.True(res.FakeIpFiltered);
        Assert.Equal(["203.0.113.9"], res.Addresses);
        Assert.Equal("IP-CIDR", res.MatchedType);
        Assert.Equal("HK-01", res.FinalOutbound);
        Assert.Equal("exact", res.Confidence);
        Assert.Equal(1, handler.CountPath("/fletch/dns/records"));
    }

    [Fact]
    public async Task InspectRouteAsync_And_ExplainRouteWithSmartAsync_RespectCancellationToken()
    {
        // 1. Pre-canceled token makes zero HTTP or DNS calls
        using var preCanceledHandler = new RecordingClashHandler();
        using var preCanceledCtrl = CreateController("route-precancel", preCanceledHandler, running: true);
        var dnsInvoked = 0;
        preCanceledCtrl.Toolbox.ResolveHostAddressesOverrideForTest = (_, _) =>
        {
            Interlocked.Increment(ref dnsInvoked);
            return Task.FromResult(new[] { IPAddress.Parse("1.1.1.1") });
        };
        using var alreadyCanceled = new CancellationTokenSource();
        alreadyCanceled.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            preCanceledCtrl.Toolbox.InspectRouteAsync("cancel.test:443", alreadyCanceled.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            preCanceledCtrl.ExplainRouteWithSmartAsync("cancel.test:443", ct: alreadyCanceled.Token));
        Assert.Empty(preCanceledHandler.Requests);
        Assert.Equal(0, Volatile.Read(ref dnsInvoked));

        // 2. In-flight cancellation aborts all concurrent fallback and Smart branches cleanly
        var canceledBranches = 0;
        using var inflightHandler = new RecordingClashHandler(async (req, ct) =>
        {
            var path = req.RequestUri?.AbsolutePath ?? "";
            if (path == "/fletch/route/explain")
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            try
            {
                await Task.Delay(5000, ct);
                return RecordingClashHandler.DefaultResponse(req.Method, path);
            }
            catch (OperationCanceledException)
            {
                Interlocked.Increment(ref canceledBranches);
                throw;
            }
        });
        using var inflightCtrl = CreateController("route-inflight-cancel", inflightHandler, running: true);
        inflightCtrl.Toolbox.ResolveHostAddressesOverrideForTest = async (_, ct) =>
        {
            try
            {
                await Task.Delay(5000, ct);
                return [IPAddress.Parse("1.1.1.1")];
            }
            catch (OperationCanceledException)
            {
                Interlocked.Increment(ref canceledBranches);
                throw;
            }
        };
        using var cts = new CancellationTokenSource(120);

        var sw = Stopwatch.StartNew();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            inflightCtrl.ExplainRouteWithSmartAsync("cancel.test:443", ct: cts.Token));
        sw.Stop();

        Assert.True(sw.ElapsedMilliseconds < 1500, $"Expected fast cancellation, got {sw.ElapsedMilliseconds}ms");
        // Expect DNS + /configs + /rules + /proxies + /smart = 5 concurrent branches canceled
        Assert.Equal(5, Volatile.Read(ref canceledBranches));
    }

    [Fact]
    public async Task ExplainRouteWithSmartAsync_Fallback_SimulatedLatency_CompletesInParallelBudget()
    {
        const int simulatedDelayMs = 200;
        var smartPath = $"/proxies/{Uri.EscapeDataString(AppConstants.SmartGroup)}/smart";
        HashSet<string> delayedPaths = new(StringComparer.Ordinal)
        {
            "/configs",
            "/rules",
            "/proxies",
            smartPath
        };

        using var handler = new RecordingClashHandler(async (req, ct) =>
        {
            var path = req.RequestUri?.AbsolutePath ?? "";
            if (path == "/fletch/route/explain")
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            if (delayedPaths.Contains(path))
                await Task.Delay(simulatedDelayMs, ct);
            if (path == "/rules")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        """{"rules":[{"type":"DOMAIN","payload":"bench.test","proxy":"🧠 Smart"},{"type":"MATCH","payload":"","proxy":"DIRECT"}]}""",
                        Encoding.UTF8, "application/json")
                };
            }
            if (path == smartPath)
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        """{"group":"🧠 Smart","mode":"balanced","buckets":[{"bucket":"bench.test","selected":"HK-01","network":"tcp"}],"decisions":[{"sequence":1,"bucket":"bench.test","selected":"HK-01","reason":"best_score"}]}""",
                        Encoding.UTF8, "application/json")
                };
            }
            return RecordingClashHandler.DefaultResponse(req.Method, path);
        });

        using var ctrl = CreateController("route-fallback-bench", handler, running: true);
        ctrl.Toolbox.ResolveHostAddressesOverrideForTest = async (_, ct) =>
        {
            await Task.Delay(simulatedDelayMs, ct);
            return [IPAddress.Parse("93.184.216.34")];
        };

        var sw = Stopwatch.StartNew();
        var res = await ctrl.ExplainRouteWithSmartAsync("bench.test:443");
        sw.Stop();

        Assert.Equal("live", res.Source);
        Assert.Equal("DOMAIN", res.MatchedType);
        Assert.Equal("bench.test", res.SmartBucket);
        Assert.Equal("balanced", res.SmartMode);
        Assert.Equal([AppConstants.SmartGroup, "HK-01"], res.Chain);
        Assert.Equal("HK-01", res.FinalOutbound);
        Assert.Equal(["93.184.216.34"], res.Addresses);
        Assert.Equal("exact", res.Confidence);

        // Sequential execution of 5 x 200ms endpoints (DNS, /configs, /rules, /proxies, /smart) takes ~1000ms;
        // parallel execution should complete near single-endpoint latency (~200ms, well under 700ms).
        Assert.True(sw.ElapsedMilliseconds < 700,
            $"Expected parallel execution (~{simulatedDelayMs}ms, <700ms vs ~{simulatedDelayMs * 5}ms sequential), got {sw.ElapsedMilliseconds}ms");
    }
}
