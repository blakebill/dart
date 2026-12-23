using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dart.Core.Converter;
using Dart.Core.Models;
using Dart.Core.Parsers;
using Dart.Core.Runtime;
using Dart.Core.Serialization;
using Dart.Core.Storage;
using Dart.Core.SystemIntegration;
using Xunit;

namespace Dart.Tests;

public sealed partial class ComprehensiveAuditRegressionTests
{
    [Fact]
    public async Task RefreshAsync_SameIdDeleteAndRecreate_NeverOverwritesRecreatedSubscriptionOrRuleSet()
    {
        const string staleYaml = """
            proxies:
              - name: Stale-Old-Node
                type: socks5
                server: 127.0.0.1
                port: 1080
            """;

        // 1. Subscription same-ID delete + recreate during in-flight refresh
        var dirSub = Path.Combine(_tempDir, "same-id-recreate-sub");
        await using (var server = new DelayedLoopbackHttpServer(staleYaml))
        using (var ctrl = new DartController(dirSub))
        {
            var url = $"http://127.0.0.1:{server.Port}/sub";
            ctrl.Store.SaveSubscription(new HydratedSubscription
            {
                Id = "recreate-sub-id",
                Name = "Original Gen1",
                Url = url,
                Format = "clash",
                Nodes = [new ProxyNode { Name = "Gen1-Node", Type = "socks5", Server = "127.0.0.1", Port = 1081 }]
            }, makeActiveIfNone: true);

            var refreshTask = ctrl.RefreshSubscriptionAsync("recreate-sub-id");
            await server.RequestReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.True(ctrl.Store.RemoveSubscription("recreate-sub-id"));
            ctrl.Store.SaveSubscription(new HydratedSubscription
            {
                Id = "recreate-sub-id",
                Name = "Recreated Gen2",
                Url = url,
                Format = "clash",
                Nodes = [new ProxyNode { Name = "Gen2-Fresh-Node", Type = "socks5", Server = "127.0.0.1", Port = 1082 }]
            }, makeActiveIfNone: true);

            server.ReleaseResponse.TrySetResult();

            await Assert.ThrowsAsync<KeyNotFoundException>(() => refreshTask);

            var live = ctrl.Store.GetSubscription("recreate-sub-id", includeRaw: true);
            Assert.NotNull(live);
            Assert.Equal("Recreated Gen2", live!.Name);
            Assert.Equal(["Gen2-Fresh-Node"], live.Nodes.Select(static n => n.Name).ToList());
            Assert.False(ctrl.History.Has("recreate-sub-id"));
        }

        // 2. Remote rule-set same-ID delete + recreate during in-flight refresh
        var dirCrs = Path.Combine(_tempDir, "same-id-recreate-crs");
        await using (var crsServer = new DelayedLoopbackHttpServer("stale.example\n", "text/plain; charset=utf-8"))
        using (var ctrl = new DartController(dirCrs))
        {
            var url = $"http://127.0.0.1:{crsServer.Port}/rules.list";
            ctrl.Store.SaveCustomRuleSet(new HydratedCustomRuleSet
            {
                Id = "recreate-crs-id",
                Name = "CRS Gen1",
                Url = url,
                Target = "proxy",
                Enabled = true,
                Rules = [$"DOMAIN-SUFFIX,gen1.example,{AppConstants.ProxyGroup}"]
            });

            var refreshTask = ctrl.RefreshRemoteRuleSetAsync("recreate-crs-id");
            await crsServer.RequestReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.True(ctrl.Store.RemoveCustomRuleSet("recreate-crs-id"));
            ctrl.Store.SaveCustomRuleSet(new HydratedCustomRuleSet
            {
                Id = "recreate-crs-id",
                Name = "CRS Gen2",
                Url = url,
                Target = "proxy",
                Enabled = true,
                Rules = [$"DOMAIN-SUFFIX,gen2.example,{AppConstants.ProxyGroup}"]
            });

            crsServer.ReleaseResponse.TrySetResult();

            await Assert.ThrowsAsync<KeyNotFoundException>(() => refreshTask);

            var live = ctrl.Store.GetCustomRuleSet("recreate-crs-id");
            Assert.NotNull(live);
            Assert.Equal("CRS Gen2", live!.Name);
            Assert.Equal([$"DOMAIN-SUFFIX,gen2.example,{AppConstants.ProxyGroup}"], live.Rules);
            Assert.Null(live.Error);
        }
    }

    [Fact]
    public async Task RefreshAndRawEdit_ConcurrentContentSupersede_AndStaleRollbackNeverClobbersNewerCommit()
    {
        const string staleRefreshYaml = """
            proxies:
              - name: Stale-Refresh-Node
                type: socks5
                server: 127.0.0.1
                port: 1080
            """;
        const string newerRawYaml = """
            proxies:
              - name: Raw-Edited-Node
                type: socks5
                server: 127.0.0.1
                port: 1085
            """;

        var dir = Path.Combine(_tempDir, "concurrent-content-supersede");
        await using var server = new DelayedLoopbackHttpServer(staleRefreshYaml);
        using var ctrl = new DartController(dir, bundledBinDirectory: ResolveBundledBinDirectory());
        var initial = ctrl.Store.SaveSubscription(new HydratedSubscription
        {
            Id = "sub-content-race",
            Name = "Content Race Sub",
            Url = $"http://127.0.0.1:{server.Port}/sub",
            Format = "clash",
            Nodes = [new ProxyNode { Name = "Initial-Node", Type = "socks5", Server = "127.0.0.1", Port = 1081 }]
        }, makeActiveIfNone: true);

        // 1. Refresh starts; while in-flight, user saves raw edit -> ContentRevision advances -> refresh rejected
        var refreshTask = ctrl.RefreshSubscriptionAsync(initial.Id);
        await server.RequestReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var rawSaved = await ctrl.SaveRawSubscriptionContentAsync(initial.Id, newerRawYaml);
        Assert.True(rawSaved.ContentRevision > initial.ContentRevision);
        Assert.Equal(["Raw-Edited-Node"], rawSaved.Nodes.Select(static n => n.Name).ToList());

        server.ReleaseResponse.TrySetResult();
        await Assert.ThrowsAsync<OperationSupersededException>(() => refreshTask);

        var afterRefreshReject = ctrl.Store.GetSubscription(initial.Id, includeRaw: true)!;
        Assert.Equal(["Raw-Edited-Node"], afterRefreshReject.Nodes.Select(static n => n.Name).ToList());

        // 2. Stale rollback using an older ContentRevision must return false and NEVER clobber newer commit
        var newerCommit = await ctrl.SaveRawSubscriptionContentAsync(initial.Id, """
            proxies:
              - name: Newest-Node
                type: socks5
                server: 127.0.0.1
                port: 1086
            """);
        Assert.True(newerCommit.ContentRevision > rawSaved.ContentRevision);

        var staleRollbackApplied = ctrl.Store.TryRollbackSubscriptionContent(
            initial.Id, rawSaved.ObjectGeneration, rawSaved.ContentRevision, initial, out var rolled);
        Assert.False(staleRollbackApplied);
        Assert.Null(rolled);

        var finalSub = ctrl.Store.GetSubscription(initial.Id, includeRaw: true)!;
        Assert.Equal(["Newest-Node"], finalSub.Nodes.Select(static n => n.Name).ToList());
    }

    [Fact]
    public async Task ActivateSubscriptionAsync_D06_PreValidatesWithoutMutation_AndMidApplyFailureRestoresPreviousProfile()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        using var ctrl = CreateIsolatedController("d06-activate-tx", out var dummyPort);
        var bin = ctrl.Core.ResolveBinaryPath();
        Assert.True(!string.IsNullOrEmpty(bin) && File.Exists(bin), "Built fletch.exe not found.");

        var subA = ctrl.Store.SaveSubscription(new HydratedSubscription
        {
            Id = "d06-sub-a",
            Name = "Profile A",
            Format = "clash",
            Nodes = [new ProxyNode { Name = "Node-A-1", Type = "socks5", Server = "127.0.0.1", Port = dummyPort }]
        }, makeActiveIfNone: true);

        var badProviderSub = ctrl.Store.SaveSubscription(new HydratedSubscription
        {
            Id = "d06-sub-bad",
            Name = "Profile Bad Provider",
            Format = "clash",
            Nodes = [new ProxyNode { Name = "Node-Bad-1", Type = "socks5", Server = "127.0.0.1", Port = dummyPort }],
            ClashProxyProviders = new Dictionary<string, Dictionary<string, JsonElement>>(StringComparer.Ordinal)
            {
                ["missing"] = new(StringComparer.Ordinal)
                {
                    ["type"] = JsonSerializer.SerializeToElement("file"),
                    ["path"] = JsonSerializer.SerializeToElement("providers/no-such-file.yaml")
                }
            }
        }, makeActiveIfNone: false);

        var subB = ctrl.Store.SaveSubscription(new HydratedSubscription
        {
            Id = "d06-sub-b",
            Name = "Profile B",
            Format = "clash",
            Nodes = [new ProxyNode { Name = "Node-B-1", Type = "socks5", Server = "127.0.0.1", Port = dummyPort }]
        }, makeActiveIfNone: false);

