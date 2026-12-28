using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text;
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

    private DartController CreateController(string name, HttpMessageHandler handler, bool running = true)
    {
        var dir = Path.Combine(_tempDir, name);
        var noBin = Path.Combine(dir, "no-bin");
        Directory.CreateDirectory(noBin);

        var ctrl = new DartController(dir, bundledBinDirectory: noBin);
        ctrl.Api.ReplaceHttpHandlerForTest(handler, disposeHandler: false);
        ctrl.Core.ForceRunningForTest = running;
        ctrl.Store.UpdateSettings(s => s.ControlMode = ControlConstants.ModeReadWrite);
        ctrl.Store.SaveSubscription(new HydratedSubscription
        {
            Id = "sub-1",
            Name = "TestProfile",
            Format = "clash",
            Nodes =
            [
                new ProxyNode { Name = "HK-01", Type = "trojan", Server = "127.0.0.1", Port = 443, Password = "pw" },
                new ProxyNode { Name = "JP-01", Type = "trojan", Server = "127.0.0.1", Port = 444, Password = "pw" }
            ]
        }, makeActiveIfNone: true);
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

        public bool BarrierMet => _allArrived.Task.IsCompletedSuccessfully;

        public ConcurrencyBarrierHandler(IEnumerable<string> requiredKeys, int barrierTimeoutMs = 1500)
        {
            _requiredKeys = new HashSet<string>(requiredKeys, StringComparer.Ordinal);
            _barrierTimeoutMs = barrierTimeoutMs;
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
        Assert.True(sw.ElapsedMilliseconds < 400, $"Expected single timeout window (<400ms), got {sw.ElapsedMilliseconds}ms");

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
}