        try
        {
            await ctrl.StartCoreAsync(cts.Token);
            Assert.True(ctrl.Core.IsRunning);
            var pidBefore = ctrl.Core.ProcessId;

            var pinA = new ManagedNodeOverride
            {
                Name = "Node-A-1",
                Group = AppConstants.SmartGroup,
                ProfileId = subA.Id
            };
            ctrl.Store.SetNodeOverride(pinA);
            var mutVerBefore = ctrl.Store.StoreMutationVersion;

            // 1. Invalid/missing-provider B fails pre-validation WITHOUT mutating Store or ManagedNodeOverride even briefly
            await Assert.ThrowsAsync<FileNotFoundException>(() => ctrl.ActivateSubscriptionAsync(badProviderSub.Id, cts.Token));
            Assert.Equal(mutVerBefore, ctrl.Store.StoreMutationVersion);
            Assert.Equal(subA.Id, ctrl.Store.ActiveSubId);
            Assert.Equal(pinA.Name, ctrl.Store.GetNodeOverride()?.Name);
            Assert.Equal(pidBefore, ctrl.Core.ProcessId);

            // 2. Mid-activation Store commit failure (config.json locked) applies B to live kernel, then restores A across kernel + Store + override
            using (new FileStream(ctrl.Store.ConfigPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                var commitEx = await Assert.ThrowsAnyAsync<Exception>(() => ctrl.ActivateSubscriptionAsync(subB.Id, cts.Token));
                Assert.True(commitEx is IOException or UnauthorizedAccessException, $"Unexpected exception: {commitEx}");
            }

            Assert.Equal(subA.Id, ctrl.Store.ActiveSubId);
            var pinAfter = ctrl.Store.GetNodeOverride();
            Assert.NotNull(pinAfter);
            Assert.Equal(pinA.Name, pinAfter!.Name);
            Assert.Equal(pinA.ProfileId, pinAfter.ProfileId);
            Assert.True(ctrl.Core.IsRunning);
            Assert.Equal(RuntimeConsistencyState.RolledBack, ctrl.ConsistencyState);

            var liveProxies = await ctrl.Api.GetAllProxyStatesAsync(cts.Token);
            Assert.NotNull(liveProxies);
            Assert.True(liveProxies!.ContainsKey("Node-A-1"), "Live kernel must be compensated back to Profile A.");
            Assert.False(liveProxies.ContainsKey("Node-B-1"), "Live kernel must not remain on Profile B after rollback.");
            Assert.Equal("Node-A-1", liveProxies[AppConstants.SmartGroup].Now);

            // 3. Stopped-core activation commits atomically, clears incompatible override, sets SavedPendingStart, and never starts core
            await ctrl.StopCoreAsync(true, cts.Token);
            await ctrl.ActivateSubscriptionAsync(subB.Id, cts.Token);
            Assert.Equal(subB.Id, ctrl.Store.ActiveSubId);
            Assert.Null(ctrl.Store.GetNodeOverride());
            Assert.False(ctrl.Core.IsRunning);
            Assert.Equal(RuntimeConsistencyState.SavedPendingStart, ctrl.ConsistencyState);
        }
        finally
        {
            await ctrl.ShutdownAsync();
        }
    }

    [Fact]
    public async Task SaveRawSubscriptionContentAsync_D07_VersionConflict_SyntaxValidation_StoppedPendingStart_AndRedactedTxLogs()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        using var ctrl = CreateIsolatedController("d07-raw-edit", out var dummyPort);
        var bin = ctrl.Core.ResolveBinaryPath();
        Assert.True(!string.IsNullOrEmpty(bin) && File.Exists(bin), "Built fletch.exe not found.");

        var txLogs = new List<string>();
        ctrl.LogAdded += entry => { lock (txLogs) txLogs.Add(entry.Line); };

        var secretPass = "SuperSecretRawEditPass9876";
        var secretUrl = "https://sub.secret.example/private-token-abcdef123456?token=topsecret999";
        var origRaw = $"""
            proxies:
              - name: Orig-Vless-1
                type: socks5
                server: 127.0.0.1
                port: {dummyPort}
                password: {secretPass}
            """;
        var parsedOrig = SubscriptionService.ParseContent(origRaw);
        var sub = ctrl.Store.SaveSubscription(new HydratedSubscription
        {
            Id = "d07-sub",
            Name = "D07 Raw Sub",
            Url = secretUrl,
            Format = parsedOrig.Format,
            Nodes = parsedOrig.Nodes,
            Raw = origRaw
        }, makeActiveIfNone: true);
        var editorOpenedHash = sub.ConfigHash;

        try
        {
            await ctrl.StartCoreAsync(cts.Token);
            var pidBefore = ctrl.Core.ProcessId;

            // 1. Invalid Fletch syntax (unclosed DOMAIN-REGEX) rejected BEFORE touching Store, History, or running core
            var invalidSyntaxRaw = $"""
                proxies:
                  - name: Bad-Syntax-Node
                    type: socks5
                    server: 127.0.0.1
                    port: {dummyPort}
                rules:
                  - DOMAIN-REGEX,[unclosed,DIRECT
                  - MATCH,DIRECT
                """;
            var verBeforeSyntax = ctrl.Store.StoreMutationVersion;
            await Assert.ThrowsAsync<InvalidDataException>(
                () => ctrl.SaveRawSubscriptionContentAsync(sub.Id, invalidSyntaxRaw, cts.Token, expectedConfigHash: editorOpenedHash));
            Assert.Equal(verBeforeSyntax, ctrl.Store.StoreMutationVersion);
            Assert.False(ctrl.History.Has(sub.Id));
            Assert.Equal(pidBefore, ctrl.Core.ProcessId);
            Assert.Equal(["Orig-Vless-1"], ctrl.Store.GetSubscription(sub.Id)!.Nodes.Select(static n => n.Name).ToList());

            // 2. Background refresh updates ConfigHash -> editor save with stale expectedConfigHash throws ProfileVersionConflictException
            var bgRaw = $"""
                proxies:
                  - name: Background-Refreshed-Node
                    type: socks5
                    server: 127.0.0.1
                    port: {dummyPort}
                """;
            var bgParsed = SubscriptionService.ParseContent(bgRaw);
            var bgNow = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            Assert.True(ctrl.Store.TryBeginSubscriptionRefresh(sub.Id, bgNow, out var bgTicket));
            Assert.True(ctrl.Store.TryCommitSubscriptionRefresh(
                in bgTicket, bgParsed, bgRaw, null, bgNow, out _, out _, out var bgSaved));
            Assert.NotEqual(editorOpenedHash, bgSaved!.ConfigHash);

            var userDraftRaw = $"""
                proxies:
                  - name: User-Draft-Node
                    type: socks5
                    server: 127.0.0.1
                    port: {dummyPort}
                """;
            var conflict = await Assert.ThrowsAsync<ProfileVersionConflictException>(
                () => ctrl.SaveRawSubscriptionContentAsync(sub.Id, userDraftRaw, cts.Token, expectedConfigHash: editorOpenedHash));
            Assert.Equal(sub.Id, conflict.ProfileId);
            Assert.Equal(["Background-Refreshed-Node"], ctrl.Store.GetSubscription(sub.Id)!.Nodes.Select(static n => n.Name).ToList());

            // 3. Stopped-core save succeeds without starting core and sets ConsistencyState == "saved-pending-start"
            await ctrl.StopCoreAsync(true, cts.Token);
            Assert.False(ctrl.Core.IsRunning);

            var savedStopped = await ctrl.SaveRawSubscriptionContentAsync(
                sub.Id, userDraftRaw, cts.Token, expectedConfigHash: bgSaved.ConfigHash);
            Assert.Equal(["User-Draft-Node"], savedStopped.Nodes.Select(static n => n.Name).ToList());
            Assert.False(ctrl.Core.IsRunning);
            var status = await ctrl.GetRuntimeStatusAsync(ct: cts.Token);
            Assert.Equal("stopped", status.RuntimeState);
            Assert.Equal("saved-pending-start", status.ConsistencyState);

            // 4. Redacted Tx logging never leaks secrets, passwords, tokens, URLs, or API secret
            var leakTxId = ctrl.BeginTxLog("LeakCheck", secretUrl);
            ctrl.EndTxLog(leakTxId, "LeakCheck", OperationResultStatus.FailedWithoutChange, 12,
                $"failed url={secretUrl} password={secretPass} secret={ctrl.Core.ClashApiSecret}");
            lock (txLogs)
            {
                Assert.Contains(txLogs, l => l.Contains($"[Tx:{leakTxId}]", StringComparison.Ordinal));
                Assert.DoesNotContain(txLogs, l => l.Contains(secretPass, StringComparison.Ordinal)
                    || l.Contains("topsecret999", StringComparison.Ordinal)
                    || l.Contains("private-token-abcdef123456", StringComparison.Ordinal)
                    || l.Contains(ctrl.Core.ClashApiSecret, StringComparison.Ordinal));
            }
        }
        finally
        {
            await ctrl.ShutdownAsync();
        }
    }

    [Fact]
    public async Task SelectNodeAsync_RapidSelectionABC_AndStoreWriteFailureRevert_KeepKernelAndStoreConsistent()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var serverCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var nodeAEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseNodeA = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var kernelSelectionGate = new Lock();
        string? kernelSelected = "Initial";
        var selectionHistory = new List<string>();

        var serverTask = Task.Run(async () =>
        {
            while (!serverCts.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await listener.AcceptTcpClientAsync(serverCts.Token); }
                catch { break; }
                _ = Task.Run(async () =>
                {
                    using (client)
                    await using (var stream = client.GetStream())
                    {
                        try
                        {
                            var (firstLine, body) = await ReadHttpRequestAsync(stream, serverCts.Token);
                            if (firstLine == null) return;
                            if (firstLine.StartsWith("PUT /proxies/", StringComparison.Ordinal))
                            {
                                using var doc = JsonDocument.Parse(body);
                                var target = doc.RootElement.GetProperty("name").GetString() ?? "";
                                if (target == "Node-A")
                                {
                                    nodeAEntered.TrySetResult();
                                    await releaseNodeA.Task.WaitAsync(serverCts.Token);
                                    await WriteHttpJsonResponseAsync(client, stream, 500, "Internal Server Error", """{"message":"late-fail"}""", serverCts.Token);
                                    return;
                                }
                                lock (kernelSelectionGate)
                                {
                                    kernelSelected = target;
                                    selectionHistory.Add(target);
                                }
                            }
                            await WriteHttpJsonResponseAsync(client, stream, 204, "No Content", "", serverCts.Token);
                        }
                        catch { }
                    }
                }, CancellationToken.None);
            }
        });

        var dir = Path.Combine(_tempDir, "rapid-select-abc");
        try
        {
            using var ctrl = new DartController(dir);
            ctrl.Store.SaveSubscription(new HydratedSubscription
            {
                Id = "rapid-sub",
                Name = "Rapid Sub",
                Format = "clash",
                Nodes =
                [
                    new ProxyNode { Name = "Node-A", Type = "socks5", Server = "127.0.0.1", Port = 1081 },
                    new ProxyNode { Name = "Node-B", Type = "socks5", Server = "127.0.0.1", Port = 1082 },
                    new ProxyNode { Name = "Node-C", Type = "socks5", Server = "127.0.0.1", Port = 1083 }
                ]
            }, makeActiveIfNone: true);
            ctrl.AttachMockRunningCoreForTest(port, initTopology: true);

            // 1. Rapid A -> B -> C where A is delayed and fails last -> both mock kernel and Store converge at C
            var taskA = ctrl.SelectNodeAsync("Node-A");
            await nodeAEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var taskB = ctrl.SelectNodeAsync("Node-B");
            var taskC = ctrl.SelectNodeAsync("Node-C");

            await taskC;
            releaseNodeA.TrySetResult();

            await Assert.ThrowsAsync<OperationSupersededException>(() => taskA);
            await Assert.ThrowsAsync<OperationSupersededException>(() => taskB);

            lock (kernelSelectionGate) Assert.Equal("Node-C", kernelSelected);
            Assert.Equal("Node-C", ctrl.Store.SelectedNode);
            Assert.Equal("Node-C", ctrl.AppliedSelectedNode);

            // 2. Store write failure during SelectNodeAsync("Node-B") reverts mock kernel back to "Node-C"
            using (new FileStream(ctrl.Store.ConfigPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                var storeEx = await Assert.ThrowsAnyAsync<Exception>(() => ctrl.SelectNodeAsync("Node-B"));
                Assert.True(storeEx is IOException or UnauthorizedAccessException, $"Unexpected exception: {storeEx}");
            }

            lock (kernelSelectionGate)
            {
                Assert.Equal("Node-C", kernelSelected);
                Assert.Equal("Node-C", selectionHistory[^1]);
            }
            Assert.Equal("Node-C", ctrl.Store.SelectedNode);
            Assert.Equal("Node-C", ctrl.AppliedSelectedNode);
        }
        finally
        {
            releaseNodeA.TrySetResult();
            serverCts.Cancel();
            listener.Stop();
            try { await serverTask; } catch { }
        }
    }

    [Fact]
    public async Task KernelInstanceIsolation_CoreGen_DiscardsStaleSweepFromPreviousInstance()
    {
        using var listener1 = new TcpListener(IPAddress.Loopback, 0);
        using var listener2 = new TcpListener(IPAddress.Loopback, 0);
        listener1.Start();
        listener2.Start();
        var port1 = ((IPEndPoint)listener1.LocalEndpoint).Port;
        var port2 = ((IPEndPoint)listener2.LocalEndpoint).Port;
        using var serverCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var probe1Entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseProbe1 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var server2PutCount = 0;

        var server1Task = Task.Run(async () =>
        {
            while (!serverCts.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await listener1.AcceptTcpClientAsync(serverCts.Token); }
                catch { break; }
                _ = Task.Run(async () =>
                {
                    using (client)
                    await using (var stream = client.GetStream())
                    {
                        try
                        {
                            var (firstLine, _) = await ReadHttpRequestAsync(stream, serverCts.Token);
                            if (firstLine == null) return;
                            if (firstLine.Contains("/delay?", StringComparison.Ordinal))
                            {
                                probe1Entered.TrySetResult();
                                await releaseProbe1.Task.WaitAsync(serverCts.Token);
                                await WriteHttpJsonResponseAsync(client, stream, 200, "OK", """{"delay":15}""", serverCts.Token);
                                return;
                            }
                            await WriteHttpJsonResponseAsync(client, stream, 200, "OK", """{"now":"JP-Slow"}""", serverCts.Token);
                        }
                        catch { }
                    }
                }, CancellationToken.None);
            }
        });

        var server2Task = Task.Run(async () =>
        {
            while (!serverCts.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await listener2.AcceptTcpClientAsync(serverCts.Token); }
                catch { break; }
                _ = Task.Run(async () =>
                {
                    using (client)
                    await using (var stream = client.GetStream())
                    {
                        try
                        {
                            var (firstLine, _) = await ReadHttpRequestAsync(stream, serverCts.Token);
                            if (firstLine == null) return;
                            if (firstLine.StartsWith("PUT /proxies/", StringComparison.Ordinal))
                                Interlocked.Increment(ref server2PutCount);
                            await WriteHttpJsonResponseAsync(client, stream, 204, "No Content", "", serverCts.Token);
                        }
                        catch { }
                    }
                }, CancellationToken.None);
            }
        });

        var dir = Path.Combine(_tempDir, "core-gen-isolation");
        try
        {
            using var ctrl = new DartController(dir);
            var nodes = new List<ProxyNode>
            {
                new() { Name = "HK-Fast", Type = "socks5", Server = "127.0.0.1", Port = 1081 },
                new() { Name = "JP-Slow", Type = "socks5", Server = "127.0.0.1", Port = 1082 }
            };
            ctrl.Store.SaveSubscription(new HydratedSubscription
            {
                Id = "gen-sub",
                Name = "Gen Sub",
                Format = "clash",
                Nodes = nodes
            }, makeActiveIfNone: true);

            // Instance 1 starts and launches a delay sweep
            ctrl.AttachMockRunningCoreForTest(port1, initTopology: true);
            var gen1 = ctrl.CurrentCoreGeneration;
            var testedCallbacks = 0;
            var sweep1 = ctrl.TestAllNodesDelayAsync((_, _) => Interlocked.Increment(ref testedCallbacks));
            await probe1Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // Instance 2 starts (new _coreGen) with fresh Smart context while Instance 1's sweep is still in flight
            ctrl.AttachMockRunningCoreForTest(port2, initTopology: true);
            var gen2 = ctrl.CurrentCoreGeneration;
            Assert.True(gen2 > gen1);
            ctrl.Smart.ActivateContext("gen2-fresh", ctrl.Store.GetSettings().TestUrl, nodes);

            // Release Instance 1's probes -> stale results must be completely discarded
            releaseProbe1.TrySetResult();
            var res = await sweep1;

            Assert.Empty(res);
            Assert.Equal(0, Volatile.Read(ref testedCallbacks));
            Assert.Equal(0, Volatile.Read(ref server2PutCount));
            var qualities = ctrl.PeekNodeQualities();
            Assert.True(qualities == null || qualities.Values.All(static q => !q.DisplayDelay.HasValue),
                "Instance 1 stale delay results must not pollute Instance 2 Smart state.");
        }
        finally
        {
            releaseProbe1.TrySetResult();
            serverCts.Cancel();
            listener1.Stop();
            listener2.Stop();
            try { await Task.WhenAll(server1Task, server2Task); } catch { }
        }
    }

    [Fact]
    public async Task HotReloadTimeout_VerifyRuntimeConfigConfirmsApplied_SucceedsWithoutRestart()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var serverCts = new CancellationTokenSource(TimeSpan.FromSeconds(25));

        var dir = Path.Combine(_tempDir, "hot-reload-timeout-verify");
        using var ctrl = new DartController(dir);
        var logs = new List<string>();
        ctrl.LogAdded += entry => { lock (logs) logs.Add(entry.Line); };
        var sub = ctrl.Store.SaveSubscription(new HydratedSubscription
        {
            Id = "timeout-verify-sub",
            Name = "Timeout Verify",
            Format = "clash",
            Nodes = [new ProxyNode { Name = "Timeout-Verified-Node-1", Type = "socks5", Server = "127.0.0.1", Port = 1081 }]
        }, makeActiveIfNone: true);
        var settings = ctrl.Store.GetSettings();
        var (prof, built) = await ctrl.BuildValidatedCandidateConfigAsync(sub, settings, validateWithCore: false);

        var applied = 0;
        var verifyConfigsHits = 0;
        var verifyProxiesHits = 0;
        var verifyRulesHits = 0;
        var rulesJson = JsonSerializer.Serialize(new ClashRulesResponse
        {
            Rules = Enumerable.Range(0, built.Rules.Count)
                .Select(static i => new ClashRuleItem { Type = "MATCH", Payload = "", Proxy = "DIRECT" }).ToList()
        }, Dart.Core.Serialization.DartJsonContext.Default.ClashRulesResponse);
        var proxiesJson = JsonSerializer.Serialize(new ClashProxiesResponse
        {
            Proxies = new Dictionary<string, ClashProxyState>(StringComparer.Ordinal)
            {
                [AppConstants.ProxyGroup] = new() { Name = AppConstants.ProxyGroup, Type = "Selector", Now = "Timeout-Verified-Node-1" },
                ["Timeout-Verified-Node-1"] = new() { Name = "Timeout-Verified-Node-1", Type = "Socks5" }
            }
        }, Dart.Core.Serialization.DartJsonContext.Default.ClashProxiesResponse);

        var serverTask = Task.Run(async () =>
        {
            while (!serverCts.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await listener.AcceptTcpClientAsync(serverCts.Token); }
                catch { break; }
                _ = Task.Run(async () =>
                {
                    using (client)
                    await using (var stream = client.GetStream())
                    {
                        try
                        {
                            var (firstLine, _) = await ReadHttpRequestAsync(stream, serverCts.Token);
                            if (firstLine == null) return;
                            if (firstLine.StartsWith("PUT /configs?force=true ", StringComparison.Ordinal))
                            {
                                // Kernel applies new config immediately, then stalls HTTP response past ClashApiClient's 10s timeout
                                Volatile.Write(ref applied, 1);
                                await Task.Delay(Timeout.Infinite, serverCts.Token);
                                return;
                            }
                            if (firstLine.StartsWith("GET /configs ", StringComparison.Ordinal))
                            {
                                Interlocked.Increment(ref verifyConfigsHits);
                                var mode = Volatile.Read(ref applied) == 1 ? settings.ClashMode : "direct";
                                await WriteHttpJsonResponseAsync(client, stream, 200, "OK", $$"""{"mode":"{{mode}}"}""", serverCts.Token);
                                return;
                            }
                            if (firstLine.StartsWith("GET /proxies ", StringComparison.Ordinal))
                            {
                                Interlocked.Increment(ref verifyProxiesHits);
                                var body = Volatile.Read(ref applied) == 1 ? proxiesJson : """{"proxies":{}}""";
                                await WriteHttpJsonResponseAsync(client, stream, 200, "OK", body, serverCts.Token);
                                return;
                            }
                            if (firstLine.StartsWith("GET /rules ", StringComparison.Ordinal))
                            {
                                Interlocked.Increment(ref verifyRulesHits);
                                await WriteHttpJsonResponseAsync(client, stream, 200, "OK",
                                    Volatile.Read(ref applied) == 1 ? rulesJson : """{"rules":[]}""", serverCts.Token);
                                return;
                            }
                            await WriteHttpJsonResponseAsync(client, stream, 204, "No Content", "", serverCts.Token);
                        }
                        catch { }
                    }
                }, CancellationToken.None);
            }
        });

        try
        {
            ctrl.AttachMockRunningCoreForTest(port, initTopology: true);
            var genBefore = ctrl.CurrentCoreGeneration;

            var reloaded = await ctrl.TryHotReloadCandidateUnlockedAsync(prof, settings, built, serverCts.Token);

            Assert.True(reloaded);
            Assert.Equal(genBefore, ctrl.CurrentCoreGeneration);
            Assert.True(Volatile.Read(ref verifyConfigsHits) >= 1);
            Assert.True(Volatile.Read(ref verifyProxiesHits) >= 1);
            Assert.True(Volatile.Read(ref verifyRulesHits) >= 1);
            Assert.Equal(prof.Id, ctrl.AppliedProfileId);
            Assert.Equal(prof.ConfigHash, ctrl.AppliedConfigHash);
            Assert.Equal(CoreRuntimeState.Running, ctrl.RuntimeState);
            Assert.Equal(RuntimeConsistencyState.Synced, ctrl.ConsistencyState);
            lock (logs)
            {
                Assert.Contains(logs, static l => l.Contains("Hot config reload verified as applied after HTTP timeout", StringComparison.Ordinal));
            }
        }
        finally
        {
            serverCts.Cancel();
            listener.Stop();
            try { await serverTask; } catch { }
        }
    }

    [Fact]
    public async Task StartupReconcile_AndShutdownProxyOwnership_HandleCrashRecoveryAndRegistryFailure()
    {
        var dir = Path.Combine(_tempDir, "startup-reconcile-shutdown");
        var origSnap = new ProxyRegistrySnapshot
        {
            Enable = new() { Exists = true, Value = "0" },
            Server = new() { Exists = true, Value = "corp-proxy:8080" },
            Override = new() { Exists = true, Value = "<local>" }
        };
        var backend = new MockSystemProxyBackend(origSnap);
        backend.ApplyProxy("127.0.0.1:7890", AppConstants.DefaultProxyBypass);
        backend.FailRestore = true;
        backend.FailDisable = true;

        using var ctrl = new DartController(dir, bundledBinDirectory: null, proxyBackend: backend);
        ctrl.Store.SaveSubscription(new HydratedSubscription
        {
            Id = "rec-sub",
            Name = "Recovery Sub",
            Format = "clash",
            Nodes = [new ProxyNode { Name = "Rec-Node", Type = "socks5", Server = "127.0.0.1", Port = 1081 }]
        }, makeActiveIfNone: true);
        ctrl.Store.SetSystemProxyOwnership("127.0.0.1:7890", origSnap);

        // 1. Registry failure during boot heal preserves ownership and sets RecoveryRequired
        await ctrl.ReconcileStartupConsistencyAsync();
        Assert.True(ctrl.SystemProxy.HasPendingUnrestoredOwnership);
        Assert.Equal(RuntimeConsistencyState.RecoveryRequired, ctrl.ConsistencyState);
        Assert.Equal("recovery-required", (await ctrl.GetRuntimeStatusAsync()).ConsistencyState);

        // 2. Once registry fault clears, startup reconcile heals proxy, cleans temp file, and completes Prepared transaction
        backend.FailRestore = false;
        backend.FailDisable = false;
        var orphanTemp = Path.Combine(ctrl.Store.ProfilesDirectory, "staged.json.tmp-999-abcd");
        File.WriteAllText(orphanTemp, "{}");
        var preparedTx = ctrl.Transactions.Begin("ActivateProfile", "rec-sub", "rec-sub", "other", "Prepared");

        await ctrl.ReconcileStartupConsistencyAsync();
        Assert.False(ctrl.SystemProxy.HasPendingUnrestoredOwnership);
        Assert.Equal("corp-proxy:8080", backend.State.Server.Value);
        Assert.False(File.Exists(orphanTemp));
        Assert.Empty(ctrl.Transactions.ListPending());
        Assert.Equal(RuntimeConsistencyState.Synced, ctrl.ConsistencyState);

        // 3. Transaction retry cap (maxRetries: 2) prevents infinite boot retry loops
        var cappedTx = ctrl.Transactions.Begin("RestoreBackup", null, "rec-sub", "other", "Prepared");
        Assert.True(ctrl.Transactions.TryIncrementRetry(cappedTx.TransactionId, 2));
        Assert.True(ctrl.Transactions.TryIncrementRetry(cappedTx.TransactionId, 2));
        Assert.False(ctrl.Transactions.TryIncrementRetry(cappedTx.TransactionId, 2));

        await ctrl.ReconcileStartupConsistencyAsync();
        Assert.Equal(RuntimeConsistencyState.RecoveryRequired, ctrl.ConsistencyState);
        Assert.Single(ctrl.Transactions.ListPending());

        // 4. ShutdownAsync must NOT clear SystemProxyOwnership when registry restoration fails
        backend.ApplyProxy("127.0.0.1:7890", AppConstants.DefaultProxyBypass);
        ctrl.Store.SetSystemProxyOwnership("127.0.0.1:7890", origSnap);
        backend.FailRestore = true;
        backend.FailDisable = true;

        await ctrl.ShutdownAsync();
        Assert.True(ctrl.SystemProxy.HasPendingUnrestoredOwnership);
        Assert.Equal("127.0.0.1:7890", ctrl.Store.GetSystemProxyOwnership().Server);
        Assert.Equal(RuntimeConsistencyState.RecoveryRequired, ctrl.ConsistencyState);
    }

    [Fact]
    public async Task SetClashModeBlock_LockedConfigRollsBackKernel_AndFailedReloadOrStartRestoresConsistencyState()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var serverCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var modeHistory = new List<string>();
        var modeGate = new Lock();
        var failNextReload = 0;

        var serverTask = Task.Run(async () =>
        {
            while (!serverCts.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await listener.AcceptTcpClientAsync(serverCts.Token); }
                catch { break; }
                _ = Task.Run(async () =>
                {
                    using (client)
                    await using (var stream = client.GetStream())
                    {
                        try
                        {
                            var (firstLine, body) = await ReadHttpRequestAsync(stream, serverCts.Token);
                            if (firstLine == null) return;
                            if (firstLine.StartsWith("PUT /configs?force=true ", StringComparison.Ordinal))
                            {
                                if (Interlocked.Exchange(ref failNextReload, 0) == 1)
                                {
                                    await WriteHttpJsonResponseAsync(client, stream, 500, "Internal Server Error", """{"message":"reload-rejected"}""", serverCts.Token);
                                    return;
                                }
                                using var doc = JsonDocument.Parse(body);
                                var yaml = doc.RootElement.GetProperty("payload").GetString() ?? "";
                                var appliedMode = yaml.Contains("MATCH,REJECT", StringComparison.Ordinal) ? "block" : "rule";
                                lock (modeGate) modeHistory.Add(appliedMode);
                            }
                            await WriteHttpJsonResponseAsync(client, stream, 204, "No Content", "", serverCts.Token);
                        }
                        catch { }
                    }
                }, CancellationToken.None);
            }
        });

        var dir = Path.Combine(_tempDir, "block-mode-rollback-and-consistency");
        try
        {
            using var ctrl = new DartController(dir, bundledBinDirectory: Path.Combine(_tempDir, "no-bin-dir"));
            var sub = ctrl.Store.SaveSubscription(new HydratedSubscription
            {
                Id = "mode-rollback-sub",
                Name = "Mode Rollback Sub",
                Format = "clash",
                Nodes = [new ProxyNode { Name = "Mode-Node-1", Type = "socks5", Server = "127.0.0.1", Port = 1081 }]
            }, makeActiveIfNone: true);

            // 1. Failed StartCoreAsync (missing binary) must NOT leave ConsistencyState stuck at Applying
            ctrl.Store.UpdateSettings(s => s.LogLevel = "warn");
            await Assert.ThrowsAnyAsync<Exception>(() => ctrl.StartCoreAsync(serverCts.Token));
            Assert.Equal(CoreRuntimeState.Stopped, ctrl.RuntimeState);
            Assert.NotEqual(RuntimeConsistencyState.Applying, ctrl.ConsistencyState);

            // 2. Failed TryHotReloadCandidateUnlockedAsync (HTTP 500) must NOT leave ConsistencyState stuck at Applying
            ctrl.AttachMockRunningCoreForTest(port, initTopology: true);
            Assert.Equal(RuntimeConsistencyState.Synced, ctrl.ConsistencyState);
            var settings = ctrl.Store.GetSettings();
            var (prof, built) = await ctrl.BuildValidatedCandidateConfigAsync(sub, settings, validateWithCore: false);
            Volatile.Write(ref failNextReload, 1);

            var reloadOk = await ctrl.TryHotReloadCandidateUnlockedAsync(prof, settings, built, serverCts.Token);
            Assert.False(reloadOk);
            Assert.Equal(CoreRuntimeState.Running, ctrl.RuntimeState);
            Assert.Equal(RuntimeConsistencyState.Synced, ctrl.ConsistencyState);

            // 3. SetClashModeAsync("block") with locked config.json applies "block" to kernel, fails Store commit, and rolls kernel back to "rule"
            using (new FileStream(ctrl.Store.ConfigPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                var ex = await Assert.ThrowsAnyAsync<Exception>(() => ctrl.SetClashModeAsync("block", serverCts.Token));
                Assert.True(ex is IOException or UnauthorizedAccessException, $"Unexpected exception: {ex}");
            }

            Assert.Equal("rule", ctrl.Store.CurrentClashMode);
            Assert.Equal("rule", ctrl.AppliedClashMode);
            Assert.Equal(RuntimeConsistencyState.RolledBack, ctrl.ConsistencyState);
            lock (modeGate)
            {
                Assert.Equal(["block", "rule"], modeHistory);
            }
        }
        finally
        {
            serverCts.Cancel();
            listener.Stop();
            try { await serverTask; } catch { }
        }
    }

    [Fact]
    public async Task AddQuickLocalRuleAsync_PreservesDisabledGroups_MigratesAtomicallyWithSingleRevisionBump_AndPersists()
    {
        var dir = Path.Combine(_tempDir, "wave2-quick-rules");
        using (var ctrl = new DartController(dir, bundledBinDirectory: Path.Combine(_tempDir, "no-bin-dir")))
        {
            ctrl.Store.UpdateSettings(s => s.Language = "en");
            // Seed BOTH a disabled default quick-rule group AND a disabled custom-ID group containing old.example.org
            ctrl.Store.SaveLocalRule(new LocalRuleRecord
            {
                Id = "quick-domain_suffix-direct",
                Name = "Disabled Quick Direct",
                Mode = "structured",
                MatchType = "domain_suffix",
                Target = "direct",
                Values = ["old.example.org"],
                Enabled = false
            });
            ctrl.Store.SaveLocalRule(new LocalRuleRecord
            {
                Id = "custom-disabled-direct",
                Name = "Disabled Custom Direct",
                Mode = "structured",
                MatchType = "domain_suffix",
                Target = "direct",
                Values = ["legacy-disabled.example.org"],
                Enabled = false
            });

            var revBeforeAdd = ctrl.Store.LocalRulesRevision;
            var summaryAdd = await ctrl.AddQuickLocalRuleAsync("domain_suffix", "New.Example.ORG", "direct");
            Assert.Equal(LocalRulesEngine.FormatQuickRuleSummary("domain_suffix", "new.example.org", "direct", true), summaryAdd);
            Assert.Equal(revBeforeAdd + 1, ctrl.Store.LocalRulesRevision);

            var rulesAfterAdd = ctrl.Store.ListLocalRules();
            var disabledQuick = Assert.Single(rulesAfterAdd, static r => r.Id == "quick-domain_suffix-direct");
            Assert.False(disabledQuick.Enabled);
            Assert.Equal(["old.example.org"], disabledQuick.Values);

            var disabledCustom = Assert.Single(rulesAfterAdd, static r => r.Id == "custom-disabled-direct");
            Assert.False(disabledCustom.Enabled);
            Assert.Equal(["legacy-disabled.example.org"], disabledCustom.Values);

            var enabledDirect = Assert.Single(rulesAfterAdd, static r => r.Enabled && r.Target == "direct");
            Assert.NotEqual("quick-domain_suffix-direct", enabledDirect.Id);
            Assert.Equal(["new.example.org"], enabledDirect.Values);

            var builtAfterAdd = LocalRulesEngine.BuildRuleLines(rulesAfterAdd);
            Assert.Contains("DOMAIN-SUFFIX,new.example.org,DIRECT", builtAfterAdd);
            Assert.DoesNotContain(builtAfterAdd, static l => l.Contains("old.example.org", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(builtAfterAdd, static l => l.Contains("legacy-disabled.example.org", StringComparison.OrdinalIgnoreCase));

            // Duplicate idempotent add must be a no-op (no duplicate entry, no revision bump)
            var revBeforeDup = ctrl.Store.LocalRulesRevision;
            var summaryDup = await ctrl.AddQuickLocalRuleAsync("domain_suffix", "new.example.org", "direct");
            Assert.Equal(summaryAdd, summaryDup);
            Assert.Equal(revBeforeDup, ctrl.Store.LocalRulesRevision);

            // Cross-group migration (direct -> reject) must commit in a SINGLE transaction (LocalRulesRevision += 1)
            var revBeforeMigrate = ctrl.Store.LocalRulesRevision;
            var summaryReject = await ctrl.AddQuickLocalRuleAsync("domain_suffix", "new.example.org", "reject");
            Assert.Equal(LocalRulesEngine.FormatQuickRuleSummary("domain_suffix", "new.example.org", "reject", true), summaryReject);
            Assert.Equal(revBeforeMigrate + 1, ctrl.Store.LocalRulesRevision);

            var rulesAfterMigrate = ctrl.Store.ListLocalRules();
            Assert.DoesNotContain(rulesAfterMigrate, static r => r.Enabled && r.Target == "direct");
            var enabledReject = Assert.Single(rulesAfterMigrate, static r => r.Enabled && r.Target == "reject");
            Assert.Equal(["new.example.org"], enabledReject.Values);

            var stillDisabled = Assert.Single(rulesAfterMigrate, static r => r.Id == "quick-domain_suffix-direct");
            Assert.False(stillDisabled.Enabled);
            Assert.Equal(["old.example.org"], stillDisabled.Values);

            var builtAfterMigrate = LocalRulesEngine.BuildRuleLines(rulesAfterMigrate);
            Assert.Contains("DOMAIN-SUFFIX,new.example.org,REJECT", builtAfterMigrate);
            Assert.DoesNotContain("DOMAIN-SUFFIX,new.example.org,DIRECT", builtAfterMigrate);
            Assert.DoesNotContain(builtAfterMigrate, static l => l.Contains("old.example.org", StringComparison.OrdinalIgnoreCase));
        }

        // Reload fresh controller/store from disk and assert identical persisted state
        using var reloaded = new DartController(dir, bundledBinDirectory: Path.Combine(_tempDir, "no-bin-dir"));
        var persistedRules = reloaded.Store.ListLocalRules();
        var persistedDisabled = Assert.Single(persistedRules, static r => r.Id == "quick-domain_suffix-direct");
        Assert.False(persistedDisabled.Enabled);
        Assert.Equal(["old.example.org"], persistedDisabled.Values);
        var persistedReject = Assert.Single(persistedRules, static r => r.Enabled && r.Target == "reject");
        Assert.Equal(["new.example.org"], persistedReject.Values);
        var persistedLines = LocalRulesEngine.BuildRuleLines(persistedRules);
        Assert.Contains("DOMAIN-SUFFIX,new.example.org,REJECT", persistedLines);
        Assert.DoesNotContain(persistedLines, static l => l.Contains("old.example.org", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task RestoreSelectedBackupAsync_PostCommitStartFailure_PreservesRecoveryRequiredJournalAcrossRestartsUntilVerifiedStart()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var binDir = ResolveBundledBinDirectory();
        Assert.True(!string.IsNullOrEmpty(binDir) && File.Exists(Path.Combine(binDir, "fletch", AppConstants.FletchBinaryName)),
            "Built fletch.exe not found.");

        var dir = Path.Combine(_tempDir, "wave2-backup-recovery-e2e");
        var (backupMixedPort, backupApiPort) = AllocateTwoFreePorts();
        var (liveMixedPort, liveApiPort) = AllocateTwoFreePorts();
        var dummyPort = AllocateTwoFreePorts().PortA;
        var backupPath = Path.Combine(_tempDir, "wave2-backup-target.json");

        var userProxySnap = new ProxyRegistrySnapshot
        {
            Enable = new() { Exists = true, Value = "1" },
            Server = new() { Exists = true, Value = "user-corp.proxy:8080" },
            Override = new() { Exists = true, Value = "*.corp.local;<local>" }
        };
        var backend = new MockSystemProxyBackend(userProxySnap);
        string expectedBackupHash;

        // 1. Export backup containing sub-backup on (backupMixedPort, backupApiPort), then run live core on (liveMixedPort, liveApiPort)
        using (var ctrl = new DartController(dir, bundledBinDirectory: binDir, proxyBackend: backend))
        {
            ctrl.Store.UpdateSettings(s =>
            {
                s.MixedPort = backupMixedPort;
                s.ClashApiPort = backupApiPort;
                s.EnableTun = false;
                s.AutoSetSystemProxy = false;
                s.BlockQuic = false;
                s.Language = "en";
            });
            var backupSub = ctrl.Store.SaveSubscription(new HydratedSubscription
            {
                Id = "sub-backup-target",
                Name = "Backup Target",
                Format = "clash",
                Nodes = [new ProxyNode { Name = "Backup-Node-1", Type = "socks5", Server = "127.0.0.1", Port = dummyPort }]
            }, makeActiveIfNone: true);
            expectedBackupHash = backupSub.ConfigHash;
            ctrl.Backups.ExportBackup(backupPath);

            // Mutate live state to a different profile & different ports and start real fletch.exe
            ctrl.Store.UpdateSettings(s =>
            {
                s.MixedPort = liveMixedPort;
                s.ClashApiPort = liveApiPort;
            });
            ctrl.Store.SaveSubscription(new HydratedSubscription
            {
                Id = "sub-live-current",
                Name = "Live Current",
                Format = "clash",
                Nodes = [new ProxyNode { Name = "Live-Node-1", Type = "socks5", Server = "127.0.0.1", Port = dummyPort }]
            }, makeActiveIfNone: false);
            ctrl.Store.ActiveSubId = "sub-live-current";

            await ctrl.StartCoreAsync(cts.Token);
            Assert.True(ctrl.Core.IsRunning);

            var summary = ctrl.Backups.SelectBackupFile(backupPath);

            // Occupy backupMixedPort so post-restore core start fails deterministically AFTER CommitPreparedRestore succeeds
            using var portBlocker = new TcpListener(IPAddress.Loopback, backupMixedPort);
            portBlocker.Start();
            try
            {
                var startErr = await ctrl.RestoreSelectedBackupAsync(summary.Token, cts.Token);
                Assert.False(string.IsNullOrWhiteSpace(startErr));
                Assert.False(ctrl.Core.IsRunning);
                Assert.Equal(RuntimeConsistencyState.RecoveryRequired, ctrl.ConsistencyState);
                Assert.Equal("sub-backup-target", ctrl.Store.ActiveSubId);

                // pending-transactions.json MUST still contain RestoreBackup in RecoveryRequired with FailureReason!
                var pendingAfterFail = ctrl.Transactions.ListPending();
                var rec = Assert.Single(pendingAfterFail);
                Assert.Equal("RestoreBackup", rec.OperationType);
                Assert.Equal("RecoveryRequired", rec.Phase);
                Assert.Equal("sub-backup-target", rec.TargetValue);
                Assert.Equal(expectedBackupHash, ctrl.Store.GetSubscriptionMetadata("sub-backup-target")?.ConfigHash);
                Assert.StartsWith("bm1:", rec.TargetRevision, StringComparison.Ordinal);
                Assert.Equal(BackupManifestVerifier.ComputeFromStore(ctrl.Store).ManifestToken, rec.TargetRevision);
                Assert.True(rec.RequiresActiveProfile);
                Assert.False(string.IsNullOrWhiteSpace(rec.FailureReason));
                Assert.Equal(0, rec.RetryCount);
            }
            finally
            {
                await ctrl.ShutdownAsync();
                portBlocker.Stop();
            }
        }

        // 2. Restart #1: ReconcileStartupConsistencyAsync MUST preserve RecoveryRequired and NOT consume retry count
        string? savedReason;
        using (var ctrlRestart1 = new DartController(dir, bundledBinDirectory: binDir, proxyBackend: backend))
        {
            await ctrlRestart1.ReconcileStartupConsistencyAsync();
            Assert.Equal(RuntimeConsistencyState.RecoveryRequired, ctrlRestart1.ConsistencyState);
            var rec1 = Assert.Single(ctrlRestart1.Transactions.ListPending());
            Assert.Equal("RestoreBackup", rec1.OperationType);
            Assert.Equal("RecoveryRequired", rec1.Phase);
            Assert.Equal(0, rec1.RetryCount);
            Assert.False(string.IsNullOrWhiteSpace(rec1.FailureReason));
            savedReason = rec1.FailureReason;
            Assert.Contains(savedReason!, ctrlRestart1.LastConsistencyMessage ?? "", StringComparison.Ordinal);
            Assert.Equal("user-corp.proxy:8080", backend.State.Server.Value);
            Assert.Equal("1", backend.State.Enable.Value);
        }

        // 3. Consecutive Restart #1b with user-modified system proxy: still RecoveryRequired, RetryCount untouched, proxy untouched
        backend.ApplyProxy("user-modified.proxy:9999", "*.custom;<local>");
        using (var ctrlRestart1b = new DartController(dir, bundledBinDirectory: binDir, proxyBackend: backend))
        {
            await ctrlRestart1b.ReconcileStartupConsistencyAsync();
            Assert.Equal(RuntimeConsistencyState.RecoveryRequired, ctrlRestart1b.ConsistencyState);
            var rec1b = Assert.Single(ctrlRestart1b.Transactions.ListPending());
            Assert.Equal("RecoveryRequired", rec1b.Phase);
            Assert.Equal(0, rec1b.RetryCount);
            Assert.Equal(savedReason, rec1b.FailureReason);
            Assert.Equal("sub-backup-target", ctrlRestart1b.Store.ActiveSubId);
            Assert.Equal("user-modified.proxy:9999", backend.State.Server.Value);
            Assert.Equal("1", backend.State.Enable.Value);

            // 4. Verified recovery via RetryApplyPendingConfigAsync (port blocker is now released) completes journal!
            try
            {
                await ctrlRestart1b.RetryApplyPendingConfigAsync(cts.Token);
                Assert.True(ctrlRestart1b.Core.IsRunning);
                Assert.Equal(RuntimeConsistencyState.Synced, ctrlRestart1b.ConsistencyState);
                Assert.Null(ctrlRestart1b.LastConsistencyMessage);
                Assert.Empty(ctrlRestart1b.Transactions.ListPending());
                Assert.Equal(ctrlRestart1b.DesiredConfigVersion, ctrlRestart1b.AppliedConfigVersion);
                Assert.False(ctrlRestart1b.HasUnappliedChanges);
            }
            finally
            {
                await ctrlRestart1b.ShutdownAsync();
            }
        }

        // 5. Restart #2: journal is empty, ConsistencyState is Synced, user proxy still untouched
        using (var ctrlRestart2 = new DartController(dir, bundledBinDirectory: binDir, proxyBackend: backend))
        {
            await ctrlRestart2.ReconcileStartupConsistencyAsync();
            Assert.Empty(ctrlRestart2.Transactions.ListPending());
            Assert.Equal(RuntimeConsistencyState.Synced, ctrlRestart2.ConsistencyState);
            Assert.Null(ctrlRestart2.LastConsistencyMessage);
            Assert.Equal("user-modified.proxy:9999", backend.State.Server.Value);
            Assert.Equal("1", backend.State.Enable.Value);
        }
    }

    [Fact]
    public async Task ReconcileStartupConsistencyAsync_RejectsHashAndProfileMismatches_AndCompletesInterruptedRollbacks()
    {
        var dir = Path.Combine(_tempDir, "wave2-startup-eval");
        var backend = new MockSystemProxyBackend(new ProxyRegistrySnapshot
        {
            Enable = new() { Exists = true, Value = "0" },
            Server = new() { Exists = true, Value = "manual-proxy:3128" },
            Override = new() { Exists = true, Value = "<local>" }
        });

        using var ctrl = new DartController(dir, bundledBinDirectory: Path.Combine(_tempDir, "no-bin-dir"), proxyBackend: backend);
        ctrl.Store.UpdateSettings(s => s.Language = "en");
        var subA = ctrl.Store.SaveSubscription(new HydratedSubscription
        {
            Id = "eval-sub-a",
            Name = "Sub A",
            Format = "clash",
            Nodes = [new ProxyNode { Name = "Node-A", Type = "socks5", Server = "127.0.0.1", Port = 1081 }]
        }, makeActiveIfNone: true);
        var subB = ctrl.Store.SaveSubscription(new HydratedSubscription
        {
            Id = "eval-sub-b",
            Name = "Sub B",
            Format = "clash",
            Nodes = [new ProxyNode { Name = "Node-B", Type = "socks5", Server = "127.0.0.1", Port = 1082 }]
        }, makeActiveIfNone: false);

        // 1. Readable active profile with WRONG hash in RestoreBackup CommittedIndex MUST NOT complete journal
        var wrongHashTx = ctrl.Transactions.Begin(
            "RestoreBackup", subA.Id, subB.Id, subA.Id, "CommittedIndex",
            previousRevision: subB.ConfigHash, targetRevision: "expected-different-hash", requiresActiveProfile: true);
        await ctrl.ReconcileStartupConsistencyAsync();
        Assert.Equal(RuntimeConsistencyState.RecoveryRequired, ctrl.ConsistencyState);
        var persistedWrongHash = Assert.Single(ctrl.Transactions.ListPending());
        Assert.Equal(wrongHashTx.TransactionId, persistedWrongHash.TransactionId);
        Assert.Equal("RecoveryRequired", persistedWrongHash.Phase);
        Assert.Equal(0, persistedWrongHash.RetryCount);
        ctrl.Transactions.Complete(wrongHashTx.TransactionId);

        // 2. Missing active profile when TargetValue / RequiresActiveProfile set MUST NOT complete journal
        ctrl.Store.ActiveSubId = null;
        var missingActiveTx = ctrl.Transactions.Begin(
            "ActivateProfile", subB.Id, subA.Id, subB.Id, "CommittedIndex",
            previousRevision: subA.ConfigHash, targetRevision: subB.ConfigHash, requiresActiveProfile: true);
        await ctrl.ReconcileStartupConsistencyAsync();
        Assert.Equal(RuntimeConsistencyState.RecoveryRequired, ctrl.ConsistencyState);
        var persistedMissing = Assert.Single(ctrl.Transactions.ListPending());
        Assert.Equal(missingActiveTx.TransactionId, persistedMissing.TransactionId);
        Assert.Equal("RecoveryRequired", persistedMissing.Phase);
        ctrl.Transactions.Complete(missingActiveTx.TransactionId);

        // 3. Interrupted ActivateProfile RollingBack (still on subB, subA readable & matches PreviousRevision) -> rolls back to subA & completes
        ctrl.Store.ActiveSubId = subB.Id;
        var rbActTx = ctrl.Transactions.Begin(
            "ActivateProfile", subB.Id, subA.Id, subB.Id, "RollingBack",
            previousRevision: subA.ConfigHash, targetRevision: subB.ConfigHash, requiresActiveProfile: true);
        await ctrl.ReconcileStartupConsistencyAsync();
        Assert.Equal(subA.Id, ctrl.Store.ActiveSubId);
        Assert.Empty(ctrl.Transactions.ListPending());
        Assert.Equal(RuntimeConsistencyState.Synced, ctrl.ConsistencyState);

        // 4. Interrupted SwitchTunMode RollingBack (EnableTun still true, PreviousValue false) -> rolls back EnableTun to false & completes
        ctrl.Store.UpdateSettings(s => s.EnableTun = true);
        var rbTunTx = ctrl.Transactions.Begin("SwitchTunMode", null, "false", "true", "RollingBack");
        await ctrl.ReconcileStartupConsistencyAsync();
        Assert.False(ctrl.Store.GetSettings().EnableTun);
        Assert.Empty(ctrl.Transactions.ListPending());
        Assert.Equal(RuntimeConsistencyState.Synced, ctrl.ConsistencyState);

        // 5. Interrupted SaveRawSubscription RollingBack (active hash is new, History has prev hash) -> restores prev content & completes
        var prevSnapshot = ctrl.Store.GetSubscription(subA.Id, includeRaw: true)!;
        ctrl.History.Save(prevSnapshot);
        var mutatedSub = prevSnapshot.Clone(true);
        mutatedSub.Nodes = [new ProxyNode { Name = "Mutated-Node", Type = "socks5", Server = "127.0.0.1", Port = 1099 }];
        Assert.True(ctrl.Store.TryRestoreSubscriptionContent(subA.Id, mutatedSub, out _, out var savedMutated, replaceUserInfo: false));
        Assert.NotEqual(prevSnapshot.ConfigHash, savedMutated!.ConfigHash);

        var rbRawTx = ctrl.Transactions.Begin(
            "SaveRawSubscription", subA.Id, prevSnapshot.ConfigHash, savedMutated.ConfigHash, "RollingBack",
            previousRevision: prevSnapshot.ConfigHash, targetRevision: savedMutated.ConfigHash, requiresActiveProfile: true);
        await ctrl.ReconcileStartupConsistencyAsync();
        Assert.Equal(prevSnapshot.ConfigHash, ctrl.Store.GetSubscriptionMetadata(subA.Id)?.ConfigHash);
        Assert.Empty(ctrl.Transactions.ListPending());
        Assert.Equal(RuntimeConsistencyState.Synced, ctrl.ConsistencyState);
        Assert.Equal("manual-proxy:3128", backend.State.Server.Value);
    }

    [Fact]
    public async Task DesiredVsAppliedTracking_SavedNotApplied_Unknown_RetryReconciliation_AndAntiStaleClobbering()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var serverCts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var failReload = 0;

        var serverTask = Task.Run(async () =>
        {
            while (!serverCts.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await listener.AcceptTcpClientAsync(serverCts.Token); }
                catch { break; }
                _ = Task.Run(async () =>
                {
                    using (client)
                    await using (var stream = client.GetStream())
                    {
                        try
                        {
                            var (firstLine, _) = await ReadHttpRequestAsync(stream, serverCts.Token);
                            if (firstLine == null) return;
                            if (firstLine.StartsWith("PUT /configs?force=true ", StringComparison.Ordinal))
                            {
                                if (Volatile.Read(ref failReload) == 1)
                                {
                                    await WriteHttpJsonResponseAsync(
                                        client, stream, 500, "Internal Server Error", """{"message":"mock-reload-500"}""", serverCts.Token);
                                    return;
                                }
                                await WriteHttpJsonResponseAsync(client, stream, 204, "No Content", "", serverCts.Token);
                                return;
                            }
                            if (firstLine.StartsWith("GET /configs ", StringComparison.Ordinal))
                            {
                                // Return mismatched mode so VerifyRuntimeConfigAsync returns false on simulated timeout
                                await WriteHttpJsonResponseAsync(client, stream, 200, "OK", """{"mode":"direct"}""", serverCts.Token);
                                return;
                            }
                            await WriteHttpJsonResponseAsync(client, stream, 204, "No Content", "", serverCts.Token);
                        }
                        catch { }
                    }
                }, CancellationToken.None);
            }
        });

        var dir = Path.Combine(_tempDir, "wave2-desired-vs-applied");
        try
        {
            using var ctrl = new DartController(dir, bundledBinDirectory: Path.Combine(_tempDir, "no-bin-dir"));
            ctrl.Store.UpdateSettings(s => s.Language = "en");
            ctrl.Store.SaveSubscription(new HydratedSubscription
            {
                Id = "sync-sub",
                Name = "Sync Sub",
                Format = "clash",
                Nodes = [new ProxyNode { Name = "Sync-Node-1", Type = "socks5", Server = "127.0.0.1", Port = 1081 }]
            }, makeActiveIfNone: true);

            ctrl.AttachMockRunningCoreForTest(port, initTopology: true);
            Assert.Equal(RuntimeConsistencyState.Synced, ctrl.ConsistencyState);
            Assert.Equal(ctrl.DesiredConfigVersion, ctrl.AppliedConfigVersion);
            Assert.False(ctrl.HasUnappliedChanges);

            // UI-only settings must NOT bump DesiredConfigVersion or mark unapplied changes
            var verBeforeUi = ctrl.DesiredConfigVersion;
            ctrl.Store.UpdateSettings(s => { s.Theme = "dark"; s.Notifications = false; });
            Assert.Equal(verBeforeUi, ctrl.DesiredConfigVersion);
            Assert.False(ctrl.HasUnappliedChanges);

            // 1. Running core + SaveCustomNodeAsync succeeds on disk + reload fails -> SavedNotApplied
            Volatile.Write(ref failReload, 1);
            var toasts = new List<(string Message, bool IsError)>();
            ctrl.ToastRequested += (m, err) => { lock (toasts) toasts.Add((m, err)); };

            var savedNode = await ctrl.SaveCustomNodeAsync(new CustomNodeRecord
            {
                Id = "custom-saved-not-applied",
                Enabled = true,
                Node = new ProxyNode { Name = "Custom-Fail-Reload", Type = "socks5", Server = "127.0.0.1", Port = 1088 }
            }, serverCts.Token);

            // Saved custom node stays persisted on disk and in Store!
            Assert.NotNull(ctrl.Store.GetCustomNode(savedNode.Id));
            Assert.NotNull(new AppStore(dir).GetCustomNode(savedNode.Id));
            Assert.Equal(RuntimeConsistencyState.SavedNotApplied, ctrl.ConsistencyState);
            Assert.True(ctrl.DesiredConfigVersion > ctrl.AppliedConfigVersion);
            Assert.True(ctrl.HasUnappliedChanges);
            Assert.Contains("Saved, not yet applied", ctrl.LastConsistencyMessage ?? "", StringComparison.Ordinal);
            lock (toasts) Assert.Contains(toasts, static t => t.IsError && t.Message.Contains("Saved, not yet applied", StringComparison.Ordinal));

            var statusFail = await ctrl.GetRuntimeStatusAsync(ct: serverCts.Token);
            Assert.Equal("saved-not-applied", statusFail.ConsistencyState);
            Assert.Equal(ctrl.DesiredConfigVersion, statusFail.DesiredConfigVersion);
            Assert.Equal(ctrl.AppliedConfigVersion, statusFail.AppliedConfigVersion);
            Assert.True(statusFail.HasUnappliedChanges);

            // Also verify Chinese message localization on failed quick rule apply
            ctrl.Store.UpdateSettings(s => s.Language = "zh");
            await ctrl.AddQuickLocalRuleAsync("domain_suffix", "zh-fail.example.org", "direct", serverCts.Token);
            Assert.Equal(RuntimeConsistencyState.SavedNotApplied, ctrl.ConsistencyState);
            Assert.Contains("已保存，未生效", ctrl.LastConsistencyMessage ?? "", StringComparison.Ordinal);
            ctrl.Store.UpdateSettings(s => s.Language = "en");

            // 2. RetryApplyPendingConfigAsync when reload succeeds -> reconciles Applied == Desired & Synced
            Volatile.Write(ref failReload, 0);
            await ctrl.RetryApplyPendingConfigAsync(serverCts.Token);
            Assert.Equal(ctrl.DesiredConfigVersion, ctrl.AppliedConfigVersion);
            Assert.False(ctrl.HasUnappliedChanges);
            Assert.Equal(RuntimeConsistencyState.Synced, ctrl.ConsistencyState);
            Assert.Null(ctrl.LastConsistencyMessage);

            var statusSynced = await ctrl.GetRuntimeStatusAsync(ct: serverCts.Token);
            Assert.Equal("synced", statusSynced.ConsistencyState);
            Assert.Equal(statusSynced.DesiredConfigVersion, statusSynced.AppliedConfigVersion);
            Assert.False(statusSynced.HasUnappliedChanges);

            // 3. Unconfirmed timeout -> ConsistencyState == Unknown ("unknown"), cleared after retry succeeds
            ctrl.VerifyReloadTimeoutMsForTest = 150;
            ctrl.HotReloadTestHook = (_, _, _, _) => throw new TimeoutException("simulated hot reload timeout");
            await ctrl.AddQuickLocalRuleAsync("domain_suffix", "timeout-unknown.example.org", "reject", serverCts.Token);

            Assert.Contains(ctrl.Store.ListLocalRules(), static r => r.Enabled && r.Values.Contains("timeout-unknown.example.org"));
            Assert.Equal(RuntimeConsistencyState.Unknown, ctrl.ConsistencyState);
            Assert.True(ctrl.HasUnappliedChanges);
            Assert.True(ctrl.DesiredConfigVersion > ctrl.AppliedConfigVersion);
            Assert.Contains("Saved, runtime state unknown", ctrl.LastConsistencyMessage ?? "", StringComparison.Ordinal);
            var statusUnknown = await ctrl.GetRuntimeStatusAsync(ct: serverCts.Token);
            Assert.Equal("unknown", statusUnknown.ConsistencyState);
            Assert.True(statusUnknown.HasUnappliedChanges);

            ctrl.HotReloadTestHook = null;
            await ctrl.RetryApplyPendingConfigAsync(serverCts.Token);
            Assert.Equal(RuntimeConsistencyState.Synced, ctrl.ConsistencyState);
            Assert.Null(ctrl.LastConsistencyMessage);
            Assert.Equal(ctrl.DesiredConfigVersion, ctrl.AppliedConfigVersion);
            Assert.False(ctrl.HasUnappliedChanges);

            // 4. Out-of-order / late stale apply completion & failure CANNOT overwrite newer confirmed state!
            ctrl.Store.SaveCustomNode(new CustomNodeRecord
            {
                Id = "stale-order-1",
                Enabled = true,
                Node = new ProxyNode { Name = "Order-1", Type = "socks5", Server = "127.0.0.1", Port = 1091 }
            });
            var (snap1, ver1) = ctrl.ApplyTracker.SyncDesired(ctrl.CaptureCurrentDesiredSnapshot());
            var ticket1 = ctrl.ApplyTracker.CreateTicket(snap1, ctrl.GetEffectiveActiveProfile(), ctrl.CurrentCoreGeneration);

            ctrl.Store.SaveCustomNode(new CustomNodeRecord
            {
                Id = "stale-order-2",
                Enabled = true,
                Node = new ProxyNode { Name = "Order-2", Type = "socks5", Server = "127.0.0.1", Port = 1092 }
            });
            var (snap2, ver2) = ctrl.ApplyTracker.SyncDesired(ctrl.CaptureCurrentDesiredSnapshot());
            var ticket2 = ctrl.ApplyTracker.CreateTicket(snap2, ctrl.GetEffectiveActiveProfile(), ctrl.CurrentCoreGeneration);
            Assert.True(ticket2.RequestSeq > ticket1.RequestSeq && ver2 > ver1);

            // Newer request ticket2 confirms first
            Assert.True(ctrl.ApplyTracker.TryConfirmApplied(
                ticket2, ctrl.CurrentCoreGeneration, ctrl.CaptureCurrentDesiredSnapshot(), isEn: true, out _, out _));
            Assert.Equal(ver2, ctrl.AppliedConfigVersion);
            Assert.Equal(RuntimeConsistencyState.Synced, ctrl.ConsistencyState);
            Assert.False(ctrl.HasUnappliedChanges);

            // Late older ticket1 success is ignored
            Assert.False(ctrl.ApplyTracker.TryConfirmApplied(
                ticket1, ctrl.CurrentCoreGeneration, ctrl.CaptureCurrentDesiredSnapshot(), isEn: true, out _, out _));
            Assert.Equal(ver2, ctrl.AppliedConfigVersion);
            Assert.Equal(RuntimeConsistencyState.Synced, ctrl.ConsistencyState);
            Assert.False(ctrl.HasUnappliedChanges);

            // Late older ticket1 failure is ignored
            Assert.False(ctrl.ApplyTracker.TryRecordFailure(
                ticket1.RequestSeq, 0, ctrl.CurrentCoreGeneration, ctrl.Runtime.IsCoreRunning,
                isUnknown: true, "late stale timeout", ctrl.CaptureCurrentDesiredSnapshot(), isEn: true));
            Assert.Equal(ver2, ctrl.AppliedConfigVersion);
            Assert.Equal(RuntimeConsistencyState.Synced, ctrl.ConsistencyState);
            Assert.Null(ctrl.LastConsistencyMessage);

            // Concurrent edit during in-flight apply: committing older snapshot leaves SavedNotApplied
            var (snap3, ver3) = ctrl.ApplyTracker.SyncDesired(ctrl.CaptureCurrentDesiredSnapshot());
            var ticket3 = ctrl.ApplyTracker.CreateTicket(snap3, ctrl.GetEffectiveActiveProfile(), ctrl.CurrentCoreGeneration);
            ctrl.Store.SaveCustomNode(new CustomNodeRecord
            {
                Id = "concurrent-edit-during-apply",
                Enabled = true,
                Node = new ProxyNode { Name = "Concurrent-After", Type = "socks5", Server = "127.0.0.1", Port = 1093 }
            });
            Assert.True(ctrl.ApplyTracker.TryConfirmApplied(
                ticket3, ctrl.CurrentCoreGeneration, ctrl.CaptureCurrentDesiredSnapshot(), isEn: true, out _, out _));
            Assert.Equal(ver3, ctrl.AppliedConfigVersion);
            Assert.True(ctrl.DesiredConfigVersion > ver3);
            Assert.Equal(RuntimeConsistencyState.SavedNotApplied, ctrl.ConsistencyState);
            Assert.True(ctrl.HasUnappliedChanges);
        }
        finally
        {
            serverCts.Cancel();
            listener.Stop();
            try { await serverTask; } catch { }
        }
    }

    [Fact]
    public async Task StoppedCore_SaveCustomNode_SetsSavedPendingStart_AndStartCoreReconcilesVersionsToSynced()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var ctrl = CreateIsolatedController("wave2-stopped-pending-start", out var dummyPort);
        var bin = ctrl.Core.ResolveBinaryPath();
        Assert.True(!string.IsNullOrEmpty(bin) && File.Exists(bin), "Built fletch.exe not found.");

        try
        {
            var saved = await ctrl.SaveCustomNodeAsync(new CustomNodeRecord
            {
                Id = "stopped-custom-1",
                Enabled = true,
                Node = new ProxyNode { Name = "Stopped-Custom-Node", Type = "socks5", Server = "127.0.0.1", Port = dummyPort }
            }, cts.Token);

            Assert.NotNull(ctrl.Store.GetCustomNode(saved.Id));
            Assert.False(ctrl.Core.IsRunning);
            Assert.Equal(RuntimeConsistencyState.SavedPendingStart, ctrl.ConsistencyState);
            Assert.Equal(0, ctrl.AppliedConfigVersion);
            Assert.True(ctrl.DesiredConfigVersion > 0);
            Assert.True(ctrl.HasUnappliedChanges);

            var stoppedStatus = await ctrl.GetRuntimeStatusAsync(ct: cts.Token);
            Assert.Equal("saved-pending-start", stoppedStatus.ConsistencyState);
            Assert.Equal(0, stoppedStatus.AppliedConfigVersion);
            Assert.Equal(ctrl.DesiredConfigVersion, stoppedStatus.DesiredConfigVersion);
            Assert.True(stoppedStatus.HasUnappliedChanges);

            await ctrl.StartCoreAsync(cts.Token);
            Assert.True(ctrl.Core.IsRunning);
            Assert.Equal(RuntimeConsistencyState.Synced, ctrl.ConsistencyState);
            Assert.Null(ctrl.LastConsistencyMessage);
            Assert.Equal(ctrl.DesiredConfigVersion, ctrl.AppliedConfigVersion);
            Assert.False(ctrl.HasUnappliedChanges);

            var runningStatus = await ctrl.GetRuntimeStatusAsync(ct: cts.Token);
            Assert.Equal("synced", runningStatus.ConsistencyState);
            Assert.Equal(runningStatus.DesiredConfigVersion, runningStatus.AppliedConfigVersion);
            Assert.False(runningStatus.HasUnappliedChanges);
        }
        finally
        {
            await ctrl.ShutdownAsync();
        }
    }

    private static byte[] CreateSyntheticFgdBytes(ulong buildUnixSec)
    {
        var data = new byte[64];
        "FGD"u8.CopyTo(data.AsSpan(0, 3));
        data[3] = 0x02;
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(16, 8), 64);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(24, 8), 64);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(32, 8), (ulong)data.Length);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(40, 8), buildUnixSec);
        return data;
    }

}
